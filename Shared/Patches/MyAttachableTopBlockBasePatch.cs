using ClusterPlugin;
using HarmonyLib;
using Sandbox.Game.Entities.Blocks;

namespace Shared.Patches;

// Each real detachment starts a new grace period, even when the head reattached
// and detached again between two cleanup passes.
[HarmonyPatch(typeof(MyAttachableTopBlockBase), nameof(MyAttachableTopBlockBase.Detach))]
public static class MyAttachableTopBlockBasePatch
{
    [HarmonyPostfix]
    private static void Postfix(MyAttachableTopBlockBase __instance, bool isWelding)
    {
        if (!isWelding && ClusterRuntime.IsClustered)
            CleanupGroup.Detached(__instance);
    }
}
