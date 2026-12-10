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
    internal static bool CanUseSeparateWorld(BoundingBoxD bounds)
    {
        var pruning = MyGamePruningStructure.Instance;
        if (pruning == null || !bounds.Valid || !bounds.Min.IsValid() || !bounds.Max.IsValid())
            return false;
        if (!pruning.AnyVoxelMap(ref bounds))
            return true;

        var voxels = new List<MyVoxelBase>();
        pruning.GetVoxelMaps(ref bounds, voxels);
        foreach (MyVoxelBase voxel in voxels)
        {
            if (voxel.Closed)
                continue;
            if (voxel is MyPlanet planet)
            {
                double radius = planet.MaximumRadius;
                if (
                    !(radius > 0)
                    || double.IsInfinity(radius)
                    || planet.BeforeContentChanged
                    || planet.ContentChanged
                    || bounds.DistanceSquared(planet.PositionComp.GetPosition()) <= radius * radius
                    || CanContainSavedEdits(planet, bounds)
                )
                    return false;
            }
            else if (voxel.PositionComp.WorldAABB.Intersects(bounds))
            {
                return false;
            }
        }
        return true;
    }

    private static bool CanContainSavedEdits(MyPlanet planet, BoundingBoxD bounds)
    {
        // The procedural radius does not cover material placed outside it and saved in the octree.
        if (!planet.GetContainedVoxelCoords(ref bounds, out var min, out var max))
            return false;
        var voxels = new BoundingBoxI(min, max);
        return planet.Storage is not MyStorageBase storage || storage.IsRangeModified(ref voxels);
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
