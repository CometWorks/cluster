using HarmonyLib;
using Sandbox.Engine.Multiplayer;
using VRage.Network;

namespace ClusterPlugin;

/// <summary>
/// SE-2228: a source node sends nothing to a client whose view a handover capture exported, until the handover ends.
///
/// The capture exports the client's state-sync and streaming packet ids and its inventory message ids, and the target
/// continues from them. The source used to keep sending that client state sync until the switch, at least the empty
/// packet MyClient.SendUpdate sends every 0.4 s. The target then numbered its packets with ids the client had already
/// had from the source. The client's acknowledgements of the source's packets marked the target's packets with the
/// same ids as delivered, and its duplicate filter could drop a target packet outright. An inventory delta in such a
/// packet was never applied and never sent again, so the client's view of that inventory froze. On the two-machine
/// bed with 220 ms between the hosts, P1-HND-04 failed 2 of 5: a 19-unit transfer showed on one side only.
///
/// The client view stays suspended from the capture's Prune to its Resume (the handover rolled back: sending goes on
/// from the same ids). After Finish (the source released the client) it still gets nothing here: it stays connected until
/// the gateway has switched, and the empty packets of that time took the target's ids as well (SE-3226).
/// </summary>
[HarmonyPatch(typeof(MyReplicationServer), "FilterStateSync")]
public static class SuspendedClientStateSyncPatch
{
    [HarmonyPrefix]
    private static bool Prefix(MyReplicationServer __instance, MyClient client) =>
        !ReplicationClientViewPatch.IsSuspended(__instance, client.State.EndpointId);
}

[HarmonyPatch(typeof(MyClient), "SendEmptyStateSync")]
public static class SuspendedClientKeepAlivePatch
{
    [HarmonyPrefix]
    private static bool Prefix(MyClient __instance) =>
        MyMultiplayer.Static?.ReplicationLayer is not MyReplicationServer server
        || !ReplicationClientViewPatch.IsSuspended(server, __instance.State.EndpointId);
}

[HarmonyPatch(typeof(MyReplicationServer), "RemoveClient")]
public static class SuspendedClientRemovePatch
{
    // A client that left this node is no longer suspended here; if it comes back, sending starts again.
    [HarmonyPostfix]
    internal static void Postfix(MyReplicationServer __instance, Endpoint endpoint) =>
        ReplicationClientViewPatch.Finish(__instance, endpoint);
}
