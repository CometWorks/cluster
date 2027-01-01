using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

internal sealed partial class DirectGateway
{
    private readonly ConcurrentDictionary<string, byte> _promotionInFlight = new();
    private readonly object _kickCooldownMutationLock = new();

    private const string FrozenMessage =
        "A World Authority or Gateway swap has the global commands frozen.";

    /// <summary>
    /// SE-3449: refuses a player command while a swap has the global commands frozen, before anything is recorded or
    /// changed, so the same key can send it after the swap. A finished operation is still answered from its record.
    /// </summary>
    private bool RefuseWhileFrozen(HttpListenerContext context, string uncertainCode)
    {
        if (!_globalFrozen || context.Request.Headers["Idempotency-Key"] is not { Length: > 0 } key)
            return false;
        AdminOperationRecord? earlier = _registry!.AdminOperationByKey(key);
        if (
            earlier != null
            && earlier.State != AdminOperationPhase.Running
            && earlier.ErrorCode != uncertainCode
        )
            return false;
        WriteAdminError(
            context,
            503,
            "global_commands_frozen",
            FrozenMessage
                + " This request was not sent and changed nothing."
                + (
                    earlier == null
                        ? ""
                        : " An earlier attempt with this Idempotency-Key may have applied."
                )
                + " Retry it with the same Idempotency-Key after the swap."
        );
        return true;
    }

    private string PlayerPromotionCommand(
        string subsystem,
        string payload,
        Guid? operationId = null
    )
    {
        // SE-3449: not sent while a swap has the global commands frozen. Waiting here held a pool thread for up to
        // 120 s, and sent the command even after its caller had left.
        if (_globalFrozen)
            throw new InvalidOperationException(FrozenMessage);
        WorldAuthority authority = _registry!.WorldAuthority();
        if (authority.Node == null || authority.Generation <= 0)
            throw new InvalidOperationException("World Authority is unavailable.");
        string reply = SendGatewayCommand(
                authority,
                subsystem,
                payload,
                CancellationToken.None,
                operationId
            )
            .GetAwaiter()
            .GetResult();
        WorldAuthority current = _registry.WorldAuthority();
        if (
            current.Node != authority.Node
            || current.Epoch != authority.Epoch
            || current.Generation != authority.Generation
        )
            throw new InvalidOperationException(
                "World Authority changed during the player operation."
            );
        var result =
            JsonSerializer.Deserialize<GlobalCommandResult>(reply)
            ?? throw new InvalidDataException("Empty World Authority player response.");
        if (
            result.Payload == null
            || result.Error == null
            || result.Success == (result.Error.Length != 0)
        )
            throw new InvalidDataException("Invalid World Authority player response.");
        if (!result.Success && result.Error == "promotion_revision_mismatch")
            throw new PromotionRejectedException(
                "revision_mismatch",
                "Player role changed. Refresh the player state before submitting a new action."
            );
        if (!result.Success && result.Error == "promotion_not_ready")
            throw new PromotionRejectedException(
                "promotion_not_ready",
                "World Authority promotions are still loading. Refresh before submitting a new action."
            );
        if (!result.Success && result.Error == "promotion_managed_by_discord")
            throw new PromotionRejectedException(
                "promotion_managed_by_discord",
                "Remove or lower the player's Discord promotion mapping before assigning a lower manual role."
            );
        if (!result.Success)
            throw new InvalidOperationException(result.Error);
        return result.Payload;
    }

    private void AdminPlayerModeration(HttpListenerContext context)
    {
        Admin.PlayerPromotion[]? promotions = null;
        string? error = null;
        try
        {
            var snapshot = JsonSerializer.Deserialize<NodePromotionSnapshot>(
                PlayerPromotionCommand("promotion-query", "{}")
            );
            if (
                snapshot?.Entries == null
                || snapshot.Entries.Length > 4096
                || snapshot.Entries.Any(entry =>
                    entry == null
                    || entry.SteamId == 0
                    || entry.Level is < 0 or > 4
                    || entry.Revision < 0
                )
                || snapshot.Entries.Select(entry => entry.SteamId).Distinct().Count()
                    != snapshot.Entries.Length
            )
                throw new InvalidDataException("Invalid World Authority promotion snapshot.");
            promotions = snapshot
                .Entries.Select(entry => new Admin.PlayerPromotion(
                    entry.SteamId,
                    (Admin.PlayerPromotionLevel)entry.Level,
                    entry.Revision
                ))
                .ToArray();
        }
        catch (Exception e)
            when (e
                    is InvalidOperationException
                        or IOException
                        or InvalidDataException
                        or TimeoutException
                        or JsonException
            )
        {
            error = "World Authority promotion state is unavailable. " + e.Message;
        }
        WriteAdminEnvelope(
            context,
            new Admin.PlayerModerationStatus(promotions, _admission.KickCooldowns(), error)
        );
    }

