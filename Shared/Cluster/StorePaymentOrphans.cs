using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Sandbox.ModAPI;
using VRage.Utils;

namespace ClusterPlugin;

/// <summary>
/// SE-2499: the World Authority finishes a store payment whose node died and did not come back on its data root.
/// <para>
/// A node journals each store payment and settles its legs (reserve, then credit or refund; SE-1525's async payments
/// claw back a refused reserve) in the background. Only a process started on the same data root replays an open entry,
/// and under node control a failed node id never comes back. Each leg now carries a <see cref="StorePaymentPlan"/>, so
/// the World Authority knows the payment from its first leg on: who pays how much, and for an async payment who gets
/// what. It keeps the payment until a leg ends it. When the node's epoch is gone, it runs the missing legs itself, as
/// the node's journal would have: an async payment is credited (after a clawback if its reserve was refused), a blocking
/// one that took the payer's money without a credit is refunded. From then on it refuses every leg of that payment, so
/// a late leg of the dead epoch, or a same-root restart replaying its journal, changes nothing.
/// </para>
/// <para>
/// Not covered: a payment none of whose legs reached the World Authority. Nothing moved at the World Authority then;
/// the trade itself is in the dead node's unit, which goes back to its last save.
/// </para>
/// <para>
/// A blocking payment without a payee ends too: with a credit of 0 to the payer, or for a player's contract with the
/// confirmation of the acceptance (<see cref="Keep"/>). Builds up to 0.4.25 told the World Authority nothing, so their
/// finished payments wait in saved worlds. Those name nobody as payee and are dropped without a refund.
/// </para>
/// Game thread of the World Authority only, like the banking commands.
/// </summary>
internal static class StorePaymentOrphans
{
    internal sealed record Awaiting(
        Guid ReserveId,
        string Origin,
        bool Async,
        long Payer,
        long Amount,
        long Payee,
        long Credit,
        DateTime SeenUtc,
        bool Reserved = false,
        bool Clawed = false,
        bool CreditRefused = false,
        long Epoch = 0
    );

    private sealed record Stored(
        Awaiting[] Awaiting,
        Guid[] Settled,
        Dictionary<string, Report> Reports = null,
        Awaiting[] Refunded = null
    );

    /// <summary>The origin of the legs the World Authority runs itself.</summary>
    internal const string Self = "wa-orphan";
    private const string Variable = "ClusterStorePaymentOrphans";
    private const int Kept = 4096;
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(30);

    private static Dictionary<Guid, Awaiting> m_awaiting;
    private static List<Guid> m_settled;
    private static HashSet<Guid> m_settledSet;
    private static Dictionary<string, Report> m_reports;
    private static Dictionary<Guid, Awaiting> m_refunded;
    private static object m_session;

    /// <summary>A leg of a payment the World Authority already finished: refused.</summary>
    internal static bool Refuses(string origin, BankingAuthorityRequest request)
    {
        if (request.Plan == null || origin == Self)
            return false;
        Load();
        if (!m_settledSet.Contains(request.Plan.ReserveId))
            return false;
        MyLog.Default?.WriteLineAndConsole(
            "[ClusterPlugin] store_payment_orphan_leg_refused reserve="
                + request.Plan.ReserveId
                + " leg="
                + request.Plan.Leg
                + " origin="
                + origin
        );
        return true;
    }

    /// <summary>After a planned leg ran: the payment is kept until a leg ends it.</summary>
    internal static void Observe(string origin, BankingAuthorityRequest request, bool success)
    {
        StorePaymentPlan plan = request.Plan;
        if (plan == null || origin == Self)
            return;
        Load();
        m_awaiting.TryGetValue(plan.ReserveId, out Awaiting payment);
        payment ??= new Awaiting(
            plan.ReserveId,
            origin,
            plan.Async,
            0,
            0,
            plan.Payee,
            plan.Credit,
            DateTime.UtcNow
        );
        if (plan.Payee != 0)
            payment = payment with { Payee = plan.Payee, Credit = plan.Credit };
        bool ended = false;
        switch (plan.Leg)
        {
            case "reserve":
                payment = payment with
                {
                    Payer = request.OwnerId,
                    Amount = -request.Amount,
                    Reserved = success,
                };
                // A refused blocking reserve took nothing; an async one is clawed back next.
                ended = !success && !plan.Async || success && plan.Async && !Credits(payment);
                break;
            case "clawback":
                payment = payment with
                {
                    Payer = request.OwnerId,
                    Amount = request.Amount,
                    Clawed = success,
                };
                ended = !Credits(payment);
                break;
            case "credit":
                payment = payment with { CreditRefused = !success };
                ended = success;
                break;
            case "refund":
                ended = true;
                break;
        }
        if (ended)
            m_awaiting.Remove(plan.ReserveId);
        else
        {
            m_awaiting[plan.ReserveId] = payment;
            if (m_awaiting.Count > Kept)
            {
                Awaiting dropped = m_awaiting.Values.MinBy(entry => entry.SeenUtc);
                m_awaiting.Remove(dropped.ReserveId);
                MyLog.Default?.WriteLineAndConsole(
                    "[ClusterPlugin] ERROR: store_payment_awaiting_full dropped reserve="
                        + dropped.ReserveId
                        + " origin="
                        + dropped.Origin
                );
            }
        }
        Save();
    }

