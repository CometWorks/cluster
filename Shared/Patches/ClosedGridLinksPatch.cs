using ClusterPlugin;
using HarmonyLib;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.Replication;
using VRage.Network;

namespace Shared.Patches;

/// <summary>When closed antennas and replicables let go of their neighbors, see <see cref="ClosedGridLinks"/>.</summary>
[HarmonyPatch(typeof(MyRadioReceiver), nameof(MyRadioReceiver.OnBeforeRemovedFromContainer))]
public static class ClosedReceiverPatch
{
    [HarmonyPostfix]
    private static void Postfix(MyRadioReceiver __instance) => ClosedGridLinks.Release(__instance);
}

[HarmonyPatch(typeof(MyRadioBroadcaster), nameof(MyRadioBroadcaster.OnBeforeRemovedFromContainer))]
public static class ClosedBroadcasterPatch
{
    [HarmonyPostfix]
    private static void Postfix(MyRadioBroadcaster __instance) =>
        ClosedGridLinks.Release(__instance);
}

[HarmonyPatch(typeof(MyExternalReplicable), "RaiseDestroyed")]
public static class DestroyedReplicablePatch
{
    [HarmonyPostfix]
    private static void Postfix(MyExternalReplicable __instance) =>
        ClosedGridLinks.Release(__instance);
}

[HarmonyPatch(typeof(MyReplicationServer), "AddReplicableDependenciesToLayer")]
public static class LookedReplicablePatch
{
    [HarmonyPrefix]
    private static void Prefix(IMyReplicable rep)
    {
        if (rep is MyExternalReplicable replicable)
            ClosedGridLinks.Looked(replicable);
    }
}

/// <summary>SE-3407: see <see cref="GroupLinks"/>.</summary>
[HarmonyPatch(typeof(MyCubeGrid), nameof(MyCubeGrid.OnRemovedFromScene))]
internal static class GridLinksPatch
{
    [HarmonyPostfix]
    private static void Postfix(MyCubeGrid __instance) => GroupLinks.LeftScene(__instance);
}
