using HarmonyLib;
using Sandbox.Game.Entities.Cube;

namespace ClusterPlugin;

/// <summary>
/// SE-3228: the game raises CustomDataChanged only for what a client wrote. When this server sets custom data itself (a
/// script, a mod, a plugin), only the clients hear of it. On SetCustomData_Internal, as the one-line
/// RaiseCustomDataChanged can be inlined.
/// </summary>
[HarmonyPatch(typeof(MyTerminalBlock), nameof(MyTerminalBlock.SetCustomData_Internal))]
internal static class CustomDataSetPatch
{
    private static void Prefix(MyTerminalBlock __instance, bool sync, out string __state) =>
        __state = sync ? __instance.CustomData : null;

    /// <summary>The storage keeps the same string unless another text was set.</summary>
    private static void Postfix(MyTerminalBlock __instance, bool sync, string __state)
    {
        if (sync && !ReferenceEquals(__state, __instance.CustomData))
            GhostGrids.CustomDataSet(__instance);
    }
}
