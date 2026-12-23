using ClusterPlugin;
using HarmonyLib;
using Sandbox.Game.Replication;
using VRage.Library.Collections;
using VRage.Network;

namespace Shared.Patches;

/// <summary>
/// Makes a character replicable's far-broadcaster dependencies follow its radio receiver's found/lost
/// events (see <see cref="MyCharacterReplicableSeams.HookRadioReceiver"/>). A postfix on <c>OnHook</c>,
/// applied only while clustered.
/// </summary>
[HarmonyPatch(typeof(MyCharacterReplicable), "OnHook")]
public static class MyCharacterReplicablePatch
{
    [HarmonyPostfix]
    private static void OnHookPostfix(MyCharacterReplicable __instance)
    {
        MyCharacterReplicableSeams.HookRadioReceiver(__instance);
    }
}

/// <summary>
/// SE-3033: a body seated in a grid the client had before goes to that client with its builder, not as the ids of a
/// seat and a body the client is expected to have (see <see cref="GhostGrids.SaveSeatedBody"/>).
/// </summary>
[HarmonyPatch(typeof(MyCharacterReplicable), nameof(MyCharacterReplicable.OnSave))]
public static class MyCharacterReplicableSeatedPatch
{
    [HarmonyPrefix]
    private static bool OnSavePrefix(
        MyCharacterReplicable __instance,
        BitStream stream,
        Endpoint clientEndpoint,
        ref bool __result
    )
    {
        if (!GhostGrids.SaveSeatedBody(__instance, stream, clientEndpoint))
            return true;
        __result = true;
        return false;
    }
}
