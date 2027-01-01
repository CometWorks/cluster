using HarmonyLib;
using Sandbox.Game.World;
using VRage.Network;

namespace Shared.Patches;

/// <summary>The respawn screen sends the grid of every medical room selected on it with this event, but asks for the grid
/// only when the client doesn't have it.</summary>
[HarmonyPatch(typeof(MySession), "OnRequestVicinityInformation")]
public static class MySessionVicinityPatch
{
    // ClusterPlugin patch point: ClusterReplicationDemand.Vicinity
    [HarmonyPrefix]
    private static void OnRequestVicinityInformationPrefix(long entityId) =>
        ClusterReplicationDemand.Vicinity?.Invoke(MyEventContext.Current.Sender.Value, entityId);
}
