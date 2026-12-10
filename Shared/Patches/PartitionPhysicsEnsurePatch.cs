using ClusterPlugin;
using HarmonyLib;
using Sandbox.Engine.Physics;
using Sandbox.Engine.Utils;
using VRageMath;
using VRageMath.Spatial;

namespace Shared.Patches;

// The game's predictive pass receives a body, but the tree call only receives a box.
// Keep that body's placement scope through the synthetic object used by EnsureClusterSpace.
[HarmonyPatch(typeof(MyPhysics), "EnsureClusterSpace")]
internal static class PartitionPhysicsEnsurePatch
{
    [HarmonyPrefix]
    private static bool Prefix(MyPhysics __instance)
    {
        var tree = MyPhysics.Clusters;
        if (!PartitionPhysics.AppliesTo(tree) || !PartitionPhysics.HasOverlappingWorlds)
            return true;

        if (MyFakes.FORCE_CLUSTER_REORDER)
        {
            MyPhysics.ForceClustersReorder();
            MyFakes.FORCE_CLUSTER_REORDER = false;
        }

        foreach (MyPhysicsBody body in __instance.m_iterationBodies)
        {
            Vector3 velocity = body.LinearVelocity;
            if (velocity.LengthSquared() > 0.1f && body.Entity is { } entity)
                Ensure(tree, body, entity.WorldAABB, velocity);
        }

        foreach (var character in __instance.m_characterIterationBodies)
        {
            Vector3 velocity = character.LinearVelocity;
            if (
                velocity.LengthSquared() > 0.1f
                && character.GetHitRigidBody()?.UserObject
                    is MyPhysicsBody { Entity: { } entity } body
            )
                Ensure(tree, body, entity.PositionComp.WorldAABB, velocity);
        }

        return false;
    }

    private static void Ensure(
        MyClusterTree tree,
        MyPhysicsBody body,
        BoundingBoxD bounds,
        Vector3 velocity
    )
    {
        ulong id = body.ClusterObjectID;
        if (id == ulong.MaxValue && body.Entity.GetTopMostParent()?.Physics is MyPhysicsBody parent)
            id = parent.ClusterObjectID;

        var predicted = MyClusterTree.AdjustAABBByVelocity(bounds, velocity);
        var previous = PartitionPhysics.BeginMove(tree, id, predicted, predictive: true);
        try
        {
            tree.EnsureClusterSpace(predicted);
        }
        finally
        {
            PartitionPhysics.Leave(previous);
        }
    }
}
