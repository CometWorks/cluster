using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Sandbox;
using Sandbox.Game.Contracts;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.GameSystems.BankingAndCurrency;
using Sandbox.Game.Screens.Helpers;
using Sandbox.Game.SessionComponents;
using Sandbox.Game.World;
using VRage.Game.ObjectBuilders.Components;
using VRage.Game.ObjectBuilders.Components.Contracts;
using VRage.Library.Utils;
using VRage.ObjectBuilder;
using VRage.ObjectBuilders.Private;

namespace ClusterPlugin;

/// <summary>
/// SE1-0247, WorldAuthority.md §6.3: the World Authority keeps the accepted contracts.
/// <para>
/// A player accepting at a block first reserves the offer and a contract slot at the World Authority. While its
/// save is pending the node keeps simulating. Vanilla validates the offer and grants it on the game thread once
/// the reservation is durable. The origin confirms or releases the reservation in the background. After a restart
/// the deposit journal identifies the grants to confirm, including those with zero collateral.
/// </para>
/// <para>
/// Its own <see cref="MySessionComponentContractSystem"/> is the ledger: activation on a regular node hands the
/// contract over (<c>Accept</c>, refused for a contract already accepted or over the player's limit), and the
/// global save keeps it with the rest of the checkpoint, so it outlives the node it was accepted on and a World
/// Authority restart. A terminal transition is admitted only while the World Authority still holds the contract
/// as Active, and admitting it removes it, so it is settled once however many nodes hold a copy.
/// </para>
/// <para>
/// The ids it settled are kept with the global save too (the newest <see cref="SettledIdsKept"/>), and an offer
/// with one of them is refused at acceptance: a unit rolled back to a save from before the acceptance
/// carries the offer again in its block's entry (F30, #1272). The node that asked removes that offer.
/// </para>
/// <para>
/// Every regular node holds a replica of the accepted contracts (published here, about once a second when they
/// change): the player sees them and can finish or abandon one at any contract block, on any node. A replica is
/// a plain copy of the builder; the instance the accepting node activated keeps its subscriptions and is updated
/// in place. Condition and owner changes go back to the World Authority (<c>Update</c>).
/// </para>
/// <para>
/// Money: payouts already go through the banking ledger. The one leg that depends on where the transition runs
/// is a player-made contract's refund on Fail, which vanilla pays to the owner of the start block it finds
/// locally. Away from that block (a timeout at the World Authority, an abandon at another node) the World
/// Authority pays the owner recorded at acceptance instead; a really destroyed block clears that owner, as the
/// vanilla lookup would fail.
/// </para>
/// <para>
/// Mod API callbacks (<c>OnContractAcquired/Failed/Succeeded</c>) are delegates of the mod instance on the node
/// that posted the contract. They are taken off the offer there and fired there, from the published ledger,
/// wherever the transition ran: exactly once, a frame or two after vanilla would. The session component's
/// Custom* events fire where the transition runs.
/// </para>
/// <para>
/// Not covered yet: contract types that watch entities (find, repair, escort, salvage, grid hauling, bounties)
/// are not updated anywhere in a cluster. The World Authority holds no entities and skips their update
/// (<c>ClusterEntityContractUpdates</c>), and regular nodes run no contract updates.
/// </para>
/// </summary>
internal static partial class ContractLedger
{
    internal const string Subsystem = "contracts";
    private const string AlreadySettled = "already settled";
    private const string Unsupported = "unsupported by the World Authority";
    private const int SettlementsKept = 256;
    private const int SettledIdsKept = 16384;
    private const double PublishCheckMilliseconds = 1000;
    private const double RefreshMilliseconds = 30000;
    private const double AcceptGraceMilliseconds = 30000;
    private const double UnansweredRetryMilliseconds = 15000;

    private static readonly object Sync = new();

    // World Authority: start block, its owner and the accepting player of each accepted contract, from acceptance.
    private static readonly Dictionary<long, Acceptance> Accepted = new();

    // Settlement probes (negative ids, never registered): the first settlement wins.
    private static readonly HashSet<long> ProbesSettled = new();
    private static readonly List<Settlement> Settlements = new();

    // Every role: ids of settled contracts, oldest first. The World Authority's are persisted and refuse a stale
    // offer's acceptance; a regular node's come from the snapshots and keep a stale offer from being adopted.
    private static readonly HashSet<long> SettledIds = new();
    private static readonly Queue<long> SettledOrder = new();
    private static string m_snapshot;
    private static string m_signature;
    private static double m_nextCheck;
    private static double m_nextRefresh;

    // Every role: mod API callbacks of the offers posted on this node.
    private static readonly Dictionary<long, Callbacks> PostedCallbacks = new();

    // Regular node: contracts accepted here that no snapshot listed yet.
    private static readonly Dictionary<long, double> AcceptedHere = new();

    // Regular node, game thread: offers that an active copy from a snapshot replaced, until the contract settles.
    private static readonly Dictionary<
        long,
        (MySessionComponentContractSystem System, MyContract Offer)
    > Displaced = new();

    // Regular node: settlements sent from here that got no answer, by contract (#1271). The World Authority may have
    // admitted one, so the contract is kept here and the transition runs again under the same operation, whose
    // stored result the World Authority's command ledger replays.
    private static readonly Dictionary<long, Unanswered> UnansweredSettlements = new();
    private static double m_nextUnansweredRetry;

    internal sealed record Acceptance(
        long Id,
        long Block,
        long BlockOwner,
        long Player,
        Guid Operation = default,
        long Granted = 0 // SE-1923: cluster time of the grant on the accepting node; 0 before SE-1923
    );

    internal sealed record Settlement(long Id, string Kind, long Player);

    private sealed record Request(
        string Kind,
        long ContractId,
        string Contract = null,
        long Player = 0,
        long Block = 0,
        long BlockOwner = 0,
        bool BlockHere = false,
        bool PunishOwner = true,
        long FirstOwner = 0,
        long[] Owners = null,
        bool ConditionFinished = false,
        Guid AcceptanceOperation = default,
        long Granted = 0,
        // SE-2499: a settlement's own operation and the asking node's Registry epoch, for the World Authority's replay.
        Guid Operation = default,
        long Epoch = 0,
        // On "Confirm": the blocking store payment that took the deposit. Left out when empty, so a request sent again
        // after an update keeps its payload.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] Guid Deposit =
            default
    );

    private sealed record Result(bool Success, string Reason = null);

    // Granted: SE-1923, the acceptance times of the active contracts (cluster milliseconds).
    private sealed record Snapshot(
        string Contracts,
        Settlement[] Settled,
        Dictionary<long, long> Granted = null,
        Orphan[] Orphans = null // SE-2499
    );

    private sealed record Reservation(
        string Origin,
        Request Offer,
        long[] Owners,
        DateTime ReservedUtc = default
    );

    private static readonly Dictionary<long, Reservation> Reservations = new();

    private sealed record Record(
        Acceptance[] Accepted,
        long[] Settled,
        Reservation[] Reserved = null,
        Admitted[] AwaitingEnd = null // SE-2499
    );

    // Contract: the builder at the head of the transition (SE-2334), to run it again after a restart.
    private sealed record Unanswered(
        string Kind,
        Guid Operation,
        string Payload,
        bool PunishOwner,
        string Contract = null
    );

