using System.Text.Json;
using ClusterPlugin;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2445: the World Authority refuses voxel journal entries of an epoch the Registry has as Dead, from the node
    /// rows as <c>/registry/nodes</c> serves them. Before the fix nothing named the writer: a node behind a cut that
    /// outlived its window sent its outbox when the link returned, and a process restarted on the same data root
    /// replayed the Dead epoch's entries as its own. A restart has to keep the Dead epoch known (DeadEpoch), a clean
    /// stop must not refuse its leftovers, and entries without an epoch (0.3.5x) pass as before.
    /// </summary>
    private static void TestVoxelEpochFence()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("voxel-epoch-fence: " + what);
        }
        string directory = Directory.CreateTempSubdirectory("gw-selftest-").FullName;
        try
        {
            DateTimeOffset now = DateTimeOffset.UnixEpoch + TimeSpan.FromDays(400);
            using var registry = new GatewayRegistry(
                directory,
                Admission,
                () => now,
                TimeSpan.FromSeconds(10)
            );
            long milliseconds = 0;
            var fence = new VoxelEpochFence(
                () =>
                    VoxelEpochFence.Parse(
                        JsonSerializer.SerializeToElement(
                            registry.Nodes(),
                            DirectGateway.RedactingJson
                        )
                    ),
                () => milliseconds
            );
            bool Refuses(string node, long epoch)
            {
                milliseconds += 1000; // a fresh read of the rows
                return fence.Refuses(node, epoch);
            }
            NodeRegistration m1 = registry.RegisterNode(Join("m1", "m1-ep", Guid.NewGuid()));
            NodeRegistration r1 = registry.RegisterNode(Join("r1", "r1-ep", Guid.NewGuid()));
            Check(!Refuses("r1", r1.Epoch), "a live epoch's entries are accepted");
            now += TimeSpan.FromSeconds(15); // r1 stops heartbeating (behind a cut, or hung)
            registry.Heartbeat(m1.Node, m1.Epoch, []);
            registry.ExpireLeases();
            Check(
                registry.Nodes().Single(x => x.Node == "r1").State == NodeState.Dead,
                "r1 is Dead"
            );
            Check(
                Refuses("r1", r1.Epoch),
                "the link returns: the Dead epoch's entries are refused"
            );
            Check(
                !Refuses("r1", 0) && !Refuses(null, r1.Epoch),
                "an entry without a writer (0.3.5x) is accepted"
            );
            NodeRegistration r1b = registry.RegisterNode(Join("r1", "r1-ep", Guid.NewGuid()));
            Check(
                r1b.Epoch == r1.Epoch + 1 && r1b.DeadEpoch == r1.Epoch,
                $"the restart keeps the Dead epoch known: epoch {r1b.Epoch} DeadEpoch {r1b.DeadEpoch}"
            );
            Check(
                Refuses("r1", r1.Epoch),
                "a restarted process replays the Dead epoch's entries: refused"
            );
            Check(!Refuses("r1", r1b.Epoch), "the restarted epoch's own entries are accepted");
            registry.Heartbeat(r1b.Node, r1b.Epoch, []);
            registry.CloseNode(r1b.Node, r1b.Epoch);
            NodeRegistration r1c = registry.RegisterNode(Join("r1", "r1-ep", Guid.NewGuid()));
            Check(
                !Refuses("r1", r1b.Epoch) && r1c.DeadEpoch == r1.Epoch,
                "a clean stop's leftovers are accepted after the next start: DeadEpoch "
                    + r1c.DeadEpoch
            );
            NodeRegistration r1d = registry.RegisterNode(Join("r1", "r1-ep", Guid.NewGuid()));
            Check(
                r1d.DeadEpoch == r1c.Epoch && Refuses("r1", r1c.Epoch),
                "an epoch replaced while live (a crash and a quick restart) counts as Dead"
            );
            Check(!Refuses("unknown", 1), "a node the Registry does not list is accepted");
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
