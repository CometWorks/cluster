using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime;
using System.Threading;
using HarmonyLib;

namespace ClusterTestPlugin;

/// <summary>SE-2848: what the game thread's long frames are made of while grids are built and added.</summary>
internal static class BuildPhaseRoutes
{
    private static readonly (string Name, string Type, string Method)[] Timers =
    {
        // This rig's own look at the base. It isn't counted.
        ("probe", "ClusterTestPlugin.FirstBuildRoutes", "State"),
        ("shadow", "ClusterPlugin.GhostGrids", "ApplyShadow"),
        ("saves", "ClusterPlugin.GhostGrids", "TickUnitSaves"),
        ("conveyors", "Sandbox.Game.GameSystems.Conveyors.MyConveyorLine", "UpdateIsWorking"),
        ("slice", "ClusterPlugin.SlicedBuild", "Step"),
        ("start", "ClusterPlugin.GhostGrids", "StartFromShadow"),
        ("load", "ClusterPlugin.GhostGrids", "MaterializeNow"),
        ("closeOld", "ClusterPlugin.GhostGrids", "CloseShadows"),
        ("make", "Sandbox.Game.Entities.MyEntities", "CreateFromObjectBuilder"),
        ("make.blocks", "Sandbox.Game.Entities.MyCubeGrid", "AddBlock"),
        ("make.physics", "Sandbox.Game.Entities.MyCubeGrid", "RebuildGrid"),
        ("add", "Sandbox.Game.Entities.MyEntities", "Add"),
        ("add.blocks", "Sandbox.Game.Entities.MyCubeBlock", "OnAddedToScene"),
        ("add.useObjects", "Sandbox.Game.Components.MyUseObjectsComponent", "RecreatePhysics"),
        ("add.bodies", "Sandbox.Engine.Physics.MyPhysicsBody", "Activate"),
        ("add.events", "Sandbox.Game.Entities.MyEntities", "RaiseEntityAdd"),
        ("netIds", "VRage.Network.MyReplicationLayer", "AddNetworkObject"),
        (
            "replicables",
            "Sandbox.Engine.Multiplayer.MyMultiplayerServerBase",
            "CreateReplicableForObject"
        ),
        ("firstUpdate", "Sandbox.Game.Entities.MyEntities", "UpdateOnceBeforeFrame"),
        ("update", "Sandbox.Game.Entities.MyEntities", "UpdateBeforeSimulation"),
        ("physicsStep", "Sandbox.Engine.Physics.MyPhysics", "StepWorlds"),
        ("send", "VRage.Network.MyReplicationServer", "SendUpdate"),
    };

    private static readonly int Slice = Array.FindIndex(Timers, timer => timer.Name == "slice");
    private const double LongMs = 50;
    private static readonly Dictionary<MethodBase, int> Ids = new();
    private static readonly long[] Ticks = new long[Timers.Length];
    private static readonly int[] Calls = new int[Timers.Length];
    private static readonly int[] Depth = new int[Timers.Length];
    private static readonly List<object> Long = new();
    private static readonly List<string> Missing = new();
    private static bool m_on;
    private static int m_thread;
    private static long m_last;
    private static TimeSpan m_gc;
    private static int m_frames;
    private static TimeSpan m_jit;
    private static double m_jitMs;
    private static double m_sliceMs;

