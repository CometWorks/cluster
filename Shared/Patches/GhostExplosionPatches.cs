using HarmonyLib;
using Sandbox.Game;
using Sandbox.Game.Multiplayer;

namespace ClusterPlugin;

/// <summary>
/// SE-2860: an explosion added on this server, at the point where the game sends it to its clients. The nodes that
/// simulate something near it get a copy (<see cref="GhostGrids.ExplosionAdded"/>): a blast next to a ghost damages
/// the real grid on its node, and the clients of the other nodes see it.
/// </summary>
[HarmonyPatch(typeof(MyExplosions), nameof(MyExplosions.AddExplosion))]
internal static class GhostExplosionAddedPatch
{
    private static void Postfix(ref MyExplosionInfo explosionInfo, bool updateSync, bool __result)
    {
        if (__result && updateSync && Sync.IsServer)
            GhostGrids.ExplosionAdded(ref explosionInfo);
    }
}

/// <summary>
/// SE-2860: the damage pass of an explosion takes the attacker's identity from the owner entity. The owner of a
/// missile that crossed nodes, or of an explosion that came from another node, is not on this node, so the identity
/// told with it stands in (<see cref="GhostGrids.BlastAttacker"/>) and the shooter's reputation takes the damage.
/// </summary>
[HarmonyPatch(
    typeof(MyExplosion),
    "ApplyVolumetricDamageToGrid",
    typeof(MyGridExplosion),
    typeof(long),
    typeof(long)
)]
internal static class GhostExplosionAttackerPatch
{
    private static void Prefix(MyExplosion __instance, ref long attackerIdentity)
    {
        if (attackerIdentity == 0 && Sync.IsServer)
            attackerIdentity = GhostGrids.BlastAttacker(
                __instance.m_explosionInfo.ExplosionSphere.Center
            );
    }
}
