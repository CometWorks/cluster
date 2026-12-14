using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Sandbox.Engine.Physics;
using Sandbox.Engine.Utils;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.World;
using Shared.Patches;
using VRage;
using VRage.ModAPI;
using VRage.Utils;
using VRageMath;
using VRageMath.Spatial;

namespace ClusterPlugin;

// Placement realms share the game's world and object indexes. The solver still sees all
// worlds, but ordinary placement cannot pull a fast partition into its reorders.
internal static class PartitionPhysics
{
    internal readonly record struct Realm(ulong Partition, bool Fast);

    internal readonly record struct Scope(Realm Realm, MyClusterTree.MyCluster KeepEmpty);

    [ThreadStatic]
    private static Scope currentScope;

    private static readonly ConcurrentDictionary<MyClusterTree.MyCluster, Realm> Worlds = new();
    private static readonly ConcurrentDictionary<ulong, Realm> Bodies = new();
    private static MyClusterTree physicsTree;
    private static volatile bool enabled;

    // Worlds.IsEmpty takes every lock of an empty dictionary, and the query patches read this
    // on every raycast, from worker threads too. Worlds changes on the game thread only.
    private static volatile bool anyWorlds;
    private static long revision = -1;
    private static Dictionary<long, ulong> fastMembers = new();
    private static Dictionary<long, ulong> normalMembers = new();

    // Without physics.partitionOrdinaryWorlds a slowed ship keeps its own world only while it
    // settles: the lanes keep teleporting it after it reads slow, and an untagged lone grid gets
    // a new world on every teleport. After this many frames the world goes back to the game.
    private const long SettleFrames = 600;
    private static readonly ConcurrentDictionary<MyClusterTree.MyCluster, long> SettlingSince =
        new();

    // The last refusal logged per fast partition. Isolate retries every frame, so the same
    // reason is repeated only after this many frames. Game thread only.
    private const long RefusalLogFrames = 600;
    private static readonly Dictionary<ulong, (string Reason, long Frame)> Refusals = new();

    internal static bool HasOverlappingWorlds =>
        enabled && anyWorlds && ReferenceEquals(physicsTree, MyPhysics.Clusters);

    internal static bool AppliesTo(MyClusterTree tree) =>
        enabled && ReferenceEquals(tree, physicsTree);

    internal static bool HasPlacementScope(MyDynamicAABBTreeD index) =>
        enabled
        && ReferenceEquals(index, physicsTree?.m_clusterTree)
        && currentScope.Realm.Partition != 0;

    internal static Scope Enter(Realm realm, MyClusterTree.MyCluster keepEmpty = null)
    {
        Scope previous = currentScope;
        currentScope = new Scope(realm, keepEmpty);
        return previous;
    }

    internal static void Leave(Scope previous) => currentScope = previous;

    private static Realm BodyRealm(ulong body) =>
        Bodies.TryGetValue(body, out Realm realm) ? realm : default;

    private static Realm WorldRealm(MyClusterTree.MyCluster world) =>
        Worlds.TryGetValue(world, out Realm realm) ? realm : default;

    private static ulong MemberPartition(IMyEntity entity, bool fast)
    {
        long id = entity?.GetTopMostParent()?.EntityId ?? 0;
        var members = fast ? Volatile.Read(ref fastMembers) : Volatile.Read(ref normalMembers);
        return members.TryGetValue(id, out ulong partition) && !ClusterRuntime.IsFrozen(id)
            ? partition
            : 0;
    }

    private static ulong FastPartition(IMyEntity entity) => MemberPartition(entity, fast: true);

    internal static void FilterPlacement(
        MyDynamicAABBTreeD index,
        List<MyClusterTree.MyCluster> matches
    )
    {
        if (!enabled || !ReferenceEquals(index, physicsTree?.m_clusterTree))
            return;
        // A teleport can remove the last tagged world before it creates a replacement.
        if (currentScope.Realm.Partition != 0)
            matches.RemoveAll(IsForeign);
        else if (anyWorlds)
            matches.RemoveAll(IsFastWorld);
    }

