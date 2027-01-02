using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Havok;
using ObjectBuilders.SafeZone;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.EntityComponents;
using SpaceEngineers.Game.Entities.Blocks;
using SpaceEngineers.Game.Entities.Blocks.SafeZone;
using SpaceEngineers.Game.ModAPI.Ingame;
using VRage;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.Entity;
using VRage.ModAPI;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-2916: a unit's grid keeps one entity on a node through ghost, shadow, sim, stopped and ghost again, so the node's
/// clients see no removal and no new grid when the unit flips. Every replaced entity costs a client a grid download and
/// dropped frames; a burst of flips replaced about 120 grids in 13 s.
///
/// - At T the owner's simulated grids become ghosts of the target in place (<see cref="ToGhosts"/>): out of the Havok
///   world and the update lists, the scripts stopped, nothing destructible or editable, moved by the pose they had
///   until the new owner's feed arrives. Once the target started, they follow its feed (<see cref="AdoptGhosts"/>).
/// - A ghost of a unit keeps the source's entity ids and names, also when a detail switch rebuilds it, and remembers the
///   builder it shows. The first state of a shadow is applied to it as a delta on that builder (ApplyShadow).
/// - At the end marker the shadow's entities become the simulated grids (<see cref="StartInPlace"/>): back into the
///   Havok world at the final pose and velocities and into the update lists, the scripts made again with
///   the memory that came along (ScriptMemory), or from their storage.
///
/// A change the appliers don't cover (a block added or removed, an armor block, damage) still builds the grid again, and
/// so does a start the in-place path refuses (<see cref="PartCause"/>, with <c>flip.keepParts</c> off
/// <see cref="InPlaceCause"/>), like a locked landing gear or connector.
/// </summary>
internal static partial class GhostGrids
{
    /// <summary><c>ghost.keepEntity</c>: off, every switch builds the grid again (the behavior before SE-2916).</summary>
    private static bool KeepEntity => ClusterConfig.GetBool("ghost.keepEntity");

    private static long m_keptStops;
    private static long m_keptUpgrades;
    private static long m_keptStarts;
    private static readonly Dictionary<string, int> RebuiltStarts = new();

    private static object KeptStatus(bool reset)
    {
        Dictionary<string, int> causes;
        lock (RebuiltStarts)
        {
            causes = new Dictionary<string, int>(RebuiltStarts);
            if (reset)
                RebuiltStarts.Clear();
        }
        object result = new
        {
            stops = Interlocked.Read(ref m_keptStops),
            upgrades = Interlocked.Read(ref m_keptUpgrades),
            starts = Interlocked.Read(ref m_keptStarts),
            rebuiltStarts = causes,
            held = m_held.Count,
        };
        if (reset)
        {
            Interlocked.Exchange(ref m_keptStops, 0);
            Interlocked.Exchange(ref m_keptUpgrades, 0);
            Interlocked.Exchange(ref m_keptStarts, 0);
        }
        return result;
    }

    /// <summary>The entity and everything in its hierarchy: blocks and subparts.</summary>
    private static List<MyEntity> Tree(MyEntity root)
    {
        HashSet<IMyEntity> children = new HashSet<IMyEntity>();
        root.Hierarchy?.GetChildrenRecursive(children);
        List<MyEntity> all = new List<MyEntity> { root };
        all.AddRange(children.OfType<MyEntity>());
        return all;
    }

    /// <summary>
    /// SE-3064: takes the grid and its blocks out of the Havok world: constraints, blocks' bodies, the grid's body. A
    /// block's body (a connector's detector, a door's leaf) that is disabled after its grid's loses its rigid body for
    /// good (MyPhysicsBody.Deactivate), and the block throws in the first frame after <see cref="EnableBodies"/>.
    /// Returns what was disabled, the grid last.
    /// </summary>
    private static List<MyEntity> DisableBodies(MyCubeGrid grid, List<MyEntity> tree)
    {
        if (grid.Physics is { m_world: { } world } body)
            foreach (HkConstraint constraint in body.m_constraints)
                if (!constraint.IsDisposed)
                    world.RemoveConstraint(constraint);
        List<MyEntity> disabled = new List<MyEntity>();
        for (int i = tree.Count - 1; i >= 0; i--)
            if (tree[i].Physics is { Enabled: true } physics)
            {
                physics.Enabled = false;
                disabled.Add(tree[i]);
            }
        return disabled;
    }

