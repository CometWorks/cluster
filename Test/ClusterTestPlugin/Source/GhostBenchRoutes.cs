using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using ClusterPlugin;
using HarmonyLib;
using Sandbox;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Library.Utils;
using VRage.Network;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>
/// SE-2849 ghost cost bench (Test/ghost_cost_scenario.py): drives ships with real thrust and gyro inputs, and samples
/// what a node pays per frame.
/// </summary>
internal static class GhostBenchRoutes
{
    private sealed class Drive
    {
        public long Grid;
        public float Thrust;
        public float Yaw;
        public double Period;
        public int Phase = -1;
        public List<IMyThrust> Forward = new();
        public List<IMyThrust> Backward = new();
        public List<IMyGyro> Gyros = new();
    }

    private static readonly Dictionary<long, Drive> Drives = new();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();

    private static long m_frames;
    private static long m_busyTicks;
    private static long m_replicationTicks;
    private static long m_physicsStart;
    private static TimeSpan m_gcPauseStart;
    private static readonly int[] GcStart = new int[3];
    private static readonly Dictionary<long, long> CostStart = new();
    private static readonly Stopwatch Window = Stopwatch.StartNew();
    private static bool m_patched;

    public static void Update()
    {
        m_frames++;
        m_busyTicks += MySandboxGame.Static?.FrameTimeTicks ?? 0;
        if (Drives.Count == 0)
            return;
        double now = Clock.Elapsed.TotalSeconds;
        foreach (Drive drive in Drives.Values)
        {
            int phase = drive.Period > 0 ? (int)(now / drive.Period) % 2 : 0;
            if (phase == drive.Phase)
                continue;
            drive.Phase = phase;
            foreach (IMyThrust thrust in drive.Forward)
                thrust.ThrustOverridePercentage = phase == 0 ? drive.Thrust : 0;
            foreach (IMyThrust thrust in drive.Backward)
                thrust.ThrustOverridePercentage = phase == 1 ? drive.Thrust : 0;
            foreach (IMyGyro gyro in drive.Gyros)
            {
                gyro.GyroOverride = drive.Yaw != 0;
                gyro.Yaw = phase == 0 ? drive.Yaw : -drive.Yaw;
            }
        }
    }

    private static void SendUpdatePrefix(out long __state) => __state = Stopwatch.GetTimestamp();

    private static void SendUpdatePostfix(long __state) =>
        m_replicationTicks += Stopwatch.GetTimestamp() - __state;

