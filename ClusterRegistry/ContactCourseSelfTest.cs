using System.Net;
using System.Reflection;

namespace ClusterRegistry;

/// <summary>
/// SE-3026: two units of different nodes on a contact course come onto one node before they touch
/// (<see cref="UnitContactCourse"/>, <c>DirectGateway.ContactPairs</c>).
/// </summary>
internal static partial class SelfTest
{
    private static void TestContactCourse()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("contact-course: " + what);
        }

        // The rule alone: spheres of 10 m radius, a contact range of 50 m and a horizon of 6 s.
        static UnitContactCourse.Craft Craft(
            long unit,
            string node,
            double x,
            double y = 0,
            double vx = 0,
            double vy = 0,
            bool isStatic = false,
            double size = 0,
            string region = "eu",
            bool heading = true,
            double age = 0
        )
        {
            bool moving = Math.Sqrt(vx * vx + vy * vy) >= 0.5;
            return new(
                new(
                    unit,
                    node,
                    [],
                    size > 0
                        ?
                        [
                            [0, 0, 0, size, size, size],
                        ]
                        : [],
                    !moving,
                    isStatic
                ),
                [x, y, 0, 10],
                moving && !heading ? null : [vx, vy, 0],
                moving,
                region,
                age
            );
        }
        static string Moves(params UnitContactCourse.Craft[] crafts) =>
            string.Join(
                " ",
                UnitContactCourse
                    .Pairs(crafts, 50, 6)
                    .Where(pair => pair.Split)
                    .Select(pair => $"{pair.Mover.Unit}>{pair.Keeper.Unit}")
            );

        // Head-on, each at half the closing speed: a pair once the gap is the closing speed times the horizon, at
        // least the contact range. 720 m/s is two ships at a top speed of 360 m/s.
        foreach (double closing in new[] { 5.0, 20, 100, 200, 600, 720 })
        {
            double at = Math.Max(50, closing * 6);
            string Gap(double gap) =>
                Moves(
                    Craft(1, "one", 0, vx: closing / 2),
                    Craft(2, "two", gap + 20, vx: -closing / 2)
                );
            Check(Gap(at - 1) == "2>1", $"head-on at {closing} m/s: a pair {at - 1} m apart");
            Check(Gap(at + 1) == "", $"head-on at {closing} m/s: no pair {at + 1} m apart");
        }
        Check(
            Moves(Craft(1, "one", 0), Craft(2, "two", 50)) == ""
                && Moves(Craft(1, "one", 0), Craft(2, "two", 80)) == "",
            "two units at rest are no pair, 30 m or 60 m apart"
        );
        Check(
            Moves(Craft(9, "one", 0, isStatic: true), Craft(2, "two", 300, vx: -90)) == "2>9",
            "the ship comes to the station"
        );
        Check(
            Moves(Craft(1, "one", 0), Craft(2, "two", 300, 130, vx: -100)) == "",
            "a ship that flies past 110 m away is no pair"
        );
        Check(
            Moves(Craft(1, "one", 0), Craft(2, "two", 300, 60, vx: -100)) == "2>1",
            "a ship that flies past 40 m away is a pair"
        );
        Check(
            Moves(Craft(1, "one", 0, vx: 105), Craft(2, "two", 72, vx: 100)) == ""
                && Moves(Craft(1, "one", 0, vx: 105), Craft(2, "two", 69, vx: 100)) == "2>1",
            "overtaking at 5 m/s: a pair at the contact range only"
        );
        Check(
            Moves(Craft(1, "one", 0), Craft(2, "two", 100, vx: 50)) == "",
            "a ship flying away 80 m apart is no pair"
        );
        Check(
            Moves(Craft(1, "one", 0), Craft(2, "two", 60, vx: 50)) == "2>1",
            "inside the contact range a moving ship is a pair whatever its heading"
        );
        Check(
            Moves(Craft(1, "one", 0), Craft(2, "two", 300, vx: -90, region: "us")) == "",
            "two regions: no pair"
        );
        Check(
            Moves(Craft(1, "one", 0), Craft(2, "two", 300, vx: -90, heading: false)) == ""
                && Moves(Craft(1, "one", 0), Craft(2, "two", 60, vx: -90, heading: false)) == "",
            "without a heading a moving ship is no pair, far or near"
        );
        Check(
            Moves(Craft(1, "one", 0, size: 10), Craft(2, "two", 300, vx: -90, size: 20)) == "1>2",
            "the smaller one comes to the bigger one"
        );
        Check(
            Moves(Craft(1, "one", 0), Craft(2, "one", 300, vx: -90)) == ""
                && UnitContactCourse
                    .Pairs([Craft(1, "one", 0), Craft(2, "one", 300, vx: -90)], 50, 6)
                    .Count == 1,
            "a pair on one node is a pair with nothing to move"
        );
        // A pilot can turn in: with 10 m/s2 a ship passing 110 m away is a pair 6 s before its closest approach
        // (50 m + 180 m), and no longer 2 s before it (50 m + 20 m). At 360 m/s one passing 150 m away is a pair
        // 5.6 s before its closest approach (50 m + 154 m), one passing 300 m away is none.
        string Passing(double x, double miss, double speed = 100) =>
            string.Join(
                " ",
                UnitContactCourse
                    .Pairs(
                        [Craft(1, "one", 0), Craft(2, "two", x, miss + 20, vx: -speed)],
                        50,
                        6,
                        steer: 10
                    )
                    .Select(pair => $"{pair.Mover.Unit}>{pair.Keeper.Unit}")
            );
        Check(
            Passing(590, 110) == "2>1" && Passing(200, 110) == "",
            "a ship passing within a pilot's reach is a pair at the horizon, and none once it is too late to turn in"
        );
        Check(
            Passing(2000, 150, 360) == "2>1" && Passing(2000, 300, 360) == "",
            "at 360 m/s a ship passing 150 m away is a pair, one passing 300 m away is none"
        );
        // The closing speed counts up to twice the world's top speed: at 100 m/s two units reported 500 m/s
        // head-on are a pair 1,200 m apart, no farther.
        string Capped(double gap) =>
            string.Join(
                " ",
                UnitContactCourse
                    .Pairs(
                        [Craft(1, "one", 0, vx: 250), Craft(2, "two", gap + 20, vx: -250)],
                        50,
                        6,
                        top: 200
                    )
                    .Select(pair => $"{pair.Mover.Unit}>{pair.Keeper.Unit}")
            );
        Check(
            Capped(1199) == "2>1" && Capped(1201) == "",
            "the closing speed counts up to twice the world's top speed"
        );
        // A takeover may take 2.5 s, and the places are as old as they say. A pair that touches sooner is late: at
        // 30 m/s 40 m apart (1.3 s), or 100 m apart (3.3 s) with a place 1.5 s old. Spheres that overlap and still
        // close in are late, and a ship flying away never is.
        bool Late(double x, double vx, double age = 0) =>
            UnitContactCourse
                .Pairs(
                    [Craft(1, "one", 0), Craft(2, "two", x, vx: vx, age: age)],
                    50,
                    6,
                    takeover: 2.5
                )
                .Single()
                .Late;
        Check(
            Late(60, -30) && !Late(120, -30) && Late(120, -30, age: 1.5),
            "a pair that touches before the takeover is over is late, counted from the older place"
        );
        Check(
            Late(15, -2) && !Late(15, 2) && !Late(60, 30),
            "overlapping spheres that close in are late, a ship flying away is not"
        );
        UnitRestPlacement.Pair course = UnitContactCourse
            .Pairs([Craft(1, "one", 0), Craft(2, "two", 300, vx: -90)], 50, 6, takeover: 2.5)
            .Single();
        Check(
            UnitRestPlacement.Decide(
                course,
                _ => false,
                new HashSet<string>(),
                new HashSet<string>()
            )
                is {
                    Move: DirectGateway.UnitMove.Grant,
                    Node: "one",
                    Why: "on a contact course with unit 1 on one (gap 280 m, closing 90 m/s, horizon 6 s, "
                        + "contact in 3.1 s, takeover within 2.5 s)"
                },
            "the grant names both units, the gap, the closing speed, the horizon and the time to contact"
        );
        Check(
            UnitRestPlacement
                .Decide(course, unit => unit == 2, new HashSet<string>(), new HashSet<string>())
                .Move == DirectGateway.UnitMove.None,
            "a unit with a grant, unload or probe under way waits"
        );
        Check(
            UnitContactCourse.Heading(null, [0, 0, 0]) == null
                && UnitContactCourse.Heading(([0, 0, 0], null), [3, 4, 0]) is [0.6, 0.8, 0]
                && UnitContactCourse.Heading(([3, 4, 0], [0.6, 0.8, 0]), [3, 4, 0])
                    is [0.6, 0.8, 0],
            "the heading comes from two places, and a place read twice keeps it"
        );

        // Through placement. Five stations of "one", 10 km apart, each with a ship of "two" flying at it at 90 m/s.
        using var bed = new UnitBed();
        GatewayRegistry registry = bed.Registry;
        bed.Pass(TimeSpan.FromSeconds(10));
        registry.SetHandoverConfig(
            new Dictionary<string, string?>
            {
                ["unit.placement"] = "true",
                ["unit.contactSeconds"] = "0",
            }
        );
        const long station = 9941,
            ship = 9942,
            pad = 9943,
            fastStation = 9951,
            fastShip = 9952,
            pinnedStation = 9961,
            pinnedShip = 9962,
            busyStation = 9971,
            lateShip = 9972,
            heldStation = 9981,
            freeShip = 9982,
            rushStation = 9991,
            rushShip = 9992,
            crewStation = 9993,
            crewShip = 9994;
        const ulong host = 9941,
            guest = 9942,
            keeper = 9993,
            pilot = 9994;
        UnitPlace Station(double x) => new(x, 0, 0, 50, false, AtRest: true, Static: true);
        var places = new Dictionary<long, (string Node, UnitPlace Place)>
        {
            [station] = ("one", Station(0)),
            // A landing pad of "two" beside the station.
            [pad] = ("two", new UnitPlace(170, 0, 0, 10, false, AtRest: true, Static: true)),
            [fastStation] = ("one", Station(10000)),
            [pinnedStation] = ("one", Station(20000)),
            [busyStation] = ("one", Station(30000)),
            [heldStation] = ("one", Station(40000)),
            [lateShip] = ("two", new UnitPlace(30700, 0, 0, 10, true, AtRest: true)),
        };
        void Fly(double x, double speed = 90)
        {
            places[ship] = (places.GetValueOrDefault(ship).Node ?? "two", Ship(x, speed));
            places[fastShip] = ("two", Ship(10000 + x, speed) with { Fast = true });
            places[pinnedShip] = ("two", Ship(20000 + x, speed));
            places[freeShip] = ("two", Ship(40000 + x, speed));
        }
        static UnitPlace Ship(double x, double speed) =>
            new(x, 0, 0, 10, true, Speed: speed, AtRest: speed < 0.5);
        Fly(700);
        foreach ((long unit, (string node, _)) in places)
            registry.CreateUnit(unit, node);
        // A player on the station and one beside the place the ship parks at later, each on a node of its own.
        (ulong Client, string Node, double X, long Carrier)[] bodies =
        [
            (host, "one", 0, 0),
            (guest, "two", 400, 0),
        ];
        void Report()
        {
            foreach ((long unit, (string node, UnitPlace place)) in places)
                if (registry.UnitOwner(unit) is { Offline: false, Epoch: var epoch })
                    bed.Beat(node, new UnitReport(unit, UnitReport.Sim, epoch, Place: place));
            bed.Pass(TimeSpan.FromSeconds(1));
            foreach (var onNode in bodies.GroupBy(body => body.Node))
                registry.ReportCharacters(
                    onNode.Key,
                    bed.Nodes[onNode.Key].Epoch,
                    [
                        .. onNode.Select(body => new CharacterUnitReport(
                            body.Client,
                            (long)body.Client,
                            (long)body.Client + 50000,
                            body.Carrier,
                            true,
                            false,
                            false,
                            bed.NowMs,
                            body.X,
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
        gateway.PinUnit(pinnedShip, "two");
        gateway.PinUnit(heldStation, "one");
        Type served = typeof(DirectGateway).GetNestedType("ServedNode", BindingFlags.NonPublic)!;
        Type pairType = typeof(ValueTuple<,>).MakeGenericType(served, typeof(PartitionReport));
        string[] nodes = ["one", "two"];
        Array Reports(double loadOfOne)
        {
            Array reports = Array.CreateInstance(pairType, nodes.Length);
            for (int i = 0; i < nodes.Length; i++)
                reports.SetValue(
                    Activator.CreateInstance(
                        pairType,
                        Activator.CreateInstance(
                            served,
                            nodes[i],
                            bed.Nodes[nodes[i]].Epoch,
                            "",
                            null
                        ),
                        new PartitionReport(3000, 1000, 0, UnitsLoadUs: i == 0 ? loadOfOne : 0)
                    ),
                    i
                );
            return reports;
        }
        Array reports = Reports(0);
        MethodInfo placeUnits = typeof(DirectGateway).GetMethod("PlaceUnits", flags)!;
        var unitAsked =
            (Dictionary<long, DateTime>)
                typeof(DirectGateway).GetField("_unitAsked", flags)!.GetValue(gateway)!;
        var log = new StringWriter();
        void Pass()
        {
            Report();
            unitAsked.Clear(); // the passes of this test are seconds apart on the bed's clock only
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
        bool Granted(long unit, string text = "") =>
            log.ToString()
                .Split('\n')
                .Any(line => line.Contains($"unit {unit} granted to ") && line.Contains(text));

        Pass();
        Fly(610);
        Pass();
        Fly(520);
        Pass();
        Check(
            !log.ToString().Contains("granted"),
            "with unit.contactSeconds 0 no unit moves:\n" + log
        );

        registry.SetHandoverConfig(
            new Dictionary<string, string?> { ["unit.contactSeconds"] = null }
        );
        Fly(500);
        Pass();
        Check(
            !log.ToString().Contains("granted"),
            "a ship seen for the first time has no heading and waits a pass:\n" + log
        );
        Fly(410);
        Pass();
        long grant = registry.UnitOwner(ship)!.Grant?.Epoch ?? 0;
        Check(
            registry.UnitOwner(ship)!.Grant?.Target.Node == "one"
                && log.ToString()
                    .Contains(
                        $"unit {ship} granted to one at {grant}: on a contact course with unit {station} on one "
                            + "(gap 350 m, closing 90 m/s, horizon 7 s, contact in 3.9 s, takeover within 3."
                    ),
            "the ship flying at the station is granted to the station's node 350 m out:\n" + log
        );
        Check(!Granted(station) && !Granted(pad), "the station and the pad stay:\n" + log);
        Check(!Granted(fastShip) && !Granted(fastStation), "a fast ship is left alone:\n" + log);
        Check(
            !Granted(pinnedShip) && !Granted(pinnedStation),
            "a pinned ship stays, and the station does not come to it:\n" + log
        );
        Check(
            !Granted(freeShip) && !Granted(heldStation),
            "no ship comes to a station an administrator pinned:\n" + log
        );

        // The flip, then the ship creeps between the station and the pad of "two", inside the contact range of both.
        bed.Beat("one", new UnitReport(ship, UnitReport.Sim, grant));
        Check(
            registry.UnitOwner(ship) is { Owner.Node: "one", Grant: null },
            "the ship runs on the station's node"
        );
        places[ship] = ("one", Ship(107, 2));
        Pass();
        Fly(105, 2);
        Pass();
        Check(
            !Granted(ship, "two"),
            "between the station and a pad of another node the ship stays with the station:\n" + log
        );

        // Parked 340 m out, beside the player of "two": the nearest-player rule wants it back there.
        Fly(400, 0);
        Pass();
        Pass();
        Check(
            !Granted(ship, "two"),
            "no rule takes the ship away in the quiet time after the course:\n" + log
        );
        registry.SetHandoverConfig(
            new Dictionary<string, string?> { ["unit.contactQuietSeconds"] = "0.001" }
        );
        Thread.Sleep(20);
        Pass();
        Check(
            Granted(ship, "to two") && !Granted(ship, $"contact course with unit {pad}"),
            "after the quiet time the ship follows its player again:\n" + log
        );

        // A node over its load budget still takes a unit on a contact course, and the log says so.
        reports = Reports(700000);
        places[lateShip] = ("two", Ship(30520, 90));
        Pass();
        Check(
            Granted(lateShip, $"on a contact course with unit {busyStation} on one (gap 460 m, ")
                && Granted(lateShip, "one is over its load budget"),
            "a ship is granted to an overloaded node on a contact course:\n" + log
        );

        // SE-3029: a takeover that ends with the units inside each other tears both apart. Two ships of "two" come
        // at two stations of "one" at 30 m/s and are first judged 40 m out, 1.3 s before they touch. The nearest
        // player's rule wants the first ship on "one" (a player stands on its station) and the players' meeting
        // the second one (both are manned): no rule orders either until the ships have passed.
        reports = Reports(0);
        places[rushStation] = ("one", Station(60000));
        places[rushShip] = ("two", Ship(60250, 30));
        places[crewStation] = ("one", Station(70000));
        places[crewShip] = ("two", Ship(70250, 30));
        foreach (long unit in new[] { rushStation, rushShip, crewStation, crewShip })
            registry.CreateUnit(unit, places[unit].Node);
        void Rush(double x, double hostAt)
        {
            places[rushShip] = ("two", Ship(60000 + x, 30));
            places[crewShip] = ("two", Ship(70000 + x, 30));
            bodies =
            [
                (host, "one", hostAt, 0),
                (guest, "two", 400, 0),
                (keeper, "one", 70000, crewStation),
                (pilot, "two", 70000 + x, crewShip),
            ];
        }
        Rush(250, 0);
        Pass();
        Rush(100, 60000);
        Pass();
        Check(
            !Granted(rushShip)
                && !Granted(rushStation)
                && !Granted(crewShip)
                && !Granted(crewStation),
            "no rule orders a unit onto the node of one it touches before the takeover is over:\n"
                + log
        );
        Check(
            log.ToString()
                .Contains(
                    $"unit {rushShip} not granted to one: on a contact course with unit {rushStation} "
                        + "(gap 40 m, closing 30 m/s), contact in 1.3 s is sooner than a takeover within 3."
                ),
            "the log names the pair that waits, its time to contact and the takeover's:\n" + log
        );
        Rush(-100, 60000);
        Pass();
        Check(
            Granted(rushShip, "to one") && Granted(crewShip, "to one"),
            "once the ships have passed they come to the stations' node:\n" + log
        );
    }
}
