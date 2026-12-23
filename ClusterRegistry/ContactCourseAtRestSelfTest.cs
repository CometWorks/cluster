using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace ClusterRegistry;

/// <summary>
/// SE-3026: units at rest around a ship that a player is aboard or beside come onto one node before anything moves
/// (<see cref="UnitContactCourse.Parked"/>, <c>DirectGateway.ContactPairs</c>). A test flight from rest, 12 m from a
/// connector of another node's station, went through the station.
/// </summary>
internal static partial class SelfTest
{
    private static void TestContactCourseAtRest()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("contact-course-at-rest: " + what);
        }
        const string home = GatewayOptions.HomeRegion;
        static double[] Cube(double x, double half) =>
            [x - half, -half, -half, x + half, half, half];

        // The rule alone: a contact range of 50 m between boxes.
        static UnitContactCourse.Craft Craft(
            long unit,
            string node,
            double x,
            bool crewed = false,
            bool isStatic = false,
            double half = 6,
            string region = "eu",
            double speed = 0,
            bool boxes = true,
            double radius = 10,
            int players = 0
        ) =>
            new(
                new(
                    unit,
                    node,
                    boxes ? Cube(x, half) : [],
                    boxes ? [Cube(x, half)] : [],
                    speed < 0.5,
                    isStatic
                ),
                [x, 0, 0, radius],
                [-speed, 0, 0],
                speed >= 0.5,
                region,
                Players: players,
                Crewed: crewed
            );
        static string Moves(
            UnitContactCourse.Craft[] crafts,
            bool regions = false,
            Func<UnitContactCourse.Craft, UnitContactCourse.Craft, bool>? anchored = null
        ) =>
            string.Join(
                " ",
                UnitContactCourse
                    .Parked(crafts, 50, regions, anchored)
                    .Where(pair => pair.Split)
                    .Select(pair => $"{pair.Mover.Unit}>{pair.Keeper.Unit}")
            );
        static UnitContactCourse.Craft Station(
            long unit,
            string node,
            double x,
            double half = 30
        ) => Craft(unit, node, x, isStatic: true, half: half, radius: 2 * half);

        // A station of node a and a ship of node b, their boxes 12 m apart.
        Check(
            Moves([Station(1, "a", 0), Craft(2, "b", 48, crewed: true)]) == "2>1"
                && Moves([Station(1, "a", 0), Craft(2, "b", 48)]) == "",
            "a crewed ship at rest 12 m from a station comes to its node, an empty one does not"
        );
        Check(
            Moves([Station(1, "a", 0), Craft(2, "b", 86, crewed: true)]) == "2>1"
                && Moves([Station(1, "a", 0), Craft(2, "b", 87, crewed: true)]) == "",
            "the contact range counts between the boxes: 50 m is in, 51 m is out"
        );
        Check(
            Moves([Station(1, "a", 0), Craft(2, "b", 48, crewed: true, speed: 2)]) == "",
            "a ship that moves is the contact course's, not a parked one"
        );
        // A sphere of 200 m around a station whose grid ends 30 m from its center: the ship is inside the sphere and
        // 84 m from the grid. Without boxes the spheres count.
        Check(
            Moves([
                Craft(1, "a", 0, isStatic: true, half: 30, radius: 200),
                Craft(2, "b", 120, crewed: true),
            ]) == ""
                && Moves([
                    Craft(1, "a", 0, isStatic: true, boxes: false, radius: 200),
                    Craft(2, "b", 120, crewed: true, boxes: false),
                ]) == "2>1",
            "a ship inside a station's sphere but far from its grids is not parked at it"
        );
        List<UnitRestPlacement.Pair> through = UnitContactCourse.Pairs(
            [Station(1, "a", 0), Craft(2, "b", 48, crewed: true)],
            50,
            7,
            atRest: true
        );
        Check(
            through is [{ Course: { AtRest: true, Late: false }, Gap: 12 }]
                && UnitContactCourse
                    .Pairs([Station(1, "a", 0), Craft(2, "b", 48, crewed: true)], 50, 7)
                    .Count == 0,
            "the pairs of the contact rule hold the parked ones only when asked, and none of them waits"
        );
        // A crewed ship of node b between a station of node a and a bigger one of its own node: the ship has to be
        // able to dock at either, so the smaller station comes over. Pair by pair the ship would leave for it.
        Check(
            Moves([
                Station(1, "a", -48),
                Station(2, "b", 60, half: 40),
                Craft(3, "b", 0, crewed: true),
            ]) == "1>2",
            "units linked through a crewed ship come to the node of the keeper of them all"
        );
        // Two crewed ships of two nodes, 68 m apart, and an empty one of a third node between them.
        Check(
            Moves([
                Craft(5, "a", 0, crewed: true),
                Craft(4, "b", 40),
                Craft(6, "c", 80, crewed: true),
            ]) == "5>4 6>4",
            "two crewed ships that share a neighbor are one group"
        );
        // Two regions.
        UnitContactCourse.Craft[] across =
        [
            Craft(1, "a", 0, isStatic: true, half: 30, region: home),
            Craft(2, "b", 48, crewed: true, players: 1),
        ];
        var asked = new List<string>();
        Check(
            Moves(across) == ""
                && Moves(across, true, (_, _) => false) == ""
                && Moves(
                    across,
                    true,
                    (keeper, mover) =>
                    {
                        asked.Add($"{mover.Body.Unit}>{keeper.Body.Unit}");
                        return true;
                    }
                ) == "2>1"
                && asked is ["2>1"],
            "between two regions a parked pair needs the switch and a keeper that a player stays at"
        );
        Check(
            Moves(
                [
                    Craft(1, "a", 0, half: 12, region: home),
                    Craft(2, "b", 30, crewed: true, players: 1),
                ],
                true
            ) == "1>2",
            "between two regions the keeper is the one of a pair of two regions: the crewed ship, not the bigger one"
        );
        Check(
            Moves(
                [
                    Craft(1, "a", -48, isStatic: true, half: 30, region: home),
                    Craft(2, "b", 60, isStatic: true, half: 40),
                    Craft(3, "c", 0, crewed: true),
                ],
                true
            ) == "3>1 3>2",
            "a group does not reach across regions: the station of the other region stays where it is"
        );

        // Through placement and the region tier. Nodes one and two are in the home region, node three in eu.
        using var bed = new UnitBed();
        GatewayRegistry registry = bed.Registry;
        bed.Pass(TimeSpan.FromSeconds(10));
        registry.SetHandoverConfig(
            new Dictionary<string, string?>
            {
                ["unit.placement"] = "true",
                ["unit.contactAtRest"] = "false",
                ["unit.contactRegionSeconds"] = "0",
            }
        );
        static UnitPlace Base(double x) =>
            new(x, 0, 0, 50, true, AtRest: true, Static: true)
            {
                Box = Cube(x, 30),
                GridBoxes = [Cube(x, 30)],
            };
        static UnitPlace Ship(double x) =>
            new(x, 0, 0, 10, true, AtRest: true) { Box = Cube(x, 6), GridBoxes = [Cube(x, 6)] };
        // Each case is a station of node one at x and a ship 12 m from its box, 20 km from the next case.
        const long station = 9901,
            ship = 9902,
            besideStation = 9911,
            besideShip = 9912,
            farStation = 9921,
            farShip = 9922,
            mannedStation = 9931,
            emptyShip = 9932,
            lonelyStation = 9941,
            visitor = 9942,
            hostStation = 9951,
            guest = 9952;
        var places = new Dictionary<long, (string Node, UnitPlace Place)>
        {
            [station] = ("one", Base(0)),
            [ship] = ("two", Ship(48)),
            [besideStation] = ("one", Base(20000)),
            [besideShip] = ("two", Ship(20048)),
            [farStation] = ("one", Base(40000)),
            [farShip] = ("two", Ship(40048)),
            [mannedStation] = ("one", Base(60000)),
            [emptyShip] = ("two", Ship(60048)),
            [lonelyStation] = ("one", Base(80000)),
            [visitor] = ("three", Ship(80048)),
            [hostStation] = ("one", Base(100000)),
            [guest] = ("three", Ship(100048)),
        };
        foreach ((long unit, (string node, _)) in places)
            registry.CreateUnit(unit, node);
        // The players: aboard a unit (its node is theirs), or on foot at (x, y) on a node. Each station has a
        // player of node one floating 10 m above it, who keeps it there against the nearest-player rule.
        var players =
            new Dictionary<ulong, (long Carrier, string Node, double X, double Y, string Region)>();
        ulong next = 70000;
        ulong Aboard(long unit, string region = home)
        {
            players[++next] = (unit, "", 0, 0, region);
            return next;
        }
        ulong OnFoot(string node, double x, double y, string region = home)
        {
            players[++next] = (0, node, x, y, region);
            return next;
        }
        OnFoot("one", 0, 40);
        Aboard(ship);
        OnFoot("one", 20000, 40);
        OnFoot("two", 20048, 30); // 24 m from the ship: beside it
        OnFoot("one", 40030, 40); // of node one, 36 m from the ship of node two
        OnFoot("two", 40048, 80); // 74 m from the ship: not beside it
        Aboard(mannedStation);
        OnFoot("two", 60048, 150); // keeps the empty ship on node two, far from it
        OnFoot("one", 80000, 150); // keeps the station on node one, 120 m from it: not at it
        ulong traveller = Aboard(visitor, "eu");
        OnFoot("one", 100000, 40);
        ulong guestPilot = Aboard(guest, "eu");

        void Report()
        {
            foreach ((long unit, (string node, UnitPlace place)) in places)
                if (registry.UnitOwner(unit) is { Offline: false, Epoch: var epoch })
                    bed.Beat(node, new UnitReport(unit, UnitReport.Sim, epoch, Place: place));
            bed.Pass(TimeSpan.FromSeconds(1));
            foreach (
                var onNode in players.GroupBy(player =>
                    player.Value.Carrier != 0
                        ? places[player.Value.Carrier].Node
                        : player.Value.Node
                )
            )
                registry.ReportCharacters(
                    onNode.Key,
                    bed.Nodes[onNode.Key].Epoch,
                    [
                        .. onNode.Select(player => new CharacterUnitReport(
                            player.Key,
                            (long)player.Key,
                            (long)player.Key + 50000,
                            player.Value.Carrier,
                            true,
                            false,
                            false,
                            bed.NowMs,
                            player.Value.Carrier != 0
                                ? places[player.Value.Carrier].Place.X
                                : player.Value.X,
                            player.Value.Y,
                            0,
                            0,
                            false
                        )),
                    ]
                );
        }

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
        gateway.TestNodeRegions = new()
        {
            ["one"] = home,
            ["two"] = home,
            ["three"] = "eu",
        };
        // A world-ready session of each player on its relay.
        Type sessionType = typeof(DirectGateway).GetNestedType("ClientSession", flags)!;
        object clients = typeof(DirectGateway).GetField("_clients", flags)!.GetValue(gateway)!;
        foreach ((ulong client, (_, _, _, _, string region)) in players)
        {
            object session = Activator.CreateInstance(
                sessionType,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                [client, new IPEndPoint(IPAddress.Loopback, 1), null],
                null
            )!;
            sessionType
                .GetField("Client")!
                .SetValue(
                    session,
                    RuntimeHelpers.GetUninitializedObject(typeof(DirectClientChannel))
                );
            sessionType.GetField("IngressRegion")!.SetValue(session, region);
            sessionType.GetField("WorldReady")!.SetValue(session, true);
            clients.GetType().GetMethod("TryAdd")!.Invoke(clients, [client, session]);
        }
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
        MethodInfo regionPass = typeof(DirectGateway).GetMethod("UnitRegionPass", flags)!;
        var unitAsked =
            (Dictionary<long, DateTime>)
                typeof(DirectGateway).GetField("_unitAsked", flags)!.GetValue(gateway)!;
        var log = new StringWriter();
        void Logged(Action act)
        {
            Console.SetOut(log);
            try
            {
                act();
            }
            finally
            {
                Console.SetOut(TextWriter.Null);
            }
        }
        void Pass(bool spaced = false)
        {
            Report();
            if (!spaced)
                unitAsked.Clear(); // the passes of this test are seconds apart on the bed's clock only
            Logged(() => placeUnits.Invoke(gateway, [reports]));
        }
        bool Line(params string[] texts) =>
            log.ToString().Split('\n').Any(line => texts.All(line.Contains));
        bool Granted(long unit, string text = "") => Line($"unit {unit} granted to ", text);
        string Parked(long keeper) =>
            $"parked 12 m from unit {keeper} on one: a ship in their contact range has a player aboard or beside it";

        // Off: every pair stays on its two nodes. Each unit has a player of its own node, so no other rule moves it.
        Pass();
        Pass();
        Pass();
        Check(
            !log.ToString().Contains("granted"),
            "with unit.contactAtRest false no parked unit moves:\n" + log
        );

        registry.SetHandoverConfig(
            new Dictionary<string, string?> { ["unit.contactAtRest"] = null }
        );
        Pass();
        long grant = registry.UnitOwner(ship)!.Grant?.Epoch ?? 0;
        Check(
            Granted(ship, $"to one at {grant}: {Parked(station)}") && !Granted(station),
            "a ship with its pilot aboard, parked 12 m from another node's station, comes to that node:\n"
                + log
        );
        Check(
            Granted(besideShip, Parked(besideStation)),
            "a ship with a player on foot beside it comes too:\n" + log
        );
        Check(
            !Granted(farShip) && !Granted(farStation),
            "a player 74 m from a ship does not make it one that may fly off:\n" + log
        );
        Check(
            !Granted(emptyShip) && !Granted(mannedStation),
            "a station goes nowhere, so a player standing on it brings no parked ship to it:\n"
                + log
        );
        Check(
            !Granted(visitor) && !Granted(guest),
            "with unit.contactRegionSeconds 0 no parked pair of two regions comes together:\n" + log
        );

        // The owner gives the grant back (the target refused a takeover inside its grid, say). A parked pair asks
        // again after the ordinary 10 s between two decisions on a unit, not after the 2 s of a contact course.
        bed.Beat(
            "two",
            new UnitReport(ship, UnitReport.Sim, registry.UnitOwner(ship)!.Epoch, Abandoned: grant)
        );
        Check(registry.UnitOwner(ship) is { Owner.Node: "two", Grant: null }, "the grant is back");
        unitAsked[ship] = DateTime.UtcNow.AddSeconds(-4);
        Pass(spaced: true);
        Check(
            registry.UnitOwner(ship)!.Grant == null,
            "a parked pair is not ordered again 4 s after the last order:\n" + log
        );
        unitAsked[ship] = DateTime.UtcNow.AddSeconds(-11);
        Pass(spaced: true);
        Check(
            registry.UnitOwner(ship)!.Grant?.Target.Node == "one",
            "a parked pair is ordered again after 10 s:\n" + log
        );

        // Two regions. The visitor's station has a player of its node 120 m away and nobody at it: the visitor
        // stays in its region (the region tier would take it home from there, and the pair would bring it back).
        // The guest's station has a player of the home region beside it, so the guest comes over, as a region move.
        registry.SetHandoverConfig(
            new Dictionary<string, string?> { ["unit.contactRegionSeconds"] = null }
        );
        Pass();
        long guestGrant = registry.UnitOwner(guest)!.Grant?.Epoch ?? 0;
        Check(
            Granted(guest, $"to one at {guestGrant}: {Parked(hostStation)}")
                && Granted(guest, $"; a region move, {home}<-eu"),
            "a crewed ship parked at another region's station that a player is at comes to it:\n"
                + log
        );
        Check(
            !Granted(visitor),
            "a crewed ship parked at another region's station nobody is at stays in its region:\n"
                + log
        );

        // The region tier agrees: after its dwell the guest stays on the station's node for the player there.
        bed.Beat("one", new UnitReport(guest, UnitReport.Sim, guestGrant));
        places[guest] = ("one", places[guest].Place);
        Check(
            registry.UnitOwner(guest) is { Owner.Node: "one", Grant: null },
            "the guest runs on the station's node"
        );
        CostModel model = CostModel.Deployed() with { RegionConfirmSeconds = 2 };
        DateTime start = DateTime.UtcNow;
        foreach (double at in new[] { 1, 5, 700, 705 })
        {
            Report();
            Logged(() => regionPass.Invoke(gateway, [reports, model, start.AddSeconds(at)]));
        }
        Check(
            Line(
                $"Region move: unit {guest} stays on one, not to eu: unit {hostStation}, in contact range"
            )
                && registry.UnitOwner(guest)!.Grant == null,
            "the region tier leaves the guest at the station it came to:\n" + log
        );
        Pass();
        Check(
            registry.UnitOwner(guest) is { Owner.Node: "one", Grant: null }
                && log.ToString().Split($"unit {guest} granted").Length == 2,
            "and the guest moves once:\n" + log
        );
        _ = traveller;
        _ = guestPilot;
    }
}