    /// <summary>Game thread, once per frame.</summary>
    public static void Update()
    {
        if (!m_on)
            return;
        long now = Stopwatch.GetTimestamp();
        double ms = Stopwatch.GetElapsedTime(m_last + Ticks[0], now).TotalMilliseconds;
        TimeSpan gc = GC.GetTotalPauseDuration();
        TimeSpan jit = JitInfo.GetCompilationTime(currentThread: true);
        lock (Long)
        {
            m_frames++;
            m_jitMs += (jit - m_jit).TotalMilliseconds;
            m_sliceMs += Ticks[Slice] * 1e3 / Stopwatch.Frequency;
            if (ms >= LongMs && Long.Count < 2000)
                Long.Add(
                    new
                    {
                        at = DateTime.UtcNow.ToString("HH:mm:ss.fff"),
                        ms = Math.Round(ms),
                        gc = Math.Round((gc - m_gc).TotalMilliseconds),
                        parts = Timers
                            .Select(
                                (timer, i) => (timer.Name, Ms: Ticks[i] * 1e3 / Stopwatch.Frequency)
                            )
                            .Where(part => part.Ms >= 1)
                            .ToDictionary(part => part.Name, part => Math.Round(part.Ms)),
                    }
                );
        }
        Array.Clear(Ticks);
        Array.Clear(Calls);
        (m_last, m_gc, m_jit) = (now, gc, jit);
    }

    private static void Prefix(MethodBase __originalMethod, out long __state)
    {
        __state = 0;
        if (
            Environment.CurrentManagedThreadId == m_thread
            && Ids.TryGetValue(__originalMethod, out int id)
            && Depth[id]++ == 0
        )
            __state = Stopwatch.GetTimestamp();
    }

    private static void Finalizer(MethodBase __originalMethod, long __state)
    {
        if (
            Environment.CurrentManagedThreadId != m_thread
            || !Ids.TryGetValue(__originalMethod, out int id)
        )
            return;
        // Patched while it ran.
        if (Depth[id] == 0)
            return;
        if (--Depth[id] != 0 || __state == 0)
            return;
        Ticks[id] += Stopwatch.GetTimestamp() - __state;
        Calls[id]++;
    }

    private static void Install()
    {
        m_thread = Environment.CurrentManagedThreadId;
        Harmony harmony = new("ClusterTestPlugin.BuildPhases");
        HarmonyMethod prefix = new(typeof(BuildPhaseRoutes), nameof(Prefix)),
            finalizer = new(typeof(BuildPhaseRoutes), nameof(Finalizer));
        for (int i = 0; i < Timers.Length; i++)
        {
            MethodInfo[] methods =
                AccessTools
                    .TypeByName(Timers[i].Type)
                    ?.GetMethods(AccessTools.allDeclared)
                    .Where(method =>
                        method.Name == Timers[i].Method
                        && !method.IsAbstract
                        && !method.ContainsGenericParameters
                    )
                    .ToArray()
                ?? [];
            if (methods.Length == 0)
                Missing.Add(
                    Timers[i].Name
                        + (AccessTools.TypeByName(Timers[i].Type) == null ? " (type)" : "")
                );
            foreach (MethodInfo method in methods)
            {
                Ids[method] = i;
                harmony.Patch(method, prefix: prefix, finalizer: finalizer);
            }
        }
        m_last = Stopwatch.GetTimestamp();
        m_gc = GC.GetTotalPauseDuration();
        m_jit = JitInfo.GetCompilationTime(currentThread: true);
        m_on = true;
    }

    public static void Register()
    {
        // GET /build-phases[?reset=true] -> {frames, jitMs, sliceMs, missing, long: [{at, ms, gc, parts}]}: the frames of 50 ms and
        // more since the last reset, with the time their parts took. jitMs: compiling on the game thread. The first call starts it. A part includes the parts within it.
        TestRoutes.Add(
            "GET",
            "/build-phases",
            context =>
            {
                TestRoutes.OnGameThread<object>(() =>
                {
                    if (!m_on)
                        Install();
                    return null;
                });
                bool reset = context.Request.QueryString["reset"] == "true";
                object result;
                lock (Long)
                {
                    result = new
                    {
                        frames = m_frames,
                        jitMs = Math.Round(m_jitMs),
                        sliceMs = Math.Round(m_sliceMs),
                        missing = Missing,
                        @long = Long.ToArray(),
                    };
                    if (reset)
                    {
                        Long.Clear();
                        m_frames = 0;
                        m_jitMs = m_sliceMs = 0;
                    }
                }
                TestRoutes.Json(context, 200, result);
            }
        );
    }
}
