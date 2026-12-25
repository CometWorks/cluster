using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Sandbox.Game.Replication;
using VRage.Network;

namespace ClusterPlugin;

/// <summary>
/// SE-3137: a client can keep the network object of a block's component after the grid is gone. The game looks a component
/// up by its block's entity id alone (MyComponentReplicableBase.FindComponent), so it finds the block of a grid that is
/// just closing or not finished yet, and the object then hangs under no other. A removal of the grid doesn't reach it.
/// With <see cref="StableNetworkIds"/> the next copy of the component has the same id. The client keeps the leftover under
/// it ("Replicated object already exists"), and until the next login the new component gets no update and sends none: a
/// toolbar, a panel's text, a light's settings.
/// <para>
/// So the client is told to remove the id just before it gets the component. It ignores the removal of an id it doesn't
/// have. Both messages take the same ordered channel, one right after the other. Such a message is a packet of its own on
/// the node link, which takes 64 per round trip, so it is left out where the client can't have a leftover: it logged in
/// on this node and never got the component before.
/// </para>
/// <para>
/// Not for blocks: the client doesn't take a block of a closing grid (MyTerminalReplicable.FindBlock), and there are
/// several times as many of them.
/// </para>
/// </summary>
[HarmonyPatch(typeof(MyReplicationServer), "SendReplicationCreate")]
internal static class LeftoverComponentPatch
{
    private sealed class Known
    {
        /// <summary>It came from another node, which may have shown it any component.</summary>
        public bool Arrived;
        public readonly HashSet<uint> Sent = new();
    }

    private static readonly ConditionalWeakTable<MyClientStateBase, Known> Clients = new();

    /// <summary>Before the client that came from another node gets anything from this one.</summary>
    internal static void Arrived(MyClientStateBase client) =>
        Clients.GetOrCreateValue(client).Arrived = true;

    /// <summary>Each node that the client comes to sends it a removal before this object. An id from the Registry is new
    /// to the client.</summary>
    internal static bool Concerns(IMyReplicable obj, uint id) =>
        StableNetworkIds.Enabled
        && obj is MyEventProxyEntityComponentReplicable
        && StableNetworkIds.IsStable(id);

    [HarmonyPrefix]
    internal static void Prefix(
        MyReplicationServer __instance,
        IMyReplicable obj,
        MyClient client,
        Endpoint clientEndpoint
    )
    {
        uint id = __instance.GetNetworkIdByObject(obj).Value;
        if (!Concerns(obj, id))
            return;
        Known known = Clients.GetOrCreateValue(client.State);
        bool before = !known.Sent.Add(id);
        // One that it holds is its good copy.
        if (!before && !known.Arrived || KeptView.Holds(clientEndpoint.Id.Value, id))
            return;
        KeptView.Count("componentRemovals");
        ReplicationClientViewPatch.SendDestroy(__instance, clientEndpoint, id);
    }
}