    public static void Register()
    {
        // POST /ghost-test-drive?grid=&thrust=0..1&yaw=rad/s&period=s - full override on the thrusters of the strongest
        // direction (and of the opposite one), swapped every period, with the gyros yawing one way then the other. Batteries
        // are charged and reactors fueled first, so a prefab flies. thrust=0 and yaw=0 stops the drive.
        TestRoutes.Add(
            "POST",
            "/ghost-test-drive",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                float thrust = (float)TestRoutes.Double(context, "thrust");
                float yaw = (float)TestRoutes.Double(context, "yaw");
                double period = TestRoutes.Double(context, "period");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => StartDrive(grid, thrust, yaw, period))
                );
            }
        );
        // GET /character-test-builder?entity= - {body}: the character's builder as /cluster/character-arrive takes it
        // (base64 XML), so a test can plant a second copy of a body on another node (SE-2940 duplicate guard).
        TestRoutes.Add(
            "GET",
            "/character-test-builder",
            context =>
            {
                long entity = TestRoutes.Long(context, "entity");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread<object>(() =>
                    {
                        if (
                            MyEntities.GetEntityById(entity)
                            is not Sandbox.Game.Entities.Character.MyCharacter body
                        )
                            return new { error = "no character " + entity };
                        using var stream = new System.IO.MemoryStream();
                        VRage.ObjectBuilders.Private.MyObjectBuilderSerializerKeen.SerializeXML(
                            stream,
                            body.GetObjectBuilder(true)
                        );
                        return new { body = Convert.ToBase64String(stream.ToArray()) };
                    })
                );
            }
        );
        // POST /ghost-test-close?grids=id,id - closes those grids (and stops their drives).
        TestRoutes.Add(
            "POST",
            "/ghost-test-close",
            context =>
            {
                long[] grids = (context.Request.QueryString["grids"] ?? "")
                    .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(id => long.Parse(id, CultureInfo.InvariantCulture))
                    .ToArray();
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        int closed = 0;
                        foreach (long id in grids)
                        {
                            Drives.Remove(id);
                            if (
                                MyEntities.GetEntityById(id) is MyCubeGrid grid
                                && !grid.MarkedForClose
                            )
                            {
                                grid.Close();
                                closed++;
                            }
                        }
                        return new { closed };
                    })
                );
            }
        );
        // GET /ghost-bench-sample?grids=id,id[&reset=true][&gc=true] - since the last reset: frames, the game thread's busy
        // time (Game.FrameTimeTicks), the replication send, the Havok step, the update cost charged to each listed grid
        // (MyEntitySimCostPatch), and the managed heap (after a full collection with gc=true) and process memory now.
        TestRoutes.Add(
            "GET",
            "/ghost-bench-sample",
            context =>
            {
                if (!m_patched)
                {
                    m_patched = true;
                    new Harmony("ClusterTestPlugin.GhostBench").Patch(
                        AccessTools.Method(
                            typeof(MyReplicationServer),
                            nameof(MyReplicationServer.SendUpdate)
                        ),
                        prefix: new HarmonyMethod(
                            typeof(GhostBenchRoutes),
                            nameof(SendUpdatePrefix)
                        ),
                        postfix: new HarmonyMethod(
                            typeof(GhostBenchRoutes),
                            nameof(SendUpdatePostfix)
                        )
                    );
                }
                long[] grids = (context.Request.QueryString["grids"] ?? "")
                    .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(id => long.Parse(id, CultureInfo.InvariantCulture))
                    .ToArray();
                bool reset = context.Request.QueryString["reset"] == "true";
                bool gc = context.Request.QueryString["gc"] == "true";
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => Sample(grids, reset, gc))
                );
            }
        );
    }

    private static object StartDrive(long grid, float thrust, float yaw, double period)
    {
        MyCubeGrid entity =
            MyEntities.GetEntityById(grid) as MyCubeGrid
            ?? throw new InvalidOperationException("No grid " + grid);
        if (thrust == 0 && yaw == 0)
        {
            if (Drives.Remove(grid, out Drive stopped))
            {
                foreach (IMyThrust t in stopped.Forward.Concat(stopped.Backward))
                    t.ThrustOverridePercentage = 0;
                foreach (IMyGyro g in stopped.Gyros)
                    g.GyroOverride = false;
            }
            return new { grid, stopped = true };
        }
        foreach (MyCubeBlock block in entity.GetFatBlocks())
        {
            if (block is MyBatteryBlock battery)
            {
                battery.CurrentStoredPower = battery.MaxStoredPower;
                ((IMyFunctionalBlock)battery).Enabled = true;
            }
            if (block is MyReactor reactor && reactor.GetInventory() is { } inventory)
                inventory.AddItems(100, new MyObjectBuilder_Ingot { SubtypeName = "Uranium" });
            if (block is IMyFunctionalBlock functional && block is IMyThrust or IMyGyro)
                functional.Enabled = true;
        }
        List<IMyThrust> thrusters = entity.GetFatBlocks().OfType<IMyThrust>().ToList();
        Vector3I strongest = thrusters
            .GroupBy(t => ((MyThrust)t).ThrustForwardVector)
            .OrderByDescending(g => g.Sum(t => t.MaxEffectiveThrust))
            .Select(g => g.Key)
            .FirstOrDefault();
        Drive drive = new Drive
        {
            Grid = grid,
            Thrust = thrust,
            Yaw = yaw,
            Period = period,
            Forward = thrusters.Where(t => ((MyThrust)t).ThrustForwardVector == strongest).ToList(),
            Backward = thrusters
                .Where(t => ((MyThrust)t).ThrustForwardVector == -strongest)
                .ToList(),
            Gyros = entity.GetFatBlocks().OfType<IMyGyro>().ToList(),
        };
        Drives[grid] = drive;
        return new
        {
            grid,
            forward = drive.Forward.Count,
            backward = drive.Backward.Count,
            working = thrusters.Count(t => t.IsWorking),
            gyros = drive.Gyros.Count,
            mass = entity.Physics?.Mass ?? 0,
        };
    }

    private static object Sample(long[] grids, bool reset, bool gc)
    {
        long physics = MyPhysicsSeams.StepWallTicks;
        Dictionary<long, long> cost = new();
        int blocks = 0;
        foreach (long id in grids)
            if (MyEntities.GetEntityById(id) is MyCubeGrid grid)
            {
                cost[id] = grid.SimCostTicks;
                blocks += grid.BlocksCount;
            }
        double seconds = Window.Elapsed.TotalSeconds;
        long heap = GC.GetTotalMemory(gc);
        Process self = Process.GetCurrentProcess();
        object result = new
        {
            seconds = Math.Round(seconds, 3),
            frames = m_frames,
            busyUs = Math.Round(new MyTimeSpan(m_busyTicks).Microseconds),
            replicationUs = m_replicationTicks * 1_000_000 / Stopwatch.Frequency,
            physicsUs = (physics - m_physicsStart) * 1_000_000 / Stopwatch.Frequency,
            gridCostUs = cost.Sum(pair =>
                pair.Value - CostStart.GetValueOrDefault(pair.Key, pair.Value)
            )
                * 1_000_000
                / Stopwatch.Frequency,
            grids = cost.Count,
            blocks,
            heapBytes = heap,
            gcPauseUs = (long)(GC.GetTotalPauseDuration() - m_gcPauseStart).TotalMicroseconds,
            gcGen0 = GC.CollectionCount(0) - GcStart[0],
            gcGen1 = GC.CollectionCount(1) - GcStart[1],
            gcGen2 = GC.CollectionCount(2) - GcStart[2],
            privateBytes = self.PrivateMemorySize64,
            workingSetBytes = self.WorkingSet64,
        };
        if (reset)
        {
            m_frames = 0;
            m_busyTicks = 0;
            m_replicationTicks = 0;
            m_physicsStart = physics;
            m_gcPauseStart = GC.GetTotalPauseDuration();
            for (int gen = 0; gen < 3; gen++)
                GcStart[gen] = GC.CollectionCount(gen);
            CostStart.Clear();
            foreach (KeyValuePair<long, long> pair in cost)
                CostStart[pair.Key] = pair.Value;
            Window.Restart();
        }
        return result;
    }
}