    private sealed class Callbacks
    {
        public Action<long> Acquired;
        public Action Failed;
        public Action Succeeded;
        public bool AcquiredFired;
    }

    private static bool RegularNode =>
        ClusterRuntime.IsClustered && !ClusterRuntime.IsWorldAuthority;

    private static MySessionComponentContractSystem System =>
        MySession.Static?.GetComponent<MySessionComponentContractSystem>();

    public static void Install()
    {
        MyContractSeams.ClusterAccept = Accept;
        MyContractSeams.ClusterWithdraw = Withdraw;
        MyContractSeams.ClusterTrySettle = TrySettle;
        MyContractSeams.ClusterSettleBegin = SettleBegin;
        MyContractSeams.ClusterSettleEnd = SettleEnd;
        MyContractSeams.ClusterChanged = Changed;
        MyContractSeams.ClusterPosted = Posted;
        MyContractSeams.ClusterRemoveContractGps = RemoveContractGps;
        MyContractSeams.ClusterEntityContractUpdates = () =>
            !ClusterRuntime.IsClustered || !ClusterRuntime.IsWorldAuthority;
        GlobalStateChannel.RegisterCommandHandler(Subsystem, HandleCommand, durable: true);
        GlobalCommandLedger.Pinned = PinnedResult;
        GlobalStateChannel.RegisterAuthorityHandler(Subsystem, HandleRequest);
        GlobalStateChannel.RegisterReplicaHandler(Subsystem, Apply);
        GlobalStateChannel.RegisterSnapshot(Subsystem, CurrentSnapshot, Apply);
    }

    // ---- seams, on the node running the vanilla code (game thread) ----

    private static bool Accept(MyContract contract, long playerId, Guid operation)
    {
        if (!ClusterRuntime.IsClustered || contract.Id <= 0)
            return true;
        long blockOwner =
            (MyEntities.GetEntityById(contract.StartBlock) as MyCubeBlock)?.OwnerId ?? 0;
        if (ClusterRuntime.IsWorldAuthority)
        {
            lock (Sync)
                if (
                    Reservations.TryGetValue(contract.Id, out var reserved) && !Expired(reserved)
                    || contract
                        .Owners.Append(playerId)
                        .Any(owner =>
                            MySession.Static.Players.TryGetIdentity(owner) is MyIdentity identity
                            && AtLimit(identity)
                        )
                )
                    return false;
            // The World Authority's own activation (a station contract a mod accepts there) is vanilla already.
            lock (Sync)
                Accepted[contract.Id] = new Acceptance(
                    contract.Id,
                    contract.StartBlock,
                    blockOwner,
                    playerId,
                    operation
                );
            return true;
        }
        if (WaOutbox.Enabled) // SE-2201
            return AcceptAsync(contract, playerId, blockOwner, operation);
        // SE-1923: vanilla grants a courier's package right after this, on this thread, so no save is captured between.
        Result result = Send(
            AcceptRequest(contract, playerId, blockOwner, operation) with
            {
                Granted = ClusterRuntime.CatalogClusterMilliseconds(),
            },
            operation
        );
        if (result?.Success != true)
        {
            Console.WriteLine(
                "[ClusterPlugin] contract_accept_refused id="
                    + contract.Id
                    + " player="
                    + playerId
                    + " reason="
                    + (result?.Reason ?? "no answer")
            );
            // Unanswered, the World Authority may have taken it all the same.
            if (result == null)
                Send(new Request("Withdraw", contract.Id, AcceptanceOperation: operation));
            // A stale offer: the block's entry stops carrying it at the next save (ContractOffers.Saving).
            else if (result.Reason == AlreadySettled)
            {
                lock (Sync)
                    Remember(contract.Id);
                System?.RemoveInactiveContract(contract.Id);
            }
            return false;
        }
        lock (Sync)
            AcceptedHere[contract.Id] = ClusterRuntime.LocalMilliseconds;
        return true;
    }

    /// <summary>
    /// SE-2201: a non-player activation (a mod, station code) decided on this node, the World Authority asked from the
    /// outbox. A contract this node knows as settled is refused at once, as the WA would. Any other refusal comes a round
    /// trip later: the active copy goes and the offer comes back here, as the WA's withdrawal does it (SE-1925), and the
    /// deposit vanilla took goes back to its payer.
    /// </summary>
    private static bool AcceptAsync(
        MyContract contract,
        long playerId,
        long blockOwner,
        Guid operation
    )
    {
        lock (Sync)
            if (SettledIds.Contains(contract.Id))
            {
                Console.WriteLine(
                    "[ClusterPlugin] contract_accept_refused id="
                        + contract.Id
                        + " player="
                        + playerId
                        + " reason="
                        + AlreadySettled
                );
                System?.RemoveInactiveContract(contract.Id);
                return false;
            }
        // SE-1923: the grant time is taken here, on the accepting thread, as on the synchronous path.
        Request request = AcceptRequest(contract, playerId, blockOwner, operation) with
        {
            Granted = ClusterRuntime.CatalogClusterMilliseconds(),
        };
        long payer = contract.Owners.Count > 0 ? contract.Owners[0] : playerId;
        long deposit = Math.Max(0, contract.StartingDeposit);
        long id = contract.Id;
        lock (Sync)
            AcceptedHere[id] = ClusterRuntime.LocalMilliseconds;
        string payload = JsonSerializer.Serialize(request);
        WaOutbox.Enqueue(
            Subsystem,
            () =>
            {
                Result result = WaOutbox.Answer(
                    Subsystem,
                    () =>
                        Send(request, operation, payload)
                        ?? throw new TimeoutException("contract ledger unanswered")
                );
                if (result.Success)
                    return;
                MySandboxGame.Static?.Invoke(
                    () => AcceptRefused(id, playerId, payer, deposit, result.Reason),
                    "ClusterPlugin contract accept refused"
                );
            }
        );
        return true;
    }

    private static void AcceptRefused(long id, long player, long payer, long deposit, string reason)
    {
        lock (Sync)
        {
            AcceptedHere.Remove(id);
            if (reason == AlreadySettled)
                Remember(id);
        }
        MySessionComponentContractSystem system = System;
        bool restored = false;
        if (
            system != null
            && system.m_activeContracts.TryGetValue(id, out MyContract contract)
            && contract.State == MyContractStateEnum.Active
        )
        {
            system.RemoveActiveContract(id);
            if (reason != AlreadySettled && !system.m_inactiveContracts.ContainsKey(id))
            {
                MyObjectBuilder_Contract offer = contract.GetObjectBuilder();
                offer.State = MyContractStateEnum.Inactive;
                int acceptor = offer.Owners.LastIndexOf(player);
                if (acceptor >= 0)
                    offer.Owners.RemoveAt(acceptor);
                system.AddContract(MyContractFactory.CreateInstance(offer));
                restored = true;
            }
        }
        Console.WriteLine(
            "[ClusterPlugin] contract_accept_refused id="
                + id
                + " player="
                + player
                + " reason="
                + reason
                + " async=true offer_restored="
                + (restored ? "true" : "false")
                + " deposit_refund="
                + deposit
        );
        if (deposit > 0)
            MyBankingSystem.ChangeBalance(payer, deposit);
    }

