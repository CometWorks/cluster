using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Sandbox.Game.Replication;
using VRage.Network;
using VRage.Replication;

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
/// The new component could still find the old block, when that is about to go: a panel breaks off a station that the
/// client is still loading, and the component comes before the piece. It would hang under the station's old panel, which
/// then goes, and the panel would show no new text. The client takes no block that is closing, so one that it has
/// confirmed is the new one: a component that it may have had before waits for that (<see cref="WaitsForBlock"/>).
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

    /// <summary>The game is about to create <paramref name="replicable"/> for the client. True: not yet, the client hasn't
    /// confirmed its block.</summary>
    internal static bool WaitsForBlock(
        MyReplicationServer server,
        IMyReplicable replicable,
        MyClient client
    )
    {
        if (
            client?.State == null
            || replicable is not MyEventProxyEntityComponentReplicable
            || ReplicationNetworkIdPatch.IsDetachedProxy(replicable)
            || client.HasReplicable(replicable)
            || replicable.GetParent() is not MyTerminalReplicable block
            || !WaitsFor(server, replicable, block, client)
        )
            return false;
        KeptView.Count("componentsWaited");
        return true;
    }

    internal static bool WaitsFor(
        MyReplicationServer server,
        IMyReplicable component,
        IMyReplicable block,
        MyClient client
    )
    {
        uint id = server.GetNetworkIdByObject(component).Value;
        return client.Replicables.TryGetValue(block, out MyReplicableClientData data)
            && data.IsPending
            && Clients.TryGetValue(client.State, out Known known)
            && (known.Arrived || known.Sent.Contains(id))
            && Concerns(component, id);
    }

    /// <summary>The client has confirmed <paramref name="block"/>: what waited for it goes out.</summary>
    internal static void Confirmed(
        MyReplicationServer server,
        MyTerminalReplicable block,
        Endpoint endpoint
    )
    {
        if (
            !server.m_clientStates.TryGetValue(endpoint, out MyClient client)
            || !client.IsReplicableReady(block)
        )
            return;
        foreach (IMyReplicable child in server.m_replicables.GetChildren(block).ToArray())
            if (child is MyEventProxyEntityComponentReplicable && !client.HasReplicable(child))
                server.AddForClient(child, endpoint, client, true);
    }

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
