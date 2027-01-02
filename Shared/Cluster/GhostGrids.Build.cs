using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using HarmonyLib;
using Havok;
using Sandbox.Game.Entities;
using VRage;
using VRage.Game;
using VRage.ModAPI;

namespace ClusterPlugin;

/// <summary>
/// SE-3161: a ghost built over several frames. The blocks of a grid take 0.1 ms each, so one of 6,000 blocks held up the game
/// thread for half a second, and a player who came back to 25 stations had a node that stood still for seconds. The build
/// runs on a thread of its own, but never next to the game thread: <see cref="Step"/> lets it go on for
/// <c>ghost.buildMs</c> and waits until it stops before its next block. So nothing of the game sees two threads. As in the
/// game's own CreateFromObjectBuilderParallel the ids of the new entities are kept apart from the world's until it is done.
/// </summary>
internal sealed class SlicedBuild
{
    [ThreadStatic]
    private static SlicedBuild t_current;

    private readonly MyObjectBuilder_CubeGrid m_builder;
    private readonly SemaphoreSlim m_go = new(0);
    private readonly SemaphoreSlim m_stopped = new(0);
    private readonly List<IMyEntity> m_entities = new();
    private Thread m_thread;
    private long m_until;
    private Exception m_error;

    public SlicedBuild(MyObjectBuilder_CubeGrid builder) => m_builder = builder;

    /// <summary>The grid a ghost is built of.</summary>
    public long Of { get; init; }

    /// <summary>SE-3431: nobody needs the grid any more. The blocks it still lacks are left out, so it is done in its next
    /// step, and it is closed.</summary>
    public bool Abandoned
    {
        get => Volatile.Read(ref m_abandoned);
        set => Volatile.Write(ref m_abandoned, value);
    }

    private bool m_abandoned;

    public MyCubeGrid Grid { get; private set; }
    public long GridId => m_builder.EntityId;
    public bool Done => Volatile.Read(ref m_done);
    public bool Started => m_thread != null;
    public int Slices { get; private set; }
    public double LongestMs { get; private set; }
    public double TotalMs { get; private set; }

    /// <summary>Game thread: goes on until <paramref name="until"/> (Stopwatch ticks). True when it is done.</summary>
    public bool Step(long until)
    {
        long started = Stopwatch.GetTimestamp();
        m_until = until;
        if (m_thread == null)
        {
            m_thread = new Thread(Run) { IsBackground = true, Name = "Ghost build" };
            m_thread.Start();
        }
        else
        {
            m_go.Release();
        }
        m_stopped.Wait();
        double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        (Slices, TotalMs, LongestMs) = (Slices + 1, TotalMs + ms, Math.Max(LongestMs, ms));
        return Done;
    }

    private bool m_done;

    private void Run()
    {
        t_current = this;
        // As the game's MyEntityCreationThread: without it, the first collision shape crashes the process.
        HkBaseSystem.InitThread("Ghost build");
        MyEntityIdentifier.InEntityCreationBlock = true;
        MyEntityIdentifier.LazyInitPerThreadStorage(2048);
        try
        {
            Grid = MyEntities.CreateFromObjectBuilder(m_builder, fadeIn: false) as MyCubeGrid;
        }
        catch (Exception exception)
        {
            m_error = exception;
        }
        MyEntityIdentifier.GetPerThreadEntities(m_entities);
        MyEntityIdentifier.ClearPerThreadEntities();
        HkBaseSystem.QuitThread();
        Volatile.Write(ref m_done, true);
        m_stopped.Release();
    }

    /// <summary>Before each block of any grid: on the thread of a build that has had its time, wait for the next step.
    /// False: the block is left out.</summary>
    internal static bool BeforeBlock()
    {
        SlicedBuild build = t_current;
        if (build == null)
            return true;
        if (!build.Abandoned && Stopwatch.GetTimestamp() >= build.m_until)
        {
            build.m_stopped.Release();
            build.m_go.Wait();
        }
        return !build.Abandoned;
    }

