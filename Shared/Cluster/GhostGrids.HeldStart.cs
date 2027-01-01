using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using HarmonyLib;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.EntityComponents;
using SpaceEngineers.Game.Entities.Blocks.SafeZone;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.Entity;
using VRage.Game.Entity.EntityComponents.Interfaces;
using VRage.Game.ObjectBuilders.Components;

namespace ClusterPlugin;

/// <summary>
/// SE-2848 (<c>unit.startOverFrames</c>): a large unit starts without a long frame. A base of 31,000 blocks in 77 grids stopped
/// its node for 9 s when it loaded and for 7 s at each move, as all of it was made and put into the world in one frame. Now
/// each grid is made over several frames (<see cref="SlicedBuild"/>) and enters the world in a frame of its own, held: as a
/// ghost it has no bodies in the Havok world, and nothing of it is updated, a mod's logic neither. When all are there, one
/// frame starts the unit in place (<see cref="StartInParts"/>), so no grid runs while one that it holds is missing. A held grid
/// has the unit's final state and never ran, so it starts as one that was built in that frame.
/// </summary>
internal static partial class GhostGrids
{
    /// <summary>From this many blocks on a flip's target builds the grids it can't keep over several frames. The unit stands
    /// still for as long, so a few blocks are better built at once.</summary>
    private const int HeldStartBlocks = 500;

    private static bool StartsOverFrames =>
        KeepParts
        && KeepEntity
        && ClusterConfig.GetInt("ghost.buildMs") > 0
        && ClusterConfig.GetBool("unit.startOverFrames");

    /// <summary>The held grids. Replaced, never changed: the patches read it on any thread.</summary>
    private static volatile HashSet<long> m_held = new();

    internal static bool IsHeld(MyEntity entity) =>
        m_held is { Count: > 0 } held
        && entity != null
        && held.Contains((entity.GetTopMostParent() ?? entity).EntityId);

    private static void SetHeld(long grid, bool held)
    {
        if (m_held.Contains(grid) == held)
            return;
        HashSet<long> next = new(m_held);
        if (held)
            next.Add(grid);
        else
            next.Remove(grid);
        m_held = next;
    }

    /// <summary>The node owns the unit at this epoch and still has to start it.</summary>
    private static bool ToStart(long unit, long epoch) =>
        UnitService.StateOf(unit) == (UnitNodeState.Sim, epoch)
        && !Live(unit)
        && !HeldAt(unit, epoch);

    private static readonly System.Reflection.MethodInfo CopyObject = AccessTools.Method(
        typeof(object),
        "MemberwiseClone"
    );

    /// <summary>What a held grid is made from. The unit's start needs <paramref name="builder"/> as it is: a ghost has empty
    /// seats and no speed.</summary>
    private static MyObjectBuilder_CubeGrid AsHeld(MyObjectBuilder_CubeGrid builder)
    {
        var held = (MyObjectBuilder_CubeGrid)CopyObject.Invoke(builder, null);
        held.CubeBlocks = builder
            .CubeBlocks.Select(block =>
                (
                    block is MyObjectBuilder_Cockpit { Pilot: not null }
                    || block.ComponentContainer?.Components?.Exists(data =>
                        data.Component is MyObjectBuilder_HierarchyComponentBase
                    ) == true
                )
                    ? (MyObjectBuilder_CubeBlock)block.Clone()
                    : block
            )
            .ToList();
        Prepare(held, keepIds: true);
        return held;
    }

    /// <summary>Game thread: puts the grid that was made into the world, held, in place of its ghost. A grid that can't be held
    /// is built in the frame of the start.</summary>
    private static bool Hold(
        long unit,
        MyObjectBuilder_CubeGrid builder,
        MyObjectBuilder_CubeGrid held,
        SlicedBuild build
    )
    {
        long grid = builder.EntityId;
        try
        {
            Undock([builder]);
            // An entity of that id that is still closing.
            if (!Ghosts.ContainsKey(grid))
                CloseShadows(unit, [builder]);
            SetHeld(grid, true);
            Install(
                NodeId,
                grid,
                auto: false,
                Detail.Full,
                held,
                0,
                unit: unit,
                sliced: (build, null)
            );
            LogMissing(unit, builder, Ghosts[grid].Entity);
            Watched.TryRemove(grid, out _);
            return true;
        }
        catch (Exception exception)
        {
            SetHeld(grid, false);
            Log("unit " + unit + ": grid " + grid + " is built at the start: " + exception.Message);
            return false;
        }
    }

