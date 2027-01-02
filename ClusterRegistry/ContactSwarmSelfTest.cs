using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace ClusterRegistry;

/// <summary>
/// SE-3476: a swarm of equal drones spread over the nodes of two regions. Every few seconds a drone meets another one, and
/// that one is on another node. The swarm comes onto one node and stays there
/// (<c>DirectGateway.ContactPairs</c>).
/// </summary>
internal static partial class SelfTest
{
    private sealed class SwarmBed : IDisposable
    {
        public const double DroneLoad = 10000;
        private readonly UnitBed m_bed = new();
        private readonly Random m_random;
        private readonly DirectGateway m_gateway;
        private readonly string[] m_nodes = ["one", "two", "three"];
        private readonly Dictionary<long, (double[] At, double[] Goal, double Speed)> m_drones = [];
        private readonly Dictionary<long, int> m_flips = [];
        private DateTime m_clock = DateTime.UtcNow;

        /// <summary>What a node simulates besides the units of the test, us/s.</summary>
        public Dictionary<string, double> BaseLoad { get; } = [];
        public Dictionary<long, UnitPlace> Others { get; } = [];
        private readonly Dictionary<ulong, long> m_players = [];

        /// <summary>A player on foot: node and place.</summary>
        public (string Node, double[] At)? Walker { get; set; }
        public double[] Center { get; set; } = [0, 0, 0];
        public double Reach { get; set; } = 400;

        /// <summary>The units that moved, each with the second and the target.</summary>
        public List<(long Unit, int Second, string From, string To)> Moves { get; } = [];
        public int Second { get; private set; }
        public string Log { get; private set; } = "";

        private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Instance;

        public SwarmBed(Dictionary<string, string?>? config = null, int seed = 3476)
        {
            m_random = new Random(seed);
            m_bed.Pass(TimeSpan.FromSeconds(10));
            m_bed.Registry.SetHandoverConfig(
                new Dictionary<string, string?>(config ?? [])
                {
                    ["unit.placement"] = "true",
                    ["unit.idleSeconds"] = "100000", // no player is near: only the contact rule moves anything
                }
            );
            m_gateway = new DirectGateway(
                new GatewayOptions(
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
                )
            );
            typeof(DirectGateway).GetField("_registry", Flags)!.SetValue(m_gateway, m_bed.Registry);
            m_gateway.TestNodeRegions = new()
            {
                ["one"] = GatewayOptions.HomeRegion,
                ["two"] = "eu",
                ["three"] = "eu",
            };
        }

        public DirectGateway Gateway => m_gateway;

        public string NodeOf(long unit) => m_bed.Registry.UnitOwner(unit)!.Owner.Node;

        public IEnumerable<long> Drones => m_drones.Keys;

        /// <summary>A drone that flies from one random place within <see cref="Reach"/> of the center to the next.</summary>
        public void AddDrone(long unit, string node)
        {
            m_drones[unit] = (Spot(), Spot(), 20 + 30 * m_random.NextDouble());
            m_bed.Registry.CreateUnit(unit, node);
        }

        public void Add(long unit, string node, UnitPlace place)
        {
            Others[unit] = place;
            m_bed.Registry.CreateUnit(unit, node);
        }

        /// <summary>A connected player aboard <paramref name="unit"/>.</summary>
        public void Board(ulong client, long unit)
        {
            m_players[client] = unit;
            Type type = typeof(DirectGateway).GetNestedType("ClientSession", Flags)!;
            object session = Activator.CreateInstance(
                type,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                [client, new IPEndPoint(IPAddress.Loopback, 1), null],
                null
            )!;
            type.GetField("Client")!
                .SetValue(
                    session,
                    RuntimeHelpers.GetUninitializedObject(typeof(DirectClientChannel))
                );
            type.GetField("WorldReady")!.SetValue(session, true);
            object clients = typeof(DirectGateway)
                .GetField("_clients", Flags)!
                .GetValue(m_gateway)!;
            clients.GetType().GetMethod("TryAdd")!.Invoke(clients, [client, session]);
        }

