using static ClusterRegistry.DirectGateway;

namespace ClusterRegistry;

/// <summary>
/// SE-2195: region affinity in the balancer (clustering-plan Plan/MultiRegion.md §6). Four nodes, eu-0 and eu-1 in
/// region eu, us-0 and us-1 in us; passes run on a simulated clock, every plan lands before the next pass. Each check
/// names what it proves; the model is the deployed one (W 0.5, H 0.5, D 120 s, M 600 s), whose region timers the
/// scripted scenario shortens to seconds.
/// </summary>
internal static partial class SelfTest
{
    private const ulong EuPlayer = 76561198000000101,
        EuOwner = 76561198000000102,
        UsPlayer = 76561198000000201,
        UsPlayer2 = 76561198000000202,
        Bot = 76561202000000007;

    private static readonly string[] RegionNodes = ["eu-0", "eu-1", "us-0", "us-1"];

    private static PartitionInfo RegionPart(
        ulong id,
        double x,
        long load,
        ulong[]? clients = null,
        ulong[][]? owners = null
    ) =>
        new(
            id,
            1,
            true,
            new PartitionSphere(x, 0, 0, 100),
            0,
            clients ?? [],
            1000,
            400L * 1000 + 10_000,
            load,
            Owners: owners
        );

    private static RegionInputs RegionTestInputs(string[] nodes) =>
        new(
            [.. nodes.Select(n => n.StartsWith("us") ? "us" : "eu")],
            id =>
                id is UsPlayer or UsPlayer2 ? "us"
                : id == Bot ? "us"
                : "eu",
            id =>
                id == EuOwner ? "eu"
                : id is UsPlayer or UsPlayer2 ? "us"
                : "eu",
            "eu"
        );

    /// <summary>The cluster with <paramref name="placed"/> partitions, each on its node, 100k sim-us/s of filler apart.</summary>
    private static (PartitionReport Report, string Node)[] RegionCluster(
        params (string Node, PartitionInfo Part)[] placed
    ) =>
        [
            .. RegionNodes.Select(
                (node, i) =>
                    (
                        new PartitionReport(
                            3000,
                            1000,
                            [
                                RegionPart(9000 + (ulong)i, 1e6 * (i + 1), 100_000),
                                .. placed.Where(p => p.Node == node).Select(p => p.Part),
                            ],
                            0,
                            50,
                            SimLoadSupported: true
                        ),
                        node
                    )
            ),
        ];

    private static (PartitionReport Report, string Node)[] Land(
        (PartitionReport Report, string Node)[] cluster,
        RebalancePlan plan
    )
    {
        HashSet<ulong> moving = [.. plan.Members.Select(m => m.Id)];
        return
        [
            .. cluster.Select(n =>
                (
                    n.Report with
                    {
                        Partitions =
                        [
                            .. n.Report.Partitions.Where(p => !moving.Contains(p.Id)),
                            .. n.Node == plan.Target ? plan.Members : [],
                        ],
                    },
                    n.Node
                )
            ),
        ];
    }

    private static string NodeHolding((PartitionReport Report, string Node)[] cluster, ulong id) =>
        cluster.First(n => n.Report.Partitions.Any(p => p.Id == id)).Node;

    /// <summary>Region passes every <paramref name="step"/> seconds from t=0 to <paramref name="seconds"/>; returns when
    /// each move landed. <paramref name="change"/> rewrites the cluster before a pass (players arriving or leaving).</summary>
    private static (
        List<(double At, RegionPlan Plan)> Moves,
        (PartitionReport Report, string Node)[] Final
    ) RegionRun(
        (PartitionReport Report, string Node)[] cluster,
        CostModel model,
        double seconds,
        double step = 10,
        Func<
            double,
            (PartitionReport Report, string Node)[],
            (PartitionReport Report, string Node)[]
        >? change = null,
        RegionAffinityState? state = null
    )
    {
        state ??= new RegionAffinityState();
        DateTime start = new(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc);
        List<(double, RegionPlan)> moves = [];
        for (double t = 0; t <= seconds; t += step)
        {
            if (change != null)
                cluster = change(t, cluster);
            DateTime now = start.AddSeconds(t);
            foreach (
                RegionPlan plan in ChooseRegionPlans(
                    cluster,
                    model,
                    RegionTestInputs([.. cluster.Select(n => n.Node)]),
                    state,
                    _ => true,
                    null,
                    null,
                    [],
                    now
                )
            )
            {
                moves.Add((t, plan));
                state.Moved(
                    plan.Plan.Members.Select(m => m.Id),
                    plan.From,
                    plan.To,
                    plan.WithPlayers,
                    now
                );
                cluster = Land(cluster, plan.Plan);
            }
        }
        return (moves, cluster);
    }

