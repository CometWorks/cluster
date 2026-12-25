using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Sandbox.Game.Multiplayer;
using SpaceEngineers.Game.World;
using VRage.Network;

namespace Shared.Patches;

/// <summary>
/// SE-3104: a player who dies right after a change of node asks for the respawn screen twice, for the death and for the
/// arrival of the player on the new node, and got two. The one behind stays open after the respawn, and its own selection
/// takes the room of the other one away. A second request that soon after a screen is dropped, unless the player tried to
/// respawn in between: a failed respawn needs its screen again.
/// </summary>
[HarmonyPatch(typeof(MySpaceRespawnComponent))]
public static class MySpaceRespawnComponentRepeatPatch
{
    private const long SameMs = 3000;

    // Game thread
    private static readonly Dictionary<ulong, long> Shown = new();

    [HarmonyPrefix]
    [HarmonyPatch("RespawnRequest_Implementation")]
    private static bool RequestPrefix() =>
        !Shown.TryGetValue(MyEventContext.Current.Sender.Value, out long at)
        || Environment.TickCount64 - at >= SameMs;

    [HarmonyPrefix]
    [HarmonyPatch(nameof(MySpaceRespawnComponent.CheckCryoExistsAndShowMedicalScreen))]
    private static void ShowPrefix(ulong steamPlayerId)
    {
        long now = Environment.TickCount64;
        foreach (
            ulong old in Shown.Where(x => now - x.Value >= SameMs).Select(x => x.Key).ToArray()
        )
            Shown.Remove(old);
        Shown[steamPlayerId] = now;
    }

    [HarmonyPrefix]
    [HarmonyPatch(
        typeof(MyPlayerCollection),
        "OnRespawnRequest",
        new[] { typeof(MyPlayerCollection.RespawnMsg) }
    )]
    private static void RespawnPrefix() => Shown.Remove(MyEventContext.Current.Sender.Value);
}
