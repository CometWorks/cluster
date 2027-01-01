using System.Net;
using System.Reflection;

namespace ClusterRegistry;

/// <summary>
/// SE-2943: units resting on each other end up on one node (<see cref="UnitRestPlacement"/>). The rule on its own (pairs,
/// keeper, waits, the direct neighbors of an offline load), then placement's pass on the unit bed: a ship on node one
/// resting on a pad of node two is granted to two, and an offline unit pinned to a node loads there with the unit it
/// rests on and the unit resting on it, in that order, past the load cap.
/// </summary>
internal static partial class SelfTest
{
    private static void RestAssert(bool value, string what)
    {
        if (!value)
            throw new InvalidOperationException("unit rest pair: " + what);
    }

    private static UnitRestPlacement.Body RestBody(
        long unit,
        string node,
        double[] box,
        bool atRest = true,
        bool isStatic = false
    ) => new(unit, node, box, [box], atRest, isStatic);

    /// <summary>A unit of several grids: their boxes and the union of them.</summary>
    private static UnitRestPlacement.Body RestGrids(
        long unit,
        string node,
        double[][] grids,
        bool isStatic = false
    ) =>
        new(
            unit,
            node,
            [
                grids.Min(x => x[0]),
                grids.Min(x => x[1]),
                grids.Min(x => x[2]),
                grids.Max(x => x[3]),
                grids.Max(x => x[4]),
                grids.Max(x => x[5]),
            ],
            grids,
            true,
            isStatic
        );

    /// <summary>A box of size <paramref name="w"/> x <paramref name="h"/> x <paramref name="w"/> with its low corner at
    /// (<paramref name="x"/>, <paramref name="y"/>, <paramref name="z"/>).</summary>
    private static double[] Box(double x, double y, double z, double w, double h) =>
        [x, y, z, x + w, y + h, z + w];

    private static void TestUnitRestPair()
    {
        TestUnitRestPairRule();
        TestUnitRestPairNeighbors();
        TestUnitRestPairGridBoxes();
        TestUnitRestPairPlacement();
        TestUnitRestPairRefused();
    }

