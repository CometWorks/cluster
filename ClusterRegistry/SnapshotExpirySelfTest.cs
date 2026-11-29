namespace ClusterRegistry;

/// <summary>SE-2054 (SnapshotExpiry.cs): old snapshots expire, and the saves only they named are deleted.</summary>
internal static partial class SelfTest
{
    private static void TestSnapshotExpiry()
    {
        string directory = Directory.CreateTempSubdirectory("gw-selftest-").FullName;
        try
        {
            DateTimeOffset now = DateTimeOffset.UnixEpoch;
            string[] expected;
            using (
                var registry = new GatewayRegistry(
                    directory,
                    Admission,
                    () => now,
                    TimeSpan.FromSeconds(600)
                )
            )
            {
                NodeRegistration one = Register(registry, "one", "ep1", Guid.NewGuid());
                ulong partition = registry.AllocatePartitionIds(one.Node, one.Epoch, 1)[0];
                registry.ClaimPartition(partition, one.Node, one.Epoch, 0);
                long generation = registry
                    .Partitions()
                    .Single(x => x.Partition == partition)
                    .Generation;
                SaveId Save(int time)
                {
                    int sequence = time + 1;
                    var id = new SaveId(partition, generation, sequence);
                    registry.RegisterSave(
                        id,
                        one.Node,
                        one.Epoch,
                        SaveKind.Periodic,
                        1,
                        $"c{sequence}",
                        time,
                        $"one/{sequence}",
                        "http://one"
                    );
                    return id;
                }
                // A clean shutdown, ten clean save-alls, then four dirty ones; each names the save of its time.
                registry.CreateSnapshot("shutdown", SnapshotKind.CleanShutdown, 0, [Save(0)], []);
                for (int i = 1; i <= 14; i++)
                    registry.CreateSnapshot(
                        "save-all-" + i,
                        SnapshotKind.Online,
                        i,
                        [Save(i)],
                        i > 10 ? ["partition:" + partition] : []
                    );

                DeleteDirective[] deletes = registry.PlanRetention();

                // Kept: the 4 newest, the newest clean shutdown, the newest snapshot without dirty entries.
                expected =
                [
                    "save-all-14",
                    "save-all-13",
                    "save-all-12",
                    "save-all-11",
                    "save-all-10",
                    "shutdown",
                ];
                Assert(registry.AdminSnapshots().Select(x => x.SnapshotId).SequenceEqual(expected));
                // The saves only the expired snapshots named (times 1-9) go; the kept snapshots' saves stay.
                Assert(
                    deletes
                        .Select(x => x.SaveId.Sequence)
                        .Order()
                        .SequenceEqual(Enumerable.Range(2, 9).Select(x => (long)x))
                );
                // A second pass expires nothing more.
                Assert(registry.PlanRetention().Length == 0);
                Assert(registry.AdminSnapshots().Length == expected.Length);
            }
            // The expiry is persisted.
            using (
                var registry = new GatewayRegistry(
                    directory,
                    Admission,
                    () => now,
                    TimeSpan.FromSeconds(600)
                )
            )
                Assert(
                    registry.AdminSnapshots().Select(x => x.SnapshotId).SequenceEqual(expected)
                );
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
