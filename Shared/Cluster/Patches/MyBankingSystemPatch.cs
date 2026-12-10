using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Sandbox;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.GameSystems.BankingAndCurrency;
using Sandbox.Game.World;
using VRage.Game.ObjectBuilders.Components.BankingAndCurrency;
using VRage.Utils;

namespace ClusterPlugin;

public static class MyBankingSystemPatch
{
    private const string Subsystem = "banking";
    private static readonly object SnapshotSync = new object();
    private static readonly PropertyInfo OverallBalanceProperty =
        typeof(MyBankingSystem).GetProperty(nameof(MyBankingSystem.OverallBalance))
        ?? throw new MissingMemberException(
            typeof(MyBankingSystem).FullName,
            nameof(MyBankingSystem.OverallBalance)
        );
    private static readonly MethodInfo ChangeBalanceInternal =
        typeof(MyBankingSystem).GetMethod(
            "ChangeBalanceInternal",
            BindingFlags.Instance | BindingFlags.NonPublic
        )
        ?? throw new MissingMethodException(
            typeof(MyBankingSystem).FullName,
            "ChangeBalanceInternal"
        );
    private static string m_snapshot = BankingAuthorityCodec.WriteSnapshot(
        0,
        Array.Empty<BankingAuthorityEntry>()
    );
    private static bool m_snapshotReady;
    private static volatile MySession m_readySession;

    [ThreadStatic]
    private static bool m_applying;
    private static double m_nextRefresh;

    // SE-1525: the World Authority counts its banking mutations; a result and the snapshot that carries its effect name
    // the same version, so a node can tell when its replica shows a settled store payment.
    private static long m_mutations;
    private static long m_appliedVersion;

    /// <summary>On a regular node: the banking version of the last snapshot its replica applied.</summary>
    internal static long AppliedVersion => Interlocked.Read(ref m_appliedVersion);

    private static long Version =>
        (ClusterRuntime.AuthorityGeneration << 32)
        | (Interlocked.Read(ref m_mutations) & 0xFFFFFFFFL);

    // SE-2193, regular node: balance changes this node applied to its replica that the WA has not confirmed yet. A snapshot
    // shows the WA's balance plus these, so an older snapshot does not undo them; each ends once the replica applied the
    // banking version that carries it. Accounts created or removed here are kept or left out the same way. Game thread.
    private sealed record Release(long Owner, long Delta, long Version, double QueuedAt);

    private static readonly Dictionary<long, long> Pending = new Dictionary<long, long>();
    private static readonly Dictionary<long, bool> PendingAccounts = new Dictionary<long, bool>();
    private static readonly Dictionary<long, long> SnapshotBalances = new Dictionary<long, long>();
    private static readonly ConcurrentQueue<Release> Released = new ConcurrentQueue<Release>();
    private static readonly List<Release> WaitingReleases = new List<Release>();

    /// <summary>A settled change the replica never confirmed ends after this long (a lost snapshot, a WA change).</summary>
    private const double PendingStaleMilliseconds = 60000;
    private const long AccountRelease = long.MinValue;

    private static long m_testDelayOwner;
    private static int m_testDelayMilliseconds;

    public static void Install()
    {
        MyBankingSystemSeams.ClusterCreateAccount = SeamCreateAccount;
        MyBankingSystemSeams.ClusterRemoveAccount = SeamRemoveAccount;
        MyBankingSystemSeams.ClusterChangeBalance = SeamChangeBalance;
        MyBankingSystemSeams.ClusterTransfer = SeamTransfer;
        GlobalStateChannel.RegisterCommandHandler(Subsystem, HandleCommand, journaled: true);
        StorePaymentOrphans.Install(); // SE-2499: a restarted node's report of its open payments
        GlobalStateChannel.RegisterReplicaHandler(Subsystem, ApplySnapshot);
        GlobalStateChannel.RegisterSnapshot(Subsystem, CurrentSnapshot, ApplySnapshot);
    }

