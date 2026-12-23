using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using ClusterPlugin;
using HarmonyLib;
using Sandbox;
using Sandbox.Game.Entities;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>
/// SE-3029 (sleep_pile_scenario.py): what putting resting grids to sleep costs the game thread. Times
/// ClusterControlServer.SleepIsland and GhostGrids.WithMoving, per call and summed per frame. Game thread only.
/// </summary>
internal static class SleepStatsRoutes
{
    private static readonly MethodInfo Sleep = AccessTools.Method(
        typeof(ClusterControlServer),
        "SleepIsland"
    );
    private static readonly Dictionary<string, List<double>> Calls = new();
    private static readonly Dictionary<ulong, double> Frames = new();
    private static int s_gaveBack;
    private static bool s_patched;

    public static void Register()
    {
        // POST /sleep-stats -> the times since the last call, milliseconds; the first call starts them.
        TestRoutes.Add(
            "POST",
            "/sleep-stats",
            context => TestRoutes.Json(context, 200, TestRoutes.OnGameThread(Read))
        );
        // POST /sleep-beside-moving?grids=&movers= -> gives the last movers grids 1 m/s and puts the first to sleep in the
        // same frame, as if one of a connected heap moved.
        TestRoutes.Add(
            "POST",
            "/sleep-beside-moving",
            context =>
            {
                long[] ids = TestRoutes
                    .Query(context, "grids", "")
                    .Split(',')
                    .Select(long.Parse)
                    .ToArray();
                int movers = (int)TestRoutes.Long(context, "movers");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        MyCubeGrid[] grids = ids.Select(id =>
                                (MyCubeGrid)MyEntities.GetEntityById(id)
                            )
                            .ToArray();
                        foreach (MyCubeGrid grid in grids)
                            grid.Physics.RigidBody.Activate();
                        MyCubeGrid[] moving = grids.TakeLast(movers).ToArray();
                        foreach (MyCubeGrid grid in moving)
                            grid.Physics.LinearVelocity = new Vector3(1, 0, 0);
                        int bodies = grids[0]
                            .Physics.RigidBody.GetSimulationIsland()
                            .GetEntityCount();
                        object slept = Sleep.Invoke(null, new object[] { grids[0] });
                        return new
                        {
                            bodies,
                            slept,
                            slowest = moving.Min(grid => grid.Physics.LinearVelocity.Length()),
                            movingAwake = moving.Count(grid => grid.Physics.RigidBody.IsActive),
                        };
                    })
                );
            }
        );
    }

    private static object Read()
    {
        if (!s_patched)
        {
            var harmony = new Harmony("ClusterTestPlugin.sleep-stats");
            foreach (
                MethodInfo method in new[]
                {
                    Sleep,
                    AccessTools.Method(typeof(GhostGrids), "WithMoving"),
                }
            )
                harmony.Patch(
                    method,
                    new HarmonyMethod(typeof(SleepStatsRoutes), nameof(Before)),
                    new HarmonyMethod(typeof(SleepStatsRoutes), nameof(After))
                );
            if (Sleep.ReturnType == typeof(bool))
                harmony.Patch(
                    Sleep,
                    postfix: new HarmonyMethod(typeof(SleepStatsRoutes), nameof(Result))
                );
            s_patched = true;
        }
        var result = new
        {
            calls = Calls.ToDictionary(pair => pair.Key, pair => Summary(pair.Value)),
            frames = Summary(Frames.Values),
            gaveBack = s_gaveBack,
        };
        Calls.Clear();
        Frames.Clear();
        s_gaveBack = 0;
        return result;
    }

    private static object Summary(ICollection<double> ms) =>
        new
        {
            count = ms.Count,
            average = ms.Count == 0 ? 0 : Math.Round(ms.Average(), 4),
            worst = ms.Count == 0 ? 0 : Math.Round(ms.Max(), 4),
        };

    private static void Before(out long __state) => __state = Stopwatch.GetTimestamp();

    private static void After(long __state, MethodBase __originalMethod)
    {
        double ms = Stopwatch.GetElapsedTime(__state).TotalMilliseconds;
        if (!Calls.TryGetValue(__originalMethod.Name, out List<double> times))
            Calls[__originalMethod.Name] = times = new List<double>();
        times.Add(ms);
        ulong frame = MySandboxGame.Static.SimulationFrameCounter;
        Frames[frame] = Frames.GetValueOrDefault(frame) + ms;
    }

    private static void Result(bool __result)
    {
        if (!__result)
            s_gaveBack++;
    }
}