    /// <summary>Game thread, a grid that never ran does from now on: what the game does when it adds a grid to the world and
    /// a ghost doesn't get.</summary>
    private static void FirstStart(MyCubeGrid grid)
    {
        bool held = m_held.Contains(grid.EntityId);
        SetHeld(grid.EntityId, false);
        foreach (MyEntity entity in Tree(grid))
        {
            if (held)
                ((IMyGameLogicComponent)entity.GameLogic)?.RegisterForUpdate();
            if (entity is MySafeZoneBlock zone)
                BlockSafeZones.AddedToScene(zone);
        }
    }

    /// <summary>Game thread: the unit starts from its held grids. False, with nothing changed, when it has none.</summary>
    private static bool StartHeld(
        long unit,
        MyObjectBuilder_CubeGrid[] builders,
        long stamp,
        string from,
        HashSet<long> steady
    ) =>
        builders.Any(builder => m_held.Contains(builder.EntityId))
        && StartInParts(
            new ShadowUnit { Unit = unit, Stamp = stamp },
            builders,
            steady,
            from + ", over frames"
        );

    /// <summary>Game thread: the unit didn't start, its held grids go.</summary>
    private static void DropHeld(IEnumerable<MyObjectBuilder_CubeGrid> builders)
    {
        foreach (MyObjectBuilder_CubeGrid builder in builders)
        {
            if (!m_held.Contains(builder.EntityId))
                continue;
            if (Ghosts.Remove(builder.EntityId, out Ghost ghost))
                Drop(ghost.Entity, returns: true);
            SetHeld(builder.EntityId, false);
        }
    }

    /// <summary>Game thread, the end marker: when the grids that can't be kept are large, they are built over the next frames,
    /// and <paramref name="start"/> follows. The unit counts as resuming until then. False: it starts now.</summary>
    private static bool StartOverFrames(
        ShadowUnit shadow,
        MyObjectBuilder_CubeGrid[] builders,
        Action start
    )
    {
        long unit = shadow.Unit;
        if (!StartsOverFrames)
            return false;
        Dictionary<MyObjectBuilder_CubeGrid, string> causes = builders
            .Select(builder => (Builder: builder, Cause: PartCause(unit, builder)))
            .Where(part => part.Cause != null)
            .ToDictionary(part => part.Builder, part => part.Cause);
        MyObjectBuilder_CubeGrid[] anew = causes.Keys.ToArray();
        if (anew.Sum(builder => builder.CubeBlocks.Count) < HeldStartBlocks)
            return false;
        long epoch = UnitService.StateOf(unit).Epoch;
        long began = Environment.TickCount64;
        void Started()
        {
            Resuming.Remove(unit);
            if (!ToStart(unit, epoch))
            {
                Log("unit " + unit + " is no longer to be started here");
                DropHeld(anew);
                foreach (MyObjectBuilder_CubeGrid builder in builders)
                    if (Downgrade(builder.EntityId, unit) is { } ghost)
                        ghost.Auto = ghost.Discovered = true;
                return;
            }
            Log(
                $"unit {unit} stood still for {Environment.TickCount64 - began} ms while {anew.Length} of its grids with {anew.Sum(builder => builder.CubeBlocks.Count)} blocks were built"
            );
            foreach ((MyObjectBuilder_CubeGrid builder, string cause) in causes)
                NoteRebuilt(unit, builder, cause);
            start();
            ClusterRuntime.WakeHeartbeat();
        }
        void Done()
        {
            try
            {
                Started();
            }
            finally
            {
                // Not before: the seats that still wait for their pilots are known only once the unit runs.
                Interlocked.Decrement(ref m_starting);
            }
        }
        AbandonGhosts(builders);
        HoldAll(unit, anew, () => ToStart(unit, epoch), Done);
        Resuming.Add(unit);
        Interlocked.Increment(ref m_starting);
        Shadows.Remove(unit);
        foreach (MyObjectBuilder_CubeGrid builder in builders)
        {
            Watched.TryRemove(builder.EntityId, out _);
            if (!Ghosts.TryGetValue(builder.EntityId, out Ghost ghost) || ghost.Entity == null)
                continue;
            // The feed has ended. The ghost stands where the unit will start.
            SetMotion(ghost, false);
            ghost.HasPose = false;
            MoveTo(ghost.Entity, builder);
        }
        return true;
    }

