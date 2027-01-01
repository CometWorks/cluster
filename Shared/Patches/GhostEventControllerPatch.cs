using HarmonyLib;
using SpaceEngineers.Game.Entities.Blocks;

namespace ClusterPlugin;

/// <summary>
/// SE-3256: a grid that has left this node stays as a ghost, and its event controllers still listen to its blocks. When
/// the ghost gets what changed on the grid's node, they would run their actions here a second time. The controller there
/// has run them already.
/// </summary>
[HarmonyPatch(typeof(MyEventControllerBlock), nameof(MyEventControllerBlock.TriggerAction))]
internal static class GhostEventControllerPatch
{
    private static bool Prefix(MyEventControllerBlock __instance) =>
        !GhostGrids.IsGhost(__instance.CubeGrid);
}
