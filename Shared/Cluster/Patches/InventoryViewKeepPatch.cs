using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Replication.StateGroups;
using VRage.Network;
using VRage.Utils;

namespace ClusterPlugin;

/// <summary>
/// SE-2052: a client listed some stacks of its character inventory twice (173 plates twice, a tool twice, ...) until
/// it relogged.
///
/// An inventory reaches a client as deltas against the node's record of what the client has (ClientItems), each under
/// the next message id. The client applies a delta only when its id is the next it expects and drops a lower one
/// (MyEntityInventoryStateGroup.ReadInventory). When a node takes an inventory out of a client's view without sending
/// the client a destroy, the client keeps its copy and its message id counter. When the node adds the inventory back
/// (the child repair, a layer refresh), CreateClientData starts a new record at message id 0, filled with the node's
/// items as they are now. The client then drops that many deltas, and the ones after them are relative to a record it
/// never had: a stack the node took out meanwhile stays on the client, and when the same kind comes back as a new
/// stack the client lists both. Live (2026-11-28 22:46), the child repair re-added a character subtree to a client's
/// view; bench P3-INV-REPAIR reproduces the duplicate.
///
/// So a node keeps its record of a client's inventory when it takes the inventory out of the client's view without a
/// destroy (message id, items, unacknowledged deltas), and puts it back when the inventory is added to that view again.
/// A destroy sent to the client, or the client leaving the node, discards it: the client then starts again at 0 too.
///
/// SE-3481: an inventory can also come to the client later than its grid (<see cref="ClientChildRepair"/>). The client has
/// its items from the grid's data. Taking the node's items of now for them, as the game does, hid all that changed in
/// between. The record made with the grid's data stays (<see cref="InventoryViewKeepCreatePatch"/>), and so do the items
/// of an inventory that alone was destroyed on the client, as its block is still there.
/// </summary>
public static class InventoryViewKeep
{
    private sealed class Kept
    {
        public uint MessageId;
        public List<MyEntityInventoryStateGroup.ClientInvetoryData> Items;
        public List<MyEntityInventoryStateGroup.InventoryDeltaInformation> Unsent;
    }

    private static readonly ConditionalWeakTable<
        MyEntityInventoryStateGroup,
        Dictionary<Endpoint, Kept>
    > m_kept = new ConditionalWeakTable<MyEntityInventoryStateGroup, Dictionary<Endpoint, Kept>>();

    internal static long Restored;

    /// <summary>Remembers the node's record of what the client holds of the inventory.</summary>
    internal static void Keep(MyEntityInventoryStateGroup group, Endpoint endpoint)
    {
        if (
            group.m_clientInventoryUpdate == null
            || !group.m_clientInventoryUpdate.TryGetValue(
                endpoint,
                out MyEntityInventoryStateGroup.InventoryClientData data
            )
        )
            return;
        HashSet<uint> seen = new HashSet<uint>();
        m_kept.GetOrCreateValue(group)[endpoint] = new Kept
        {
            MessageId = data.CurrentMessageId,
            // CreateClientData on an existing record appends the items again; one row per item id
            Items = data.ClientItems.Where(row => seen.Add(row.Item.ItemId)).ToList(),
            Unsent = data
                .SendPackets.Values.Concat(data.FailedIncompletePackets)
                .OrderBy(delta => delta.MessageId)
                .ToList(),
        };
    }

