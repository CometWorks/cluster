namespace ClusterRegistry;

/// <summary>
/// SE-3262: the drones a player keeps running. The plan is driven like the placement pass drives it: one-second steps, a
/// load ordered now is there at the next step, and a drone that is no longer kept is offline 30 s later.
/// </summary>
internal static partial class SelfTest
{
    private sealed class KeepBed
    {
        internal readonly UnitKeeper Keeper = new();
        internal readonly Dictionary<long, long[]> Picks = [];
        internal readonly Dictionary<long, string> Loaded = [];
        internal readonly Dictionary<string, (double Other, double Sim, int Limit)> Nodes = [];
        internal readonly HashSet<long> Near = [];
        internal readonly List<string> Log = [];
        internal KeepSettings Settings = new(3, 10, 600000);
        internal double Cost = 20000;
        internal int Now;
        private readonly Dictionary<long, int> _leaving = [];
        internal Dictionary<long, KeepOrder> Orders = [];

        internal double Load(string node) =>
            Nodes[node].Other + Cost * Loaded.Count(x => x.Value == node);

        internal int On(string node, long owner) =>
            Picks[owner].Count(unit => Loaded.GetValueOrDefault(unit) == node);

        internal int Running(long owner) => Picks[owner].Count(Loaded.ContainsKey);

        internal void Run(int seconds)
        {
            for (int i = 0; i < seconds; i++)
            {
                Now++;
                Orders = Keeper.Plan(
                    DateTime.UnixEpoch.AddSeconds(Now),
                    Picks.ToDictionary(
                        x => x.Key,
                        x =>
                            x.Value.Select(unit => new KeepUnit(
                                    unit,
                                    Loaded.GetValueOrDefault(unit),
                                    Cost,
                                    "",
                                    Near.Contains(unit)
                                ))
                                .ToArray()
                    ),
                    [
                        .. Nodes.Select(x => new KeepNode(
                            x.Key,
                            "",
                            Load(x.Key),
                            x.Value.Sim,
                            x.Value.Limit
                        )),
                    ],
                    Settings,
                    Log.Add
                );
                foreach ((long unit, KeepOrder order) in Orders)
                    if (order.Node != null)
                        Loaded[unit] = order.Node;
                foreach (long unit in Loaded.Keys.ToArray())
                    if (Orders.ContainsKey(unit) || Near.Contains(unit))
                        _leaving.Remove(unit);
                    else if (!_leaving.TryAdd(unit, Now) && Now - _leaving[unit] >= 30)
                        Loaded.Remove(unit);
            }
        }
    }

