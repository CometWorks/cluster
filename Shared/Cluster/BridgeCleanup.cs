using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.EntityComponents;
using Sandbox.Game.World;
using SpaceEngineers.Game.Entities.Blocks;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-2484: under load, removes the abandoned, ownerless and NPC grids that hold a busy partition together, so it can
/// split and the balancer can spread it over nodes.
///
/// PartitionManager keeps a bridge for every overloaded partition (SE-2483): over <c>partition.oversizeMembers</c>
/// members or <c>partition.bridgeLoadUs</c> measured sim-us/s, or every partition of more than two members while the node's sim
/// speed (a ~30 s mean) is under <c>bridge.nodeSimSpeed</c>. The cut is kind-aware (<see cref="KindOf"/>): Remove
/// members (NPC grids, ownerless grids, grids of a <c>bridge.removeFactions</c> faction such as OAB, which the NPC sweep
/// keeps as a non-default faction), Fixed members (including player grids by default), and, with
/// <c>bridge.movePlayers</c> enabled, steady player ships that may go to Hangar.
///
/// Every <c>bridge.removeSeconds</c>, for each partition this node owns that has been overloaded for
/// <c>bridge.triggerSeconds</c>: only complete groups of Remove members go, at most
/// <c>bridge.removeMaxGroups</c> per pass and node, the longest unvisited first. Before a group goes it is checked
/// again, Grid Backups gets a copy (<c>bridge.needsBackup</c>: none, no removal) and the
/// <see cref="BeforeRemoveSlot"/> delegate gets its grid ids, so the Octahedron plugin can pay the player who
/// abandoned it. The <see cref="PartitionManager.BridgeMovesSlot"/> lists grounded fragments by physics
/// world when <c>bridge.moveFragments</c> is on, then sleeping ships, then other steady ships. Drones with functional controls stay in the world.
///
/// NEVER removed: a grid with a pilot seated or a player controlling it, a player or viewed camera within
/// <c>bridge.playerRadius</c> (bots are no players), a grid mid-handover or in its import grace, a kept grid (a trade
/// station, a kept faction's, an ownerless static one a player built or with a <c>cleanup.unownedStaticKeepBlocks</c>
/// block: the lane computers), a lobby grid, a global encounter's, a group with any such grid, a group that spans
/// partitions, and a partition this node does not own.
/// </summary>
internal static class BridgeCleanup
{
    /// <summary><c>Action&lt;long[]&gt;</c>, set by another plugin: called on the game thread with the ids of every
    /// grid of a group right before the cluster closes them.</summary>
    public const string BeforeRemoveSlot = "CometWorks.Cluster.BeforeBridgeRemove.v1";

    private const double SampleMilliseconds = 1000;
    private const double SpeedAlpha = 1.0 / 30;

    internal delegate PartitionBridges.CutKind Classifier(MyEntity entity);

    private readonly record struct Offer(long Id, bool Fragment, long[] Members);

    private static double m_lastSample = double.NaN,
        m_nextPass,
        m_speed = 1;
    private static double? m_slowSince;

    private static Offer[] m_moves = Array.Empty<Offer>();
    private static int m_removed;
    private static string m_lastSkip;
    private static Func<List<MyObjectBuilder_CubeGrid>, long, bool> m_backup;

    /// <summary>Since when (local s) the node's mean sim speed has been under bridge.nodeSimSpeed, else null. Game thread.</summary>
    internal static double? NodeSlowSince => m_slowSince;

