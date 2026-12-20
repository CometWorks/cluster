using System;
using System.Collections.Generic;
using ClusterPlugin;
using HarmonyLib;
using Sandbox.Definitions;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using SpaceEngineers.Game.World;
using VRageMath;

namespace Shared.Patches;

/// <summary>
/// Raises <see cref="MySpaceRespawnComponentSeams.ClusterCooldownChanged"/> for a respawn-ship spawn:
/// <c>SpawnAtShip</c> calls <c>ResetRespawnCooldown(player.Id)</c>, and a postfix reports that reset once the spawn has run (every path past the reset, including the
/// missing-definition early return, still carries the reset cooldown). Inert while the seam is null.
/// </summary>
[HarmonyPatch(
    typeof(MySpaceRespawnComponent),
    nameof(MySpaceRespawnComponent.SpawnAtShip),
    new[]
    {
        typeof(MyPlayer),
        typeof(string),
        typeof(MyBotDefinition),
        typeof(string),
        typeof(Color?),
        typeof(long?),
    }
)]
public static class MySpaceRespawnComponentPatch
{
    [HarmonyPostfix]
    private static void SpawnAtShipPostfix(MyPlayer player)
    {
        Action<MyPlayer.PlayerId> seam = MySpaceRespawnComponentSeams.ClusterCooldownChanged;
        if (seam == null || !Sync.IsServer || player == null)
            return;
        seam(player.Id);
    }
}

/// <summary>
/// The server's answer to a client asking to respawn (on joining, after a death or after a failed respawn): vanilla
/// reclaims a living body, or opens the respawn screen or respawns automatically as the world settings say. The seam
/// <see cref="MySpaceRespawnComponentSeams.ClusterRespawnScreenRequest"/> can answer instead and skip vanilla. Inert
/// while the seam is null.
/// </summary>
[HarmonyPatch(
    typeof(MySpaceRespawnComponent),
    "RespawnRequest_Implementation",
    new[] { typeof(int) }
)]
public static class MySpaceRespawnComponentRespawnRequestPatch
{
    [HarmonyPrefix]
    private static bool RespawnRequestPrefix(int serialId)
    {
        Func<ulong, int, bool> seam = MySpaceRespawnComponentSeams.ClusterRespawnScreenRequest;
        return seam == null
            || VRage.Network.MyEventContext.Current.IsLocallyInvoked
            || seam(VRage.Network.MyEventContext.Current.Sender.Value, serialId);
    }
}

/// <summary>Normal server respawn choices omit the guest landing, including native automatic respawn, and rooms that
/// can't take a respawn on this node (SE-2911).</summary>
[HarmonyPatch(
    typeof(MySpaceRespawnComponent),
    nameof(MySpaceRespawnComponent.GetAvailableRespawnPoints)
)]
public static class MySpaceRespawnComponentAvailablePointsPatch
{
    [HarmonyPostfix]
    private static void AvailablePointsPostfix(
        ClearToken<MySpaceRespawnComponent.MyRespawnPointInfo> __result
    )
    {
        if (!Sync.IsServer || !ClusterRuntime.IsClustered || ClusterRuntime.IsWorldAuthority)
            return;
        long lobbyGrid = AdminSafeZones.LobbyRespawnGrid;
        // SE-2911: a room on a ghost, a shadow or a unit stopped here can't take a respawn on this node. The World
        // Authority's list has the unit's room, which summons the unit here first.
        __result.List.RemoveAll(point =>
            lobbyGrid != 0 && point.MedicalRoomGridId == lobbyGrid
            || UnitRespawns.NotSimulatedHere(point.MedicalRoomGridId)
        );
    }
}
