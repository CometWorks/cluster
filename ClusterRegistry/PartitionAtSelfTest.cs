using System.Text.Json;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// partitionAt=v1: the partition at a position. Cover is the envelope D + m around the member spheres, not the
    /// bounding sphere; a node without member spheres falls back to it; an online partition wins over a nearer offline
    /// one; an offline one covers within D, not D + m; an offline row the pass lists counts as online; with nothing covering, the nearest is reported uncovered.
    /// </summary>
    private static void TestPartitionAt()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("partition-at: " + what);
        }
        DateTime at = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        static PartitionInfo Online(ulong id, PartitionSphere sphere, params double[][] members) =>
            new(id, 1, false, sphere, 0, [], MemberSpheres: members.Length > 0 ? members : null);
        static PartitionReport Report(double margin, params PartitionInfo[] partitions) =>
            new(3000, margin, partitions, 0);
        static OfflinePartition Offline(ulong id, params double[] member) =>
            new()
            {
                Partition = id,
                X = member[0],
                Y = member[1],
                Z = member[2],
                Radius = member[3],
                MemberSpheres = [member],
            };
        Admin.PartitionAtPosition Locate(
            double x,
            (string, PartitionReport)[] reports,
            params OfflinePartition[] offline
        ) => PartitionAt.Locate(x, 0, 0, at.AddSeconds(2.04), (at, reports), offline, 3000);

        // Two members 20 km apart: the bounding sphere holds the midpoint, the envelope (3000 + 1000) does not.
        PartitionInfo spread = Online(
            7,
            new PartitionSphere(10_000, 0, 0, 10_010),
            [0, 0, 0, 10, 50, 1, 0, 0],
            [20_000, 0, 0, 10]
        );
        (string, PartitionReport)[] pass = [("node-1", Report(1000, spread))];
        Check(
            Locate(3_000, pass)
                is {
                    Covered: true,
                    Partition: 7,
                    Offline: false,
                    Node: "node-1",
                    Distance: -1010,
                    Envelope: 4000,
                    AgeSeconds: 2,
                },
            "within the envelope of a member, its speed and velocity ignored"
        );
        Check(
            Locate(10_000, pass) is { Covered: false, Partition: 7, Distance: 5990 },
            "inside the bounding sphere but beyond every member's envelope: nearest, uncovered"
        );

        // A node that predates member spheres is judged by the bounding sphere.
        Check(
            Locate(5_000, [("node-2", Report(500, Online(8, new PartitionSphere(0, 0, 0, 2_000))))])
                is { Covered: true, Partition: 8, Distance: -500, Envelope: 3500 },
            "a report without member spheres"
        );

        // Online covering beats a nearer offline one; an offline one covers within the sync distance D alone.
        PartitionReport near = Report(
            1000,
            Online(9, new PartitionSphere(0, 0, 0, 10), [0, 0, 0, 10])
        );
        PartitionReport far = Report(
            200,
            Online(10, new PartitionSphere(50_000, 0, 0, 10), [50_000, 0, 0, 10])
        );
        OfflinePartition parked = Offline(11, 3_500, 0, 0, 100);
        Check(
            Locate(3_000, [("node-1", near), ("node-2", far)], parked)
                is { Covered: true, Partition: 9, Node: "node-1" },
            "an online partition covering the point wins over a nearer offline one"
        );
        Check(
            Locate(6_000, [("node-1", near), ("node-2", far)], parked)
                is {
                    Covered: true,
                    Partition: 11,
                    Offline: true,
                    Node: null,
                    Distance: -600,
                    Envelope: 3000,
                },
            "only an offline partition covers: it is reported, without a node"
        );
        Check(
            Locate(
                6_000,
                [
                    ("node-1", near),
                    (
                        "node-2",
                        far with
                        {
                            Partitions =
                            [
                                .. far.Partitions,
                                Online(
                                    11,
                                    new PartitionSphere(3_500, 0, 0, 100),
                                    [3_500, 0, 0, 100]
                                ),
                            ],
                        }
                    ),
                ],
                parked
            )
                is { Partition: 11, Offline: false, Node: "node-2", Envelope: 3200 },
            "an offline row the pass lists is mid-load: online, on its reporting node"
        );
        Check(
            Locate(30_000, [("node-1", near), ("node-2", far)], parked)
                is { Covered: false, Partition: 10, Node: "node-2", Distance: 16_790 },
            "nothing covers: the nearest by distance to its envelope"
        );
        Check(
            Locate(3_004, [], Offline(12, 0, 0, 0, 5))
                is { Covered: true, Partition: 12, Distance: -1, Envelope: 3000 }
                && Locate(3_006, [], Offline(12, 0, 0, 0, 5)) is { Covered: false, Distance: 1 },
            "no reporting node: an offline row still covers within D"
        );
        Check(
            Locate(0, []) is { Covered: false, Partition: null, Node: null, Distance: null },
            "no partition at all"
        );

        string json = JsonSerializer.Serialize(
            Locate(3_000, pass),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)
        );
        Check(
            json
                == "{\"covered\":true,\"partition\":7,\"offline\":false,\"node\":\"node-1\",\"distance\":-1010,\"envelope\":4000,\"ageSeconds\":2}",
            "wire shape " + json
        );
    }
}