    private static Request AcceptRequest(
        MyContract contract,
        long playerId,
        long blockOwner,
        Guid operation
    )
    {
        MyObjectBuilder_Contract builder = contract.GetObjectBuilder();
        builder.State = MyContractStateEnum.Active;
        builder.Owners = new MySerializableList<long>(contract.Owners.Append(playerId));
        return new Request(
            "Accept",
            contract.Id,
            Serialize(new[] { builder }),
            playerId,
            contract.StartBlock,
            blockOwner,
            AcceptanceOperation: operation
        );
    }

    private static void Withdraw(long contractId, Guid operation)
    {
        if (!ClusterRuntime.IsClustered || contractId <= 0)
            return;
        if (ClusterRuntime.IsWorldAuthority)
        {
            lock (Sync)
                if (
                    Accepted.TryGetValue(contractId, out var accepted)
                    && accepted.Operation == operation
                )
                    Accepted.Remove(contractId);
            return;
        }
        lock (Sync)
            AcceptedHere.Remove(contractId);
        var withdraw = new Request("Withdraw", contractId, AcceptanceOperation: operation);
        if (WaOutbox.Enabled)
            WaOutbox.Enqueue(Subsystem, () => SendUntilAnswered(withdraw)); // SE-2193
        else
            Send(withdraw);
    }

    /// <summary>SE-2193, outbox worker: <see cref="Send"/> under one operation until the World Authority answers.</summary>
    private static Result SendUntilAnswered(Request request)
    {
        Guid operation = Guid.NewGuid();
        return WaOutbox.Answer(
            Subsystem,
            () =>
                Send(request, operation, null)
                ?? throw new TimeoutException("contract ledger unanswered")
        );
    }

    private static bool TrySettle(MyContract contract, string kind, bool punishOwner)
    {
        if (!ClusterRuntime.IsClustered)
            return true;
        var request = new Request(
            kind,
            contract.Id,
            BlockHere: MyEntities.GetEntityById(contract.StartBlock) is MyCubeBlock,
            PunishOwner: punishOwner,
            FirstOwner: contract.Owners.Count > 0 ? contract.Owners[0] : 0,
            Owners: contract.Owners.ToArray()
        );
        // The World Authority settles its own transitions (the timeout sweep) in place.
        if (ClusterRuntime.IsWorldAuthority)
            return Settle(request, "wa", ranHere: true).Success;
        Unanswered unanswered;
        lock (Sync)
            UnansweredSettlements.TryGetValue(contract.Id, out unanswered);
        // SE-2209: no game-thread wait; a settlement left unanswered by the blocking path still finishes there first.
        if (unanswered == null && AsyncSettle)
            return TrySettleAsync(contract, kind, request);
        // An earlier settlement of this contract is still unanswered: only that one may run, under its own operation.
        if (unanswered != null && unanswered.Kind != kind)
        {
            Console.WriteLine(
                "[ClusterPlugin] contract_settle_deferred id="
                    + contract.Id
                    + " kind="
                    + kind
                    + " unanswered="
                    + unanswered.Kind
            );
            return false;
        }
        bool again = unanswered != null;
        // The same request again (the start block may have moved since), so the World Authority's ledger replays it.
        if (!again)
        {
            Guid operation = Guid.NewGuid();
            string builder = Serialize(new[] { contract.GetObjectBuilder() });
            // SE-2499: the builder, operation and epoch let the World Authority have it replayed elsewhere if this
            // node dies and does not come back on its data root.
            request = request with
            {
                Contract = builder,
                Operation = operation,
                Epoch = ClusterRuntime.RegistryNodeEpoch,
            };
            unanswered = new Unanswered(
                kind,
                operation,
                JsonSerializer.Serialize(request),
                punishOwner,
                builder
            );
            // SE-2334: before the World Authority can admit it, so a crash of this node cannot lose an admitted one.
            StorePaymentJournal.OpenSettlement(
                unanswered.Operation,
                unanswered.Payload,
                unanswered.Contract
            );
        }
        Result result = Send(request, unanswered.Operation, unanswered.Payload);
        lock (Sync)
        {
            // No authority answer means no settlement here yet: the contract stays Active and nothing is paid twice.
            // The World Authority may have admitted it all the same, so it is asked again until it answers.
            if (result == null)
                UnansweredSettlements[contract.Id] = unanswered;
            else
                UnansweredSettlements.Remove(contract.Id);
        }
        if (result?.Success == true)
            t_settle = new SettleScope(contract.Id, unanswered.Operation); // closed by SettleEnd
        else if (result != null)
            StorePaymentJournal.Close(unanswered.Operation);
        if (again && result != null)
            Console.WriteLine(
                "[ClusterPlugin] contract_settle_answered id="
                    + contract.Id
                    + " kind="
                    + kind
                    + " success="
                    + result.Success
                    + (result.Reason == null ? "" : " reason=" + result.Reason)
            );
        return result?.Success == true;
    }

    private static void Changed(MyContract contract)
    {
        if (!RegularNode || contract.Id <= 0 || contract.State != MyContractStateEnum.Active)
            return;
        GlobalStateChannel.SendRequest(
            Subsystem,
            JsonSerializer.Serialize(
                new Request(
                    "Update",
                    contract.Id,
                    Owners: contract.Owners.ToArray(),
                    ConditionFinished: contract.ContractCondition?.IsFinished == true
                )
            )
        );
    }

    private static void Posted(MySessionComponentContractSystem system, long contractId)
    {
        if (
            !ClusterRuntime.IsClustered
            || !system.m_inactiveContracts.TryGetValue(contractId, out MyContract contract)
        )
            return;
        if (
            contract.OnContractAcquired == null
            && contract.OnContractFailed == null
            && contract.OnContractSucceeded == null
        )
            return;
        lock (Sync)
            PostedCallbacks[contractId] = new Callbacks
            {
                Acquired = contract.OnContractAcquired,
                Failed = contract.OnContractFailed,
                Succeeded = contract.OnContractSucceeded,
            };
        contract.OnContractAcquired = null;
        contract.OnContractFailed = null;
        contract.OnContractSucceeded = null;
    }

    /// <summary>
    /// Vanilla's RemoveAllContractGpsForPlayer, once over the entries: deletes and modifies only travel to the World
    /// Authority from a regular node, so vanilla's loop until none is left locally would never end. The World
    /// Authority's published GPS table removes them here afterwards.
    /// </summary>
    private static bool RemoveContractGps(MyContract contract, long identityId)
    {
        if (
            !RegularNode
            || !MySession.Static.Gpss.m_playerGpss.TryGetValue(identityId, out var entries)
        )
            return false;
        foreach (MyGps gps in entries.Values.Where(gps => gps.ContractId == contract.Id).ToArray())
        {
            long other = contract.FindContractNeedingSameGps(identityId, gps.Hash);
            if (other != 0)
            {
                gps.ContractId = other;
                MySession.Static.Gpss.SendModifyGpsRequest(identityId, gps);
            }
            else
                MySession.Static.Gpss.SendDeleteGpsRequest(identityId, gps.Hash);
        }
        return true;
    }

