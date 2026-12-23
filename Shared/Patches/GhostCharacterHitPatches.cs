using HarmonyLib;
using Sandbox.Game.Entities.Character;
using VRage.Utils;

namespace ClusterPlugin;

/// <summary>
/// SE-3032: every damage to a character ends in this method (bullets, missiles, tools, thruster flames, contacts,
/// bites, blasts). A ghost takes none here: the call goes to the node that simulates the body when its cause is on
/// this node (<see cref="GhostCharacters.RelayDamage"/>), and that node decides what hurts. Returns at once while
/// the node has no ghost character.
/// </summary>
[HarmonyPatch(
    typeof(MyCharacter),
    nameof(MyCharacter.DoDamage),
    typeof(float),
    typeof(MyStringHash),
    typeof(bool),
    typeof(long),
    typeof(MyStringHash?)
)]
internal static class GhostCharacterHitPatch
{
    private static bool Prefix(
        MyCharacter __instance,
        float damage,
        MyStringHash damageType,
        bool updateSync,
        long attackerId,
        MyStringHash? extraInfo,
        ref bool __result
    )
    {
        if (!GhostCharacters.IsGhost(__instance))
            return true;
        GhostCharacters.OnDamage(__instance, damage, damageType, attackerId);
        GhostCharacters.RelayDamage(
            __instance,
            damage,
            damageType,
            updateSync,
            attackerId,
            extraInfo
        );
        __result = false;
        return false;
    }
}