    /// <summary>Only the game thread can recheck every member before offering a group to Hangar.</summary>
    internal static long[] Moves()
    {
        Offer[] offers = Volatile.Read(ref m_moves);
        if (
            offers.Length == 0
            || !GameThreadWaits.OnGameThread
            || !ClusterConfig.GetBool("bridge.movePlayers")
            || !ClusterConfig.GetBool("bridge.cleanup")
            || ClusterConfig.GetInt("bridge.removeSeconds") <= 0
        )
            return Array.Empty<long>();

        // A drone can leave the ground between the search, publication and Hangar's next poll.
        Classifier classify = Classify();
        var sleeping = new List<long>();
        var awake = new List<long>();
        foreach (Offer offer in offers)
        {
            if (
                !MyEntities.TryGetEntityById(offer.Id, out MyEntity entity)
                || entity is not MyCubeGrid grid
                || !Movable(classify(grid))
            )
                continue;
            List<MyCubeGrid> group = MyCubeGridGroups.Static.Mechanical.GetGroupNodes(grid);
            if (
                !CleanupGroup.ForHangar(group)
                || group.Count != offer.Members.Length
                || group.Any(g =>
                    !offer.Members.Contains(g.EntityId)
                    || classify(g) == PartitionBridges.CutKind.Fixed
                    || InFlightOrReady(g)
                )
                || (
                    offer.Fragment
                    && (!ClusterConfig.GetBool("bridge.moveFragments") || !GroundedFragment(grid))
                )
            )
                continue;
            (group.Any(g => g.Physics.IsActive) ? awake : sleeping).Add(offer.Id);
        }
        sleeping.AddRange(awake);
        return sleeping.ToArray();
    }

    internal static void Update(PartitionManager partitions, PartitionPersistence persistence)
    {
        if (MySession.Static?.Ready != true || partitions == null || persistence == null)
            return;
        double now = ClusterRuntime.LocalMilliseconds;
        if (double.IsNaN(m_lastSample) || now - m_lastSample >= SampleMilliseconds)
        {
            m_lastSample = now;
            m_speed += SpeedAlpha * (persistence.SimulationRatio - m_speed);
            double threshold = Decimal("bridge.nodeSimSpeed");
            if (threshold > 0 && m_speed < threshold)
                m_slowSince ??= now / 1000;
            else
                m_slowSince = null;
        }
        int interval = ClusterConfig.GetInt("bridge.removeSeconds");
        // A shorter interval set at runtime counts from now, not after the longer one already scheduled.
        m_nextPass = Math.Min(m_nextPass, now + interval * 1000.0);
        if (interval <= 0 || now < m_nextPass)
            return;
        m_nextPass = now + interval * 1000.0;
        Pass(partitions, persistence, now / 1000);
    }

    private static double Decimal(string key) =>
        double.Parse(ClusterConfig.Get(key), CultureInfo.InvariantCulture);

    /// <summary>What may be done with members now, by the live state of the world; one per bridge search. Game thread.</summary>
    internal static Classifier Classify()
    {
        List<Vector3D> players = BotShipCleaner.HumanPositions(BotShipCleaner.Bots());
        double radius = Decimal("bridge.playerRadius");
        HashSet<string> factions = Tags("bridge.removeFactions");
        HashSet<string> keepBlocks = Tags("cleanup.unownedStaticKeepBlocks");
        HashSet<long> controlled = new HashSet<long>();
        foreach (MyPlayer player in MySession.Static.Players.GetOnlinePlayers())
            if (player.Controller?.ControlledEntity?.Entity?.GetTopMostParent() is MyEntity entity)
                controlled.Add(entity.EntityId);
        return entity => KindOf(entity, players, radius, factions, keepBlocks, controlled);
    }