    /// <summary>
    /// SE-3064: <see cref="DisableBodies"/> undone. The grid's body goes first, since a block's body enters its grid's
    /// world. The grid then has a new collision id and has skipped the constraints of bodies that were not there yet, so
    /// both are done again at the end, as the game does after a batch (MyPhysicsBody.FinishAddBatch). Without that a
    /// door's leaves collide with their own ship and fly off.
    /// </summary>
    private static void EnableBodies(MyCubeGrid grid, List<MyEntity> disabled)
    {
        for (int i = disabled.Count - 1; i >= 0; i--)
            if (!disabled[i].Closed && disabled[i].Physics != null)
                disabled[i].Physics.Enabled = true;
        if (grid.Physics is not { m_world: { } world } body)
            return;
        // SE-3069: a block that got power while its grid was a ghost without a world (a collector, a merge block) has
        // switched its body on, but the body was never put into a world.
        List<MyEntity> tree = Tree(grid);
        foreach (MyEntity entity in tree)
            if (
                entity.Physics is MyPhysicsBody
                {
                    Enabled: true,
                    RigidBody: { InWorld: false }
                } late
            )
                late.Activate();
        grid.HavokSystemIDChanged(body.HavokCollisionSystemID);
        foreach (HkConstraint constraint in body.m_constraints)
            if (MyPhysicsBody.IsConstraintValid(constraint) && !constraint.InWorld)
                world.AddConstraint(constraint);
        // The constraint a collector made on the ghost was refused for the same reason, and the collector doesn't try
        // again: its body would stay behind when the ship moves.
        foreach (MyCollector collector in tree.OfType<MyCollector>())
            if (collector.m_phantomConstraint is not { InWorld: true })
                collector.CreatePhantomConstraint();
    }

    /// <summary>
    /// Game thread, the stop at T: the unit's simulated grids become ghosts of <paramref name="target"/> in place. Each
    /// starts from the pose it has now, so its clients see it move on until the target's feed takes over.
    /// </summary>
    private static void ToGhosts(
        long unit,
        string target,
        List<MyCubeGrid> grids,
        MyObjectBuilder_CubeGrid[] builders
    )
    {
        long now = Stopwatch.GetTimestamp();
        long wall = DateTime.UtcNow.Ticks;
        List<(Ghost Ghost, int Revision, MyObjectBuilder_CubeGrid Builder)> encode = new();
        foreach (MyCubeGrid grid in grids)
        {
            GhostPose? pose = Measure(grid.EntityId, now, wall);
            List<MyEntity> tree = Tree(grid);
            List<MyEntity> disabled = DisableBodies(grid, tree);
            foreach (MyEntity entity in tree)
            {
                MyEntities.UnregisterForUpdate(entity);
                if (entity is MyProgrammableBlock pb)
                    StopScript(pb);
            }
            // SE-3261: closing the grid would do it too, but it puts who sits in it out of the seat.
            foreach (MySafeZoneBlock block in tree.OfType<MySafeZoneBlock>())
                BlockSafeZones.Leaves(block);
            grid.Save = false;
            grid.DestructibleBlocks = false;
            grid.Editable = false;
            Ghost ghost = Ghosts[grid.EntityId] = new Ghost
            {
                Source = target,
                SourceGrid = grid.EntityId,
                Phase = (int)(grid.EntityId & 0xff),
                Auto = false,
                Built = Detail.Full,
                Entity = grid,
                KeepIds = true,
                Left = unit,
                LeftMs = Environment.TickCount64,
                Ran = true,
                Disabled = disabled,
                Blocks = grid.BlocksCount,
                MaxSpeed = grid.IsStatic
                    ? 0
                    : MyGridPhysics.GetShipMaxLinearVelocity(grid.GridSizeEnum),
                Revision = 1,
            };
            if (ByEntity.TryAdd(grid.EntityId, ghost))
                Interlocked.Increment(ref m_count);
            else
                ByEntity[grid.EntityId] = ghost;
            LateIntegrity.Stopped(grid);
            if (pose is GhostPose measured)
            {
                ghost.Pose = measured;
                ghost.HasPose = true;
                SetMotion(ghost, !measured.AtRest);
            }
            MyObjectBuilder_CubeGrid builder = builders.FirstOrDefault(b =>
                b.EntityId == grid.EntityId
            );
            if (builder != null)
                encode.Add((ghost, ghost.Revision, builder));
            Interlocked.Increment(ref m_keptStops);
        }
        // What the ghosts show, for their upgrade in place: encoded off the game thread (the builders are read only).
        Task.Run(() =>
        {
            foreach ((Ghost ghost, int revision, MyObjectBuilder_CubeGrid builder) in encode)
            {
                GridState state = Encode(builder);
                Post(() =>
                {
                    if (ghost.Revision == revision && ghost.Unit == 0)
                        ghost.State = state;
                });
            }
        });
    }

