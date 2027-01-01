using HarmonyLib;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.Weapons;
using SpaceEngineers.Game.Entities.Blocks;

namespace ClusterPlugin;

/// <summary>
/// SE-3168: like <see cref="LightSyncPatch"/>, the other blocks that load a saved value into a plain field and leave the one
/// the game syncs at its default. A client that kept its copy over a node change would take the default for a change:
/// antennas and beacons out of range, cameras zoomed in all the way, turrets and searchlights turned to the front. The
/// sync defaults test looks for more of them.
/// </summary>
[HarmonyPatch]
internal static class SavedSyncValuesPatch
{
    // It becomes a reflector only after its lighting logic is ready.
    [HarmonyPostfix, HarmonyPatch(typeof(MyReflectorLight), nameof(MyReflectorLight.Init))]
    private static void Reflector(MyReflectorLight __instance)
    {
        if (KeptView.Enabled)
            __instance.LightRadiusSync.Value = __instance.ReflectorRadius;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(MyRadioAntenna), nameof(MyRadioAntenna.Init))]
    private static void Antenna(MyRadioAntenna __instance)
    {
        if (KeptView.Enabled)
            __instance.m_radius.Value = __instance.RadioBroadcaster.BroadcastRadius;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(MyBeacon), nameof(MyBeacon.Init))]
    private static void Beacon(MyBeacon __instance)
    {
        if (KeptView.Enabled)
            __instance.m_radius.Value = __instance.RadioBroadcaster.BroadcastRadius;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(MySpaceBall), nameof(MySpaceBall.Init))]
    private static void SpaceBall(MySpaceBall __instance)
    {
        if (KeptView.Enabled)
            // Without the event: that one turns the broadcaster on at once.
            __instance.m_broadcastSync.m_value = __instance.m_savedBroadcast;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(MyCameraBlock), nameof(MyCameraBlock.Init))]
    private static void Camera(MyCameraBlock __instance)
    {
        if (KeptView.Enabled)
            __instance.m_syncFov.Value = __instance.m_fov;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(MyLargeTurretBase), nameof(MyLargeTurretBase.Init))]
    private static void Turret(MyLargeTurretBase __instance)
    {
        if (KeptView.Enabled)
            __instance.SyncRotationAndOrientation();
    }

    [HarmonyPostfix, HarmonyPatch(typeof(MySearchlight), nameof(MySearchlight.Init))]
    private static void Searchlight(MySearchlight __instance)
    {
        if (KeptView.Enabled)
            __instance.SyncRotationAndOrientation();
    }
}
