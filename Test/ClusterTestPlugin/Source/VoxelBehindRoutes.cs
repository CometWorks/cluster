namespace ClusterTestPlugin;

/// <summary>
/// SE-2412 bench route: POST /test-voxel-behind?on=1|0 makes PartitionPersistence's recovery claims see a voxel
/// replica behind the World Authority (SE-2326's hold) without a journal to replay. Serving is not touched.
/// </summary>
internal static class VoxelBehindRoutes
{
    public static void Register()
    {
        TestRoutes.Add(
            "POST",
            "/test-voxel-behind",
            context =>
            {
                bool on = context.Request.QueryString["on"] == "1";
                ClusterPlugin.PartitionPersistence.TestVoxelBehind = on;
                Plugin.Log($"voxel-behind seam on={on} (SE-2412)");
                TestRoutes.Json(context, 200, new { behind = on });
            }
        );
    }
}
