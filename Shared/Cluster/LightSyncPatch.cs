using HarmonyLib;
using Sandbox.Game.EntityComponents;
using SpaceEngineers.Game.Entities.Blocks;

namespace ClusterPlugin;

/// <summary>
/// SE-3168: a light that is built from a saved one has its color, radius and falloff, but the game leaves the values it
/// syncs of them at 0. A client that builds the light the same way has 0 there too, so the difference never shows. A client
/// that kept its copy over a node change has what a player set last, takes the 0 for a change, and the light goes black.
/// </summary>
[HarmonyPatch(typeof(MyLightingLogic), nameof(MyLightingLogic.Initialize))]
internal static class LightSyncPatch
{
    private static void Postfix(MyLightingLogic __instance)
    {
        // The heat vent sets its own, from the heat.
        if (!KeptView.Enabled || __instance.m_sync is not { } sync || sync is MyHeatVentBlock)
            return;
        sync.LightColorSync.Value = __instance.Color;
        sync.LightRadiusSync.Value = __instance.IsReflector
            ? __instance.ReflectorRadius
            : __instance.Radius;
        sync.LightFalloffSync.Value = __instance.Falloff;
    }
}