        private double[] Spot()
        {
            double[] spot;
            do spot =
            [
                .. Enumerable.Range(0, 3).Select(_ => Reach * (2 * m_random.NextDouble() - 1)),
            ];
            while (Math.Sqrt(spot.Sum(x => x * x)) > Reach);
            return [spot[0] + Center[0], spot[1] + Center[1], spot[2] + Center[2]];
        }

        private UnitPlace Fly(long unit)
        {
            (double[] at, double[] goal, double speed) = m_drones[unit];
            double[] way = [goal[0] - at[0], goal[1] - at[1], goal[2] - at[2]];
            double left = Math.Sqrt(way.Sum(x => x * x));
            if (left < speed)
                goal = Spot();
            else
                at = [.. at.Zip(way, (x, w) => x + w / left * speed)];
            m_drones[unit] = (at, goal, speed);
            // The box of a drone 20 m long and 6 m wide, along the world's axes: it changes as the drone turns.
            double[] half = [.. way.Select(w => 3 + 7 * Math.Abs(w) / Math.Max(left, 1))];
            return new UnitPlace(at[0], at[1], at[2], 11, false, Speed: speed, LoadUs: DroneLoad)
            {
                Box =
                [
                    at[0] - half[0],
                    at[1] - half[1],
                    at[2] - half[2],
                    at[0] + half[0],
                    at[1] + half[1],
                    at[2] + half[2],
                ],
            };
        }

        /// <summary>One second passes: the units fly, their nodes report them, grants two seconds old are taken over,
        /// placement runs.</summary>
        public void Run(int seconds)
        {
            GatewayRegistry registry = m_bed.Registry;
            for (int second = 0; second < seconds; second++, Second++)
            {
                var places = m_drones
                    .Keys.ToArray()
                    .ToDictionary(unit => unit, Fly)
                    .Concat(Others)
                    .ToDictionary(x => x.Key, x => x.Value);
                foreach ((long unit, UnitPlace place) in places)
                {
                    UnitRow row = registry.UnitOwner(unit)!;
                    (string node, long epoch) = (row.Owner.Node, row.Epoch);
                    if (row.Grant is { } grant && ++m_flips[unit] >= 2)
                    {
                        Moves.Add((unit, Second, node, grant.Target.Node));
                        (node, epoch) = (grant.Target.Node, grant.Epoch);
                    }
                    else if (row.Grant == null)
                        m_flips[unit] = 0;
                    m_bed.Beat(node, new UnitReport(unit, UnitReport.Sim, epoch, Place: place));
                }
                m_bed.Pass(TimeSpan.FromSeconds(1));
                foreach (var aboard in m_players.GroupBy(x => NodeOf(x.Value)))
                    registry.ReportCharacters(
                        aboard.Key,
                        m_bed.Nodes[aboard.Key].Epoch,
                        [
                            .. aboard.Select(x => new CharacterUnitReport(
                                x.Key,
                                (long)x.Key,
                                (long)x.Key + 50000,
                                x.Value,
                                true,
                                false,
                                false,
                                m_bed.NowMs,
                                places[x.Value].X,
                                places[x.Value].Y,
                                places[x.Value].Z,
                                places[x.Value].Speed,
                                false
                            )),
                        ]
                    );
                if (Walker is var (ground, feet))
                    registry.ReportCharacters(
                        ground,
                        m_bed.Nodes[ground].Epoch,
                        [
                            new CharacterUnitReport(
                                501,
                                501,
                                50501,
                                0,
                                true,
                                false,
                                false,
                                m_bed.NowMs,
                                feet[0],
                                feet[1],
                                feet[2],
                                0,
                                false
                            ),
                        ]
                    );
                m_gateway.TestPlacementNow = m_clock += TimeSpan.FromSeconds(1);
                var log = new StringWriter();
                Console.SetOut(log);
                try
                {
                    typeof(DirectGateway)
                        .GetMethod("PlaceUnits", Flags)!
                        .Invoke(m_gateway, [Reports(places)]);
                }
                finally
                {
                    Console.SetOut(TextWriter.Null);
                }
                Log += log;
            }
        }

