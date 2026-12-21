using ClusterPlugin;
using HarmonyLib;
using Sandbox.Engine.Multiplayer;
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
