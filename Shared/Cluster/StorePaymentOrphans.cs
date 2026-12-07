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
/// the trade itself is in the dead node's partition, which goes back to its last save.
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
        long Epoch = 0,
        DateTime OrphanedUtc = default
    );

    private sealed record Stored(Awaiting[] Awaiting, Guid[] Settled);

    /// <summary>The origin of the legs the World Authority runs itself.</summary>
    internal const string Self = "wa-orphan";
    private const string Variable = "ClusterStorePaymentOrphans";
    private const int Kept = 4096;
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(30);

    // A newer epoch of the same node id may be a restart on the same data root, which replays the journal itself.
    private static readonly TimeSpan RestartPatience = TimeSpan.FromMinutes(5);

    private static Dictionary<Guid, Awaiting> m_awaiting;
    private static List<Guid> m_settled;
    private static HashSet<Guid> m_settledSet;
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
        else if (payment.Reserved)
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

    /// <summary>
    /// World Authority game thread, with the Registry's node rows: finishes each payment whose node epoch is gone. The
    /// epoch is taken from the first rows that show the origin live after the payment was seen.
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
            if (origin is { Live: true } && (payment.Epoch == 0 || origin.Epoch == payment.Epoch))
            {
                if (payment.Epoch == 0)
                {
                    m_awaiting[payment.ReserveId] = payment with { Epoch = origin.Epoch };
                    changed = true;
                }
                continue;
            }
            Awaiting orphan =
                payment.OrphanedUtc == default ? payment with { OrphanedUtc = now } : payment;
            if (origin is { Live: true } && now - orphan.OrphanedUtc < RestartPatience)
            {
                if (orphan != payment)
                {
                    m_awaiting[payment.ReserveId] = orphan;
                    changed = true;
                }
                continue;
            }
            Finish(orphan);
            changed = true;
        }
        if (changed)
            Save();
    }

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
        }
        m_awaiting.Remove(payment.ReserveId);
        m_settled.Add(payment.ReserveId);
        m_settledSet.Add(payment.ReserveId);
        while (m_settled.Count > Kept)
        {
            m_settledSet.Remove(m_settled[0]);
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
            new Stored(m_awaiting.Values.ToArray(), m_settled.ToArray())
        );
    }
}
