using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using VRage.Utils;

namespace ClusterPlugin;

/// <summary>
/// WA-2: durable node-local reconciliation for store payments. The reservation is a real World
/// Authority debit; a node crash between the reservation and its commit/refund would otherwise leak
/// the debit forever (money destroyed with no record anywhere). Every scope journals its operation
/// ids BEFORE reserving and closes the entry once the payment is settled; a restarting node replays
/// the open legs of every entry with the SAME ids - the banking command ledger makes each leg
/// exactly-once - so the payment ends exactly once no matter where the crash landed:
/// crash before the reserve reached the WA -> the replayed reserve refuses or applies fresh, and the
/// refund only runs when the reserve leg reports success; crash after the reserve -> the reserve
/// replay dedupes to the recorded result and the refund returns the money; crash after the refund
/// but before the journal close -> both legs dedupe; crash after the commit was journaled -> the
/// credit replay dedupes or applies, and only a refused credit is refunded.
/// <para>
/// SE-1226: a leg the World Authority did not answer in time has an unknown outcome, not a failed one.
/// It may still apply (the live WA applied credits 10 s late, and the refund that followed created the
/// money twice). The same settle path therefore runs in the background for live payments too: it repeats
/// a leg with its own id until the WA answers yes or no, and refunds only on a definite no. The credit and
/// refund legs no longer wait on the game thread.
/// </para>
/// <para>
/// SE-1525: a live store trade no longer waits for its reserve either. The node approves it against its replica
/// (<see cref="StorePaymentHolds"/>), journals one "async" entry with all three ids when the trade commits, and the
/// worker sends the reserve, then the credit. A reserve the WA refuses (the payer spent the money on another node in
/// between) is clawed back: the WA takes what the payer has and books the rest as store debt, and the payee is paid.
/// Nothing reaches the WA before the commit, so a trade that never commits needs no settling.
/// </para>
/// </summary>
internal static class StorePaymentJournal
{
    private static readonly object Sync = new object();
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);
    private static string m_path;
    private static bool m_ready;
    private static bool m_reconciled;

    private sealed record Entry(
        string Op,
        Guid ReserveId,
        Guid RefundId,
        long Payer,
        long Amount,
        Guid CreditId = default,
        long Payee = 0,
        long Credit = 0,
        bool Async = false,
        [property: System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault
        )]
            Guid ContractOperation = default,
        [property: System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault
        )]
            bool Transfer = false,
        [property: System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault
        )]
            Guid SettleOperation = default,
        [property: System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault
        )]
            string SettlePayload = null,
        [property: System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault
        )]
            string SettleContract = null,
        // SE-2499: its legs carry a StorePaymentPlan. Entries an older build journaled have none, so their legs keep the
        // payload (and the command ledger fingerprint) they were first sent with.
        [property: System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault
        )] bool Planned = false
    );

    /// <summary>The plan of the leg this thread is sending, for MyBankingSystemPatch.ChangeBalanceWithOperation.</summary>
    [ThreadStatic]
    private static StorePaymentPlan t_plan;

    internal static StorePaymentPlan CurrentPlan => t_plan;

    /// <summary>Runs <paramref name="send"/> with the leg's plan set, when <paramref name="entry"/> has one.</summary>
    private static T Planned<T>(Entry entry, string leg, Func<T> send)
    {
        StorePaymentPlan previous = t_plan;
        t_plan = entry.Planned ? PlanOf(entry, leg) : null;
        try
        {
            return send();
        }
        finally
        {
            t_plan = previous;
        }
    }

    private static StorePaymentPlan PlanOf(Entry entry, string leg) =>
        new(entry.ReserveId, leg, entry.Async, entry.Payee, entry.Credit);

    /// <summary>
    /// A blocking reserve. Until the credit leg names the payee, its plan names the payer: that tells the World Authority
    /// that this node ends every payment, also one without a payee (<see cref="StorePaymentOrphans.Completion"/>).
    /// </summary>
    private static Entry ReserveOf(Guid reserveId, Guid refundId, long payer, long amount) =>
        new("reserve", reserveId, refundId, payer, amount, Payee: payer, Planned: true);

    /// <summary>The blocking reserve of a new store payment, sent with its plan (SE-2499).</summary>
    internal static bool SendReserve(Guid reserveId, long payer, Func<bool> send) =>
        Planned(ReserveOf(reserveId, Guid.Empty, payer, 0), "reserve", send);

    /// <summary><paramref name="Reserved"/>: the reserve leg is known to have applied, so only the refund is left.</summary>
    private sealed record Work(
        Func<long, long, Guid, bool> Change,
        Entry Reserve,
        Entry Commit,
        bool Reserved,
        string Verb,
        Func<BankingAuthorityRequest, Guid, BankingAuthorityResult> Command = null,
        Action<long> Settled = null
    );

    /// <summary>SE-1525 test knobs, zero in production: the worker waits before a payment until this
    /// <see cref="Environment.TickCount64"/>, and between a reserve and its credit this long.</summary>
    internal static long TestHoldUntil;
    internal static int TestHoldAfterReserveMs;

    internal static void Install()
    {
        string data = Environment.GetEnvironmentVariable("CLUSTER_DATA_ROOT");
        if (string.IsNullOrWhiteSpace(data))
            return;
        m_path = Path.Combine(Path.GetFullPath(data), "cluster", "store-payments.jsonl");
        m_ready = true;
    }

    internal static void Reserve(Guid reserveId, Guid refundId, long payer, long amount) =>
        Append(ReserveOf(reserveId, refundId, payer, amount));

    internal static void Close(Guid reserveId, Guid contractOperation = default) =>
        Append(
            new Entry("closed", reserveId, Guid.Empty, 0, 0, ContractOperation: contractOperation)
        );

    /// <summary>SE-2209: a contract settlement whose legs wait for the World Authority's answer.</summary>
    internal static void OpenSettleGate(Guid operation, string payload) =>
        Append(new Entry("settle", operation, Guid.Empty, 0, 0, SettlePayload: payload));

    internal static void CloseSettleGate(Guid operation) => Close(operation);

    /// <summary>SE-2334: a blocking contract settlement about to be sent; <see cref="Close"/> ends it.</summary>
    internal static void OpenSettlement(Guid operation, string payload, string contract) =>
        Append(
            new Entry(
                "settle-sync",
                operation,
                Guid.Empty,
                0,
                0,
                SettlePayload: payload,
                SettleContract: contract
            )
        );

    internal static void CommitWithoutDeposit(Guid operation) =>
        Append(new Entry("contract", Guid.Empty, Guid.Empty, 0, 0, ContractOperation: operation));

    /// <summary>
    /// The payment did not commit: the reserve was refused, unanswered or applied without a settlement. Settles in the
    /// background; <paramref name="reserved"/> skips asking again for a reserve the World Authority already approved.
    /// </summary>
    internal static void Abandon(
        Func<long, long, Guid, bool> change,
        Guid reserveId,
        Guid refundId,
        long payer,
        long amount,
        bool reserved
    ) =>
        Enqueue(
            new Work(
                change,
                ReserveOf(reserveId, refundId, payer, amount),
                null,
                reserved,
                "settled"
            )
        );

    /// <summary>Journals the credit leg before it is sent, then settles it in the background.</summary>
    internal static void Commit(
        Func<long, long, Guid, bool> change,
        Guid reserveId,
        Guid refundId,
        long payer,
        long amount,
        Guid creditId,
        long payee,
        long credit,
        Guid contractOperation = default
    )
    {
        var commit = new Entry(
            "commit",
            reserveId,
            refundId,
            payer,
            amount,
            creditId,
            payee,
            credit,
            ContractOperation: contractOperation,
            Planned: true
        );
        Append(commit);
        Enqueue(
            new Work(change, ReserveOf(reserveId, refundId, payer, amount), commit, true, "settled")
        );
    }

    /// <summary>
    /// SE-1525: journals a store payment the node already finished, then settles it in the background: the reserve, then
    /// the credit, a clawback if the reserve is refused. <paramref name="payee"/> 0 has no credit leg.
    /// </summary>
    internal static void CommitAsync(
        Func<BankingAuthorityRequest, Guid, BankingAuthorityResult> command,
        Guid reserveId,
        Guid refundId,
        long payer,
        long amount,
        Guid creditId,
        long payee,
        long credit,
        Guid contractOperation = default
    )
    {
        var entry = new Entry(
            "async",
            reserveId,
            refundId,
            payer,
            amount,
            creditId,
            payee,
            credit,
            Async: true,
            ContractOperation: contractOperation,
            Planned: true
        );
        Append(entry);
        Enqueue(new Work(null, entry, entry, false, "settled", command));
    }

    /// <summary>
    /// SE-2333: a blocking balance change or transfer (<paramref name="request"/>, sent under <paramref name="operation"/>)
    /// the World Authority did not answer. Its caller got the exception. Journaled, then asked again in the background
    /// until the WA answers; one that applied is undone under <paramref name="undo"/>.
    /// </summary>
    internal static void Unanswered(
        Func<BankingAuthorityRequest, Guid, BankingAuthorityResult> command,
        Guid operation,
        Guid undo,
        BankingAuthorityRequest request
    )
    {
        var entry = new Entry(
            "unanswered",
            operation,
            undo,
            request.OwnerId,
            request.Amount,
            Payee: request.ToId
        );
        Append(entry);
        Enqueue(new Work(null, entry, null, false, "settled", command));
    }

    /// <summary>Self-test: settles one SE-2333 unanswered command on the calling thread, as the worker would.</summary>
    internal static void SettleUnansweredNow(
        Func<BankingAuthorityRequest, Guid, BankingAuthorityResult> command,
        Guid operation,
        Guid undo,
        BankingAuthorityRequest request
    ) =>
        SettleUnanswered(
            new Work(
                null,
                new Entry(
                    "unanswered",
                    operation,
                    undo,
                    request.OwnerId,
                    request.Amount,
                    Payee: request.ToId
                ),
                null,
                false,
                "self-test",
                command
            )
        );

    /// <summary>
    /// SE-2193: journals a balance change or transfer the node already applied to its replica and settles it like an
    /// SE-1525 store payment: <paramref name="payer"/> 0 is a credit alone, <paramref name="payee"/> 0 a debit alone.
    /// <paramref name="settled"/> gets the banking version that carries the last leg, on the outbox worker.
    /// </summary>
    internal static void SettleBanking(
        Func<BankingAuthorityRequest, Guid, BankingAuthorityResult> command,
        long payer,
        long amount,
        long payee,
        long credit,
        Action<long> settled
    )
    {
        Settle(
            command,
            new Entry(
                "async",
                Guid.NewGuid(),
                Guid.NewGuid(),
                payer,
                amount,
                Guid.NewGuid(),
                payee,
                credit,
                Async: true
            ),
            settled
        );
    }

    /// <summary>
    /// SE-2193: journals a transfer between two accounts the node already applied to its replica, and settles it as one
    /// atomic WA "Transfer": all or nothing, so two nodes spending the same money admit exactly one transfer. A refused
    /// one moves nothing at the WA, and the next snapshot takes it back from both replica accounts.
    /// <paramref name="settled"/> gets the WA's banking version, also on a refusal.
    /// </summary>
    internal static void SettleTransfer(
        Func<BankingAuthorityRequest, Guid, BankingAuthorityResult> command,
        long from,
        long to,
        long amount,
        Action<long> settled
    ) =>
        Settle(
            command,
            new Entry(
                "async",
                Guid.NewGuid(),
                Guid.NewGuid(),
                from,
                amount,
                Guid.Empty,
                to,
                amount,
                Async: true,
                Transfer: true
            ),
            settled
        );

    private static void Settle(
        Func<BankingAuthorityRequest, Guid, BankingAuthorityResult> command,
        Entry entry,
        Action<long> settled
    )
    {
        // SE-2209: a leg of a contract Finish or Fail pays only if the World Authority admits the settlement.
        if (ContractLedger.CurrentSettleGate is { } gate)
            entry = entry with { SettleOperation = gate.Operation };
        Append(entry);
        Enqueue(new Work(null, entry, entry, false, "banking", command, settled));
    }

    /// <summary>Self-test: settles one SE-1525 payment on the calling thread, as the background worker would.</summary>
    internal static long SettleAsyncNow(
        Func<BankingAuthorityRequest, Guid, BankingAuthorityResult> command,
        Guid reserveId,
        Guid refundId,
        long payer,
        long amount,
        Guid creditId,
        long payee,
        long credit
    )
    {
        var entry = new Entry(
            "async",
            reserveId,
            refundId,
            payer,
            amount,
            creditId,
            payee,
            credit,
            Async: true
        );
        return SettleAsync(new Work(null, entry, entry, false, "self-test", command));
    }

    /// <summary>Self-test: settles one payment on the calling thread, as the background worker would.</summary>
    internal static void SettleNow(
        Func<long, long, Guid, bool> change,
        Guid reserveId,
        Guid refundId,
        long payer,
        long amount,
        bool reserved,
        Guid creditId = default,
        long payee = 0,
        long credit = 0
    ) =>
        Settle(
            new Work(
                change,
                new Entry("reserve", reserveId, refundId, payer, amount),
                creditId == Guid.Empty
                    ? null
                    : new Entry(
                        "commit",
                        reserveId,
                        refundId,
                        payer,
                        amount,
                        creditId,
                        payee,
                        credit
                    ),
                reserved,
                "self-test"
            )
        );

    /// <summary>SE-1883: journal appends so far and their total and longest time, for the store payment bench.</summary>
    internal static long AppendCount,
        AppendTicks,
        AppendMaxTicks;

    private static void Append(Entry entry)
    {
        if (!m_ready)
            return;
        long started = Stopwatch.GetTimestamp();
        long acquired = 0,
            flushStarted = 0,
            flushEnded = 0;
        try
        {
            lock (Sync)
            {
                acquired = Stopwatch.GetTimestamp();
                Directory.CreateDirectory(Path.GetDirectoryName(m_path));
                using FileStream stream = new FileStream(
                    m_path,
                    FileMode.Append,
                    FileAccess.Write,
                    FileShare.Read
                );
                using StreamWriter writer = new StreamWriter(stream);
                writer.WriteLine(JsonSerializer.Serialize(entry));
                writer.Flush();
                flushStarted = Stopwatch.GetTimestamp();
                try
                {
                    stream.Flush(true);
                }
                finally
                {
                    flushEnded = Stopwatch.GetTimestamp();
                }
            }
        }
        finally
        {
            long ended = Stopwatch.GetTimestamp();
            long ticks = ended - started;
            HitchRecorder.AddTicks(HitchRecorder.Bucket.StoreJournal, ticks);
            HitchRecorder.AddTicks(
                HitchRecorder.Bucket.StoreJournalLock,
                (acquired != 0 ? acquired : ended) - started
            );
            if (acquired != 0)
            {
                // Include directory creation, open, serialization and the buffered write.
                long writeEnded = flushStarted != 0 ? flushStarted : ended;
                HitchRecorder.AddTicks(
                    HitchRecorder.Bucket.StoreJournalAppend,
                    writeEnded - acquired
                );
            }
            if (flushStarted != 0)
                HitchRecorder.AddTicks(
                    HitchRecorder.Bucket.StoreJournalFsync,
                    flushEnded - flushStarted
                );
            Interlocked.Increment(ref AppendCount);
            Interlocked.Add(ref AppendTicks, ticks);
            long max;
            while ((max = Interlocked.Read(ref AppendMaxTicks)) < ticks)
                if (Interlocked.CompareExchange(ref AppendMaxTicks, ticks, max) == max)
                    break;
        }
    }

    /// <summary>
    /// Queues the open legs of every journaled payment for settling, once per process. Reads the journal file, so
    /// callers run it off the game thread.
    /// </summary>
    internal static void Reconcile(
        Func<long, long, Guid, bool> change,
        Func<BankingAuthorityRequest, Guid, BankingAuthorityResult> command
    )
    {
        if (!m_ready || m_reconciled)
            return;
        m_reconciled = true;
        if (!File.Exists(m_path))
        {
            ContractLedger.RecoverPlayerAccepts(
                Path.GetDirectoryName(m_path),
                new Dictionary<Guid, Guid>()
            );
            StorePaymentOrphans.ReportReconcile(Array.Empty<Guid>()); // SE-2499: nothing here
            return;
        }
        List<Entry> entries = ReadEntries();
        ContractLedger.RecoverPlayerAccepts(
            Path.GetDirectoryName(m_path),
            ContractOperations(entries)
        );
        HashSet<Guid> closed = entries
            .Where(entry => entry.Op == "closed")
            .Select(entry => entry.ReserveId)
            .ToHashSet();
        // SE-2499: before any leg is sent again, so the World Authority knows which of its earlier finishes this
        // journal overrides; it answers once it has applied the report.
        StorePaymentOrphans.ReportReconcile(
            entries
                .Where(entry =>
                    entry.Op is "reserve" or "async" && !closed.Contains(entry.ReserveId)
                )
                .Select(entry => entry.ReserveId)
                .Distinct()
                .ToArray()
        );
        // SE-2334: settlements the node asked for and whose transition it never saw end.
        foreach (
            Entry entry in entries.Where(entry =>
                entry.Op == "settle-sync" && !closed.Contains(entry.ReserveId)
            )
        )
        {
            try
            {
                ContractLedger.RestoreSettlement(
                    entry.ReserveId,
                    entry.SettlePayload,
                    entry.SettleContract
                );
            }
            catch (Exception exception)
            {
                Console.WriteLine(
                    "[ClusterPlugin] ERROR: journaled contract settlement unreadable operation="
                        + entry.ReserveId
                        + " error="
                        + exception.Message
                );
            }
        }
        Dictionary<Guid, Entry> commits = entries
            .Where(entry => entry.Op == "commit")
            .GroupBy(entry => entry.ReserveId)
            .ToDictionary(group => group.Key, group => group.Last());
        foreach (
            Entry entry in entries.Where(entry =>
                entry.Op == "settle" && !closed.Contains(entry.ReserveId)
            )
        )
            ContractLedger.RestoreSettleGate(entry.ReserveId, entry.SettlePayload);
        foreach (
            Entry entry in entries.Where(entry =>
                entry.Op == "reserve" && !closed.Contains(entry.ReserveId)
            )
        )
        {
            commits.TryGetValue(entry.ReserveId, out Entry commit);
            Enqueue(new Work(change, entry, commit, commit != null, "reconciled"));
        }
        // SE-1525: a finished trade the node died before settling; its ids make every leg exactly-once.
        foreach (
            Entry entry in entries.Where(entry =>
                entry.Op == "async" && !closed.Contains(entry.ReserveId)
            )
        )
            Enqueue(new Work(null, entry, entry, false, "reconciled", command));
        // SE-2333: a blocking change the node gave up on before it died.
        foreach (
            Entry entry in entries.Where(entry =>
                entry.Op == "unanswered" && !closed.Contains(entry.ReserveId)
            )
        )
            Enqueue(new Work(null, entry, null, false, "reconciled", command));
    }

    private static List<Entry> ReadEntries()
    {
        lock (Sync)
            return !File.Exists(m_path)
                ? new List<Entry>()
                : File.ReadAllLines(m_path)
                    .Where(line => !string.IsNullOrWhiteSpace(line))
                    .Select(line =>
                    {
                        try
                        {
                            return JsonSerializer.Deserialize<Entry>(line);
                        }
                        catch
                        {
                            return null;
                        }
                    })
                    .Where(entry => entry != null)
                    .ToList();
    }

    private static Dictionary<Guid, Guid> ContractOperations(IEnumerable<Entry> entries) =>
        entries
            .Where(entry => entry.ContractOperation != Guid.Empty)
            .GroupBy(entry => entry.ContractOperation)
            .ToDictionary(
                group => group.Key,
                group => group.FirstOrDefault(entry => entry.Op == "closed")?.ReserveId ?? default
            );

    /// <summary>The contract grants whose payment decision is in the journal, with the blocking reserve that paid the
    /// deposit, if one did. Reads the file, so callers run it off the game thread.</summary>
    internal static Dictionary<Guid, Guid> ContractOperations() =>
        m_ready ? ContractOperations(ReadEntries()) : new Dictionary<Guid, Guid>();

    // SE-2193: on the WA outbox, so a payment settles in order with the node's other queued WA commands.
    private static void Enqueue(Work work) => WaOutbox.Enqueue("store-payment", () => Run(work));

    private static void Run(Work work)
    {
        try
        {
            long holdUntil = Interlocked.Read(ref TestHoldUntil);
            while (Environment.TickCount64 < holdUntil)
            {
                Thread.Sleep(50);
                holdUntil = Interlocked.Read(ref TestHoldUntil);
            }
            Guid settle = work.Reserve.SettleOperation;
            if (settle != Guid.Empty && !ContractLedger.SettleAdmitted(settle))
            {
                // The World Authority settled the contract elsewhere: the replica's change here goes with the next snapshot.
                Console.WriteLine(
                    "[ClusterPlugin] store payment "
                        + work.Verb
                        + " skipped reserve="
                        + work.Reserve.ReserveId
                        + " settle="
                        + settle
                        + " reason=contract settlement refused"
                );
                work.Settled?.Invoke(0);
                Close(work.Reserve.ReserveId);
                return;
            }
            if (work.Reserve.Op == "unanswered")
                SettleUnanswered(work);
            else if (work.Reserve.Async)
                SettleAsync(work);
            else
                Settle(work);
        }
        catch (Exception exception)
        {
            // Left open: the next restart retries with the same ids, which stays exactly-once.
            Console.WriteLine(
                "[ClusterPlugin] store payment "
                    + work.Verb
                    + " failed reserve="
                    + work.Reserve.ReserveId
                    + " error="
                    + SecretRedactor.Redact(exception.Message)
            );
        }
    }

    private static void Settle(Work work)
    {
        Entry reserve = work.Reserve;
        Entry commit = work.Commit;
        bool reserved = work.Reserved;
        bool credited = false,
            refunded = false;
        if (commit != null)
            credited = Answer(
                work,
                "credit",
                () =>
                    Planned(
                        commit,
                        "credit",
                        () => work.Change(commit.Payee, commit.Credit, commit.CreditId)
                    )
            );
        else if (!reserved)
            reserved = Answer(
                work,
                "reserve",
                () =>
                    Planned(
                        reserve,
                        "reserve",
                        () => work.Change(reserve.Payer, -reserve.Amount, reserve.ReserveId)
                    )
            );
        // Only a definite no to the credit, or a reserve that applied without a settlement, gives the payer back the money.
        if (reserved && !credited)
            refunded = Answer(
                work,
                "refund",
                () =>
                    Planned(
                        reserve,
                        "refund",
                        () => work.Change(reserve.Payer, reserve.Amount, reserve.RefundId)
                    )
            );
        Console.WriteLine(
            "[ClusterPlugin] store payment "
                + work.Verb
                + " reserve="
                + reserve.ReserveId
                + " payer="
                + reserve.Payer
                + " amount="
                + reserve.Amount
                + " reserved="
                + reserved
                + " refunded="
                + refunded
                + " credited="
                + credited
                + (
                    commit == null
                        ? string.Empty
                        : " payee=" + commit.Payee + " credit=" + commit.Credit
                )
        );
        if (reserved && !credited && !refunded)
            Console.WriteLine(
                "[ClusterPlugin] ERROR: store payment refund refused reserve="
                    + reserve.ReserveId
                    + " payer="
                    + reserve.Payer
                    + " amount="
                    + reserve.Amount
            );
        Close(reserve.ReserveId);
    }

    /// <summary>
    /// SE-1525: settles a store payment the node finished on its own: the reserve, then the credit. A refused reserve is
    /// clawed back (the WA collects what the payer has and books the rest as debt) and the payee is still paid, so the
    /// trade the node finished stays paid in full. Returns the banking version that carries the last leg.
    /// </summary>
    private static long SettleAsync(Work work)
    {
        Entry entry = work.Reserve;
        long version = 0;
        BankingAuthorityResult Leg(string leg, BankingAuthorityRequest request, Guid operation)
        {
            if (entry.Planned)
                request = request with { Plan = PlanOf(entry, leg) };
            BankingAuthorityResult result = Answer(
                work,
                leg,
                () => work.Command(request, operation)
            );
            version = Math.Max(version, result.Version);
            return result;
        }
        if (entry.Transfer)
        {
            bool moved = Leg(
                "transfer",
                new BankingAuthorityRequest("Transfer", entry.Payer, entry.Amount, entry.Payee),
                entry.ReserveId
            ).Success;
            Console.WriteLine(
                "[ClusterPlugin] banking transfer "
                    + work.Verb
                    + " operation="
                    + entry.ReserveId
                    + " from="
                    + entry.Payer
                    + " to="
                    + entry.Payee
                    + " amount="
                    + entry.Amount
                    + " moved="
                    + moved
                    + " version="
                    + version
            );
            work.Settled?.Invoke(version);
            Close(entry.ReserveId);
            return version;
        }
        // SE-2193: payer 0 is a credit alone.
        bool reserved =
            entry.Payer == 0
            || Leg(
                "reserve",
                new BankingAuthorityRequest("Change", entry.Payer, -entry.Amount),
                entry.ReserveId
            ).Success;
        long collected = entry.Amount,
            debt = 0;
        bool clawed = false;
        if (!reserved)
        {
            // The refund id is free here: a refused reserve has nothing to refund.
            BankingAuthorityResult clawback = Leg(
                "clawback",
                new BankingAuthorityRequest("Collect", entry.Payer, entry.Amount),
                entry.RefundId
            );
            clawed = clawback.Success;
            collected = clawback.Collected;
            debt = clawback.Debt;
        }
        int pause = TestHoldAfterReserveMs;
        if (pause > 0)
            Thread.Sleep(pause);
        bool credited = false,
            refunded = false;
        if (entry.Payee != 0 && entry.Credit > 0)
        {
            credited = Leg(
                "credit",
                new BankingAuthorityRequest("Change", entry.Payee, entry.Credit),
                entry.CreditId
            ).Success;
            // A refused credit (no such account any more) gives the payer back what was taken from it.
            if (!credited && reserved)
                refunded = Leg(
                    "refund",
                    new BankingAuthorityRequest("Change", entry.Payer, entry.Amount),
                    entry.RefundId
                ).Success;
        }
        bool paid = credited || entry.Payee == 0 || entry.Credit <= 0;
        string line =
            "store payment "
            + work.Verb
            + " reserve="
            + entry.ReserveId
            + " payer="
            + entry.Payer
            + " amount="
            + entry.Amount
            + " reserved="
            + reserved
            + " refunded="
            + refunded
            + " credited="
            + credited
            + (
                entry.Payee == 0
                    ? string.Empty
                    : " payee=" + entry.Payee + " credit=" + entry.Credit
            )
            + (
                reserved
                    ? string.Empty
                    : " clawback=" + clawed + " collected=" + collected + " debt=" + debt
            )
            + " version="
            + version;
        // A clawback or a credit that did not land moves money outside the trade's own legs: the game log gets it.
        if (reserved && paid)
            Console.WriteLine("[ClusterPlugin] " + line);
        else if (!reserved && clawed && paid)
            MyLog.Default?.WriteLineAndConsole("[ClusterPlugin] " + line);
        else
            MyLog.Default?.WriteLineAndConsole("[ClusterPlugin] ERROR: " + line);
        if (!reserved && clawed && debt > 0)
            TellDebt(entry.Payer, collected, debt);
        if (work.Settled != null)
            work.Settled(version);
        else if (work.Verb != "self-test")
            StorePaymentHolds.End(entry.Payer, entry.Amount, version);
        Close(entry.ReserveId);
        return version;
    }

    /// <summary>
    /// SE-2333: asks the WA again for a blocking command's answer under its own id, and undoes a command that applied: a
    /// change with the opposite amount, a transfer in the other direction. An undo the WA refuses (the money was spent in
    /// between) is logged as an error.
    /// </summary>
    private static void SettleUnanswered(Work work)
    {
        Entry entry = work.Reserve;
        bool transfer = entry.Payee != 0;
        BankingAuthorityRequest request = transfer
            ? new BankingAuthorityRequest("Transfer", entry.Payer, entry.Amount, entry.Payee)
            : new BankingAuthorityRequest("Change", entry.Payer, entry.Amount);
        BankingAuthorityRequest undo = transfer
            ? new BankingAuthorityRequest("Transfer", entry.Payee, entry.Amount, entry.Payer)
            : new BankingAuthorityRequest("Change", entry.Payer, -entry.Amount);
        bool applied = Answer(
            work,
            "command",
            () => work.Command(request, entry.ReserveId)
        ).Success;
        bool undone =
            applied && Answer(work, "undo", () => work.Command(undo, entry.RefundId)).Success;
        string line =
            "banking command "
            + work.Verb
            + " kind="
            + request.Kind
            + " operation="
            + entry.ReserveId
            + " owner="
            + entry.Payer
            + (transfer ? " to=" + entry.Payee : string.Empty)
            + " amount="
            + entry.Amount
            + " applied="
            + applied
            + " undone="
            + undone;
        if (applied && !undone)
            MyLog.Default?.WriteLineAndConsole("[ClusterPlugin] ERROR: " + line);
        else
            Console.WriteLine("[ClusterPlugin] " + line);
        Close(entry.ReserveId);
    }

    /// <summary>
    /// SE-2193 (P2-WA-00): a payment this node approved against its replica was refused at the World Authority because
    /// the money went on another node first. The WA took what was there and booked the rest as debt, which the payer's
    /// next income pays off. The payer hears it here, if they are on this node.
    /// </summary>
    private static void TellDebt(long payer, long collected, long debt) =>
        Sandbox.MySandboxGame.Static?.Invoke(
            () =>
            {
                bool online =
                    Sandbox.Game.World.MySession.Static?.Players.IsPlayerOnline(payer) == true;
                Console.WriteLine(
                    $"[ClusterPlugin] store debt notice payer={payer} collected={collected} debt={debt} online={online}"
                );
                if (!online)
                    return;
                Sandbox.Game.MyVisualScriptLogicProvider.SendChatMessage(
                    $"A payment of {collected + debt} SC made a moment ago found your balance already spent on another server. "
                        + $"{collected} SC was taken now; {debt} SC is owed and comes out of your next income.",
                    "Bank",
                    payer
                );
            },
            "ClusterPlugin store debt notice"
        );

    /// <summary>
    /// The World Authority's yes or no to one leg. Anything else (a timeout, a lost link, a generation change) says
    /// nothing about whether the leg applied, so the same operation id is sent again until the WA answers.
    /// </summary>
    private static T Answer<T>(Work work, string leg, Func<T> send)
    {
        TimeSpan backoff = TimeSpan.FromSeconds(1);
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return send();
            }
            catch (Exception exception)
            {
                Console.WriteLine(
                    "[ClusterPlugin] store payment "
                        + leg
                        + " unanswered reserve="
                        + work.Reserve.ReserveId
                        + " attempt="
                        + attempt
                        + " retry_ms="
                        + (long)backoff.TotalMilliseconds
                        + " error="
                        + SecretRedactor.Redact(exception.Message)
                );
            }
            Thread.Sleep(backoff);
            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
        }
    }
}