    /// <summary>
    /// An adopt left out a view entry the client holds (its replicable not ready or valid here yet): the source's
    /// message ids and record of the client's items are kept for when this node adds it to the client's view. Without a
    /// record from the source (it had nothing waiting) the client holds what the inventory holds now, frozen since.
    /// </summary>
    internal static void KeepExported(
        IEnumerable<IMyStateGroup> groups,
        Endpoint endpoint,
        List<uint> messageIds,
        List<InventoryHeld> held
    )
    {
        List<MyEntityInventoryStateGroup> inventories = groups
            .OfType<MyEntityInventoryStateGroup>()
            .ToList();
        if (messageIds.Count != inventories.Count)
            return;
        for (int i = 0; i < inventories.Count; i++)
        {
            InventoryHeld record = held.FirstOrDefault(each => each.Group == i);
            List<MyEntityInventoryStateGroup.ClientInvetoryData> items =
                record != null && record.ItemsSaid
                    ? ReplicationClientViewPatch.HeldRows(record)
                    : inventories[i]
                        .Inventory.GetItems()
                        .Select(item => new MyEntityInventoryStateGroup.ClientInvetoryData
                        {
                            Item = item,
                            Amount = item.Amount,
                        })
                        .ToList();
            m_kept.GetOrCreateValue(inventories[i])[endpoint] = new Kept
            {
                MessageId = messageIds[i],
                Items = items,
                Unsent =
                    record?.Unsent.Select(InventoryDeltaWire.Read).ToList()
                    ?? new List<MyEntityInventoryStateGroup.InventoryDeltaInformation>(),
            };
        }
    }

    /// <summary>The client was told to destroy the inventory, or left: its next copy starts at message id 0.</summary>
    internal static void Forget(MyEntityInventoryStateGroup group, EndpointId endpoint)
    {
        if (!m_kept.TryGetValue(group, out Dictionary<Endpoint, Kept> kept))
            return;
        foreach (Endpoint key in kept.Keys.Where(key => key.Id == endpoint).ToList())
            kept.Remove(key);
    }

    /// <summary>The client was told to destroy the inventory's object, and not its block: it still has the items, and its
    /// next copy starts at message id 0.</summary>
    internal static void StartOver(MyEntityInventoryStateGroup group, EndpointId endpoint)
    {
        if (m_kept.TryGetValue(group, out Dictionary<Endpoint, Kept> kept))
            foreach (Endpoint key in kept.Keys.Where(key => key.Id == endpoint))
                (kept[key].MessageId, kept[key].Unsent) = (0, new());
    }

    /// <summary>The client has the items of the grid's data, which this record says. True: there is one.</summary>
    internal static bool Continue(MyEntityInventoryStateGroup group, Endpoint endpoint)
    {
        if (
            group.m_clientInventoryUpdate?.TryGetValue(
                endpoint,
                out MyEntityInventoryStateGroup.InventoryClientData data
            ) != true
        )
            return false;
        data.Dirty = true;
        return true;
    }

    /// <summary>Puts the kept record back on a record CreateClientData just made; true when there was one.</summary>
    internal static bool Restore(MyEntityInventoryStateGroup group, Endpoint endpoint)
    {
        if (
            !m_kept.TryGetValue(group, out Dictionary<Endpoint, Kept> kept)
            || !kept.Remove(endpoint, out Kept record)
            || group.m_clientInventoryUpdate == null
            || !group.m_clientInventoryUpdate.TryGetValue(
                endpoint,
                out MyEntityInventoryStateGroup.InventoryClientData data
            )
        )
            return false;
        data.CurrentMessageId = record.MessageId;
        data.ClientItems.Clear();
        data.ClientItemsSorted.Clear();
        foreach (MyEntityInventoryStateGroup.ClientInvetoryData row in record.Items)
        {
            data.ClientItems.Add(row);
            data.ClientItemsSorted[row.Item.ItemId] = row;
        }
        data.FailedIncompletePackets.AddRange(record.Unsent);
        data.Dirty = true;
        Restored++;
        MyLog.Default?.WriteLine(
            $"client_view_inventory_kept client={endpoint.Id.Value} messageId={record.MessageId} items={record.Items.Count} unsent={record.Unsent.Count} (SE-2052)"
        );
        return true;
    }

