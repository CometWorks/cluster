using ClusterProtocol;
using PluginSdk.Clustering;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>PluginSdk LocatePointAsync ("locate"): a covering online partition names its ready owner, an offline one
    /// no node, and uncovered space is None. A sphere covers when it touches an envelope. An online partition with no
    /// ready owner is Unavailable, and so is an uncovered answer from an incomplete occupancy or one a partition could
    /// have reached since an old pass, never None; a malformed sphere is Invalid, and lookups over a plugin's budget
    /// are Capacity.</summary>
    private static void TestPluginLocate()
    {
        string directory = Path.Combine(Path.GetTempPath(), "plugin-locate-" + Guid.NewGuid());
        DateTimeOffset now = DateTimeOffset.UtcNow;
        try
        {
            using var registry = new GatewayRegistry(directory, Admission, () => now);
            var first = Register(registry, "node-1", "127.0.0.1:28433", Guid.NewGuid());
            registry.Heartbeat(first.Node, first.Epoch, [], serving: true);
            registry.ClaimPartition(42, first.Node, first.Epoch, 0);
            static PartitionInfo Online(ulong id, double x) =>
                new(
                    id,
                    1,
                    false,
                    new PartitionSphere(x, 0, 0, 10),
                    0,
                    [],
                    MemberSpheres:
                    [
                        [x, 0, 0, 10],
                    ]
                );
            // 42 is node-1's; 43 is reported but has no owner in the registry; 44 and 46 are offline.
            (DateTime, (string, PartitionReport)[]) pass = (
                now.UtcDateTime,
                [
                    (
                        "node-1",
                        new PartitionReport(3000, 1000, [Online(42, 0), Online(43, 100_000)], 0)
                    ),
                ]
            );
            OfflinePartition[] offline =
            [
                new()
                {
                    Partition = 44,
                    X = 50_000,
                    Radius = 10,
                    MemberSpheres =
                    [
                        [50_000, 0, 0, 10],
                    ],
                },
                new()
                {
                    Partition = 46,
                    X = 52_000,
                    Radius = 10,
                    MemberSpheres =
                    [
                        [52_000, 0, 0, 10],
                    ],
                },
            ];
            // The occupancy age seconds after the pass, as the Gateway builds it.
            VoxelResetOccupancy Occupancy(
                double age = 0,
                VoxelResetOccupancy.LivePartition[]? live = null
            ) =>
                VoxelResetOccupancy.Build(
                    now.UtcDateTime.AddSeconds(age),
                    pass,
                    offline,
                    live ?? registry.LivePartitions(),
                    new VoxelResetOccupancy.Memory()
                );
            const double speed = 100;
            PartitionAt.Measured? Found(double x, double radius = 0) =>
                PartitionAt.Best(PartitionAt.Measure(Occupancy(), x, 0, 0, radius), 3000);
            bool Answers(
                double x,
                double age = 0,
                VoxelResetOccupancy.LivePartition[]? live = null
            ) => PluginLocate.Answer(Occupancy(age, live), x, 0, 0, 0, 3000, speed) is not null;
            PluginResult Locate(double x) =>
                registry.LocatePlugin(PluginLocate.Answer(Occupancy(), x, 0, 0, 0, 3000, speed)!);
            string Placement(double x)
            {
                var result = Locate(x);
                return result.Code == PluginResultCode.Success
                    ? System.Text.Encoding.UTF8.GetString(result.Payload)
                    : result.Code.ToString();
            }

            Assert(
                Placement(1_000) == "{\"Coverage\":\"Online\",\"Partition\":42,\"Node\":\"node-1\"}"
            );
            Assert(
                Placement(50_000) == "{\"Coverage\":\"Offline\",\"Partition\":44,\"Node\":null}"
            );
            Assert(Placement(1_000_000) == "{\"Coverage\":\"None\",\"Partition\":0,\"Node\":null}");
            Assert(Placement(100_000) == "Unavailable"); // Covered online, but no ready owner.

            // The radius: 42's envelope ends 4010 m out; a sphere of 100 m at 4100 m touches it.
            Assert(
                Found(4_100)!.Outside(3000) >= 0
                    && Found(4_100, radius: 100) is { Occupant.Id: 42 } touching
                    && touching.Outside(3000) < 0
            );

            // When a lookup may answer. 42's envelope edge is 3000 m from 7010 m and 490 m from 4500 m; 44's covers
            // 46,990 to 53,010 m and 46's 48,990 to 55,010 m; 43's edge is 38,990 m from 57,000 m.
            Assert(Answers(1_000_000)); // Uncovered, complete, fresh.
            // 99 is live with no known position: the space may not be empty.
            Assert(!Answers(1_000_000, live: [.. registry.LivePartitions(), new(99, null, false)]));
            Assert(!Answers(4_500, age: 14)); // 1400 m of reach: past 42's margin.
            Assert(Answers(7_010, age: 20)); // 2000 m of reach, 3000 m away.
            Assert(!Answers(7_010, age: 60)); // 6000 m of reach.
            Assert(Answers(1_000_000, age: 600)); // Far from everything.
            Assert(Answers(1_000, age: 15)); // Covered online, fresh.
            Assert(!Answers(1_000, age: 20)); // 42 may have moved off since.
            Assert(Answers(50_000, age: 60)); // Offline, 43 too far to have come.
            Assert(!Answers(50_000, age: 600)); // 43 may have moved onto 44.
            Assert(Answers(57_000, age: 60)); // Next to 46, which does not move.
            // 99 may cover it.
            Assert(!Answers(50_000, live: [.. registry.LivePartitions(), new(99, null, false)]));
            // Fast: 45, alone at 0 m at 2000 m/s, never covers, but no answer may say nobody simulates it, nor anything
            // it could have reached at its speed: 7010 m is 3000 m past its envelope.
            bool FastAnswers(double x, double age) =>
                PluginLocate.Answer(
                    VoxelResetOccupancy.Build(
                        now.UtcDateTime.AddSeconds(age),
                        (
                            now.UtcDateTime,
                            [
                                (
                                    "node-1",
                                    new PartitionReport(
                                        3000,
                                        1000,
                                        [Online(45, 0) with { Fast = true, FastSpeed = 2000 }],
                                        0
                                    )
                                ),
                            ]
                        ),
                        [],
                        [],
                        new VoxelResetOccupancy.Memory()
                    ),
                    x,
                    0,
                    0,
                    0,
                    3000,
                    speed
                )
                    is not null;
            Assert(!FastAnswers(0, 0) && FastAnswers(7_010, 1) && !FastAnswers(7_010, 2));
            // 47 and 48 are node-1's, but its report left them out: where 47 was last seen is no Online answer, and 48,
            // last seen at 2000 m, does not hide 42 there, which the pass lists.
            var seen = new VoxelResetOccupancy.Memory();
            seen.LastSpheres[47] =
            [
                [20_000, 0, 0, 10],
            ];
            seen.LastSpheres[48] =
            [
                [2_000, 0, 0, 10],
            ];
            PluginLocate.Found? Remembered(double x) =>
                PluginLocate.Answer(
                    VoxelResetOccupancy.Build(
                        now.UtcDateTime,
                        pass,
                        offline,
                        [
                            .. registry.LivePartitions(),
                            new(47, first.Node, false),
                            new(48, first.Node, false),
                        ],
                        seen
                    ),
                    x,
                    0,
                    0,
                    0,
                    3000,
                    speed
                );
            Assert(Remembered(20_000) is null);
            // 23,510 m is 500 m past 47's D, but within the D + m node-1 simulates it with.
            Assert(Remembered(23_510) is null);
            Assert(
                Remembered(2_000) is { Coverage: PluginLocateWire.Coverage.Online, Partition: 42 }
            );
            // A pass that lists nothing yet: an offline row is still near within D + m, for its claim to be checked.
            Assert(
                PluginLocate.Answer(
                    VoxelResetOccupancy.Build(
                        now.UtcDateTime,
                        (now.UtcDateTime, [("node-1", new PartitionReport(3000, 1000, [], 0))]),
                        [
                            new()
                            {
                                Partition = 60,
                                Radius = 10,
                                MemberSpheres =
                                [
                                    [0, 0, 0, 10],
                                ],
                            },
                        ],
                        [],
                        new VoxelResetOccupancy.Memory()
                    ),
                    3_510,
                    0,
                    0,
                    0,
                    3000,
                    speed
                )
                    is { Coverage: PluginLocateWire.Coverage.None, OfflineNear: [60] }
            );
            // 46 claimed by node-1 while its row stays offline (until the node reports it loaded): being simulated,
            // and it covers 50,000 m too, behind 44.
            registry.ClaimPartition(46, first.Node, first.Epoch, 0);
            Assert(Placement(50_000) == "Unavailable");

            // The wire, as the node writes and reads it (PluginLocateWire, shared with the node). The request: what
            // the node sends reads back; anything else is Invalid, within the partitionAt=v1 query's bound.
            byte[] request = PluginLocateWire.Request(1.5, -2_000_000, 3, 25);
            Assert(
                System.Text.Encoding.UTF8.GetString(request)
                    == "{\"X\":1.5,\"Y\":-2000000,\"Z\":3,\"Radius\":25}"
                    && PluginLocateWire.ReadRequest(request) == (1.5, -2_000_000, 3, 25)
            );
            foreach (
                string malformed in new[]
                {
                    "",
                    "null",
                    "[0,0,0]",
                    "{\"X\":0,\"Y\":0}",
                    "{\"X\":0,\"Y\":0,\"Z\":0}",
                    "{\"X\":\"0\",\"Y\":0,\"Z\":0}",
                    "{\"X\":1e999,\"Y\":0,\"Z\":0,\"Radius\":0}",
                    "{\"X\":2e12,\"Y\":0,\"Z\":0,\"Radius\":0}",
                    "{\"X\":0,\"Y\":0,\"Z\":0,\"Radius\":-1}",
                    "{\"X\":0,\"Y\":0,\"Z\":0,\"Radius\":2e12}",
                }
            )
                Assert(
                    PluginLocateWire.ReadRequest(System.Text.Encoding.UTF8.GetBytes(malformed))
                        is null
                );
            // The reply: the Gateway's (above) reads back; any other shape is no answer.
            Assert(
                PluginLocateWire.ReadReply(Locate(1_000).Payload)
                    == (PluginLocateWire.Coverage.Online, 42UL, "node-1")
            );
            Assert(
                PluginLocateWire.ReadReply(Locate(1_000_000).Payload)
                    == (PluginLocateWire.Coverage.None, 0UL, null)
            );
            Assert(
                PluginLocateWire.ReadReply(
                    PluginLocateWire.Reply(PluginLocateWire.Coverage.Offline, 44, null)
                ) == (PluginLocateWire.Coverage.Offline, 44UL, null)
            );
            foreach (
                string malformed in new[]
                {
                    "{\"Coverage\":\"Unknown\",\"Partition\":0,\"Node\":null}",
                    "{\"Coverage\":\"1\",\"Partition\":0,\"Node\":null}",
                    "{\"Coverage\":\"online\",\"Partition\":42,\"Node\":\"node-1\"}",
                    "{\"Coverage\":1,\"Partition\":0,\"Node\":null}",
                    "{\"Coverage\":\"Online\"}",
                    "{\"Coverage\":\"Online\",\"Partition\":42,\"Node\":null}",
                    "{\"Coverage\":\"Online\",\"Partition\":0,\"Node\":\"node-1\"}",
                    "{\"Coverage\":\"Offline\",\"Partition\":44,\"Node\":\"node-1\"}",
                    "{\"Coverage\":\"None\",\"Partition\":7,\"Node\":null}",
                    "garbage",
                    "",
                }
            )
                Assert(
                    PluginLocateWire.ReadReply(System.Text.Encoding.UTF8.GetBytes(malformed))
                        is null
                );

            // Admission, on the registry's clock, which stands still here: a fenced node's lookups cost the plugin's
            // budget nothing, then PerPluginPerSecond lookups and Capacity.
            PluginResultCode Admit(long incarnation) =>
                registry.AdmitLocate(
                    new PluginRequest
                    {
                        Plugin = "admitted",
                        Action = "locate",
                        Node = first.Node,
                        Incarnation = incarnation,
                    }
                );
            for (int i = 0; i <= PluginLocate.PerPluginPerSecond; i++)
                Assert(Admit(first.Epoch + 1) == PluginResultCode.Fenced);
            for (int i = 0; i < PluginLocate.PerPluginPerSecond; i++)
                Assert(Admit(first.Epoch) == PluginResultCode.Success);
            Assert(Admit(first.Epoch) == PluginResultCode.Capacity);
            // The budget: PerPluginPerSecond lookups per plugin and PerSecond in all in each second, then Capacity.
            var budget = new PluginRateWindow(
                PluginLocate.PerPluginPerSecond,
                PluginLocate.PerSecond
            );
            DateTimeOffset second = now;
            for (int i = 0; i < PluginLocate.PerPluginPerSecond; i++)
                Assert(budget.Accept("example", second));
            Assert(!budget.Accept("example", second.AddMilliseconds(900)));
            for (int i = PluginLocate.PerPluginPerSecond; i < PluginLocate.PerSecond; i++)
                Assert(budget.Accept("plugin-" + i, second.AddMilliseconds(900)));
            Assert(!budget.Accept("other", second.AddMilliseconds(900)));
            Assert(budget.Accept("example", second.AddSeconds(1)));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