    private static void RegionCheck(bool ok, string what)
    {
        Console.WriteLine($"region-affinity: {(ok ? "PASS" : "FAIL")} {what}");
        Assert(ok);
    }

    /// <summary>§6.2's want: players by ingress region (bots weigh 0), owners by PCU share times W.</summary>
    private static void TestRegionWant()
    {
        CostModel model = CostModel.Deployed();
        RegionInputs inputs = RegionTestInputs(RegionNodes);
        double[] want = RegionWant(
            [
                RegionPart(
                    1,
                    0,
                    0,
                    [UsPlayer, Bot],
                    [
                        [EuOwner, 300],
                        [UsPlayer2, 100],
                    ]
                ),
                RegionPart(
                    2,
                    100,
                    0,
                    [EuPlayer],
                    [
                        [Bot, 5000],
                    ]
                ),
            ],
            inputs,
            model
        );
        // regions are ordered: eu, us. eu: 1 player + 0.5 x 300/400; us: 1 player (the bot is ignored) + 0.5 x 100/400.
        RegionCheck(
            Math.Abs(want[0] - 1.375) < 1e-9 && Math.Abs(want[1] - 1.125) < 1e-9,
            $"want eu {want[0]} us {want[1]}: players by ingress region, owners at W x PCU share, the bot and its ship weigh 0"
        );
        RegionCheck(
            RegionWant([RegionPart(1, 0, 0, [Bot, Bot])], inputs, model).All(x => x == 0),
            "a unit of bots wants no region"
        );
        RegionCheck(
            !new RegionInputs(["eu", "eu"], _ => null, _ => "eu", "eu").Active
                && RegionPenalty(
                    [RegionPart(1, 0, 0, [UsPlayer])],
                    0,
                    new RegionInputs(["eu", "eu"], _ => "us", _ => "us", "eu"),
                    model
                ) == null,
            "one region: no region term at all"
        );
    }

