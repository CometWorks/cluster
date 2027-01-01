using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Sandbox.Game.Entities.Blocks;

namespace ClusterPlugin;

/// <summary>SE-3255: the game tells the clients of a new text or image on a screen, and nobody on the server. Scripts,
/// mods and players all end up here.</summary>
[HarmonyPatch]
internal static class ScreenChangedPatch
{
    private static IEnumerable<MethodBase> TargetMethods() =>
        [
            AccessTools.Method(
                typeof(MyTextPanelComponent),
                nameof(MyTextPanelComponent.UpdateText),
                [typeof(string), typeof(bool)]
            ),
            AccessTools.Method(
                typeof(MyTextPanelComponent),
                nameof(MyTextPanelComponent.UpdateText),
                [typeof(System.Text.StringBuilder), typeof(bool)]
            ),
            AccessTools.Method(
                typeof(MyTextPanelComponent),
                nameof(MyTextPanelComponent.SelectItems)
            ),
            AccessTools.Method(
                typeof(MyTextPanelComponent),
                nameof(MyTextPanelComponent.RemoveItems)
            ),
        ];

    private static void Prefix(
        MyTextPanelComponent __instance,
        out (string Text, int Images) __state
    ) => __state = (__instance.Text, __instance.SelectedTexturesToDraw.Count);

    /// <summary>The text is the same string unless another one was set.</summary>
    private static void Postfix(MyTextPanelComponent __instance, (string Text, int Images) __state)
    {
        if (
            !ReferenceEquals(__state.Text, __instance.Text)
            || __state.Images != __instance.SelectedTexturesToDraw.Count
        )
            GhostGrids.ScreenChanged(__instance.m_block);
    }
}