    /// <summary>SE-3256: the grid leaves this node, and its ghost becomes a shadow that gets
    /// <paramref name="change"/> from the other node, as <see cref="ApplyShadow"/> does it.</summary>
    internal static void LeftGridSelfTest(MyCubeGrid grid, Action<MyObjectBuilder_CubeGrid> change)
    {
        MyObjectBuilder_CubeGrid Builder() => (MyObjectBuilder_CubeGrid)grid.GetObjectBuilder();
        MyObjectBuilder_CubeGrid changed = Builder();
        change(changed);
        GridState old = Encode(Builder()),
            next = Encode(changed);
        ToGhosts(grid.EntityId, "self-test", [grid], []);
        Ghosts[grid.EntityId].Unit = grid.EntityId;
        var (header, blocks, removed) = Difference(old, next);
        if (
            PatchCause(grid.EntityId, () => Compare(old, next, header, blocks, removed), out _) is
            { } cause
        )
            throw new Exception("the shadow didn't take the change: " + cause);
    }

    /// <summary>SE-3261: the grid leaves this node, as at the stop of its unit.</summary>
    internal static void LeaveSelfTest(MyCubeGrid grid) =>
        Leave(grid.EntityId, "self-test", [grid], []);

    /// <summary>SE-3228: whether a shadow asks its source for the settings it missed when it stops following its unit's
    /// state, and when it ends.</summary>
    internal static (bool Stale, bool Ended) AsksAnewSelfTest(MyCubeGrid grid)
    {
        long id = grid.EntityId;
        ToGhosts(id, "self-test", [grid], []);
        Ghosts[id].Unit = id;
        BuiltAnew.TryRemove(id, out _);
        Shadows[id] = new ShadowUnit
        {
            Unit = id,
            Source = "self-test",
            Grids = { [id] = null },
        };
        bool stale = Outdated(id, id, "self-test") && BuiltAnew.TryRemove(id, out _);
        // Once: it is outdated again with each state that comes.
        stale &= Outdated(id, id, "self-test") && !BuiltAnew.ContainsKey(id);
        DowngradeUnit(id);
        return (stale, Ghosts[id].Unit == 0 && BuiltAnew.TryRemove(id, out _));
    }

    internal static void EndSelfTest(MyCubeGrid grid)
    {
        if (grid == null)
            return;
        Ghosts.Remove(grid.EntityId);
        Drop(grid);
    }

