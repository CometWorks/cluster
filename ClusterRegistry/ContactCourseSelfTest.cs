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
            double age = 0,
            double radius = 10,
            double box = 0
        )
        {
            double speed = Math.Sqrt(vx * vx + vy * vy);
            bool moving = speed >= 0.5;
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
                        : box > 0
                            ?
                            [
                                [x - box, y - box, -box, x + box, y + box, box],
                            ]
                        : [],
                    !moving,
                    isStatic
                ),
                [x, y, 0, radius],
                moving && !heading ? null : [vx, vy, 0],
                moving,
                region,
                age,
                speed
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

        // SE-3055: a player's ship at unit.passMps (30) or more is a pair while it can turn in: within 50 m + 5 m/s2 * 36 s2
        // = 230 m, and within what it flies in 6 s. The base is static and keeps its node.
        static string Near(
            double gap,
            double speed,
            bool manned = true,
            double pass = 30,
            double other = 0
        ) =>
            string.Join(
                " ",
                UnitContactCourse
                    .Pairs(
                        [
                            Craft(1, "one", 0, vy: other, isStatic: other == 0),
                            Craft(2, "two", gap + 20, vy: speed) with
                            {
                                Manned = manned,
                            },
                        ],
                        50,
                        6,
                        steer: 10,
                        takeover: 2.5,
                        wait: 15,
                        pass: pass
                    )
                    .Select(pair =>
                        $"{pair.Mover.Unit}>{pair.Keeper.Unit}{(pair.Course is { Late: true } ? " late" : "")}"
                    )
            );
        Check(
            Near(200, 60) == "2>1",
            "a fast ship beside a base goes to its node: " + Near(200, 60)
        );
        Check(Near(200, 60, pass: 0) == "", "not without the limit, where the base comes to it");
        Check(Near(240, 60) == "", "not from farther than it can turn in");
        Check(Near(200, 31) == "", "nor from farther than it flies in that time");
        Check(Near(200, 29) == "", "a slow ship gets the base by the nearest-player rule");
        Check(
            Near(200, 60, manned: false) == "",
            "a ship without a player pulls nothing and goes nowhere"
        );
        Check(Near(200, 60, other: 60) == "", "two fast units side by side stay as they are");

        // The same for a parked ship, however much bigger the player's ship is, also when it flies straight at it.
        static string Parked(
            double pass = 30,
            bool manned = true,
            bool held = false,
            double speed = -80,
            double parked = 0,
            string region = "eu",
            bool home = false
        ) =>
            string.Join(
                " ",
                UnitContactCourse
                    .Pairs(
                        [
                            Craft(1, "one", 0, vx: parked, size: 5),
                            Craft(2, "two", 300, vx: speed, size: 50, region: region) with
                            {
                                Manned = manned,
                                Held = held,
                                StaysHome = home,
                                Players = manned ? 1 : 0,
                            },
                        ],
                        50,
                        6,
                        regionSeconds: 10,
                        pass: pass
                    )
                    .Select(pair => $"{pair.Mover.Unit}>{pair.Keeper.Unit}")
            );
        Check(Parked() == "2>1", "a fast ship comes to a smaller parked one: " + Parked());
        Check(Parked(region: "us") == "2>1", "from another region too, with its player aboard");
        Check(Parked(pass: 0) == "1>2", "not without the limit, where the smaller one comes");
        Check(Parked(manned: false) == "1>2", "nor without a player aboard");
        Check(Parked(held: true) == "1>2", "nor when it is held on its node");
        Check(Parked(region: "us", home: true) == "1>2", "nor when it stays home in its region");
        Check(
            Parked(parked: 40) == "1>2",
            "two fast ships go by their size, whoever is aboard them"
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
            Moves(Craft(1, "one", 0), Craft(2, "two", 300, vx: -90, heading: false)) == "2>1"
                && Moves(Craft(1, "one", 0), Craft(2, "two", 300, vx: 90, heading: false)) == "2>1"
                && Moves(Craft(1, "one", 0), Craft(2, "two", 600, vx: -90, heading: false)) == "",
            "without a heading a moving ship counts as flying straight at the other unit at its speed"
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
        // 30 m/s 40 m apart (1.3 s), or 100 m apart (3.3 s) with a place 1.5 s old. Under 15 m/s nothing is late,
        // and a ship flying away never is.
        bool Late(params UnitContactCourse.Craft[] crafts) =>
            UnitContactCourse.Pairs(crafts, 50, 6, takeover: 2.5, wait: 15).Single().Course
                is { Late: true };
        bool LateAt(double x, double vx, double age = 0) =>
            Late(Craft(1, "one", 0), Craft(2, "two", x, vx: vx, age: age));
        Check(
            LateAt(60, -30) && !LateAt(120, -30) && LateAt(120, -30, age: 1.5),
            "a pair that touches before the takeover is over is late, counted from the older place"
        );
        Check(
            LateAt(50, -16) && !LateAt(50, -14) && !LateAt(60, 30),
            "a pair closing in under 15 m/s is not late, nor is a ship flying away"
        );
        // Spheres that overlap say nothing about what is inside them: the boxes do. A station 600 m across with
        // a box of 60 m, and a ship with a box of 12 m, 40 m from the station's box.
        UnitContactCourse.Craft Hub(double box = 30) => Craft(1, "one", 0, radius: 300, box: box);
        UnitContactCourse.Craft Lander(
            double x,
            double y = 0,
            double vx = 0,
            bool heading = true
        ) => Craft(2, "two", x, y, vx: vx, box: 6, heading: heading);
        Check(
            Late(Hub(), Lander(76, vx: -30)) && Late(Hub(), Lander(76, vx: -30, heading: false)),
            "inside the station's sphere a ship 40 m from its box at 30 m/s is late, with or without a heading"
        );
        Check(
            !Late(Hub(), Lander(76, vx: -2))
                && !Late(Hub(), Lander(136, vx: -2, heading: false))
                && Moves(Hub(), Lander(136, vx: -2, heading: false)) == "2>1",
            "a ship creeping at 2 m/s toward a pad 100 m away inside the station's sphere is a pair and not late"
        );
        Check(
            !Late(Hub(), Lander(30, vx: -30)),
            "boxes that overlap already are not late: only the node knows whether blocks touch"
        );
        Check(
            !Late(Hub(), Lander(76, 100, vx: -30)),
            "a ship that flies past the station's box inside its sphere is not late"
        );
        Check(!Late(Hub(0), Lander(76, vx: -30)), "without boxes overlapping spheres are not late");
        Check(
            UnitContactCourse.BoxContact([0, 0, 0, 10, 10, 10], [50, 2, 2, 60, 8, 8], -20, 0, 0)
                == 2
                && UnitContactCourse.BoxContact([0, 0, 0, 10, 10, 10], [5, 5, 5, 6, 6, 6], 3, 0, 0)
                    == 0
                && double.IsPositiveInfinity(
                    UnitContactCourse.BoxContact(
                        [0, 0, 0, 10, 10, 10],
                        [50, 20, 2, 60, 28, 8],
                        -20,
                        0,
                        0
                    )
                )
                && double.IsPositiveInfinity(
                    UnitContactCourse.BoxContact(
                        [0, 0, 0, 10, 10, 10],
                        [50, 2, 2, 60, 8, 8],
                        20,
                        0,
                        0
                    )
                ),
            "two boxes touch after their gap over their speed, at once when they overlap, never when they miss or part"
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
            crewShip = 9994,
            creepStation = 9995,
            creepShip = 9996,
            restStation = 9997,
            restShip = 9998,
            jumpStation = 9931,
            jumpShip = 9932;
        const ulong host = 9941,
            guest = 9942,
            keeper = 9993,
            pilot = 9994,
            dweller = 9997,
            sleeper = 9998;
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
            [jumpStation] = ("one", Station(50000)),
            [lateShip] = ("two", new UnitPlace(30700, 0, 0, 10, true, AtRest: true)),
        };
        void Fly(double x, double speed = 90)
        {
            places[ship] = (places.GetValueOrDefault(ship).Node ?? "two", Ship(x, speed));
            places[fastShip] = ("two", Ship(10000 + x, speed) with { Fast = true });
            places[pinnedShip] = ("two", Ship(20000 + x, speed));
            places[freeShip] = ("two", Ship(40000 + x, speed));
            // One teleport reads as hundreds or thousands of m/s for a sample: 5.7 s from the station at that speed.
            places[jumpShip] = ("two", Ship(53000 + x, 600));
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
        // The rule saw no ship while it was off, so none has a heading: each counts as flying straight at its station.
        Fly(500);
        Pass();
        long grant = registry.UnitOwner(ship)!.Grant?.Epoch ?? 0;
        Check(
            registry.UnitOwner(ship)!.Grant?.Target.Node == "one"
                && log.ToString()
                    .Contains(
                        $"unit {ship} granted to one at {grant}: on a contact course with unit {station} on one "
                            + "(gap 440 m, closing 90 m/s, horizon 7 s, contact in 4.9 s, takeover within 3."
                    ),
            "the ship flying at the station is granted to the station's node 440 m out:\n" + log
        );
        Check(!Granted(station) && !Granted(pad), "the station and the pad stay:\n" + log);
        Check(!Granted(fastShip) && !Granted(fastStation), "a fast ship is left alone:\n" + log);
        Check(
            !Granted(jumpShip) && !Granted(jumpStation),
            "a ship whose speed reads 600 m/s, a teleport's sample, is left alone:\n" + log
        );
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
        // at two stations of "one" at 30 m/s and are first judged 40 m from the stations' boxes, 1.3 s before they
        // touch. The nearest player's rule wants the first ship on "one" (a player stands on its station) and the
        // players' meeting the second one (both are manned): no rule orders either until the ships have passed.
        reports = Reports(0);
        static double[] Cube(double x, double half) =>
            [x - half, -half, -half, x + half, half, half];
        UnitPlace Base(double x) => Station(x) with { Box = Cube(x, 30) };
        static UnitPlace Lighter(double x, double speed) =>
            Ship(x, speed) with
            {
                Box = Cube(x, 6),
            };
        places[rushStation] = ("one", Base(60000));
        places[rushShip] = ("two", Lighter(60400, 0));
        places[crewStation] = ("one", Base(70000));
        places[crewShip] = ("two", Lighter(70400, 0));
        // A station 600 m across with a box 100 m wide. A ship of "two" seen for the first time creeps at 2 m/s
        // toward a pad inside the station's sphere, 5 m from the station's box: it joins at once, though it touches
        // before the takeover is over. And a manned ship parked inside the sphere of a manned station still joins
        // by the players' meeting.
        UnitPlace Wide(double x) =>
            new(x, 0, 0, 300, true, AtRest: true, Static: true) { Box = Cube(x, 50) };
        places[creepStation] = ("one", Wide(80000));
        places[restStation] = ("one", Wide(90000));
        foreach (
            long unit in new[]
            {
                rushStation,
                rushShip,
                crewStation,
                crewShip,
                creepStation,
                restStation,
            }
        )
            registry.CreateUnit(unit, places[unit].Node);
        void Rush(double x, double hostAt)
        {
            places[rushShip] = ("two", Lighter(60000 + x, 30));
            places[crewShip] = ("two", Lighter(70000 + x, 30));
            bodies =
            [
                (host, "one", hostAt, 0),
                (guest, "two", 400, 0),
                (keeper, "one", 70000, crewStation),
                (pilot, "two", 70000 + x, crewShip),
                (dweller, "one", 90000, restStation),
                .. registry.UnitOwner(restShip) != null
                    ? new[] { (sleeper, "two", 90200.0, restShip) }
                    : [],
            ];
        }
        Rush(400, 0);
        Pass();
        Check(
            !Granted(rushShip) && !Granted(crewShip),
            "400 m out at 30 m/s the ships are beyond the horizon:\n" + log
        );
        places[creepShip] = ("two", Lighter(80061, 2));
        places[restShip] = ("two", Lighter(90200, 0));
        registry.CreateUnit(creepShip, "two");
        registry.CreateUnit(restShip, "two");
        Rush(76, 60000);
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
                        + "(gap 16 m, closing 30 m/s), contact in 1.3 s is sooner than a takeover within 3."
                ),
            "the log names the pair that waits, its time to contact and the takeover's:\n" + log
        );
        Check(
            Granted(
                creepShip,
                $"on a contact course with unit {creepStation} on one (gap 0 m, closing 2 m/s, "
            )
                && Granted(creepShip, "contact in 2.5 s")
                && Granted(creepShip, "slow enough to bump"),
            "a ship creeping toward a pad inside a station's sphere joins in its first pass:\n"
                + log
        );
        Check(
            Granted(restShip, $"its player meets the player aboard unit {restStation} on one"),
            "the players' meeting still joins units at rest inside overlapping spheres:\n" + log
        );
        Rush(-100, 60000);
        Pass();
        Check(
            Granted(rushShip, "to one") && Granted(crewShip, "to one"),
            "once the ships have passed they come to the stations' node:\n" + log
        );
    }
}