    private static bool IsFastWorld(MyClusterTree.MyCluster world) => WorldRealm(world).Fast;

    private static bool IsForeign(MyClusterTree.MyCluster world) =>
        WorldRealm(world) != currentScope.Realm;

    internal static void FilterStaticPlacement(MyDynamicAABBTreeD index, List<ulong> matches)
    {
        if (
            enabled
            && ReferenceEquals(index, physicsTree?.m_staticTree)
            && currentScope.Realm.Partition != 0
        )
            matches.Clear();
    }

    internal static void Created(MyClusterTree tree, MyClusterTree.MyCluster world)
    {
        if (AppliesTo(tree) && currentScope.Realm.Partition != 0)
        {
            Worlds[world] = currentScope.Realm;
            anyWorlds = true;
            if (!currentScope.Realm.Fast)
                SettlingSince[world] = MySession.Static.GameplayFrameCounter;
        }
    }

    internal static bool KeepEmpty(MyClusterTree tree, MyClusterTree.MyCluster world) =>
        AppliesTo(tree) && ReferenceEquals(currentScope.KeepEmpty, world);

    internal static void Removed(MyClusterTree tree, MyClusterTree.MyCluster world)
    {
        if (ReferenceEquals(tree, physicsTree) && Worlds.TryRemove(world, out _))
        {
            anyWorlds = !Worlds.IsEmpty;
            SettlingSince.TryRemove(world, out _);
        }
    }

    internal static void Added(MyClusterTree tree, MyClusterTree.MyCluster world, ulong id)
    {
        if (!AppliesTo(tree))
            return;
        Realm realm = WorldRealm(world);
        if (realm.Partition != 0 && tree.m_objectsData[id].ActivationHandler != null)
            Bodies[id] = realm;
        else
            Bodies.TryRemove(id, out _);
    }

    internal static void Forget(MyClusterTree tree, ulong id)
    {
        if (ReferenceEquals(tree, physicsTree))
            Bodies.TryRemove(id, out _);
    }