    /// <summary>Game thread: the ghosts the stop made follow <paramref name="owner"/>'s feed. False when one of them is
    /// gone, and the unit is ghosted from a new snapshot.</summary>
    private static bool AdoptGhosts(string owner, MyObjectBuilder_CubeGrid[] builders)
    {
        List<Ghost> ghosts = new List<Ghost>();
        foreach (MyObjectBuilder_CubeGrid builder in builders)
        {
            if (
                !Ghosts.TryGetValue(builder.EntityId, out Ghost ghost)
                || ghost.Entity is not { MarkedForClose: false }
                || ghost.Unit != 0
            )
                return false;
            ghosts.Add(ghost);
        }
        foreach (Ghost ghost in ghosts)
        {
            ghost.Auto = true;
            Follow(ghost, owner);
        }
        Interlocked.Exchange(ref m_nextSubscribeMs, 0);
        return true;
    }

    private static void Follow(Ghost ghost, string owner)
    {
        ghost.Source = owner;
        Watched[ghost.SourceGrid] = owner;
        ghost.Refusals = 0;
        // SE-3116: what the owner's grid lost before this node subscribes.
        ghost.CompareMs = Environment.TickCount64 + 5000;
        BuiltAnew[ghost.SourceGrid] = 0;
    }

    /// <summary>Game thread, the end marker: the shadow's entities become the simulated grids. False, with nothing
    /// changed, when that can't be done in place (<see cref="InPlaceCause"/>).</summary>
    private static bool StartInPlace(
        ShadowUnit shadow,
        MyObjectBuilder_CubeGrid[] builders,
        HashSet<long> steady
    )
    {
        if (!KeepEntity)
            return false;
        if (KeepParts)
            return StartInParts(shadow, builders, steady);
        long started = Stopwatch.GetTimestamp();
        List<Ghost> ghosts = new List<Ghost>();
        string cause = InPlaceCause(shadow.Unit, builders, ghosts);
        if (cause != null)
        {
            lock (RebuiltStarts)
                RebuiltStarts[cause] = RebuiltStarts.TryGetValue(cause, out int n) ? n + 1 : 1;
            Log("unit " + shadow.Unit + " is built again from its shadow: " + cause);
            return false;
        }
        long unit = shadow.Unit;
        SimulateKept(unit, ghosts, builders, shadow.Stamp, steady);
        Interlocked.Add(ref m_keptStarts, ghosts.Count);
        AddCost(ref m_startTicks, ref m_startMaxTicks, started);
        Log(
            "unit "
                + unit
                + " simulated here from its shadow at the end marker, in place (stamp "
                + shadow.Stamp
                + ", "
                + ghosts.Count
                + " grids: "
                + string.Join(
                    ", ",
                    ghosts.Select(ghost =>
                        ghost.SourceGrid + " " + ghost.Entity.BlocksCount + " blocks"
                    )
                )
                + ")"
        );
        return true;
    }

