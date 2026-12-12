using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRageMath;

namespace ClusterTestPlugin;

internal static class VoxelEvictionRoutes
{
    public static void Register()
    {
        TestRoutes.Add(
            "POST",
            "/voxel-test-surface",
            context =>
            {
                long id = TestRoutes.Long(context, "entity");
                Vector3D from = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Surface(id, from)));
            }
        );
    }

    private static object Surface(long id, Vector3D from)
    {
        if (
            !MyEntities.TryGetEntityById(id, out MyEntity entity)
            || entity is not MyVoxelMap voxel
            || voxel.MarkedForClose
            || voxel.Storage == null
        )
            throw new ArgumentException("Unknown asteroid " + id);

        var bounds = voxel.PositionComp.WorldAABB;
        if (!from.IsValid() || Vector3D.Distance(from, bounds.Center) > 10000)
            throw new ArgumentException("Expected a ray origin within 10 km");

        // A generator tracker creates no dynamic body. Give this distant rock a Havok world
        // just as an approaching ship would. The first ray can build missing shapes synchronously.
        var timer = Stopwatch.StartNew();
        MyPhysics.EnsurePhysicsSpace(bounds);
        double ensureMs = timer.Elapsed.TotalMilliseconds;
        // A newly activated asteroid normally waits for its tenth-frame update. Use
        // the same synchronous activation as LandingGearRelock before probing the shape.
        var body = voxel.Physics;
        bool initialize = body is { m_bodiesInitialized: false, m_world: not null };
        timer.Restart();
        if (initialize)
            body.CreateRigidBodies();
        double bodyMs = timer.Elapsed.TotalMilliseconds;
        var hits = new List<MyPhysics.HitInfo>();
        timer.Restart();
        MyPhysics.CastRay(from, bounds.Center, hits, 24);
        double rayMs = timer.Elapsed.TotalMilliseconds;
        double? distance = null;
        Vector3I? position = null;
        foreach (var hit in hits)
        {
            // A regenerated asteroid reuses the old entity ID. Check the actual object.
            if (
                !ReferenceEquals(((IHitInfo)hit).HitEntity, voxel)
                && !(body?.RigidBody != null && ReferenceEquals(hit.HkHitInfo.Body, body.RigidBody))
            )
                continue;
            double candidate = Vector3D.Distance(from, hit.Position);
            if (distance.HasValue && candidate >= distance.Value)
                continue;
            distance = candidate;
            position = Vector3I.Floor(hit.Position - voxel.PositionLeftBottomCorner);
        }
        return new
        {
            entity = id,
            storage = voxel.StorageName,
            size = voxel.Storage.Size.X,
            distance,
            voxel = position is { } p ? new[] { p.X, p.Y, p.Z } : null,
            ensureMs,
            initialize,
            bodyMs,
            rayMs,
            world = body?.m_world != null,
            rigidBody = body?.RigidBody != null,
            hitEntities = hits.Select(h => ((IHitInfo)h).HitEntity?.EntityId).ToArray(),
        };
    }
}