    private void AdminSetPlayerPromotion(
        HttpListenerContext context,
        AdminActor actor,
        ulong userId
    )
    {
        if (!RequireManage(context, actor, "player-promotion"))
            return;
        Admin.SetPlayerPromotionRequest? request;
        try
        {
            request = ReadAdminBody<Admin.SetPlayerPromotionRequest>(context);
        }
        catch (ArgumentException e)
        {
            WriteAdminError(context, 400, "invalid_arguments", e.Message);
            return;
        }
        if (
            userId == 0
            || request == null
            || !Enum.IsDefined(request.Level)
            || request.ExpectedRevision < 0
            || request.ExpectedRevision == long.MaxValue
        )
        {
            WriteAdminError(
                context,
                400,
                "invalid_arguments",
                "A non-zero userId and a role from None through Admin are required."
            );
            return;
        }
        if (RefuseWhileFrozen(context, "promotion_uncertain"))
            return;
        var record = BeginMutation(
            context,
            actor,
            "player-promotion",
            userId + "|" + Fingerprint(request),
            userId.ToString(),
            out bool replayed
        );
        if (record == null)
            return;
        if (
            (
                record.State == AdminOperationPhase.Running
                || record.ErrorCode == "promotion_uncertain"
            ) && _promotionInFlight.TryAdd(record.OperationId, 0)
        )
        {
            try
            {
                if (
                    record.State == AdminOperationPhase.Failed
                    && !_registry!.ResumePlayerPromotion(record.OperationId)
                )
                {
                    WriteOperation(context, record);
                    return;
                }
                var entry = new NodePromotionChange(
                    userId,
                    (int)request.Level,
                    request.ExpectedRevision
                );
                var applied = JsonSerializer.Deserialize<NodePromotionEntry>(
                    PlayerPromotionCommand(
                        "promotion-set",
                        JsonSerializer.Serialize(entry),
                        Guid.Parse(record.OperationId)
                    )
                );
                if (
                    applied == null
                    || applied.SteamId != userId
                    || applied.Level != (int)request.Level
                    || applied.Revision < request.ExpectedRevision
                    || applied.Revision > request.ExpectedRevision + 1
                )
                    throw new InvalidDataException(
                        "World Authority promotion acknowledgement does not match the player, role and revision."
                    );
                _registry!.CompleteAdminOperation(
                    record.OperationId,
                    new Dictionary<string, string>
                    {
                        ["userId"] = userId.ToString(),
                        ["level"] = request.Level.ToString(),
                        ["revision"] = applied.Revision.ToString(),
                    }
                );
            }
            catch (PromotionRejectedException e)
            {
                _registry!.FailAdminOperation(record.OperationId, e.Code, e.Message);
            }
            catch (Exception e)
                when (e
                        is InvalidOperationException
                            or IOException
                            or InvalidDataException
                            or TimeoutException
                            or JsonException
                )
            {
                // A lost acknowledgement is not proof of no change. The same key reconciles
                // the same WA ledger GUID, including after a Gateway or WA restart.
                _registry!.FailAdminOperation(
                    record.OperationId,
                    "promotion_uncertain",
                    "Promotion was not confirmed; it may have applied. Retry the same Idempotency-Key to reconcile. "
                        + e.Message
                );
            }
            finally
            {
                _promotionInFlight.TryRemove(record.OperationId, out _);
            }
        }
        WriteOperation(context, record);
    }

    private readonly ConcurrentDictionary<string, byte> _forgetInFlight = new();

