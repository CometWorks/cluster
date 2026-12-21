using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

internal sealed partial class DirectGateway
{
    private readonly object _playerAccessMutation = new();

    private void AdminSetPlayerAccess(HttpListenerContext context, AdminActor actor)
    {
        if (!RequireManage(context, actor, "player-access"))
            return;
        var update =
            ReadAdminBody<Admin.PlayerAccessPolicy>(context)
            ?? throw new ArgumentException("Player access policy is required.");
        string target = "cluster:" + _registry!.AdminStatus(_clients.Count).ClusterId;
        lock (_playerAccessMutation)
        {
            // Absolute replacement with a monotonic policy revision/time makes duplicate refreshes idempotent.
            try
            {
                _admission.PlayerAccess.Apply(update, target);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine(
                    $"Player access policy could not be persisted: {error.Message}"
                );
                WriteAdminError(
                    context,
                    503,
                    "player_access_persistence_failed",
                    "Gateway could not persist the player access policy."
                );
                return;
            }
            RecheckConnectedPlayerAccess();
            var promotions = new NodeAccessPromotionPolicy(
                update.Enabled ? update.ExpiresAt : DateTimeOffset.UtcNow,
                update.Enabled
                    ? update
                        .Players.Where(p => p.Allowed && p.Confirmed && p.Promotion > 0)
                        .Select(p => new NodeAccessPromotion(p.SteamId, p.Promotion, p.ExpiresAt))
                        .ToArray()
                    : []
            );
            try
            {
                PlayerPromotionCommand(
                    "promotion-access",
                    JsonSerializer.Serialize(promotions),
                    Guid.NewGuid()
                );
            }
            catch (Exception error)
                when (error is InvalidOperationException or IOException or TimeoutException)
            {
                // Admission already has its durable policy. Quasar retries the promotion publication on its next refresh.
                WriteAdminError(
                    context,
                    503,
                    "promotion_not_ready",
                    "Player access admission is applied; World Authority promotion publication is not ready."
                );
                return;
            }
            WriteAdminEnvelope(context, _admission.PlayerAccess.Status);
        }
    }

    internal void RecheckConnectedPlayerAccess()
    {
        foreach (var session in _clients.Values)
            if (
                session.Credential != null
                && session.AccessLobby == null
                && _admission.PlayerAccess.ConfirmedDenial(session.ClientId, DateTimeOffset.UtcNow)
            )
                BeginPlayerAccessGrace(session);
    }

    private void BeginPlayerAccessGrace(ClientSession session)
    {
        if (session.DisconnectReason != null)
            return;
        long deadline =
            Stopwatch.GetTimestamp()
            + (long)(_admission.PlayerAccess.KickDelay.TotalSeconds * Stopwatch.Frequency);
        if (Interlocked.CompareExchange(ref session.PlayerAccessDeadline, deadline, 0) != 0)
            return;
        if (session.Credential == null)
            session.AdmissionState = "AccessPending";
        Console.WriteLine($"Waiting for player authorization for client {session.ClientId}");
    }

    private void ProcessPlayerAccessGrace(ClientSession session, long now)
    {
        lock (_relayAdmissionLock)
        {
            long deadline = Volatile.Read(ref session.PlayerAccessDeadline);
            if (
                session.DisconnectReason != null
                || !_clients.TryGetValue(session.ClientId, out var current)
                || !ReferenceEquals(current, session)
            )
                return;
            bool joining = session.Credential == null;
            var guest = session.AccessLobby;
            if (
                deadline == 0 && guest == null
                || now < session.NextAccessCheck && (deadline == 0 || now < deadline)
            )
                return;
            session.NextAccessCheck = now + Stopwatch.Frequency / 4;
            if (_admission.PlayerAccess.Allows(session.ClientId, DateTimeOffset.UtcNow))
            {
                Interlocked.Exchange(ref session.PlayerAccessDeadline, 0);
                if (guest != null)
                    SetAccessLobby(session, null);
                if (joining)
                    AdmitValidatedClient(session);
                return;
            }

            if (TryEnterAccessLobby(session, joining))
            {
                if (!session.AccessAttachFailed)
                {
                    Interlocked.Exchange(ref session.PlayerAccessDeadline, 0);
                    return;
                }
                if (session.PlayerReady == null)
                    BeginPlayerAdmission(session);
            }

            if (deadline == 0)
                BeginPlayerAccessGrace(session);
            else if (now >= deadline)
            {
                Interlocked.Exchange(ref session.PlayerAccessDeadline, 0);
                if (joining)
                    RejectClient(session, JoinResult.NotInGroup);
                else
                    ForceReconnect(session, "player-access-revoked");
            }
        }
    }

