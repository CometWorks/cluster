namespace ClusterRegistry;

/// <summary>SE-2054 (SnapshotExpiry.cs): old snapshots expire.</summary>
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
                Register(registry, "one", "ep1", Guid.NewGuid());
                // A clean shutdown, ten clean save-alls, then four dirty ones.
                registry.CreateSnapshot("shutdown", SnapshotKind.CleanShutdown, 0, [], []);
                for (int i = 1; i <= 14; i++)
                    registry.CreateSnapshot(
                        "save-all-" + i,
                        SnapshotKind.Online,
                        i,
                        [],
                        i > 10 ? ["unit:1"] : []
                    );

                registry.PlanRetention();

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
                // A second pass expires nothing more.
                registry.PlanRetention();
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
                Assert(registry.AdminSnapshots().Select(x => x.SnapshotId).SequenceEqual(expected));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