    private static void TestUnitKeeper()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("unit-keeper: " + what);
        }
        static long[] Fleet(long first, int count) =>
            [.. Enumerable.Range(0, count).Select(i => first + i)];
        static int Pauses(KeepBed bed) => bed.Log.Count(x => x.Contains("paused for capacity"));

        // 112 drones, 10 of them picked and 2 more than the limit, on two nodes with room.
        var bed = new KeepBed { Nodes = { ["one"] = (100000, 1, 10), ["two"] = (0, 1, 10) } };
        bed.Picks[1] = Fleet(100, 12);
        bed.Run(1);
        Check(
            bed.Running(1) == 3 && bed.Picks[1].Take(3).All(bed.Loaded.ContainsKey),
            $"the first three load at once, {bed.Running(1)} do"
        );
        bed.Run(58);
        Check(bed.Running(1) == 3, "the others wait until a node was steady for a minute");
        bed.Run(2);
        Check(bed.Running(1) == 5, $"then one per node starts, {bed.Running(1)} run");
        bed.Run(200);
        Check(
            bed.Running(1) == 10 && !bed.Loaded.ContainsKey(110) && !bed.Loaded.ContainsKey(111),
            $"ten run and the last two picks don't, {bed.Running(1)} run"
        );
        Check(Pauses(bed) == 0, "nothing was paused");
        Check(
            Math.Abs(bed.Load("one") - bed.Load("two")) <= 2 * bed.Cost,
            $"the nodes are loaded evenly, {bed.Load("one"):F0} and {bed.Load("two"):F0} us/s"
        );

        // Log off: the plan orders nothing, so the normal rule unloads them. Log in: they come back.
        long[] fleet = bed.Picks[1];
        bed.Picks.Remove(1);
        bed.Run(40);
        Check(bed.Loaded.Count == 0, "after the log-off none is kept");
        bed.Picks[1] = fleet;
        bed.Run(1);
        Check(
            bed.Picks[1].Take(3).All(bed.Loaded.ContainsKey),
            "after the log-in the first three load at once"
        );

        // One node out of room, the other full: only drones above three are paused, the bigger fleet's first.
        bed = new KeepBed { Nodes = { ["one"] = (0, 1, 10) } };
        bed.Picks[1] = Fleet(100, 10);
        bed.Picks[2] = Fleet(200, 5);
        bed.Run(700);
        Check(
            bed.Running(1) == 10 && bed.Running(2) == 5,
            $"15 drones fit, {bed.Running(1)} and {bed.Running(2)} run"
        );
        bed.Nodes["one"] = (400000, 1, 10);
        bed.Run(59);
        Check(Pauses(bed) == 0, "a node over its budget waits a minute");
        bed.Run(2);
        Check(
            Pauses(bed) == 1 && bed.Log[^1].StartsWith("unit 109,"),
            "the last pick of the bigger fleet is paused first: " + bed.Log[^1]
        );
        bed.Run(25);
        Check(Pauses(bed) == 1, "one step every 30 s");
        bed.Run(600);
        Check(
            bed.Load("one") <= 600000 && bed.Load("one") >= 600000 - 2 * bed.Cost,
            $"it stops once the node is within its budget, {bed.Load("one"):F0} us/s"
        );
        Check(
            bed.Running(2) == 5 && bed.Running(1) == 5,
            $"the bigger fleet gave all of it, {bed.Running(1)} and {bed.Running(2)} run"
        );
        Check(Pauses(bed) == 5, $"one line per paused drone, {Pauses(bed)} lines");
        bed.Run(600);
        Check(Pauses(bed) == 5 && bed.Loaded.Count == 10, "and it stays so, without a flap");

        // Far too slow: down to three each and no further.
        bed.Nodes["one"] = (400000, 0.5, 10);
        bed.Run(900);
        Check(
            bed.Running(1) == 3 && bed.Running(2) == 3,
            $"three of each player always run, {bed.Running(1)} and {bed.Running(2)} do"
        );
        // Room again: they come back in the order of picking.
        bed.Nodes["one"] = (0, 1, 10);
        bed.Run(61);
        Check(
            bed.Loaded.Count == 7 && (bed.Loaded.ContainsKey(103) || bed.Loaded.ContainsKey(203)),
            "with room the first of the paused starts"
        );
        bed.Run(600);
        Check(bed.Running(1) == 10 && bed.Running(2) == 5, "and all of them come back");

        // Another node has room: a drone moves there and is not paused.
        int before = Pauses(bed);
        bed.Nodes["one"] = (400000, 1, 10);
        bed.Nodes["two"] = (0, 1, 10);
        bed.Run(600);
        Check(
            Pauses(bed) == before && bed.Loaded.Count == 15 && bed.Loaded.ContainsValue("two"),
            $"drones move to the node with room, {Pauses(bed) - before} were paused"
        );

        // A player near a drone, or anything else that holds it: neither moved nor paused.
        bed = new KeepBed { Nodes = { ["one"] = (0, 1, 10) } };
        bed.Picks[1] = Fleet(100, 5);
        bed.Run(200);
        bed.Near.Add(104);
        bed.Nodes["one"] = (900000, 1, 10);
        bed.Run(600);
        Check(
            bed.Loaded.ContainsKey(104) && !bed.Loaded.ContainsKey(103) && Pauses(bed) == 1,
            "the drone beside a player stays, the other one above three is paused"
        );

        // No room anywhere: the first three load all the same, with one line each.
        bed = new KeepBed { Nodes = { ["one"] = (700000, 0.7, 10), ["two"] = (650000, 0.7, 10) } };
        bed.Picks[1] = Fleet(100, 6);
        bed.Run(300);
        Check(
            bed.Running(1) == 3 && bed.Log.Count == 3,
            $"three run on full nodes, {bed.Running(1)} do, {bed.Log.Count} lines"
        );

        // A node that takes none, and one that takes two of a player.
        bed = new KeepBed { Nodes = { ["one"] = (0, 1, 0), ["two"] = (300000, 1, 2) } };
        bed.Picks[1] = Fleet(100, 6);
        bed.Run(300);
        Check(
            bed.On("one", 1) == 0 && bed.On("two", 1) == 3,
            $"three win over a limit of two but not over 0, {bed.On("one", 1)} and {bed.On("two", 1)}"
        );
        bed.Nodes["three"] = (300000, 1, 2);
        bed.Run(300);
        Check(
            bed.On("two", 1) == 2 && bed.On("three", 1) == 2 && bed.On("one", 1) == 0,
            $"with a third node each takes two, {bed.On("two", 1)} and {bed.On("three", 1)}"
        );
        bed.Nodes["two"] = (300000, 1, 0);
        bed.Run(300);
        Check(
            bed.On("two", 1) == 0 && bed.On("three", 1) == 3,
            "a node set to 0 hands its drones over"
        );
        bed.Settings = bed.Settings with { Low = 0, High = 0 };
        bed.Run(60);
        Check(bed.Loaded.Count == 0, "0 and 0 turn it off");

        // What placement does with the plan.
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

        // The picks: by grid, in order, and where each grid is.
        using var units = new UnitBed();
        GatewayRegistry registry = units.Registry;
        units.Pass(TimeSpan.FromSeconds(10));
        registry.CreateUnit(9950, "one");
        registry.CreateUnit(9960, "one");
        foreach (
            (long unit, long[][] runs) in new[]
            {
                (9950L, new[] { new[] { 9951L, 7L } }),
                (9960L, []),
            }
        )
            units.Beat(
                "one",
                new UnitReport(
                    unit,
                    UnitReport.Sim,
                    registry.UnitOwner(unit)!.Epoch,
                    Place: new UnitPlace(
                        0,
                        0,
                        0,
                        50,
                        false,
                        ViewGrids: [unit, unit + 1],
                        Runs: runs
                    )
                )
            );
        registry.PickUnit(new UnitPickRequest(9951, 7, 77, true));
        registry.PickUnit(new UnitPickRequest(9961, 7, 77, true));
        registry.PickUnit(new UnitPickRequest(1234, 7, 77, true));
        registry.PickUnit(new UnitPickRequest(9951, 7, 77, true));
        Check(
            registry.UnitPicks().Select(pick => pick.Grid).SequenceEqual([9951L, 9961L, 1234L]),
            "picks keep their order, and a second pick of the same grid changes nothing"
        );
        Dictionary<long, PickPlace> places = registry.PickPlaces(registry.UnitPicks());
        Check(
            places[9951] is { Row.Unit: 9950, Owned: true, Fit: true }
                && places[9961] is { Row.Unit: 9960, Fit: false }
                && !places.ContainsKey(1234),
            "a grid is found in its unit, one without power or controls can't run, a gone one is in none"
        );
        registry.PickUnit(new UnitPickRequest(9951, 8, 88, true));
        Check(
            !registry.PickPlaces(registry.UnitPicks())[9951].Owned,
            "a pick by someone who doesn't own the grid doesn't count"
        );
        registry.PickUnit(new UnitPickRequest(9951, 7, 77, false));
        Check(registry.UnitPicks().Length == 3, "nobody switches off another player's pick");
        registry.PickUnit(new UnitPickRequest(9951, 8, 88, false));
        Check(registry.UnitPicks().Length == 2, "the player's own goes");
    }
}
