using ClusterPlugin;
using HarmonyLib;
using Sandbox.Game.SessionComponents;
using VRage.Game;
using VRage.ObjectBuilders;

namespace Shared.Patches;

/// <summary>
/// Reports every change of a player's research (progression) to <see cref="ResearchAuthority"/>, which keeps it in
/// the World Authority. Every postfix is inert while its seam is null.
/// </summary>
[HarmonyPatch(typeof(MySessionComponentResearch))]
public static class MySessionComponentResearchPatch
{
    [HarmonyPostfix]
    [HarmonyPatch("UnlockBlocks")]
    private static void UnlockBlocksPostfix(long identityId, MyDefinitionId researchedBlockId) =>
        MySessionComponentResearchSeams.ClusterUnlocked?.Invoke(identityId, researchedBlockId);

    [HarmonyPostfix]
    [HarmonyPatch("ResetResearchSync")]
    private static void ResetResearchSyncPostfix(long identityId) =>
        MySessionComponentResearchSeams.ClusterReset?.Invoke(identityId);

    [HarmonyPostfix]
    [HarmonyPatch("LockResearchSync")]
    private static void LockResearchSyncPostfix(
        long characterId,
        SerializableDefinitionId itemId
    ) => MySessionComponentResearchSeams.ClusterLocked?.Invoke(characterId, itemId);

    [HarmonyPostfix]
    [HarmonyPatch("ResetResearchForAllSync")]
    private static void ResetResearchForAllSyncPostfix() =>
        MySessionComponentResearchSeams.ClusterResetAll?.Invoke();
}
