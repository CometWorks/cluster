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
/// Blocks, their components and inventories are all looked up by the block's entity id, once. When a panel breaks off a
/// station that the client is still loading, its message comes before the piece's last data, and the client finds the
/// station's old panel, which then goes. The object stays with that one for good: the new panel shows no new text and
/// can't be switched. So what the client may have had before waits until the client has confirmed what it hangs under
/// (<see cref="WaitsForParent"/>): the client can't load the piece as long as it has another block with the same id.
/// </para>
/// <para>
/// No removal for blocks: the game sends one when a block changes its grid, and there are several times as many of them.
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

    private static bool FoundByBlock(IMyReplicable one) =>
        one
            is MyTerminalReplicable
                or MyInventoryReplicable
                or MyEventProxyEntityComponentReplicable;

    /// <summary>The game is about to create <paramref name="replicable"/> for the client. True: not yet, the client hasn't
    /// confirmed what it hangs under.</summary>
    internal static bool WaitsForParent(
        MyReplicationServer server,
        IMyReplicable replicable,
        MyClient client
    )
    {
        if (
            client?.State == null
            || ReplicationNetworkIdPatch.IsDetachedProxy(replicable)
            || client.HasReplicable(replicable)
            || !FoundByBlock(replicable) && !replicable.IsReadyForReplication
            || replicable.GetParent() is not { } parent
            || parent is not (MyCubeGridReplicable or MyTerminalReplicable)
            || !(
                FoundByBlock(replicable)
                    ? WaitsFor(server, replicable, parent, client)
                    // The game sends the rest, like a safe zone block's component, right after the block.
                    : !client.HasReplicable(parent) && BlockWaits(server, parent, client)
            )
        )
            return false;
        KeptView.Count("partsWaited");
        return true;
    }

    private static bool BlockWaits(
        MyReplicationServer server,
        IMyReplicable block,
        MyClient client
    ) =>
        block is MyTerminalReplicable
        && block.GetParent() is MyCubeGridReplicable grid
        && client.HasReplicable(grid)
        && WaitsFor(server, block, grid, client);

    internal static bool WaitsFor(
        MyReplicationServer server,
        IMyReplicable part,
        IMyReplicable parent,
        MyClient client
    )
    {
        // The game goes through all that is below a grid while it sends it, so a component's turn comes while its block
        // waits. The client drops what comes before its parent, and doesn't answer: the node would count it as given.
        if (!client.Replicables.TryGetValue(parent, out MyReplicableClientData data))
            return BlockWaits(server, parent, client);
        if (
            !StableNetworkIds.Enabled
            || !data.IsPending
            || !Clients.TryGetValue(client.State, out Known known)
        )
            return false;
        uint id = server.GetNetworkIdByObject(part).Value;
        return StableNetworkIds.IsStable(id) && (known.Arrived || known.Sent.Contains(id));
    }

    /// <summary>The client has confirmed <paramref name="parent"/>: what waited for it goes out.</summary>
    internal static void Confirmed(
        MyReplicationServer server,
        IMyReplicable parent,
        Endpoint endpoint
    )
    {
        if (
            !server.m_clientStates.TryGetValue(endpoint, out MyClient client)
            || !client.IsReplicableReady(parent)
        )
            return;
        foreach (IMyReplicable child in server.m_replicables.GetChildren(parent).ToArray())
            if (FoundByBlock(child) && !client.HasReplicable(child))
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
        if (!StableNetworkIds.Enabled || !FoundByBlock(obj) || !StableNetworkIds.IsStable(id))
            return;
        Known known = Clients.GetOrCreateValue(client.State);
        bool before = !known.Sent.Add(id);
        if (!Concerns(obj, id))
            return;
        // One that it holds is its good copy.
        if (!before && !known.Arrived || KeptView.Holds(clientEndpoint.Id.Value, id))
            return;
        KeptView.Count("componentRemovals");
        ReplicationClientViewPatch.SendDestroy(__instance, clientEndpoint, id);
    }
}
