using HarmonyLib;
using Sandbox.Game.Entities;
using Sandbox.Game.Replication.History;
using Sandbox.Game.Replication.StateGroups;
using VRage.Game.Entity;
using VRage.Network;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-2849: what keeps a ghost grid (<see cref="GhostGrids"/>) a picture. The update orchestrator never takes the grid,
/// its blocks or its subparts, so nothing of it runs; and the replication sends its clients the velocities the ghost
/// moves with, which a body out of the Havok world does not have, and keeps its physics state group dirty while it moves.
/// Every patch returns at once while the node has no ghost.
/// </summary>
[HarmonyPatch(typeof(MyParallelEntityUpdateOrchestrator))]
internal static class GhostGridPatches
{
    [HarmonyPrefix]
    [HarmonyPatch(nameof(MyParallelEntityUpdateOrchestrator.AddEntity))]
    private static bool AddEntityPrefix(MyEntity entity) => !GhostGrids.IsGhost(entity);

    [HarmonyPrefix]
    [HarmonyPatch(nameof(MyParallelEntityUpdateOrchestrator.EntityFlagsChanged))]
    private static bool EntityFlagsChangedPrefix(MyEntity entity) => !GhostGrids.IsGhost(entity);
}

[HarmonyPatch(
    typeof(MySnapshot),
    MethodType.Constructor,
    new[] { typeof(MyEntity), typeof(MyClientInfo), typeof(bool), typeof(bool) }
)]
internal static class GhostSnapshotPatch
{
    private static void Postfix(ref MySnapshot __instance, MyEntity entity)
    {
        if (!GhostGrids.Any || GhostGrids.MotionOf(entity.EntityId) is not { } motion)
            return;
        __instance.Active = motion.Moving;
        if (!motion.Moving || __instance.ParentId != 0)
            return;
        // The pose predicted for now, not the entity's: GhostGrids moves the entity only every few frames.
        MatrixD matrix = motion.Predict(
            out __instance.LinearVelocity,
            out __instance.AngularVelocity
        );
        Vector3D.Transform(ref __instance.Pivot, ref matrix, out __instance.Position);
        Quaternion.CreateFromRotationMatrix(ref matrix, out __instance.Rotation);
        __instance.Rotation.Normalize();
    }
}

[HarmonyPatch(
    typeof(MyEntityPhysicsStateGroupBase),
    nameof(MyEntityPhysicsStateGroupBase.IsStillDirty)
)]
internal static class GhostDirtyPatch
{
    private static void Postfix(MyEntityPhysicsStateGroupBase __instance, ref bool __result)
    {
        if (
            !__result
            && GhostGrids.Any
            && __instance.Entity != null
            && GhostGrids.MotionOf(__instance.Entity.EntityId) is { Moving: true }
        )
            __result = true;
    }
}

/// <summary>
/// SE-2851: a shadow state (<see cref="ShadowCapture"/>) builds the grid's builder without running the scripts' Save():
/// vanilla runs it only when the world is saved, and the stream takes a state every second. The builder then carries the
/// Storage the script holds now.
/// </summary>
[HarmonyPatch(typeof(Sandbox.Game.Entities.Blocks.MyProgrammableBlock), "UpdateStorage")]
internal static class ShadowCaptureStoragePatch
{
    private static bool Prefix() => !ShadowCapture.Active;
}
