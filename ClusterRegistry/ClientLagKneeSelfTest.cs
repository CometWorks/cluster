using static ClusterRegistry.DirectGateway;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    // SE-2581: the live pass of 2026-12-10 02:35:38 CET (gateway "loads [local-node-0=1086956 local-node-1=235691
    // local-node-2=97856 local-node-3=330148 local-node-5=399925 local-node-6=248302]"). node-0 read 1e6/0.92 and measured
    // ~824k: the Moon partition 200588 (683k, 8 clients, ~240 members, ~182 MB estimated, 70 s estimated lag) and ~140k
    // in flight. The planner pinned the Moon node-0 -> node-2 as a client move, gain 1.545 for its 70 s.
    // A 1-member, 2 MB "Moon" is an ordinary ship of the same load and clients, under the knee.
    private static (PartitionReport Report, string Node)[] ClientLagKneeShape(
        int moonMembers = 240,
        long moonBytes = 182_000_000
    )
    {
        static PartitionInfo At(
            ulong id,
            double x,
            int members,
            long simLoad,
            ulong[]? clients = null,
            long bytes = 0,
            double v = 0
        ) =>
            new(
                id,
                members,
                true,
                new PartitionSphere(x, 0, 0, 100),
                v,
                clients ?? [],
                1000,
                bytes != 0 ? bytes : 400L * 1000 + 8_000L * members + 2_000,
                simLoad
            );
        static (PartitionReport Report, string Node) Node(
            string name,
            ulong id,
            double x,
            long simLoad
        ) => PaceSimNode(name, At(id, x, 1, simLoad));
        return
        [
            (
                new PartitionReport(
                    3000,
                    1000,
                    [
                        At(200588, 0, moonMembers, 683_170, [1, 2, 3, 4, 5, 6, 7, 8], moonBytes),
                        At(200600, 100_000, 1, 70_000, v: 200),
                        At(200601, 200_000, 1, 70_000, v: 200),
                    ],
                    0,
                    50,
                    SimulationRatio: 0.92,
                    SimLoadSupported: true
                ),
                "local-node-0"
            ),
            Node("local-node-1", 200610, 300_000, 235_691),
            Node("local-node-2", 200620, 400_000, 97_856),
            Node("local-node-3", 200630, 500_000, 330_148),
            Node("local-node-5", 200650, 600_000, 399_925),
            Node("local-node-6", 200660, 700_000, 248_302),
        ];
    }

    /// <summary>SE-2581: past ClientLagKneeSeconds a client move's required gain grows with its lag, so the deployed planner
    /// no longer moves the whole Moon partition for the gain it moved it for live; a short client move is decided as before.</summary>
    private static void TestBalanceClientLagKnee()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("balance-client-lag-knee: " + what);
        }
        Check(
            new CostModel().ClientLagKneeSeconds == 0
                && CostModel.Deployed().ClientLagKneeSeconds == 15,
            "off by default, 15 s deployed"
        );
        PaceDefaultControl("balance-client-lag-knee", PaceOverride("ClientLagKneeSeconds", "0"));
        CostModel live = CostModel.Deployed();
        CostModel linear = live with { ClientLagKneeSeconds = 0 };
        Check(
            linear.ClientGainRequired(70_000) == 0.01 * 70_000 / 1000
                && live.ClientGainRequired(10_000) == linear.ClientGainRequired(10_000)
                && live.ClientGainRequired(15_000) == linear.ClientGainRequired(15_000)
                && Math.Abs(live.ClientGainRequired(30_000) - 2 * linear.ClientGainRequired(30_000))
                    < 1e-12
                && (live with { ClientMinGainPerLagSecond = 0 }).ClientGainRequired(70_000) == 0,
            "linear up to the knee, x lag/knee past it, 0 without a rate"
        );
        Check(
            CostModel
                .WithOverrides(live, [KeyValuePair.Create("ClientLagKneeSeconds", "0")])
                .ClientLagKneeSeconds == 0,
            "live-tunable through the override path"
        );
        static RebalancePlan[] Plan(
            CostModel model,
            (PartitionReport Report, string Node)[] shape,
            out int minGainSkipped
        )
        {
            RebalancePlan[] plans = ChooseRebalancePlans(
                shape,
                model,
                [],
                _ => false,
                null,
                null,
                false,
                null,
                out var d
            );
            minGainSkipped = d.MinGainSkipped;
            return plans;
        }
        static bool MovesMoon(RebalancePlan[] plans) =>
            plans.Any(p => p.Members.Any(m => m.Id == 200588) && p.Kind == RebalanceKind.Client);

        // (a) Known positive: the linear rule (main before SE-2581, at the deployed 0.01) pins the Moon, as live.
        RebalancePlan[] before = Plan(linear, ClientLagKneeShape(), out _);
        RebalancePlan moon = before.FirstOrDefault(p => p.Members.Any(m => m.Id == 200588));
        if (!MovesMoon(before) || moon.CostMs < 60_000)
            throw new InvalidOperationException(
                $"balance-client-lag-knee: VOID - the live pass does not move the Moon as a 60 s+ client move ({moon.CostMs:F0} ms): {PaceMoves(before)}"
            );
        double gain = moon.OverloadReduction / moon.MeanLoad;
        Check(gain >= linear.ClientGainRequired(moon.CostMs), "the linear bar is cleared");
        // (b) The fix: the same pass with the knee refuses it for gain per lag second.
        RebalancePlan[] after = Plan(live, ClientLagKneeShape(), out int skipped);
        Check(
            !MovesMoon(after) && skipped > 0 && gain < live.ClientGainRequired(moon.CostMs),
            $"the knee refuses the Moon (gain {gain:F3} < {live.ClientGainRequired(moon.CostMs):F3}): {PaceMoves(after)}, min-gain skipped {skipped}"
        );
        // (c) Under the knee nothing changes: a 1-member ship carrying the same load and clients moves exactly as before.
        var ship = ClientLagKneeShape(moonMembers: 1, moonBytes: 2_000_000);
        RebalancePlan[] shipLinear = Plan(linear, ship, out int s0);
        RebalancePlan[] shipKnee = Plan(live, ship, out int s1);
        double shipLag = shipLinear.FirstOrDefault(p => p.Members.Any(m => m.Id == 200588)).CostMs;
        Check(
            MovesMoon(shipLinear)
                && shipLag < live.ClientLagKneeSeconds * 1000
                && PaceMoves(shipKnee) == PaceMoves(shipLinear)
                && s0 == s1,
            $"a {shipLag:F0} ms client move is unchanged: {PaceMoves(shipLinear)} vs {PaceMoves(shipKnee)}"
        );
        Console.WriteLine(
            $"balance-client-lag-knee: the 02:35:38 pass moved the Moon ({moon.CostMs / 1000:F1} s, gain {gain:F3}) under the"
                + $" linear rule ({linear.ClientGainRequired(moon.CostMs):F3} required); with the 15 s knee it needs"
                + $" {live.ClientGainRequired(moon.CostMs):F3} and plans {PaceMoves(after)}; a {shipLag / 1000:F1} s ship move is unchanged"
        );
    }
}