    /// <summary>Game thread: the ghosts' entities are the unit's simulated grids again, in the state of
    /// <paramref name="builders"/> (same order): what <see cref="ToGhosts"/> did, undone.</summary>
    /// <param name="parts">SE-3168, a start grid by grid: the unit's grids that were built again, not in the world yet, and
    /// the builders of all of its grids.</param>
    private static void SimulateKept(
        long unit,
        List<Ghost> ghosts,
        MyObjectBuilder_CubeGrid[] builders,
        long stamp,
        HashSet<long> steady,
        (List<MyEntity> Created, MyObjectBuilder_CubeGrid[] Builders)? parts = null
    )
    {
        List<MyEntity> entities = ghosts.Select(ghost => (MyEntity)ghost.Entity).ToList();
        // SE-3032: a puppet in a seat is no pilot of the simulated grid.
        GhostCharacters.ClearSeats(entities);
        foreach (Ghost ghost in ghosts)
        {
            Watched.TryRemove(ghost.SourceGrid, out _);
            Ghosts.Remove(ghost.SourceGrid);
            if (ByEntity.TryRemove(ghost.Entity.EntityId, out _))
                Interlocked.Decrement(ref m_count);
        }
        Shadows.Remove(unit);
        // The ghosts' bodies are out of the world: only the grids already here count as neighbors.
        MyObjectBuilder_CubeGrid[] whole = parts?.Builders ?? builders;
        List<MyEntity> all = entities.Concat(parts?.Created ?? []).ToList();
        List<MyCubeGrid> neighbors = SleepingNeighbors(all);
        ProtectStart(whole);
        for (int i = 0; i < ghosts.Count; i++)
        {
            MyCubeGrid grid = ghosts[i].Entity;
            MyObjectBuilder_CubeGrid builder = builders[i];
            MoveTo(grid, builder);
            grid.DestructibleBlocks = builder.DestructibleBlocks;
            LateIntegrity.Started(grid);
            grid.Editable = builder.Editable;
            grid.Save = true;
            EnableBodies(grid, ghosts[i].Disabled ?? new List<MyEntity>());
            if (grid.Physics != null && !grid.IsStatic)
            {
                grid.Physics.LinearVelocity = builder.LinearVelocity;
                grid.Physics.AngularVelocity = builder.AngularVelocity;
            }
            Dictionary<long, MyObjectBuilder_TimerBlock> timers = builder
                .CubeBlocks.OfType<MyObjectBuilder_TimerBlock>()
                .ToDictionary(block => block.EntityId);
            foreach (MyEntity entity in Tree(grid))
            {
                if (entity is MyProgrammableBlock pb)
                    RestartScript(pb);
                MyEntities.RegisterForUpdate(entity);
                if (
                    entity is MyTimerBlock timer
                    && timers.TryGetValue(timer.EntityId, out MyObjectBuilder_TimerBlock saved)
                )
                    DeltaAppliers.ResumeTimer(timer, saved);
            }
            if (!ghosts[i].Ran)
                FirstStart(grid);
            if (ghosts[i].BuiltFor != 0)
                KeptView.TellUnsynced(grid);
        }
        HoldKept(ghosts.Select(ghost => ghost.Entity).ToList());
        if (parts is { } mixed)
        {
            AddBuilt(mixed.Created);
            AttachTops(all, whole);
            DockAgain(ghosts.Select(ghost => ghost.Entity), builders);
            for (int i = 0; i < ghosts.Count; i++)
                Seat(ghosts[i].Entity, builders[i]);
            RelockGears(unit, all);
        }
        if (StartsOverFrames && whole.Length > 1)
            PowerOnce.Begin();
        KeepAsleep(unit, whole, all, neighbors, steady);
        UnitService.SetUnitGrids(unit, whole.Select(builder => builder.EntityId));
        ContractOffers.AdoptStarted();
        Held[unit] = UnitService.StateOf(unit).Epoch;
        ForgetCloses(unit, whole.Select(builder => builder.EntityId), whole.Length);
        SeenStamp(stamp);
        Interlocked.Exchange(ref m_nextSubscribeMs, 0);
    }

    /// <summary>SE-3458, game thread, all kept grids of the unit have their bodies back: docked connectors hold their grids
    /// together again. <see cref="EnableBodies"/> can't add a link whose other grid is still out of the world, and only the
    /// grid of the connector that made the link knows it, so nobody added it later: the two stayed docked by their state and
    /// drifted apart. The link is made anew for the place the grids have now: they may have docked differently on the other
    /// node. Gears lock again after this (<see cref="LandingGearRelock"/>).</summary>
    private static void HoldKept(List<MyCubeGrid> kept)
    {
        if (kept.Count < 2)
            return;
        foreach (MyCubeGrid grid in kept)
        foreach (MyShipConnector block in grid.GetFatBlocks<MyShipConnector>())
            if (
                block is { IsMaster: true, Connected: true, m_other: { } other }
                && other.CubeGrid != grid
                && kept.Contains(other.CubeGrid)
            )
                if (FarDocks.Apart(block, other, FarDocks.RelinkMeters))
                    LetGoFar(block, other);
                else
                    Try(block, block.RecreateConstraintInternal);
    }