    private static HashSet<string> Tags(string key) =>
        ClusterConfig
            .Get(key)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.Ordinal);

    internal static PartitionBridges.CutKind KindOf(
        MyEntity entity,
        List<Vector3D> players,
        double radius,
        HashSet<string> removeFactions,
        HashSet<string> keepBlocks,
        HashSet<long> controlled
    )
    {
        if (
            entity is not MyCubeGrid grid
            || grid.Closed
            || grid.MarkedForClose
            || ClusterRuntime.IsFrozen(grid.EntityId)
            || ImportActivationGuard.IsOpenFor(GuardUser.BridgeCleanup, grid)
            || MySessionComponentTrashPatch.InImportGrace(grid.EntityId)
            || AdminSafeZones.LobbyCleanupBlocker(grid.EntityId) != null
            || EncounterDirectorService.IsEncounter(grid)
            || grid.OccupiedBlocks.Count > 0
            || controlled.Contains(grid.EntityId)
            || UnvisitedNpcSweeper.Visited(grid, radius, players)
        )
            return PartitionBridges.CutKind.Fixed;
        return NpcCensusService.KindOf(grid) switch
        {
            // Hangar stores the whole mechanical group. Cut elsewhere if even one member is static.
            NpcCensusService.GridKind.Player
                when ClusterConfig.GetBool("bridge.movePlayers")
                    && !ZoneEvacuateService.Anchored(grid)
                    && !InFlightOrReady(grid) => Unpowered(grid.GridSystems.ResourceDistributor)
                ? PartitionBridges.CutKind.MoveUnpowered
                : PartitionBridges.CutKind.Move,
            NpcCensusService.GridKind.Npc => PartitionBridges.CutKind.Remove,
            NpcCensusService.GridKind.Unowned
                when !grid.IsStatic || !UnvisitedNpcSweeper.KeptStatic(grid, keepBlocks) =>
                PartitionBridges.CutKind.Remove,
            NpcCensusService.GridKind.Keep when RemovableFaction(grid, removeFactions) =>
                PartitionBridges.CutKind.Remove,
            _ => PartitionBridges.CutKind.Fixed,
        };
    }

    private static bool Movable(PartitionBridges.CutKind kind) =>
        kind is PartitionBridges.CutKind.Move or PartitionBridges.CutKind.MoveUnpowered;

    // Keep these limits in sync with Hangar's StoresInFlight.SteadyGroup.
    private const float MaxSpeed = 0.1f;
    private const float MaxSpin = (float)(0.1 * Math.PI / 180);

    // A parked drone may have its batteries off. A functional remote or AI flight
    // block protects it even when nobody controls it. Speed is in m/s and spin in rad/s.
    private static bool InFlightOrReady(MyCubeGrid grid) =>
        grid.Physics == null
        || !(grid.Physics.LinearVelocity.LengthSquared() <= MaxSpeed * MaxSpeed)
        || !(grid.Physics.AngularVelocity.LengthSquared() <= MaxSpin * MaxSpin)
        || grid.GetFatBlocks<MyRemoteControl>().Any(b => b.IsFunctional)
        || grid.GetFatBlocks<MyFlightMovementBlock>().Any(b => b.IsFunctional);

    private static bool GroundedFragment(MyCubeGrid grid)
    {
        if (
            grid.IsStatic
            || grid.Closed
            || grid.MarkedForClose
            || grid.GridSizeEnum != MyCubeSize.Small
            || grid.BlocksCount > ClusterConfig.GetInt("cleanup.wreckMaxBlocks")
            || grid.Physics?.IsActive != false
            || grid.Physics.HavokWorld == null
            || !CleanupGroup.Single(grid)
            || grid.GetFatBlocks<MyShipController>().Any(b => b.IsFunctional)
        )
            return false;

        // A detached decoy can land with a charged battery and no damaged blocks.
        // Partial construction alone is not damage.
        if (
            !grid.GetBlocks().Any(b => b.CurrentDamage > 0)
            && !(
                grid.GetFatBlocks<MyDecoy>().Any()
                && grid.GetFatBlocks<MyBatteryBlock>().Count() == 1
            )
        )
            return false;
        BoundingSphereD sphere = BoundingSphereD.CreateFromBoundingBox(grid.PositionComp.WorldAABB);
        return PhysicsBodyCensus.HeightAboveVoxel(sphere.Center) <= sphere.Radius + 2;
    }

    internal static bool Unpowered(MyResourceDistributorComponent distributor)
    {
        if (distributor == null || distributor.m_forceRecalculation)
            return false;
        // GetTypeIndex assumes the requested type exists, even on gas-only grids.
        // Leave pending electricity updates to the game and treat them as unknown.
        var electricity = MyResourceDistributorComponent.ElectricityId;
        if (distributor.m_changedTypes.TryGetValue(electricity, out int pending) && pending > 0)
            return false;
        foreach (var data in distributor.m_dataPerType)
            if (data.TypeId == electricity)
                return !data.NeedsRecompute && data.ResourceState == MyResourceStateEnum.NoPower;
        return true;
    }

    /// <summary>Every big owner is in a faction of <paramref name="tags"/> (OAB: a non-default NPC faction, so a Keep
    /// grid to the NPC sweep), and the grid is no station of it.</summary>
    internal static bool RemovableFaction(MyCubeGrid grid, HashSet<string> tags)
    {
        List<long> owners = grid.BigOwners;
        if (owners == null || owners.Count == 0 || tags.Count == 0)
            return false;
        foreach (long owner in owners)
        {
            MyFaction faction = MySession.Static.Factions.GetPlayerFaction(owner);
            if (faction == null || !tags.Contains(faction.Tag))
                return false;
            foreach (IMyFactionStation station in faction.Stations)
                if (station.StationEntityId == grid.EntityId)
                    return false;
        }
        return true;
    }

    private static void Pass(
        PartitionManager partitions,
        PartitionPersistence persistence,
        double now
    )
    {
        if (!ClusterConfig.GetBool("bridge.cleanup"))
        {
            Volatile.Write(ref m_moves, Array.Empty<Offer>());
            return;
        }
        int hold = ClusterConfig.GetInt("bridge.triggerSeconds");
        Classifier classify = Classify();
        Dictionary<long, ulong> holders = partitions.Holders();
        var loaded = new HashSet<ulong>();
        var moves = new Dictionary<long, Offer>();
        var unpowered = new HashSet<long>();
        var seen = new HashSet<long>();
        var due =
            new List<(ulong Partition, PartitionManager.Bridge Bridge, List<MyCubeGrid> Group)>();
        var skips = new Dictionary<string, int>();
        void Skip(string reason) =>
            skips[reason] = skips.TryGetValue(reason, out int n) ? n + 1 : 1;
        foreach (
            (ulong partition, PartitionManager.Bridge bridge) in partitions.Bridges().ToArray()
        )
        {
            if (now - bridge.Since < hold || !persistence.OwnsPartition(partition))
                continue;
            // A slow node alone says nothing about the load in this partition.
            if (
                ClusterConfig.GetBool("bridge.movePlayers")
                && ClusterConfig.GetBool("bridge.moveFragments")
                && bridge.Reason is "load" or "members"
            )
                loaded.Add(partition);
            foreach (long id in bridge.Result.Move)
                if (
                    !seen.Contains(id)
                    && holders.TryGetValue(id, out ulong owner)
                    && owner == partition
                    && MyEntities.TryGetEntityById(id, out MyEntity entity)
                    && entity is MyCubeGrid grid
                    && Movable(classify(grid))
                )
                {
                    MyCubeGrid main = MyGridPhysicalHierarchy.Static?.GetRoot(grid) ?? grid;
                    long root = main.EntityId;
                    List<MyCubeGrid> members = MyCubeGridGroups.Static.Mechanical.GetGroupNodes(
                        main
                    );
                    if (
                        !members.Contains(grid)
                        || !CleanupGroup.ForHangar(members)
                        || !Movable(classify(main))
                        || members.Any(g =>
                            !bridge.Result.Move.Contains(g.EntityId)
                            || !holders.TryGetValue(g.EntityId, out ulong holder)
                            || holder != partition
                            || classify(g) == PartitionBridges.CutKind.Fixed
                            || InFlightOrReady(g)
                        )
                    )
                        continue;
                    moves[root] = new Offer(root, false, members.Select(g => g.EntityId).ToArray());
                    // The physical hierarchy can still report separate roots for linked grids.
                    seen.UnionWith(moves[root].Members);
                    if (bridge.Result.Unpowered.Contains(id))
                        unpowered.Add(root);
                }
            foreach (long id in bridge.Result.Members.Except(bridge.Result.Move))
            {
                if (
                    seen.Contains(id)
                    || !MyEntities.TryGetEntityById(id, out MyEntity entity)
                    || entity is not MyCubeGrid grid
                )
                    continue;
                List<MyCubeGrid> group =
                    MyCubeGridGroups
                        .Static?.Physical.GetGroup(grid)
                        ?.Nodes.Select(node => node.NodeData)
                        .ToList()
                    ?? new List<MyCubeGrid> { grid };
                seen.UnionWith(group.Select(x => x.EntityId));
                if (!CleanupGroup.Whole(group))
                    Skip("incomplete grid group");
                else if (group.Any(x => !bridge.Result.Members.Contains(x.EntityId)))
                    Skip("member outside the cut");
                else if (group.Any(x => classify(x) != PartitionBridges.CutKind.Remove))
                    Skip("not removable now");
                else if (
                    group.Any(x =>
                        !holders.TryGetValue(x.EntityId, out ulong other) || other != partition
                    )
                )
                    Skip("group spans partitions");
                else
                    due.Add((partition, bridge, group));
            }
        }
        // A dense pile need not be a vertex cut. Count the grids sharing each physics
        // world across overloaded partitions, even when the search found no cut.
        var population = new Dictionary<Havok.HkWorld, int>();
        var fragments = new List<MyCubeGrid>();
        if (loaded.Count != 0)
            foreach ((long id, ulong partition) in holders)
            {
                if (
                    !loaded.Contains(partition)
                    || !MyEntities.TryGetEntityById(id, out MyEntity entity)
                    || entity is not MyCubeGrid grid
                    || grid.Physics?.HavokWorld is not { } world
                )
                    continue;
                population[world] = population.GetValueOrDefault(world) + 1;
                if (GroundedFragment(grid) && Movable(classify(grid)))
                {
                    fragments.Add(grid);
                    moves.Remove(id);
                }
            }

        // Octahedron takes the first eligible group each pass. Additional fragments
        // only go to Hangar. They never enter the removal list or the split report.
        Volatile.Write(
            ref m_moves,
            fragments
                .OrderByDescending(g => population[g.Physics.HavokWorld])
                .ThenBy(g => g.BlocksCount)
                .ThenBy(g => g.EntityId)
                .Select(g => new Offer(g.EntityId, true, new[] { g.EntityId }))
                .Concat(
                    moves.Values.OrderByDescending(o => unpowered.Contains(o.Id)).ThenBy(o => o.Id)
                )
                .ToArray()
        );

        int max = ClusterConfig.GetInt("bridge.removeMaxGroups");
        if (max > 0 && due.Count > max)
        {
            skips["over bridge.removeMaxGroups, next pass"] = due.Count - max;
            due = due.OrderByDescending(x =>
                    x.Group.Max(g => UnvisitedNpcSweeper.UnvisitedSeconds(g.EntityId))
                )
                .Take(max)
                .ToList();
        }
        bool needsBackup = ClusterConfig.GetBool("bridge.needsBackup");
        Action<long[]> hook = AppDomain.CurrentDomain.GetData(BeforeRemoveSlot) as Action<long[]>;
        foreach (var (partition, bridge, group) in due)
        {
            if (!CleanupGroup.Whole(group))
            {
                Skip("incomplete grid group");
                continue;
            }
            // Never the last members: a bridge has a core on either side, so this only guards a stale bridge.
            if (
                partitions
                    .Peek(partition)
                    .Members.All(group.Select(x => x.EntityId).ToHashSet().Contains)
            )
            {
                Skip("would empty its partition");
                continue;
            }
            MyCubeGrid root = group.OrderByDescending(x => x.BlocksCount).First();
            bool backedUp = Backup(group, root);
            if (needsBackup && !backedUp)
            {
                Skip("no Grid Backups copy");
                continue;
            }
            long[] ids = group.Select(x => x.EntityId).ToArray();
            bool hooked = false;
            if (hook != null)
                try
                {
                    hook(ids);
                    hooked = true;
                }
                catch (Exception exception)
                {
                    Console.WriteLine(
                        "[ClusterPlugin] bridge cleanup: "
                            + BeforeRemoveSlot
                            + " threw: "
                            + exception
                    );
                }
            if (!CleanupGroup.Whole(group))
            {
                Skip("group changed during backup or hook");
                continue;
            }
            string name = root.DisplayName;
            int blocks = group.Sum(x => x.BlocksCount);
            NpcCensusService.GridKind kind = NpcCensusService.KindOf(root);
            double unvisited = UnvisitedNpcSweeper.UnvisitedSeconds(root.EntityId);
            Vector3D position = root.PositionComp.GetPosition();
            foreach (MyCubeGrid grid in group)
                grid.Close();
            m_removed++;
            Console.WriteLine(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "[ClusterPlugin] bridge cleanup removed grid {0} '{1}' ({2} grid(s), {3} blocks) at {4:F0},{5:F0},{6:F0} "
                        + "of partition {7} ({8}, overloaded {9:F0}s): kind {10}, unvisited {11:F0}s, backup {12}, hook {13}; "
                        + "{14} removed since start",
                    root.EntityId,
                    name,
                    group.Count,
                    blocks,
                    position.X,
                    position.Y,
                    position.Z,
                    partition,
                    bridge.Reason,
                    now - bridge.Since,
                    NpcCensusService.Name(kind),
                    unvisited,
                    backedUp ? "yes" : "no",
                    hooked ? "yes" : "no",
                    m_removed
                )
            );
        }
        string skipped = string.Join(
            ", ",
            skips.OrderBy(x => x.Key).Select(x => x.Key + " " + x.Value)
        );
        if (skipped.Length != 0 && skipped != m_lastSkip)
            Console.WriteLine("[ClusterPlugin] bridge cleanup kept bridge grid(s): " + skipped);
        m_lastSkip = skipped;
    }

    /// <summary>
    /// A copy of the group in Grid Backups, when the server runs it: its public BackupGridsManuallyWithBuilders entry
    /// point, found by reflection as Concealment finds it. The object builders are taken here; Grid Backups writes the
    /// file on a worker thread. The owner is the biggest grid's first big owner.
    /// </summary>
    private static bool Backup(List<MyCubeGrid> group, MyCubeGrid root)
    {
        m_backup ??= FindBackup();
        if (m_backup == null)
            return false;
        try
        {
            List<MyObjectBuilder_CubeGrid> builders = group
                .Select(x => x.GetObjectBuilder())
                .OfType<MyObjectBuilder_CubeGrid>()
                .ToList();
            return m_backup(builders, root.BigOwners.FirstOrDefault());
        }
        catch (Exception exception)
        {
            Console.WriteLine(
                "[ClusterPlugin] bridge cleanup: Grid Backups failed: " + exception.Message
            );
            return false;
        }
    }

    private static Func<List<MyObjectBuilder_CubeGrid>, long, bool> FindBackup()
    {
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type type;
            try
            {
                type = assembly.GetType("ServerPlugin.Plugin", false);
            }
            catch (Exception)
            {
                continue;
            }
            MethodInfo method = type?.GetMethod(
                "BackupGridsManuallyWithBuilders",
                new[] { typeof(List<MyObjectBuilder_CubeGrid>), typeof(long) }
            );
            object instance = type
                ?.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)
                ?.GetValue(null);
            if (method?.ReturnType == typeof(bool) && instance != null)
                return (Func<List<MyObjectBuilder_CubeGrid>, long, bool>)
                    method.CreateDelegate(
                        typeof(Func<List<MyObjectBuilder_CubeGrid>, long, bool>),
                        instance
                    );
        }
        return null;
    }
}
