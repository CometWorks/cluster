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

    public MyCubeGrid Grid { get; private set; }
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
        return Volatile.Read(ref m_done);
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

    /// <summary>Before each block of any grid: on the thread of a build that has had its time, wait for the next step.</summary>
    internal static void BeforeBlock()
    {
        SlicedBuild build = t_current;
        if (build == null || Stopwatch.GetTimestamp() < build.m_until)
            return;
        build.m_stopped.Release();
        build.m_go.Wait();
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
    private static void Prefix() => SlicedBuild.BeforeBlock();
}

internal static partial class GhostGrids
{
    private static readonly Queue<(SlicedBuild Build, Func<bool> Done)> SlicedBuilds = new();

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
        SlicedBuild build = new(builder);
        SlicedBuilds.Enqueue((build, () => install((build, state))));
    }

    private static void TickSlicedBuilds()
    {
        if (SlicedBuilds.Count == 0)
            return;
        long until =
            Stopwatch.GetTimestamp()
            + ClusterConfig.GetInt("ghost.buildMs") * Stopwatch.Frequency / 1000;
        do
        {
            (SlicedBuild build, Func<bool> done) = SlicedBuilds.Peek();
            if (!build.Step(until))
                return;
            SlicedBuilds.Dequeue();
            try
            {
                if (!done())
                    build.Close();
            }
            catch (Exception exception)
            {
                build.Close();
                Log("ghost failed: " + exception);
            }
        } while (SlicedBuilds.Count != 0 && Stopwatch.GetTimestamp() < until);
    }
}