    /// <summary>SE-3458, game thread, every unit pass: what is locked is held, whatever broke it. Connectors and gears that
    /// lost their link are linked again where they still touch. Otherwise they let go, so that the pass makes two units of
    /// them. Only grids that are simulated here are looked at, never a ghost or a unit on its way.</summary>
    private static void CheckLocks(List<MyCubeGrid> grids)
    {
        var links = new List<(long Block, MyCubeGrid Other)>();
        foreach (MyCubeGrid grid in grids)
            if (MyCubeGridGroups.Static.Physical.GetNode(grid) is { } node)
                foreach (var link in node.ChildLinks)
                    if (link.Value.NodeData is { MarkedForClose: false } other && !IsGhost(other))
                        links.Add((link.Key, other));
        foreach ((long id, MyCubeGrid linked) in links)
            switch (MyEntities.GetEntityById(id))
            {
                case MyShipConnector { Connected: true, m_other: { } other } half:
                    (MyShipConnector block, other) = half.IsMaster ? (half, other) : (other, half);
                    bool lost = LostLink(block.m_constraint, block.CubeGrid, other.CubeGrid);
                    if (
                        FarDocks.Apart(block, other)
                        || lost && FarDocks.Apart(block, other, FarDocks.RelinkMeters)
                    )
                        LetGoFar(block, other);
                    else if (lost)
                    {
                        Try(block, block.RecreateConstraintInternal);
                        if (block.m_constraint is { InWorld: true })
                            Log(
                                "connector "
                                    + block.EntityId
                                    + " of grid "
                                    + block.CubeGrid.EntityId
                                    + " had lost its link to grid "
                                    + other.CubeGrid.EntityId
                                    + ": linked again"
                            );
                    }
                    break;
                case MyLandingGear { LockMode: LandingGearMode.Locked } gear
                    when FarDocks.Apart(gear, linked):
                    gear.ResetLockConstraint(false);
                    Log(
                        "gear "
                            + id
                            + " of grid "
                            + gear.CubeGrid.EntityId
                            + " was locked to grid "
                            + linked.EntityId
                            + " out of its reach: unlocked"
                    );
                    break;
                case MyLandingGear { LockMode: LandingGearMode.Locked } gear
                    when LostLink(gear.m_constraint, gear.CubeGrid, linked):
                    // Locks to what it touches, if anything.
                    gear.ResetLockConstraint(true);
                    bool held = gear.m_constraint is { InWorld: true };
                    if (!held)
                        gear.ResetLockConstraint(false);
                    Log(
                        "gear "
                            + id
                            + " of grid "
                            + gear.CubeGrid.EntityId
                            + " had lost its link to grid "
                            + linked.EntityId
                            + (held ? ": locked again" : ": unlocked")
                    );
                    break;
            }
    }

    private static bool LostLink(HkConstraint link, MyCubeGrid grid, MyCubeGrid other) =>
        link is not { InWorld: true }
        && !(grid.IsStatic && other.IsStatic)
        && grid.Physics is { Enabled: true, IsInWorld: true } body
        && other.Physics is { Enabled: true, IsInWorld: true } others
        && body.HavokWorld == others.HavokWorld;

    private static void LetGoFar(MyShipConnector block, MyShipConnector other)
    {
        LetGo(block, other);
        DropLinks(block, other);
        DropLinks(other, block);
        FarDocks.Undock(block, other);
    }

    private static void MoveTo(MyCubeGrid grid, MyObjectBuilder_CubeGrid builder)
    {
        if (builder.PositionAndOrientation is not MyPositionAndOrientation at)
            return;
        MatrixD matrix = at.GetMatrix();
        grid.PositionComp.SetWorldMatrix(ref matrix);
    }

    private static long m_keptResumes;
    private static long m_rebuiltResumes;