    // The published standing layout is authoritative for local placement. It may have new IDs
    // awaiting the registry, so eligibility checks the actual live atomic group and freeze state.
    internal static void Update(PartitionManager manager)
    {
        var tree = MyPhysics.Clusters;
        if (!ReferenceEquals(tree, physicsTree))
        {
            enabled = false;
            Worlds.Clear();
            anyWorlds = false;
            SettlingSince.Clear();
            Refusals.Clear();
            Bodies.Clear();
            fastMembers = new();
            normalMembers = new();
            revision = -1;
            physicsTree = tree;
        }

        bool shouldEnable =
            tree != null
            && !tree.SingleCluster.HasValue
            && !tree.ForcedClusters
            && !MyFakes.MP_SYNC_CLUSTERTREE
            && ClusterRuntime.IsServing
            && ClusterConfig.GetBool("physics.partitionWorlds");
        if (!shouldEnable && !enabled)
            return;
        if (enabled == shouldEnable && revision == manager.PhysicsPlacementRevision)
            return;
        // Fast isolation alone: nothing to place while no partition is fast and no world is
        // tagged. PartitionManager re-evaluates every frame, so the revision alone always differs.
        bool ordinaryWorlds =
            shouldEnable && ClusterConfig.GetBool("physics.partitionOrdinaryWorlds");
        if (
            enabled
            && shouldEnable
            && !ordinaryWorlds
            && !anyWorlds
            && Volatile.Read(ref fastMembers).Count == 0
            && Volatile.Read(ref normalMembers).Count == 0
            && !manager.PhysicsPartitions.Any(partition => partition.Fast)
        )
        {
            revision = manager.PhysicsPlacementRevision;
            return;
        }

        if (shouldEnable)
            PartitionPhysicsPlacementPatch.InstallReorderScope();
        enabled = true;
        var groups = new Dictionary<ulong, MyCubeGrid[]>();
        var members = new Dictionary<long, ulong>();
        var ordinary = new Dictionary<long, ulong>();
        // Without ordinary worlds, only partitions that already have a body in a tagged world
        // (a ship that was fast) get ordinary placement.
        var tagged = new HashSet<long>();
        if (shouldEnable && !ordinaryWorlds && anyWorlds)
            using (tree.m_clustersLock.AcquireSharedUsing())
                foreach (var world in Worlds.Keys)
                foreach (ulong id in world.Objects)
                    if (
                        tree.m_objectsData.TryGetValue(id, out var body)
                        && body.ActivationHandler is MyPhysicsBody { Entity: { } entity }
                    )
                        tagged.Add(entity.GetTopMostParent().EntityId);
        if (shouldEnable)
        {
            foreach (var partition in manager.PhysicsPartitions)
            {
                if (partition.HasPending)
                    continue;
                if (partition.Fast)
                {
                    if (!TryReadGroup(partition, out var grids))
                    {
                        LogRefusal(partition.Id, "group_unreadable");
                        continue;
                    }
                    groups.Add(partition.Id, grids);
                    foreach (var grid in grids)
                        members.Add(grid.EntityId, partition.Id);
                }
                else if (ordinaryWorlds || partition.Members.Any(tagged.Contains))
                {
                    foreach (long id in partition.Members)
                        ordinary[id] = partition.Id;
                }
            }
        }

        bool ordinaryChanged =
            normalMembers.Count != ordinary.Count
            || ordinary.Any(pair =>
                !normalMembers.TryGetValue(pair.Key, out ulong id) || id != pair.Value
            );
        Volatile.Write(ref fastMembers, members);
        Volatile.Write(ref normalMembers, ordinary);

        using (tree.m_clustersLock.AcquireExclusiveUsing())
        {
            foreach (var world in Worlds.Keys.ToArray())
            {
                var oldRealm = WorldRealm(world);
                if (oldRealm.Partition == 0)
                    continue;
                var bodies = ReadBodies(tree, world);
                if (!oldRealm.Fast)
                {
                    bool membershipChanged = bodies.Any(body =>
                        OrdinaryPartition(body) != oldRealm.Partition
                    );
                    bool terrainClear = PartitionPhysicsTerrain.CanUseSeparateWorld(world.AABB);
                    ordinaryChanged |= membershipChanged;
                    if (!shouldEnable || !terrainClear || membershipChanged)
                        Rejoin(tree, world, bodies, terrainClear);
                    else if (
                        !ordinaryWorlds
                        && SettlingSince.TryGetValue(world, out long since)
                        && MySession.Static.GameplayFrameCounter - since > SettleFrames
                    )
                        Retag(world, default);
                    continue;
                }

                var group = bodies
                    .Select(b => FastPartition((b.ActivationHandler as MyPhysicsBody)?.Entity))
                    .Distinct()
                    .ToArray();
                bool shipBoundsClear = FastBoundsClear(Bounds(bodies));
                if (group.Length == 1 && group[0] != 0 && shipBoundsClear)
                    Retag(world, new Realm(group[0], true));
                else
                    Rejoin(tree, world, bodies, shipBoundsClear);
            }

            foreach (var (partition, grids) in groups)
                Isolate(tree, partition, grids);
            if (Refusals.Count != 0)
            {
                var fast = manager
                    .PhysicsPartitions.Where(partition => partition.Fast)
                    .Select(partition => partition.Id)
                    .ToHashSet();
                foreach (ulong partition in Refusals.Keys.Where(id => !fast.Contains(id)).ToArray())
                    Refusals.Remove(partition);
            }

            if (ordinaryChanged && shouldEnable && ordinaryWorlds)
            {
                KeepOrdinaryWorlds(tree);
                JoinOverlappingOrdinaryWorlds(tree);
            }
        }
        enabled = shouldEnable;
        revision = manager.PhysicsPlacementRevision;
    }

