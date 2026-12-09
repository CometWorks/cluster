using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using ClusterPlugin;
using HarmonyLib;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using VRageMath;
using VRageMath.Spatial;

namespace Shared.Patches;

// Restrict the game's admission and reorder searches. Other queries still see the canonical
// tree, including worlds of fast partitions, for raycasts, replication, and physics stepping.
[HarmonyPatch]
internal static class PartitionPhysicsPlacementPatch
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(MyClusterTree), nameof(MyClusterTree.AddObject));
        yield return AccessTools.Method(typeof(MyClusterTree), nameof(MyClusterTree.MoveObject));
        yield return AccessTools.Method(
            typeof(MyClusterTree),
            nameof(MyClusterTree.EnsureClusterSpace)
        );
        yield return AccessTools.Method(
            typeof(MyClusterTree),
            nameof(MyClusterTree.ReorderClusters)
        );
    }

    private static IEnumerable<CodeInstruction> Transpiler(
        IEnumerable<CodeInstruction> instructions,
        MethodBase __originalMethod
    )
    {
        foreach (var instruction in instructions)
        {
            if (
                instruction.operand is MethodInfo method
                && method.DeclaringType == typeof(MyDynamicAABBTreeD)
                && method.Name == nameof(MyDynamicAABBTreeD.OverlapAllBoundingBox)
                && method.IsGenericMethod
                && method.GetParameters()[0].ParameterType == typeof(BoundingBoxD).MakeByRefType()
            )
            {
                var result = method.GetGenericArguments()[0];
                if (result == typeof(MyClusterTree.MyCluster) || result == typeof(ulong))
                {
                    instruction.opcode = OpCodes.Call;
                    string replacement =
                        result == typeof(ulong) ? nameof(FindStatic)
                        : __originalMethod.Name == nameof(MyClusterTree.MoveObject)
                            ? nameof(FindMoveWorlds)
                        : nameof(FindWorlds);
                    instruction.operand = AccessTools.Method(
                        typeof(PartitionPhysicsPlacementPatch),
                        replacement
                    );
                }
            }
            yield return instruction;
        }
    }

    private static void FindWorlds(
        MyDynamicAABBTreeD tree,
        ref BoundingBoxD bounds,
        List<MyClusterTree.MyCluster> matches,
        uint flags,
        bool clear
    )
    {
        tree.OverlapAllBoundingBox(ref bounds, matches, flags, clear);
        PartitionPhysics.FilterPlacement(tree, matches);
    }

    private static void FindStatic(
        MyDynamicAABBTreeD tree,
        ref BoundingBoxD bounds,
        List<ulong> matches,
        uint flags,
        bool clear
    )
    {
        tree.OverlapAllBoundingBox(ref bounds, matches, flags, clear);
        PartitionPhysics.FilterStaticPlacement(tree, matches);
    }

    private static void FindMoveWorlds(
        MyDynamicAABBTreeD tree,
        ref BoundingBoxD bounds,
        List<MyClusterTree.MyCluster> matches,
        uint flags,
        bool clear
    )
    {
        // The game's direct move shortcut transfers one root without the batch callbacks
        // that carry native child bodies. Use its scoped batch reorder for a world change.
        if (PartitionPhysics.HasPlacementScope(tree))
            matches.Clear();
        else
            FindWorlds(tree, ref bounds, matches, flags, clear);
    }
}

[HarmonyPatch(typeof(MyClusterTree), nameof(MyClusterTree.MoveObject))]
internal static class PartitionPhysicsMovePatch
{
    [HarmonyPrefix]
    private static void Prefix(
        MyClusterTree __instance,
        ulong id,
        BoundingBoxD aabb,
        out PartitionPhysics.Scope __state
    ) => __state = PartitionPhysics.BeginMove(__instance, id, aabb);

    [HarmonyFinalizer]
    private static void Finalizer(PartitionPhysics.Scope __state) =>
        PartitionPhysics.Leave(__state);
}