    private static bool Credits(Awaiting payment) => payment.Payee != 0 && payment.Credit > 0;

    /// <summary>Whether a payment is old enough that the node rows are worth reading.</summary>
    internal static bool Due(DateTime now)
    {
        Load();
        return m_awaiting.Values.Any(entry => now - entry.SeenUtc >= Grace);
    }

    /// <summary>A blocking payment of a build that never told the World Authority when one without a payee ended.</summary>
    private static bool Dropped(Awaiting payment) => !payment.Async && payment.Payee == 0;

    /// <summary>
    /// The legs the World Authority runs for a payment whose node is gone, in order. A refund after a credit only runs
    /// when the credit is refused (<see cref="Leg.OnlyIfCreditRefused"/>).
    /// </summary>
    internal static List<Leg> Completion(Awaiting payment)
    {
        var legs = new List<Leg>();
        if (payment.Async)
        {
            if (!payment.Reserved && !payment.Clawed)
                legs.Add(new Leg("clawback", "Collect", payment.Payer, payment.Amount));
            if (Credits(payment) && !payment.CreditRefused)
            {
                legs.Add(new Leg("credit", "Change", payment.Payee, payment.Credit));
                if (payment.Reserved)
                    legs.Add(new Leg("refund", "Change", payment.Payer, payment.Amount, true));
            }
            else if (payment.CreditRefused && payment.Reserved)
                legs.Add(new Leg("refund", "Change", payment.Payer, payment.Amount));
        }
        else if (payment.Reserved && !Dropped(payment))
            // Blocking: the credit never arrived (or was refused), so the payer gets the money back.
            legs.Add(new Leg("refund", "Change", payment.Payer, payment.Amount));
        return legs;
    }

    internal sealed record Leg(
        string Name,
        string Kind,
        long Owner,
        long Amount,
        bool OnlyIfCreditRefused = false
    );

    /// <summary>What a node's journal held when the node started (<see cref="ReportReconcile"/>).</summary>
    internal sealed record Report(long Epoch, Guid[] Open, DateTime ReportedUtc);

    /// <summary>What the World Authority does with a payment it has kept past the grace.</summary>
    internal enum Verdict
    {
        Alive, // the epoch that sent its legs still runs
        Stamp, // the origin runs, and this is the first time the payment is checked: that epoch sent it
        Wait, // a newer epoch of the same node id runs and has not reported its journal yet
        Node, // that newer epoch's journal has the payment: its own replay finishes it
        Finish, // nobody will: the World Authority runs the missing legs
    }

    /// <summary>
    /// SE-2499: a newer epoch of the same node id may be a restart on the same data root, whose journal replays the
    /// payment, credit included, or a new data root, which has nothing. Only that node knows, so the World Authority
    /// waits for its report. A fixed wait was not enough: a blocking payment's credit still on its way from a restarted
    /// node would find the payment refunded, and the buyer kept the goods for free (WaLedger model,
    /// MainLiveSameIdNoWait).
    /// </summary>
    internal static Verdict Decide(Awaiting payment, ContractLedger.NodeRow origin, Report report)
    {
        if (origin is not { Live: true })
            return Verdict.Finish;
        bool reported = report != null && report.Epoch == origin.Epoch;
        // Checked for the first time: the live epoch sent the legs, unless it reported a start after they came.
        bool newer =
            payment.Epoch == 0
                ? reported && report.ReportedUtc > payment.SeenUtc
                : origin.Epoch != payment.Epoch;
        if (!newer)
            return payment.Epoch == 0 ? Verdict.Stamp : Verdict.Alive;
        if (!reported)
            return Verdict.Wait;
        return report.Open.Contains(payment.ReserveId) ? Verdict.Node : Verdict.Finish;
    }