    private static bool TryReadGroup(PartitionManager.Partition partition, out MyCubeGrid[] grids)
    {
        grids = new MyCubeGrid[partition.Members.Count];
        if (grids.Length == 0)
            return false;
        int i = 0;
        foreach (long id in partition.Members)
        {
            if (
                ClusterRuntime.IsFrozen(id)
                || !MyEntities.TryGetEntityById(id, out MyCubeGrid grid)
                || grid.MarkedForClose
                || grid.IsStatic
                || grid.Physics is not { Enabled: true }
            )
                return false;
            grids[i++] = grid;
        }

        var connected = MyCubeGridGroups.Static.Physical.GetGroup(grids[0]);
        return connected == null
            ? grids.Length == 1
            : connected.Nodes.Count == grids.Length
                && connected.Nodes.All(node => partition.Members.Contains(node.NodeData.EntityId));
    }

    private static MyClusterTree.MyObjectData[] ReadBodies(
        MyClusterTree tree,
        MyClusterTree.MyCluster world
    ) => world.Objects.Select(id => tree.m_objectsData[id]).ToArray();

    private static BoundingBoxD Bounds(IEnumerable<MyClusterTree.MyObjectData> bodies)
    {
        var bounds = BoundingBoxD.CreateInvalid();
        foreach (var body in bodies)
            bounds.Include(body.AABB);
        return bounds;
    }

    private static BoundingBoxD WorldBounds(BoundingBoxD bodyBounds)
    {
        bodyBounds.Inflate(MyClusterTree.IdealClusterSize / 2f);
        bodyBounds.InflateToMinimum(MyClusterTree.IdealClusterSize);
        return bodyBounds;
    }

    private static BoundingBoxD FastBounds(BoundingBoxD bounds) =>
        bounds.GetInflated(MyClusterTree.MinimumDistanceFromBorder);

    private static bool FastBoundsClear(BoundingBoxD bounds) =>
        PartitionPhysicsTerrain.CanUseSeparateWorld(FastBounds(bounds));

    private static ulong OrdinaryPartition(MyClusterTree.MyObjectData body) =>
        body.ActivationHandler is MyPhysicsBody { Entity: MyCubeGrid grid }
            ? MemberPartition(grid, fast: false)
            : 0;

    // Keep the existing HkWorld with the largest surviving group. A native world with
    // shared terrain, an unknown body, or an external constraint stays on native placement.
    private static void KeepOrdinaryWorlds(MyClusterTree tree)
    {
        var worlds = tree.GetClusters().ToArray();
        foreach (var source in worlds)
        {
            if (IsFastWorld(source) || source.Objects.Count == 0)
                continue;
            var groups = ReadBodies(tree, source)
                .GroupBy(OrdinaryPartition)
                .OrderByDescending(group => group.Count())
                .ThenBy(group => group.Key)
                .ToArray();
            if (groups.Any(group => group.Key == 0))
                continue;

            var retained = groups[0];
            bool wholePartition = true;
            foreach (var moving in groups.Skip(1))
            {
                var bodies = moving.ToArray();
                if (!TryMoveOrdinary(tree, source, new Realm(moving.Key, false), bodies))
                    wholePartition = false;
            }

            if (wholePartition && PartitionPhysicsTerrain.CanUseSeparateWorld(source.AABB))
                Retag(source, new Realm(retained.Key, false));
        }
    }

    private static bool TryMoveOrdinary(
        MyClusterTree tree,
        MyClusterTree.MyCluster source,
        Realm realm,
        MyClusterTree.MyObjectData[] bodies
    )
    {
        var roots = bodies.Select(body => (MyPhysicsBody)body.ActivationHandler).ToArray();
        if (PartitionPhysicsTerrain.HasExternalConstraints(roots))
            return false;

        var bounds = Bounds(bodies).GetInflated(MyClusterTree.MinimumDistanceFromBorder);
        var nearby = new List<MyClusterTree.MyCluster>();
        tree.m_clusterTree.OverlapAllBoundingBox(ref bounds, nearby);
        nearby.RemoveAll(world => ReferenceEquals(world, source) || WorldRealm(world) != realm);
        if (nearby.Count != 0)
        {
            if (nearby.Count != 1 || nearby[0].AABB.Contains(bounds) != ContainmentType.Contains)
                return false;
            Transfer(tree, source, nearby[0], bodies);
            return true;
        }

        var destination = WorldBounds(bounds);
        if (
            destination.Size.AbsMax() > MyClusterTree.MaximumClusterSize
            || !PartitionPhysicsTerrain.CanUseSeparateWorld(destination)
        )
            return false;

        Scope previous = Enter(realm);
        try
        {
            var world = tree.CreateCluster(ref destination);
            Transfer(tree, source, world, bodies);
            return true;
        }
        finally
        {
            Leave(previous);
        }
    }