[HarmonyPatch(typeof(MyClusterTree), nameof(MyClusterTree.AddObject))]
internal static class PartitionPhysicsAdmissionPatch
{
    [HarmonyPrefix]
    private static void Prefix(
        MyClusterTree __instance,
        BoundingBoxD bbox,
        MyClusterTree.IMyActivationHandler activationHandler,
        out PartitionPhysics.Scope __state
    ) => __state = PartitionPhysics.BeginAdmission(__instance, bbox, activationHandler);

    [HarmonyFinalizer]
    private static void Finalizer(PartitionPhysics.Scope __state) =>
        PartitionPhysics.Leave(__state);
}

[HarmonyPatch(typeof(MyClusterTree), nameof(MyClusterTree.ReorderClusters))]
internal static class PartitionPhysicsReorderPatch
{
    [HarmonyPrefix]
    private static void Prefix(
        MyClusterTree __instance,
        ulong objectId,
        out PartitionPhysics.Scope __state
    ) => __state = PartitionPhysics.BeginReorder(__instance, objectId);

    [HarmonyFinalizer]
    private static void Finalizer(PartitionPhysics.Scope __state) =>
        PartitionPhysics.Leave(__state);
}

[HarmonyPatch(typeof(MyCubeGrid), nameof(MyCubeGrid.Teleport))]
internal static class PartitionPhysicsTeleportPatch
{
    [HarmonyPrefix]
    private static void Prefix(
        MyCubeGrid __instance,
        MatrixD worldMatrix,
        out (PartitionPhysics.Scope Previous, MyClusterTree.MyCluster Kept) __state
    )
    {
        var previous = PartitionPhysics.BeginTeleport(__instance, worldMatrix, out var kept);
        __state = (previous, kept);
    }

    [HarmonyFinalizer]
    private static void Finalizer(
        (PartitionPhysics.Scope Previous, MyClusterTree.MyCluster Kept) __state
    ) => PartitionPhysics.EndTeleport(__state.Previous, __state.Kept);
}

[HarmonyPatch(typeof(MyPhysics), nameof(MyPhysics.ReinsertBodiesBatched))]
internal static class PartitionPhysicsBatchPatch
{
    [HarmonyPrefix]
    private static void Prefix(List<MyPhysicsBody> bodies, out PartitionPhysics.Scope __state) =>
        __state = PartitionPhysics.BeginBatch(bodies);

    [HarmonyFinalizer]
    private static void Finalizer(PartitionPhysics.Scope __state) =>
        PartitionPhysics.Leave(__state);
}

[HarmonyPatch(typeof(MyClusterTree), "CreateCluster")]
internal static class PartitionPhysicsCreatePatch
{
    private static void Postfix(MyClusterTree __instance, MyClusterTree.MyCluster __result) =>
        PartitionPhysics.Created(__instance, __result);
}

[HarmonyPatch(typeof(MyClusterTree), "RemoveCluster")]
internal static class PartitionPhysicsRemoveWorldPatch
{
    private static bool Prefix(MyClusterTree __instance, MyClusterTree.MyCluster cluster)
    {
        if (PartitionPhysics.KeepEmpty(__instance, cluster))
            return false;
        PartitionPhysics.Removed(__instance, cluster);
        return true;
    }
}

[HarmonyPatch(typeof(MyClusterTree), "AddObjectToCluster")]
internal static class PartitionPhysicsAddBodyPatch
{
    private static void Postfix(
        MyClusterTree __instance,
        MyClusterTree.MyCluster cluster,
        ulong objectId
    ) => PartitionPhysics.Added(__instance, cluster, objectId);
}

[HarmonyPatch(typeof(MyClusterTree), nameof(MyClusterTree.RemoveObject))]
internal static class PartitionPhysicsRemoveBodyPatch
{
    private static void Postfix(MyClusterTree __instance, ulong id) =>
        PartitionPhysics.Forget(__instance, id);
}
