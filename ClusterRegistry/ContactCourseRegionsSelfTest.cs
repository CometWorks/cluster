using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace ClusterRegistry;

/// <summary>
/// SE-3026: two units on nodes of two regions on a contact course come onto one node as well
/// (<see cref="UnitContactCourse.Keeps"/>, <c>DirectGateway.ContactPairs</c>), and the region tier takes the mover
/// home once it has left (<c>DirectGateway.RegionMoveWaitsFor</c>).
/// </summary>
internal static partial class SelfTest
{
    private static void TestContactCourseRegions()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("contact-course-regions: " + what);
        }
        const string home = GatewayOptions.HomeRegion;

        // The rule alone: spheres of 10 m radius, a contact range of 50 m, horizons of 7 s in a region and 10 s
        // between two, takeovers of 2.5 s and 5 s, and no pair is held below 15 m/s.
        static UnitContactCourse.Craft Craft(
            long unit,
            string region,
            double x,
            double vx = 0,
            bool isStatic = false,
            double size = 10,
            int players = 0
        ) =>
            new(
                new(
                    unit,
                    "node-" + unit,
                    [],
                    [
                        [x - size, -size, -size, x + size, size, size],
                    ],
                    Math.Abs(vx) < 0.5,
                    isStatic
                ),
                [x, 0, 0, 10],
                [vx, 0, 0],
                Math.Abs(vx) >= 0.5,
                region,
                Players: players
            );
        static List<UnitRestPlacement.Pair> Pairs(
            double regionSeconds,
            params UnitContactCourse.Craft[] crafts
        ) => UnitContactCourse.Pairs(crafts, 50, 7, 0, double.MaxValue, 2.5, 15, regionSeconds, 5);
        static string Moves(double regionSeconds, params UnitContactCourse.Craft[] crafts) =>
            string.Join(
                " ",
                Pairs(regionSeconds, crafts).Select(pair => $"{pair.Mover.Unit}>{pair.Keeper.Unit}")
            );

        Check(
            Moves(0, Craft(1, "eu", 0), Craft(2, "us", 300, -90)) == ""
                && Moves(0, Craft(1, "eu", 0), Craft(2, "eu", 300, -90)) == "2>1",
            "at 0 a pair of two regions is left alone, and a pair of one region is not"
        );
        Check(
            Moves(10, Craft(1, "eu", 0), Craft(2, "us", 300, -90)) == "2>1",
            "a pair of two regions is a pair"
        );
        Check(
            Moves(0, Craft(1, "eu", 0), Craft(2, "us", 60, -5)) == ""
                && Moves(10, Craft(1, "eu", 0), Craft(2, "us", 60, -5)) == "2>1",
            "inside the contact range too: a creeping ship of the other region is a pair, and none at 0"
        );
        // 90 m/s: 630 m in 7 s, 900 m in 10 s.
        Check(
            Moves(10, Craft(1, "eu", 0), Craft(2, "eu", 820, -90)) == ""
                && Moves(10, Craft(1, "eu", 0), Craft(2, "us", 820, -90)) == "2>1"
                && Moves(10, Craft(1, "eu", 0), Craft(2, "us", 930, -90)) == "",
            "two regions have a horizon of their own"
        );
        // 30 m/s, the boxes 120 m apart: contact in 4 s. A takeover of 2.5 s is over by then, one of 5 s is not.
        Check(
            Pairs(10, Craft(1, "eu", 0), Craft(2, "eu", 140, -30))
                is [{ Course: { Takeover: 2.5, Late: false, Seconds: 7 } }]
                && Pairs(10, Craft(1, "eu", 0), Craft(2, "us", 140, -30))
                    is [{ Course: { Takeover: 5, Late: true, Seconds: 10 } }],
            "two regions have a takeover time of their own, and the wait counts with it"
        );
        Check(
            Moves(
                10,
                Craft(1, "eu", 0, isStatic: true),
                Craft(2, "us", 300, -90, size: 20, players: 3)
            ) == "2>1",
            "a station never moves, whoever is aboard the ship"
        );
        Check(
            Moves(10, Craft(1, "eu", 0, players: 1), Craft(2, "us", 300, -90, size: 20)) == "2>1"
                && Moves(10, Craft(1, "eu", 0, players: 1), Craft(2, "eu", 300, -90, size: 20))
                    == "1>2",
            "between two regions the unit with more players aboard keeps; in a region the bigger one does"
        );
        Check(
            Moves(10, Craft(1, "eu", 0, players: 1), Craft(2, "us", 300, -90, size: 20, players: 1))
                == "1>2",
            "a tie of players leaves it to the bigger unit"
        );

        // Through placement and the region tier. Node "one" is in the home region, node "two" in eu.
        using var bed = new UnitBed();
        GatewayRegistry registry = bed.Registry;
        bed.Pass(TimeSpan.FromSeconds(10));
        registry.SetHandoverConfig(
            new Dictionary<string, string?>
            {
                ["unit.placement"] = "true",
                ["unit.contactRegionSeconds"] = "0",
            }
        );
        const long station = 9801,
            ship = 9802,
            wingman = 9803,
            ferry = 9811,
            hauler = 9812,
            lateStation = 9821,
            lateShip = 9822,
            depot = 9831;
        static double[] Cube(double x, double half) =>
            [x - half, -half, -half, x + half, half, half];
        static UnitPlace Station(double x) =>
            new(x, 0, 0, 50, true, AtRest: true, Static: true) { Box = Cube(x, 30) };
        static UnitPlace Ship(double x, double speed, double half = 6) =>
            new(x, 0, 0, 10, true, Speed: speed, AtRest: speed < 0.5) { Box = Cube(x, half) };
        var places = new Dictionary<long, (string Node, UnitPlace Place)>
        {
            [station] = ("one", Station(0)),
            // An eu pilot's ship of "one" behind the station, for the region tier.
            [wingman] = ("one", Ship(-90, 0)),
            // A manned ferry of the home region and a bigger, unmanned hauler of eu flying at it.
            [ferry] = ("one", Ship(20000, 0)),
        };
        void Fly(double x)
        {
            places[ship] = (places.GetValueOrDefault(ship).Node ?? "two", Ship(x, 90));
            places[hauler] = ("two", Ship(20060 + x, 90, 12));
        }
        Fly(900);
        foreach ((long unit, (string node, _)) in places)
            registry.CreateUnit(unit, node);
        // The players, each aboard a unit and connected through a region's relay.
        static ulong PlayerOf(long unit) => (ulong)unit + 70000;
        static long UnitOf(ulong client) => (long)client - 70000;
        Dictionary<ulong, string> ingress = new()
        {
            [PlayerOf(station)] = home,
            [PlayerOf(ship)] = "eu",
            [PlayerOf(wingman)] = "eu",
            [PlayerOf(ferry)] = home,
        };
        void Report()
        {
            foreach ((long unit, (string node, UnitPlace place)) in places)
                if (registry.UnitOwner(unit) is { Offline: false, Epoch: var epoch })
                    bed.Beat(node, new UnitReport(unit, UnitReport.Sim, epoch, Place: place));
            bed.Pass(TimeSpan.FromSeconds(1));
            foreach (var onNode in ingress.Keys.GroupBy(client => places[UnitOf(client)].Node))
                registry.ReportCharacters(
                    onNode.Key,
                    bed.Nodes[onNode.Key].Epoch,
                    [
                        .. onNode.Select(client => new CharacterUnitReport(
                            client,
                            (long)client,
                            (long)client + 50000,
                            UnitOf(client),
                            true,
                            false,
                            false,
                            bed.NowMs,
                            places[UnitOf(client)].Place.X,
                            0,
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
            ["two"] = "eu",
            ["three"] = home,
        };
        // A world-ready session of each player on its relay.
        Type sessionType = typeof(DirectGateway).GetNestedType("ClientSession", flags)!;
        object clients = typeof(DirectGateway).GetField("_clients", flags)!.GetValue(gateway)!;
        foreach ((ulong client, string region) in ingress)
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
        string[] nodes = ["one", "two"];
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
        void Pass()
        {
            Report();
            unitAsked.Clear(); // the passes of this test are seconds apart on the bed's clock only
            Logged(() => placeUnits.Invoke(gateway, [reports]));
        }
        bool Line(params string[] texts) =>
            log.ToString().Split('\n').Any(line => texts.All(line.Contains));
        bool Granted(long unit, string text = "") => Line($"unit {unit} granted to ", text);

        Pass();
        Fly(810);
        Pass();
        Fly(720);
        Pass();
        Check(
            !log.ToString().Contains("granted"),
            "with unit.contactRegionSeconds 0 no unit of a pair of two regions moves:\n" + log
        );

        registry.SetHandoverConfig(
            new Dictionary<string, string?> { ["unit.contactRegionSeconds"] = null }
        );
        Fly(630);
        Pass();
        long grant = registry.UnitOwner(ship)!.Grant?.Epoch ?? 0;
        Check(
            Granted(
                ship,
                $"to one at {grant}: on a contact course with unit {station} on one (gap 570 m, closing 90 m/s, "
                    + "horizon 10 s, contact in 6.6 s, takeover within 4.5 s)"
            ) && Granted(ship, $"; a region move, {home}<-eu"),
            "the ship of eu flying at the home region's station is granted to the station's node:\n"
                + log
        );
        Check(
            Granted(hauler, $"on a contact course with unit {ferry} on one") && !Granted(ferry),
            "the unmanned hauler comes to the manned ferry's region, though it is the bigger one:\n"
                + log
        );
        Check(!Granted(station) && !Granted(wingman), "the station stays:\n" + log);

        // 30 m/s, first seen 4 s from the station's box: a takeover inside a region is over by then (3.5 s with
        // places 1 s old), one across the region link is not (4.5 s).
        places[lateStation] = ("one", Station(60000));
        places[lateShip] = ("two", Ship(60156, 30));
        registry.CreateUnit(lateStation, "one");
        registry.CreateUnit(lateShip, "two");
        Pass();
        Check(
            !Granted(lateShip)
                && Line(
                    $"unit {lateShip} not granted to one: on a contact course with unit {lateStation} ",
                    "contact in 4.0 s is sooner than a takeover within 4.5 s"
                ),
            "a pair of two regions waits for the longer takeover:\n" + log
        );

        // Seconds later the ship is 4 s from the station's box and its grant is in flight: nothing says that it
        // was refused, and the grant stands.
        Fly(400);
        Pass();
        Check(
            !Line($"unit {ship} not granted") && registry.UnitOwner(ship)!.Grant?.Epoch == grant,
            "a pair whose grant is in flight is not logged as waiting:\n" + log
        );

        // The flip. The ship flies on, 300 m past the station. Its pilot comes in through eu, so the region tier
        // wants the ship back there, but the contact move counts as a region move: the dwell holds it.
        bed.Beat("one", new UnitReport(ship, UnitReport.Sim, grant));
        Check(
            registry.UnitOwner(ship) is { Owner.Node: "one", Grant: null },
            "the ship runs on the station's node"
        );
        CostModel model = CostModel.Deployed() with { RegionConfirmSeconds = 2 };
        DateTime start = DateTime.UtcNow;
        void Tier(double at, double shipAt, double wingmanAt)
        {
            places[ship] = ("one", Ship(shipAt, 0));
            places[wingman] = ("one", Ship(wingmanAt, 0));
            Report();
            Logged(() => regionPass.Invoke(gateway, [reports, model, start.AddSeconds(at)]));
        }
        Tier(1, 300, -90);
        Tier(5, 300, -90);
        Check(
            !Line("Region move: unit " + ship) && registry.UnitOwner(ship)!.Grant == null,
            "the tier leaves the ship inside the dwell that the contact move started:\n" + log
        );
        Check(
            Line(
                $"Region move: unit {wingman} stays on one, not to eu: unit {station}, in contact range"
            )
                && registry.UnitOwner(wingman)!.Grant == null,
            "the tier leaves a ship beside a station that stays:\n" + log
        );

        // After the dwell. The ship is 40 m from the wingman, which is 30 m from the station: the wingman would go
        // to eu with it, but the station holds the wingman, so both stay.
        Tier(700, -150, -90);
        Check(
            Line(
                $"Region move: unit {ship} stays on one, not to eu: unit {station}, in contact range"
            )
                && registry.UnitOwner(ship)!.Grant == null,
            "ships that would go together stay while one of them is beside a station:\n" + log
        );
        // Both 400 m off, beside a depot nobody is at: an empty unit follows its nearest player by placement's own
        // rule, so it keeps no ship. The ship, the keeper of the two, goes first and the wingman waits for it.
        places[depot] = ("one", new UnitPlace(460, 80, 0, 50, true, AtRest: true, Static: true));
        registry.CreateUnit(depot, "one");
        Tier(701, 460, 400);
        Check(
            Line($"Region move: unit {ship} with client(s) {PlayerOf(ship)} eu<-{home}, one->two")
                && registry.UnitOwner(ship)!.Grant?.Target.Node == "two",
            "away from the station the tier takes the ship home:\n" + log
        );
        Check(
            Line(
                $"Region move: unit {wingman} stays on one, not to eu: unit {ship}, in contact range"
            )
                && registry.UnitOwner(wingman)!.Grant == null,
            "the wingman goes after the keeper of the two:\n" + log
        );

        // With the two-region part off the tier moves a ship beside a station as before.
        registry.SetHandoverConfig(
            new Dictionary<string, string?> { ["unit.contactRegionSeconds"] = "0" }
        );
        bed.Beat(
            "two",
            new UnitReport(ship, UnitReport.Sim, registry.UnitOwner(ship)!.Grant!.Epoch)
        );
        places[ship] = ("two", Ship(460, 0));
        places[wingman] = ("one", Ship(-90, 0));
        Report();
        Logged(() => regionPass.Invoke(gateway, [reports, model, start.AddSeconds(2000)]));
        Check(
            registry.UnitOwner(wingman)!.Grant?.Target.Node == "two",
            "with unit.contactRegionSeconds 0 the tier does not wait for a unit beside the carrier:\n"
                + log
        );
    }
}
