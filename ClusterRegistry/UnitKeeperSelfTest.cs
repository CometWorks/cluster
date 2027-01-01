using System.Net;

namespace ClusterRegistry;

/// <summary>SE-3262: the units kept loaded with nobody near (UnitKeeper.cs, UnitKept.cs).</summary>
internal static partial class SelfTest
{
    /// <summary>Two nodes on two hosts whose simulation speed falls once their load passes what they can do, one pass a
    /// second. A unit loads or moves within the pass, one without an order unloads.</summary>
    private sealed class KeepBed
    {
        public readonly UnitKeeper Keeper = new();
        public readonly Dictionary<long, KeepUnit> Units = [];
        public readonly Dictionary<string, double> Other = new() { ["one"] = 0, ["two"] = 0 };
        public readonly Dictionary<string, double> FreeMb = new() { ["a"] = 60000, ["b"] = 60000 };
        public readonly HashSet<string> Down = [];

        /// <summary>What a node can do, us/s; what the load doesn't show makes it less than the budget.</summary>
        public readonly Dictionary<string, double> Power = new() { ["one"] = 1e6, ["two"] = 1e6 };
        public readonly List<string> Log = [];
        public KeepSettings Settings = new(BudgetUs: 100000);
        public int Starts,
            Moves,
            Stops;
        public DateTime Now = DateTime.UnixEpoch;

        public void Add(
            long first,
            int count,
            long owner = 7,
            string? node = null,
            bool named = false,
            bool script = true,
            DateTime arrived = default
        )
        {
            for (long unit = first; unit < first + count; unit++)
                Units[unit] = new KeepUnit(
                    unit,
                    owner,
                    node,
                    5000,
                    "home",
                    Named: named,
                    Script: script,
                    Arrived: arrived
                );
        }

        public double Load(string node) =>
            Other[node] + Units.Values.Where(x => x.Node == node).Sum(x => x.LoadUs);

        public double Sim(string node) => Math.Min(1, Power[node] / Math.Max(1, Load(node)));

        public int On(string? node = null) =>
            Units.Values.Count(x => node == null ? x.Node != null : x.Node == node);

        public void Run(int seconds)
        {
            for (int i = 0; i < seconds; i++)
            {
                Now = Now.AddSeconds(1);
                KeepNode[] nodes =
                [
                    .. new[] { ("one", "a"), ("two", "b") }
                        .Where(x => !Down.Contains(x.Item1))
                        .Select(x => new KeepNode(
                            x.Item1,
                            x.Item2,
                            "home",
                            Load(x.Item1),
                            Sim(x.Item1),
                            FreeMb[x.Item2]
                        )),
                ];
                var orders = Keeper.Plan(Now, Units.Values, nodes, Settings, Log.Add);
                foreach (KeepUnit unit in Units.Values.ToArray())
                {
                    bool kept = orders.TryGetValue(unit.Unit, out KeepOrder order);
                    string? to = kept ? order.Node ?? unit.Node : null;
                    if (unit.Fixed || to == unit.Node)
                        continue;
                    if (unit.Node == null)
                        Starts++;
                    else if (to == null)
                        Stops++;
                    else
                        Moves++;
                    Units[unit.Unit] = unit with { Node = to, Arrived = Now };
                }
            }
        }
    }

