namespace ClusterRegistry;

internal static partial class SelfTest
{
    // December 14 claim order and loaded member counts. Later client counts and costs
    // stand in for demand. 239841 had merged into 239925 by then, so add no extra cost.
    private static void TestJoinReservations()
    {
        (ulong Id, int Members, int Clients, long Cost)[] joins =
        [
            (222312, 14, 1, 113530),
            (239635, 19, 3, 115349),
            (239898, 12, 4, 75082),
            (239782, 15, 4, 102033),
            (239786, 1, 1, 9300),
            (239741, 15, 3, 99328),
            (239925, 18, 7, 163907),
            (239900, 1, 1, 9263),
            (239841, 1, 1, 0),
            (239866, 190, 3, 272640),
            (239630, 17, 3, 46338),
        ];
        long Replay(bool reserve, bool cold)
        {
            string directory = Directory.CreateTempSubdirectory("gw-selftest-").FullName;
            TextWriter console = Console.Out;
            try
            {
                using var trace = new StringWriter();
                Console.SetOut(trace);
                using var registry = new GatewayRegistry(
                    directory,
                    Admission,
                    () => DateTimeOffset.UnixEpoch
                );
                NodeRegistration[] nodes =
                [
                    .. Enumerable
                        .Range(0, 7)
                        .Select(i => Register(registry, $"n{i}", $"ep-{i}", Guid.NewGuid())),
                ];
                registry.SetNodeSpare("n6", true);
                foreach (var n in nodes)
                    registry.Heartbeat(n.Node, n.Epoch, []);
                void Recover(int i, ulong id, int members)
                {
                    var n = nodes[i];
                    var owner = registry.ClaimPartition(id, n.Node, n.Epoch, 0);
                    registry.Heartbeat(n.Node, n.Epoch, [new(id, owner.Generation, members)]);
                }
                // Three of 35 releases were reaped. The other 32 loaded with zero members
                // before nodes 5 and 3 began serving. Each counted as one partition.
                ulong next = 1;
                foreach (int i in new[] { 0, 1, 2, 4 })
                    for (int j = 0; j < 8; j++)
                        Recover(i, next++, 0);

                NodeRegistration source = nodes[0];
                if (reserve)
                    registry.JoinReports = () =>
                        [
                            (
                                source.Node,
                                new PartitionReport(
                                    3000,
                                    1000,
                                    [
                                        .. joins.Select(j => new PartitionInfo(
                                            j.Id,
                                            j.Members,
                                            true,
                                            new(0, 0, 0, 1),
                                            0,
                                            [],
                                            SimLoadUs: cold ? 0 : j.Cost
                                        )),
                                    ],
                                    0,
                                    SimLoadSupported: true
                                )
                            ),
                        ];
                foreach (
                    var (id, members, clients, _) in joins
                        .Append((999UL, 1, 1, 0L))
                        .Append((998UL, 1, 1, 0L))
                        .Append((997UL, 1, 1, 0L))
                        .Append((996UL, 1, 1, 0L))
                )
                {
                    long generation = registry
                        .ClaimPartition(id, source.Node, source.Epoch, 0)
                        .Generation;
                    for (int c = 0; c < clients; c++)
                        registry.SetCharacterHome(
                            id * 10 + (ulong)c,
                            1,
                            (long)id,
                            id,
                            source.Node,
                            source.Epoch,
                            generation,
                            0,
                            0
                        );
                    registry.RegisterSave(
                        new SaveId(id, generation, 1),
                        source.Node,
                        source.Epoch,
                        SaveKind.Final,
                        1,
                        "final",
                        1,
                        $"one/{id}-1",
                        "http://one/control"
                    );
                    registry.TakeOffline(
                        new OfflineRequest(
                            id,
                            source.Node,
                            source.Epoch,
                            generation,
                            1,
                            100,
                            0,
                            0,
                            50,
                            [
                                [100, 0, 0, 50],
                            ],
                            [.. Enumerable.Range(0, members).Select(x => (long)id + x)],
                            1000,
                            "[]",
                            "[]"
                        )
                    );
                }
                Assert(
                    registry.OfflineRow(222312)?.LastSimLoadUs == (reserve && !cold ? 113530 : 0)
                );
                if (reserve)
                    registry.JoinReports = () => [];
                long[] costs = new long[7],
                    projected = new long[7],
                    weights = new long[7];
                void Approach(int i, ulong id, int members)
                {
                    Recover(i, id, members);
                    projected[i] += members;
                    weights[i] += members;
                }
                List<int> chosen = [];
                foreach (var (id, members, clients, cost) in joins)
                {
                    // Approach claims on 0, then on 3, 1 and 2, occurred between join bursts.
                    if (id == 239635)
                        Approach(0, 239803, 1);
                    if (id == 239841)
                    {
                        Approach(3, 239911, 1);
                        Approach(1, 239145, 1);
                        Approach(2, 212996, 14);
                    }
                    foreach (var n in nodes)
                        registry.Heartbeat(
                            n.Node,
                            n.Epoch,
                            [],
                            projectedLoad: projected[int.Parse(n.Node[1..])]
                        );
                    for (int c = 0; c < clients; c++)
                    {
                        Assert(registry.PendingHomeRecovery(id * 10 + (ulong)c));
                        Assert(registry.PendingHomeRecovery(id * 10 + (ulong)c));
                    }
                    string reply = registry.RequestOfflineLoad(id, null, "join");
                    Assert(registry.RequestOfflineLoad(id, null, "join") == reply);
                    int target = int.Parse(reply["requested:n".Length..]);
                    Assert(target != 6);
                    chosen.Add(target);
                    costs[target] += cost;
                    weights[target] += members;
                    if (id == 239786)
                        weights[chosen[0]] += 39; // Grid count on 3 grew from 31 to 70 between bursts.
                    if (id is 239635 or 239741)
                        continue; // two concurrent pairs
                    weights.CopyTo(projected, 0);
                    foreach (var n in nodes.Take(6))
                        registry.ClaimRecoveries(n.Node, n.Epoch, [], directedOnly: true);
                }
                registry.SetNodeSpare("n6", false);
                registry.HeavyNodes = () => ["n6"];
                registry.DrainingNodes = () => ["n3"];
                Assert(registry.RequestOfflineLoad(999, null, "join") != "requested:n6");
                registry.HeavyNodes = null;
                registry.DrainingNodes = null;
                if (reserve && !cold)
                {
                    var generation = registry.GetPartitionOwner(222312).Generation;
                    registry.Heartbeat(
                        "n3",
                        nodes[3].Epoch,
                        [new(222312, generation, 14)],
                        projectedLoad: 15
                    );
                    Assert(registry.OfflineRow(222312) == null);
                    trace.GetStringBuilder().Clear();
                }
                Assert(registry.RequestOfflineLoad(998, null, "join") == "requested:n6");
                Assert(registry.RequestOfflineLoad(997, "n6", "approach") == "requested:n6");
                Assert(registry.RequestOfflineLoad(999, null, "join") != "requested:n6");
                if (reserve && !cold)
                {
                    // The heartbeat dropped the offline row. Until the first report n3
                    // pays for 14 members and one approach, then just measured work plus the approach.
                    Assert(trace.ToString().Split().Contains("n3=2/15/15000"));
                    var info = new PartitionInfo(
                        222312,
                        14,
                        true,
                        new(0, 0, 0, 1),
                        0,
                        [2223120],
                        SimLoadUs: 11000
                    );
                    registry.JoinReports = () =>
                        [
                            (
                                "n3",
                                new PartitionReport(3000, 1000, [info], 0, SimLoadSupported: true)
                            ),
                        ];
                    trace.GetStringBuilder().Clear();
                    registry.RequestOfflineLoad(996, null, "join");
                    Assert(trace.ToString().Split().Contains("n3=2/15/12000"));
                }
                if (!reserve)
                    Assert(chosen.SequenceEqual(new[] { 3, 5, 5, 3, 3, 5, 5, 3, 5, 5, 3 }));
                else if (cold)
                    Assert(chosen.SequenceEqual(new[] { 3, 5, 1, 2, 4, 0, 3, 4, 4, 5, 4 }));
                else
                    Assert(chosen.SequenceEqual(new[] { 3, 5, 1, 2, 4, 0, 4, 1, 1, 1, 0 }));
                console.WriteLine(
                    $"reserve={reserve} cold={cold} targets={string.Join(",", chosen)} peak={costs.Max()}"
                );
                return costs.Max();
            }
            finally
            {
                Console.SetOut(console);
                Directory.Delete(directory, true);
            }
        }
        Assert(GatewayRegistry.JoinWork(0, 17, 0) == 17000);
        Assert(GatewayRegistry.JoinWork(250000, 17, 4) == 250000);
        Assert(GatewayRegistry.JoinWork(9000, 17, 4) == 40000);
        long baseline = Replay(false, true);
        Assert(Replay(true, true) < baseline);
        Assert(Replay(true, false) < baseline);
    }
}