    private static void JoinOverlappingOrdinaryWorlds(MyClusterTree tree)
    {
        var matches = new List<MyClusterTree.MyCluster>();
        foreach (var source in Worlds.Keys.ToArray())
        {
            Realm realm = WorldRealm(source);
            if (realm.Partition == 0 || realm.Fast || source.Objects.Count == 0)
                continue;

            var bounds = source.AABB;
            tree.m_clusterTree.OverlapAllBoundingBox(ref bounds, matches);
            var target = matches
                .Where(world =>
                    !ReferenceEquals(world, source)
                    && WorldRealm(world) == realm
                    && (
                        world.Objects.Count > source.Objects.Count
                        || world.Objects.Count == source.Objects.Count
                            && world.ClusterId < source.ClusterId
                    )
                )
                .OrderByDescending(world => world.Objects.Count)
                .ThenBy(world => world.ClusterId)
                .FirstOrDefault();
            if (target == null)
                continue;

            var bodies = ReadBodies(tree, source);
            var bodyBounds = Bounds(bodies).GetInflated(MyClusterTree.MinimumDistanceFromBorder);
            if (target.AABB.Contains(bodyBounds) == ContainmentType.Contains)
            {
                var roots = bodies.Select(b => b.ActivationHandler as MyPhysicsBody).ToArray();
                if (!PartitionPhysicsTerrain.HasExternalConstraints(roots))
                    Transfer(tree, source, target, bodies);
                continue;
            }

            // Actual body envelopes can meet while each body still fits its old world.
            var targetBodies = Bounds(ReadBodies(tree, target))
                .GetInflated(MyClusterTree.IdealClusterSize / 2f);
            if (targetBodies.Intersects(bodyBounds))
                tree.ReorderClusters(bodyBounds, bodies[0].Id);
        }
    }

    private static void Isolate(MyClusterTree tree, ulong partition, MyCubeGrid[] grids)
    {
        var bodies = new MyClusterTree.MyObjectData[grids.Length];
        for (int i = 0; i < grids.Length; i++)
            if (!tree.m_objectsData.TryGetValue(grids[i].Physics.ClusterObjectID, out bodies[i]))
            {
                LogRefusal(partition, "no_body");
                return;
            }

        var realm = new Realm(partition, true);
        var source = bodies[0].Cluster;
        if (source != null && WorldRealm(source) == realm)
            return;
        if (source == null || bodies.Any(body => body.Cluster != source))
        {
            LogRefusal(partition, "split_worlds");
            return;
        }
        if (
            PartitionPhysicsTerrain.HasExternalConstraints(
                grids.Select(grid => grid.Physics).ToArray()
            )
        )
        {
            LogRefusal(partition, "external_constraints");
            return;
        }
        var bodyBounds = Bounds(bodies);
        string refusal = PartitionPhysicsTerrain.Refusal(
            FastBounds(bodyBounds),
            out MyVoxelBase voxel
        );
        if (refusal != null)
        {
            LogRefusal(partition, voxel == null ? refusal : $"{refusal} voxel={voxel.StorageName}");
            return;
        }
        if (source.Objects.Count == bodies.Length)
        {
            Retag(source, realm);
            LogIsolation(partition, source, bodies.Length);
            return;
        }

        var destination = WorldBounds(bodyBounds);
        if (destination.Size.AbsMax() > MyClusterTree.MaximumClusterSize)
        {
            LogRefusal(partition, "too_large");
            return;
        }

        Scope previous = Enter(realm);
        try
        {
            var world = tree.CreateCluster(ref destination);
            Transfer(tree, source, world, bodies);
            LogIsolation(partition, world, bodies.Length);
        }
        finally
        {
            Leave(previous);
        }
    }