    private static void TestUnitRestPairRule()
    {
        double[] pad = Box(0, 0, 0, 20, 2);
        double[] landed = Box(5, 2.5, 5, 5, 3); // 0.5 m above the pad
        var padBody = RestBody(2, "two", pad, isStatic: true);
        List<UnitRestPlacement.Pair> pairs = UnitRestPlacement.Pairs(
            [RestBody(1, "one", landed), padBody],
            1
        );
        RestAssert(
            pairs is [{ Mover.Unit: 1, Keeper.Unit: 2, Split: true }]
                && Math.Abs(pairs[0].Gap - 0.5) < 1e-9,
            "a ship 0.5 m above a static pad on another node is a pair, the pad keeps"
        );
        RestAssert(
            UnitRestPlacement.Pairs([RestBody(1, "one", landed, atRest: false), padBody], 1).Count
                == 0,
            "a ship not at rest is no pair"
        );
        RestAssert(
            UnitRestPlacement.Pairs([RestBody(1, "one", Box(5, 3.5, 5, 5, 3)), padBody], 1).Count
                == 0,
            "a ship 1.5 m above the pad, past unit.restJoinMeters, is no pair"
        );
        RestAssert(
            UnitRestPlacement.Pairs([RestBody(1, "one", Box(5, 2.5, 5, 30, 3)), padBody], 1)
                is [{ Keeper.Unit: 2 }],
            "the static one keeps, even when smaller"
        );
        RestAssert(
            UnitRestPlacement.Pairs(
                [RestBody(1, "one", Box(5, 2.5, 5, 30, 3)), RestBody(2, "two", pad)],
                1
            )
                is [{ Keeper.Unit: 1 }],
            "neither static: the bigger box keeps"
        );
        RestAssert(
            UnitRestPlacement.Pairs(
                [RestBody(9, "one", Box(0, 2, 0, 20, 2)), RestBody(3, "two", pad)],
                1
            )
                is [{ Keeper.Unit: 3 }],
            "a tie goes to the lower unit id"
        );
        RestAssert(
            UnitRestPlacement
                .Moves(UnitRestPlacement.Pairs([RestBody(1, "two", landed), padBody], 1))
                .Count == 0,
            "a pair on one node needs no move"
        );
        // A chain over three nodes: A on B on C. B goes to C; A waits for B's next place, never to the node B leaves.
        List<UnitRestPlacement.Pair> chain = UnitRestPlacement.Moves(
            UnitRestPlacement.Pairs(
                [
                    RestBody(10, "one", Box(0, 0, 0, 50, 5), isStatic: true),
                    RestBody(11, "two", Box(5, 5, 5, 20, 3)),
                    RestBody(12, "three", Box(8, 8.2, 8, 5, 2)),
                ],
                1
            )
        );
        RestAssert(
            chain is [{ Mover.Unit: 11, Keeper.Unit: 10 }],
            "in a chain the middle unit moves to its support; the top one waits a pass"
        );

        // The waits: a move in flight, a retiring keeper, a node cut off. The pacer refuses a retiring target too.
        var pair = pairs[0];
        var none = new HashSet<string>();
        RestAssert(
            UnitRestPlacement.Decide(pair, _ => false, none, none)
                is { Move: DirectGateway.UnitMove.Grant, Node: "two" },
            "the ship is granted to the pad's node"
        );
        RestAssert(
            UnitRestPlacement.Decide(pair, unit => unit == 2, none, none).Move
                == DirectGateway.UnitMove.None,
            "a grant of the pad in flight: wait"
        );
        RestAssert(
            UnitRestPlacement.Decide(pair, _ => false, new HashSet<string> { "two" }, none).Move
                == DirectGateway.UnitMove.None,
            "the pad's node retires: wait for its drain"
        );
        RestAssert(
            UnitRestPlacement.Decide(pair, _ => false, none, new HashSet<string> { "two" }).Move
                == DirectGateway.UnitMove.None,
            "the pad's node is held in a link-loss window: wait"
        );
        RestAssert(
            UnitRestPlacement.Decide(pair, _ => false, none, new HashSet<string> { "one" }).Move
                == DirectGateway.UnitMove.None,
            "the ship's node is held: wait"
        );
        RestAssert(
            !new UnitMovePacer(8, new HashSet<string> { "two" }, []).Admit(
                new DirectGateway.UnitDecision(DirectGateway.UnitMove.Grant, "two")
            ),
            "the pacer refuses a grant to a retiring node"
        );
        var full = new UnitMovePacer(1, none, new() { ["two"] = 1 });
        RestAssert(
            !full.Admit(UnitRestPlacement.Decide(pair, _ => false, none, none)),
            "a node with its grants in flight takes the ship later"
        );
    }

    private static void TestUnitRestPairNeighbors()
    {
        // One station touching 20 small grids around it, each 0.5 m off its side; a grid on one of them, clear of
        // the station; and a chain A on B on C.
        var station = RestBody(100, "", Box(0, 0, 0, 100, 20), isStatic: true);
        var smalls = Enumerable
            .Range(0, 20)
            .Select(i => RestBody(200 + i, "", Box(i * 5, 20.5, 0, 2, 2)))
            .ToList();
        var onSmall = RestBody(300, "", Box(0, 23, 0, 1.5, 1));
        var c = RestBody(400, "", Box(1000, 0, 0, 50, 5), isStatic: true);
        var b = RestBody(401, "", Box(1005, 5.5, 5, 20, 3));
        var a = RestBody(402, "", Box(1008, 9, 8, 5, 2));
        List<UnitRestPlacement.Body> offline = [station, .. smalls, onSmall, c, b, a];

        (long[] supports, long[] riders, int dropped) = UnitRestPlacement.Neighbors(
            station,
            offline,
            1,
            100
        );
        RestAssert(
            supports.Length == 0
                && riders.SequenceEqual(smalls.Select(x => x.Unit))
                && dropped == 0,
            "a station loads with the 20 grids touching it, not with the grid resting on one of them"
        );
        (supports, riders, _) = UnitRestPlacement.Neighbors(smalls[0], offline, 1, 10);
        RestAssert(
            supports is [100] && riders is [300],
            "a small grid loads after the station and before the grid on it, not with the 19 others"
        );
        (supports, riders, _) = UnitRestPlacement.Neighbors(a, offline, 1, 10);
        RestAssert(supports is [401] && riders.Length == 0, "A on B on C: A loads with B only");
        (supports, riders, _) = UnitRestPlacement.Neighbors(b, offline, 1, 10);
        RestAssert(supports is [400] && riders is [402], "B loads after C and before A");
        RestAssert(
            UnitRestPlacement.Neighbors(b, [c, a with { AtRest = false }], 1, 10) is { Riders: [] },
            "a unit saved moving is no neighbor"
        );
        RestAssert(
            UnitRestPlacement.OfflineBody(
                new UnitRow
                {
                    Unit = 1,
                    Offline = true,
                    Sphere = [0, 0, 0, 10],
                }
            ) == null,
            "an older row with a sphere and no box pulls in nothing"
        );
        RestAssert(
            UnitRestPlacement.OfflineBody(
                new UnitRow
                {
                    Unit = 1,
                    Offline = true,
                    Box = Box(0, 0, 0, 1, 1),
                }
            ) == null,
            "a row with a union box and no grid boxes pulls in nothing"
        );
        RestAssert(
            UnitRestPlacement.OfflineBody(
                new UnitRow
                {
                    Unit = 1,
                    Offline = true,
                    Box = Box(0, 0, 0, 1, 1),
                    GridBoxes = [Box(0, 0, 0, 1, 1)],
                }
            )
                is { AtRest: true },
            "a row whose rest flag is unknown counts as at rest: the boxes alone decide"
        );

        // unit.restPullMax: the station's 20 grids at gaps 0.05, 0.10, ... 1.0 m; with a cap of 10 the 10 nearest.
        List<UnitRestPlacement.Body> ring =
        [
            .. Enumerable
                .Range(0, 20)
                .Select(i => RestBody(500 + i, "", Box(i * 5, 20 + 0.05 * (20 - i), 0, 2, 2))),
        ];
        (supports, riders, dropped) = UnitRestPlacement.Neighbors(station, ring, 1, 10);
        RestAssert(
            supports.Length == 0
                && riders.SequenceEqual(Enumerable.Range(510, 10).Select(i => (long)i))
                && dropped == 10,
            "past unit.restPullMax the nearest come along and the rest are counted as dropped: "
                + string.Join(",", riders)
                + $" dropped {dropped}"
        );
    }