    /// <summary>Forgets the kept records of the replicable and everything below it for these clients.</summary>
    internal static void ForgetSubtree(
        MyReplicationServer server,
        IMyReplicable replicable,
        IEnumerable<EndpointId> endpoints
    )
    {
        List<EndpointId> recipients = endpoints.ToList();
        if (recipients.Count == 0)
            return;
        List<IMyReplicable> subtree = new List<IMyReplicable>();
        server.m_replicables.GetAllChildren(replicable, subtree);
        subtree.Add(replicable);
        foreach (IMyReplicable each in subtree)
            if (server.m_replicableGroups.TryGetValue(each, out List<IMyStateGroup> groups))
                foreach (
                    MyEntityInventoryStateGroup group in groups.OfType<MyEntityInventoryStateGroup>()
                )
                foreach (EndpointId endpoint in recipients)
                    if (each == replicable)
                        StartOver(group, endpoint);
                    else
                        Forget(group, endpoint);
    }

    /// <summary>The client left this node (or is adopted afresh): nothing kept for it holds any more.</summary>
    internal static void ForgetClient(MyReplicationServer server, EndpointId endpoint)
    {
        foreach (List<IMyStateGroup> groups in server.m_replicableGroups.Values)
        foreach (MyEntityInventoryStateGroup group in groups.OfType<MyEntityInventoryStateGroup>())
            Forget(group, endpoint);
    }
}

[HarmonyPatch(
    typeof(MyEntityInventoryStateGroup),
    nameof(MyEntityInventoryStateGroup.DestroyClientData)
)]
public static class InventoryViewKeepDestroyPatch
{
    [HarmonyPrefix]
    private static void Prefix(
        MyEntityInventoryStateGroup __instance,
        MyClientStateBase forClient
    ) => InventoryViewKeep.Keep(__instance, forClient.EndpointId);
}

[HarmonyPatch(
    typeof(MyEntityInventoryStateGroup),
    nameof(MyEntityInventoryStateGroup.CreateClientData),
    new[] { typeof(MyClientStateBase) }
)]
public static class InventoryViewKeepCreatePatch
{
    // The game would add its own items to a record that is there already, and take these for the client's.
    [HarmonyPrefix]
    private static bool Prefix(
        MyEntityInventoryStateGroup __instance,
        MyClientStateBase forClient,
        out bool __state
    ) => !(__state = InventoryViewKeep.Continue(__instance, forClient.EndpointId));

    [HarmonyPostfix]
    private static void Postfix(
        MyEntityInventoryStateGroup __instance,
        MyClientStateBase forClient,
        bool __state
    )
    {
        if (InventoryViewKeep.Restore(__instance, forClient.EndpointId) || __state)
            MyMultiplayer.GetReplicationServer()?.AddToDirtyGroups(__instance);
    }
}

/// <summary>SE-3481: the game makes no record for the first client that gets the inventory in a grid's data.</summary>
[HarmonyPatch(
    typeof(MyEntityInventoryStateGroup),
    nameof(MyEntityInventoryStateGroup.RefreshClientData)
)]
public static class InventoryFirstRecordPatch
{
    [HarmonyPrefix]
    internal static void Prefix(MyEntityInventoryStateGroup __instance) =>
        __instance.m_clientInventoryUpdate ??= new();
}

[HarmonyPatch(typeof(MyReplicationServer), "SendReplicationDestroy")]
public static class InventoryViewKeepSendDestroyPatch
{
    [HarmonyPrefix]
    private static void Prefix(
        MyReplicationServer __instance,
        IMyReplicable obj,
        List<EndpointId> recipients
    ) => InventoryViewKeep.ForgetSubtree(__instance, obj, recipients);
}

[HarmonyPatch(typeof(MyReplicationServer), "RemoveClient")]
public static class InventoryViewKeepRemoveClientPatch
{
    // Postfix: RemoveClient takes every replicable out without a destroy first, which keeps them all.
    [HarmonyPostfix]
    private static void Postfix(MyReplicationServer __instance, Endpoint endpoint) =>
        InventoryViewKeep.ForgetClient(__instance, endpoint.Id);
}