    /// <summary>
    /// SE-1487: DELETE /players/{userId} removes an offline player from the world: the World Authority drops the
    /// identity (faction membership, bank account, GPS, reputation), the promotion entry and the character record,
    /// then the Gateway drops the character home. Refused while the player is online or still has built blocks.
    /// A lost acknowledgement fails as forget_uncertain; the same Idempotency-Key replays the WA ledger entry.
    /// </summary>
    private void AdminForgetPlayer(HttpListenerContext context, AdminActor actor, ulong userId)
    {
        if (!RequireManage(context, actor, "player-forget"))
            return;
        if (userId == 0)
        {
            WriteAdminError(context, 400, "invalid_arguments", "A non-zero userId is required.");
            return;
        }
        if (RefuseWhileFrozen(context, "forget_uncertain"))
            return;
        var record = BeginMutation(
            context,
            actor,
            "player-forget",
            userId.ToString(),
            userId.ToString(),
            out bool replayed
        );
        if (record == null)
            return;
        if (
            (record.State == AdminOperationPhase.Running || record.ErrorCode == "forget_uncertain")
            && _forgetInFlight.TryAdd(record.OperationId, 0)
        )
        {
            try
            {
                if (
                    record.State == AdminOperationPhase.Failed
                    && !_registry!.ResumePlayerForget(record.OperationId)
                )
                {
                    WriteOperation(context, record);
                    return;
                }
                bool homeRemoved = _registry!.ForgetCharacter(userId);
                var result = JsonSerializer.Deserialize<NodeForgetResult>(
                    PlayerPromotionCommand(
                        "player-forget",
                        JsonSerializer.Serialize(new NodeForgetRequest(userId)),
                        Guid.Parse(record.OperationId)
                    )
                );
                if (result == null || result.SteamId != userId)
                    throw new InvalidDataException(
                        "World Authority forget acknowledgement does not match the player."
                    );
                _registry!.CompleteAdminOperation(
                    record.OperationId,
                    new Dictionary<string, string>
                    {
                        ["userId"] = userId.ToString(),
                        ["identityId"] = result.IdentityId.ToString(),
                        ["identityRemoved"] = result.IdentityRemoved.ToString(),
                        ["promotionRemoved"] = result.PromotionRemoved.ToString(),
                        ["recordRemoved"] = result.RecordRemoved.ToString(),
                        // The character row (and a lone body's save) of the forgotten player (SE-2946: was its
                        // partition character home).
                        ["homeRemoved"] = homeRemoved.ToString(),
                    }
                );
            }
            catch (InvalidOperationException e)
                when (e.Message is "player_online" or "player_has_blocks" or "identity_not_removed")
            {
                _registry!.FailAdminOperation(
                    record.OperationId,
                    e.Message,
                    e.Message switch
                    {
                        "player_online" =>
                            "The player is online. Forget only works on offline players.",
                        "player_has_blocks" =>
                            "The player still has built blocks. Delete their grids first.",
                        _ => "The World Authority did not remove the identity.",
                    }
                );
            }
            catch (Exception e)
                when (e
                        is InvalidOperationException
                            or IOException
                            or InvalidDataException
                            or TimeoutException
                            or JsonException
                )
            {
                _registry!.FailAdminOperation(
                    record.OperationId,
                    "forget_uncertain",
                    "Forget was not confirmed; it may have applied. Retry the same Idempotency-Key to reconcile. "
                        + e.Message
                );
            }
            finally
            {
                _forgetInFlight.TryRemove(record.OperationId, out _);
            }
        }
        WriteOperation(context, record);
    }

    private void AdminClearKickCooldown(HttpListenerContext context, AdminActor actor, ulong userId)
    {
        if (!RequireManage(context, actor, "kick-cooldown-clear"))
            return;
        if (userId == 0)
        {
            WriteAdminError(context, 400, "invalid_arguments", "A non-zero userId is required.");
            return;
        }
        lock (_kickCooldownMutationLock)
        {
            var record = BeginMutation(
                context,
                actor,
                "kick-cooldown-clear",
                userId.ToString(),
                userId.ToString(),
                out bool replayed
            );
            if (record == null)
                return;
            if (!replayed)
            {
                _admission.ClearKickCooldown(userId);
                _registry!.CompleteAdminOperation(
                    record.OperationId,
                    new Dictionary<string, string> { ["userId"] = userId.ToString() }
                );
            }
            else if (record.State == AdminOperationPhase.Running)
                _registry!.FailAdminOperation(
                    record.OperationId,
                    "clear_interrupted",
                    "Gateway restarted before this clear was confirmed. Refresh the cooldown before submitting a new action."
                );
            WriteOperation(context, record);
        }
    }

    private sealed class PromotionRejectedException(string code, string message)
        : Exception(message)
    {
        public string Code { get; } = code;
    }

    private sealed record NodePromotionChange(ulong SteamId, int Level, long ExpectedRevision);

    private sealed record NodePromotionEntry(ulong SteamId, int Level, long Revision = 0);

    private sealed record NodePromotionSnapshot(NodePromotionEntry[] Entries);

    private sealed record NodeForgetRequest(ulong SteamId);

    private sealed record NodeForgetResult(
        ulong SteamId,
        long IdentityId,
        bool IdentityRemoved,
        bool PromotionRemoved,
        bool RecordRemoved
    );
}