    public static void Update()
    {
        MySession session = MySession.Static;
        if (session?.Ready != true)
            return;
        m_readySession = session;
        if (!ClusterRuntime.IsWorldAuthority)
            ReleasePending(AppliedVersion, reconcile: true);
        if (
            !ClusterRuntime.IsWorldAuthority
            || MyBankingSystem.Static == null
            || ClusterRuntime.LocalMilliseconds < m_nextRefresh
        )
            return;
        m_nextRefresh = ClusterRuntime.LocalMilliseconds + 1000;
        PublishSnapshot();
    }

    public static bool CreateAccountPrefix(
        MyBankingSystem __instance,
        long ownerIdentifier,
        long startingBalance
    )
    {
        if (RunOriginal())
            return true;
        if (WaOutbox.Enabled)
        {
            // SE-2193: the account exists here at once; the WA creates it in the background.
            ApplyLocally(() => __instance.CreateAccount(ownerIdentifier, startingBalance));
            AccountAsync(
                new BankingAuthorityRequest("Create", ownerIdentifier, startingBalance),
                true
            );
            return false;
        }
        BankingAuthorityCodec.ReadResult(
            GlobalStateChannel.SendCommand(
                Subsystem,
                BankingAuthorityCodec.WriteRequest(
                    new BankingAuthorityRequest("Create", ownerIdentifier, startingBalance)
                )
            )
        );
        return false;
    }

    public static bool RemoveAccountPrefix(
        MyBankingSystem __instance,
        long ownerIdentifier,
        ref bool __result
    )
    {
        if (RunOriginal())
            return true;
        if (WaOutbox.Enabled)
        {
            bool removed = false;
            ApplyLocally(() => removed = __instance.RemoveAccount(ownerIdentifier));
            AccountAsync(new BankingAuthorityRequest("Remove", ownerIdentifier, 0), false);
            __result = removed;
            return false;
        }
        __result = BankingAuthorityCodec
            .ReadResult(
                GlobalStateChannel.SendCommand(
                    Subsystem,
                    BankingAuthorityCodec.WriteRequest(
                        new BankingAuthorityRequest("Remove", ownerIdentifier, 0)
                    )
                )
            )
            .Success;
        return false;
    }

    public static bool ChangeBalancePrefix(long identifierId, long amount, ref bool __result)
    {
        if (MyStoreBlockPatch.TryObserveBalanceChange(identifierId, amount, ref __result))
            return false;
        if (RunOriginal())
        {
            PrepareClients(identifierId, amount < 0);
            return true;
        }
        if (WaOutbox.Enabled)
        {
            __result = ChangeAsync(identifierId, amount);
            return false;
        }
        __result = Blocking(new BankingAuthorityRequest("Change", identifierId, amount)).Success;
        // SE-1488: like a transfer, the settled change reaches this node's replica and its clients now, through vanilla's
        // own ChangeBalance and its broadcast. The caller may read the balance right away: the Alt-F10 Economy page answers
        // the admin with it, and before this the admin was shown the old balance. The next snapshot finds it applied.
        if (__result)
            ApplyLocally(() => MyBankingSystem.ChangeBalance(identifierId, amount));
        return false;
    }

    internal static bool ChangeBalanceWithOperation(
        long identifierId,
        long amount,
        Guid operationId
    )
    {
        if (!ClusterRuntime.IsClustered || ClusterRuntime.IsWorldAuthority)
            throw new InvalidOperationException(
                "Explicit banking operations must originate on a regular cluster node"
            );
        return BankingAuthorityCodec
            .ReadResult(
                GlobalStateChannel.SendCommand(
                    Subsystem,
                    BankingAuthorityCodec.WriteRequest(
                        new BankingAuthorityRequest(
                            "Change",
                            identifierId,
                            amount,
                            Plan: StorePaymentJournal.CurrentPlan
                        )
                    ),
                    operationId
                )
            )
            .Success;
    }

    /// <summary>
    /// SE-1525: one banking command from a regular node, with the World Authority's whole answer. Throws when the WA
    /// does not answer; the store payment journal then asks again with the same operation id.
    /// </summary>
    internal static BankingAuthorityResult Command(
        BankingAuthorityRequest request,
        Guid operationId
    )
    {
        if (!ClusterRuntime.IsClustered || ClusterRuntime.IsWorldAuthority)
            throw new InvalidOperationException(
                "Explicit banking operations must originate on a regular cluster node"
            );
        return BankingAuthorityCodec.ReadResult(
            GlobalStateChannel.SendCommand(
                Subsystem,
                BankingAuthorityCodec.WriteRequest(request),
                operationId
            )
        );
    }

