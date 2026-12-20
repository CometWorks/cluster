using System;
using System.Globalization;
using System.Linq;
using System.Reflection;
using Sandbox.Game.Entities;
using Sandbox.Game.GameSystems;
using VRage.Game.Components;
using VRage.Game.Models;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>
/// SE-1871: start a grid's jump the way the server takes a client's request, without a client. The grid needs a
/// charged jump drive nobody owns (block owner 0, so any user may jump it).
/// </summary>
internal static class JumpTestRoutes
{
    private static readonly MethodInfo RequestFromClient = typeof(MyGridJumpDriveSystem).GetMethod(
        "OnRequestJumpFromClient",
        BindingFlags.Instance | BindingFlags.NonPublic
    );

    public static void Register()
    {
        // GET /jump-obstacle-test-query?x0=&y0=&z0=&x1=&y1=&z1= - SE-2941: the jump obstacle query a departure node sends,
        // for that box: each node's and the World Authority's answer (the World Authority answers for what no node has
        // loaded: offline partitions, offline units)
        TestRoutes.Add(
            "GET",
            "/jump-obstacle-test-query",
            context =>
            {
                double[] box = new[] { "x0", "y0", "z0", "x1", "y1", "z1" }
                    .Select(name => TestRoutes.Double(context, name))
                    .ToArray();
                PluginSdk.Clustering.PluginBroadcastResult result = ClusterPlugin
                    .PluginServices.Instance.BroadcastAsync(
                        "cluster-node",
                        "jump-obstacles",
                        System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(box),
                        Guid.NewGuid(),
                        true,
                        TimeSpan.FromSeconds(8),
                        default
                    )
                    .GetAwaiter()
                    .GetResult();
                TestRoutes.Json(
                    context,
                    200,
                    new
                    {
                        code = result.Code.ToString(),
                        nodes = (
                            result.Nodes
                            ?? new System.Collections.Generic.Dictionary<
                                string,
                                PluginSdk.Clustering.PluginResult
                            >()
                        ).ToDictionary(
                            answer => answer.Key,
                            answer => new
                            {
                                code = answer.Value.Code.ToString(),
                                rows = answer.Value.Payload == null
                                    ? null
                                    : System.Text.Json.JsonSerializer.Deserialize<double[][]>(
                                        answer.Value.Payload
                                    ),
                            }
                        ),
                    }
                );
            }
        );
        // GET /jump-path-test?grid=&x=&y=&z= - SE-2258: the voxel maps on the line from the grid to that target, as
        // the departure node's path check sees them: each one's bounds hit and whether the line meets its triangles
        TestRoutes.Add(
            "GET",
            "/jump-path-test",
            context =>
            {
                long gridId = long.Parse(
                    TestRoutes.Query(context, "grid"),
                    CultureInfo.InvariantCulture
                );
                Vector3D target = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        if (!MyEntities.TryGetEntityById(gridId, out MyCubeGrid grid))
                            throw new ArgumentException("Unknown grid " + gridId);
                        var line = new LineD(grid.WorldMatrix.Translation, target);
                        var hits = new System.Collections.Generic.List<
                            MyLineSegmentOverlapResult<MyVoxelBase>
                        >();
                        MyGamePruningStructure.GetVoxelMapsOverlappingRay(ref line, hits);
                        return (object)
                            new
                            {
                                voxels = MyEntities.GetEntities().OfType<MyVoxelBase>().Count(),
                                hits = hits.Select(hit =>
                                    {
                                        hit.Element.GetIntersectionWithLine(
                                            ref line,
                                            out MyIntersectionResultLineTriangleEx? triangle,
                                            IntersectionFlags.ALL_TRIANGLES
                                        );
                                        return new
                                        {
                                            id = hit.Element.EntityId,
                                            name = hit.Element.StorageName,
                                            distance = hit.Distance,
                                            triangle = triangle.HasValue,
                                        };
                                    })
                                    .ToArray(),
                            };
                    })
                );
            }
        );
        // POST /jump-test?grid=&x=&y=&z= - the server-side jump request to that target: after the vanilla 10 s
        // charge the grid arrives where FindSuitableJumpLocation puts it. Answers the grid's position at the request.
        TestRoutes.Add(
            "POST",
            "/jump-test",
            context =>
            {
                long gridId = long.Parse(
                    TestRoutes.Query(context, "grid"),
                    CultureInfo.InvariantCulture
                );
                Vector3D target = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        if (!MyEntities.TryGetEntityById(gridId, out MyCubeGrid grid))
                            throw new ArgumentException("Unknown grid " + gridId);
                        MyJumpDrive drive =
                            grid.GetFatBlocks<MyJumpDrive>().FirstOrDefault()
                            ?? throw new InvalidOperationException("No jump drive on " + gridId);
                        // As MyCubeGrid.OnJumpRequested: a remote client's delay is always 10 s
                        RequestFromClient.Invoke(
                            grid.GridSystems.JumpSystem,
                            new object[] { target, 0L, 10f, (long?)drive.EntityId }
                        );
                        Vector3D at = grid.PositionComp.GetPosition();
                        return (object)
                            new
                            {
                                grid = gridId,
                                jumping = grid.GridSystems.JumpSystem.IsJumping,
                                position = new[] { at.X, at.Y, at.Z },
                            };
                    })
                );
            }
        );
    }
}