    /// <summary>
    /// Game thread, SE-3029: the unit a target refused to start is simulated here again in the entity it had, which
    /// the stop kept as a ghost. Nothing was built from it elsewhere, so the entity is the final state, and its pilot
    /// sits in it and controls it as before T. A rebuild from the final state would close the grid under the pilot:
    /// the game then puts the body beside the seat, and the copy in the builder has to go (CleanResume), so the pilot
    /// lost the seat. False, with nothing changed, when the entity can't be used (<see cref="ResumeCause"/>): the
    /// caller builds the unit again.
    /// </summary>
    private static bool ResumeInPlace(StoppedUnit stopped)
    {
        List<Ghost> ghosts = new List<Ghost>();
        string cause = ResumeCause(stopped, ghosts);
        if (cause != null)
        {
            if (Volatile.Read(ref stopped.Refused) == 1)
            {
                Interlocked.Increment(ref m_rebuiltResumes);
                Log("unit " + stopped.Unit + " is built again from its final state: " + cause);
            }
            return false;
        }
        long started = Stopwatch.GetTimestamp();
        SimulateKept(stopped.Unit, ghosts, stopped.Builders, stopped.Stamp, null);
        Interlocked.Increment(ref m_keptResumes);
        AddCost(ref m_startTicks, ref m_startMaxTicks, started);
        Log(
            "unit "
                + stopped.Unit
                + " simulated here again in place: "
                + stopped.Target
                + " did not start it (stamp "
                + stopped.Stamp
                + ", "
                + ghosts[0].Entity.BlocksCount
                + " blocks, "
                + ghosts[0].Entity.GetFatBlocks<MyCockpit>().Count(seat => seat.Pilot != null)
                + " seated)"
        );
        return true;
    }

    /// <summary>Why a stopped unit's resume builds its grids again, null when the entity the stop kept can be
    /// simulated as it is. Fills <paramref name="ghosts"/> in the order of the builders.</summary>
    private static string ResumeCause(StoppedUnit stopped, List<Ghost> ghosts)
    {
        // Only where the target said that it did not start: a target that may have started fed these ghosts since.
        if (Volatile.Read(ref stopped.Refused) != 1)
            return "not refused";
        if (!KeepEntity || !ClusterConfig.GetBool("flip.resumeInPlace") || stopped.Kept == null)
            return "no kept entity";
        // Disabling and enabling the bodies one by one loses the constraints between a unit's grids.
        if (stopped.Builders.Length != 1)
            return "subgrids";
        foreach (MyObjectBuilder_CubeGrid builder in stopped.Builders)
        {
            if (
                !Ghosts.TryGetValue(builder.EntityId, out Ghost ghost)
                || ghost.Unit != 0
                || ghost.Rebuilding
                || ghost.Settings.Count > 0
                || ghost.Entity is not { MarkedForClose: false } grid
                || !stopped.Kept.Exists(kept =>
                    ReferenceEquals(kept.Grid, grid) && kept.Revision == ghost.Revision
                )
            )
                return "entity changed";
            if (grid.BlocksCount != builder.CubeBlocks.Count)
                return "block count";
            foreach (MyObjectBuilder_CubeBlock block in builder.CubeBlocks)
                switch (block)
                {
                    // Its zone closed at the stop.
                    case MyObjectBuilder_SafeZoneBlock:
                        return "safe zone block";
                    case MyObjectBuilder_LandingGear { IsLocked: true }:
                        return "landing gear locked";
                    case MyObjectBuilder_ShipConnector { Connected: true }:
                        return "connector connected";
                }
            ghosts.Add(ghost);
        }
        return null;
    }

