using System;
using System.Collections.Generic;
using Sandbox.Engine.Physics;
using Sandbox.Engine.Voxels;
using Sandbox.Game.Entities;
using VRage.ModAPI;
using VRageMath;

namespace ClusterPlugin;

internal static class PartitionPhysicsTerrain
{
    // The voxel pruning tree contains the planet even before the game generates its collision tiles.
    internal static bool CanUseSeparateWorld(BoundingBoxD bounds) => Refusal(bounds, out _) == null;

    // Why a box can't have a world of its own, or null when it can.
    internal static string Refusal(BoundingBoxD bounds, out MyVoxelBase voxel)
    {
        voxel = null;
        var pruning = MyGamePruningStructure.Instance;
        if (pruning == null || !bounds.Valid || !bounds.Min.IsValid() || !bounds.Max.IsValid())
            return "invalid_bounds";
        if (!pruning.AnyVoxelMap(ref bounds))
            return null;

        var voxels = new List<MyVoxelBase>();
        pruning.GetVoxelMaps(ref bounds, voxels);
        foreach (MyVoxelBase candidate in voxels)
        {
            if (candidate.Closed)
                continue;
            voxel = candidate;
            if (candidate is MyPlanet planet)
            {
                // Not ContentChanged: any edit sets it for good, so an edited planet would refuse
                // its whole storage cube, far beyond its surface (SE-2580).
                double radius = planet.MaximumRadius;
                if (
                    !(radius > 0)
                    || double.IsInfinity(radius)
                    || bounds.DistanceSquared(planet.PositionComp.GetPosition()) <= radius * radius
                )
                    return "planet_radius";
                if (planet.BeforeContentChanged)
                    return "planet_editing";
                if (CanContainEdits(planet, bounds))
                    return "planet_edits";
            }
            else if (candidate.PositionComp.WorldAABB.Intersects(bounds))
            {
                return "asteroid";
            }
        }
        voxel = null;
        return null;
    }

    private static bool CanContainEdits(MyPlanet planet, BoundingBoxD bounds)
    {
        // The procedural radius does not cover material placed outside it.
        if (!planet.GetContainedVoxelCoords(ref bounds, out var min, out var max))
            return false;
        if (planet.Storage is not MyStorageBase storage)
            return true;
        var voxels = new BoundingBoxI(min, max);
        // A fresh edit waits in the write cache until a worker writes it into the octree.
        return storage.IsRangeModified(ref voxels)
            || storage.CachedWrites && storage.OverlapsAnyCachedCell(min, max);
    }

    // Include the hierarchy that Havok's batch callbacks carry. A connector detector can share
    // its block's entity without being the body's public Physics component.
    internal static bool HasExternalConstraints(IReadOnlyCollection<MyPhysicsBody> roots)
    {
        var entities = new HashSet<IMyEntity>(ReferenceEqualityComparer.Instance);
        foreach (MyPhysicsBody body in roots)
        {
            if (body?.Entity is not { } entity)
                return true;
            entities.Add(entity);
            entity.Hierarchy?.GetChildrenRecursive(entities);
        }

        foreach (IMyEntity entity in entities)
        {
            if (entity.Physics is not MyPhysicsBody body)
                continue;
            foreach (var constraint in body.Constraints)
            {
                if (constraint == null || constraint.IsDisposed)
                    continue;
                var first = constraint.RigidBodyA?.GetBody()?.Entity;
                var second = constraint.RigidBodyB?.GetBody()?.Entity;
                if (
                    first == null
                    || second == null
                    || !entities.Contains(first)
                    || !entities.Contains(second)
                )
                    return true;
            }
        }
        return false;
    }
}
