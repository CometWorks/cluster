using static ClusterRegistry.DirectGateway;

namespace ClusterRegistry;

/// <summary>
/// SE-2504: SE-2388's saturated-node shed (PR 313) is reverted. On a busy node the balancer moves load units again and
/// leaves a client-bearing base where it is: moving a big base between nodes lags every player on both of them, and the
/// fix for a huge partition is to keep it from forming or to split it. The picture is SE-2386's (octahedron-test live,
/// 2026-12-05 22:26-22:35Z): the AS2-BunkHouse base (partition 151387, ~190 grids, 2 pilots, ~300k sim-us/s) on
/// local-node-0 at 1.1M sim-us/s. Each check is a decision the planner made before PR 313 and PR 313 changed.
/// </summary>
internal static partial class SelfTest
{
    private static void TestNoSaturatedShed()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("balance-no-saturated-shed: " + what);
        }

        const ulong Base = 151387;
        CostModel model = CostModel.Deployed();
        Check(
            typeof(CostModel).GetProperty("SaturatedNodeLoad") == null,
            "the cost model has no SaturatedNodeLoad"
        );

        // Node-0 holds the base and nine 50k pebbles (750k measured) and runs at sim 0.9 (1.11M effective). Nodes 1-5
        // hold 200k and 3 pilots each, node-6 is empty. 17 pilots over 7 nodes: node-0's 2 are under the even split.
        static (PartitionReport Report, string Node)[] Shape(int pebbleClients = 0) =>
            [
                HeavyNode(
                    "local-node-0",
                    [
                        HeavyAt(Base, 0, 300_000, 2, 190, 170_000),
                        .. Enumerable
                            .Range(0, 9)
                            .Select(i =>
                                pebbleClients == 0
                                    ? HeavyAt(1000 + (ulong)i, 100_000 * (i + 1), 50_000)
                                    : HeavyAt(
                                        1000 + (ulong)i,
                                        100_000 * (i + 1),
                                        50_000,
                                        pebbleClients,
                                        3,
                                        3_000
                                    )
                            ),
                    ]
                ),
                .. Enumerable
                    .Range(1, 5)
                    .Select(n =>
                        HeavyNode(
                            $"local-node-{n}",
                            HeavyAt(
                                2000 + (ulong)n,
                                2_000_000 + 100_000 * n,
                                200_000,
                                3,
                                20,
                                20_000
                            )
                        )
                    ),
                HeavyNode("local-node-6"),
            ];
        static Func<
            (PartitionReport Report, string Node)[],
            (PartitionReport Report, string Node)[]
        > Slows(double ratio) =>
            nodes =>
                [
                    .. nodes.Select(n =>
                        (
                            n.Report with
                            {
                                SimulationRatio = n.Report.Partitions.Any(p => p.Id == Base)
                                    ? ratio
                                    : 1.0,
                            },
                            n.Node
                        )
                    ),
                ];

        // 1. Nine passes (nine minutes at the 60 s cooldown) at sim 0.9: pebbles leave node-0, the base stays.
        HeavyRunResult run = HeavyRun(Shape(), model, 9, Slows(0.9));
        Check(run.NodeOf(Base) == "local-node-0", $"the base stays on its node, got {run.Log}");
        Check(
            run.Plans.Any(p => p.Source == "local-node-0" && p.Kind == RebalanceKind.Load),
            $"load units still leave the busy node, got {run.Log}"
        );
        // 1a. Sim 0.67 (1.49M effective, live at 22:34Z): still no load move of the base.
        HeavyRunResult deep = HeavyRun(Shape(), model, 3, Slows(0.67));
        Check(
            deep.NodeOf(Base) == "local-node-0",
            $"a deeply slowed node keeps the base, got {deep.Log}"
        );
        // 1b. Node-0 over the even client split (pilots on the pebbles), as live: the base stays.
        HeavyRunResult crowded = HeavyRun(Shape(pebbleClients: 2), model, 9, Slows(0.9));
        Check(
            crowded.NodeOf(Base) == "local-node-0",
            $"the crowded node keeps the base, got {crowded.Log}"
        );

        // 2. Co-location: the base on a node at 1.1M, a lone neighbour on a 200k node 3300 m away (inside the 3500 m
        // engage distance, outside the 3000 m sync distance). Without the load floor it is pulled onto the base's node, as
        // before PR 313. SE-2459: with it, co-location's capacity guard holds it (colocation-capacity has the details).
        static PartitionReport Report(params PartitionInfo[] parts) =>
            new(3000, 1000, parts, 0, 50, SimLoadSupported: true);
        Move? pulled = ChooseMove(
            Report(HeavyAt(Base, 0, 300_000, 2, 190, 170_000)),
            Report(HeavyAt(152291, 3500, 1_000)),
            4000,
            [],
            _ => false,
            model with
            {
                BalanceMinPeakLoad = 0,
            },
            loadSource: 1_100_000,
            loadTarget: 200_000
        );
        Check(
            pulled is { Moving.Id: 152291, ToTarget: false },
            $"the neighbour co-locates onto the base's busy node, got {pulled?.Moving.Id}"
        );

        Console.WriteLine(
            $"balance-no-saturated-shed: pass (base stays on a 1.1M node over 9 passes while {run.Moves} other moves run; neighbour co-locates)"
        );
    }
}
