using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Replication.History;
using Sandbox.Game.Replication.StateGroups;
using Shared.Patches;
using VRage.Game.Entity;
using VRage.Network;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-2849: what keeps a ghost grid (<see cref="GhostGrids"/>) a picture. The update orchestrator never takes the grid,
/// its blocks or its subparts, so nothing of it runs; and the replication sends its clients the velocities the ghost
/// moves with, which a body out of the Havok world does not have, keeps its physics state group dirty while it moves
/// and gives it the priority a simulated grid would have.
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
/// SE-3033: the game sends a grid's movement at high priority while its body accelerates. A ghost's body is out of the
/// Havok world and never does, so the ghost's fed acceleration counts instead, and so does a grid just built in place
/// of one the clients had (<see cref="GhostGrids.Boost"/>).
/// </summary>
[HarmonyPatch(
    typeof(MyEntityPhysicsStateGroupBase),
    nameof(MyEntityPhysicsStateGroupBase.IsHighPriority),
    MethodType.Getter
)]
internal static class GhostPriorityPatch
{
    private static void Postfix(MyEntityPhysicsStateGroupBase __instance, ref bool __result)
    {
        if (!__result && __instance.Entity != null && GhostGrids.HighPriority(__instance.Entity))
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

/// <summary>
/// SE-2940: a player's transfer from or to a ghost's inventory is refused. The ghost only shows what the simulating node
/// holds, so items taken from it would exist twice and items put into it would be lost. It includes the seconds after a
/// flip's T, when a body still here stands beside its unit's ghost. So is one from or to a pilot that left its seat
/// since T, and to a body already released (<see cref="CharacterUnits.InventoryFrozen"/>).
/// </summary>
[HarmonyPatch]
internal static class GhostInventoryTransferPatch
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(
            typeof(MyInventory),
            "InventoryTransferItem_Implementation"
        );
        yield return AccessTools.Method(
            typeof(MyInventory),
            "InventoryTransferItemPlanner_Implementation"
        );
    }

    private static bool Prefix(MyInventory __instance, long destinationOwnerId) =>
        !GhostInventory.Refuses(__instance.Owner)
        && !GhostInventory.Refuses(MyEntities.GetEntityById(destinationOwnerId));
}

internal static class GhostInventory
{
    internal static bool Refuses(MyEntity owner) =>
        GhostGrids.IsGhost(owner)
        || GhostMoney.IsCopy(owner)
        || CharacterUnits.InventoryFrozen(owner);
}

/// <summary>SE-2940: nor is anything dropped out of a ghost's inventory, picked up into it or eaten from it.</summary>
[HarmonyPatch]
internal static class GhostInventoryDropPatch
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(MyInventory), "DropItem_Implementation");
        yield return AccessTools.Method(typeof(MyInventory), "RemoveItemsAt_Request");
        yield return AccessTools.Method(typeof(MyInventory), "PickupItem_Implementation");
        yield return AccessTools.Method(typeof(MyInventory), "InventoryConsumeItem_Implementation");
    }

    private static bool Prefix(MyInventory __instance) => !GhostInventory.Refuses(__instance.Owner);
}
