using System;
using System.Collections.Generic;
using HarmonyLib;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.Replication;
using VRage.Game.Components;
using VRage.Game.Components.Interfaces;
using VRage.Network;

namespace ClusterPlugin;

/// <summary>
/// SE-3259: closed antennas and replicables let go of their neighbors. Whatever still holds one closed grid (a mod, a
/// cockpit's last pilot) otherwise holds every grid that was in radio range of it or next to it, and those hold their
/// own neighbors. A node closes grids all the time, as ghosts and at handovers, so on a busy one the chain only grows.
///
/// Only the closed side is emptied. The sets of open antennas, which decide who can control what, are the game's own
/// business as before: a closed antenna stays in them until their next scan.
/// </summary>
internal static class ClosedGridLinks
{
    /// <summary>The handlers that wait for a part to leave its entity.</summary>
    internal static readonly AccessTools.FieldRef<
        MyEntityComponentBase,
        Action<IMyEntityComponentBase>
    > BeforeRemoved = Event<MyEntityComponentBase, Action<IMyEntityComponentBase>>(
        "BeforeRemovedFromContainer"
    );
    private static readonly AccessTools.FieldRef<
        MyDataReceiver,
        MyDataReceiver.BroadcasterChangeInfo
    > Found = Event<MyDataReceiver, MyDataReceiver.BroadcasterChangeInfo>("OnBroadcasterFound");
    private static readonly AccessTools.FieldRef<
        MyDataReceiver,
        MyDataReceiver.BroadcasterChangeInfo
    > Lost = Event<MyDataReceiver, MyDataReceiver.BroadcasterChangeInfo>("OnBroadcasterLost");

    private static AccessTools.FieldRef<TOwner, THandler> Event<TOwner, THandler>(string name)
        where TOwner : class => AccessTools.FieldRefAccess<TOwner, THandler>(name);

    /// <summary>The part leaves its closing entity for good. New sets, as a scan may be walking the old ones.</summary>
    internal static void Release(MyRadioReceiver receiver)
    {
        if (!IsClosing(receiver))
            return;
        receiver.m_broadcastersInRange = new HashSet<MyDataBroadcaster>();
        receiver.m_lastBroadcastersInRange = new List<MyDataBroadcaster>();
        Found(receiver) = Lost(receiver) = null;
        BeforeRemoved(receiver) = null;
    }

    /// <summary>
    /// The handlers matter most here: through them an antenna in anyone's set leads to its replicable and its grid.
    /// </summary>
    internal static void Release(MyRadioBroadcaster broadcaster)
    {
        if (!IsClosing(broadcaster))
            return;
        broadcaster.m_receiversInRange = new HashSet<MyDataReceiver>();
        broadcaster.OnBroadcastRadiusChanged = null;
        BeforeRemoved(broadcaster) = null;
    }

    private static bool IsClosing(MyEntityComponentBase part) =>
        ClusterRuntime.IsClustered && Sync.IsServer && part.Entity is { MarkedForClose: true };

    /// <summary>A destroyed replicable takes part in no island any more.</summary>
    internal static void Release(MyExternalReplicable replicable)
    {
        if (!ClusterRuntime.IsClustered || !Sync.IsServer)
            return;
        (List<IMyReplicable> scratch, HashSet<IMyReplicable> neighbors) = Lists(replicable);
        scratch?.Clear();
        neighbors?.Clear();
    }

    /// <summary>
    /// Every replicable whose neighbor lists may hold another one. A node has 100,000 replicables, players look at a
    /// small part of them, and a walk over all is felt on the game thread. Game thread only, as the lists themselves.
    /// </summary>
    private static readonly HashSet<MyExternalReplicable> m_looked = new();

    /// <summary>The game is about to fill the lists of this one for a player's update, the only place that does.</summary>
    internal static void Looked(MyExternalReplicable replicable)
    {
        if (ClusterRuntime.IsClustered)
            m_looked.Add(replicable);
    }

    /// <summary>For the self-test: the next scrub visits this one.</summary>
    internal static bool IsLooked(MyExternalReplicable replicable) => m_looked.Contains(replicable);

    /// <summary>
    /// The game fills a replicable's neighbor lists when a player's update asks for them and leaves them so. One that
    /// stays, like a safe zone, keeps what was next to it when the last player looked. Returns the closed ones dropped.
    /// It is visited again until its lists hold only itself, as an open neighbor may close later.
    /// </summary>
    internal static int ScrubNeighbors()
    {
        int dropped = 0;
        m_looked.RemoveWhere(replicable =>
        {
            (List<IMyReplicable> scratch, HashSet<IMyReplicable> neighbors) = Lists(replicable);
            scratch?.Clear();
            if (neighbors?.Count > 0)
                dropped += neighbors.RemoveWhere(n => n is MyExternalReplicable { IsValid: false });
            return !replicable.IsValid
                || neighbors == null
                || neighbors.Count == 0
                || (neighbors.Count == 1 && neighbors.Contains(replicable));
        });
        return dropped;
    }

    private static readonly Dictionary<
        Type,
        (
            AccessTools.FieldRef<object, List<IMyReplicable>> Scratch,
            AccessTools.FieldRef<object, HashSet<IMyReplicable>> Neighbors
        )
    > m_lists = new();

    /// <summary>Game thread. Both null for a replicable that isn't one of an entity.</summary>
    internal static (List<IMyReplicable> Scratch, HashSet<IMyReplicable> Neighbors) Lists(
        MyExternalReplicable replicable
    )
    {
        Type type = replicable.GetType();
        if (!m_lists.TryGetValue(type, out var fields))
        {
            Type owner = type;
            while (
                owner != null
                && !(
                    owner.IsGenericType
                    && owner.GetGenericTypeDefinition() == typeof(MyEntityReplicableBase<>)
                )
            )
                owner = owner.BaseType;
            if (owner != null)
                fields = (
                    AccessTools.FieldRefAccess<List<IMyReplicable>>(owner, "m_tmpReplicables"),
                    AccessTools.FieldRefAccess<HashSet<IMyReplicable>>(
                        owner,
                        "m_physicalDependencies"
                    )
                );
            m_lists[type] = fields;
        }
        return fields.Scratch == null
            ? default
            : (fields.Scratch(replicable), fields.Neighbors(replicable));
    }
}