    /// <summary>Grid boxes, not the union: a base of grids spread apart, a ship parked inside its union box.</summary>
    private static void TestUnitRestPairGridBoxes()
    {
        // Four 10 m grids at the corners of a 100 m square, static: the union is 100 x 10 x 100.
        var base_ = RestGrids(
            1,
            "two",
            [
                Box(0, 0, 0, 10, 10),
                Box(90, 0, 0, 10, 10),
                Box(0, 0, 90, 10, 10),
                Box(90, 0, 90, 10, 10),
            ],
            isStatic: true
        );
        var inside = RestBody(2, "one", Box(45, 2, 45, 5, 3)); // in the union, 35 m from every grid
        RestAssert(
            UnitRestPlacement.Pairs([base_, inside], 1).Count == 0,
            "a ship inside a base's union box, clear of its grids, is no pair"
        );
        RestAssert(
            UnitRestPlacement.Neighbors(
                inside with
                {
                    Node = "",
                },
                [base_ with { Node = "" }],
                1,
                10
            )
                is { Supports: [], Riders: [], Dropped: 0 }
                && UnitRestPlacement.Neighbors(
                    base_ with
                    {
                        Node = "",
                    },
                    [inside with { Node = "" }],
                    1,
                    10
                )
                    is { Supports: [], Riders: [], Dropped: 0 },
            "and pulls in nothing either way"
        );
        var landed = RestBody(3, "one", Box(92, 10.5, 92, 5, 3)); // 0.5 m above one corner grid
        RestAssert(
            UnitRestPlacement.Pairs([base_, landed], 1)
                is [{ Mover.Unit: 3, Keeper.Unit: 1, Split: true }] pairs
                && Math.Abs(pairs[0].Gap - 0.5) < 1e-9,
            "a ship 0.5 m above one of the base's grids is a pair, the base keeps"
        );
        RestAssert(
            UnitRestPlacement.Neighbors(
                landed with
                {
                    Node = "",
                },
                [base_ with { Node = "" }],
                1,
                10
            )
                is { Supports: [1] },
            "and loads with the base"
        );
        // A node's grid boxes after a parked save's profiles, as the save endpoint reads them.
        RestAssert(
            UnitRestPlacement.ParseGridBoxes(
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(base_.GridBoxes)
            )
                is { Length: 4 } parsed
                && parsed[3].SequenceEqual(base_.GridBoxes[3])
                && UnitRestPlacement.ParseGridBoxes("[[1,2,3]]"u8.ToArray()) == null
                && UnitRestPlacement.ParseGridBoxes("not json"u8.ToArray()) == null,
            "the save's grid boxes parse, and a box that is not six numbers is refused"
        );
    }