        private Array Reports(Dictionary<long, UnitPlace> places)
        {
            Type served = typeof(DirectGateway).GetNestedType(
                "ServedNode",
                BindingFlags.NonPublic
            )!;
            Type pair = typeof(ValueTuple<,>).MakeGenericType(served, typeof(PartitionReport));
            Array reports = Array.CreateInstance(pair, m_nodes.Length);
            for (int i = 0; i < m_nodes.Length; i++)
            {
                string node = m_nodes[i];
                double load =
                    BaseLoad.GetValueOrDefault(node)
                    + places.Where(x => NodeOf(x.Key) == node).Sum(x => x.Value.LoadUs);
                object servedNode = Activator.CreateInstance(
                    served,
                    node,
                    m_bed.Nodes[node].Epoch,
                    "",
                    null
                )!;
                reports.SetValue(
                    Activator.CreateInstance(
                        pair,
                        servedNode,
                        new PartitionReport(3000, 1000, 0, UnitsLoadUs: load)
                    ),
                    i
                );
            }
            return reports;
        }

        public string Summary() =>
            $"{Moves.Count} moves in {Second} s, last at {Moves.Select(x => x.Second).DefaultIfEmpty(-1).Max()} s, "
            + $"most by one unit {Moves.GroupBy(x => x.Unit).Select(x => x.Count()).DefaultIfEmpty(0).Max()}, "
            + $"{Moves.Count(x => x.From == "one" != (x.To == "one"))} to the other region; "
            + string.Join(
                ", ",
                m_drones.Keys.GroupBy(NodeOf).Select(x => $"{x.Count()} on {x.Key}")
            );

        public void Dispose()
        {
            m_gateway.Dispose();
            m_bed.Dispose();
        }
    }

    /// <summary>SE-3055: a player's ship at 80 m/s passes a base whose slower units are linked with it. The ship goes to
    /// their node, and none of them goes along to the player's.</summary>
    private static void TestContactSwarmPassing()
    {
        const long player = 9700,
            working = 9800,
            parked = 9850,
            station = 9860;
        static UnitPlace At(double x, double y, double speed, double half, bool rest = false) =>
            new(x, y, 0, 1.5 * half, false, AtRest: rest, Speed: speed, LoadUs: 10000)
            {
                Box = [x - half, y - half, -half, x + half, y + half, half],
                GridBoxes = rest
                    ?
                    [
                        [x - half, y - half, -half, x + half, y + half, half],
                    ]
                    : null,
            };
        void Case(
            string what,
            string from,
            int escorts = 0,
            int drones = 0,
            bool ship = false,
            bool stands = false,
            double baseLoad = 0,
            int strays = 0
        )
        {
            using var bed = new SwarmBed(new() { ["unit.passMps"] = "30" });
            bed.BaseLoad["two"] = baseLoad;
            for (int i = 0; i <= escorts; i++)
                bed.Add(player + i, from, At(-2400, 0, 80, 1));
            for (int i = 0; i < drones; i++)
                bed.Add(working + i, i < strays ? from : "two", At(0, 150, 10, 4));
            if (ship)
                bed.Add(parked, "two", At(0, 150, 0, 4, rest: true));
            if (stands)
                bed.Add(station, "two", At(0, 250, 0, 30, rest: true) with { Static = true });
            bed.Board(77, player);
            for (int second = 0; second < 90; second++)
            {
                double x = -2400 + 80 * second;
                bed.Others[player] = At(x, 0, 80, 10);
                for (int i = 1; i <= escorts; i++)
                    bed.Others[player + i] = At(x - 40 * i, 40, 80, 5);
                for (int i = 0; i < drones; i++)
                {
                    (double sin, double cos) = Math.SinCos(2 * i + 0.2 * second);
                    double at = i < strays ? -600 : 40 * i;
                    bed.Others[working + i] = At(at + 50 * cos, 150 + 50 * sin, 10, 4);
                }
                bed.Run(1);
            }
            if (
                bed.Moves.Any(x => x.Unit >= working && x.To != "two")
                || bed.Moves.All(x => x.Unit != player)
            )
                throw new InvalidOperationException(
                    $"contact-swarm-passing: {what}: "
                        + string.Join(
                            ", ",
                            bed.Moves.Select(x => $"{x.Unit} to {x.To} at {x.Second} s")
                        )
                );
        }
        Case("drones at work, player of the other region", "one", drones: 6);
        Case(
            "first a drone on the player's node, then two on the other, with two escorts",
            "one",
            escorts: 2,
            drones: 3,
            strays: 1
        );
        Case("drones at work on a node near its budget", "three", drones: 6, baseLoad: 560000);
        Case("a drone and two escorts", "three", escorts: 2, drones: 1);
        Case("a small parked ship and two escorts", "three", escorts: 2, ship: true);
        Case("the same from the other region", "one", escorts: 2, ship: true);
        Case("all of it with a station", "one", escorts: 2, drones: 3, ship: true, stands: true);

        // A player of each region fights in one swarm, and one of them is fast while the other is slow, in turn.
        using var fight = new SwarmBed(new() { ["unit.passMps"] = "30" });
        for (int i = 0; i < 12; i++)
            fight.AddDrone(9900 + i, i % 2 == 0 ? "one" : "two");
        double[] turned = [0, 3];
        for (int i = 0; i < 2; i++)
        {
            fight.Add(player + i, i == 0 ? "one" : "two", At(0, 0, 0, 10));
            fight.Board(77 + (ulong)i, player + i);
        }
        for (int second = 0; second < 300; second++)
        {
            for (int i = 0; i < 2; i++)
            {
                double speed = second / 20 % 2 == i ? 45 : 15;
                turned[i] += speed / 150;
                (double sin, double cos) = Math.SinCos(turned[i]);
                fight.Others[player + i] = At(150 * cos, 150 * sin, speed, 10);
            }
            fight.Run(1);
        }
        if (fight.Moves.Any(x => x.Second > 60))
            throw new InvalidOperationException(
                "contact-swarm-passing: two players who speed up in turn: " + fight.Summary()
            );
    }

