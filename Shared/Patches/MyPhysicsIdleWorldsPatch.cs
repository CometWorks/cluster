using System.Collections.Generic;
using System.Runtime.CompilerServices;
using ClusterPlugin;
using HarmonyLib;
using Havok;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using VRage.Collections;
using VRageMath.Spatial;

namespace Shared.Patches;

/// <summary>
/// SE-2913: the game steps every Havok world each frame, on one job queue, and waits for all of them. A node with one
/// unit spent 3.4 ms a frame on physics with 10 worlds, 2 ms of it in FinishMtStep while the Havok threads idled. A
/// world with no awake island and no character has nothing to integrate, so this steps it only every
/// <c>physics.idleWorldStepFrames</c> frames, so pending operations (adds, wake-ups queued while it was locked) still
/// run. Each step is one frame long: a sleeping world has nothing to catch up, and a longer step would jerk a body
/// that just woke. Any awake island or character steps the world every frame again.
/// Off with <c>physics.skipIdleWorlds=false</c>: the game's own StepWorldsParallel runs.
/// </summary>
[HarmonyPatch(typeof(MyPhysics), "StepWorldsParallel")]
public static class MyPhysicsIdleWorldsPatch
{
    private static readonly AccessTools.FieldRef<HkJobQueue> JobQueue =
        AccessTools.StaticFieldRefAccess<HkJobQueue>(
            AccessTools.Field(typeof(MyPhysics), "m_jobQueue")
        );

    private static readonly AccessTools.FieldRef<HkJobThreadPool> ThreadPool =
        AccessTools.StaticFieldRefAccess<HkJobThreadPool>(
            AccessTools.Field(typeof(MyPhysics), "m_threadPool")
        );

    private static readonly System.Func<MyPhysics, int, int, bool> IsClusterActive =
        AccessTools.MethodDelegate<System.Func<MyPhysics, int, int, bool>>(
            AccessTools.Method(typeof(MyPhysics), "IsClusterActive")
        );

    private static readonly List<HkWorld> Stepped = new();

    // Weak keys: a destroyed world must not stay reachable from here. Its body list can still hold a closed grid's
    // orphaned child body (T-0274), which roots the whole grid (P1-HVK-ORPHAN).
    private static readonly ConditionalWeakTable<HkWorld, StrongBox<int>> IdleFrames = new();
    private static int s_frame;
    private static bool s_on;
    private static int s_every = 1;

    /// <summary>Worlds stepped and skipped since the start, for the status page and the rig.</summary>
    public static long SteppedWorlds;
    public static long SkippedWorlds;

    [HarmonyPrefix]
    private static bool Prefix(MyPhysics __instance)
    {
        if (s_frame++ % 60 == 0)
        {
            s_on = ClusterConfig.GetBool("physics.skipIdleWorlds");
            s_every = System.Math.Max(1, ClusterConfig.GetInt("physics.idleWorldStepFrames"));
        }
        if (!s_on || s_every == 1)
            return true;

        float frame = 1f / 60f * Sandbox.Engine.Utils.MyFakes.SIMULATION_SPEED;
        Stepped.Clear();
        ListReader<MyClusterTree.MyCluster> clusters = MyPhysics.Clusters.GetClusters();
        foreach (MyClusterTree.MyCluster cluster in clusters)
        {
            if (
                cluster.UserData is not HkWorld world
                || !IsClusterActive(__instance, cluster.ClusterId, world.CharacterRigidBodies.Count)
            )
                continue;
            if (
                world.CharacterRigidBodies.Count != 0
                || world.GetActiveSimulationIslandsCount() != 0
            )
            {
                if (IdleFrames.TryGetValue(world, out StrongBox<int> awake))
                    awake.Value = 0;
                Stepped.Add(world);
                continue;
            }
            StrongBox<int> idle = IdleFrames.GetOrCreateValue(world);
            if (++idle.Value < s_every)
            {
                SkippedWorlds++;
                continue;
            }
            idle.Value = 0;
            Stepped.Add(world);
        }
        SteppedWorlds += Stepped.Count;
        if (Stepped.Count == 0)
            return false;

        HkJobQueue queue = JobQueue();
        HkJobThreadPool pool = ThreadPool();
        using (MyEntities.StartAsyncUpdateBlock())
        using (HkAccessControl.PushState(HkAccessControl.AccessState.SharedRead))
        {
            queue.WaitPolicy = HkJobQueue.WaitPolicyT.WAIT_INDEFINITELY;
            pool.ExecuteJobQueue(queue);
            foreach (HkWorld world in Stepped)
            {
                world.ExecutePendingCriticalOperations();
                world.UnmarkForWrite();
                world.InitMtStep(queue, frame);
            }
            queue.WaitPolicy = HkJobQueue.WaitPolicyT.WAIT_UNTIL_ALL_WORK_COMPLETE;
            queue.ProcessAllJobs();
            pool.WaitForCompletion();
            foreach (HkWorld world in Stepped)
            {
                world.FinishMtStep(queue, pool);
                world.MarkForWrite();
            }
        }
        Stepped.Clear();
        return false;
    }
}
