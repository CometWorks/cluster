using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.Multiplayer;
using VRage.Game.Entity;
using VRage.Game.ModAPI.Interfaces;

namespace ClusterPlugin;

/// <summary>
/// SE-2860: an explosion added on this server, at the point where the game sends it to its clients. The nodes that
/// simulate something near it get a copy (<see cref="GhostGrids.ExplosionAdded"/>): a blast next to a ghost damages
/// the real grid on its node, and the clients of the other nodes see it.
/// </summary>
[HarmonyPatch(typeof(MyExplosions), nameof(MyExplosions.AddExplosion))]
internal static class GhostExplosionAddedPatch
{
    private static void Postfix(ref MyExplosionInfo explosionInfo, bool updateSync, bool __result)
    {
        if (__result && updateSync && Sync.IsServer)
            GhostGrids.ExplosionAdded(ref explosionInfo);
    }
}

/// <summary>
/// SE-2860: the damage pass of an explosion takes the attacker's identity from the owner entity. The owner of a
/// missile that crossed nodes, or of an explosion that came from another node, is not on this node, so the identity
/// told with it stands in (<see cref="GhostGrids.BlastAttacker"/>) and the shooter's reputation takes the damage.
/// </summary>
[HarmonyPatch(
    typeof(MyExplosion),
    "ApplyVolumetricDamageToGrid",
    typeof(MyGridExplosion),
    typeof(long),
    typeof(long)
)]
internal static class GhostExplosionAttackerPatch
{
    private static void Prefix(MyExplosion __instance, ref long attackerIdentity)
    {
        if (attackerIdentity == 0 && Sync.IsServer)
            attackerIdentity = GhostGrids.BlastAttacker(
                __instance.m_explosionInfo.ExplosionSphere.Center
            );
    }
}

/// <summary>
/// SE-2860: a blast's damage to a block is what is left after the blocks between it and the center took theirs. In
/// its own grid the game walks the cells; between grids it asks Havok, where a ghost has no body. This lets the walk
/// go on through a ghost's blocks (<see cref="GhostGrids.BlastShield"/>), so another node's hull shields what is
/// behind it as it does on its own node.
/// </summary>
[HarmonyPatch(typeof(MyGridExplosion), "CastPhysicsRay")]
internal static class GhostBlastShieldPatch
{
    private static bool Prefix(
        MyGridExplosion __instance,
        VRageMath.Vector3D fromWorldPos,
        ref MyGridExplosion.MyRaycastDamageInfo __result
    ) => !GhostGrids.BlastShield(__instance, fromWorldPos, ref __result);
}

/// <summary>
/// SE-2860: a ghost's warhead never explodes on the node that only shows it. The real one explodes on its node and
/// the blast comes here by the relay; a second explosion here would double the damage. This stops a detonation, a
/// countdown that ran out (a ghost built or kept while its source counts down counts down too) and whatever else
/// ends in <c>Explode</c>.
/// </summary>
[HarmonyPatch(typeof(MyWarhead), nameof(MyWarhead.Explode))]
internal static class GhostWarheadExplodePatch
{
    private static bool Prefix(MyWarhead __instance) => !GhostGrids.Inert(__instance);
}

/// <summary>
/// SE-2860: an explosion damages every warhead in its sphere as an entity of its own, whatever its grid, and an armed
/// one answers with its own explosion up to half a second later (<c>OnDestroy</c>, <c>ExplodeDelayed</c>). On its
/// own grid the blast removes that warhead in the same frame, so it never goes off; a ghost is indestructible, so its
/// warhead stayed and exploded. A ghost's warhead takes no damage: no countdown starts, no damage event is raised
/// for it and its clients hear nothing of it.
/// </summary>
[HarmonyPatch]
internal static class GhostWarheadDamagePatch
{
    private static MethodBase TargetMethod()
    {
        InterfaceMapping map = typeof(MyWarhead).GetInterfaceMap(typeof(IMyDestroyableObject));
        int index = Array.FindIndex(
            map.InterfaceMethods,
            method => method.Name == nameof(IMyDestroyableObject.DoDamage)
        );
        if (index < 0)
            throw new InvalidOperationException(
                "MyWarhead: IMyDestroyableObject.DoDamage not found"
            );
        return map.TargetMethods[index];
    }

    private static bool Prefix(MyWarhead __instance, ref bool __result)
    {
        if (!GhostGrids.Inert(__instance))
            return true;
        __result = false;
        return false;
    }
}

/// <summary>
/// SE-2860: a block that is removed as destroyed runs its <c>OnDestroy</c> first, and there a tank with gas in it, a
/// block with ammunition in its inventory and an armed warhead start an explosion. A ghost's blocks are never
/// destroyed here: they leave when the node that simulates the grid says so (<see cref="GhostGrids.ShowDamage"/>,
/// which removes them without that step), and the explosions of the real blocks come by the relay.
/// </summary>
[HarmonyPatch(typeof(MyCubeGrid), nameof(MyCubeGrid.RemoveDestroyedBlock))]
internal static class GhostBlockDestroyedPatch
{
    private static bool Prefix(MyCubeGrid __instance) => !GhostGrids.Inert(__instance);
}

/// <summary>
/// SE-2860: for an explosion whose hit entity is a warhead on an indestructible grid, the game removes that warhead
/// and marks its neighbors dirty through the grid's physics without checking that it still has one. A grid that was
/// closed in the 40 ms between the explosion's start and this step stopped the server with a NullReferenceException
/// (a ghost dropped because its unit ended). The explosion goes on without a hit entity when that warhead's grid is
/// gone or is a ghost.
/// </summary>
[HarmonyPatch(typeof(MyExplosion), nameof(MyExplosion.ApplyVolumetricExplosion))]
internal static class GhostExplosionHitWarheadPatch
{
    private static void Prefix(ref MyExplosionInfo __0)
    {
        if (__0.HitEntity is not MyWarhead warhead)
            return;
        MyCubeGrid grid = warhead.SlimBlock?.CubeGrid;
        if (grid?.Physics == null || grid.MarkedForClose || GhostGrids.Inert(grid))
            __0.HitEntity = null;
    }
}

/// <summary>
/// SE-2860: the damage a blast does to a grid depends on the order in which the game takes the grids in its sphere,
/// and that order is the pruning tree's. With explosion.nearestGridFirst on, it is put in a fixed order here
/// (<see cref="GhostGrids.BlastOrder"/>), so the same blast does the same damage on every node, however the grids
/// around it are spread over the nodes. Off by default, as it changes the stock game's results.
/// </summary>
[HarmonyPatch(typeof(MyExplosion), nameof(MyExplosion.ApplyVolumetricExplosion))]
internal static class ExplosionGridOrderPatch
{
    private static void Prefix(ref MyExplosionInfo __0, List<MyEntity> __1) =>
        GhostGrids.BlastOrder(__0.ExplosionSphere.Center, __1);
}
