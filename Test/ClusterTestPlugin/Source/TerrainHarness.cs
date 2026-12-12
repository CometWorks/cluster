using System;
using System.IO;
using System.Text.Json;
using ClusterPlugin;
using HarmonyLib;
using Sandbox.Game.World;
using VRage.Voxels;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>Disposable single-contact worlds only. Keep the release DLLs identical on both legs.</summary>
internal static class TerrainHarness
{
    internal static void Install()
    {
        TestRoutes.Add(
            "GET",
            "/test-terrain-mode",
            context =>
                TestRoutes.Json(
                    context,
                    200,
                    new
                    {
                        journal = VoxelJournalService.Instance != null,
                        heap = GC.GetTotalMemory(false),
                        rss = Environment.WorkingSet,
                    }
                )
        );
        if (Environment.GetEnvironmentVariable("CLUSTER_TEST_TERRAIN_FORMAT") != "partition-v1")
            return;
        new Harmony("ClusterTestPlugin.PartitionTerrain").Patch(
            AccessTools.Method(typeof(VoxelJournalService), nameof(VoxelJournalService.Start)),
            prefix: new HarmonyMethod(typeof(TerrainHarness), nameof(SkipJournal))
        );
        if (Environment.GetEnvironmentVariable("CLUSTER_NODE_ROLE") == "WA")
            return;
        TestRoutes.Add(
            "POST",
            "/test-terrain-install",
            context =>
            {
                if (context.Request.ContentLength64 is < 1 or > 800000)
                    throw new InvalidDataException("Invalid terrain group length");
                using JsonDocument body = JsonDocument.Parse(TestRoutes.Body(context));
                JsonElement root = body.RootElement;
                string storage = TestRoutes.Query(context, "storage");
                Vector3I min = ClusterControlServer.QueryVector(context);
                int size = int.Parse(TestRoutes.Query(context, "size"));
                if (size is < 1 or > 64 || Vector3I.Min(min, Vector3I.Zero) != Vector3I.Zero)
                    throw new InvalidDataException("Invalid terrain box");
                byte[] content = root.GetProperty("content").GetBytesFromBase64();
                byte[] material = root.GetProperty("material").GetBytesFromBase64();
                if (content.Length != size * size * size || material.Length != content.Length)
                    throw new InvalidDataException("Truncated terrain group");
                TestRoutes.OnGameThread(() =>
                {
                    var voxel =
                        MySession.Static.VoxelMaps.TryGetVoxelMapByName(storage)
                        ?? throw new InvalidDataException("No storage " + storage);
                    if (Vector3I.Max(min, voxel.Storage.Size - size) != voxel.Storage.Size - size)
                        throw new InvalidDataException("Terrain box outside storage");
                    MyStorageData data = new(new Vector3I(size), content, material);
                    voxel.Storage.WriteRange(
                        data,
                        MyStorageDataTypeFlags.ContentAndMaterial,
                        min,
                        min + size - 1
                    );
                    return true;
                });
                TestRoutes.Json(context, 200, new { samples = content.Length });
            }
        );
    }

    private static bool SkipJournal()
    {
        Plugin.Log("partition-v1 test world, skipping voxel journal startup");
        return false;
    }
}
