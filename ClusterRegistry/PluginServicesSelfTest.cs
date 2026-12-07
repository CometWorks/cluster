using System.Text.Json;
using ClusterProtocol;
using PluginSdk.Clustering;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    private static void TestAdmissionDoesNotPauseRelay()
    {
        string root = Path.Combine(Path.GetTempPath(), "relay-admission-" + Guid.NewGuid());
        const System.Reflection.BindingFlags fields =
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        try
        {
            var endpoint = new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 28417);
            using var gateway = new DirectGateway(
                new GatewayOptions(
                    endpoint,
                    endpoint,
                    null,
                    false,
                    null,
                    null,
                    null,
                    root,
                    TimeSpan.FromSeconds(10),
                    Admission,
                    null,
                    []
                )
            );
            var registry = (GatewayRegistry)
                typeof(DirectGateway).GetField("_registry", fields)!.GetValue(gateway)!;
            var paused = typeof(DirectGateway).GetProperty("RelayPaused", fields)!;
            registry.BeginShutdown(false, TimeSpan.FromSeconds(10));
            Assert(!registry.AdmissionOpen);
            Assert(!(bool)paused.GetValue(gateway)!); // Closing admission alone must not freeze existing sessions.
            typeof(DirectGateway).GetField("_paused", fields)!.SetValue(gateway, true);
            Assert((bool)paused.GetValue(gateway)!);
            typeof(DirectGateway).GetField("_paused", fields)!.SetValue(gateway, false);
            var failure = typeof(GatewayRegistry).GetField("_persistenceFailure", fields)!;
            try
            {
                failure.SetValue(registry, new IOException("injected disk failure"));
                Assert((bool)paused.GetValue(gateway)!); // Durable-state failure still pauses every relay.
            }
            finally
            {
                failure.SetValue(registry, null);
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    /// <summary>T-0256 broadcast roster: the ready nodes and the WA, each with a fence that routes to it; a node that is
    /// not serving is left out, and a caller that is not ready is fenced.</summary>
    // The shape of PluginSdk's PluginNodeInfo; the registry carries only the protocol copy, not the SDK.
    private sealed record PluginNodeView(
        string Node,
        long Incarnation,
        string Role,
        OwnerFence Fence
    );

    private static void TestPluginNodes()
    {
        string directory = Path.Combine(Path.GetTempPath(), "plugin-nodes-" + Guid.NewGuid());
        DateTimeOffset now = DateTimeOffset.UtcNow;
        try
        {
            using var registry = new GatewayRegistry(directory, Admission, () => now);
            var wa = registry.RegisterNode(
                Join("wa-1", "127.0.0.1:28430", Guid.NewGuid()) with
                {
                    Role = NodeRole.WA,
                    ControlEndpoint = "http://127.0.0.1:29430",
                }
            );
            var first = Register(registry, "node-1", "127.0.0.1:28431", Guid.NewGuid());
            var idle = Register(registry, "node-2", "127.0.0.1:28432", Guid.NewGuid());
            registry.Heartbeat(wa.Node, wa.Epoch, [], serving: true);
            registry.Heartbeat(first.Node, first.Epoch, [], serving: true);
            registry.Heartbeat(idle.Node, idle.Epoch, [], serving: false);
            var request = new PluginRequest
            {
                Plugin = "example",
                Action = "nodes",
                Node = first.Node,
                Incarnation = first.Epoch,
            };
            var result = registry.PluginOperation(request);
            Assert(result.Code == PluginResultCode.Success);
            var nodes = JsonSerializer.Deserialize<PluginNodeView[]>(result.Payload)!;
            Assert(nodes.Select(n => n.Node).SequenceEqual(new[] { "node-1", "wa-1" }));
            Assert(
                nodes.Single(n => n.Node == "wa-1").Role == "WorldAuthority"
                    && nodes.Single(n => n.Node == "node-1").Role == "Regular"
            );
            foreach (var node in nodes)
            {
                Assert(
                    node.Fence.Target.Kind == PluginTargetKind.Node
                        && node.Fence.Node == node.Node
                        && node.Incarnation == node.Fence.Incarnation
                );
                var message = new PluginMessage
                {
                    Id = Guid.NewGuid(),
                    OperationId = Guid.NewGuid(),
                    Plugin = "example",
                    Topic = "news",
                    Source = first.Node,
                    Incarnation = first.Epoch,
                    Destination = node.Fence,
                };
                Assert(
                    registry.PluginMessageTarget(message, first.Endpoint, out var rejection)?.Node
                        == node.Node
                        && rejection is null
                );
            }
            request.Node = idle.Node;
            request.Incarnation = idle.Epoch;
            Assert(registry.PluginOperation(request).Code == PluginResultCode.Fenced);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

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
            Admin.PartitionAtPosition Found(double x, double radius = 0)
            {
                var occupancy = Occupancy();
                return PartitionAt.Pick(
                    occupancy,
                    PartitionAt.Measure(occupancy, x, 0, 0, radius, 3000),
                    null
                );
            }
            bool Answers(
                double x,
                double age = 0,
                VoxelResetOccupancy.LivePartition[]? live = null
            ) => PluginLocate.Answer(Occupancy(age, live), x, 0, 0, 0, 3000, speed) is not null;
            PluginResult Locate(double x, long? incarnation = null) =>
                registry.LocatePlugin(
                    new PluginRequest
                    {
                        Plugin = "example",
                        Action = "locate",
                        Node = first.Node,
                        Incarnation = incarnation ?? first.Epoch,
                    },
                    PluginLocate.Answer(Occupancy(), x, 0, 0, 0, 3000, speed)!
                );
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
            Assert(Locate(1_000, incarnation: first.Epoch + 1).Code == PluginResultCode.Fenced);

            // The radius: 42's envelope ends 4010 m out; a sphere of 100 m at 4100 m touches it.
            Assert(
                !Found(4_100).Covered
                    && Found(4_100, radius: 100) is { Covered: true, Partition: 42 }
            );

            // When a lookup may answer. 42's envelope edge is 3000 m from 7010 m and 490 m from 4500 m; 44's covers
            // 46,990 to 53,010 m and 46's 48,990 to 55,010 m; 43's edge is 38,990 m from 57,000 m.
            Assert(Answers(1_000_000)); // Uncovered, complete, fresh.
            Assert(!Answers(1_000_000, live: [.. registry.LivePartitions(), new(99, null, false)])); // 99 is live with no known position: the space may not be empty.
            Assert(!Answers(4_500, age: 14)); // 1400 m of reach: past 42's margin.
            Assert(Answers(7_010, age: 20)); // 2000 m of reach, 3000 m away.
            Assert(!Answers(7_010, age: 60)); // 6000 m of reach.
            Assert(Answers(1_000_000, age: 600)); // Far from everything.
            Assert(Answers(1_000, age: 15)); // Covered online, fresh.
            Assert(!Answers(1_000, age: 20)); // 42 may have moved off since.
            Assert(Answers(50_000, age: 60)); // Offline, 43 too far to have come.
            Assert(!Answers(50_000, age: 600)); // 43 may have moved onto 44.
            Assert(Answers(57_000, age: 60)); // Next to 46, which does not move.
            Assert(!Answers(50_000, live: [.. registry.LivePartitions(), new(99, null, false)])); // 99 may cover it.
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
            // 47 is node-1's, but its report left it out: where it was last seen is no Online answer.
            var seen = new VoxelResetOccupancy.Memory();
            seen.LastSpheres[47] =
            [
                [20_000, 0, 0, 10],
            ];
            Assert(
                PluginLocate.Answer(
                    VoxelResetOccupancy.Build(
                        now.UtcDateTime,
                        pass,
                        offline,
                        [.. registry.LivePartitions(), new(47, first.Node, false)],
                        seen
                    ),
                    20_000,
                    0,
                    0,
                    0,
                    3000,
                    speed
                )
                    is null
            );
            // 46 claimed by node-1 while its row stays offline (until the node reports it loaded): being simulated,
            // and it covers 50,000 m too, behind 44.
            registry.ClaimPartition(46, first.Node, first.Epoch, 0);
            Assert(Placement(50_000) == "Unavailable");

            // The wire, as the node writes and reads it (PluginLocateWire, shared with the node). The request: what
            // the node sends reads back; anything else is Invalid, within the partitionAt=v1 query's bound.
            Assert(PluginLocateWire.MaxCoordinate == PartitionAt.MaxCoordinate);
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
            Assert(PluginLocateWire.ReadReply(Locate(1_000).Payload) == ("Online", 42UL, "node-1"));
            Assert(PluginLocateWire.ReadReply(Locate(1_000_000).Payload) == ("None", 0UL, null));
            Assert(
                PluginLocateWire.ReadReply(PluginLocateWire.Offline(44)) == ("Offline", 44UL, null)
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

    private static void TestPluginServices()
    {
        TestAdmissionDoesNotPauseRelay();
        TestPluginNodes();
        TestPluginLocate();
        string directory = Path.Combine(Path.GetTempPath(), "plugin-registry-" + Guid.NewGuid());
        DateTimeOffset now = DateTimeOffset.UtcNow;
        PluginRequest write;
        PluginRequest lifecycle = null!;
        try
        {
            using (var registry = new GatewayRegistry(directory, Admission, () => now))
            {
                var first = Register(registry, "first", "127.0.0.1:28417", Guid.NewGuid());
                registry.Heartbeat(first.Node, first.Epoch, [], serving: true);
                var read = new PluginRequest
                {
                    Plugin = "example",
                    Action = "read",
                    Key = "count",
                    Node = first.Node,
                    Incarnation = first.Epoch,
                };
                var missing = registry.PluginOperation(read);
                Assert(missing.Code == PluginResultCode.NotFound);
                write = new PluginRequest
                {
                    Plugin = read.Plugin,
                    Action = "cas",
                    Key = read.Key,
                    Node = first.Node,
                    Incarnation = first.Epoch,
                    Expected = missing.Record.Version,
                    Payload = [1, 2],
                    SchemaVersion = 1,
                    OperationId = Guid.NewGuid(),
                };
                Assert(registry.PluginOperation(write).Code == PluginResultCode.Success);
                Assert(registry.PluginOperation(write).Record.Version.Revision == 1);
                write.OperationId = Guid.NewGuid();
                Assert(registry.PluginOperation(write).Code == PluginResultCode.Conflict);
                registry.ClaimPartition(42, first.Node, first.Epoch, 0);
                var owner = registry.PluginOperation(
                    new PluginRequest
                    {
                        Plugin = "example",
                        Action = "owner",
                        Node = first.Node,
                        Incarnation = first.Epoch,
                        Target = new PluginTarget
                        {
                            Kind = PluginTargetKind.Partition,
                            Partition = 42,
                        },
                    }
                );
                Assert(owner.Code == PluginResultCode.Success);
                var message = new PluginMessage
                {
                    Id = Guid.NewGuid(),
                    OperationId = Guid.NewGuid(),
                    Plugin = "example",
                    Topic = "echo",
                    Source = first.Node,
                    Incarnation = first.Epoch,
                    Destination = owner.Owner,
                    Payload = [42],
                };
                Assert(
                    registry.PluginMessageTarget(message, first.Endpoint, out var rejection)?.Node
                        == first.Node
                        && rejection is null
                );
                Assert(
                    registry.PluginMessageTarget(message, "127.0.0.1:1", out rejection) == null
                        && rejection is null
                );
                var reply = new PluginMessage
                {
                    Id = message.Id,
                    OperationId = message.OperationId,
                    Plugin = message.Plugin,
                    Topic = message.Topic,
                    Source = first.Node,
                    Incarnation = first.Epoch,
                    Reply = true,
                    Code = PluginResultCode.Success,
                };
                Assert(
                    registry.PluginReplyValid(reply, first.Endpoint, message, out rejection)
                        && rejection is null
                );
                Assert(
                    !registry.PluginReplyValid(reply, "127.0.0.1:1", message, out rejection)
                        && rejection is null
                );
                var originalFence = message.Destination;
                message.Destination = new OwnerFence
                {
                    StoreId = originalFence.StoreId,
                    Target = originalFence.Target,
                    Node = originalFence.Node,
                    Incarnation = originalFence.Incarnation,
                    Generation = originalFence.Generation + 1,
                };
                Assert(
                    registry.PluginMessageTarget(message, first.Endpoint, out rejection) == null
                        && rejection == PluginResultCode.Fenced
                );
                Assert(
                    !registry.PluginReplyValid(reply, first.Endpoint, message, out rejection)
                        && rejection == PluginResultCode.Fenced
                );
                message.Destination = originalFence;
                foreach (
                    var method in new[]
                    {
                        LiteNetLib.DeliveryMethod.ReliableOrdered,
                        LiteNetLib.DeliveryMethod.ReliableUnordered,
                    }
                )
                {
                    var packet = new NodeLinkPacket(
                        NodeLinkMessage.Plugin,
                        0,
                        0,
                        JsonSerializer.SerializeToUtf8Bytes(message),
                        method
                    );
                    var decoded = DirectTransportCodec.DecodeNodeLink(
                        DirectTransportCodec.EncodeNodeLink(packet).CopyData(),
                        method
                    );
                    Assert(
                        decoded.Kind == NodeLinkMessage.Plugin
                            && decoded.Payload.SequenceEqual(packet.Payload)
                    );
                }
                var validation = registry.PluginOperation(
                    new PluginRequest
                    {
                        Plugin = "example",
                        Action = "validate",
                        Node = first.Node,
                        Incarnation = first.Epoch,
                        Fence = owner.Owner,
                    }
                );
                Assert(
                    validation.Code == PluginResultCode.Success
                        && validation.ValidForMilliseconds is > 0 and <= 250
                );
                write.OperationId = Guid.NewGuid();
                write.Key = "owned";
                write.Fence = owner.Owner;
                Assert(registry.PluginOperation(write).Code == PluginResultCode.Success);
                registry.PutNodeSlot(
                    "plugin-slot",
                    "host",
                    NodeRole.Regular,
                    NodeDesiredState.Wanted
                );
                registry.ExecutorHeartbeat(
                    "executor",
                    [new("plugin-slot", "attempt", SpawnState.Ready, first.Node, null)]
                );
                lifecycle = new PluginRequest
                {
                    Plugin = "cluster-lifecycle",
                    Action = "restart",
                    Node = first.Node,
                    Incarnation = first.Epoch,
                    OperationId = Guid.NewGuid(),
                    SaveFirst = false,
                };
                Assert(registry.PluginOperation(lifecycle).Code == PluginResultCode.Unsupported);
                lifecycle.SaveFirst = true;
                Assert(registry.PluginOperation(lifecycle).Code == PluginResultCode.Success);
                Assert(registry.PluginOperation(lifecycle).Code == PluginResultCode.Success); // Lost ack after node closure.
                lifecycle.Action = "stop";
                Assert(registry.PluginOperation(lifecycle).Code == PluginResultCode.Conflict);
                lifecycle.Action = "restart";
                Assert(registry.PluginOperation(write).Code == PluginResultCode.Fenced);
                Assert(
                    registry.PluginMessageTarget(message, first.Endpoint, out rejection) == null
                        && rejection == PluginResultCode.Fenced
                );
            }
            using var recovered = new GatewayRegistry(directory, Admission, () => now);
            Assert(recovered.PluginOperation(lifecycle).Code == PluginResultCode.Success);
            var second = Register(recovered, "second", "127.0.0.1:28418", Guid.NewGuid());
            recovered.Heartbeat(second.Node, second.Epoch, [], serving: true);
            var result = recovered.PluginOperation(
                new PluginRequest
                {
                    Plugin = "example",
                    Key = "count",
                    Action = "read",
                    Node = second.Node,
                    Incarnation = second.Epoch,
                }
            );
            Assert(
                result.Code == PluginResultCode.Success
                    && result.Record.Payload.SequenceEqual(new byte[] { 1, 2 })
            );
            Assert(result.Record.Version.StoreId == write.Expected.StoreId);
            write.Node = second.Node;
            write.Incarnation = second.Epoch;
            Assert(recovered.PluginOperation(write).Code == PluginResultCode.Success); // Durable outcome survives old owner's fence.
            write.OperationId = Guid.NewGuid();
            Assert(recovered.PluginOperation(write).Code == PluginResultCode.Fenced); // New writes cannot reuse the old fence.
            now = now.AddHours(1);
            Assert(
                recovered
                    .PluginOperation(
                        new PluginRequest
                        {
                            Plugin = "example",
                            Action = "read",
                            Key = "count",
                            Node = second.Node,
                            Incarnation = second.Epoch,
                        }
                    )
                    .Code == PluginResultCode.Fenced
            );
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
