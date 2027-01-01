using System.Collections.Generic;
using ClusterPlugin;
using HarmonyLib;
using VRage.Network;
using VRage.Replication;
using VRage.Utils;

namespace ClusterTestPlugin;

/// <summary>SE-3200: the network ids of the removals a node sends to a client that leaves it, one line in the game log for
/// each change of node. The node's own count (destroyedRoots) has the grids in it that the client keeps.</summary>
internal static class PrunedRemovals
{
    private static readonly List<uint> Sent = new();

    public static void Register()
    {
        Harmony harmony = new Harmony("ClusterTestPlugin.PrunedRemovals");
        harmony.Patch(
            AccessTools.Method(typeof(MyReplicationServer), "SendReplicationDestroy"),
            postfix: new HarmonyMethod(typeof(PrunedRemovals), nameof(Removed))
        );
        harmony.Patch(
            AccessTools.Method(
                typeof(ReplicationClientViewPatch),
                nameof(ReplicationClientViewPatch.Prune)
            ),
            prefix: new HarmonyMethod(typeof(PrunedRemovals), nameof(Begin)),
            postfix: new HarmonyMethod(typeof(PrunedRemovals), nameof(End))
        );
    }

    private static void Begin() => Sent.Clear();

    private static void Removed(
        MyReplicationServer __instance,
        IMyReplicable obj,
        List<EndpointId> recipients
    )
    {
        // The recipients the cluster plugin took out are gone from the list by now.
        if (ReplicationClientViewPatch.Pruning != null && recipients.Count != 0)
            Sent.Add(__instance.GetNetworkIdByObject(obj).Value);
    }

    private static void End(Endpoint endpoint) =>
        MyLog.Default.WriteLine(
            $"keep_view_removals client={endpoint.Id.Value} ids=[{string.Join(",", Sent)}]"
        );
}