    /// <summary>
    /// World Authority game thread, with the Registry's node rows: finishes each payment whose node epoch is gone and
    /// whose node id, if it runs again, did not find the payment in its journal.
    /// </summary>
    internal static void Settle(IReadOnlyList<ContractLedger.NodeRow> rows)
    {
        Load();
        DateTime now = DateTime.UtcNow;
        bool changed = false;
        foreach (Awaiting payment in m_awaiting.Values.ToArray())
        {
            if (now - payment.SeenUtc < Grace)
                continue;
            ContractLedger.NodeRow origin = rows.FirstOrDefault(row => row.Node == payment.Origin);
            m_reports.TryGetValue(payment.Origin, out Report report);
            switch (Decide(payment, origin, report))
            {
                case Verdict.Stamp:
                case Verdict.Node:
                    // The running epoch owns the payment now; it is checked against that epoch from here on.
                    m_awaiting[payment.ReserveId] = payment with
                    {
                        Epoch = origin.Epoch,
                    };
                    changed = true;
                    break;
                case Verdict.Finish:
                    Finish(payment);
                    changed = true;
                    break;
            }
        }
        if (changed)
            Save();
    }

    /// <summary>
    /// World Authority, the "store-payment-reconcile" command: a node started and its journal holds these payments.
    /// </summary>
    internal static string HandleReport(string origin, string payload)
    {
        Report report =
            JsonSerializer.Deserialize<Report>(payload)
            ?? throw new InvalidOperationException("Invalid store payment report");
        var completion = new System.Threading.Tasks.TaskCompletionSource<string>(
            System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
        );
        Sandbox.MySandboxGame game =
            Sandbox.MySandboxGame.Static
            ?? throw new InvalidOperationException("The World Authority game is unavailable");
        void Apply()
        {
            try
            {
                Load();
                m_reports[origin] = report with { ReportedUtc = DateTime.UtcNow };
                foreach (Guid id in report.Open)
                    Reopen(id, report.Epoch);
                Save();
                MyLog.Default?.WriteLineAndConsole(
                    "[ClusterPlugin] store_payment_reconcile_report origin="
                        + origin
                        + " epoch="
                        + report.Epoch
                        + " open="
                        + report.Open.Length
                );
                completion.SetResult("ok");
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
        }
        // SE-2647: the report arrives through GlobalStateChannel.Update, on the game thread; queueing the work there and
        // waiting for it blocked the World Authority for good.
        if (System.Threading.Thread.CurrentThread == game.UpdateThread)
            Apply();
        else
            game.Invoke(Apply, "ClusterPlugin store payment report");
        // The node sends no leg again before this answer, so none of them meets a payment the report reopens.
        return completion.Task.GetAwaiter().GetResult();
    }

    /// <summary>
    /// SE-2499: a node restarted on its data root after the World Authority had refunded one of its blocking payments.
    /// The node's journal is the authority for its own trades: the trade stands and its credit is on its way, so the
    /// payer is charged again (as store debt if short) and the payment waits for that credit as before. Without this the
    /// credit met the refusal and the buyer kept the goods for free (WaLedger model, MainLiveSameIdReconcile). An async
    /// payment the World Authority finished needs nothing: it credited the payee itself and refuses the node's legs.
    /// </summary>
    private static void Reopen(Guid id, long epoch)
    {
        if (!m_refunded.Remove(id, out Awaiting payment))
            return;
        BankingAuthorityResult charged = BankingAuthorityCodec.ReadResult(
            MyBankingSystemPatch.HandleCommand(
                Self,
                BankingAuthorityCodec.WriteRequest(
                    new BankingAuthorityRequest("Collect", payment.Payer, payment.Amount)
                )
            )
        );
        m_settled.Remove(id);
        m_settledSet.Remove(id);
        m_awaiting[id] = payment with
        {
            Reserved = true,
            CreditRefused = false,
            Epoch = epoch,
            SeenUtc = DateTime.UtcNow,
        };
        MyLog.Default?.WriteLineAndConsole(
            "[ClusterPlugin] store_payment_orphan_reopened reserve="
                + id
                + " origin="
                + payment.Origin
                + " epoch="
                + epoch
                + " payer="
                + payment.Payer
                + " amount="
                + payment.Amount
                + " charged="
                + charged.Success
        );
    }

    /// <summary>
    /// The World Authority has the acceptance this deposit paid for, so the payment stands. If it was refunded because the
    /// confirmation came after the node's epoch had ended, the payer is charged again, unless the contract is
    /// <paramref name="settled"/>: another player may have taken and finished it meanwhile.
    /// </summary>
    internal static void Keep(Guid id, bool settled)
    {
        if (id == Guid.Empty)
            return;
        Load();
        if (!settled)
            Reopen(id, 0);
        if (m_awaiting.Remove(id))
            Save();
    }

    /// <summary>
    /// Regular node, after its journal was read at start: tells the World Authority which planned payments it holds,
    /// asked again until answered. Reconcile thread.
    /// </summary>
    internal static void ReportReconcile(Guid[] open)
    {
        string payload = JsonSerializer.Serialize(
            new Report(ClusterRuntime.RegistryNodeEpoch, open, default)
        );
        Guid operation = Guid.NewGuid();
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                GlobalStateChannel.SendCommand(ReportSubsystem, payload, operation);
                return;
            }
            catch (Exception exception)
            {
                Console.WriteLine(
                    "[ClusterPlugin] store_payment_reconcile_report unanswered attempt="
                        + attempt
                        + " error="
                        + SecretRedactor.Redact(exception.Message)
                );
                if (exception.Message.StartsWith("No World Authority command handler"))
                    return; // an older World Authority: it keeps no payments either
            }
            System.Threading.Thread.Sleep(TimeSpan.FromSeconds(Math.Min(30, 2 * attempt)));
        }
    }

    internal const string ReportSubsystem = "store-payment-reconcile";

    internal static void Install() =>
        GlobalStateChannel.RegisterCommandHandler(ReportSubsystem, HandleReport);

    private static void Finish(Awaiting payment)
    {
        var ran = new List<string>();
        bool creditRefused = false;
        foreach (Leg leg in Completion(payment))
        {
            if (leg.OnlyIfCreditRefused && !creditRefused)
                continue;
            BankingAuthorityResult result = BankingAuthorityCodec.ReadResult(
                MyBankingSystemPatch.HandleCommand(
                    Self,
                    BankingAuthorityCodec.WriteRequest(
                        new BankingAuthorityRequest(leg.Kind, leg.Owner, leg.Amount)
                    )
                )
            );
            if (leg.Name == "credit")
                creditRefused = !result.Success;
            ran.Add(leg.Name + "=" + result.Success);
            if (!payment.Async && leg.Name == "refund" && result.Success)
                m_refunded[payment.ReserveId] = payment;
        }
        m_awaiting.Remove(payment.ReserveId);
        // Dropped, not finished: should its node come back with the payment open in its journal, those legs still count.
        if (!Dropped(payment))
        {
            m_settled.Add(payment.ReserveId);
            m_settledSet.Add(payment.ReserveId);
        }
        while (m_settled.Count > Kept)
        {
            m_settledSet.Remove(m_settled[0]);
            m_refunded.Remove(m_settled[0]);
            m_settled.RemoveAt(0);
        }
        MyLog.Default?.WriteLineAndConsole(
            "[ClusterPlugin] store_payment_orphan_settled reserve="
                + payment.ReserveId
                + " origin="
                + payment.Origin
                + " epoch="
                + payment.Epoch
                + " async="
                + payment.Async
                + " payer="
                + payment.Payer
                + " amount="
                + payment.Amount
                + " payee="
                + payment.Payee
                + " credit="
                + payment.Credit
                + " legs="
                + (ran.Count == 0 ? "none" : string.Join(",", ran))
        );
    }

    private static void Load()
    {
        object session = Sandbox.Game.World.MySession.Static;
        if (m_awaiting != null && ReferenceEquals(m_session, session))
            return;
        m_session = session;
        m_awaiting = new Dictionary<Guid, Awaiting>();
        m_settled = new List<Guid>();
        m_reports = new Dictionary<string, Report>();
        m_refunded = new Dictionary<Guid, Awaiting>();
        try
        {
            if (
                MyAPIUtilities.Static?.Variables != null
                && MyAPIUtilities.Static.Variables.TryGetValue(Variable, out object saved)
                && saved is string text
                && !string.IsNullOrWhiteSpace(text)
                && JsonSerializer.Deserialize<Stored>(text) is { } stored
            )
            {
                foreach (Awaiting payment in stored.Awaiting ?? Array.Empty<Awaiting>())
                    m_awaiting[payment.ReserveId] = payment;
                m_settled.AddRange(stored.Settled ?? Array.Empty<Guid>());
                foreach (var pair in stored.Reports ?? new Dictionary<string, Report>())
                    m_reports[pair.Key] = pair.Value;
                foreach (Awaiting payment in stored.Refunded ?? Array.Empty<Awaiting>())
                    m_refunded[payment.ReserveId] = payment;
            }
        }
        catch (Exception exception)
        {
            MyLog.Default?.WriteLineAndConsole(
                "[ClusterPlugin] ERROR: store payment orphans could not be read: "
                    + exception.Message
            );
        }
        m_settledSet = m_settled.ToHashSet();
    }

    // Into the session's variables, which the World Authority's save carries, like StoreDebt.
    private static void Save()
    {
        if (MyAPIUtilities.Static?.Variables == null)
            return;
        MyAPIUtilities.Static.Variables[Variable] = JsonSerializer.Serialize(
            new Stored(
                m_awaiting.Values.ToArray(),
                m_settled.ToArray(),
                m_reports,
                m_refunded.Values.ToArray()
            )
        );
    }
}
