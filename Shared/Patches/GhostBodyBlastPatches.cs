using System;
using HarmonyLib;
using Sandbox.Game;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.Weapons;
using VRage.Utils;

namespace ClusterPlugin;

/// <summary>
/// SE-3032: an explosion that came from another node has no owner entity here, and the game takes the player a
/// character's death counts for from that entity. While such an explosion does its damage, the player told with it
/// stands in (<see cref="GhostGrids.BodyBlastBegin"/>).
/// </summary>
[HarmonyPatch(typeof(MyExplosion), nameof(MyExplosion.ApplyVolumetricExplosion))]
internal static class GhostBodyBlastPatch
{
    private static void Prefix(ref MyExplosionInfo __0) => GhostGrids.BodyBlastBegin(ref __0);

    private static void Finalizer() => GhostGrids.BodyBlastEnd();
}

/// <summary>SE-3032: the game's rules for damage between players, for a blast whose shooter is on another node
/// (<see cref="GhostGrids.BodyDamage"/>): no damage to an ally or a faction member where the game gives none, and
/// the kill counts for the shooter.</summary>
[HarmonyPatch(
    typeof(MyCharacter),
    nameof(MyCharacter.DoDamage),
    typeof(float),
    typeof(MyStringHash),
    typeof(bool),
    typeof(long),
    typeof(MyStringHash?)
)]
internal static class GhostBodyBlastDamagePatch
{
    private static bool Prefix(
        MyCharacter __instance,
        MyStringHash damageType,
        ref bool __result,
        out (bool Counts, Action<long> Unknown) __state
    )
    {
        if (GhostGrids.BodyDamage(__instance, damageType, out __state))
            return true;
        __result = false;
        return false;
    }

    private static void Finalizer(
        MyCharacter __instance,
        bool __result,
        (bool Counts, Action<long> Unknown) __state
    )
    {
        if (__state.Counts)
            GhostGrids.BodyDamaged(__instance, __result, __state.Unknown);
    }
}

/// <summary>SE-3032: a missile with a health pool that kills the body it hits flies on without exploding. A ghost
/// character never dies on this node, so the missile would explode at every ghost
/// (<see cref="GhostGrids.MissilePasses"/>).</summary>
[HarmonyPatch(typeof(MyMissile), "HitEntity")]
internal static class GhostBodyMissileHitPatch
{
    private static bool Prefix(MyMissile __instance) =>
        !Sync.IsServer || !GhostGrids.MissilePasses(__instance);
}