    /// <summary>Placement's pass on the unit bed, through the Gateway's private PlaceUnits.</summary>
    private static void TestUnitRestPairPlacement()
    {
        using var bed = new UnitBed();
        GatewayRegistry registry = bed.Registry;
        registry.SetHandoverConfig(
            new Dictionary<string, string?>
            {
                ["unit.placement"] = "true",
                ["unit.maxPendingMoves"] = "1",
            }
        );
        const long ship = 7101,
            pad = 7102;
        registry.CreateUnit(ship, "one");
        registry.CreateUnit(pad, "two");
        UnitPlace Place(double[] box, bool atRest, bool isStatic) =>
            new(0, 0, 0, 50, false, Box: box, AtRest: atRest, Static: isStatic, GridBoxes: [box]);

        // An offline cluster: a station, a grid on it, a grid on that one, and another grid on the station.
        const long station = 7201,
            onStation = 7202,
            onTop = 7203,
            alsoOnStation = 7204;
        void Park(long unit, double[] box, bool isStatic)
        {
            registry.CreateUnit(unit, "three");
            long unload = registry.UnloadUnit(unit);
            bed.Beat("three", new UnitReport(unit, UnitReport.Sim, 1, Handled: 1));
            registry.SaveUnit(
                unit,
                "three",
                bed.Nodes["three"].Epoch,
                9,
                DateTime.UtcNow.Ticks,
                1,
                [1],
                sphere: [0, 0, 0, 10],
                rest: new UnitRestFacts(box, true, isStatic, [box])
            );
            bed.Beat(
                "three",
                new UnitReport(unit, UnitReport.Parked, 1, Offer: new UnitOffer(unload, 9))
            );
            RestAssert(
                registry.UnitOwner(unit)
                    is { Offline: true, Box.Length: 6, GridBoxes.Length: 1, AtRest: true },
                $"unit {unit} parked with its box"
            );
        }
        Park(station, Box(5000, 0, 0, 100, 20), true);
        Park(onStation, Box(5000, 20.5, 0, 10, 5), false);
        Park(onTop, Box(5000, 26, 0, 4, 2), false);
        Park(alsoOnStation, Box(5050, 20.5, 0, 10, 5), false);

        var options = new GatewayOptions(
            new(IPAddress.Loopback, FreeUdpPort()),
            new(IPAddress.Loopback, FreeUdpPort()),
            new(IPAddress.Loopback, FreeTcpPort()),
            false,
            null,
            null,
            null,
            null,
            TimeSpan.FromMinutes(10),
            Admission,
            null,
            []
        );
        using var gateway = new DirectGateway(options);
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        typeof(DirectGateway).GetField("_registry", flags)!.SetValue(gateway, registry);
        Type served = typeof(DirectGateway).GetNestedType("ServedNode", BindingFlags.NonPublic)!;
        Type pairType = typeof(ValueTuple<,>).MakeGenericType(served, typeof(PartitionReport));
        string[] nodes = ["one", "two", "three"];
        Array reports = Array.CreateInstance(pairType, nodes.Length);
        for (int i = 0; i < nodes.Length; i++)
            reports.SetValue(
                Activator.CreateInstance(
                    pairType,
                    Activator.CreateInstance(served, nodes[i], bed.Nodes[nodes[i]].Epoch, "", null),
                    new PartitionReport(3000, 1000, 0)
                ),
                i
            );
        MethodInfo placeUnits = typeof(DirectGateway).GetMethod("PlaceUnits", flags)!;
        var log = new StringWriter();
        void Pass()
        {
            Console.SetOut(log);
            try
            {
                placeUnits.Invoke(gateway, [reports]);
            }
            finally
            {
                Console.SetOut(TextWriter.Null);
            }
        }

        // Not at rest: nothing happens.
        bed.Beat(
            "one",
            new UnitReport(
                ship,
                UnitReport.Sim,
                1,
                Place: Place(Box(5, 2.5, 5, 5, 3), false, false)
            )
        );
        bed.Beat(
            "two",
            new UnitReport(pad, UnitReport.Sim, 1, Place: Place(Box(0, 0, 0, 20, 2), true, true))
        );
        Pass();
        RestAssert(
            registry.UnitOwner(ship)!.Grant == null,
            "a ship still moving stays where it is"
        );

        // At rest, 0.5 m above the pad: the ship goes to the pad's node.
        bed.Beat(
            "one",
            new UnitReport(ship, UnitReport.Sim, 1, Place: Place(Box(5, 2.5, 5, 5, 3), true, false))
        );
        gateway.PinUnit(onStation, "three");
        Pass();
        RestAssert(
            registry.UnitOwner(ship) is { Grant.Target.Node: "two" }
                && registry.UnitOwner(pad)!.Grant == null,
            "the ship resting on the pad is granted to the pad's node, the pad stays"
        );

        // The pinned unit loaded on three with the station first and the grid on it after it, three loads past the cap
        // of one; the other grid on the station stays offline.
        RestAssert(
            new[] { station, onStation, onTop }.All(unit =>
                registry.UnitOwner(unit) is { Offline: false, Owner.Node: "three" }
            ) && registry.UnitOwner(alsoOnStation)!.Offline,
            "an offline unit loads with its direct support and the unit on it, nothing further"
        );
        string text = log.ToString();
        int First(long unit) =>
            text.IndexOf($"Unit {unit}: loaded on three", StringComparison.Ordinal);
        RestAssert(
            First(station) >= 0
                && First(station) < First(onStation)
                && First(onStation) < First(onTop),
            "the support loads before the unit resting on it\n" + text
        );
    }

