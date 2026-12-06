using System;
using System.Globalization;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using VRage.Game.Entity;
using VRage.Voxels;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>SE-2263: a pit under a planet's surface for a grid to sit in across a handover, and the grid's pose.</summary>
internal static class VoxelFenceRoutes
{
    public static void Register()
    {
        // GET /voxel-fence-test-site?storage=&depth=&size=[&dx=&dy=&dz=] - a cube pit of size voxels whose top is depth m
        // under the surface straight out from the planet's center along (dx,dy,dz): its min voxel coordinate for
        // /voxel-test-write and /voxel-range-hash, and a spawn point 4 m above its floor.
        TestRoutes.Add(
            "GET",
            "/voxel-fence-test-site",
            context =>
            {
                string storage = TestRoutes.Query(context, "storage");
                double depth = TestRoutes.Double(context, "depth");
                int size = int.Parse(
                    TestRoutes.Query(context, "size"),
                    CultureInfo.InvariantCulture
                );
                Vector3D direction = Vector3D.Normalize(
                    new Vector3D(
                        double.Parse(
                            TestRoutes.Query(context, "dx", "0"),
                            CultureInfo.InvariantCulture
                        ),
                        double.Parse(
                            TestRoutes.Query(context, "dy", "1"),
                            CultureInfo.InvariantCulture
                        ),
                        double.Parse(
                            TestRoutes.Query(context, "dz", "0"),
                            CultureInfo.InvariantCulture
                        )
                    )
                );
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        MyPlanet planet =
                            MySession.Static.VoxelMaps.TryGetVoxelMapByName(storage) as MyPlanet
                            ?? throw new ArgumentException("No planet " + storage);
                        Vector3D center = planet.PositionComp.GetPosition();
                        Vector3D surface = planet.GetClosestSurfacePointGlobal(
                            center + direction * planet.MaximumRadius
                        );
                        Vector3D pitCenter = surface - direction * (depth + size / 2.0);
                        MyVoxelCoordSystems.WorldPositionToVoxelCoord(
                            planet.PositionLeftBottomCorner,
                            ref pitCenter,
                            out Vector3I voxel
                        );
                        Vector3I min = voxel - size / 2;
                        Vector3D spawn = pitCenter - direction * (size / 2.0 - 4);
                        return (object)
                            new
                            {
                                surface = new[] { surface.X, surface.Y, surface.Z },
                                pitCenter = new[] { pitCenter.X, pitCenter.Y, pitCenter.Z },
                                spawn = new[] { spawn.X, spawn.Y, spawn.Z },
                                min = new[] { min.X, min.Y, min.Z },
                            };
                    })
                );
            }
        );
        // GET /voxel-fence-test-grid?entity= - where a grid is on this node and how fast it moves.
        TestRoutes.Add(
            "GET",
            "/voxel-fence-test-grid",
            context =>
            {
                long id = TestRoutes.Long(context, "entity");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        if (!MyEntities.TryGetEntityById(id, out MyEntity entity))
                            return (object)new { exists = false };
                        Vector3D position = entity.PositionComp.GetPosition();
                        return new
                        {
                            exists = true,
                            position = new[] { position.X, position.Y, position.Z },
                            speed = entity.Physics?.LinearVelocity.Length() ?? 0,
                            physics = entity.Physics?.Enabled ?? false,
                        };
                    })
                );
            }
        );
    }
}