    private static void LogIsolation(ulong partition, MyClusterTree.MyCluster world, int bodies)
    {
        Refusals.Remove(partition);
        MyLog.Default.WriteLine(
            $"[ClusterPlugin] partition_physics isolated partition={partition} world={world.ClusterId} roots={bodies}"
        );
    }

    private static void LogRefusal(ulong partition, string reason)
    {
        long frame = MySession.Static.GameplayFrameCounter;
        if (
            Refusals.TryGetValue(partition, out var last)
            && last.Reason == reason
            && frame - last.Frame < RefusalLogFrames
        )
            return;
        Refusals[partition] = (reason, frame);
        MyLog.Default.WriteLine(
            $"[ClusterPlugin] partition_physics refused partition={partition} reason={reason}"
        );
    }

    private static void Rejoin(
        MyClusterTree tree,
        MyClusterTree.MyCluster source,
        MyClusterTree.MyObjectData[] bodies,
        bool allowSeparateWorld = true
    )
    {
        if (bodies.Length == 0)
        {
            tree.RemoveCluster(source);
            return;
        }

        var bounds = Bounds(bodies).GetInflated(MyClusterTree.MinimumDistanceFromBorder);
        if (!allowSeparateWorld)
        {
            // Voxels can still be in the static index without a world. Native reorder
            // attaches them even when there is no nearby ordinary world to move into.
            RestoreNativePlacement(tree, source, bounds, bodies[0].Id);
            return;
        }

        ulong ordinary = OrdinaryPartition(bodies[0]);
        if (ordinary != 0 && bodies.Any(body => OrdinaryPartition(body) != ordinary))
            ordinary = 0;
        var realm = new Realm(ordinary, false);
        bool canKeepSource =
            ordinary != 0
            && PartitionPhysicsTerrain.CanUseSeparateWorld(source.AABB)
            && !SharesPartitionWithOverlap(tree, source, ordinary);
        var nearby = new List<MyClusterTree.MyCluster>();
        tree.m_clusterTree.OverlapAllBoundingBox(ref bounds, nearby);
        nearby.RemoveAll(world =>
            ReferenceEquals(world, source)
            || IsFastWorld(world)
            || canKeepSource && !CanReceiveOrdinary(tree, world, realm)
        );
        if (nearby.Count == 1 && nearby[0].AABB.Contains(bounds) == ContainmentType.Contains)
        {
            ulong partition = WorldRealm(source).Partition;
            Transfer(tree, source, nearby[0], bodies);
            MyLog.Default.WriteLine(
                $"[ClusterPlugin] partition_physics joined partition={partition} world={nearby[0].ClusterId} roots={bodies.Length}"
            );
            return;
        }

        if (canKeepSource)
        {
            Retag(source, realm);
            return;
        }

        var sourceBounds = source.AABB;
        tree.m_clusterTree.OverlapAllBoundingBox(ref sourceBounds, nearby);
        if (nearby.Any(world => !ReferenceEquals(world, source) && !IsFastWorld(world)))
            RestoreNativePlacement(tree, source, bounds, bodies[0].Id);
        else
            Retag(source, default);
    }

    // Grids of one partition in two overlapping worlds never touch: no docking, no contact.
    private static bool SharesPartitionWithOverlap(
        MyClusterTree tree,
        MyClusterTree.MyCluster source,
        ulong partition
    )
    {
        var bounds = source.AABB;
        var overlapping = new List<MyClusterTree.MyCluster>();
        tree.m_clusterTree.OverlapAllBoundingBox(ref bounds, overlapping);
        return overlapping.Any(world =>
            !ReferenceEquals(world, source)
            && !IsFastWorld(world)
            && world.Objects.Any(id => OrdinaryPartition(tree.m_objectsData[id]) == partition)
        );
    }

