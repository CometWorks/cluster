using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace ClusterRegistry;

/// <summary>SE-3358: a unit that came to a node is not moved on for load for a while, by whichever rule. The case is
/// from Octahedron: a base with a load of 352,040 us/s loads at 0 s, its node is over the budget, the spread grants it to a
/// second node at 80 s, the group move at 98 s takes it for one of its group, and it goes on to a third node 9 s after it
/// got to the second.</summary>
internal static partial class SelfTest
{
    private static void TestUnitLoadMoves()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("unit-load-moves: " + what);
        }

        // The settings of the live cluster: nothing moves the base while it is new.
        (int moves, int others, string log) = ReplayLoadMoves(null, 0, 330);
        Check(
            moves == 0 && others > 0,
            $"the new base stays, its player's group goes: {moves} and {others} moves\n{log}"
        );
        Check(
            log.Contains(": its group of players moves there, one was over its load budget")
                && !log.Contains("pinned"),
            "the log names the group move:\n" + log
        );
        Check(
            log.Contains($"unit {TestUnit} stays on one, which is over its load budget, not to"),
            "the log says that the base waits:\n" + log
        );

        // Without the quiet time the spread moves it once. The group move leaves it out while it is on its way.
        (moves, others, log) = ReplayLoadMoves("0", 0, 330);
        Check(
            moves == 1 && others > 0,
            $"a base on its way is not taken along: {moves} and {others} moves\n{log}"
        );

        // Past the quiet time load moves it again.
        (moves, _, log) = ReplayLoadMoves("60", 0, 330);
        Check(moves == 1, $"a base that has been there for long moves once: {moves}\n{log}");

        // A player who comes near gets it, new or not.
        (moves, _, log) = ReplayLoadMoves(null, 60, 330);
        Check(
            moves == 1 && log.Contains($"unit {TestUnit} granted to two") && log.Contains("s away"),
            $"a player nearby gets it at once: {moves}\n{log}"
        );

        TestNoReturnForNearerPlayer(Check);

        // The grouping: a unit that stays is left out; near a player of the group it holds the group.
        DirectGateway.GroupMember player = new(0, 0, 0, Client: 1, Near: 1000);
        DirectGateway.GroupMember far = new(3000, 0, 0, 0, 5, 100, Stays: true);
        DirectGateway.GroupMember ship = new(10, 0, 0, 0, 6, 10);
        Check(
            DirectGateway.PlayerGroups([player], [far, ship], [], 9000)
                is [{ Fixed: false, LoadUs: 10, Units: [6] }],
            "a new unit out of reach stays behind, and its load does not count"
        );
        Check(
            DirectGateway.PlayerGroups([player], [far with { X = 900 }, ship], [], 9000)
                is [{ Fixed: true }],
            "one within a player's near range would follow, so the group stays"
        );
        Check(
            DirectGateway.PlayerGroups(
                [player],
                [far with { X = 900, Loaded = true }, ship],
                [],
                9000
            )
                is [{ Fixed: false, LoadUs: 110, Units: [5, 6] }],
            "one that was only loaded goes along: after a start all of them were"
        );
        Check(
            DirectGateway.PlayerGroups([player], [far with { Loaded = true }, ship], [], 9000)
                is [{ Fixed: false, Units: [6] }],
            "out of reach it stays behind"
        );
    }

    /// <summary>SE-3364: the base is spread to "two" at 101 s and there from 130 s on. At 150 s its player, who stayed on "one",
    /// comes nearer, as on Octahedron, where 11 of 32 units moved for load came straight back for such a player.</summary>
    private static void TestNoReturnForNearerPlayer(Action<bool, string> check)
    {
        const long ship = 9900;
        // The moves of the base and the log, with the player's ship (or the player on foot) as "nearer" puts it.
        (int Moves, string Log) Replay(
            Func<int, UnitPlace> nearer,
            bool onFoot = false,
            double restAfter = 700000,
            double simAfter = 1,
            int seconds = 225,
            bool kept = false,
            UnitPlace? walker = null,
            string passMps = "0"
        )
        {
            (int moves, _, string log) = ReplayLoadMoves(
                "100",
                0,
                seconds,
                (second, scene) =>
                {
                    // Another load on "one": the base alone is under the budget.
                    scene.Rest["one"] = second < 130 ? 700000 : restAfter;
                    scene.Sim = second < 130 ? 1 : simAfter;
                    if (kept && second is > 0 and < 150)
                        scene.Places[ship] = At(9000);
                    if (second < 150)
                        return;
                    if (onFoot)
                        scene.OnFoot.Add(ship);
                    if (walker is { } at)
                    {
                        scene.OnFoot.Add(ship + 2);
                        scene.Places[ship + 2] = at;
                    }
                    scene.Places[ship] = nearer(second);
                },
                kept,
                passMps
            );
            return (moves, log);
        }
        // The sphere of the base has a radius of 40 m around [10, 20, 30].
        static UnitPlace At(double gap, double y = 20, double speed = 0) =>
            new(50 + gap, y, 30, 0, true, Speed: speed, LoadUs: 1000, AtRest: speed == 0);

        // Flying past at 100 m/s, 900 m away: near by the player's speed, on a course that misses.
        static UnitPlace Passing(int second) => At(900, 100 * (second - 190), 100);
        (int moves, string log) = Replay(Passing);
        check(
            moves == 1 && log.Contains($"unit {TestUnit} stays on two, its player on one is "),
            $"a player flying past doesn't bring the base back: {moves} moves\n{log}"
        );
        (moves, log) = Replay(_ => At(300));
        check(moves == 1, $"nor one who stops 300 m away: {moves} moves\n{log}");

        // SE-3363: near from the start, while "two" hasn't measured the base yet and reports the load 0 for it.
        (int early, _, string earlyLog) = ReplayLoadMoves(
            "100",
            0,
            225,
            (second, scene) =>
            {
                scene.Rest["one"] = second < 130 ? 700000 : 300000;
                scene.Places[TestUnit] = scene.Places[TestUnit] with
                {
                    LoadUs = second is >= 130 and < 137 ? 0 : 352040,
                };
                if (second >= 130)
                    scene.Places[ship] = At(300);
            }
        );
        check(
            early == 1,
            $"nor while the base's load isn't measured yet: {early} moves\n{earlyLog}"
        );

        // The reasons to stay are gone: the node has room for the base, or the time is over.
        (moves, log) = Replay(_ => At(300), restAfter: 100000);
        check(moves == 2, $"a node with room gets the base back: {moves} moves\n{log}");
        (moves, log) = Replay(_ => At(300), restAfter: 300000);
        check(moves == 1, $"one that would be over its budget with it doesn't: {moves}\n{log}");
        (moves, log) = Replay(_ => At(300), restAfter: 100000, simAfter: 0.5, seconds: 300);
        check(
            moves == 2 && log.Contains("stays on two") && log.Contains("is still too slow"),
            $"a slow node waits as well, for unit.loadMoveQuietSeconds: {moves} moves\n{log}"
        );

        // Kept loaded for its owner with nobody near, and moved for load by that plan.
        (moves, log) = Replay(Passing, kept: true);
        check(
            moves == 1 && log.Contains("its owner can use it") && log.Contains("stays on two"),
            $"a kept unit stays too: {moves} moves\n{log}"
        );

        // In reach, a ghost is not enough.
        (moves, log) = Replay(_ => At(80), onFoot: true);
        check(moves == 1, $"on foot 80 m away: {moves} moves\n{log}");
        (moves, log) = Replay(_ => At(60), onFoot: true);
        check(moves == 2, $"on foot 60 m away, the base comes: {moves} moves\n{log}");
        (moves, log) = Replay(_ => At(500, speed: 100), onFoot: true);
        check(moves == 2, $"on a jetpack 5 s away, it comes too: {moves} moves\n{log}");
        // SE-3055: with unit.passMps one on foot gets the base within 7 s of it, and farther away only once they slow down.
        (moves, log) = Replay(_ => At(500, speed: 100), onFoot: true, passMps: "30");
        check(moves == 2, $"on a jetpack 5 s away with unit.passMps: {moves} moves\n{log}");
        (moves, log) = Replay(_ => At(900, speed: 100), onFoot: true, passMps: "30");
        check(moves == 1, $"on a jetpack 9 s away with unit.passMps: {moves} moves\n{log}");
        (moves, log) = Replay(
            second => second < 180 ? At(900, speed: 100) : At(60, speed: 5),
            onFoot: true,
            passMps: "30"
        );
        check(moves == 2, $"it comes once they slow down: {moves} moves\n{log}");
        // SE-3055: a player's ship circling the base goes to it, and the base stays.
        (moves, log) = Replay(Circling, passMps: "30");
        check(
            moves == 1 && log.Contains($"unit {ship} granted to two"),
            $"a ship circling the base 250 m away at 100 m/s: {moves} moves\n{log}"
        );
        // Circling the base 250 m away at 100 m/s: it may be there in 2.5 s, the one on foot 30 m away in 3 s.
        static UnitPlace Circling(int second)
        {
            (double sin, double cos) = Math.SinCos(second * 100 / 290.0);
            return At(250, speed: 100) with { X = 10 + 290 * cos, Y = 20 + 290 * sin };
        }
        (moves, log) = Replay(Circling, walker: At(30));
        check(moves == 2, $"on foot at the base while a ship flies past: {moves} moves\n{log}");
        (moves, log) = Replay(Circling, walker: At(300));
        check(moves == 1, $"with both out of reach it stays: {moves} moves\n{log}");
        // A ship at the base joins it by the contact rules, on the base's node.
        (moves, log) = Replay(second => At(Math.Max(20, 800 - 50 * (second - 150)), speed: 50));
        check(
            moves == 1 && log.Contains($"unit {ship} granted to two"),
            $"a ship on a contact course goes to the base: {moves} moves\n{log}"
        );
    }

    /// <summary>What a replay's scene may change each second.</summary>
    private sealed class LoadScene(
        Dictionary<long, UnitPlace> places,
        Dictionary<string, double> rest
    )
    {
        internal Dictionary<long, UnitPlace> Places => places;

        /// <summary>Each node's load beside its units.</summary>
        internal Dictionary<string, double> Rest => rest;

        /// <summary>The simulation speed of "one".</summary>
        internal double Sim = 1;

        /// <summary>The ships that are gone, their players on foot on "one" in their place.</summary>
        internal readonly HashSet<long> OnFoot = [];
    }

    /// <summary>Runs placement for <paramref name="seconds"/>, a pass a second, and counts the grants of the base and of the
    /// others. A move of the base takes 29 s, one of another unit 3 s. With <paramref name="visitorAt"/>, a player of node
    /// "two" is beside the base from that second on. A <paramref name="play"/> of its own replaces what happens in the
    /// live case.</summary>
    private static (int Base, int Others, string Log) ReplayLoadMoves(
        string? quiet,
        int visitorAt,
        int seconds,
        Action<int, LoadScene>? play = null,
        bool kept = false,
        string passMps = "0"
    )
    {
        using var bed = new UnitBed();
        GatewayRegistry registry = bed.Registry;
        bed.Pass(TimeSpan.FromSeconds(10));
        registry.SetHandoverConfig(
            new Dictionary<string, string?>
            {
                ["unit.placement"] = "true",
                ["unit.loadMoveQuietSeconds"] = quiet,
                // A slow node is found out in 10 s.
                ["unit.keepWindowSeconds"] = "20",
                // 0: a fast player takes units too, so the rule under test is the one that keeps the base away.
                ["unit.passMps"] = passMps,
            }
        );
        // The base is parked at [10, 20, 30] with a radius of 40 m.
        registry.UnloadUnit(TestUnit);
        SaveTestUnit(bed, "one", 102);
        bed.Beat("one", Offer(1, 1, 102));
        Check(bed.Row.Offline, "the base is parked");

        const long ship = 9900,
            busy = 9950;
        var places = new Dictionary<long, UnitPlace>
        {
            [TestUnit] = new(10, 20, 30, 40, false, AtRest: true, Static: true, LoadUs: 352040),
            // The player of the base's group with what is around it, 2,990 m away.
            [ship] = new(3040, 20, 30, 10, true, AtRest: true, LoadUs: 40000),
            [ship + 1] = new(3300, 20, 30, 10, false, AtRest: true, LoadUs: 30614),
        };
        foreach (long unit in new[] { ship, ship + 1 })
            registry.CreateUnit(unit, "one");
        var visitor = new UnitPlace(400, 20, 30, 10, true, AtRest: true, LoadUs: 1000);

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
        Type pair = typeof(ValueTuple<,>).MakeGenericType(served, typeof(PartitionReport));
        MethodInfo placeUnits = typeof(DirectGateway).GetMethod("PlaceUnits", flags)!;
        // "two" has the least load, as local-node-5 had for the spread; "three" once the base is on its way to "two".
        string[] nodes = ["one", "two", "three"];
        Dictionary<string, double> rest = new()
        {
            ["one"] = 0,
            ["two"] = 1000,
            ["three"] = 27719,
        };
        Dictionary<long, int> granted = [];
        var scene = new LoadScene(places, rest);
        if (kept)
        {
            // The player of the ship owns the base and has a world-ready session.
            places[TestUnit] = places[TestUnit] with
            {
                Keep = new UnitKeep([ship], [], true),
            };
            Type sessionType = typeof(DirectGateway).GetNestedType("ClientSession", flags)!;
            object session = Activator.CreateInstance(
                sessionType,
                flags | BindingFlags.Public,
                null,
                [(ulong)ship, new IPEndPoint(IPAddress.Loopback, 1), null],
                null
            )!;
            sessionType
                .GetField("Client")!
                .SetValue(
                    session,
                    RuntimeHelpers.GetUninitializedObject(typeof(DirectClientChannel))
                );
            sessionType.GetField("WorldReady")!.SetValue(session, true);
            object clients = typeof(DirectGateway).GetField("_clients", flags)!.GetValue(gateway)!;
            clients.GetType().GetMethod("TryAdd")!.Invoke(clients, [(ulong)ship, session]);
        }
        int baseMoves = 0,
            otherMoves = 0;
        var log = new StringWriter();
        DateTime start = DateTime.UtcNow;
        for (int second = 0; second <= seconds; second++)
        {
            // The node gets over its budget, and later gets its second group of players.
            play?.Invoke(second, scene);
            if (play == null && second == 20)
                rest["one"] = 700000;
            if (play == null && second == 81)
                rest["two"] = 100000;
            if (play == null && second == 98)
            {
                places[busy] = new(500000, 0, 0, 50, true, AtRest: true, LoadUs: 1000);
                registry.CreateUnit(busy, "one");
            }
            if (visitorAt > 0 && second == visitorAt)
            {
                places[ship + 2] = visitor;
                registry.CreateUnit(ship + 2, "two");
            }
            foreach ((long unit, int at) in granted.ToArray())
                if (
                    second - at >= (unit == TestUnit ? 29 : 3)
                    && registry.UnitOwner(unit)?.Grant is { } grant
                )
                {
                    bed.Beat(
                        grant.Target.Node,
                        new UnitReport(unit, UnitReport.Sim, grant.Epoch, Place: places[unit])
                    );
                    granted.Remove(unit);
                }
            string On(long unit) => registry.UnitOwner(unit)?.Owner.Node ?? "";
            foreach (string node in nodes)
                bed.Beat(
                    node,
                    [
                        .. places
                            .Where(x => On(x.Key) == node && !scene.OnFoot.Contains(x.Key))
                            .Select(x => new UnitReport(
                                x.Key,
                                UnitReport.Sim,
                                registry.UnitOwner(x.Key)!.Epoch,
                                Place: x.Value
                            )),
                    ]
                );
            bed.Pass(TimeSpan.FromSeconds(1));
            foreach (string node in nodes)
                registry.ReportCharacters(
                    node,
                    bed.Nodes[node].Epoch,
                    [
                        .. places
                            .Where(x =>
                                x.Value.Aboard
                                && (scene.OnFoot.Contains(x.Key) ? "one" : On(x.Key)) == node
                            )
                            .Select(x => new CharacterUnitReport(
                                (ulong)x.Key,
                                x.Key,
                                x.Key + 50000,
                                scene.OnFoot.Contains(x.Key) ? 0 : x.Key,
                                true,
                                false,
                                false,
                                bed.NowMs,
                                x.Value.X,
                                x.Value.Y,
                                x.Value.Z,
                                x.Value.Speed,
                                false
                            )),
                    ]
                );
            Array reports = Array.CreateInstance(pair, nodes.Length);
            for (int i = 0; i < nodes.Length; i++)
                reports.SetValue(
                    Activator.CreateInstance(
                        pair,
                        Activator.CreateInstance(
                            served,
                            nodes[i],
                            bed.Nodes[nodes[i]].Epoch,
                            "",
                            null
                        ),
                        new PartitionReport(
                            3000,
                            1000,
                            0,
                            SimulationRatio: nodes[i] == "one" ? scene.Sim : 1,
                            UnitsLoadUs: rest[nodes[i]]
                                + places.Where(x => On(x.Key) == nodes[i]).Sum(x => x.Value.LoadUs)
                        )
                    ),
                    i
                );
            gateway.TestPlacementNow = start.AddSeconds(second);
            var pass = new StringWriter();
            Console.SetOut(pass);
            try
            {
                placeUnits.Invoke(gateway, [reports]);
            }
            finally
            {
                Console.SetOut(TextWriter.Null);
            }
            foreach (
                string line in pass.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            )
                log.WriteLine($"{second, 4} s  {line}");
            foreach (long unit in places.Keys)
                if (registry.UnitOwner(unit)?.Grant != null && granted.TryAdd(unit, second))
                    if (unit == TestUnit)
                        baseMoves++;
                    else
                        otherMoves++;
        }
        return (baseMoves, otherMoves, log.ToString());

        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("unit-load-moves: " + what);
        }
    }
}
