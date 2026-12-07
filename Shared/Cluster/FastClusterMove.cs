using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using VRage;
using VRageMath;
using VRageMath.Spatial;

namespace ClusterPlugin;

/// <summary>
/// SE-2505 (physics.fastSoloCluster): a fast member that leaves its Havok cluster gets a cluster of its own instead of
/// a ReorderClusters that rebuilds every cluster around it.
/// </summary>
/// <remarks>
/// MyClusterTree.MoveObject reorders whenever a body's box leaves its cluster's box. The reorder gathers every
/// cluster within IdealClusterSize / 2 (10 km) of the body, removes all their objects from their HkWorlds and adds them
/// to new ones (awake), and splits a body off only once its box, inflated by 10 km, no longer overlaps the others'
/// inflated boxes along the longest axis: about 20 km of clear space. A trade-lane ship at 10 km/s leaves its cluster
/// about once a second, so a ship leaving a crowded place takes the whole crowd through several reorders. Live
/// 2026-12-07: every lane departure from Moon Station put local-node-1 (the Moon node, ~270 grids around the Moon)
/// at sim 0.25-0.6 for 4-10 s; the replay of node-1's member boxes in the real MyClusterTree moves all 267 objects
/// twice in the first 3.5 s of a TL 11 departure.
///
/// Here the fast member and the bodies riding with it (its hierarchy children, other fast members next to it) leave
/// their cluster alone: they are removed from it and added to a new cluster around them, sized like vanilla's lone-body
/// cluster (IdealClusterSize). The clusters left behind keep their objects and their HkWorlds. The new cluster may
/// overlap clusters the member moves away from; that is allowed for clusters BEHIND it only, where nothing can be hit.
/// If the new box would overlap a cluster ahead (an arrival, a lane passing a station), vanilla reorders as before, so
/// the member joins that cluster and collides with what is in it.
///
/// Game-free: whether a cluster object's entity is fast comes in as a predicate (the node's resolves the top-most parent,
/// a door subpart or a connector detector belongs to its grid, and asks PartitionManager's FastMotionTracker), so the
/// self-test and the live replay drive it on a private tree.
/// </remarks>
internal static class FastClusterMove
{
    private static readonly ConcurrentDictionary<long, byte> s_fast = new();

    /// <summary>Solo moves done, bodies they carried, and the objects they left in place (what a reorder would have moved).</summary>
    internal static long Moves,
        Carried,
        LeftInPlace;

    /// <summary>Game thread, FastMotionTracker.Transition: the member ids that are fast now.</summary>
    internal static void SetFast(long entityId, bool fast)
    {
        if (fast)
            s_fast[entityId] = 0;
        else
            s_fast.TryRemove(entityId, out _);
    }

    internal static bool IsFast(long entityId) => s_fast.ContainsKey(entityId);

    /// <summary>Game thread, after each tracker sample: drop members the tracker forgot without a transition (gone).</summary>
    internal static void Retain(Func<long, bool> fast)
    {
        foreach (long id in s_fast.Keys)
            if (!fast(id))
                s_fast.TryRemove(id, out _);
    }

    /// <summary>
    /// Called before MyClusterTree.MoveObject. True = handled, skip vanilla. False = vanilla runs unchanged (the body is
    /// not fast, stays inside its cluster, has a cluster ahead of it, or the tree is not a normal clustered one).
    /// </summary>
    internal static bool TryMoveAlone(
        MyClusterTree tree,
        ulong id,
        BoundingBoxD aabb,
        Func<long, bool> isFast,
        out int leftInPlace
    )
    {
        leftInPlace = 0;
        if (tree.SingleCluster.HasValue || tree.ForcedClusters)
            return false;
        using (tree.m_clustersLock.AcquireExclusiveUsing())
        {
            if (tree.m_suppressClusterReorder)
                return false;
            if (!tree.m_objectsData.TryGetValue(id, out MyClusterTree.MyObjectData data))
                return false;
            MyClusterTree.MyCluster from = data.Cluster;
            if (
                from == null
                || data.ActivationHandler == null
                || data.ActivationHandler.IsStaticForCluster
                || from.AABB.Contains(aabb) == ContainmentType.Contains
                || !isFast(data.EntityId)
            )
                return false;
            Vector3D direction = aabb.Center - data.AABB.Center;
            if (direction.LengthSquared() < 1e-6)
                return false;

            BoundingBoxD box = aabb;
            box.InflateToMinimum(MyClusterTree.IdealClusterSize);
            List<MyClusterTree.MyObjectData> carry = new() { data };
            int stay = 0;
            foreach (ulong other in from.Objects)
            {
                if (
                    other == id
                    || !tree.m_objectsData.TryGetValue(other, out MyClusterTree.MyObjectData o)
                )
                    continue;
                if (o.ActivationHandler == null || o.ActivationHandler.IsStaticForCluster)
                    continue;
                if (box.Intersects(o.AABB) && isFast(o.EntityId))
                    carry.Add(o);
                else
                    stay++;
            }
            foreach (MyClusterTree.MyObjectData o in carry)
                box.Include(o == data ? aabb : o.AABB);
            box.InflateToMinimum(MyClusterTree.IdealClusterSize);

            List<MyClusterTree.MyCluster> overlapping = new();
            tree.m_clusterTree.OverlapAllBoundingBox(ref box, overlapping);
            foreach (MyClusterTree.MyCluster cluster in overlapping)
                if (
                    cluster != from
                    && Vector3D.Dot(direction, cluster.AABB.Center - aabb.Center) > 0
                )
                    return false;

            data.AABB = aabb;
            foreach (MyClusterTree.MyObjectData o in carry)
                tree.RemoveObjectFromCluster(o, batch: false);
            if (from.Objects.Count == 0)
                tree.RemoveCluster(from);
            MyClusterTree.MyCluster solo = tree.CreateCluster(ref box);
            foreach (MyClusterTree.MyObjectData o in carry)
                tree.AddObjectToCluster(solo, o.Id, o.EntityId, batch: false);

            Interlocked.Increment(ref Moves);
            Interlocked.Add(ref Carried, carry.Count);
            Interlocked.Add(ref LeftInPlace, stay);
            leftInPlace = stay;
            return true;
        }
    }
}
