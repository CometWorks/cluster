namespace ClusterRegistry;

/// <summary>RegistryRebuild.cs: an empty registry gets the scanned global saves and voxel catalog back, a copy found on
/// two roots becomes two locations, the entity-range floor holds, partition save headers are ignored and a populated
/// registry refuses. A registry with the imported units only is rebuilt too (TestUnitIndexRebuild).</summary>
internal static partial class SelfTest
{
    private static void TestRegistryRebuild()
    {
        string directory = Directory.CreateTempSubdirectory("gw-selftest-rebuild-").FullName;
        try
        {
            using var registry = new GatewayRegistry(directory, Admission);
            var request = new RebuildRequest(
                [new(9, 1, 1, SaveKind.Final, 10, "p", 1, "node-1/partition-9.mps", "node-1")],
                [
                    new(3, 2, SaveKind.Periodic, 100, "g", 7, "wa/global-3-2.mps", "wa"),
                    new(3, 2, SaveKind.Periodic, 100, "g", 7, "node-1/global-3-2.mps", "node-1"),
                ],
                NextEntityIdRange: 9,
                VoxelBases: [new("EarthLike", 4, 6, 50, "v", "wa/voxel/EarthLike-4", "wa")],
                VoxelJournals: [new("EarthLike", 4, 8, "wa")]
            );
            RebuildSummary summary = registry.RebuildCatalog(request);
            Assert(
                summary
                    is {
                        GlobalSaves: 1,
                        WorldAuthorityGeneration: 3,
                        NextEntityIdRange: 9,
                        VoxelBases: 1,
                        VoxelJournals: 1,
                    }
            );
            Assert(registry.GlobalSaves().Single().Locations.Count == 2);
            Assert(registry.VoxelJournals().Single() is { BaseVersion: 4, TailSeq: 8 });
            AssertConflict(() => registry.RebuildCatalog(request));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