    /// <summary>Game thread, when it is done: gives the entities their ids in the world. Null when one of them is taken or
    /// the build failed: the grid is closed.</summary>
    public MyCubeGrid Register()
    {
        if (m_error != null)
            GhostGrids.Log("sliced build of " + m_builder.EntityId + " failed: " + m_error);
        if (Grid == null)
            return null;
        if (m_entities.Any(entity => MyEntityIdentifier.ExistsById(entity.EntityId)))
        {
            Close();
            return null;
        }
        foreach (IMyEntity entity in m_entities)
        {
            MyEntityIdentifier.AddEntityWithId(entity);
            // Its name was taken while the entity it replaces was there.
            if (entity is VRage.Game.Entity.MyEntity named && !string.IsNullOrEmpty(named.Name))
                MyEntities.SetEntityName(named, possibleRename: false);
        }
        return Grid;
    }

    public void Close() => Grid?.Close();
}

[HarmonyPatch(typeof(MyCubeGrid), "AddBlock", typeof(MyObjectBuilder_CubeBlock), typeof(bool))]
internal static class SlicedBuildPatch
{
    private static bool Prefix() => SlicedBuild.BeforeBlock();
}

internal static partial class GhostGrids
{
    private static readonly List<(SlicedBuild Build, Func<bool> Done, bool Start)> SlicedBuilds =
        new();

    /// <summary>SE-2848: a unit that starts waits for this grid, a ghost has time. It goes behind the build that is under way:
    /// a mod may keep something in a static field while a grid is made.</summary>
    private static void EnqueueStart(SlicedBuild build, Func<bool> done)
    {
        int at = SlicedBuilds.FindIndex(one => !one.Start && !one.Build.Started);
        SlicedBuilds.Insert(at < 0 ? SlicedBuilds.Count : at, (build, done, true));
    }

    /// <summary>SE-3431: the unit starts here, so a ghost of its grids has no use any more. The start of a large base waited
    /// for seconds until the ghost of it that was under way was done.</summary>
    private static void AbandonGhosts(MyObjectBuilder_CubeGrid[] grids)
    {
        foreach (MyObjectBuilder_CubeGrid grid in grids)
            AbandonGhost(grid.EntityId);
    }

    private static void AbandonGhost(long grid)
    {
        foreach (var (build, _, start) in SlicedBuilds)
            if (!start && build.Of == grid)
                build.Abandoned = true;
    }

    /// <summary>Game thread: builds the grid over the next frames, then <paramref name="install"/> puts it into the world.
    /// False: it has no use any more. It gets null when <c>ghost.buildMs</c> is 0: then it builds the grid itself, in one
    /// frame.</summary>
    private static void BuildSliced(
        MyObjectBuilder_CubeGrid builder,
        Detail detail,
        bool keepIds,
        Func<(SlicedBuild, GridState)?, bool> install,
        GridState known = null
    )
    {
        if (ClusterConfig.GetInt("ghost.buildMs") <= 0)
        {
            install(null);
            return;
        }
        long of = builder.EntityId;
        GridState state;
        try
        {
            state =
                known ?? (keepIds && detail == Detail.Full && KeepEntity ? Encode(builder) : null);
            Prepare(builder, keepIds);
        }
        catch
        {
            install(null); // It fails there as well, where the caller deals with it.
            throw;
        }
        SlicedBuild build = new(builder) { Of = of };
        SlicedBuilds.Add((build, () => install((build, state)), false));
    }

    /// <summary>From this many blocks on, about 0.2 s, a unit's grids are made ahead.</summary>
    private const int BuildAheadBlocks = 2000;

