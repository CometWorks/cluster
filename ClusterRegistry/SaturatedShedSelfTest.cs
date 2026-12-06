using static ClusterRegistry.DirectGateway;

namespace ClusterRegistry;

/// <summary>
/// SE-2388 (octahedron-test live, 2026-12-05 22:26-22:35Z, SE-2386): a drain put the AS2-BunkHouse base (partition 151387,
/// ~190 grids, 1-2 pilots, ~300k sim-us/s) on local-node-0, which ran at 1.03-1.14M sim-us/s (sim 0.5-0.9) for 9 minutes.
/// The balancer only moved 12-52k pebbles off it, and co-location pulled seven small neighbours onto it. Every check runs
/// against its control (the deployed model with SaturatedNodeLoad 0), which must show the old behaviour, or it is VOID.
/// </summary>
internal static partial class SelfTest
{
    private static void TestSaturatedShed()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("saturated-shed: " + what);
        }

        const ulong Base = 151387;
        CostModel fix = CostModel.Deployed();
        CostModel control = fix with { SaturatedNodeLoad = 0 };
        Check(fix.SaturatedNodeLoad == 1_000_000, "deployed SaturatedNodeLoad is 1e6 sim-us/s");

        // The base node holds the base and nine pebbles: 300k + 9 x 50k = 750k measured, and a node that holds the base
        // runs at sim 0.9 (1.11M sim-us/s effective). Nodes 1-5 hold 200k and 3 pilots each, node-6 is the drained one.
        // 17 pilots over 7 nodes is an even split of 3, so node-0's 2 pilots are client-bound under the T-0074 rule.
        static (PartitionReport Report, string Node)[] Shape(long othersLoad = 200_000) =>
            [
                HeavyNode(
                    "local-node-0",
                    [
                        HeavyAt(Base, 0, 300_000, 2, 190, 170_000),
                        .. Enumerable
                            .Range(0, 9)
                            .Select(i => HeavyAt(1000 + (ulong)i, 100_000 * (i + 1), 50_000)),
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
                                othersLoad,
                                3,
                                20,
                                20_000
                            )
                        )
                    ),
                HeavyNode("local-node-6"),
            ];
        static (PartitionReport Report, string Node)[] BaseSlows(
            (PartitionReport Report, string Node)[] nodes
        ) => Slows(nodes, 0.9);
        static (PartitionReport Report, string Node)[] Slows(
            (PartitionReport Report, string Node)[] nodes,
            double ratio
        ) =>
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

        // 1. The planner, 9 passes (9 minutes at the 60 s balance cooldown).
        HeavyRunResult before = HeavyRun(Shape(), control, 9, BaseSlows);
        Check(
            before.NodeOf(Base) == "local-node-0" && before.Moves > 0,
            $"VOID: the control must leave the base on node-0 while moving pebbles, got {before.Log}"
        );
        HeavyRunResult after = HeavyRun(Shape(), fix, 1, BaseSlows);
        RebalancePlan? shed = after.Plans.FirstOrDefault(p => p.Members.Any(m => m.Id == Base));
        Check(
            shed is { Source: "local-node-0", Kind: RebalanceKind.Load },
            $"the saturated node sheds the base on the first pass as a load move, got {after.Log}"
        );
        long targetLoad = after
            .Final.First(n => n.Node == shed!.Value.Target)
            .Report.Partitions.Sum(p => p.SimLoadUs);
        Check(
            targetLoad < fix.BalanceMinPeakLoad,
            $"the base lands below the load floor, got {targetLoad} on {shed!.Value.Target}"
        );
        Check(
            after.Plans.Count(p => p.Source == "local-node-0") == 1,
            "one move off the saturated node per pass"
        );
        HeavyRunResult settled = HeavyRun(Shape(), fix, 9, BaseSlows);
        Check(
            settled.Plans.Count(p => p.Members.Any(m => m.Id == Base)) == 1,
            $"the base moves once and stays, got {settled.Log}"
        );

        // 1a. As live at 22:34Z: sim 0.67, 1.49M sim-us/s effective on 0.75M measured. Taking the base off leaves the
        // node at 1.19M by the planner's arithmetic (the slowness is node overhead to it), so no single move ends the
        // saturation; the biggest load still goes first, not the pebble with the best load per second of lag.
        HeavyRunResult deep = HeavyRun(Shape(), fix, 1, nodes => Slows(nodes, 0.67));
        Check(
            deep.Plans.Any(p => p.Kind == RebalanceKind.Load && p.Members.Any(m => m.Id == Base)),
            $"a deeply saturated node sheds the base first, got {deep.Log}"
        );

        // 1b. As live: node-0 holds more pilots than the even split (19 of ~60 there), so the base is a client unit, not
        // client-bound. Its client score ranks it below the pilots' ships, so the control still leaves it.
        static (PartitionReport Report, string Node)[] Crowded() =>
            [
                HeavyNode(
                    "local-node-0",
                    [
                        HeavyAt(Base, 0, 300_000, 2, 190, 170_000),
                        .. Enumerable
                            .Range(0, 9)
                            .Select(i =>
                                HeavyAt(1000 + (ulong)i, 100_000 * (i + 1), 50_000, 2, 3, 3_000)
                            ),
                    ]
                ),
                .. Shape().Skip(1),
            ];
        HeavyRunResult crowdedBefore = HeavyRun(Crowded(), control, 9, BaseSlows);
        Check(
            crowdedBefore.NodeOf(Base) == "local-node-0",
            $"VOID: the control must leave the crowded base on node-0, got {crowdedBefore.Log}"
        );
        HeavyRunResult crowdedAfter = HeavyRun(Crowded(), fix, 1, BaseSlows);
        Check(
            crowdedAfter.Plans.Any(p =>
                p.Kind == RebalanceKind.Load && p.Members.Any(m => m.Id == Base)
            ),
            $"the crowded saturated node sheds the base first, got {crowdedAfter.Log}"
        );

        // 2. No target below the floor: every other node already at 700k. The base stays (nothing sheds the saturation
        // onto another node), exactly as the control decides.
        HeavyRunResult full = HeavyRun(
            [
                .. Shape(700_000).SkipLast(1),
                HeavyNode("local-node-6", HeavyAt(2006, 3_000_000, 700_000, 2, 20, 20_000)),
            ],
            fix,
            3,
            BaseSlows
        );
        Check(
            full.NodeOf(Base) == "local-node-0",
            $"without a target below the floor the base stays, got {full.Log}"
        );
        // A base that is the slowness itself (alone on its node at sim 0.9: 300k measured, 1.11M effective) would take
        // the saturation along wherever it went (the #1454 hub): it stays.
        HeavyRunResult alone = HeavyRun(
            [
                HeavyNode("local-node-0", HeavyAt(Base, 0, 300_000, 2, 190, 170_000)),
                .. Shape().Skip(1),
            ],
            fix,
            3,
            BaseSlows
        );
        Check(
            alone.Plans.All(p => p.Members.All(m => m.Id != Base)),
            $"a base whose own cost slows any node is never shed, got {alone.Log}"
        );

        // 3. A heavy base (30 pilots) keeps its #1454 pin: the saturation never makes it a load unit.
        static (PartitionReport Report, string Node)[] Hub() =>
            [
                .. Shape()
                    .Select(n =>
                        n.Node == "local-node-0"
                            ? (
                                n.Report with
                                {
                                    Partitions =
                                    [
                                        HeavyAt(Base, 0, 300_000, 30, 190, 170_000),
                                        .. n.Report.Partitions.Where(p => p.Id != Base),
                                    ],
                                },
                                n.Node
                            )
                            : n
                    ),
            ];
        HeavyRunResult hub = HeavyRun(Hub(), fix, 5, BaseSlows);
        Check(
            hub.NodeOf(Base) == "local-node-0" && hub.HeavyMoves == 0,
            $"a heavy base stays pinned on a saturated node, got {hub.Log}"
        );

        // 4. Co-location: the base on the saturated source, a lone neighbour on the target 3300 m away (inside the 3500 m
        // engage distance, outside the 3000 m sync distance). The control pulls it onto the saturated node; the fix holds
        // it until the pair closes inside the sync distance.
        static PartitionReport Report(params PartitionInfo[] parts) =>
            new(3000, 1000, parts, 0, 50, SimLoadSupported: true);
        PartitionReport source = Report(HeavyAt(Base, 0, 300_000, 2, 190, 170_000));
        Move? Pull(CostModel model, double x, double loadTarget = 200_000) =>
            ChooseMove(
                source,
                Report(HeavyAt(152291, x, 1_000)),
                4000,
                [],
                _ => false,
                model,
                loadSource: 1_100_000,
                loadTarget: loadTarget
            );
        Move? pulled = Pull(control, 3500);
        Check(
            pulled is { Moving.Id: 152291, ToTarget: false },
            $"VOID: the control pulls the neighbour onto the saturated source, got {pulled?.Moving.Id}"
        );
        Move? held = Pull(fix, 3500);
        Check(
            held == null,
            $"the neighbour is not pulled onto the saturated node, got {held?.Moving.Id}"
        );
        Move? close = Pull(fix, 3100);
        Check(
            close is { Moving.Id: 152291, ToTarget: false },
            $"inside the sync distance the neighbour co-locates at once, got {close?.Moving.Id}"
        );
        Move? bothSaturated = Pull(fix, 3500, 1_050_000);
        Check(
            bothSaturated is { Moving.Id: 152291 },
            "with both nodes saturated co-location decides as before"
        );
    }
}
