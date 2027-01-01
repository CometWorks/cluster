namespace ClusterRegistry;

/// <summary>SE-3439: a start divides the units that were loaded at the stop over the regular nodes of their region,
/// instead of giving all of them to the first one that registers.</summary>
internal static partial class SelfTest
{
    private static void TestStartSplit()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("start-split: " + what);
        }
        static StartSplit.Item At(long unit, string home, double x, double load) =>
            new(unit, home, [x, 0, 0, 50], load, 1000);
        static string Nodes(Dictionary<long, string> plan) =>
            string.Join(" ", plan.OrderBy(x => x.Key).Select(x => $"{x.Key}:{x.Value}"));
        string[] abc = ["a", "b", "c"];

        // Everything was on one node, 10 km apart: an equal share for each.
        var plan = StartSplit.Plan(
            [.. Enumerable.Range(1, 9).Select(i => At(i, "a", i * 10000, 50000))],
            abc,
            500
        );
        Check(
            plan.Count == 9 && plan.GroupBy(x => x.Value).All(x => x.Count() == 3),
            "nine equal units on three nodes: " + Nodes(plan)
        );
        // A chain of three within 500 m of each other, by their surfaces, stays whole, whoever had them.
        plan = StartSplit.Plan(
            [
                At(1, "a", 0, 90000),
                At(2, "b", 590, 90000),
                At(3, "c", 1180, 90000),
                At(4, "a", 90000, 90000),
                At(5, "a", 1890, 90000),
            ],
            abc,
            500
        );
        Check(
            plan[1] == plan[2] && plan[2] == plan[3] && plan[4] != plan[1] && plan[5] != plan[1],
            "units in contact range stay together: " + Nodes(plan)
        );
        // What was balanced goes back to where it was; the units of a node that isn't there any more go where room is.
        plan = StartSplit.Plan(
            [
                At(1, "c", 0, 100000),
                At(2, "a", 10000, 100000),
                At(3, "gone", 20000, 90000),
                new(4, "c", [30000, 0, 0, 50], 1000, 10),
            ],
            abc,
            500
        );
        Check(
            Nodes(plan) == "1:c 2:a 3:b 4:c",
            "each goes back where it was while that node has room: " + Nodes(plan)
        );
        // Large units that cost little while they run are divided, too: a start has to load them.
        plan = StartSplit.Plan(
            [
                .. Enumerable
                    .Range(1, 6)
                    .Select(i => new StartSplit.Item(i, "a", [i * 10000, 0, 0, 50], 10, 900000)),
                .. Enumerable.Range(7, 3).Select(i => At(i, "a", i * 10000, 100000)),
            ],
            abc,
            500
        );
        Check(
            plan.GroupBy(x => x.Value)
                .All(x => x.Count(u => u.Key <= 6) == 2 && x.Count(u => u.Key > 6) == 1),
            "two of the large and one of the expensive units on each node: " + Nodes(plan)
        );
        // Saves of an older version: no place, no load. What was on one node stays together, by the size of the saves.
        plan = StartSplit.Plan(
            [
                new(1, "a", null, 0, 500),
                new(2, "a", null, 0, 500),
                new(3, "x", null, 0, 900),
                new(4, "y", null, 0, 800),
            ],
            abc,
            500
        );
        Check(
            plan[1] == "a"
                && plan[2] == "a"
                && plan[3] != "a"
                && plan[4] != "a"
                && plan[3] != plan[4],
            "units without a known place stay with their node's: " + Nodes(plan)
        );

        // The Registry. Units 1 and 2 are 300 m apart, the others far away; all on "one" at the stop. "three" is the spare.
        const int Units = 6;
        static long Unit(int i) => 9900 + i;
        static ulong Player(int i) => (ulong)(76561190000000000 + i);
        UnitBed Stopped(string split = "true")
        {
            var bed = new UnitBed();
            GatewayRegistry registry = bed.Registry;
            registry.SetHandoverConfig(
                new Dictionary<string, string?>
                {
                    ["unit.startWaitSeconds"] = "30",
                    ["unit.startSplit"] = split,
                }
            );
            registry.SetNodeSpare("three", true);
            foreach (string node in new[] { "one", "two", "three" })
                registry.PutNodeSlot(node, "host", NodeRole.Regular, NodeDesiredState.Wanted);
            for (int i = 1; i <= Units; i++)
            {
                registry.CreateUnit(Unit(i), "one");
                bed.Beat(
                    "one",
                    new UnitReport(
                        Unit(i),
                        UnitReport.Sim,
                        1,
                        Place: new UnitPlace(
                            i == 2 ? 10300 : i * 10000,
                            0,
                            0,
                            10,
                            false,
                            LoadUs: 100000
                        )
                    )
                );
                Check(
                    registry.SaveUnit(
                        Unit(i),
                        "one",
                        bed.Nodes["one"].Epoch,
                        9,
                        DateTime.UtcNow.Ticks,
                        1,
                        [1]
                    ),
                    "saved"
                );
            }
            // A player on foot 100 m beside each unit.
            registry.ReportCharacters(
                "one",
                bed.Nodes["one"].Epoch,
                [
                    .. Enumerable
                        .Range(1, Units)
                        .Select(i => new CharacterUnitReport(
                            Player(i),
                            i,
                            5000 + i,
                            0,
                            true,
                            false,
                            false,
                            bed.NowMs,
                            i == 2 ? 10300 : i * 10000,
                            100,
                            0,
                            0,
                            false,
                            Body: "body"
                        )),
                ]
            );
            return bed;
        }
        void Restart(UnitBed bed)
        {
            bed.Reopen();
            bed.Nodes.Clear();
            bed.Pass(TimeSpan.FromSeconds(11));
            bed.Registry.ExpireLeases();
        }
        void Start(UnitBed bed, string node)
        {
            bed.Nodes[node] = Register(bed.Registry, node, "ep-" + node, Guid.NewGuid());
            bed.Pass(TimeSpan.FromSeconds(1.1));
            bed.Registry.ExpireLeases();
        }
        string Owners(UnitBed bed) =>
            string.Join(
                " ",
                Enumerable
                    .Range(1, Units)
                    .Select(i =>
                        bed.Registry.UnitOwner(Unit(i)) is { } row
                        && bed.Nodes.TryGetValue(row.Owner.Node, out NodeRegistration? node)
                        && node.Epoch == row.Owner.Epoch
                            ? row.Owner.Node
                            : "none"
                    )
            );
        const string None = "none none none none none none";

        using (UnitBed bed = Stopped())
        {
            Restart(bed);
            Start(bed, "three");
            Start(bed, "one");
            Check(Owners(bed) == None, "the units wait for the second node: " + Owners(bed));
            Start(bed, "two");
            string[] owners = Owners(bed).Split(' ');
            Check(
                owners.Count(x => x == "one") == 3
                    && owners.Count(x => x == "two") == 3
                    && owners[0] == owners[1],
                "half of them on each node, 1 and 2 together: " + Owners(bed)
            );
            long[] epochs =
            [
                .. Enumerable.Range(1, Units).Select(i => bed.Registry.UnitOwner(Unit(i))!.Epoch),
            ];
            bed.Pass(TimeSpan.FromSeconds(40));
            bed.Registry.ExpireLeases();
            Check(
                Owners(bed) == string.Join(" ", owners)
                    && epochs.SequenceEqual(
                        Enumerable
                            .Range(1, Units)
                            .Select(i => bed.Registry.UnitOwner(Unit(i))!.Epoch)
                    ),
                "a later sweep changes no owner: " + Owners(bed)
            );
        }
        // The players on foot join while one of the nodes doesn't serve yet. Those beside a unit of the other node load with
        // it, and the rest wait for theirs, for character.joinBuildSeconds at most.
        foreach (string slow in new[] { "one", "two" })
        foreach (bool comes in new[] { true, false })
        {
            using UnitBed bed = Stopped();
            Restart(bed);
            Start(bed, "one");
            Start(bed, "two");
            string[] owners = Owners(bed).Split(' ');
            bool serves = false;
            void Beat()
            {
                bed.Pass(TimeSpan.FromSeconds(3));
                foreach (string node in new[] { "one", "two" })
                    if (node == slow && !serves)
                        bed.Registry.Heartbeat(node, bed.Nodes[node].Epoch, serving: false);
                    else
                        bed.Beat(
                            node,
                            [
                                .. Enumerable
                                    .Range(1, Units)
                                    .Where(i => owners[i - 1] == node)
                                    .Select(i => new UnitReport(
                                        Unit(i),
                                        UnitReport.Sim,
                                        bed.Registry.UnitOwner(Unit(i))!.Epoch,
                                        Place: new UnitPlace(i * 10000, 0, 0, 10, false)
                                    )),
                            ]
                        );
            }
            string last = "";
            string Loads()
            {
                for (int join = 0; join < 4; join++)
                {
                    Beat();
                    for (int i = 1; i <= Units; i++)
                        try
                        {
                            bed.Registry.ResolveClientRoute(Player(i));
                        }
                        catch (RegistryBusyException busy)
                        {
                            last = busy.Message;
                        }
                }
                return string.Join(
                    " ",
                    bed.Registry.CharacterLoadsDue()
                        .OrderBy(x => x.Client)
                        .Select(x => $"{x.Client - Player(0)}:{x.Node}")
                );
            }
            string Expected(Func<string, bool> of, string? on = null) =>
                string.Join(
                    " ",
                    Enumerable
                        .Range(1, Units)
                        .Where(i => of(owners[i - 1]))
                        .Select(i => $"{i}:{on ?? owners[i - 1]}")
                );
            bed.Pass(GatewayRegistry.CharacterLostNodeHold);
            string loads = Loads();
            Check(
                loads == Expected(node => node != slow),
                $"{slow} doesn't serve: only the players beside the other node's units load: {loads} ({last})"
            );
            serves = comes;
            if (!comes)
                bed.Pass(TimeSpan.FromSeconds(60));
            loads = Loads();
            Check(
                loads
                    == Expected(
                        node => node == slow,
                        comes ? null
                            : slow == "one" ? "two"
                            : "one"
                    ),
                $"{slow} {(comes ? "serves: the others load there" : "never serves: the others load elsewhere")}: {loads} ({last})"
            );
        }
        // An undock right before an unclean stop: both parts have a place, and the old one its load.
        using (UnitBed bed = Stopped())
        {
            bed.Registry.RegroupUnits(
                "one",
                bed.Nodes["one"].Epoch,
                new UnitRegroup(
                    [
                        new(
                            Unit(1),
                            1,
                            DateTime.UtcNow.Ticks,
                            DateTime.UtcNow.Ticks,
                            1,
                            "AQ==",
                            [Unit(1)]
                        ),
                        new(
                            9950,
                            0,
                            DateTime.UtcNow.Ticks,
                            DateTime.UtcNow.Ticks,
                            1,
                            "AQ==",
                            [Unit(1)]
                        ),
                    ],
                    []
                )
            );
            Check(
                bed.Registry.UnitSaveOf(Unit(1)) is { Place: [10000, 0, 0, 10], LoadUs: 100000 }
                    && bed.Registry.UnitSaveOf(9950) is { Place: [10000, 0, 0, 10], LoadUs: 0 },
                "the saves of a regroup have a place"
            );
        }
        // The second node never comes: the deadline.
        using (UnitBed bed = Stopped())
        {
            Restart(bed);
            Start(bed, "one");
            bed.Pass(TimeSpan.FromSeconds(20));
            bed.Registry.ExpireLeases();
            Check(Owners(bed) == None, "the units wait until the deadline: " + Owners(bed));
            bed.Pass(TimeSpan.FromSeconds(10));
            bed.Registry.ExpireLeases();
            Check(
                Owners(bed) == "one one one one one one",
                "after the deadline the nodes that came take them: " + Owners(bed)
            );
        }
        // Only the Gateway restarted and node "one" is gone: no start, so nothing waits for it.
        using (UnitBed bed = Stopped())
        {
            bed.Reopen();
            bed.Nodes.Remove("one");
            bed.Pass(TimeSpan.FromSeconds(11));
            bed.Registry.ExpireLeases();
            Check(
                !Owners(bed).Contains("none"),
                "the nodes that kept running take them at once: " + Owners(bed)
            );
        }
        // The switch: the first regular node gets everything, as before.
        using (UnitBed bed = Stopped(split: "false"))
        {
            Restart(bed);
            Start(bed, "one");
            Check(Owners(bed) == "one one one one one one", "switched off: " + Owners(bed));
        }
    }
}