    /// <summary>
    /// SE-2333: a balance change or transfer the game thread waits for. No answer (a timeout, a generation change) says
    /// nothing about whether the World Authority applied it: the command may still be on its way or in the WA's queue.
    /// The caller gets the exception, so the change must not stand. The store payment journal asks again under the same
    /// id until the WA answers and undoes the change if it applied, as SE-1226 does for a store reserve. Inside a
    /// contract's admitted transition the settlement's own journal replays the leg under the same id (SE-2334), so an
    /// undo there would take back a reward the replay then finds paid.
    /// </summary>
    private static BankingAuthorityResult Blocking(BankingAuthorityRequest request)
    {
        bool settlement = ContractLedger.InSettlement;
        Guid operation = ContractLedger.NextCommandOperation(Subsystem);
        try
        {
            return Command(request, operation);
        }
        catch (Exception exception) when (!settlement)
        {
            Console.WriteLine(
                "[ClusterPlugin] banking command unanswered kind="
                    + request.Kind
                    + " operation="
                    + operation
                    + " owner="
                    + request.OwnerId
                    + " amount="
                    + request.Amount
                    + " error="
                    + SecretRedactor.Redact(exception.Message)
            );
            StorePaymentJournal.Unanswered(Command, operation, Guid.NewGuid(), request);
            throw;
        }
    }

    private static bool SeamCreateAccount(
        MyBankingSystem instance,
        long ownerIdentifier,
        long startingBalance
    ) => !CreateAccountPrefix(instance, ownerIdentifier, startingBalance);

    private static bool? SeamRemoveAccount(MyBankingSystem instance, long ownerIdentifier)
    {
        bool result = false;
        return RemoveAccountPrefix(instance, ownerIdentifier, ref result) ? null : result;
    }

    private static bool? SeamChangeBalance(long identifierId, long amount)
    {
        bool result = false;
        return ChangeBalancePrefix(identifierId, amount, ref result) ? null : result;
    }

    /// <summary>
    /// Settles a two-party transfer (player trade, faction deposit/withdraw) atomically at the World Authority.
    /// The caller - vanilla's <c>Transfer_Internal</c> - has already run its node-local validation; the authority
    /// enforces the balance itself, since the local replica may lag. On success the same movement is applied to
    /// the local replica immediately so the caller's out-params and client broadcast carry the settled balances;
    /// the next snapshot confirms rather than corrects. The replica change raises no event of its own: the caller
    /// broadcasts the transfer, and clients handed both would apply it twice.
    /// </summary>
    private static bool? SeamTransfer(long fromIdentifier, long toIdentifier, long amount)
    {
        if (RunOriginal())
            return null;
        if (WaOutbox.Enabled)
            return TransferAsync(fromIdentifier, toIdentifier, amount);
        bool success = Blocking(
            new BankingAuthorityRequest("Transfer", fromIdentifier, amount, toIdentifier)
        ).Success;
        if (success)
        {
            PrepareClients(fromIdentifier, true);
            PrepareClients(toIdentifier, false);
            ChangeBalanceInternal.Invoke(
                MyBankingSystem.Static,
                new object[] { fromIdentifier, -amount, null }
            );
            ChangeBalanceInternal.Invoke(
                MyBankingSystem.Static,
                new object[] { toIdentifier, amount, null }
            );
        }
        return success;
    }