    /// <summary>Confirmation, dwell, hysteresis and the majority flip.</summary>
    private static void TestRegionTier()
    {
        CostModel model = CostModel.Deployed();
        // Two us players on an eu node: the move waits for D (120 s), then goes to the least loaded us node.
        var cluster = RegionCluster(("eu-0", RegionPart(1, 0, 0, [UsPlayer, UsPlayer2])));
        var run = RegionRun(cluster, model, 300);
        RegionCheck(
            run.Moves.Count == 1
                && run.Moves[0].At == 120
                && run.Moves[0].Plan.Plan.Target == "us-0"
                && run.Moves[0].Plan.WithPlayers,
            $"two us players on eu-0: one move at t=120 s (D) to us-0 ({string.Join(", ", run.Moves.Select(m => $"t={m.At} {m.Plan.Plan.Source}->{m.Plan.Plan.Target}"))})"
        );
        // A transit: the us players stay 60 s, leave, come back for 60 s: the clock restarts, nothing moves.
        run = RegionRun(
            cluster,
            model,
            300,
            change: (t, c) =>
                t is >= 60 and < 120
                    ? RegionCluster(("eu-0", RegionPart(1, 0, 0, [])))
                    : RegionCluster(
                        ("eu-0", RegionPart(1, 0, 0, t < 180 ? [UsPlayer, UsPlayer2] : []))
                    )
        );
        RegionCheck(
            run.Moves.Count == 0,
            "a majority that flips back within D moves nothing (the confirmation restarts)"
        );
        // A tie: one eu and one us player never move anything (hysteresis).
        run = RegionRun(
            RegionCluster(("eu-0", RegionPart(1, 0, 0, [EuPlayer, UsPlayer]))),
            model,
            1200
        );
        RegionCheck(
            run.Moves.Count == 0,
            "one eu and one us player together: no move in 20 min (H)"
        );
        // The owner's base with its owner online and a visitor from the other region: eu 1 + 0.5, us 1: stays.
        var withOwner = RegionCluster(
            (
                "eu-0",
                RegionPart(
                    1,
                    0,
                    0,
                    [EuOwner, UsPlayer],
                    [
                        [EuOwner, 1000],
                    ]
                )
            )
        );
        run = RegionRun(withOwner, model, 1200);
        RegionCheck(
            run.Moves.Count == 0,
            "a lone visitor does not pull a base away while its owner plays there"
        );
        // The visitor alone on the empty base: us 1 against eu 0.5 is exactly H, so it moves after D, and goes back to
        // the owner's region once the visitor leaves, after the dwell M (600 s) of its first move.
        run = RegionRun(
            RegionCluster(
                (
                    "eu-0",
                    RegionPart(
                        1,
                        0,
                        0,
                        [UsPlayer],
                        [
                            [EuOwner, 1000],
                        ]
                    )
                )
            ),
            model,
            1500,
            change: (t, c) =>
                t < 400
                    ? c
                    :
                    [
                        .. c.Select(n =>
                            (
                                n.Report with
                                {
                                    Partitions =
                                    [
                                        .. n.Report.Partitions.Select(p =>
                                            p.Id == 1 ? p with { Clients = [] } : p
                                        ),
                                    ],
                                },
                                n.Node
                            )
                        ),
                    ]
        );
        RegionCheck(
            run.Moves.Count == 2
                && run.Moves[0].At == 120
                && run.Moves[0].Plan.To == "us"
                && run.Moves[1].Plan.To == "eu"
                && run.Moves[1].At >= 120 + 600
                && !run.Moves[1].Plan.WithPlayers,
            $"a lone visitor gets the empty base after D, the base returns once empty after M ({string.Join(", ", run.Moves.Select(m => $"t={m.At} ->{m.Plan.To}"))})"
        );
        // Bots only: no move.
        run = RegionRun(RegionCluster(("eu-0", RegionPart(1, 0, 0, [Bot, Bot, Bot]))), model, 600);
        RegionCheck(run.Moves.Count == 0, "three bots on an eu node move nothing");
        // A fleet can cross both heavy thresholds without adding a single latency-sensitive player.
        foreach (int bots in new[] { 19, 35 })
        {
            ulong[] crew = [UsPlayer, .. Enumerable.Range(1, bots).Select(i => Bot + (ulong)i)];
            var unit = RegionPart(1, 0, 0, crew);
            // A player without a grid and a grid without a player both need their node.
            var destinations = new[]
            {
                HeavyNode("eu-0", unit),
                HeavyNode("us-0", RegionPart(2, 1e5, 0, [UsPlayer2]) with { Pcu = 0 }),
                HeavyNode("us-1", RegionPart(3, 2e5, 100_000)),
            };
            if (bots == 35)
            {
                run = RegionRun(destinations, model, 1200);
                RegionCheck(
                    run.Moves.Count == 0,
                    "a heavy fleet waits when both US nodes have content"
                );
                destinations[^1] = HeavyNode("us-1");
            }
            run = RegionRun(destinations, model, 1200);
            RegionCheck(
                run.Moves.Count == 1
                    && run.Moves[0].At == 120
                    && run.Moves[0].Plan.To == "us"
                    && run.Moves[0].Plan.WithPlayers,
                $"one US player with {bots} EU bots moves to the US after 120 s"
            );
            double freeze = model.FreezeMs(unit.EstimatedSnapshotBytes, unit.MemberCount);
            RegionCheck(
                run.Moves[0].Plan.Plan.CostMs == freeze + model.GammaPerSwitch * crew.Length,
                $"transfer cost includes all {crew.Length} client switches"
            );
            if (bots == 35)
            {
                var after = HeavyRun(run.Final, model, 5);
                RegionCheck(
                    after.Heavy.Contains(1)
                        && after.NodeOf(1) == "us-1"
                        && after.NodeOf(2) == "us-0"
                        && after.Moves == 0,
                    $"heavy fleet lands alone, no evacuation or repeat move in five passes ({after.Log})"
                );
            }
        }
        const ulong crowdBase = 76561198000001000;
        ulong[] crowd = [.. Enumerable.Range(0, 20).Select(i => crowdBase + (ulong)i)];
        run = RegionRun(RegionCluster(("us-0", RegionPart(1, 0, 0, crowd))), model, 1200);
        RegionCheck(run.Moves.Count == 0, "20 human players still block a regional move");
        // Two units wanting the same region pair in one pass: one per pass, node-disjoint.
        var two = RegionCluster(
            ("eu-0", RegionPart(1, 0, 0, [UsPlayer])),
            ("eu-1", RegionPart(2, 2.5e6, 0, [UsPlayer2]))
        );
        run = RegionRun(two, model, 200);
        RegionCheck(
            run.Moves.Count == 2 && run.Moves[0].At != run.Moves[1].At,
            $"two units for eu->us: one per pass ({string.Join(", ", run.Moves.Select(m => $"t={m.At} {m.Plan.Plan.Source}->{m.Plan.Plan.Target}"))})"
        );
        // Off: RegionMsPerPlayer 0 plans nothing.
        run = RegionRun(cluster, CostModel.Deployed() with { RegionMsPerPlayer = 0 }, 300);
        RegionCheck(run.Moves.Count == 0, "RegionMsPerPlayer 0: the region tier is off");
    }

