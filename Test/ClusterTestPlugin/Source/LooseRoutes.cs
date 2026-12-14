using System.Collections.Generic;
using System.Linq;
using Sandbox.Game.Entities;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.ObjectBuilders;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>SE-2728 routes: loose ore near a voxel reset (P2-VOX-RESET-LOOSE).</summary>
internal static class LooseRoutes
{
    public static void Register()
    {
        // POST /test-spawn-floating?x=&y=&z= - ten kilograms of loose iron ore at the point, as a hand drill drops it
        TestRoutes.Add(
            "POST",
            "/test-spawn-floating",
            context =>
            {
                Vector3D at = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var ore = MyObjectBuilderSerializer.CreateNewObject<MyObjectBuilder_Ore>(
                            "Iron"
                        );
                        MyFloatingObjects.Spawn(
                            new MyPhysicalInventoryItem((MyFixedPoint)10, ore),
                            at,
                            Vector3D.Forward,
                            Vector3D.Up
                        );
                        return new { spawned = true };
                    })
                );
            }
        );
        // GET /test-floating?x=&y=&z=&radius= - the floating objects within radius meters of the point
        TestRoutes.Add(
            "GET",
            "/test-floating",
            context =>
            {
                BoundingSphereD sphere = new(
                    new Vector3D(
                        TestRoutes.Double(context, "x"),
                        TestRoutes.Double(context, "y"),
                        TestRoutes.Double(context, "z")
                    ),
                    TestRoutes.Double(context, "radius")
                );
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        List<MyEntity> found = MyEntities.GetTopMostEntitiesInSphere(ref sphere);
                        long[] ids = found
                            .Where(x => x is MyFloatingObject && !x.MarkedForClose && !x.Closed)
                            .Select(x => x.EntityId)
                            .ToArray();
                        found.Clear();
                        return new { floating = ids };
                    })
                );
            }
        );
    }
}
