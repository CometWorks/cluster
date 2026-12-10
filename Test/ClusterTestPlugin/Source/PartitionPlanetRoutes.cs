using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using ClusterPlugin;
using Sandbox.Engine.Physics;
using Sandbox.Engine.Voxels;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using VRage.Game.Entity;
using VRage.Voxels;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>SE-2580: the partition world terrain gate around an edited planet, and the Havok world of grids.</summary>
internal static class PartitionPlanetRoutes
{
    public static void Register()
    {
        // GET /partition-planet-test-site?storage=&distance=[&dx=&dy=&dz=] - the point distance m from the planet's
        // center along (dx,dy,dz), the planet's maximum radius and half storage size.
        TestRoutes.Add(
            "GET",
            "/partition-planet-test-site",
            context =>
            {
                string storage = TestRoutes.Query(context, "storage");
                double distance = TestRoutes.Double(context, "distance");
                Vector3D direction = Vector3D.Normalize(
                    new Vector3D(
                        Number(context, "dx", "1"),
                        Number(context, "dy", "0"),
                        Number(context, "dz", "0")
                    )
                );
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        MyPlanet planet = Planet(storage);
                        Vector3D center = planet.PositionComp.GetPosition();
                        return (object)
                            new
                            {
                                center = Array(center),
                                point = Array(center + direction * distance),
                                maximumRadius = planet.MaximumRadius,
                                storageHalf = planet.Storage.Size.X / 2.0,
                                contentChanged = planet.ContentChanged,
                            };
                    })
                );
            }
        );
        // GET /partition-planet-test-clear?x=&y=&z=&half= - whether a box may have a Havok world of its own.
        TestRoutes.Add(
            "GET",
            "/partition-planet-test-clear",
            context =>
            {
                BoundingBoxD box = Box(context);
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        (object)new { clear = PartitionPhysicsTerrain.CanUseSeparateWorld(box) }
                    )
                );
            }
        );
        // POST /partition-planet-test-fill-check?storage=&x=&y=&z=&half=[&size=] - fill a cube of size voxels at the
        // point and ask the gate about the box around it in the same game-thread call, while the edit is still in
        // the planet's write cache.
        TestRoutes.Add(
            "POST",
            "/partition-planet-test-fill-check",
            context =>
            {
                string storage = TestRoutes.Query(context, "storage");
                int size = int.Parse(
                    TestRoutes.Query(context, "size", "8"),
                    CultureInfo.InvariantCulture
                );
                BoundingBoxD box = Box(context);
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        MyPlanet planet = Planet(storage);
                        Vector3D point = box.Center;
                        MyVoxelCoordSystems.WorldPositionToVoxelCoord(
                            planet.PositionLeftBottomCorner,
                            ref point,
                            out Vector3I min
                        );
                        Vector3I max = min + size - 1;
                        int count = size * size * size;
                        MyStorageData data = new(
                            max - min + 1,
                            Enumerable.Repeat((byte)255, count).ToArray(),
                            Enumerable.Repeat((byte)1, count).ToArray()
                        );
                        planet.Storage.WriteRange(
                            data,
                            MyStorageDataTypeFlags.ContentAndMaterial,
                            min,
                            max
                        );
                        var cache = (MyStorageBase)planet.Storage;
                        return (object)
                            new
                            {
                                clear = PartitionPhysicsTerrain.CanUseSeparateWorld(box),
                                pendingWrites = cache.CachedWrites && cache.HasPendingWrites,
                                contentChanged = planet.ContentChanged,
                            };
                    })
                );
            }
        );
        // GET /partition-planet-test-worlds?entities=a,b - a token for each grid's Havok world (0: no physics).
        TestRoutes.Add(
            "GET",
            "/partition-planet-test-worlds",
            context =>
            {
                long[] ids = TestRoutes
                    .Query(context, "entities")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(id => long.Parse(id, CultureInfo.InvariantCulture))
                    .ToArray();
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var worlds = new Dictionary<string, int>();
                        foreach (long id in ids)
                            worlds[id.ToString(CultureInfo.InvariantCulture)] =
                                MyEntities.TryGetEntityById(id, out MyEntity entity)
                                && entity.Physics is MyPhysicsBody { HavokWorld: { } world }
                                    ? RuntimeHelpers.GetHashCode(world)
                                    : 0;
                        return (object)worlds;
                    })
                );
            }
        );
    }

    private static double Number(HttpListenerContext context, string name, string fallback) =>
        double.Parse(TestRoutes.Query(context, name, fallback), CultureInfo.InvariantCulture);

    private static BoundingBoxD Box(HttpListenerContext context)
    {
        var center = new Vector3D(
            TestRoutes.Double(context, "x"),
            TestRoutes.Double(context, "y"),
            TestRoutes.Double(context, "z")
        );
        return new BoundingBoxD(center, center).GetInflated(TestRoutes.Double(context, "half"));
    }

    private static MyPlanet Planet(string storage) =>
        MySession.Static.VoxelMaps.TryGetVoxelMapByName(storage) as MyPlanet
        ?? throw new ArgumentException("No planet " + storage);

    private static double[] Array(Vector3D value) => new[] { value.X, value.Y, value.Z };
}