    private static void RestoreNativePlacement(
        MyClusterTree tree,
        MyClusterTree.MyCluster source,
        BoundingBoxD bounds,
        ulong id
    )
    {
        Retag(source, default);
        Scope previous = Enter(default);
        try
        {
            tree.ReorderClusters(bounds, id);
        }
        finally
        {
            Leave(previous);
        }
    }

    private static bool CanReceiveOrdinary(
        MyClusterTree tree,
        MyClusterTree.MyCluster world,
        Realm realm
    )
    {
        var existing = WorldRealm(world);
        if (existing.Partition != 0)
            return existing == realm;
        return world.Objects.All(id =>
        {
            ulong partition = OrdinaryPartition(tree.m_objectsData[id]);
            return partition == 0 || partition == realm.Partition;
        });
    }

    private static void Retag(MyClusterTree.MyCluster world, Realm realm)
    {
        if (WorldRealm(world) == realm)
            return;
        if (realm.Partition == 0)
            Worlds.TryRemove(world, out _);
        else
            Worlds[world] = realm;
        anyWorlds = !Worlds.IsEmpty;
        if (realm.Partition != 0 && !realm.Fast)
            SettlingSince[world] = MySession.Static.GameplayFrameCounter;
        else
            SettlingSince.TryRemove(world, out _);
        foreach (ulong id in world.Objects)
        {
            if (realm.Partition == 0)
                Bodies.TryRemove(id, out _);
            else
                Bodies[id] = realm;
        }
    }

    private static void Transfer(
        MyClusterTree tree,
        MyClusterTree.MyCluster source,
        MyClusterTree.MyCluster target,
        MyClusterTree.MyObjectData[] bodies
    )
    {
        foreach (var body in bodies)
            tree.RemoveObjectFromCluster(body, batch: true);
        foreach (var body in bodies)
        {
            body.ActivationHandler.FinishRemoveBatch(source.UserData);
            body.Cluster = null;
        }
        tree.OnFinishBatch?.Invoke(source.UserData);
        if (source.Objects.Count == 0)
            tree.RemoveCluster(source);
        foreach (var body in bodies)
            tree.AddObjectToCluster(target, body.Id, body.EntityId, batch: true);
        tree.OnFinishBatch?.Invoke(target.UserData);
        foreach (var body in bodies)
            body.ActivationHandler.FinishAddBatch();
    }

    // Use the native teleport and reinsert lifecycle. Keep an empty source world available
    // during the disable/re-enable only when the whole destination group still fits there.
    internal static Scope BeginTeleport(
        MyCubeGrid root,
        MatrixD target,
        out MyClusterTree.MyCluster keepEmpty
    )
    {
        keepEmpty = null;
        if (!enabled || root.Physics is not { } body)
            return currentScope;
        Realm realm = BodyRealm(body.ClusterObjectID);
        if (realm.Partition == 0 || MemberPartition(root, realm.Fast) != realm.Partition)
            return currentScope;

        var group = MyCubeGridGroups.Static.Physical.GetGroup(root);
        if (group == null)
            return currentScope;
        var bounds = BoundingBoxD.CreateInvalid();
        var roots = new List<MyPhysicsBody>(group.Nodes.Count);
        foreach (var node in group.Nodes)
        {
            if (
                MemberPartition(node.NodeData, realm.Fast) != realm.Partition
                || node.NodeData.Physics is not { Enabled: true } physics
            )
                return currentScope;
            roots.Add(physics);
            bounds.Include(node.NodeData.PositionComp.WorldAABB);
        }

        if (PartitionPhysicsTerrain.HasExternalConstraints(roots))
            return currentScope;
        var destination = bounds + (target.Translation - root.PositionComp.GetPosition());
        bounds.Include(destination);
        if (
            realm.Fast
                ? !FastBoundsClear(bounds)
                : !PartitionPhysicsTerrain.CanUseSeparateWorld(bounds)
                    || !PartitionPhysicsTerrain.CanUseSeparateWorld(WorldBounds(destination))
        )
            return Enter(default);

        keepEmpty = Worlds.Keys.FirstOrDefault(world =>
            WorldRealm(world) == realm
            && ReferenceEquals(world.UserData, body.HavokWorld)
            && world.AABB.Contains(destination.GetInflated(MyClusterTree.MinimumDistanceFromBorder))
                == ContainmentType.Contains
        );
        return Enter(realm, keepEmpty);
    }