    /// <summary>
    /// Vanilla's balance events throw on a client that has no such account or too little to debit, and the client
    /// disconnects ("Packet processing error"). A clustered client can miss what it would need: it keeps its loaded
    /// world when it switches nodes, and events raised during the switch reach it on neither node. So before an event
    /// that could fail, tell the clients the account and, for a debit, its balance. Both are no-ops on a client
    /// that is in sync. The cluster also serves unmodified clients, so this cannot wait for a client-side fix.
    /// </summary>
    private static void PrepareClients(long ownerId, bool debit)
    {
        if (
            !ClusterRuntime.IsClustered
            || ClusterRuntime.IsWorldAuthority
            || MyBankingSystem.Static?.TryGetAccountInfo(ownerId, out MyAccountInfo account) != true
        )
            return;
        MyMultiplayer.RaiseStaticEvent(
            x => MyBankingSystem.CreateAccount_Clients,
            ownerId,
            account.Balance
        );
        if (debit)
            MyMultiplayer.RaiseStaticEvent(
                x => MyBankingSystem.ChangeBalanceBroadcastToClients,
                ownerId,
                0L,
                account.Balance
            );
    }

    internal static string HandleCommand(string origin, string payload)
    {
        BankingAuthorityRequest request = BankingAuthorityCodec.ReadRequest(payload);
        var completion = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        MySandboxGame game =
            MySandboxGame.Static
            ?? throw new InvalidOperationException("The World Authority game is unavailable");
        Action execute = () =>
        {
            try
            {
                // Chaos-test knob: hold the mutation in flight on the authority's game thread so a
                // lane can kill the WA mid-execution deterministically. Zero in production traffic.
                int delay = request.DelayMilliseconds;
                if (
                    request.Kind is "Change" or "Transfer"
                    && Interlocked.CompareExchange(ref m_testDelayOwner, 0, request.OwnerId)
                        == request.OwnerId
                )
                    delay = Math.Max(delay, Volatile.Read(ref m_testDelayMilliseconds));
                if (delay > 0)
                    Thread.Sleep(delay);
                bool success;
                long collected = 0,
                    debt = 0;
                // SE-2499: the World Authority finished this payment itself; a late leg of it changes nothing.
                if (StorePaymentOrphans.Refuses(origin, request))
                {
                    completion.SetResult(BankingAuthorityCodec.WriteResult(false, Version));
                    return;
                }
                switch (request.Kind)
                {
                    case "Create":
                        if (
                            !MyBankingSystem.Static.TryGetAccountInfo(request.OwnerId, out var _)
                            && request.Amount
                                > long.MaxValue - MyBankingSystem.Static.OverallBalance
                        )
                        {
                            success = false;
                            break;
                        }
                        MyBankingSystem.Static.CreateAccount(request.OwnerId, request.Amount);
                        success = MyBankingSystem.Static.TryGetAccountInfo(
                            request.OwnerId,
                            out var _
                        );
                        break;
                    case "Remove":
                        success = MyBankingSystem.Static.RemoveAccount(request.OwnerId);
                        break;
                    case "Transfer":
                        // The authority owns both balances, so this pair of checks plus vanilla's own
                        // Transfer_Server is the atomic settlement - one game-thread action, no partial state.
                        success =
                            MyBankingSystem.Static.TryGetAccountInfo(
                                request.OwnerId,
                                out MyAccountInfo fromInfo
                            )
                            && MyBankingSystem.Static.TryGetAccountInfo(
                                request.ToId,
                                out MyAccountInfo toInfo
                            )
                            && fromInfo.Balance >= request.Amount
                            && request.Amount <= long.MaxValue - toInfo.Balance;
                        if (success)
                        {
                            MyBankingSystem.Static.Transfer_Server(
                                request.OwnerId,
                                request.ToId,
                                request.Amount
                            );
                            long repaid = StoreDebt.Repay(request.ToId, request.Amount);
                            if (repaid > 0)
                                MyBankingSystem.ChangeBalance(request.ToId, -repaid);
                        }
                        break;
                    case "Collect":
                        // SE-1525: a store payment the node already finished, whose reserve the WA refused. Takes what the
                        // account has and books the rest as store debt, repaid from the account's next credits.
                        if (
                            !MyBankingSystem.Static.TryGetAccountInfo(
                                request.OwnerId,
                                out MyAccountInfo debtor
                            )
                        )
                        {
                            success = false;
                            break;
                        }
                        collected = Math.Min(Math.Max(debtor.Balance, 0), request.Amount);
                        if (collected > 0)
                            MyBankingSystem.ChangeBalance(request.OwnerId, -collected);
                        debt = request.Amount - collected;
                        if (debt > 0)
                            StoreDebt.Add(request.OwnerId, debt);
                        MyLog.Default?.WriteLineAndConsole(
                            $"[ClusterPlugin] store payment clawback owner={request.OwnerId} amount={request.Amount} collected={collected} debt={debt} origin={origin}"
                        );
                        success = true;
                        break;
                    default:
                        if (
                            !MyBankingSystem.Static.TryGetAccountInfo(
                                request.OwnerId,
                                out MyAccountInfo account
                            )
                            || request.Amount > 0
                                && (
                                    request.Amount > long.MaxValue - account.Balance
                                    || request.Amount
                                        > long.MaxValue - MyBankingSystem.Static.OverallBalance
                                )
                        )
                            success = false;
                        else
                        {
                            // SE-1525: a credit first pays off the account's store debt.
                            long repaid =
                                request.Amount > 0
                                    ? StoreDebt.Repay(request.OwnerId, request.Amount)
                                    : 0;
                            success =
                                request.Amount == repaid
                                || MyBankingSystem.ChangeBalance(
                                    request.OwnerId,
                                    request.Amount - repaid
                                );
                        }
                        break;
                }
                if (success)
                    Interlocked.Increment(ref m_mutations);
                StorePaymentOrphans.Observe(origin, request, success);
                PublishSnapshot();
                completion.SetResult(
                    BankingAuthorityCodec.WriteResult(success, Version, collected, debt)
                );
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
        };
        if (Thread.CurrentThread == game.UpdateThread)
            execute();
        else
            game.Invoke(execute, "ClusterPlugin banking command");
        return completion.Task.GetAwaiter().GetResult();
    }

    /// <summary>
    /// SE-1226 chaos-test knob: the next balance change (or, SE-2333, transfer from) <paramref name="ownerId"/> waits this long on the authority's
    /// game thread before it applies, as the live World Authority stalled while a node waited for its answer. Zero in
    /// production traffic.
    /// </summary>
    internal static void DelayNextChange(long ownerId, int milliseconds)
    {
        Volatile.Write(ref m_testDelayMilliseconds, milliseconds);
        Interlocked.Exchange(ref m_testDelayOwner, ownerId);
    }

    /// <summary>
    /// SE-2193: a balance change on a regular node, decided against its replica so the game thread never waits on the
    /// World Authority. A debit the replica (less this node's store holds) cannot cover is refused at once, as vanilla
    /// refuses one the account cannot cover; the replica can be up to a snapshot behind a credit made on another node.
    /// An approved change applies to the replica now and settles in the background like an SE-1525 store payment: a
    /// debit the WA refuses after all (the money went on another node meanwhile) is clawed back as store debt.
    /// </summary>
    private static bool ChangeAsync(long owner, long amount)
    {
        MyBankingSystem banking = MyBankingSystem.Static;
        bool known = banking.TryGetAccountInfo(owner, out MyAccountInfo account);
        if (amount == 0)
            return known;
        if (amount < 0)
        {
            if (!known || account.Balance - StorePaymentHolds.HeldOf(owner) < -amount)
                return Refused("change", owner, 0, amount, known, true);
        }
        else if (!known)
        {
            // No account here yet (one the WA created a moment ago): the WA credits it, the next snapshot shows it.
            StorePaymentJournal.SettleBanking(Command, 0, 0, owner, amount, null);
            return true;
        }
        else if (amount > long.MaxValue - account.Balance)
            return false;
        ApplyLocally(() => MyBankingSystem.ChangeBalance(owner, amount));
        AddPending(owner, amount);
        StorePaymentJournal.SettleBanking(
            Command,
            amount < 0 ? owner : 0,
            amount < 0 ? -amount : 0,
            amount > 0 ? owner : 0,
            amount > 0 ? amount : 0,
            version =>
                Released.Enqueue(
                    new Release(owner, amount, version, ClusterRuntime.LocalMilliseconds)
                )
        );
        return true;
    }

    /// <summary>
    /// SE-2193: a transfer decided against the replica and settled as one atomic WA transfer. Unlike a balance change
    /// it is not clawed back: if another node spent the money first, the WA refuses the whole transfer, as the blocking
    /// call did, and the next snapshot takes it back from both accounts here.
    /// </summary>
    private static bool TransferAsync(long from, long to, long amount)
    {
        MyBankingSystem banking = MyBankingSystem.Static;
        bool fromKnown = banking.TryGetAccountInfo(from, out MyAccountInfo fromInfo);
        bool toKnown = banking.TryGetAccountInfo(to, out MyAccountInfo toInfo);
        if (
            amount < 0
            || !fromKnown
            || !toKnown
            || fromInfo.Balance - StorePaymentHolds.HeldOf(from) < amount
            || amount > long.MaxValue - toInfo.Balance
        )
            return Refused("transfer", from, to, amount, fromKnown, toKnown);
        if (amount == 0)
            return true;
        PrepareClients(from, true);
        PrepareClients(to, false);
        ChangeBalanceInternal.Invoke(banking, new object[] { from, -amount, null });
        ChangeBalanceInternal.Invoke(banking, new object[] { to, amount, null });
        AddPending(from, -amount);
        AddPending(to, amount);
        StorePaymentJournal.SettleTransfer(
            Command,
            from,
            to,
            amount,
            version =>
            {
                double answered = ClusterRuntime.LocalMilliseconds;
                Released.Enqueue(new Release(from, -amount, version, answered));
                Released.Enqueue(new Release(to, amount, version, answered));
            }
        );
        return true;
    }

    private static void AccountAsync(BankingAuthorityRequest request, bool exists)
    {
        long owner = request.OwnerId;
        PendingAccounts[owner] = exists;
        WaOutbox.Command(
            Subsystem,
            BankingAuthorityCodec.WriteRequest(request),
            answer =>
                Released.Enqueue(
                    new Release(
                        owner,
                        AccountRelease,
                        BankingAuthorityCodec.ReadResult(answer).Version,
                        ClusterRuntime.LocalMilliseconds
                    )
                ),
            _ =>
                Released.Enqueue(
                    new Release(owner, AccountRelease, 0, ClusterRuntime.LocalMilliseconds)
                )
        );
    }

    private static double m_refusalLoggedAt = double.MinValue;

    /// <summary>One line at most every 10 s: why the replica refused a change, with what it held.</summary>
    private static bool Refused(
        string kind,
        long owner,
        long other,
        long amount,
        bool ownerKnown,
        bool otherKnown
    )
    {
        double now = ClusterRuntime.LocalMilliseconds;
        if (now - m_refusalLoggedAt < 10000)
            return false;
        m_refusalLoggedAt = now;
        MyBankingSystem.Static.TryGetAccountInfo(owner, out MyAccountInfo account);
        Console.WriteLine(
            "[ClusterPlugin] banking async refused kind="
                + kind
                + " owner="
                + owner
                + " other="
                + other
                + " amount="
                + amount
                + " ownerKnown="
                + ownerKnown
                + " otherKnown="
                + otherKnown
                + " balance="
                + account.Balance
                + " pending="
                + PendingOf(owner)
                + " held="
                + StorePaymentHolds.HeldOf(owner)
        );
        return false;
    }

    private static long PendingOf(long owner) =>
        Pending.TryGetValue(owner, out long delta) ? delta : 0;

    private static void AddPending(long owner, long delta)
    {
        long sum = PendingOf(owner) + delta;
        if (sum == 0)
            Pending.Remove(owner);
        else
            Pending[owner] = sum;
    }

    /// <summary>Ends the pending changes a snapshot of <paramref name="version"/> carries; with
    /// <paramref name="reconcile"/>, sets those accounts back to the last snapshot plus what is still pending.</summary>
    private static void ReleasePending(long version, bool reconcile)
    {
        while (Released.TryDequeue(out Release release))
            WaitingReleases.Add(release);
        if (WaitingReleases.Count == 0)
            return;
        double now = ClusterRuntime.LocalMilliseconds;
        var touched = new HashSet<long>();
        WaitingReleases.RemoveAll(release =>
        {
            if (release.Version > version && now - release.QueuedAt < PendingStaleMilliseconds)
                return false;
            if (release.Delta == AccountRelease)
                PendingAccounts.Remove(release.Owner);
            else
            {
                AddPending(release.Owner, -release.Delta);
                touched.Add(release.Owner);
            }
            return true;
        });
        MyBankingSystem banking = MyBankingSystem.Static;
        if (!reconcile || banking == null)
            return;
        foreach (long owner in touched)
            if (
                SnapshotBalances.TryGetValue(owner, out long settled)
                && banking.TryGetAccountInfo(owner, out MyAccountInfo account)
                && account.Balance != settled + PendingOf(owner)
            )
                ApplyLocally(() =>
                    MyBankingSystem.ChangeBalance(
                        owner,
                        settled + PendingOf(owner) - account.Balance
                    )
                );
    }

    /// <summary>SE-2193 tests: this node's unconfirmed balance change of <paramref name="owner"/>.</summary>
    internal static long PendingDelta(long owner) => PendingOf(owner);

    private static void ApplySnapshot(string payload)
    {
        BankingAuthoritySnapshot snapshot = BankingAuthorityCodec.ReadSnapshot(payload);
        MyBankingSystem banking = MyBankingSystem.Static;
        if (banking == null)
            return;
        var desired = snapshot.Accounts.ToDictionary(x => x.OwnerId);
        MyObjectBuilder_BankingSystem local = (MyObjectBuilder_BankingSystem)
            banking.GetObjectBuilder();
        // SE-2193: what this node changed and the WA has not confirmed in this snapshot stays on top of it.
        ReleasePending(snapshot.Version, reconcile: false);
        SnapshotBalances.Clear();
        foreach (BankingAuthorityEntry entry in snapshot.Accounts)
            SnapshotBalances[entry.OwnerId] = entry.Balance;
        m_applying = true;
        try
        {
            foreach (
                long ownerId in local.Accounts?.Select(x => x.OwnerIdentifier).ToArray()
                    ?? Array.Empty<long>()
            )
                if (
                    !desired.ContainsKey(ownerId)
                    && !(PendingAccounts.TryGetValue(ownerId, out bool kept) && kept)
                )
                    banking.RemoveAccount(ownerId);
            foreach (BankingAuthorityEntry entry in snapshot.Accounts)
            {
                if (PendingAccounts.TryGetValue(entry.OwnerId, out bool exists) && !exists)
                    continue;
                long balance = entry.Balance + PendingOf(entry.OwnerId);
                if (!banking.TryGetAccountInfo(entry.OwnerId, out MyAccountInfo account))
                    banking.CreateAccount(entry.OwnerId, balance);
                else if (account.Balance != balance)
                    MyBankingSystem.ChangeBalance(entry.OwnerId, balance - account.Balance);
            }
            OverallBalanceProperty.SetValue(banking, snapshot.OverallBalance);
            Interlocked.Exchange(ref m_appliedVersion, snapshot.Version);
        }
        finally
        {
            m_applying = false;
        }
    }

    private static void PublishSnapshot()
    {
        MyBankingSystem banking = MyBankingSystem.Static;
        MyObjectBuilder_BankingSystem builder = (MyObjectBuilder_BankingSystem)
            banking.GetObjectBuilder();
        string snapshot = BankingAuthorityCodec.WriteSnapshot(
            banking.OverallBalance,
            builder.Accounts?.Select(x => new BankingAuthorityEntry(
                x.OwnerIdentifier,
                x.Account.Balance
            )) ?? Enumerable.Empty<BankingAuthorityEntry>(),
            Version
        );
        lock (SnapshotSync)
        {
            if (m_snapshotReady && m_snapshot == snapshot)
                return;
            m_snapshot = snapshot;
            m_snapshotReady = true;
        }
        GlobalStateChannel.Publish(Subsystem, snapshot);
    }

    private static bool RunOriginal() =>
        m_readySession != MySession.Static
        || m_applying
        || !ClusterRuntime.IsClustered
        || ClusterRuntime.IsWorldAuthority;

    private static string CurrentSnapshot()
    {
        lock (SnapshotSync)
            return m_snapshotReady ? m_snapshot : null;
    }

    internal static void ApplyLocally(Action action)
    {
        bool previous = m_applying;
        m_applying = true;
        try
        {
            action();
        }
        finally
        {
            m_applying = previous;
        }
    }
}