    /// <summary>
    /// SE-3230: a ship standing inside a grid of another node. The takeover is refused there and its owner gives the
    /// grant back after 30 s; the rest rule ordered it again at once, 38 times in 21 minutes on Octahedron, ahead of
    /// the drain of the ship's own node.
    /// </summary>
    private static void TestUnitRestPairRefused()
    {
        using var bed = new UnitBed();
        GatewayRegistry registry = bed.Registry;
        const long ship = 7301,
            pit = 7302;
        void Configure(string refusedSeconds) =>
            registry.SetHandoverConfig(
                new Dictionary<string, string?>
                {
                    ["unit.placement"] = "true",
                    ["unit.refusedSeconds"] = refusedSeconds,
                }
            );
        registry.CreateUnit(ship, "one");
        registry.CreateUnit(pit, "two");
        var options = new GatewayOptions(
            new(IPAddress.Loopback, FreeUdpPort()),
            new(IPAddress.Loopback, FreeUdpPort()),
            new(IPAddress.Loopback, FreeTcpPort()),
            false,
            null,
            null,
            null,
            null,
            TimeSpan.FromMinutes(10),
            Admission,
            null,
            []
        );
        using var gateway = new DirectGateway(options);
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        typeof(DirectGateway).GetField("_registry", flags)!.SetValue(gateway, registry);
        var asked =
            (Dictionary<long, DateTime>)
                typeof(DirectGateway).GetField("_unitAsked", flags)!.GetValue(gateway)!;
        var grantedAt = (System.Collections.Concurrent.ConcurrentDictionary<long, DateTime>)
            typeof(GatewayRegistry).GetField("_unitGrantedAt", flags)!.GetValue(registry)!;
        object state = typeof(GatewayRegistry).GetField("_state", flags)!.GetValue(registry)!;
        Type served = typeof(DirectGateway).GetNestedType("ServedNode", BindingFlags.NonPublic)!;
        Type pairType = typeof(ValueTuple<,>).MakeGenericType(served, typeof(PartitionReport));
        string[] nodes = ["one", "two", "three"];
        Array reports = Array.CreateInstance(pairType, nodes.Length);
        for (int i = 0; i < nodes.Length; i++)
            reports.SetValue(
                Activator.CreateInstance(
                    pairType,
                    Activator.CreateInstance(served, nodes[i], bed.Nodes[nodes[i]].Epoch, "", null),
                    new PartitionReport(3000, 1000, 0)
                ),
                i
            );
        MethodInfo placeUnits = typeof(DirectGateway).GetMethod("PlaceUnits", flags)!;
        double at = 0;
        // Both units report; the spacing of two decisions about the ship is over.
        UnitGrant? Pass(long abandoned = 0)
        {
            double[] hull = Box(5 + at, 1, 5, 5, 3),
                walls = Box(0, 0, 0, 20, 10);
            bed.Beat(
                "one",
                new UnitReport(
                    ship,
                    UnitReport.Sim,
                    registry.UnitOwner(ship)!.Epoch,
                    Abandoned: abandoned,
                    Place: new(at, 0, 0, 5, false, Box: hull, AtRest: true, GridBoxes: [hull])
                )
            );
            bed.Beat(
                "two",
                new UnitReport(
                    pit,
                    UnitReport.Sim,
                    1,
                    Place: new(
                        0,
                        0,
                        0,
                        20,
                        false,
                        Box: walls,
                        AtRest: true,
                        Static: true,
                        GridBoxes: [walls]
                    )
                )
            );
            asked.Clear();
            placeUnits.Invoke(gateway, [reports]);
            return registry.UnitOwner(ship)!.Grant;
        }
        // The owner gives the pending grant back after this many seconds; the grant of the next pass.
        UnitGrant? GiveBack(double seconds)
        {
            grantedAt[ship] = DateTime.UtcNow - TimeSpan.FromSeconds(seconds);
            return Pass(registry.UnitOwner(ship)!.Grant!.Epoch);
        }

        Configure("0");
        RestAssert(Pass() is { Target.Node: "two" }, "the ship is granted to the pit's node");
        RestAssert(
            GiveBack(34) is { Target.Node: "two" },
            "with unit.refusedSeconds 0 the refused grant is ordered again at once"
        );
        Configure("300");
        RestAssert(
            GiveBack(2) is { Target.Node: "two" },
            "a grant given back early, for a merge, is ordered again"
        );
        RestAssert(GiveBack(34) == null, "a refused grant is not ordered again");
        RestAssert(Pass() == null, "nor in a later pass");

        // The ship moves: the takeover may work now.
        at = 1;
        RestAssert(Pass() is { Target.Node: "two" }, "a ship that moved is granted again");
        RestAssert(GiveBack(34) == null, "and refused again");

        // SE-3377: the ship stood still for a flip and the target did not start it.
        void Probed()
        {
            long grant = registry.UnitOwner(ship)!.Grant!.Epoch;
            bed.Beat(
                "two",
                new UnitReport(
                    ship,
                    UnitReport.Shadow,
                    grant,
                    Answer: new UnitAnswer(grant, false, true)
                )
            );
        }
        UnitGrant? Fail()
        {
            bed.Beat(
                "one",
                new UnitReport(
                    ship,
                    UnitReport.Stopped,
                    registry.UnitOwner(ship)!.Epoch,
                    Query: true
                )
            );
            Probed();
            return Pass();
        }
        var failed =
            (Dictionary<long, (string Node, int Count, DateTime At)>)
                typeof(GatewayRegistry).GetField("_unitFailed", flags)!.GetValue(registry)!;
        void Later(double seconds) =>
            failed[ship] = failed[ship] with
            {
                At = failed[ship].At - TimeSpan.FromSeconds(seconds),
            };
        at = 2;
        RestAssert(Pass() is { Target.Node: "two" }, "the ship moved once more");
        RestAssert(Fail() == null, "a flip that failed is not ordered again at once");
        at = 3;
        RestAssert(Pass() == null, "nor when the ship moves meanwhile");
        var summons = (System.Collections.Concurrent.ConcurrentDictionary<
            long,
            (string Node, DateTime Until)
        >)
            typeof(DirectGateway).GetField("_unitSummons", flags)!.GetValue(gateway)!;
        summons[ship] = ("two", DateTime.UtcNow.AddMinutes(5));
        RestAssert(Pass() == null, "nor for a player who summons it");
        Later(16);
        RestAssert(Pass() is { Target.Node: "two" }, "after 15 s it is");
        RestAssert(Fail() == null, "it fails again");
        Later(16);
        RestAssert(Pass() == null, "the second wait is longer");
        Later(15);
        RestAssert(Pass() is { Target.Node: "two" }, "and ends after 30 s");
        summons.Clear();
        registry.WithdrawUnit(ship);
        Probed();
        RestAssert(failed[ship].Count == 2, "a grant that placement withdrew is no failure");
        failed.Clear();
        at = 4;
        RestAssert(
            GatewayRegistry.FailedFlipWaitOf(40, TimeSpan.FromMinutes(5))
                == TimeSpan.FromMinutes(5),
            "the wait ends at unit.refusedSeconds"
        );

        // Its node retires: the drain moves it, and the refused pair does not hold it back.
        object scale = state.GetType().GetProperty("Scale")!.GetValue(state)!;
        ((ICollection<string>)scale.GetType().GetProperty("Retiring")!.GetValue(scale)!).Add("one");
        Pass();
        RestAssert(
            registry.UnitOwner(ship) is { Unload: not 0 } or { Grant.Target.Node: "three" },
            "the drain of the ship's node takes it"
        );
    }
}