    private static void TestContactSwarm()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("contact-swarm: " + what);
        }

        static SwarmBed Bed(Func<int, string> nodeOf, Dictionary<string, string?>? config = null)
        {
            var bed = new SwarmBed(config);
            for (int i = 0; i < 24; i++)
                bed.AddDrone(9900 + i, nodeOf(i));
            return bed;
        }
        static string Mixed(int i) =>
            i % 2 == 0 ? "one"
            : i % 4 == 1 ? "two"
            : "three";
        static UnitPlace Station(double x) =>
            new(x, 0, 0, 50, false, AtRest: true, Static: true, LoadUs: 30000)
            {
                Box = [x - 30, -30, -30, x + 30, 30, 30],
            };
        // All on that node within a minute, nobody twice, and then quiet.
        static bool Settles(SwarmBed bed, string node, int from = 0) =>
            bed.Moves.Where(x => x.Second >= from).All(x => x.Second < from + 60)
            && bed.Moves.Where(x => x.Second >= from).GroupBy(x => x.Unit).All(x => x.Count() == 1)
            && bed.Drones.All(unit => bed.NodeOf(unit) == node);

        using (SwarmBed swarm = Bed(Mixed, new() { ["unit.contactSwarm"] = "false" }))
        {
            swarm.Run(60);
            Check(
                swarm.Moves.Count > 40,
                "with unit.contactSwarm false the drones go back and forth: " + swarm.Summary()
            );
        }
        using (SwarmBed swarm = Bed(Mixed))
        {
            swarm.Run(120);
            Check(
                Settles(swarm, "one") && swarm.Moves.Count == 12,
                "a swarm of equal drones comes onto the node that has most of it: "
                    + swarm.Summary()
            );
            Check(
                swarm.Log.Contains("; a swarm of ") && swarm.Log.Contains(" comes together on one"),
                "the log names the swarm"
            );
        }
        using (SwarmBed swarm = Bed(Mixed))
        {
            swarm.Board(77, 9901);
            swarm.Run(120);
            Check(
                swarm.Drones.Select(swarm.NodeOf).Distinct().Count() == 1
                    && swarm.Moves.All(x => x.Second < 60 && x.To != "one"),
                "the swarm comes to the region of the player in it: " + swarm.Summary()
            );
        }
        using (SwarmBed swarm = Bed(i => i < 4 ? "three" : "two"))
        {
            swarm.Add(9801, "one", Station(300));
            swarm.Run(120);
            Check(
                Settles(swarm, "one") && swarm.NodeOf(9801) == "one",
                "the swarm comes to a station it flies at, which stays: " + swarm.Summary()
            );
        }
        // A parked ship in the middle of the swarm, on a node of its own.
        using (SwarmBed swarm = Bed(_ => "two"))
        {
            swarm.Add(9802, "one", Ship(0, 40));
            swarm.Run(120);
            Check(
                Settles(swarm, "one") && swarm.NodeOf(9802) == "one",
                "the swarm comes to a big parked ship: " + swarm.Summary()
            );
        }
        static UnitPlace Ship(double x, double half) =>
            new(x, 0, 0, 2 * half, false, AtRest: true, LoadUs: 5000)
            {
                Box = [x - half, -half, -half, x + half, half, half],
            };
        using (SwarmBed swarm = Bed(i => i % 2 == 0 ? "one" : "two"))
        {
            swarm.Add(9802, "one", Ship(-200, 40));
            swarm.Add(9803, "two", Ship(200, 40));
            swarm.Run(120);
            Check(
                swarm.NodeOf(9802) == swarm.NodeOf(9803) && Settles(swarm, swarm.NodeOf(9802)!),
                "two big parked ships on two nodes come together with the swarm: " + swarm.Summary()
            );
        }
        using (SwarmBed swarm = Bed(i => i % 2 == 0 ? "one" : "two"))
        {
            swarm.Add(9802, "one", Ship(-200, 50));
            swarm.Add(9803, "two", Ship(200, 40));
            swarm.Board(77, 9803);
            swarm.Run(120);
            Check(
                swarm.Moves.All(x => x.Unit != 9803)
                    && swarm.NodeOf(9802) == "two"
                    && Settles(swarm, "two"),
                "the one with a player aboard keeps its node, though the other is bigger: "
                    + swarm.Summary()
            );
        }
        using (SwarmBed swarm = Bed(_ => "two"))
        {
            swarm.Add(9802, "one", Ship(0, 2));
            swarm.Run(120);
            Check(
                swarm.Moves is [{ Unit: 9802, To: "two" }],
                "a small parked ship comes to the swarm: " + swarm.Summary()
            );
        }
        using (SwarmBed swarm = Bed(_ => "two"))
        {
            swarm.Board(77, 9901);
            swarm.Add(9802, "one", Ship(0, 40));
            swarm.Run(120);
            Check(
                swarm.Moves is [{ Unit: 9802, To: "two" }],
                "so does a big one without players when a player flies in the swarm: "
                    + swarm.Summary()
            );
        }
        using (SwarmBed swarm = Bed(i => i < 16 ? "one" : "two"))
        {
            swarm.BaseLoad["one"] = 500000; // 600000 is the budget, the swarm has 240000
            swarm.Run(120);
            Check(
                Settles(swarm, "two"),
                "the swarm comes onto the node that has room for it, not onto the one that has most of it: "
                    + swarm.Summary()
            );
        }
        using (SwarmBed swarm = Bed(i => i < 16 ? "one" : "two"))
        {
            swarm.BaseLoad["one"] = swarm.BaseLoad["two"] = 500000;
            swarm.Run(120);
            Check(
                Settles(swarm, "one"),
                "with room nowhere it still comes together: " + swarm.Summary()
            );
        }
        // The node of a settled swarm gets busy. A player is near enough for the drones to run and too far to keep them.
        foreach (bool room in new[] { true, false })
        {
            using SwarmBed swarm = Bed(i => i < 16 ? "two" : "three");
            swarm.Walker = ("two", [2600, 0, 0]);
            swarm.Run(60);
            Check(Settles(swarm, "two"), "settled before the load: " + swarm.Summary());
            int from = swarm.Second;
            swarm.BaseLoad["two"] = 500000;
            swarm.BaseLoad["three"] = room ? 0 : 450000;
            swarm.Run(240);
            Check(
                room
                    ? swarm.Drones.All(unit => swarm.NodeOf(unit) == "three")
                        && swarm.Moves.Count(x => x.Second >= from) == 24
                    : swarm.Moves.All(x => x.Second < from),
                (
                    room
                        ? "the whole swarm goes to a node with room for it, once: "
                        : "a swarm that fits on no other node stays whole: "
                ) + swarm.Summary()
            );
        }
    }
}
