using ClusterPlugin;
using HarmonyLib;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.EntityComponents;
using VRage.Game.Entity.UseObject;
using VRage.Network;

namespace Shared.Patches;

/// <summary>
/// SE-2964: the take of a turret, searchlight or turret controller on a grid whose unit this node stopped for a flip
/// is refused through the game's own failure path, like the remote control's (<see cref="MyRemoteControlPatch"/>).
/// The request is a static event that names the block by id, so <see cref="MyReplicationServerPatch"/> does not see
/// which grid it is for.
/// </summary>
[HarmonyPatch(typeof(MyTurretController), "RequestUseMessageStatic")]
public static class MyTurretControllerPatch
{
    [HarmonyPrefix]
    private static bool RequestUseMessageStaticPrefix(
        UseActionEnum useAction,
        long usedById,
        long entityId
    )
    {
        if (!GhostGrids.AnyStopped)
            return true;
        long grid = (MyEntities.GetEntityById(entityId) as MyCubeBlock)?.CubeGrid?.EntityId ?? 0;
        if (!GhostGrids.StoppedHere(grid))
            return true;
        GhostGrids.RequestRefused(
            grid,
            "turret " + entityId + " use by " + usedById,
            "access denied"
        );
        if (MyEventContext.Current.IsLocallyInvoked)
            MyTurretController.UseFailureStatic(
                useAction,
                usedById,
                UseActionResult.AccessDenied,
                entityId
            );
        else
            MyMultiplayer.RaiseStaticEvent(
                x => MyTurretController.UseFailureStatic,
                useAction,
                usedById,
                UseActionResult.AccessDenied,
                entityId,
                MyEventContext.Current.Sender
            );
        return false;
    }
}