    /// <summary>An overloaded region takes no region move, and an overloaded host still sheds across regions.</summary>
    private static void TestRegionOverload()
    {
        CostModel model = CostModel.Deployed();
        // Both us nodes at 900k, eu at 100k: two us players on eu-0 with a 400k unit stay (it would lift the peak).
        var heavyUs = RegionCluster(
            ("eu-0", RegionPart(1, 0, 400_000, [UsPlayer, UsPlayer2])),
            ("us-0", RegionPart(50, 3e6 + 50, 800_000)),
            ("us-1", RegionPart(51, 4e6 + 50, 800_000))
        );
        var run = RegionRun(heavyUs, model, 300);
        RegionCheck(
            run.Moves.Count == 0,
            "the region tier does not move a unit onto an overloaded region"
        );
        // eu-0 overloaded at 1.2M with empty eu-owned units, eu-1 at 600k, us empty: the load tier sheds to us even
        // though every unit wants eu.
        PartitionInfo Owned(ulong id, double x) =>
            RegionPart(
                id,
                x,
                300_000,
                null,
                [
                    [EuOwner, 1000],
                ]
            );
        (PartitionReport Report, string Node)[] overloaded =
        [
            (
                new PartitionReport(
                    3000,
                    1000,
                    [Owned(1, 0), Owned(2, 20_000), Owned(3, 40_000), Owned(4, 60_000)],
                    0,
                    50,
                    SimLoadSupported: true
                ),
                "eu-0"
            ),
            (
                new PartitionReport(
                    3000,
                    1000,
                    [Owned(5, 1e6), Owned(6, 1e6 + 20_000)],
                    0,
                    50,
                    SimLoadSupported: true
                ),
                "eu-1"
            ),
            (new PartitionReport(3000, 1000, [], 0, 50, SimLoadSupported: true), "us-0"),
            (new PartitionReport(3000, 1000, [], 0, 50, SimLoadSupported: true), "us-1"),
        ];
        RegionInputs inputs = RegionTestInputs([.. overloaded.Select(n => n.Node)]);
        RebalancePlan[] plans = ChooseRebalancePlans(
            overloaded,
            model,
            [],
            _ => false,
            regions: inputs
        );
        RegionCheck(
            plans.Any(p => p.Target.StartsWith("us")),
            $"an overloaded region still sheds across regions ({string.Join(", ", plans.Select(p => $"{p.Source}->{p.Target}"))})"
        );
        // With a same-region node free, the load move stays in the region: eu-1 empty, us empty too.
        (PartitionReport Report, string Node)[] spare =
        [
            overloaded[0],
            (new PartitionReport(3000, 1000, [], 0, 50, SimLoadSupported: true), "eu-1"),
            overloaded[2],
            overloaded[3],
        ];
        plans = ChooseRebalancePlans(
            spare,
            model,
            [],
            _ => false,
            regions: RegionTestInputs([.. spare.Select(n => n.Node)])
        );
        RebalancePlan[] control = ChooseRebalancePlans(
            spare,
            model with
            {
                RegionMsPerPlayer = 0,
            },
            [],
            _ => false
        );
        RegionCheck(
            plans.Length > 0 && plans.All(p => p.Target == "eu-1"),
            $"with room in its own region, a load move stays there ({string.Join(", ", plans.Select(p => $"{p.Source}->{p.Target}"))};"
                + $" without the term: {string.Join(", ", control.Select(p => $"{p.Source}->{p.Target}"))})"
        );
    }

