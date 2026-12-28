using System.Net;
using System.Reflection;

namespace ClusterRegistry;

/// <summary>SE-3293: an overloaded node hands a group of players and the units around them to a node with room.</summary>
internal static partial class SelfTest
{
    private static void TestUnitGroupMoves()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("unit-group-moves: " + what);
        }
        static DirectGateway.GroupMember At(
            double x,
            ulong client = 0,
            long unit = 0,
            double load = 0,
            bool isFixed = false
        ) => new(x, 0, 0, 0, unit, load, client, isFixed);

        // The grouping: a chain of near players is one group, whatever the order they come in.
        List<DirectGateway.PlayerGroup> groups = DirectGateway.PlayerGroups(
            [At(0, 1), At(16000, 2), At(8000, 3), At(60000, 4)],
            [
                At(4000, unit: 1, load: 10),
                At(17000, unit: 2, load: 20),
                At(61000, unit: 3, load: 5),
                At(30000, unit: 4),
            ],
            [],
            9000
        );
        Check(
            groups.Count == 2
                && groups.Any(x =>
                    x.Clients.Order().SequenceEqual(new ulong[] { 1, 2, 3 })
                    && x.Units.Order().SequenceEqual([1L, 2])
                    && x.LoadUs == 30
                )
                && groups.Any(x =>
                    x.Clients.SequenceEqual(new ulong[] { 4 }) && x.Units.SequenceEqual([3L])
                ),
            "two groups, and the unit far from every player in none"
        );
        Check(
            DirectGateway.PlayerGroups([At(0, 1), At(60000, 2)], [], [At(65000, 9)], 9000)
                is [{ Fixed: false }, { Fixed: true }],
            "a group near a player of another node stays"
        );
        Check(
            DirectGateway.PlayerGroups(
                [At(0, 1), At(60000, 2)],
                [At(10, unit: 1, isFixed: true)],
                [],
                9000
            )
                is [{ Fixed: true }, { Fixed: false }],
            "a group with a held unit stays"
        );

        using var bed = new UnitBed();
        GatewayRegistry registry = bed.Registry;
        bed.Pass(TimeSpan.FromSeconds(10));
        registry.SetHandoverConfig(
            new Dictionary<string, string?>
            {
                ["unit.placement"] = "true",
                ["unit.spreadSeconds"] = "0",
                ["unit.groupMoves"] = "false",
            }
        );
        // Three places 100 km apart on "one": a station, a ship with a player aboard and a player on foot in each.
        const long first = 9900;
        double[] loads = [150000, 200000, 80000];
        var places = new Dictionary<long, UnitPlace>();
        for (int i = 0; i < loads.Length; i++)
        {
            places[first + 2 * i] = new(
                i * 100000,
                0,
                0,
                50,
                false,
                AtRest: true,
                Static: true,
                LoadUs: loads[i]
            );
            places[first + 2 * i + 1] = new(
                i * 100000 + 300,
                0,
                0,
                10,
                true,
                AtRest: true,
                LoadUs: loads[i]
            );
        }
        foreach (long unit in places.Keys)
            registry.CreateUnit(unit, "one");
        void Report()
        {
            foreach (string node in new[] { "one", "two", "three" })
                bed.Beat(
                    node,
                    [
                        .. places
                            .Where(x => registry.UnitOwner(x.Key)?.Owner.Node == node)
                            .Select(x => new UnitReport(
                                x.Key,
                                UnitReport.Sim,
                                registry.UnitOwner(x.Key)!.Epoch,
                                Place: x.Value
                            )),
                    ]
                );
            bed.Pass(TimeSpan.FromSeconds(1));
            foreach (string node in new[] { "one", "two", "three" })
                registry.ReportCharacters(
                    node,
                    bed.Nodes[node].Epoch,
                    [
                        .. places
                            .Where(x =>
                                x.Value.Aboard && registry.UnitOwner(x.Key)?.Owner.Node == node
                            )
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
        Type served = typeof(DirectGateway).GetNestedType("ServedNode", BindingFlags.NonPublic)!;
        Type pair = typeof(ValueTuple<,>).MakeGenericType(served, typeof(PartitionReport));
        MethodInfo placeUnits = typeof(DirectGateway).GetMethod("PlaceUnits", flags)!;
        var asked =
            (Dictionary<long, DateTime>)
                typeof(DirectGateway).GetField("_unitAsked", flags)!.GetValue(gateway)!;
        double Load(string node) =>
            places
                .Where(x => registry.UnitOwner(x.Key)?.Owner.Node == node)
                .Sum(x => x.Value.LoadUs);
        double extraOnTwo = 0;
        string Pass()
        {
            Report();
            asked.Clear();
            string[] nodes = ["one", "two"];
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
                            UnitsLoadUs: Load(nodes[i]) + (i == 1 ? extraOnTwo : 0)
                        )
                    ),
                    i
                );
            var log = new StringWriter();
            Console.SetOut(log);
            try
            {
                placeUnits.Invoke(gateway, [reports]);
            }
            finally
            {
                Console.SetOut(TextWriter.Null);
            }
            return log.ToString();
        }
        long[] Granted() =>
            [.. places.Keys.Where(x => registry.UnitOwner(x)!.Grant != null).Order()];
        void Flip()
        {
            foreach (long unit in Granted())
            {
                UnitGrant grant = registry.UnitOwner(unit)!.Grant!;
                bed.Beat(
                    grant.Target.Node,
                    new UnitReport(unit, UnitReport.Sim, grant.Epoch, Place: places[unit])
                );
            }
        }

        string off = Pass() + Pass();
        Check(Granted().Length == 0, "with unit.groupMoves false every group stays:\n" + off);
        registry.SetHandoverConfig(new Dictionary<string, string?> { ["unit.groupMoves"] = null });
        extraOnTwo = 400000;
        string full = Pass();
        Check(Granted().Length == 0, "no group goes to a node without room:\n" + full);
        extraOnTwo = 700000;
        string all = Pass() + Pass();
        Check(Granted().Length == 0, "with every node over its budget no group moves:\n" + all);
        extraOnTwo = 0;
        gateway.TestNodeRegions = new() { ["one"] = GatewayOptions.HomeRegion, ["two"] = "us" };
        string abroad = Pass() + Pass();
        Check(
            Granted().Length == 0 && abroad.Length == 0,
            "with room in another region only, every group stays in its region:\n" + abroad
        );
        gateway.TestNodeRegions = null;
        // 860,000 us/s against a budget of 600,000: the group of 400,000 leaves 460,000 and 400,000.
        string moved = Pass();
        Check(
            Granted().SequenceEqual([first + 2, first + 3])
                && moved.Contains(
                    "one is over its load budget (860000 us/s) with 3 groups of players"
                ),
            "the group that levels the two nodes best moves, station and ship together:\n" + moved
        );
        Flip();
        string after = Pass() + Pass();
        Check(
            Granted().Length == 0 && Load("one") == 460000 && Load("two") == 400000,
            "then nothing moves any more, and nothing comes back:\n" + after
        );
        // "one" gets busy again: it waits for its load to be measured, then gives the next group.
        places[first] = places[first] with
        {
            LoadUs = 400000,
        };
        string quiet = Pass();
        Check(Granted().Length == 0, "a node that just gave a group waits:\n" + quiet);
        registry.SetHandoverConfig(
            new Dictionary<string, string?>
            {
                ["unit.groupMoves"] = "false",
                ["unit.groupMoveQuietSeconds"] = "0",
            }
        );
        string stopped = Pass() + Pass();
        Check(Granted().Length == 0, "switched off while running, no group moves:\n" + stopped);
        registry.SetHandoverConfig(new Dictionary<string, string?> { ["unit.groupMoves"] = null });
        extraOnTwo = -200000; // room for the group of 160,000 there
        string next = Pass();
        Check(
            Granted().Length == 2 && next.Contains("with 2 groups of players"),
            "switched on again, the next group moves:\n" + next
        );
    }
}
