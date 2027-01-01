using System.Collections.Generic;
using System.Linq;
using ClusterPlugin;
using HarmonyLib;
using Sandbox.Engine.Multiplayer;
using VRage.Game;
using VRage.Library.Utils;
using VRage.Network;

namespace Shared.Patches;

/// <summary>
/// Slew regular-node replication time to the
/// generation-fenced World Authority game clock. Without the seam the vanilla SimulationTimeWithSpeed result
/// is returned unchanged.
/// </summary>
[HarmonyPatch(typeof(MyMultiplayerServerBase), nameof(MyMultiplayerServerBase.GetUpdateTime))]
public static class MyMultiplayerServerBasePatch
{
    // ClusterPlugin patch point: ReplicationClockPatch.Postfix
    [HarmonyPostfix]
    private static void Postfix(ref MyTimeSpan __result)
    {
        var seam = MyMultiplayerServerBaseSeams.ClusterAdjustUpdateTime;
        if (seam != null)
            __result = seam(__result);
    }
}

/// <summary>
/// Runs the seam before vanilla answers a client's world request, while whatever the server sends that client is
/// still dropped by the FLUSH at the end of the world snapshot. Inert while the seam is null.
/// </summary>
[HarmonyPatch(typeof(MyMultiplayerServerBase), "OnWorldRequest")]
public static class MyMultiplayerServerBaseWorldRequestPatch
{
    [HarmonyPrefix]
    private static void Prefix(EndpointId sender) =>
        MyMultiplayerServerBaseSeams.ClusterBeforeWorldRequest?.Invoke(sender.Value);
}

/// <summary>
/// SE-3297: a joining client gets only its own reputations. A player in an NPC faction sees another player by that
/// player's reputation with this faction, which the client then lacks, so neutral and friendly players look hostile.
/// The reputations with NPC factions that have players in them stay in the world it gets.
/// </summary>
[HarmonyPatch(typeof(MyMultiplayerServerBase), "CleanUpData")]
public static class MyMultiplayerServerBaseCleanUpDataPatch
{
    [HarmonyPrefix]
    private static void Prefix(
        MyObjectBuilder_World worldData,
        out List<MyObjectBuilder_PlayerFactionRelation> __state
    ) => __state = worldData.Checkpoint.Factions?.RelationsWithPlayers;

    // A worker thread runs this, so it reads nothing but the world it was given.
    [HarmonyPostfix]
    private static void Postfix(
        MyObjectBuilder_World worldData,
        long senderIdentity,
        List<MyObjectBuilder_PlayerFactionRelation> __state
    )
    {
        MyObjectBuilder_FactionCollection factions = worldData.Checkpoint.Factions;
        if (__state == null || factions?.Factions == null)
            return;
        HashSet<long> npcs = new(worldData.Checkpoint.NonPlayerIdentities ?? new());
        HashSet<long> mixed = factions
            .Factions.Where(faction =>
                faction.FactionType is not (MyFactionTypes.None or MyFactionTypes.PlayerMade)
                && faction.Members?.Exists(member => !npcs.Contains(member.PlayerId)) == true
            )
            .Select(faction => faction.FactionId)
            .ToHashSet();
        if (mixed.Count > 0)
            factions.RelationsWithPlayers.AddRange(
                __state.Where(one =>
                    one.PlayerId != senderIdentity
                    && !npcs.Contains(one.PlayerId)
                    && mixed.Contains(one.FactionId)
                )
            );
    }
}