    /// <summary>
    /// SE-3335, game thread: makes a large unit's grids over the next frames, then <paramref name="done"/>, which must not
    /// throw, adds them to the world in one. An outpost of 16,875 blocks held a frame for 5 s, about half of it for this.
    /// The units queued behind it wait, so a pad still comes before the ship on it. A grid with a pilot is left to that
    /// last frame: whether the player's body is here already is known only then. False: nothing is made ahead.
    /// </summary>
    private static bool BuildAhead(
        long unit,
        long epoch,
        MyObjectBuilder_CubeGrid[] builders,
        Action<Dictionary<long, SlicedBuild>> done
    )
    {
        bool hold = StartsOverFrames;
        MyObjectBuilder_CubeGrid[] grids = builders
            .Where(builder => hold || !Pilots([builder]).Any())
            .DistinctBy(builder => builder.EntityId)
            .ToArray();
        if (
            ClusterConfig.GetInt("ghost.buildMs") <= 0
            || grids.Sum(builder => builder.CubeBlocks.Count) < BuildAheadBlocks
        )
            return false;
        AbandonGhosts(builders);
        Dictionary<long, SlicedBuild> made = new();
        if (hold)
        {
            HoldAll(unit, grids, () => ToStart(unit, epoch), () => done(made));
            return true;
        }
        Builds.Held = true;
        foreach (MyObjectBuilder_CubeGrid builder in grids)
        {
            SlicedBuild build = new(builder);
            EnqueueStart(
                build,
                () =>
                {
                    made[builder.EntityId] = build;
                    if (made.Count == grids.Length)
                    {
                        Builds.Held = SlicedBuilds.Exists(one => one.Start);
                        LogMade(made.Values, grids);
                        done(made);
                    }
                    return true;
                }
            );
        }
        return true;
    }

    private static void LogMade(ICollection<SlicedBuild> made, MyObjectBuilder_CubeGrid[] grids) =>
        Log(
            $"made {made.Count} grids with {grids.Sum(grid => grid.CubeBlocks.Count)} blocks ahead: slices={made.Sum(one => one.Slices)} slicedMs={made.Sum(one => one.TotalMs):0} longestSliceMs={made.Max(one => one.LongestMs):0}"
        );

    /// <summary>SE-3398: the grids of a shadow that took too long. Their builds get <c>unit.buildBudgetMs</c> a frame.</summary>
    private static readonly HashSet<long> Hurried = new();

    /// <summary>Game thread: this grid's build goes before those that nothing waits for, and gets more of each frame. False:
    /// it has none.</summary>
    private static bool Hurry(long grid)
    {
        int from = SlicedBuilds.FindIndex(one => one.Build.GridId == grid);
        if (from < 0)
            return false;
        if (!Hurried.Add(grid) || SlicedBuilds[from].Build.Started)
            return true;
        var entry = SlicedBuilds[from];
        SlicedBuilds.RemoveAt(from);
        int to = SlicedBuilds.FindIndex(one =>
            !one.Start && !one.Build.Started && !Hurried.Contains(one.Build.GridId)
        );
        SlicedBuilds.Insert(to < 0 ? SlicedBuilds.Count : to, entry);
        return true;
    }

    private static void TickSlicedBuilds()
    {
        if (SlicedBuilds.Count == 0)
            return;
        // An empty node runs a few frames a second: a large grid would take longer than its unit's move waits for it.
        ClusterRuntime.Wake(2);
        // Units that wait behind a large one get here what a frame gives them otherwise (SE-3335).
        int budget = ClusterConfig.GetInt(
            Builds.Held && Builds.Count > 0 || Hurried.Count > 0
                ? "unit.buildBudgetMs"
                : "ghost.buildMs"
        );
        long until =
            budget <= 0
                ? long.MaxValue
                : Stopwatch.GetTimestamp() + budget * Stopwatch.Frequency / 1000;
        do
        {
            (SlicedBuild build, Func<bool> done, _) = SlicedBuilds[0];
            if (!build.Done)
            {
                if (!build.Step(until))
                    return;
                // Its collision shape can take long, and so can the world's part.
                if (Stopwatch.GetTimestamp() >= until)
                    return;
            }
            SlicedBuilds.RemoveAt(0);
            Hurried.Remove(build.GridId);
            try
            {
                if (!done())
                    build.Close();
                if (build.Abandoned)
                    Log(
                        $"the ghost of grid {build.Of} was not built to its end, it has no use any more: slices={build.Slices} slicedMs={build.TotalMs:0}"
                    );
            }
            catch (Exception exception)
            {
                build.Close();
                Log("ghost failed: " + exception);
            }
        } while (SlicedBuilds.Count != 0 && Stopwatch.GetTimestamp() < until);
    }
}
