using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using HarmonyLib;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Replication;
using VRage.Game.Components;
using VRage.Network;

namespace ClusterPlugin;

/// <summary>
/// SE-3007, SE-3072: the network ids of grids, bodies, asteroids, safe zones, floating objects and bags are calculated
/// from what the object is (its type, its entity id, which part of the entity), so every copy of it on every node,
/// ghost, shadow or simulated, has the same ids and nothing has to be sent for it. A client knows an object by its
/// network id alone, so it can keep its copy when another node takes the client over (<see cref="KeptView"/>).
/// <para>
/// The ids start above the blocks the Registry gives out (64k ids each, from 1 up). 0 is the only id the game reserves.
/// When a calculated id is taken, the object gets one of the Registry's ids and a client doesn't keep it.
/// </para>
/// <para>
/// SE-3199: grids, bodies and safe zones share the top quarter of the numbers, and everything else stays below it. A
/// client loses all of such an object when its id is taken, at every change of the node, and a node has hundreds of
/// thousands of ids for blocks and what is in them.
/// </para>
/// <para>
/// Every node has to calculate the same ids: builds with different formulas must not run in one cluster
/// (Compatibility.cs).
/// </para>
/// </summary>
internal static class StableNetworkIds
{
    private const uint First = 1u << 28;

    /// <summary>The first id of grids, bodies and safe zones.</summary>
    private const uint FirstRoot = 3u << 30;

    /// <summary>Set in the keys of grids, bodies and safe zones and of their state groups, clear in all others.</summary>
    private const ulong RootBit = 1UL << 63;

    private static long m_given,
        m_taken,
        m_takenRoots;

    internal static long Given => Interlocked.Read(ref m_given);
    internal static long Taken => Interlocked.Read(ref m_taken);

    /// <summary>Grids, bodies and safe zones that lack one of their ids. Each is in the log (kept_view_taken).</summary>
    internal static long TakenRoots => Interlocked.Read(ref m_takenRoots);

    /// <summary>The self-test made this one itself.</summary>
    internal static void ForgetTakenRoot() => Interlocked.Decrement(ref m_takenRoots);

    internal static bool Enabled => ClusterConfig.GetBool("flip.keepView");

    /// <summary>The network id of a key: at least <see cref="First"/>, never 0.</summary>
    internal static uint IdOf(ulong key) =>
        IsRoot(key)
            ? FirstRoot + (uint)(key % (uint.MaxValue - FirstRoot))
            : First + (uint)(key % (FirstRoot - First));

    private static bool IsRoot(ulong key) => (key & RootBit) != 0;

    private static ulong Mark(ulong key, bool root) => root ? key | RootBit : key & ~RootBit;

    internal static bool IsStable(uint id) => id >= First;

    /// <summary>The key of the replicable's state group at <paramref name="index"/>.</summary>
    internal static ulong GroupKey(ulong key, int index) =>
        Mark(Mix(key + (ulong)index + 1), IsRoot(key));

    /// <summary>What a replicable is, as 64 bits; 0 for one that has no copy on other nodes.</summary>
    internal static ulong KeyOf(IMyReplicable replicable) =>
        replicable switch
        {
            MyCubeGridReplicable grid => Key(grid, grid.Instance?.EntityId ?? 0),
            MyCharacterReplicable body => Key(body, body.Instance?.EntityId ?? 0),
            MyVoxelReplicable voxel => Key(voxel, voxel.Instance?.EntityId ?? 0),
            MySafeZoneReplicable zone => Key(zone, BlockZoneReplicas.ZoneId(zone.Instance)),
            MyFloatingObjectReplicable item => Key(item, item.Instance?.EntityId ?? 0),
            MyInventoryBagReplicable bag => Key(bag, bag.Instance?.EntityId ?? 0),
            MyCargoContainerInventoryBagReplicable loot => Key(loot, loot.Instance?.EntityId ?? 0),
            MyTerminalReplicable block => Key(block, block.Instance?.EntityId ?? 0),
            MyInventoryReplicable { Instance: MyInventory { Owner: { } owner } inventory } items =>
                Key(items, owner.EntityId, (ulong)(IndexOf(owner, inventory) + 1)),
            MyEventProxyEntityComponentReplicable
            {
                Instance: { Entity: { } entity } component
            } part => Key(
                part,
                entity.EntityId,
                HashOf(component.GetType()) + (ulong)OrdinalOf(entity, component)
            ),
            _ => 0,
        };

    internal static ulong KeyOfGrid(long grid) => Key(typeof(MyCubeGridReplicable), grid);

    private static ulong Key(IMyReplicable replicable, long entity, ulong part = 0) =>
        Key(replicable.GetType(), entity, part);

    private static ulong Key(Type type, long entity, ulong part = 0) =>
        entity == 0
            ? 0
            : Mark(
                Mix(Mix(HashOf(type) ^ (ulong)entity) + part),
                type == typeof(MyCubeGridReplicable)
                    || type == typeof(MyCharacterReplicable)
                    || type == typeof(MySafeZoneReplicable)
            );