    internal static void EndTeleport(Scope previous, MyClusterTree.MyCluster kept)
    {
        Leave(previous);
        if (kept == null)
            return;
        var tree = physicsTree;
        using (tree.m_clustersLock.AcquireExclusiveUsing())
        {
            if (kept.Objects.Count == 0 && Worlds.ContainsKey(kept))
                tree.RemoveCluster(kept);
        }
    }

    internal static Scope BeginBatch(List<MyPhysicsBody> bodies)
    {
        if (!enabled || currentScope.Realm.Partition == 0)
            return currentScope;
        Realm realm = currentScope.Realm;
        if (bodies.Any(body => MemberPartition(body.Entity, realm.Fast) != realm.Partition))
            return Enter(default);
        return currentScope;
    }

    internal static Scope BeginAdmission(
        MyClusterTree tree,
        BoundingBoxD bounds,
        MyClusterTree.IMyActivationHandler handler
    )
    {
        // A static body must never land in a scoped world: the game's unscoped reorder skips
        // fast worlds, and a static object in one keeps its search from ever converging.
        if (
            !AppliesTo(tree)
            || currentScope.Realm.Partition != 0
            || handler.IsStaticForCluster
            || handler is not MyPhysicsBody { Entity: { } entity }
        )
            return currentScope;
        ulong partition = FastPartition(entity);
        var realm =
            partition == 0
                ? new Realm(MemberPartition(entity, fast: false), false)
                : new Realm(partition, true);
        if (realm.Partition == 0)
            return currentScope;
        if (realm.Fast && !FastBoundsClear(bounds))
            return currentScope;
        bounds.Inflate(MyClusterTree.MinimumDistanceFromBorder);
        return Worlds.Any(pair =>
            pair.Value == realm && pair.Key.AABB.Contains(bounds) == ContainmentType.Contains
        )
            ? Enter(realm)
            : currentScope;
    }

    internal static Scope BeginReorder(MyClusterTree tree, ulong id)
    {
        Realm realm = AppliesTo(tree) ? BodyRealm(id) : default;
        return realm.Partition == 0 ? currentScope : Enter(realm, currentScope.KeepEmpty);
    }

    internal static Scope BeginMove(
        MyClusterTree tree,
        ulong id,
        BoundingBoxD bounds,
        bool predictive = false
    )
    {
        Scope previous = currentScope;
        if (!AppliesTo(tree))
            return previous;
        Realm realm = BodyRealm(id);
        if (realm.Partition == 0)
            return previous;
        // A fast grid can pass a voxel inside the padding without touching it. Check the ship's
        // swept box even while its own world still fits. Ordinary worlds keep the voxel guard.
        using (tree.m_clustersLock.AcquireExclusiveUsing())
        {
            if (tree.m_suppressClusterReorder || !tree.m_objectsData.TryGetValue(id, out var body))
                return previous;
            bool contained =
                body.Cluster != null
                && body.Cluster.AABB.Contains(bounds) == ContainmentType.Contains;
            bool clear = realm.Fast
                ? FastBoundsClear(bounds.Include(body.AABB))
                : contained || PartitionPhysicsTerrain.CanUseSeparateWorld(WorldBounds(bounds));
            if (clear && contained)
                return predictive ? Enter(realm, previous.KeepEmpty) : previous;
            if (!clear)
            {
                if (body.Cluster != null)
                    Rejoin(
                        tree,
                        body.Cluster,
                        ReadBodies(tree, body.Cluster),
                        allowSeparateWorld: false
                    );
                return Enter(default);
            }
        }
        return Enter(realm, previous.KeepEmpty);
    }
}
