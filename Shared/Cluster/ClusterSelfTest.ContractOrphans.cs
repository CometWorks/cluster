using System;
using System.Linq;
using System.Text.Json;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>
    /// SE-2499: who replays a settlement the World Authority admitted, from the Registry's node rows. Nobody while the
    /// epoch that asked is alive or within the grace; the same id when a newer epoch of it runs; else a live regular
    /// node, kept while patient and rotated after; never the World Authority; nobody without a live regular node.
    /// </summary>
    private static void ContractOrphans()
    {
        void Check(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("contract-orphans: " + message);
        }
        using JsonDocument document = JsonDocument.Parse(
            "["
                + "{\"Node\":\"wa-1\",\"Role\":\"WA\",\"State\":\"Active\",\"Epoch\":1},"
                + "{\"Node\":\"node-1\",\"Role\":0,\"State\":2,\"Epoch\":4},"
                + "{\"Node\":\"node-2\",\"Role\":\"Regular\",\"State\":\"Active\",\"Epoch\":7},"
                + "{\"Node\":\"node-3\",\"Role\":0,\"State\":1,\"Epoch\":2},"
                + "{\"Node\":\"node-4\",\"Role\":0,\"State\":\"Empty\",\"Epoch\":3}"
                + "]"
        );
        var rows = ContractLedger.ParseNodeRows(document.RootElement);
        Check(
            rows.Count == 5
                && !rows[0].Regular
                && rows[1] is { Live: false, Epoch: 4 }
                && rows[2] is { Live: true, Regular: true, Epoch: 7 }
                && rows[3].Live
                && !rows[4].Live,
            "the rows parse: role and state as strings or numbers, Closed counts as live"
        );
        DateTime now = new DateTime(2026, 12, 7, 6, 0, 0, DateTimeKind.Utc);
        var entry = new ContractLedger.Admitted(
            9,
            Guid.NewGuid(),
            "{}",
            "node-2",
            7,
            now.AddMinutes(-5)
        );
        Check(
            ContractLedger.ChooseReplayer(entry, rows, now) == null,
            "the asking epoch is alive: nobody replays"
        );
        var dead = entry with { Origin = "node-1", Epoch = 4 };
        Check(
            ContractLedger.ChooseReplayer(dead with { AdmittedUtc = now.AddSeconds(-5) }, rows, now)
                == null,
            "inside the grace nobody replays"
        );
        Check(
            ContractLedger.ChooseReplayer(dead, rows, now) == "node-2",
            "a Dead epoch: the first live regular node replays, never the World Authority"
        );
        Check(
            ContractLedger.ChooseReplayer(entry with { Epoch = 6 }, rows, now) == "node-2",
            "a newer epoch of the same id replays its own"
        );
        Check(
            ContractLedger.ChooseReplayer(dead with { Origin = "node-9" }, rows, now) == "node-2",
            "a node id the Registry forgot is gone too"
        );
        var assigned = dead with { Replayer = "node-2", AssignedUtc = now.AddSeconds(-30) };
        Check(
            ContractLedger.ChooseReplayer(assigned, rows, now) == "node-2",
            "a patient replayer keeps it"
        );
        Check(
            ContractLedger.ChooseReplayer(
                assigned with
                {
                    AssignedUtc = now.AddMinutes(-3),
                },
                rows,
                now
            ) == "node-3",
            "after its patience the next live node gets it"
        );
        Check(
            ContractLedger.ChooseReplayer(assigned with { Replayer = "node-4" }, rows, now)
                == "node-2",
            "a replayer that died is replaced"
        );
        Check(
            ContractLedger.ChooseReplayer(dead, rows.FindAll(row => !row.Regular || !row.Live), now)
                == null,
            "no live regular node: nobody yet"
        );
        Guid settlement = Guid.NewGuid();
        bool legs = true;
        for (int leg = 0; leg < 300; leg++)
            legs &= ContractLedger.PinMatches(
                settlement,
                ContractLedger.LegOperation(settlement, leg),
                leg: true
            );
        Check(legs, "every leg of a pinned settlement is pinned");
        Check(
            ContractLedger.PinMatches(settlement, settlement, leg: false)
                && !ContractLedger.PinMatches(settlement, settlement, leg: true)
                && !ContractLedger.PinMatches(settlement, Guid.NewGuid(), leg: true)
                && !ContractLedger.PinMatches(settlement, Guid.NewGuid(), leg: false),
            "the settlement's own answer is pinned, other operations are not"
        );
        // Store payments (SE-2499): the legs the World Authority runs for a payment whose node is gone.
        string Legs(StorePaymentOrphans.Awaiting payment) =>
            string.Join(
                ",",
                StorePaymentOrphans
                    .Completion(payment)
                    .Select(leg =>
                        leg.Name
                        + ":"
                        + leg.Kind
                        + ":"
                        + leg.Owner
                        + ":"
                        + leg.Amount
                        + (leg.OnlyIfCreditRefused ? "?" : "")
                    )
            );
        var async = new StorePaymentOrphans.Awaiting(
            Guid.NewGuid(),
            "node-1",
            true,
            11,
            100,
            22,
            100,
            now,
            Reserved: true
        );
        Check(
            Legs(async) == "credit:Change:22:100,refund:Change:11:100?",
            "async, reserved: the payee is credited, the payer refunded only if the credit is refused: "
                + Legs(async)
        );
        Check(
            Legs(async with { Reserved = false }) == "clawback:Collect:11:100,credit:Change:22:100",
            "async, reserve refused: clawed back, then credited: "
                + Legs(async with { Reserved = false })
        );
        Check(
            Legs(async with { Reserved = false, Clawed = true }) == "credit:Change:22:100",
            "async, clawed back already: only the credit"
        );
        Check(
            Legs(async with { CreditRefused = true }) == "refund:Change:11:100",
            "async, credit refused: the refund"
        );
        var blocking = async with { Async = false, Payee = 0, Credit = 0 };
        Check(
            Legs(blocking) == "refund:Change:11:100",
            "blocking, reserved without a credit: the payer gets the money back"
        );
        Check(
            Legs(blocking with { Payee = 22, Credit = 100, CreditRefused = true })
                == "refund:Change:11:100",
            "blocking, credit refused: the refund"
        );
        Check(
            Legs(blocking with { Reserved = false }) == "",
            "blocking, nothing reserved: nothing to do"
        );
        // Whose payment it is once the node that sent its legs is gone (SE-2499, WaLedger MainLiveSameIdNoWait).
        var seen = blocking with
        {
            Epoch = 4,
        };
        var live4 = new ContractLedger.NodeRow("node-1", true, true, 4);
        var live5 = live4 with { Epoch = 5 };
        var report5 = new StorePaymentOrphans.Report(5, new[] { seen.ReserveId }, now);
        var empty5 = report5 with { Open = Array.Empty<Guid>() };
        StorePaymentOrphans.Verdict Decide(
            StorePaymentOrphans.Awaiting payment,
            ContractLedger.NodeRow origin,
            StorePaymentOrphans.Report report
        ) => StorePaymentOrphans.Decide(payment, origin, report);
        Check(
            Decide(seen, live4, null) == StorePaymentOrphans.Verdict.Alive,
            "the epoch that sent the legs still runs"
        );
        Check(
            Decide(seen, live4 with { Live = false }, null) == StorePaymentOrphans.Verdict.Finish
                && Decide(seen, null, null) == StorePaymentOrphans.Verdict.Finish,
            "the node id is gone: the World Authority finishes"
        );
        Check(
            Decide(seen, live5, null) == StorePaymentOrphans.Verdict.Wait
                && Decide(seen, live5, report5 with { Epoch = 4 })
                    == StorePaymentOrphans.Verdict.Wait,
            "a newer epoch that has not reported its journal: wait, however long"
        );
        Check(
            Decide(seen, live5, report5) == StorePaymentOrphans.Verdict.Node,
            "the newer epoch's journal has it: its replay finishes it, and a credit on its way is not refunded"
        );
        Check(
            Decide(seen, live5, empty5) == StorePaymentOrphans.Verdict.Finish,
            "the newer epoch's journal lacks it (a new data root): the World Authority finishes"
        );
        var first = seen with { Epoch = 0, SeenUtc = now.AddMinutes(-1) };
        Check(
            Decide(first, live5, null) == StorePaymentOrphans.Verdict.Stamp
                && Decide(first, live5, empty5 with { ReportedUtc = now.AddMinutes(-2) })
                    == StorePaymentOrphans.Verdict.Stamp,
            "checked for the first time: the running epoch sent it"
        );
        Check(
            Decide(first, live5, empty5) == StorePaymentOrphans.Verdict.Finish,
            "checked for the first time, but the node reported a start after the legs and lacks it: finish"
        );
    }

    /// <summary>SE-1923: a save's UTC ticks against a grant in cluster milliseconds: only a save from before the grant
    /// lost the package.</summary>
    private static void ContractPackageTime()
    {
        long now = new DateTime(2026, 12, 23, 6, 0, 0, DateTimeKind.Utc).Ticks;
        const long clusterNow = 500_000,
            granted = 440_000; // a minute ago
        bool Lost(double savedSecondsAgo) =>
            ContractLedger.PackageLost(
                granted,
                ContractLedger.SavedClusterTime(
                    now - (long)(savedSecondsAgo * TimeSpan.TicksPerSecond),
                    now,
                    clusterNow
                )
            );
        if (!Lost(61) || Lost(60) || Lost(59) || Lost(0))
            throw new InvalidOperationException("contract-package-time: a save around the grant");
        if (!Lost(86400))
            throw new InvalidOperationException(
                "contract-package-time: a save from before the cluster clock began"
            );
    }
}
