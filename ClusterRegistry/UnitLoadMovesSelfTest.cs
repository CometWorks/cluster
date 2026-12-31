using System.Net;
using System.Reflection;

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

    /// <summary>Runs placement for <paramref name="seconds"/>, a pass a second, and counts the grants of the base and of the
    /// others. A move of the base takes 29 s, one of another unit 3 s. With <paramref name="visitorAt"/>, a player of node
    /// "two" is beside the base from that second on.</summary>
    private static (int Base, int Others, string Log) ReplayLoadMoves(
        string? quiet,
        int visitorAt,
        int seconds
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
        int baseMoves = 0,
            otherMoves = 0;
        var log = new StringWriter();
        DateTime start = DateTime.UtcNow;
        for (int second = 0; second <= seconds; second++)
        {
            // The node gets over its budget, and later gets its second group of players.
            if (second == 20)
                rest["one"] = 700000;
            if (second == 81)
                rest["two"] = 100000;
            if (second == 98)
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
                            .Where(x => On(x.Key) == node)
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
                            .Where(x => x.Value.Aboard && On(x.Key) == node)
                            .Select(x => new CharacterUnitReport(
                                (ulong)x.Key,
                                x.Key,
                                x.Key + 50000,
                                x.Key,
                                true,
                                false,
                                false,
                                bed.NowMs,
                                x.Value.X,
                                x.Value.Y,
                                x.Value.Z,
                                0,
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
