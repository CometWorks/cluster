using HarmonyLib;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.Weapons;

namespace ClusterPlugin;

/// <summary>
/// SE-2860: a missile that enters the scene. One that crossed nodes gets its range, lifetime and health pool back,
/// and every missile's course is tested at once (<see cref="GhostGrids.MissileAdded"/>): a missile hits by Havok
/// contact and would fly through a ghost, so one on course for a ghost goes to the node that simulates it.
/// </summary>
[HarmonyPatch(typeof(MyMissile), nameof(MyMissile.OnAddedToScene))]
internal static class GhostMissileAddedPatch
{
    private static void Postfix(MyMissile __instance)
    {
        if (Sync.IsServer)
            GhostGrids.MissileAdded(__instance);
    }
}

/// <summary>
/// SE-2860: a missile ends here (explosion, range, lifetime, destroyed). The nodes whose clients still fly a copy of
/// one that crossed nodes are told (<see cref="GhostGrids.MissileReturned"/>).
/// </summary>
[HarmonyPatch(typeof(MyMissiles), nameof(MyMissiles.Return))]
internal static class GhostMissileReturnPatch
{
    private static void Prefix(MyMissile missile)
    {
        if (Sync.IsServer)
            GhostGrids.MissileReturned(missile);
    }
}
