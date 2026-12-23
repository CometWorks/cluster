using HarmonyLib;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Replication.ClientStates;
using Sandbox.Game.Replication.History;
using VRage.Game.Entity;
using VRage.Network;
using VRage.Utils;

namespace ClusterPlugin;

/// <summary>
/// SE-3032: what keeps a ghost character (<see cref="GhostCharacters"/>) a picture that can be hit. The update
/// orchestrator never takes it, so it does not walk, fall, breathe or die here. Its clients get the state its own
/// node sent, and the velocity it moves with. Damage to it is not applied. Every patch returns at once while the node
/// has no ghost character.
/// </summary>
[HarmonyPatch(typeof(MyParallelEntityUpdateOrchestrator))]
internal static class GhostCharacterUpdatePatches
{
    [HarmonyPrefix]
    [HarmonyPatch(nameof(MyParallelEntityUpdateOrchestrator.AddEntity))]
    private static bool AddEntityPrefix(MyEntity entity) => !GhostCharacters.IsGhost(entity);

    [HarmonyPrefix]
    [HarmonyPatch(nameof(MyParallelEntityUpdateOrchestrator.EntityFlagsChanged))]
    private static bool EntityFlagsChangedPrefix(MyEntity entity) =>
        !GhostCharacters.IsGhost(entity);
}

/// <summary>SE-3032: a ghost's clients animate it from the state its simulating node sent, not from a body that
/// never runs here.</summary>
[HarmonyPatch(typeof(MyCharacter), nameof(MyCharacter.GetNetState))]
internal static class GhostCharacterStatePatch
{
    private static bool Prefix(MyCharacter __instance, out MyCharacterClientState state) =>
        !GhostCharacters.TryState(__instance, out state);
}

/// <summary>SE-3032: a ghost's snapshot carries the velocity it moves with and counts as active.</summary>
[HarmonyPatch(
    typeof(MySnapshot),
    MethodType.Constructor,
    new[] { typeof(MyEntity), typeof(MyClientInfo), typeof(bool), typeof(bool) }
)]
internal static class GhostCharacterSnapshotPatch
{
    private static void Postfix(ref MySnapshot __instance, MyEntity entity)
    {
        if (GhostCharacters.VelocityOf(entity.EntityId) is not { } velocity)
            return;
        __instance.Active = true;
        if (__instance.ParentId == 0)
            __instance.LinearVelocity = velocity;
    }
}

/// <summary>SE-3032: every damage to a character ends in this method. A ghost takes none here: its simulating node
/// decides what hurts the body.</summary>
[HarmonyPatch(
    typeof(MyCharacter),
    nameof(MyCharacter.DoDamage),
    typeof(float),
    typeof(MyStringHash),
    typeof(bool),
    typeof(long),
    typeof(MyStringHash?)
)]
internal static class GhostCharacterDamagePatch
{
    private static bool Prefix(
        MyCharacter __instance,
        float damage,
        MyStringHash damageType,
        long attackerId,
        ref bool __result
    )
    {
        if (!GhostCharacters.IsGhost(__instance))
            return true;
        GhostCharacters.OnDamage(__instance, damage, damageType, attackerId);
        __result = false;
        return false;
    }
}