    /// <summary>SE-3335: building a large unit's grids shows as load on its new node for a while.</summary>
    private static void TestUnitKeeperPeaks(Action<bool, string> check)
    {
        // What five nodes in turn reported after they got the unit, us/s. The report averages over 10 s.
        double[] peaks = [4704705, 2103105, 1742698, 2167860, 1946093];
        string[] names = ["one", "two", "three", "four", "five", "six"];

        // The unit loads on the first node at 0 s, whose other load goes to other(second).
        // The seconds at which the plan moves it.
        List<int> Moves(double unitUs, Func<int, double> other, double freeMb = 60000)
        {
            UnitKeeper keeper = new();
            List<int> moves = [];
            string at = "one";
            int arrived = 0;
            for (int second = -200; second < 900; second++)
            {
                double Peak() =>
                    moves.Count < peaks.Length
                        ? peaks[moves.Count] * Math.Exp((arrived - second) / 10.0)
                        : 0;
                KeepUnit unit = new(
                    1,
                    7,
                    second < 0 ? null : at,
                    unitUs,
                    "home",
                    Arrived: DateTime.UnixEpoch.AddSeconds(arrived)
                );
                var orders = keeper.Plan(
                    DateTime.UnixEpoch.AddSeconds(second),
                    second < 0 ? [] : [unit],
                    [
                        .. names.Select(name => new KeepNode(
                            name,
                            name,
                            "home",
                            (name == "one" ? other(second) : 0)
                                + (second >= 0 && name == at ? unitUs + Peak() : 0),
                            1,
                            name == "one" ? freeMb : 60000
                        )),
                    ],
                    new KeepSettings(),
                    _ => { }
                );
                if (!orders.TryGetValue(1, out KeepOrder order) || order.Node is not { } to)
                    continue;
                moves.Add(second);
                at = to;
                arrived = second;
            }
            return moves;
        }

        List<int> peak = Moves(20000, _ => 0);
        check(
            peak.Count == 0,
            $"a unit stays while its node builds it, not moved at {string.Join(", ", peak)} s"
        );
        List<int> steady = Moves(20000, _ => 650000);
        check(
            steady.Count == 1 && steady[0] is >= 300 and <= 305,
            $"a node over its budget keeps it for five minutes and gives it away once, not at {string.Join(", ", steady)} s"
        );
        List<int> full = Moves(20000, _ => 0, 4000);
        check(
            full.Count == 1 && full[0] <= 5,
            $"a host out of memory gives it away at once, not at {string.Join(", ", full)} s"
        );
        List<int> late = Moves(20000, second => second >= 300 ? 650000 : 0);
        check(
            late.Count == 1 && late[0] is >= 360 and <= 365,
            $"also when it gets there later, not at {string.Join(", ", late)} s"
        );
        List<int> brief = Moves(20000, second => second >= 300 && second % 60 < 50 ? 650000 : 0);
        check(
            brief.Count == 0,
            $"50 s over the budget is too short, not moved at {string.Join(", ", brief)} s"
        );

        // SE-3358: a node too slow for what it has pauses a unit that may not move on yet.
        KeepBed bed = new();
        bed.Run(170);
        bed.Add(1, 4, node: "one", arrived: bed.Now);
        bed.Power["one"] = 1000;
        bed.Run(250);
        check(
            bed.Moves == 0 && bed.Stops > 0,
            $"a slow node pauses what just came, {bed.Moves} moves and {bed.Stops} stops"
        );

        // The Gateway restarted, or the owner logged in: what the plan sees for the first time has been there for long.
        bed = new();
        bed.Run(170);
        bed.Add(1, 4, node: "one");
        bed.Power["one"] = 1000;
        bed.Run(250);
        check(
            bed.Moves == 4 && bed.Stops == 0,
            $"a slow node gives away what was there before, {bed.Moves} moves and {bed.Stops} stops"
        );

        // New units keep coming, each lower than those before: these leave a node over its budget all the same.
        bed = new() { Settings = new(BudgetUs: 100000, StartShare: 0.95) };
        bed.Run(170);
        bed.Add(1, 10, node: "one");
        bed.Other["one"] = 200000;
        for (int i = 0; i < 9; i++)
        {
            bed.Add(100 + i, 1, node: "one", arrived: bed.Now);
            bed.Run(120);
        }
        check(
            bed.Units.Values.Count(x => x.Unit <= 10 && x.Node == "two") == 10 && bed.Stops == 0,
            $"ten settled units leave past new ones, {bed.Moves} moves and {bed.Stops} stops"
        );

        // A unit on its way takes its place on the target once, whichever side counts it.
        KeepUnit onWay = new(1, 7, "one", 50000, "home", Fixed: true);
        foreach (bool counted in new[] { false, true })
        {
            UnitKeeper keeper = new();
            KeepSettings settings = new(BudgetUs: 100000);
            Dictionary<long, KeepOrder> Pass(int second, double two, params KeepUnit[] units) =>
                keeper.Plan(
                    DateTime.UnixEpoch.AddSeconds(second),
                    units,
                    [new("one", "a", "home", 200000, 1), new("two", "b", "home", two, 1)],
                    settings,
                    _ => { }
                );
            for (int second = 0; second < 200; second++)
                Pass(second, 0);
            check(
                Pass(200, 0, onWay with { Fixed = false }).GetValueOrDefault(1).Node == "two",
                "the plan sends it"
            );
            KeepUnit next = new(2, 7, null, 30000, "home");
            check(
                Pass(212, counted ? 50000 : 0, onWay with { Counted = counted }, next)
                    .GetValueOrDefault(2)
                    .Node == "two",
                $"there is room beside a unit on its way, counted by the {(counted ? "caller" : "plan")}"
            );
        }
    }

