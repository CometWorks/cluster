using ClusterPlugin;
using HarmonyLib;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
using VRage.Game.Entity.UseObject;
using VRage.Network;

namespace Shared.Patches;

/// <summary>
/// SE-2964: a remote control take on a grid whose unit this node stopped for a flip is refused through the game's own
/// failure path (<c>UseFailureCallback</c> with AccessDenied, raised to the sender for a client's request). A granted
/// take would control the stopped copy and end with it, leaving the client without its body until it reconnects.
/// Every other request on such a grid is dropped by <see cref="MyReplicationServerPatch"/>; this one gets an answer,
/// so the client's take ends at once. Cameras need no gate: <c>MyCameraBlock.RequestSetView</c> runs on the client
/// only.
/// <para>SE-3034: a take the block can't grant yet waits in <see cref="RemoteTakes"/>.</para>
/// </summary>
[HarmonyPatch(typeof(MyRemoteControl))]
public static class MyRemoteControlPatch
{
    [HarmonyPrefix]
    [HarmonyPatch("RequestUseMessage")]
    private static bool RequestUseMessagePrefix(
        MyRemoteControl __instance,
        UseActionEnum useAction,
        long usedById
    )
    {
        RemoteTakes.Forget();
        long grid = __instance.CubeGrid?.EntityId ?? 0;
        if (!GhostGrids.StoppedHere(grid))
            return !RemoteTakes.Hold(__instance, useAction, usedById);
        GhostGrids.RequestRefused(
            grid,
            "remote control " + __instance.EntityId + " use by " + usedById,
            "access denied"
        );
        if (MyEventContext.Current.IsLocallyInvoked)
            __instance.UseFailureCallback(useAction, usedById, UseActionResult.AccessDenied);
        else
            MyMultiplayer.RaiseEvent(
                __instance,
                (MyRemoteControl x) => x.UseFailureCallback,
                useAction,
                usedById,
                UseActionResult.AccessDenied,
                MyEventContext.Current.Sender
            );
        return false;
    }

    [HarmonyPrefix]
    [HarmonyPatch("RequestRelease")]
    private static void RequestReleasePrefix() => RemoteTakes.Forget();
}