    private static int m_starting;

    /// <summary>A flip's unit is built here after its end marker. The Gateway takes it as started: a body that arrived now
    /// would stand in a ghost, and a client that came now would find no body in the seat.</summary>
    internal static bool StartsUnderWay =>
        Volatile.Read(ref m_starting) > 0 || Array.Exists(m_seats, AwaitsPilot);

    /// <summary>Seats that a flip's start here gave a pilot to take, and when. Replaced, never changed.</summary>
    private static volatile (MyCockpit Seat, long SinceMs)[] m_seats = [];

    /// <summary>Longer than a slow frame, shorter than a body's arrival and its client's adoption wait.</summary>
    private const long SeatWaitMs = 10_000;

    /// <summary>SE-3416: a seat takes the pilot of the unit's state in its first update after the start. Until then the body
    /// is in no seat, and a client adopted now would be bound to the body instead of the ship. A seat that isn't in the scene
    /// gets no update.</summary>
    private static bool AwaitsPilot((MyCockpit Seat, long SinceMs) one) =>
        (one.Seat.m_savedPilot != null || Volatile.Read(ref UnitFaults.HoldSeats) != 0)
        && one.Seat.InScene
        && !one.Seat.MarkedForClose
        && !IsGhost(one.Seat);

    /// <summary>Game thread, the frame of the unit's start.</summary>
    private static void AwaitPilots(MyObjectBuilder_CubeGrid[] builders)
    {
        long now = Environment.TickCount64;
        m_seats = builders
            .SelectMany(builder => builder.CubeBlocks)
            .OfType<MyObjectBuilder_Cockpit>()
            .Where(seat => seat.Pilot != null)
            .Select(seat => MyEntities.GetEntityById(seat.EntityId))
            .OfType<MyCockpit>()
            .Select(seat => (seat, now))
            .Concat(m_seats)
            .Where(AwaitsPilot)
            .ToArray();
    }

    /// <summary>Game thread, every frame. One seat that never takes its pilot must not keep all clients off this node.</summary>
    internal static void TickSeats()
    {
        if (m_seats.Length == 0)
            return;
        long now = Environment.TickCount64;
        int held = Volatile.Read(ref UnitFaults.HoldSeats);
        long limitMs = held > 0 ? held : SeatWaitMs;
        foreach ((MyCockpit seat, long since) in m_seats.Where(AwaitsPilot))
            if (now - since >= limitMs)
                Log(
                    $"WARNING: seat {seat.EntityId} on grid {seat.CubeGrid.EntityId} has not taken its pilot in {now - since} ms: clients no longer wait for it"
                );
        m_seats = m_seats.Where(one => AwaitsPilot(one) && now - one.SinceMs < limitMs).ToArray();
    }