    /// <summary>A contract block really destroyed (not a cluster close): no refund to its owner any more.</summary>
    internal static void BlockGone(long blockId)
    {
        if (!RegularNode || MySession.Static?.IsUnloading != false)
            return;
        GlobalStateChannel.SendRequest(
            Subsystem,
            JsonSerializer.Serialize(new Request("BlockGone", 0, Block: blockId))
        );
    }

    /// <summary>
    /// One command, sent at most twice under one operation id. Null when unanswered: a settlement then stays in
    /// <see cref="UnansweredSettlements"/> and is sent again under the same operation until it is answered.
    /// </summary>
    private static Result Send(Request request, Guid operation = default, string payload = null)
    {
        if (operation == Guid.Empty)
            operation = Guid.NewGuid();
        payload ??= JsonSerializer.Serialize(request);
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return JsonSerializer.Deserialize<Result>(
                        GlobalStateChannel.SendCommand(Subsystem, payload, operation)
                    ) ?? throw new InvalidOperationException("Invalid contract ledger result");
            }
            catch (InvalidOperationException exception)
                when (exception.Message == "Invalid contract ledger request " + request.Kind)
            {
                // An older World Authority, during a mixed-version deploy, does not know this kind. Asking again
                // gets the same answer, so a player reservation would wait forever.
                Console.WriteLine(
                    "[ClusterPlugin] contract_ledger_unsupported kind="
                        + request.Kind
                        + " id="
                        + request.ContractId
                );
                return new Result(false, Unsupported);
            }
            catch (Exception exception)
            {
                Console.WriteLine(
                    "[ClusterPlugin] contract_ledger_unanswered kind="
                        + request.Kind
                        + " id="
                        + request.ContractId
                        + " attempt="
                        + attempt
                        + " error="
                        + SecretRedactor.Redact(exception.Message)
                );
                if (attempt == 2)
                    return null;
            }
        }
    }

    // ---- World Authority ----

    private static string HandleCommand(string origin, string payload)
    {
        Request request =
            JsonSerializer.Deserialize<Request>(payload)
            ?? throw new InvalidOperationException("Invalid contract ledger request");
        MySandboxGame game =
            MySandboxGame.Static
            ?? throw new InvalidOperationException("The World Authority game is unavailable");
        if (Thread.CurrentThread == game.UpdateThread)
            return JsonSerializer.Serialize(Execute(origin, request));
        var completion = new TaskCompletionSource<Result>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        game.Invoke(
            () =>
            {
                try
                {
                    completion.SetResult(Execute(origin, request));
                }
                catch (Exception exception)
                {
                    completion.SetException(exception);
                }
            },
            "ClusterPlugin contract ledger"
        );
        return JsonSerializer.Serialize(completion.Task.GetAwaiter().GetResult());
    }

    // Fire-and-forget: Update and BlockGone.
    private static void HandleRequest(string origin, string payload)
    {
        Request request =
            JsonSerializer.Deserialize<Request>(payload)
            ?? throw new InvalidOperationException("Invalid contract ledger request");
        MySandboxGame game =
            MySandboxGame.Static
            ?? throw new InvalidOperationException("The World Authority game is unavailable");
        game.Invoke(
            () =>
            {
                try
                {
                    Execute(origin, request);
                }
                catch (Exception exception)
                {
                    Console.WriteLine(
                        "[ClusterPlugin] contract_ledger_failed kind="
                            + request.Kind
                            + " id="
                            + request.ContractId
                            + " origin="
                            + origin
                            + " error="
                            + exception.Message
                    );
                }
            },
            "ClusterPlugin contract ledger"
        );
    }

    private static Result Execute(string origin, Request request)
    {
        if (
            request.Kind is not ("Finish" or "Fail")
            && request.Kind != "BlockGone"
            && request.ContractId <= 0
        )
            throw new InvalidOperationException("Invalid contract ledger request");
        Result result = request.Kind switch
        {
            "Accept" or "Reserve" => AcceptHere(origin, request),
            "Confirm" or "Release" => FinishReservation(origin, request),
            "Withdraw" => WithdrawHere(request.ContractId, request.AcceptanceOperation),
            "Update" => UpdateHere(origin, request),
            "Finish" or "Fail" => Settle(request, origin, ranHere: false),
            "Ended" => Ended(request),
            "BlockGone" => BlockGoneHere(request.Block),
            _ => throw new InvalidOperationException(
                "Invalid contract ledger request " + request.Kind
            ),
        };
        if (request.Kind == "Confirm" && result.Success)
        {
            bool settled;
            lock (Sync)
                settled = SettledIds.Contains(request.ContractId);
            StorePaymentOrphans.Keep(request.Deposit, settled);
        }
        Console.WriteLine(
            "[ClusterPlugin] contract_ledger kind="
                + request.Kind
                + " id="
                + request.ContractId
                + " origin="
                + origin
                + " success="
                + result.Success
                + (result.Reason == null ? "" : " reason=" + result.Reason)
        );
        return result;
    }

    private static Result AcceptHere(string origin, Request request)
    {
        MySessionComponentContractSystem system =
            System ?? throw new InvalidOperationException("No contract system");
        MyObjectBuilder_Contract builder = Parse(request.Contract).SingleOrDefault();
        if (
            builder == null
            || builder.Id != request.ContractId
            || builder.State != MyContractStateEnum.Active
            || builder.Owners == null
            || builder.Owners.Count == 0
        )
            throw new InvalidOperationException("Invalid accepted contract");
        lock (Sync)
            if (Reservations.TryGetValue(builder.Id, out var existing))
            {
                bool same =
                    request.Kind == "Reserve"
                    && existing.Origin == origin
                    && existing.Offer.AcceptanceOperation == request.AcceptanceOperation;
                if (same || !Expired(existing))
                    return new Result(same, "offer reserved");
                // Its origin neither confirmed nor released it in time, for example because it lost its intent folder.
                Reservations.Remove(builder.Id);
                Console.WriteLine(
                    "[ClusterPlugin] contract reservation expired id="
                        + builder.Id
                        + " origin="
                        + existing.Origin
                        + " operation="
                        + existing.Offer.AcceptanceOperation
                );
            }
        if (system.m_activeContracts.ContainsKey(builder.Id))
            return new Result(false, "already accepted");
        lock (Sync)
            if (SettledIds.Contains(builder.Id))
            {
                system.RemoveInactiveContract(builder.Id);
                return new Result(false, AlreadySettled);
            }
        var identities = builder
            .Owners.Select(owner => MySession.Static.Players.TryGetIdentity(owner))
            .ToArray();
        if (identities.Any(identity => identity == null))
            return new Result(false, "unknown owner");
        if (identities.Any(AtLimit))
            return new Result(false, "contract limit");
        if (request.Kind == "Reserve")
        {
            if (request.AcceptanceOperation == Guid.Empty)
                return new Result(false, "missing reservation operation");
            lock (Sync)
                Reservations.Add(
                    builder.Id,
                    new Reservation(origin, request, builder.Owners.ToArray(), DateTime.UtcNow)
                );
            return new Result(true);
        }
        InstallAcceptance(request, builder);
        return new Result(true);
    }

    private static bool AtLimit(MyIdentity identity) =>
        identity.ActiveContracts.Count
            + Reservations.Values.Count(r => !Expired(r) && r.Owners.Contains(identity.IdentityId))
        >= System.GetContractLimitPerPlayer();

    private static bool Expired(Reservation reservation) =>
        DateTime.UtcNow - reservation.ReservedUtc
        > TimeSpan.FromSeconds(ClusterConfig.GetInt("contracts.reservationSeconds"));

    private static Result FinishReservation(string origin, Request request)
    {
        Reservation reserved;
        lock (Sync)
        {
            if (!Reservations.TryGetValue(request.ContractId, out reserved))
            {
                if (request.Kind == "Release" || SettledIds.Contains(request.ContractId))
                    return new Result(true);
                if (Accepted.TryGetValue(request.ContractId, out var accepted))
                    return new Result(
                        accepted.Operation == request.AcceptanceOperation,
                        "different acceptance"
                    );
            }
            else if (
                reserved.Origin != origin
                || reserved.Offer.AcceptanceOperation != request.AcceptanceOperation
            )
                return new Result(request.Kind == "Release", "different reservation");
        }
        if (reserved == null)
            return LateConfirm(origin, request);
        if (request.Kind == "Confirm")
            InstallAcceptance(
                reserved.Offer with
                {
                    Granted = request.Granted,
                },
                Parse(reserved.Offer.Contract).Single()
            );
        lock (Sync)
            Reservations.Remove(request.ContractId);
        return new Result(true);
    }

    // The reservation expired and gave way. Nobody has taken the offer since, so the origin's grant still stands.
    private static Result LateConfirm(string origin, Request request)
    {
        if (request.Contract == null)
            return new Result(false, "no reservation");
        if (System.m_activeContracts.ContainsKey(request.ContractId))
            return new Result(false, "already accepted");
        InstallAcceptance(request, Parse(request.Contract).Single());
        Console.WriteLine(
            "[ClusterPlugin] contract confirmed after its reservation expired id="
                + request.ContractId
                + " origin="
                + origin
        );
        return new Result(true);
    }

    // A settlement or update from the origin means its player already holds the grant, so the pending
    // confirmation can only succeed. Installing it now keeps the request from being refused meanwhile.
    private static void InstallPendingGrant(string origin, long contractId)
    {
        Reservation reserved;
        lock (Sync)
            if (!Reservations.TryGetValue(contractId, out reserved) || reserved.Origin != origin)
                return;
        InstallAcceptance(reserved.Offer, Parse(reserved.Offer.Contract).Single());
        lock (Sync)
            Reservations.Remove(contractId);
        Console.WriteLine(
            "[ClusterPlugin] contract installed ahead of its confirmation id="
                + contractId
                + " origin="
                + origin
        );
    }

    private static void InstallAcceptance(Request request, MyObjectBuilder_Contract builder)
    {
        var system = System;
        system.RemoveInactiveContract(builder.Id); // the offer this World Authority loaded with the world
        system.AddContract(MyContractFactory.CreateInstance(builder));
        foreach (long owner in builder.Owners)
            if (
                MySession.Static.Players.TryGetIdentity(owner) is MyIdentity identity
                && !identity.ActiveContracts.Contains(builder.Id)
            )
                identity.ActiveContracts.Add(builder.Id);
        lock (Sync)
            Accepted[builder.Id] = new Acceptance(
                builder.Id,
                request.Block,
                request.BlockOwner,
                request.Player,
                request.AcceptanceOperation,
                // Unknown (a confirmation recovered from the intent file, a grant installed ahead of it): now, which is
                // after the grant. A late time can only restore a package the save already had.
                request.Granted != 0
                    ? request.Granted
                    : ClusterRuntime.CatalogClusterMilliseconds()
            );
    }

    private static Result WithdrawHere(long contractId, Guid operation)
    {
        // Both the acceptance and its refusal may lose their replies. Only the winning attempt can undo it.
        Acceptance accepted;
        lock (Sync)
            if (!Accepted.TryGetValue(contractId, out accepted) || accepted.Operation != operation)
                return new Result(false, "different acceptance");
        MySessionComponentContractSystem system =
            System ?? throw new InvalidOperationException("No contract system");
        if (
            !system.m_activeContracts.TryGetValue(contractId, out MyContract contract)
            || contract.State != MyContractStateEnum.Active
        )
            return new Result(false, "not an active contract");
        Forget(system, contract);
        // SE-1925: nothing was settled, so the offer comes back as it was before the acceptance. The regular
        // nodes restore theirs in Apply.
        MyObjectBuilder_Contract offer = contract.GetObjectBuilder();
        offer.State = MyContractStateEnum.Inactive;
        int acceptor = offer.Owners.LastIndexOf(accepted.Player);
        if (acceptor >= 0)
            offer.Owners.RemoveAt(acceptor);
        system.AddContract(MyContractFactory.CreateInstance(offer));
        return new Result(true);
    }

    private static Result UpdateHere(string origin, Request request)
    {
        InstallPendingGrant(origin, request.ContractId);
        MySessionComponentContractSystem system =
            System ?? throw new InvalidOperationException("No contract system");
        if (
            !system.m_activeContracts.TryGetValue(request.ContractId, out MyContract contract)
            || contract.State != MyContractStateEnum.Active
        )
            return new Result(false, "not an active contract");
        if (request.Owners != null)
            SetOwners(contract, request.Owners);
        if (request.ConditionFinished)
            FinishCondition(contract);
        return new Result(true);
    }

    private static Result BlockGoneHere(long blockId)
    {
        lock (Sync)
        {
            foreach (
                Acceptance acceptance in Accepted
                    .Values.Where(acceptance =>
                        acceptance.Block == blockId && acceptance.BlockOwner != 0
                    )
                    .ToArray()
            )
                Accepted[acceptance.Id] = acceptance with { BlockOwner = 0 };
            foreach (
                var reserved in Reservations
                    .Values.Where(r => r.Offer.Block == blockId && r.Offer.BlockOwner != 0)
                    .ToArray()
            )
                Reservations[reserved.Offer.ContractId] = reserved with
                {
                    Offer = reserved.Offer with { BlockOwner = 0 },
                };
        }
        return new Result(true);
    }

    /// <summary>Admits the terminal transition of an accepted contract once. Game thread of the World Authority.</summary>
    private static Result Settle(Request request, string origin, bool ranHere)
    {
        long id = request.ContractId;
        if (id < 0)
            lock (Sync)
                return new Result(ProbesSettled.Add(id), "probe");
        MySessionComponentContractSystem system =
            System ?? throw new InvalidOperationException("No contract system");
        if (!ranHere)
            InstallPendingGrant(origin, id);
        if (
            !system.m_activeContracts.TryGetValue(id, out MyContract contract)
            || contract.State != MyContractStateEnum.Active
        )
            return new Result(false, "not an active contract");
        Acceptance acceptance;
        lock (Sync)
            Accepted.TryGetValue(id, out acceptance);
        // SE-2335: the transition that pays runs on the asking node, on its copy. A copy that names none of the
        // contract's owners here is one whose acceptance lost (two nodes held the same offer) or one this World Authority
        // lost in a crash before its save; settling it would finish or fail another player's contract.
        if (!ranHere && !NamesOwner(request, contract, acceptance))
            return new Result(false, "another owner's copy");
        if (request.Kind == "Fail" && contract.IsPlayerMade && !request.BlockHere)
            RefundAway(contract, acceptance, request);
        long player = acceptance?.Player ?? request.FirstOwner;
        // A transition that runs on a regular node finishes there; this ledger only lets go of the contract, and keeps
        // the settlement until the node reports the end (SE-2499).
        if (!ranHere)
        {
            Forget(system, contract);
            AwaitEnd(request, origin);
        }
        else
            lock (Sync)
                Accepted.Remove(id);
        lock (Sync)
        {
            Settlements.Add(new Settlement(id, request.Kind, player));
            if (Settlements.Count > SettlementsKept)
                Settlements.RemoveAt(0);
            Remember(id);
        }
        m_signature = null;
        Console.WriteLine(
            "[ClusterPlugin] contract_settle id="
                + id
                + " kind="
                + request.Kind
                + " origin="
                + origin
                + " admitted=True"
        );
        return new Result(true);
    }

    /// <summary>
    /// SE-2335: whether the settling node's copy names the WA's acceptor or one of the owners the WA holds (a share
    /// reaches it as an Update). A request journaled before the copy's owners were sent carries only the first.
    /// </summary>
    private static bool NamesOwner(Request request, MyContract contract, Acceptance acceptance)
    {
        long[] copy =
            request.Owners
            ?? (request.FirstOwner != 0 ? new[] { request.FirstOwner } : Array.Empty<long>());
        if (copy.Length == 0 || acceptance == null && contract.Owners.Count == 0)
            return true;
        return copy.Any(owner => owner == acceptance?.Player || contract.Owners.Contains(owner));
    }

    /// <summary>Vanilla Fail's refund of a player-made contract, paid here when the start block is not where Fail runs.</summary>
    private static void RefundAway(MyContract contract, Acceptance acceptance, Request request)
    {
        long owner = acceptance?.BlockOwner ?? 0;
        if (owner == 0)
        {
            Console.WriteLine(
                "[ClusterPlugin] contract_refund_skipped id="
                    + contract.Id
                    + " reason="
                    + (
                        acceptance == null
                            ? "not accepted through the ledger"
                            : "start block destroyed"
                    )
            );
            return;
        }
        long deposit = 0;
        if (contract.StartingDeposit > 0)
        {
            if (request.PunishOwner)
                MyBankingSystem.ChangeBalance(owner, deposit = contract.StartingDeposit);
            else if (request.FirstOwner != 0)
                MyBankingSystem.ChangeBalance(request.FirstOwner, contract.StartingDeposit);
        }
        if (contract.RewardMoney > 0)
            MyBankingSystem.ChangeBalance(owner, contract.RewardMoney);
        Console.WriteLine(
            "[ClusterPlugin] contract_refund id="
                + contract.Id
                + " owner="
                + owner
                + " reward="
                + contract.RewardMoney
                + " deposit="
                + deposit
        );
    }

    private static void Forget(MySessionComponentContractSystem system, MyContract contract)
    {
        system.RemoveActiveContract(contract.Id);
        foreach (long owner in contract.Owners)
            MySession.Static.Players.TryGetIdentity(owner)?.ActiveContracts.Remove(contract.Id);
        lock (Sync)
            Accepted.Remove(contract.Id);
        m_signature = null;
    }

    private static void SetOwners(MyContract contract, IReadOnlyCollection<long> owners)
    {
        if (contract.Owners.SequenceEqual(owners))
            return;
        foreach (long left in contract.Owners.Except(owners))
            MySession.Static.Players.TryGetIdentity(left)?.ActiveContracts.Remove(contract.Id);
        foreach (long joined in owners.Except(contract.Owners))
        {
            MyIdentity identity = MySession.Static.Players.TryGetIdentity(joined);
            if (identity != null && !identity.ActiveContracts.Contains(contract.Id))
                identity.ActiveContracts.Add(contract.Id);
        }
        contract.Owners.Clear();
        contract.Owners.AddRange(owners);
        m_signature = null;
    }

    private static void FinishCondition(MyContract contract)
    {
        if (contract.ContractCondition is not MyContractCondition condition || condition.IsFinished)
            return;
        condition.IsFinished = true;
        contract.RecalculateUnfinishedCondiCount();
        m_signature = null;
    }

    /// <summary>
    /// Game thread. World Authority: publishes the ledger when it changed, and every 30 s for the clocks. Regular
    /// node: asks again for its unanswered settlements.
    /// </summary>
    public static void Update()
    {
        if (RegularNode)
        {
            RetryUnanswered();
            RestorePackages();
            return;
        }
        if (
            !ClusterRuntime.IsClustered
            || !ClusterRuntime.IsWorldAuthority
            || MySession.Static?.Ready != true
        )
            return;
        double now = ClusterRuntime.LocalMilliseconds;
        CheckOrphans(now);
        if (now < m_nextCheck)
            return;
        m_nextCheck = now + PublishCheckMilliseconds;
        MySessionComponentContractSystem system = System;
        if (system == null)
            return;
        MyContract[] active = system
            .m_activeContracts.Values.Where(contract =>
                contract.State == MyContractStateEnum.Active
            )
            .OrderBy(contract => contract.Id)
            .ToArray();
        Settlement[] settled;
        Dictionary<long, long> granted;
        Orphan[] orphans;
        lock (Sync)
        {
            orphans = PublishedOrphans();
            // Accepted records of contracts vanilla removed on its own (a mod's RemoveContract) are no use any more.
            foreach (
                long gone in Accepted
                    .Keys.Where(id => !system.m_activeContracts.ContainsKey(id))
                    .ToArray()
            )
                Accepted.Remove(gone);
            settled = Settlements.ToArray();
            granted = Accepted
                .Values.Where(acceptance => acceptance.Granted > 0)
                .ToDictionary(acceptance => acceptance.Id, acceptance => acceptance.Granted);
        }
        string signature =
            string.Join(
                ";",
                active.Select(contract =>
                    contract.Id
                    + ":"
                    + string.Join(",", contract.Owners)
                    + ":"
                    + (contract.ContractCondition?.IsFinished == true)
                )
            )
            + "|"
            + settled.Length
            + ":"
            + settled.LastOrDefault()?.Id
            + "|"
            + string.Join(",", orphans.Select(orphan => orphan.Operation + "@" + orphan.Replayer));
        if (
            signature == m_signature
            && (now < m_nextRefresh || !active.Any(contract => contract.IsTimeLimited))
        )
            return;
        string snapshot = JsonSerializer.Serialize(
            new Snapshot(
                Serialize(active.Select(contract => contract.GetObjectBuilder())),
                settled,
                granted,
                orphans.Length == 0 ? null : orphans
            )
        );
        lock (Sync)
            m_snapshot = snapshot;
        m_signature = signature;
        m_nextRefresh = now + RefreshMilliseconds;
        GlobalStateChannel.Publish(Subsystem, snapshot);
        Dispatch(
            id => active.FirstOrDefault(contract => contract.Id == id)?.Owners.FirstOrDefault(),
            settled
        );
    }

    private static string CurrentSnapshot()
    {
        lock (Sync)
            return m_snapshot;
    }

    internal static string PersistedRecord()
    {
        lock (Sync)
            return JsonSerializer.Serialize(
                new Record(
                    Accepted.Values.OrderBy(acceptance => acceptance.Id).ToArray(),
                    SettledOrder.ToArray(),
                    Reservations.Values.ToArray(),
                    AwaitingEnd.Values.ToArray()
                )
            );
    }

    internal static void RestoreRecord(string payload)
    {
        if (string.IsNullOrEmpty(payload))
            return;
        // Before #1272 the record was the accepted array alone.
        Record restored = payload.TrimStart().StartsWith("[", StringComparison.Ordinal)
            ? new Record(JsonSerializer.Deserialize<Acceptance[]>(payload), null)
            : JsonSerializer.Deserialize<Record>(payload);
        lock (Sync)
        {
            Reservations.Clear();
            foreach (var reservation in restored?.Reserved ?? Array.Empty<Reservation>())
                Reservations.Add(
                    reservation.Offer.ContractId,
                    reservation.ReservedUtc == default
                        ? reservation with
                        {
                            ReservedUtc = DateTime.UtcNow,
                        }
                        : reservation
                );
            Accepted.Clear();
            foreach (Acceptance acceptance in restored?.Accepted ?? Array.Empty<Acceptance>())
                Accepted[acceptance.Id] = acceptance;
            SettledIds.Clear();
            SettledOrder.Clear();
            foreach (long id in restored?.Settled ?? Array.Empty<long>())
                Remember(id);
            AwaitingEnd.Clear();
            foreach (Admitted entry in restored?.AwaitingEnd ?? Array.Empty<Admitted>())
                AwaitingEnd[entry.Operation] = entry;
            RefreshPins();
        }
    }

    /// <summary>The contract was settled (as far as this node knows): an offer of it is stale.</summary>
    internal static bool IsSettled(long contractId)
    {
        lock (Sync)
            return SettledIds.Contains(contractId);
    }

    // Under Sync.
    private static void Remember(long id)
    {
        if (id <= 0 || !SettledIds.Add(id))
            return;
        SettledOrder.Enqueue(id);
        if (SettledOrder.Count > SettledIdsKept)
            SettledIds.Remove(SettledOrder.Dequeue());
    }

    // ---- regular node ----

    /// <summary>
    /// Runs the transition of each unanswered settlement again, every 15 s until the World Authority answers: its
    /// TrySettle reuses the operation, so an admitted settlement is paid here once and a refused one lets go (#1271).
    /// </summary>
    private static void RetryUnanswered()
    {
        if (MySession.Static?.Ready != true)
            return;
        double now = ClusterRuntime.LocalMilliseconds;
        if (now < m_nextUnansweredRetry)
            return;
        m_nextUnansweredRetry = now + UnansweredRetryMilliseconds;
        KeyValuePair<long, Unanswered>[] pending;
        lock (Sync)
        {
            if (UnansweredSettlements.Count == 0)
                return;
            pending = UnansweredSettlements.ToArray();
        }
        MySessionComponentContractSystem system = System;
        if (system == null)
            return;
        foreach ((long id, Unanswered unanswered) in pending)
        {
            // SE-2334: restored from the journal after a restart. The World Authority let go of an admitted contract,
            // so no replica brings it back; the journaled builder does.
            if (
                !system.m_activeContracts.TryGetValue(id, out MyContract contract)
                && unanswered.Contract != null
            )
                contract = Reinstall(system, unanswered);
            if (contract == null || contract.State != MyContractStateEnum.Active)
            {
                lock (Sync)
                    UnansweredSettlements.Remove(id);
                EndSettlement(unanswered.Operation, id);
                continue;
            }
            Console.WriteLine(
                "[ClusterPlugin] contract_settle_retry id=" + id + " kind=" + unanswered.Kind
            );
            try
            {
                if (unanswered.Kind == "Finish")
                {
                    MyContractResults result = contract.Finish();
                    // Finish checks its conditions before it asks: one that no longer holds never reaches TrySettle.
                    if (result == MyContractResults.Fail_FinishConditionsNotMet)
                    {
                        lock (Sync)
                            UnansweredSettlements.Remove(id);
                        EndSettlement(unanswered.Operation, id);
                        Console.WriteLine(
                            "[ClusterPlugin] contract_settle_retry_dropped id="
                                + id
                                + " result="
                                + result
                        );
                    }
                }
                else
                    contract.Fail(punishOwner: unanswered.PunishOwner);
            }
            catch (Exception exception)
            {
                Console.WriteLine(
                    "[ClusterPlugin] contract_settle_retry_failed id=" + id + " error=" + exception
                );
            }
        }
    }

    /// <summary>Applies the published ledger to this node's contract system and identities. Game thread.</summary>
    private static void Apply(string payload)
    {
        if (!RegularNode || MySession.Static?.Ready != true)
            return;
        MySessionComponentContractSystem system = System;
        if (system == null)
            return;
        Snapshot snapshot =
            JsonSerializer.Deserialize<Snapshot>(payload)
            ?? throw new InvalidDataException("Invalid contract ledger snapshot");
        m_granted = snapshot.Granted ?? new Dictionary<long, long>();
        AdoptOrphans(snapshot.Orphans);
        foreach (Settlement settlement in snapshot.Settled ?? Array.Empty<Settlement>())
        {
            lock (Sync)
                Remember(settlement.Id);
            Displaced.Remove(settlement.Id);
            // An offer of a settled contract is stale (adopted from an old block entry before this node knew).
            if (!system.m_inactiveContracts.ContainsKey(settlement.Id))
                continue;
            system.RemoveInactiveContract(settlement.Id);
            Console.WriteLine(
                "[ClusterPlugin] contract offer withdrawn, already settled: contract="
                    + settlement.Id
            );
        }
        Dictionary<long, MyObjectBuilder_Contract> wanted = Parse(snapshot.Contracts)
            .Where(builder => builder.Id > 0 && builder.State == MyContractStateEnum.Active)
            .ToDictionary(builder => builder.Id);
        double now = ClusterRuntime.LocalMilliseconds;
        int added = 0,
            removed = 0;
        lock (Sync)
            foreach (
                long id in AcceptedHere
                    .Keys.Where(id =>
                        wanted.ContainsKey(id)
                        || !PlayerAccepts.ContainsKey(id)
                            && now - AcceptedHere[id] > AcceptGraceMilliseconds
                    )
                    .ToArray()
            )
                AcceptedHere.Remove(id);
        foreach (
            long id in system
                .m_activeContracts.Keys.Where(id => id > 0 && !wanted.ContainsKey(id))
                .ToArray()
        )
        {
            // Accepted here a moment ago: this snapshot was published before the World Authority took it. Or settled
            // here without an answer: the World Authority may have admitted it, and RetryUnanswered pays it here.
            lock (Sync)
                if (AcceptedHere.ContainsKey(id) || UnansweredSettlements.ContainsKey(id))
                    continue;
            system.RemoveActiveContract(id);
            removed++;
            // Gone unsettled: its acceptance was withdrawn (SE-1925), so the offer it replaced comes back.
            if (
                Displaced.TryGetValue(id, out var displaced)
                && Displaced.Remove(id)
                && displaced.System == system
                && !IsSettled(id)
                && !system.m_inactiveContracts.ContainsKey(id)
            )
            {
                system.AddContract(displaced.Offer);
                Console.WriteLine(
                    "[ClusterPlugin] contract offer restored after a withdrawal: contract=" + id
                );
            }
        }
        foreach (MyObjectBuilder_Contract builder in wanted.Values)
        {
            if (system.m_activeContracts.TryGetValue(builder.Id, out MyContract local))
            {
                // Settled here, and this snapshot was published before that: the next one drops it.
                if (local.State == MyContractStateEnum.Active)
                {
                    Refresh(local, builder);
                    continue;
                }
                // SE-2335: settled here asynchronously and refused for another owner's copy, while the World
                // Authority still holds it active: the WA's copy comes back. Admitted or settled elsewhere is in
                // SettledIds, and one still in flight or unanswered waits for its answer.
                lock (Sync)
                    if (
                        SettledIds.Contains(builder.Id)
                        || SettlesInFlight.ContainsKey(builder.Id)
                        || UnansweredSettlements.ContainsKey(builder.Id)
                    )
                        continue;
                system.RemoveActiveContract(builder.Id);
                Console.WriteLine(
                    "[ClusterPlugin] contract restored after a refused settlement: contract="
                        + builder.Id
                );
            }
            // The offer, where the block was before. Kept until the contract settles: a withdrawn acceptance
            // drops the active copy unsettled, and the offer has to come back (SE-1925).
            if (system.m_inactiveContracts.TryGetValue(builder.Id, out MyContract offer))
            {
                Displaced[builder.Id] = (system, offer);
                system.RemoveInactiveContract(builder.Id);
            }
            system.AddContract(MyContractFactory.CreateInstance(builder));
            added++;
        }
        // Vanilla drains these in the update this node does not run.
        system.m_pendingContractChanges.Clear();
        SyncIdentities(wanted.Values);
        if (added + removed > 0)
            Console.WriteLine(
                "[ClusterPlugin] contract_ledger_applied active="
                    + wanted.Count
                    + " added="
                    + added
                    + " removed="
                    + removed
            );
        Dispatch(
            id =>
                wanted.TryGetValue(id, out MyObjectBuilder_Contract builder)
                    ? builder.Owners.FirstOrDefault()
                    : (long?)null,
            snapshot.Settled ?? Array.Empty<Settlement>()
        );
    }

    /// <summary>Brings a local Active instance to the ledger's state without replacing it (it may hold subscriptions).</summary>
    private static void Refresh(MyContract local, MyObjectBuilder_Contract builder)
    {
        if (!local.Owners.SequenceEqual(builder.Owners))
        {
            local.Owners.Clear();
            local.Owners.AddRange(builder.Owners);
        }
        if (
            local.ContractCondition is MyContractCondition condition
            && builder.ContractCondition != null
            && condition.IsFinished != builder.ContractCondition.IsFinished
        )
        {
            // A condition finished here stays finished; the World Authority missed the update, so send it again.
            if (condition.IsFinished)
                Changed(local);
            else
            {
                condition.IsFinished = true;
                local.RecalculateUnfinishedCondiCount();
            }
        }
        if (builder.RemainingTimeInS.HasValue)
            local.RemainingTime = MyTimeSpan.FromSeconds(builder.RemainingTimeInS.Value);
    }

    private static void SyncIdentities(IEnumerable<MyObjectBuilder_Contract> active)
    {
        var owned = new Dictionary<long, List<long>>();
        foreach (MyObjectBuilder_Contract builder in active.OrderBy(builder => builder.Id))
        foreach (long owner in builder.Owners)
        {
            if (!owned.TryGetValue(owner, out List<long> ids))
                owned[owner] = ids = new List<long>();
            ids.Add(builder.Id);
        }
        foreach (MyIdentity identity in MySession.Static.Players.GetAllIdentities())
        {
            List<long> ids = owned.TryGetValue(identity.IdentityId, out List<long> list)
                ? list
                : new List<long>();
            // Settlement probes keep their own (negative) ids out of the ledger; a contract accepted here a moment
            // ago is not in this snapshot yet, and one settled here without an answer may have left it already.
            lock (Sync)
                ids.AddRange(
                    identity.ActiveContracts.Where(id =>
                        id < 0
                        || (
                            (AcceptedHere.ContainsKey(id) || UnansweredSettlements.ContainsKey(id))
                            && !ids.Contains(id)
                        )
                    )
                );
            if (identity.ActiveContracts.OrderBy(id => id).SequenceEqual(ids.OrderBy(id => id)))
                continue;
            identity.ActiveContracts.Clear();
            identity.ActiveContracts.AddRange(ids);
        }
    }

    // ---- every role: mod API callbacks of offers posted here ----

    private static void Dispatch(
        Func<long, long?> activeOwner,
        IReadOnlyCollection<Settlement> settled
    )
    {
        var calls = new List<(long Id, string What, Action Call)>();
        lock (Sync)
        {
            if (PostedCallbacks.Count == 0)
                return;
            foreach (KeyValuePair<long, Callbacks> entry in PostedCallbacks.ToArray())
            {
                long? owner = activeOwner(entry.Key);
                Settlement settlement = settled.LastOrDefault(item => item.Id == entry.Key);
                Callbacks callbacks = entry.Value;
                if (!callbacks.AcquiredFired && (owner != null || settlement != null))
                {
                    callbacks.AcquiredFired = true;
                    long player = owner ?? settlement.Player;
                    if (callbacks.Acquired != null)
                        calls.Add((entry.Key, "acquired", () => callbacks.Acquired(player)));
                }
                if (settlement == null)
                    continue;
                PostedCallbacks.Remove(entry.Key);
                Action done = settlement.Kind == "Finish" ? callbacks.Succeeded : callbacks.Failed;
                if (done != null)
                    calls.Add(
                        (entry.Key, settlement.Kind == "Finish" ? "succeeded" : "failed", done)
                    );
            }
        }
        foreach ((long id, string what, Action call) in calls)
        {
            Console.WriteLine("[ClusterPlugin] contract_callback id=" + id + " callback=" + what);
            try
            {
                call();
            }
            catch (Exception exception)
            {
                Console.WriteLine(
                    "[ClusterPlugin] contract_callback_failed id="
                        + id
                        + " callback="
                        + what
                        + " error="
                        + exception
                );
            }
        }
    }

    // ---- builders ----

    private static string Serialize(IEnumerable<MyObjectBuilder_Contract> contracts)
    {
        var builder =
            MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_SessionComponentContractSystem>();
        builder.ActiveContracts = new MySerializableList<MyObjectBuilder_Contract>(contracts);
        using var stream = new MemoryStream();
        if (!MyObjectBuilderSerializerKeen.SerializeXML(stream, builder))
            throw new InvalidDataException("Accepted contracts did not serialize");
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static List<MyObjectBuilder_Contract> Parse(string value)
    {
        if (string.IsNullOrEmpty(value))
            return new List<MyObjectBuilder_Contract>();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(value), writable: false);
        if (
            !MyObjectBuilderSerializerKeen.DeserializeXML(
                stream,
                out MyObjectBuilder_SessionComponentContractSystem builder
            )
        )
            throw new InvalidDataException("Unreadable accepted contracts");
        return builder.ActiveContracts?.ToList() ?? new List<MyObjectBuilder_Contract>();
    }
}
