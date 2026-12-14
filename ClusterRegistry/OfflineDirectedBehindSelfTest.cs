namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2412 (OfflinePartitions F4): a node whose voxel replica is behind (SE-2326) asks for its directed offline loads
    /// alone. It gets the offline partition a player approaches on it, and nothing a generic recovery would hand out;
    /// a node that has caught up still recovers that. The node's side of it is the P2-OFFLINE-BEHIND-LOAD rig.
    /// </summary>
    private static void TestOfflineDirectedWhileBehind()
    {
        string directory = Directory.CreateTempSubdirectory("gw-selftest-").FullName;
        TextWriter console = Console.Out;
        try
        {
            Console.SetOut(new StringWriter());
            DateTimeOffset now = DateTimeOffset.UnixEpoch;
            using var registry = new GatewayRegistry(
                directory,
                Admission,
                () => now,
                TimeSpan.FromSeconds(10)
            );
            NodeRegistration one = Register(registry, "one", "ep-one", Guid.NewGuid());
            NodeRegistration two = Register(registry, "two", "ep-two", Guid.NewGuid());
            registry.Heartbeat(one.Node, one.Epoch, []);
            registry.Heartbeat(two.Node, two.Epoch, []);
            foreach (ulong partition in new ulong[] { 7, 9 })
            {
                long generation = registry
                    .ClaimPartition(partition, one.Node, one.Epoch, 0)
                    .Generation;
                registry.RegisterSave(
                    new SaveId(partition, generation, 1),
                    one.Node,
                    one.Epoch,
                    SaveKind.Final,
                    1,
                    "final",
                    1,
                    $"one/{partition}-1",
                    "http://one/control"
                );
                if (partition == 7)
                    registry.TakeOffline(
                        new OfflineRequest(
                            7,
                            one.Node,
                            one.Epoch,
                            generation,
                            1,
                            100,
                            0,
                            0,
                            50,
                            [
                                [100, 0, 0, 50],
                            ],
                            [70],
                            1000,
                            "[]",
                            "[]"
                        )
                    );
                else
                    registry.ReleasePartition(9, one.Node, one.Epoch, generation);
            }
            Assert(registry.RecoveryPending());

            // Behind, nothing asked for two: no claim at all, the generic recovery of 9 waits.
            Assert(
                registry.ClaimRecoveries(two.Node, two.Epoch, [], directedOnly: true).Length == 0
            );
            // A player approaches 7 on two: two takes it although its replica is behind.
            Assert(registry.RequestOfflineLoad(7, two.Node, "approach") == "requested:two");
            RecoveryClaim[] directed = registry.ClaimRecoveries(
                two.Node,
                two.Epoch,
                [9],
                directedOnly: true
            );
            Assert(directed.Length == 1 && directed[0].Ownership.Partition == 7);
            Assert(registry.GetPartitionOwner(9).Node == null);
            // 9 was only held back from two: a node that is not behind asks as before and recovers it.
            RecoveryClaim[] generic = registry.ClaimRecoveries(one.Node, one.Epoch, []);
            Assert(generic.Length == 1 && generic[0].Ownership.Partition == 9);
        }
        finally
        {
            Console.SetOut(console);
            Directory.Delete(directory, true);
        }
    }
}