    /// <summary>Listener thread: a body's arrival is served on another thread once the unit runs, 20 s later at most. The
    /// adoption of its client asks <see cref="StartsUnderWay"/> itself.</summary>
    internal static bool DeferUntilStarted(System.Net.HttpListenerContext context, Action serve)
    {
        if (
            !StartsUnderWay
            || context.Request.Url?.AbsolutePath is not { } path
            || !path.EndsWith("/character-arrive", StringComparison.OrdinalIgnoreCase)
                // Without a state it only says that the client comes, and the client is right behind.
                && !(
                    path.EndsWith("/character-bind", StringComparison.OrdinalIgnoreCase)
                    && context.Request.ContentLength64 != 0
                )
        )
            return false;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            SpinWait.SpinUntil(() => !StartsUnderWay, 20_000);
            try
            {
                serve();
            }
            catch (Exception exception)
            {
                Log("a body's arrival failed: " + exception);
            }
        });
        return true;
    }

    /// <summary>Game thread: makes the grids over the next frames and puts each into the world, held; then
    /// <paramref name="done"/>.</summary>
    private static void HoldAll(
        long unit,
        MyObjectBuilder_CubeGrid[] grids,
        Func<bool> wanted,
        Action done
    )
    {
        int left = grids.Length;
        List<SlicedBuild> made = new();
        // Grids that someone still sits in: their ghosts stay until the frame of the start.
        List<(MyObjectBuilder_CubeGrid Builder, Action Hold)> occupied = new();
        // First, as a throw must leave nothing behind.
        MyObjectBuilder_CubeGrid[] copies = grids.Select(AsHeld).ToArray();
        Builds.Held = true;
        foreach (
            (MyObjectBuilder_CubeGrid builder, MyObjectBuilder_CubeGrid held) in grids.Zip(copies)
        )
        {
            SlicedBuild build = new(held);
            bool Put() => wanted() && Hold(unit, builder, held, build);
            EnqueueStart(
                build,
                () =>
                {
                    made.Add(build);
                    bool used = true;
                    if (SeatedIn([builder]).Count != 0)
                        occupied.Add(
                            (
                                builder,
                                () =>
                                {
                                    if (!Put())
                                        build.Close();
                                }
                            )
                        );
                    else
                        used = Put();
                    if (--left == 0)
                    {
                        Builds.Held = SlicedBuilds.Exists(one => one.Start);
                        LogMade(made, grids);
                        var seated = SeatedIn(occupied.Select(one => one.Builder).ToArray());
                        occupied.ForEach(one => one.Hold());
                        // Whatever fails from here on, this grid may be simulated by now and must not be closed as unused.
                        Try(() =>
                        {
                            done();
                            if (UnitFaults.Take(ref UnitFaults.FailStarted))
                                throw new InvalidOperationException("test fault");
                        });
                        Try(() => SeatAgain(unit, seated));
                    }
                    return used;
                }
            );
        }
        void Try(Action act)
        {
            try
            {
                act();
            }
            catch (Exception exception)
            {
                Log("start of unit " + unit + " over frames failed: " + exception);
            }
        }
    }
}

/// <summary>SE-2848: the logic of mods and scripts on a held grid waits for the unit's start. The game updates it apart from its
/// entity, so what stops a ghost's updates doesn't stop it.</summary>
[HarmonyPatch(typeof(MyGameLogic))]
internal static class HeldLogicPatches
{
    [HarmonyPrefix]
    [HarmonyPatch(nameof(MyGameLogic.RegisterForUpdate))]
    private static bool RegisterPrefix(MyGameLogicComponent component) =>
        !GhostGrids.IsHeld(component.Entity as MyEntity);

    [HarmonyPrefix]
    [HarmonyPatch(nameof(MyGameLogic.ChangeUpdate))]
    private static bool ChangePrefix(MyGameLogicComponent component) =>
        !GhostGrids.IsHeld(component.Entity as MyEntity);
}

/// <summary>SE-2848: a base's connectors dock in the first update after its start, and with each the game works out the power
/// of the whole base, then once more for each of its grids: 0.4 s for 77 grids. In the two frames after such a start each
/// power grid is worked out once, at their end. Whoever asks for its state meanwhile still has it worked out.</summary>
[HarmonyPatch(typeof(MyResourceDistributorComponent))]
internal static class PowerOnce
{
    private static readonly object Lock = new();
    private static readonly HashSet<MyResourceDistributorComponent> Waiting = new();
    private static volatile int m_frames;

    /// <summary>Starts that follow each other closely don't put it off.</summary>
    internal static void Begin()
    {
        if (m_frames == 0)
            m_frames = 2;
    }

    /// <summary>Game thread, once a frame.</summary>
    internal static void Tick()
    {
        if (m_frames == 0 || --m_frames > 0)
            return;
        MyResourceDistributorComponent[] waiting;
        lock (Lock)
        {
            waiting = Waiting.ToArray();
            Waiting.Clear();
        }
        // The others were joined into these.
        HashSet<MyResourceDistributorComponent> used = MyCubeGridGroups
            .Static.Logical.Groups.Select(group => group.GroupData.ResourceDistributor)
            .ToHashSet<MyResourceDistributorComponent>();
        foreach (MyResourceDistributorComponent power in waiting.Where(used.Contains))
            power.UpdateBeforeSimulation();
    }

    [HarmonyPrefix]
    [HarmonyPatch(nameof(MyResourceDistributorComponent.UpdateBeforeSimulation))]
    private static bool UpdatePrefix(MyResourceDistributorComponent __instance)
    {
        if (m_frames == 0)
            return true;
        lock (Lock)
            Waiting.Add(__instance);
        return false;
    }
}