    /// <summary>
    /// SE-2268: RegionKeepPlayers. us is the region host here (eu is home). Two us players' units on us-0, 900k with its
    /// filler, the other nodes 100k: the balancer moves one of them to us-1, the other us node, unless the option keeps
    /// them; above RegionKeepPlayersMaxLoad it moves them again. A unit with only a bot aboard is not kept.
    /// </summary>
    private static void TestRegionKeepPlayers()
    {
        CostModel model = CostModel.Deployed();
        var cluster = RegionCluster(
            ("us-0", RegionPart(1, 3e6, 400_000, [UsPlayer])),
            ("us-0", RegionPart(2, 3e6 + 200_000, 400_000, [UsPlayer2]))
        );
        RegionInputs inputs = RegionTestInputs(RegionNodes);
        string Moves(RebalancePlan[] plans) =>
            string.Join(", ", plans.Select(p => $"{p.Source}->{p.Target}"));
        RebalancePlan[] Plan(CostModel m, (PartitionReport Report, string Node)[] c) =>
            ChooseRebalancePlans(c, m, [], _ => false, regions: inputs);
        bool OwnRegion(RebalancePlan p) => p.Source == "us-0" && p.Target == "us-1";

        RebalancePlan[] off = Plan(model, cluster);
        RegionCheck(
            off.Any(OwnRegion),
            $"off (the default): a player's unit moves between the region's nodes ({Moves(off)})"
        );
        CostModel keep = model with
        {
            RegionKeepPlayers = true,
            RegionKeepPlayersMaxLoad = 1_000_000,
        };
        RebalancePlan[] kept = Plan(keep, cluster);
        RegionCheck(
            !kept.Any(p => p.Source == "us-0"),
            $"on: the players' units stay on us-0 ({Moves(kept)})"
        );
        RebalancePlan[] overloaded = Plan(
            keep with
            {
                RegionKeepPlayersMaxLoad = 850_000,
            },
            cluster
        );
        RegionCheck(
            overloaded.Any(OwnRegion),
            $"on, us-0 over RegionKeepPlayersMaxLoad: a unit moves again ({Moves(overloaded)})"
        );
        var bots = RegionCluster(
            ("us-0", RegionPart(1, 3e6, 400_000, [Bot])),
            ("us-0", RegionPart(2, 3e6 + 200_000, 400_000, [Bot + 1]))
        );
        RebalancePlan[] botPlans = Plan(keep, bots);
        RegionCheck(
            botPlans.Any(p => p.Source == "us-0"),
            $"on: units with only bots aboard still move ({Moves(botPlans)})"
        );
    }

    /// <summary>PlayerRegions: the home region by minutes, the 14-day half-life, the file round trip.</summary>
    private static void TestPlayerRegions()
    {
        string directory = Directory.CreateTempSubdirectory("player-regions-").FullName;
        string path = Path.Combine(directory, "player-regions.json");
        DateTime t0 = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var store = new PlayerRegions(path, t0);
        store.Observe([(UsPlayer, "eu")], 100, t0);
        store.Observe([(UsPlayer, "us")], 60, t0.AddDays(14));
        // After 14 days the 100 eu minutes count 50, below the 60 us minutes.
        RegionCheck(
            store.HomeOf(UsPlayer, "eu") == "us",
            "home region by minutes with a 14-day half-life"
        );
        RegionCheck(
            store.HomeOf(EuPlayer, "eu") == "eu",
            "a player never seen gets the fallback (the main region)"
        );
        store.Save();
        RegionCheck(
            new PlayerRegions(path, t0.AddDays(14)).HomeOf(UsPlayer, "eu") == "us",
            "player regions survive a restart (player-regions.json)"
        );
        Directory.Delete(directory, true);
    }
}