    private static int IndexOf(VRage.Game.Entity.MyEntity owner, MyInventory inventory)
    {
        for (int i = 0; i < owner.InventoryCount; i++)
            if (owner.GetInventory(i) == inventory)
                return i;
        return -1;
    }

    /// <summary>Which of the entity's components of this type it is: a gyroscope has one per rotating subpart.</summary>
    private static int OrdinalOf(VRage.ModAPI.IMyEntity entity, MyEntityComponentBase component)
    {
        entity.Components.TryGetComponentIndex(component, out int index);
        return index;
    }

    private static readonly ConcurrentDictionary<Type, ulong> TypeHashes = new();

    /// <summary>FNV-1a of the name: the same in every process.</summary>
    private static ulong HashOf(Type type) =>
        TypeHashes.GetOrAdd(type, one => HashOf(one.FullName));

    internal static ulong HashOf(string text)
    {
        ulong hash = 14695981039346656037;
        foreach (byte each in Encoding.UTF8.GetBytes(text ?? ""))
            hash = (hash ^ each) * 1099511628211;
        return hash;
    }

    /// <summary>The finalizer of splitmix64.</summary>
    internal static ulong Mix(ulong value)
    {
        value = (value ^ (value >> 30)) * 0xbf58476d1ce4e5b9;
        value = (value ^ (value >> 27)) * 0x94d049bb133111eb;
        return value ^ (value >> 31);
    }

    /// <summary>True when the replicable and its state groups have the ids of <paramref name="key"/> here.</summary>
    internal static bool Has(MyReplicationServer server, IMyReplicable replicable, ulong key)
    {
        if (
            key == 0
            || server.GetNetworkIdByObject(replicable).Value != IdOf(key)
            || !server.m_replicableGroups.TryGetValue(replicable, out List<IMyStateGroup> groups)
        )
            return false;
        for (int i = 0; i < groups.Count; i++)
            if (server.GetNetworkIdByObject(groups[i]).Value != IdOf(GroupKey(key, i)))
                return false;
        return true;
    }

    // The game registers a replicable and then its state groups one after the other on the same thread
    // (MyReplicationServer.Replicate). Weak: the last one would keep its closed grid in memory.
    [ThreadStatic]
    private static WeakReference m_owner;

    [ThreadStatic]
    private static ulong m_ownerKey;

    [ThreadStatic]
    private static int m_nextGroup;

    [ThreadStatic]
    private static bool m_told;

    /// <summary>Registers the object under its calculated id. False: it has none, or the id is taken.</summary>
    internal static bool Register(MyReplicationServer server, IMyNetObject obj)
    {
        ulong key = 0;
        if (obj is IMyReplicable replicable)
        {
            (m_owner ??= new WeakReference(null)).Target = replicable;
            m_ownerKey = key = KeyOf(replicable);
            m_nextGroup = 0;
            m_told = false;
        }
        else if (
            obj is IMyStateGroup { Owner: { } owner }
            && m_ownerKey != 0
            && owner == m_owner.Target
        )
            key = GroupKey(m_ownerKey, m_nextGroup++);
        if (key == 0)
            return false;
        NetworkId id = new NetworkId(IdOf(key));
        // Two threads may register at once: asked before, so the game doesn't log a clash, and after.
        if (server.GetObjectByNetworkId(id) == null)
            server.AddNetworkObject(id, obj);
        bool given = server.GetNetworkIdByObject(obj).Equals(id);
        Interlocked.Increment(ref given ? ref m_given : ref m_taken);
        if (!given && IsRoot(key) && !m_told)
        {
            m_told = true;
            Interlocked.Increment(ref m_takenRoots);
            GhostGrids.Log(
                $"kept_view_taken networkId={id.Value} wantedBy={NameOf(obj)} heldBy={NameOf(server.GetObjectByNetworkId(id))}"
            );
        }
        return given;
    }

    /// <summary>The type and entity id, for a state group those of its owner.</summary>
    private static string NameOf(IMyNetObject obj)
    {
        if (obj is IMyStateGroup group)
            return NameOf(group.Owner) + "/" + group.GetType().Name;
        long? entity = obj switch
        {
            IMyEntityReplicable one => one.EntityId,
            MyTerminalReplicable block => block.Instance?.EntityId,
            MyInventoryReplicable items => items.Instance?.Owner?.EntityId,
            MyEventProxyEntityComponentReplicable part => part.Instance?.Entity?.EntityId,
            _ => null,
        };
        return $"{obj?.GetType().Name ?? "nothing"}:{entity ?? 0}";
    }
}

[HarmonyPatch(typeof(MyReplicationLayer), "AddNetworkObjectServer")]
internal static class StableNetworkIdPatch
{
    [HarmonyPrefix]
    private static bool Prefix(MyReplicationLayer __instance, IMyNetObject obj) =>
        !StableNetworkIds.Enabled
        || __instance is not MyReplicationServer server
        || !StableNetworkIds.Register(server, obj);
}