    private bool TryEnterAccessLobby(ClientSession session, bool joining)
    {
        if (_registry?.ResolveAccessLobby(session.ClientId) is not { } lobby)
            return false;
        long grid = lobby.Anchor.GridId;
        bool? awaitCharacter = null;
        if (joining)
        {
            // Reclaim a saved character on its owner before co-location moves it to the station.
            var join = _registry.ResolveAccessLobbyJoin(
                session.ClientId,
                lobby.Route,
                grid,
                probe => GuestHomePresent(session, probe)
            );
            if (join == null)
                return false;
            var route = join.Value.Route;
            awaitCharacter = join.Value.AwaitCharacter;
            session.RegistryRoute = route;
            session.RegistryRouteValidated = false;
            session.BackendEndpoint = EndpointParser.Parse(
                route.Endpoint,
                DirectTransportConstants.DefaultPort
            );
            session.RouteDeferred = null;
        }
        else if (!_registry.CanHostAccessLobby(session.BackendEndpoint, grid))
            return false;

        if (
            !session.BackendEndpoint.Equals(
                EndpointParser.Parse(lobby.Route.Endpoint, DirectTransportConstants.DefaultPort)
            )
        )
        {
            lock (_teleportIntents)
                _teleportIntents[session.ClientId] = DateTimeOffset.UtcNow;
        }
        if (
            session.AccessLobby?.GridId != grid
            || session.AccessLobby.MoveRevision != lobby.Anchor.MoveRevision
        )
        {
            var point = lobby.Landing;
            SetAccessLobby(
                session,
                new(
                    grid,
                    point.X,
                    point.Y,
                    point.Z,
                    awaitCharacter
                        ?? session.AccessLobby?.AwaitExistingCharacter
                        ?? _registry.HasAccessLobbyCharacterHome(session.ClientId),
                    lobby.Anchor.MoveRevision
                )
            );
        }
        if (joining)
            AdmitValidatedClient(session);
        return true;
    }

    // The admission loop holds the relay lock. Poll one asynchronous owner check per join,
    // retrying an inconclusive answer on the normal grace-period cadence.
    private bool? GuestHomePresent(ClientSession session, GuestHomeProbe probe)
    {
        if (session.GuestHomeCheck is { } check)
        {
            if (!check.Result.IsCompleted)
                return null;
            session.GuestHomeCheck = null;
            if (check.Probe == probe)
                return check.Result.GetAwaiter().GetResult();
        }
        session.GuestHomeCheck = (probe, ProbeGuestHome(probe));
        return null;
    }

    private async Task<bool?> ProbeGuestHome(GuestHomeProbe probe)
    {
        try
        {
            var reply = await SendLobbyRequest(
                probe.Control,
                new
                {
                    mode = "guest-home",
                    probe.Route.Node,
                    probe.Route.Epoch,
                    probe.Route.Partition,
                    probe.Route.Generation,
                    probe.Unit,
                    probe.UnitEpoch,
                    character = probe.Home.Entity,
                    identity = probe.Home.Identity,
                }
            );
            return reply.Status switch
            {
                "living" => true,
                "absent" => false,
                _ => null,
            };
        }
        catch (Exception error)
            when (error
                    is HttpRequestException
                        or TaskCanceledException
                        or JsonException
                        or InvalidDataException
            )
        {
            return null;
        }
    }

    private void SetAccessLobby(ClientSession session, PlayerAccessLobby? lobby)
    {
        lock (session.RelayLock)
        {
            session.AccessBindingRevision = ++session.BindingRevision;
            session.AccessAttachFailed = false;
            session.AccessLobby = lobby;
            // A grant can arrive after choosing the lobby owner but before the first AttachAck.
            // That owner is a valid ordinary backend for this fresh session.
            if (lobby == null && !session.RegistryRouteValidated)
                session.RegistryRoute = null;
            if (session.PlayerReady != null)
                session.AdmissionState = "Attaching";
        }
        PushRouting(session);
        if (session.PlayerReady != null)
            RetryPlayerAttach(session);
        else if (session.Credential != null)
            BeginPlayerAdmission(session);
    }

    private sealed record NodeAccessPromotionPolicy(
        DateTimeOffset ExpiresAt,
        NodeAccessPromotion[] Players
    );

    private sealed record NodeAccessPromotion(ulong SteamId, int Level, DateTimeOffset ExpiresAt);
}