    private static void TestUnitKeeper()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("SELFTEST unit-keeper: " + what);
        }

        // They start gradually, spread over the nodes, and stop at 85% of the budget.
        KeepBed bed = new();
        bed.Add(1, 50);
        bed.Run(100);
        Check(bed.On() == 0, "none starts before the nodes were watched for half a window");
        bed.Run(70);
        Check(bed.On() is > 0 and <= 12, $"two per node start every ten seconds, not {bed.On()}");
        bed.Run(600);
        Check(
            bed.On("one") == 17 && bed.On("two") == 17 && bed.Stops + bed.Moves == 0,
            $"each node is filled to 85% of its budget: {bed.On("one")}, {bed.On("two")}, {bed.Stops} stops, {bed.Moves} moves"
        );
        Check(bed.Keeper.Waiting.Count == 16, "the others wait");

        // Hours on nodes that can do less than their budget says: they shed, and don't go on and off.
        bed = new();
        bed.Power["one"] = bed.Power["two"] = 60000;
        bed.Add(1, 40);
        bed.Run(1200);
        Check(bed.Stops > 0, "a node that can't keep up sheds");
        int hour = bed.Starts;
        bed.Run(4 * 3600);
        Check(
            bed.Sim("one") >= 0.95 && bed.Sim("two") >= 0.95,
            $"they keep up again: {bed.Sim("one"):F2}, {bed.Sim("two"):F2}"
        );
        bed.Run(4 * 3600);
        int late = bed.Starts;
        double slow = 0;
        for (int i = 0; i < 4 * 360; i++)
        {
            bed.Run(10);
            slow += bed.Sim("one") < 0.95 ? 1 : 0;
        }
        Check(
            bed.Starts - late <= 4 * 6 * 4,
            $"few go on and off once the nodes are full: {bed.Starts - late} in four hours, {hour} in the first 20 min"
        );
        Check(
            slow / (4 * 360) < 0.5,
            $"a node is slow for less than half of the time: {slow / 1440:P0}"
        );

        // Slow for less than half of the time is no overload, and nothing starts there either.
        bed = new();
        bed.Add(1, 5, node: "one");
        bed.Add(100, 1);
        bed.Down.Add("two");
        for (int i = 0; i < 40; i++)
        {
            bed.Power["one"] = i % 5 < 2 ? 10000 : 1e6;
            bed.Run(12);
        }
        Check(bed.On() == 5 && bed.Stops + bed.Starts == 0, "slow for 40% of the time: no change");

        // An overload pauses the last ones, a few at a time, each at least for the cooldown.
        bed = new();
        bed.Add(1, 10, node: "one");
        bed.Down.Add("two");
        bed.Run(200);
        bed.Power["one"] = 42000;
        bed.Run(140);
        Check(bed.On() == 10, "nothing before half of the window was slow");
        bed.Run(30);
        Check(bed.On() == 8 && bed.Units[1].Node != null, "then two go, the first ones stay");
        bed.Run(3 * 3600);
        Check(
            bed.Log.Any(x => x.Contains("for 1200 s")),
            "a second pause is longer than the first"
        );
        bed.Power["one"] = 1e6;
        bed.Run(6000);
        Check(bed.On() == 10, "all run again on a node that keeps up");

        // Over the budget they move to a node with room, and without one they stay while the node keeps up.
        bed = new();
        bed.Add(1, 10, node: "one");
        bed.Run(300);
        bed.Other["one"] = 75000;
        bed.Run(120);
        Check(
            bed.Load("one") <= 100000 && bed.On() == 10 && bed.Stops == 0 && bed.Moves == 5,
            $"five of ten move away from a node over its budget, not {bed.Moves}"
        );
        bed.Other["two"] = bed.Other["one"] = 120000;
        bed.Run(1200);
        Check(bed.On() == 10 && bed.Stops == 0, "no room anywhere, but both keep up: all stay");

        TestUnitKeeperPeaks(Check);

        // Memory.
        bed = new();
        bed.Add(1, 10);
        bed.FreeMb["a"] = bed.FreeMb["b"] = 12000;
        bed.Run(400);
        Check(bed.On() == 0, "none starts on a host short of memory");
        bed.FreeMb["b"] = 60000;
        bed.Run(400);
        Check(bed.On("two") == 10, "they start on the other host");
        bed.FreeMb["b"] = 12000;
        bed.Run(400);
        Check(bed.On("two") == 10, "and stay with less");
        bed.FreeMb["b"] = 5000;
        bed.Run(60);
        Check(bed.On() == 0, "with much less they pause");

        // The limits.
        bed = new() { Settings = new(BudgetUs: 100000, PerPlayer: 3) };
        bed.Add(1, 10);
        bed.Add(101, 10, owner: 8);
        bed.Run(400);
        Check(
            bed.On() == 6 && bed.Units.Values.Count(x => x.Owner == 8 && x.Node != null) == 3,
            "three of each player"
        );
        bed.Settings = bed.Settings with { PerPlayer = 9999, PerHost = 2 };
        bed.Run(5);
        Check(bed.On("one") == 2 && bed.On("two") == 2, "two per host, at once");
        bed.Run(600);
        Check(bed.On("one") == 2 && bed.On("two") == 2, "and it stays so");
        bed.Settings = bed.Settings with { PerHost = 9999, PerPlayer = 0 };
        bed.Run(1);
        Check(bed.On() == 0, "0 turns it off");

        // The word.
        bed = new();
        bed.Add(1, 40);
        bed.Add(101, 4, named: true);
        bed.Run(200);
        Check(
            bed.Units.Values.Count(x => x is { Named: true, Node: not null }) == 4,
            "they start first"
        );
        bed.Run(600);
        bed.Add(201, 6, named: true);
        bed.Run(300);
        Check(
            bed.Units.Values.Count(x => x is { Named: true, Node: not null }) == 10
                && bed.Stops is >= 6 and <= 8,
            $"and take the place of others when the nodes are full, {bed.Stops} of them"
        );
        bed.Power["one"] = bed.Power["two"] = 40000;
        bed.Run(1500);
        Check(
            bed.Units.Values.Count(x => x is { Named: true, Node: not null }) == 10
                && bed.On() < 20,
            "they pause last"
        );

        bed = new() { Settings = new(BudgetUs: 100000, PerPlayer: 3) };
        bed.Add(1, 5);
        bed.Add(50, 3, owner: 8);
        bed.Run(900);
        bed.Add(101, 1, named: true);
        bed.Run(300);
        Check(
            bed.Units[101].Node != null
                && bed.Stops == 1
                && bed.On() == 6
                && bed.Units.Values.Count(x => x.Owner == 8 && x.Node != null) == 3,
            "at the limit one takes the place of another one of its player"
        );

        // With only an antenna they come last, and one with a script takes their place.
        int Running(int rank) => bed.Units.Values.Count(x => x.Rank == rank && x.Node != null);
        bed = new();
        bed.Add(1, 30, script: false);
        bed.Add(101, 10);
        bed.Add(201, 4, named: true);
        bed.Run(1000);
        Check(
            Running(2) == 4 && Running(1) == 10 && Running(0) == 20,
            $"all but some with an antenna only: {Running(2)}, {Running(1)}, {Running(0)}"
        );
        bed.Run(700);
        bed.Add(301, 5);
        bed.Run(400);
        Check(
            Running(1) == 15 && Running(0) is >= 14 and <= 15 && Running(2) == 4,
            $"a script takes the place of an antenna: {Running(2)}, {Running(1)}, {Running(0)}"
        );
        bed.Power["one"] = bed.Power["two"] = 40000;
        bed.Run(3000);
        Check(
            Running(0) == 0 && Running(1) > 0 && Running(2) == 4,
            $"without room those with only an antenna go first: {Running(2)}, {Running(1)}, {Running(0)}"
        );

        // The word moved to other grids again and again, on full nodes.
        bed = new();
        bed.Add(1, 60);
        bed.Run(1500);
        int before = bed.Stops;
        List<int> stops = [];
        for (int i = 0; i < 360; i++)
        {
            foreach (KeepUnit unit in bed.Units.Values.ToArray())
                bed.Units[unit.Unit] = unit with { Named = (unit.Unit + i) % 6 == 0 };
            bed.Run(10);
            stops.Add(bed.Stops);
        }
        Check(
            stops.Skip(1).Zip(stops, (b, a) => b - a).Max() <= 5
                && bed.Stops - before <= 60 * 3
                && bed.Log.Count == bed.Stops,
            $"new names every ten seconds make {bed.Stops - before} pauses in an hour, of 60 units"
        );

        // The share up to which a node takes them.
        bed = new() { Settings = new(BudgetUs: 100000, StartShare: 0.5) };
        bed.Add(1, 40);
        bed.Run(1000);
        Check(bed.On("one") == 10 && bed.On("two") == 10, "half of the budget");

        // A start counts until the node's report has it, once.
        var once = new UnitKeeper();
        KeepSettings five = new(BudgetUs: 100000, StepUnits: 9);
        for (int i = 0; i <= 160; i++)
            once.Plan(At(i), [], [new("one", "a", "home", 0, 1)], five, _ => { });
        KeepUnit[] eight =
        [
            .. Enumerable.Range(1, 8).Select(x => new KeepUnit(x, 7, null, 10000, "home")),
        ];
        Check(Starts(161, eight, 0) == 8, "all fit");
        KeepUnit[] loaded = [.. eight.Select(x => x with { Node = "one", Measured = false })];
        KeepUnit more = new(9, 7, null, 10000, "home");
        Check(Starts(172, [.. loaded, more], 0) == 0, "the eight count before they are measured");
        loaded = [.. loaded.Take(4).Select(x => x with { Measured = true })];
        Check(Starts(173, [.. loaded, more], 40000) == 1, "and once when they are");

        // A unit that stays home waits for its region.
        var home = new UnitKeeper();
        Dictionary<long, KeepOrder> last = [];
        for (int i = 0; i <= 200; i++)
            last = home.Plan(
                At(i),
                [new(1, 7, null, 10000, "home", StaysHome: true), new(2, 7, null, 10000, "home")],
                [new("one", "a", "home", 99000, 1), new("two", "b", "eu", 0, 1)],
                new KeepSettings(BudgetUs: 100000),
                _ => { }
            );
        Check(last.Count == 1 && last[2].Node == "two", "only the other one goes abroad");

        static DateTime At(int second) => DateTime.UnixEpoch.AddSeconds(second);
        int Starts(int second, KeepUnit[] units, double loadUs) =>
            once.Plan(At(second), units, [new("one", "a", "home", loadUs, 1)], five, _ => { })
                .Count(x => x.Value.Node != null);

        // A unit something else holds, a retiring node, and two owners of one unit.
        bed = new();
        bed.Add(1, 3, node: "one");
        bed.Units[3] = bed.Units[3] with { Fixed = true };
        bed.Down.Add("two");
        bed.Power["one"] = 1000;
        bed.Run(3600);
        Check(bed.On() == 1 && bed.Units[3].Node == "one", "a unit a player is near never pauses");
        bed = new();
        bed.Add(1, 3, node: "one");
        bed.Down.Add("one");
        bed.Run(600);
        Check(bed.On("one") == 3, "a retiring node's units are left to the drain");
        var two = new UnitKeeper();
        Check(
            two.Plan(
                DateTime.UnixEpoch,
                [new(5, 7, "one", 1, "home"), new(5, 8, "one", 1, "home")],
                [new("one", "a", "home", 0, 1)],
                new KeepSettings(),
                _ => { }
            ).Count == 1,
            "a unit of two players is one unit"
        );

        // Placement's side.
        UnitRow row = PlacedRow();
        var stay = new KeepOrder(null, "kept");
        var idle = new DirectGateway.UnitDecision(DirectGateway.UnitMove.Idle);
        var pull = new DirectGateway.UnitDecision(DirectGateway.UnitMove.Grant, "two");
        Check(
            DirectGateway.DecideKept(row, idle, stay, false, false).Move
                == DirectGateway.UnitMove.None,
            "a kept unit does not idle"
        );
        Check(
            DirectGateway.DecideKept(row, pull, stay, false, false) == pull,
            "a player near it still gets it"
        );
        Check(
            DirectGateway.DecideKept(row, idle, new KeepOrder("two", "room"), false, false)
                is { Move: DirectGateway.UnitMove.Grant, Node: "two" },
            "it moves where the plan sends it"
        );
        Check(
            DirectGateway.DecideKept(row, pull, new KeepOrder("three", "room"), false, true)
                == pull,
            "a retiring node's unit goes where the drain sends it"
        );
        row.Unload = 1;
        Check(
            DirectGateway.DecideKept(row, default, stay, true, false).Move
                == DirectGateway.UnitMove.Keep
                && DirectGateway.DecideKept(row, default, stay, false, false).Move
                    == DirectGateway.UnitMove.None,
            "its idle unload is withdrawn, an administrator's is not"
        );

        // Which units qualify, for whom, and the players' words.
        using var units = new UnitBed();
        GatewayRegistry registry = units.Registry;
        units.Pass(TimeSpan.FromSeconds(10));
        Check(registry.KeepWordOf(7) == "Online", "the server's word");
        registry.SetKeepWord(new UnitKeepWordRequest(7, " Scout "));
        Check(
            registry.KeepWordOf(7) == "Scout" && registry.KeepWordOf(8) == "Online",
            "a player's word"
        );
        registry.SetKeepWord(new UnitKeepWordRequest(7, null));
        Check(registry.KeepWordOf(7) == "Online", "and the server's again");
        Check(registry.OfflineKeeps().Count == 0, "no unit qualifies before a node said so");
    }
}
