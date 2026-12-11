using ClusterPlugin;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2123: the Registry catalogued a storage's watermark, then the World Authority restarted with a journal
    /// that ends earlier (a crash lost its last entries, or a backup restore brought an older journal back). The
    /// new generation's watermark is the state the cluster runs on, so it replaces the row, and a keep-world stop
    /// then has no unsaved voxel state. Within one generation the watermark still never moves back.
    /// </summary>
    private static void TestVoxelJournalNewAuthority()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("voxel-journal-new-authority: " + what);
        }
        string directory = Path.Combine(
            Path.GetTempPath(),
            "cluster-gateway-voxel-authority-self-test-" + Guid.NewGuid()
        );
        DateTimeOffset now = DateTimeOffset.UnixEpoch;
        try
        {
            using var registry = new GatewayRegistry(
                directory,
                Admission,
                () => now,
                TimeSpan.FromSeconds(10)
            );
            var dropped = new List<string>();
            registry.EventSink = (type, target, data) =>
            {
                if (type == "voxel.journal.dropped")
                    dropped.Add(
                        $"{target} {data!["from"]}>{data["to"]} {data["oldTail"]}>{data["newTail"]}"
                    );
            };
            NodeRegistration first = registry.RegisterNode(
                Join("wa-1", "wa-one", Guid.NewGuid()) with
                {
                    Role = NodeRole.WA,
                }
            );
            registry.RegisterVoxelBase(
                "EarthLike",
                1,
                4,
                first.Node,
                first.Epoch,
                first.AuthorityGeneration,
                10,
                "SUM",
                "wa/base"
            );
            registry.ReportVoxelJournal(
                new("EarthLike", 1, 9),
                first.Node,
                first.Epoch,
                first.AuthorityGeneration
            );
            AssertConflict(() =>
                registry.ReportVoxelJournal(
                    new("EarthLike", 1, 7),
                    first.Node,
                    first.Epoch,
                    first.AuthorityGeneration
                )
            );

            // The World Authority stops without a clean shutdown and comes back as a new generation.
            now += TimeSpan.FromSeconds(11);
            registry.ExpireLeases();
            NodeRegistration second = registry.RegisterNode(
                Join("wa-1", "wa-one", Guid.NewGuid()) with
                {
                    Role = NodeRole.WA,
                }
            );
            Check(
                second.AuthorityGeneration > first.AuthorityGeneration,
                "the restarted World Authority is a new generation"
            );
            Check(
                registry.CreateOnlineSnapshot("before", 1).Dirty.Contains("voxel:EarthLike"),
                "before its report the storage is unsaved for the new generation"
            );
            VoxelJournalRegistration rewound = registry.ReportVoxelJournal(
                new("EarthLike", 1, 6),
                second.Node,
                second.Epoch,
                second.AuthorityGeneration
            );
            Check(
                rewound is { TailSeq: 6 }
                    && rewound.AuthorityGeneration == second.AuthorityGeneration,
                "the new generation's lower watermark replaces the row"
            );
            SnapshotRegistration snapshot = registry.CreateOnlineSnapshot("after", 2);
            Check(
                !snapshot.Dirty.Any(d => d.StartsWith("voxel:", StringComparison.Ordinal))
                    && snapshot.VoxelRefs?.Single() == new VoxelRef("EarthLike", 1, 6),
                "a keep-world stop has no unsaved voxel state and keeps the new tail"
            );
            AssertConflict(() =>
                registry.ReportVoxelJournal(
                    new("EarthLike", 1, 5),
                    second.Node,
                    second.Epoch,
                    second.AuthorityGeneration
                )
            );
            AssertArgument(() =>
                registry.ReportVoxelJournal(
                    new("EarthLike", 1, 3),
                    second.Node,
                    second.Epoch,
                    second.AuthorityGeneration
                )
            );
            Check(
                registry
                    .ReportVoxelJournal(
                        new("EarthLike", 1, 7),
                        second.Node,
                        second.Epoch,
                        second.AuthorityGeneration
                    )
                    .TailSeq == 7,
                "the new generation moves on from there"
            );
            Check(
                !dropped.Any(),
                "a restart of the same slot reports no dropped tail: " + string.Join(",", dropped)
            );

            // SE-2661: another World Authority slot serves next with its own, shorter journal. The Registry takes its
            // watermark, as above, and says that the other slot's tail is dropped.
            now += TimeSpan.FromSeconds(11);
            registry.ExpireLeases();
            NodeRegistration other = registry.RegisterNode(
                Join("wa-2", "wa-two", Guid.NewGuid()) with
                {
                    Role = NodeRole.WA,
                }
            );
            registry.ReportVoxelJournal(
                new("EarthLike", 1, 5),
                other.Node,
                other.Epoch,
                other.AuthorityGeneration
            );
            Check(
                dropped.SequenceEqual(["EarthLike wa-1>wa-2 7>5"]),
                "the other slot's dropped tail is an event: " + string.Join(",", dropped)
            );
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    /// <summary>
    /// SE-2123, SE-2393 (Shared/Cluster/VoxelCatalogReportPolicy.cs): a starting World Authority reports a watermark
    /// only once it applied its base and its own journal, and a refused report is not tried again.
    /// </summary>
    private static void TestVoxelCatalogReport()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("voxel-catalog-report: " + what);
        }
        Check(!VoxelCatalogReportPolicy.Ready(0, 4, 0), "below the base tail it waits");
        Check(!VoxelCatalogReportPolicy.Ready(5, 4, 9), "while its journal replays it waits");
        Check(VoxelCatalogReportPolicy.Ready(9, 4, 9), "caught up, it reports");
        Check(VoxelCatalogReportPolicy.Ready(4, 4, 0), "a base without entries reports");
        Check(
            !VoxelCatalogReportPolicy.Retries(409) && !VoxelCatalogReportPolicy.Retries(400),
            "a refusal is not tried again"
        );
        Check(
            VoxelCatalogReportPolicy.Retries(null)
                && VoxelCatalogReportPolicy.Retries(503)
                && VoxelCatalogReportPolicy.Retries(500)
                && VoxelCatalogReportPolicy.Retries(429),
            "transport errors and server errors are tried again"
        );
        Check(
            VoxelCatalogReportPolicy.Backoff(1) == TimeSpan.FromMilliseconds(250)
                && VoxelCatalogReportPolicy.Backoff(3) == TimeSpan.FromSeconds(1)
                && VoxelCatalogReportPolicy.Backoff(100) == VoxelCatalogReportPolicy.MaxBackoff,
            "the retry backs off from 250 ms to 30 s"
        );
    }
}