    /// <summary>Why the unit's start builds its grids again, null when its shadow's entities can be simulated as they
    /// are. Fills <paramref name="ghosts"/> in the order of <paramref name="builders"/>.</summary>
    private static string InPlaceCause(
        long unit,
        MyObjectBuilder_CubeGrid[] builders,
        List<Ghost> ghosts
    )
    {
        // Subgrids attach in their first update after a build: a rotor, piston or wheel kept in place would not.
        if (builders.Length != 1)
            return "subgrids";
        foreach (MyObjectBuilder_CubeGrid builder in builders)
        {
            if (
                !Ghosts.TryGetValue(builder.EntityId, out Ghost ghost)
                || ghost.Unit != unit
                || ghost.Built != Detail.Full
                || ghost.Entity is not { MarkedForClose: false } grid
                || grid.EntityId != builder.EntityId
            )
                return "no shadow entity";
            if (ghost.Stale != null)
                return "outdated, " + ghost.Stale;
            if (grid.BlocksCount != builder.CubeBlocks.Count)
                return "block count";
            foreach (MyObjectBuilder_CubeBlock block in builder.CubeBlocks)
                switch (block)
                {
                    case MyObjectBuilder_SafeZoneBlock:
                        return "safe zone block";
                    case MyObjectBuilder_Cockpit { Pilot: not null }:
                        return "pilot";
                    case MyObjectBuilder_LandingGear { IsLocked: true }:
                        return "landing gear locked";
                    case MyObjectBuilder_ShipConnector { Connected: true }:
                        return "connector connected";
                }
            foreach (MyEntity entity in Tree(grid))
                if (ModLogic(entity.GameLogic) is { } type)
                    return "mod logic " + type;
            ghosts.Add(ghost);
        }
        return null;
    }

    private static readonly FieldInfo CompositeLogic =
        typeof(MyCompositeGameLogicComponent).GetField(
            "m_logicComponents",
            BindingFlags.Instance | BindingFlags.NonPublic
        );

    /// <summary>The type of a game logic component that is not the game's own, a mod's with state in memory, else null.</summary>
    private static string ModLogic(MyGameLogicComponent logic)
    {
        if (logic == null || logic is MyNullGameLogicComponent)
            return null;
        if (
            logic is MyCompositeGameLogicComponent
            && CompositeLogic?.GetValue(logic) is IEnumerable parts
        )
            return parts
                .OfType<MyGameLogicComponent>()
                .Select(ModLogic)
                .FirstOrDefault(x => x != null);
        string assembly = logic.GetType().Assembly.GetName().Name ?? "";
        return
            assembly.StartsWith("Sandbox", StringComparison.Ordinal)
            || assembly.StartsWith("SpaceEngineers", StringComparison.Ordinal)
            || assembly.StartsWith("VRage", StringComparison.Ordinal)
            ? null
            : logic.GetType().FullName;
    }

    private static readonly FieldInfo PbInstance = HarmonyLib.AccessTools.Field(
        typeof(MyProgrammableBlock),
        "m_instance"
    );
    private static readonly HarmonyLib.AccessTools.FieldRef<
        MyProgrammableBlock,
        bool
    > PbNeedsInstance = HarmonyLib.AccessTools.FieldRefAccess<MyProgrammableBlock, bool>(
        "m_needsInstantiation"
    );
    private static readonly MethodInfo PbSetAssembly = HarmonyLib.AccessTools.PropertySetter(
        typeof(MyProgrammableBlock),
        "CurrentAssembly"
    );

    /// <summary>The ghost's script stops: its instance goes, so the block's storage is the one the stop saved and the
    /// shadow's appliers set (they write the block's fields, which a block without an instance reports).</summary>
    private static void StopScript(MyProgrammableBlock pb)
    {
        if (pb.GameLogic?.GetAs<MyIngameScriptComponent>() is { } runner)
            runner.UpdateFrequency = Sandbox.ModAPI.Ingame.UpdateFrequency.None;
        PbInstance.SetValue(pb, null);
        PbNeedsInstance(pb) = false;
    }

    /// <summary>The simulated grid's script is made again in the block's next update, as a build does: compiled from
    /// the program and constructed with the storage, or filled with the memory that came along (ScriptMemory).</summary>
    private static void RestartScript(MyProgrammableBlock pb)
    {
        StopScript(pb);
        PbSetAssembly?.Invoke(pb, new object[] { null });
        PbNeedsInstance(pb) = true;
        pb.NeedsUpdate |= MyEntityUpdateEnum.EACH_FRAME;
    }
}
