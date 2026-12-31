using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using ClusterPlugin;
using HarmonyLib;
using ParallelTasks;
using Sandbox;
using Sandbox.Engine.Multiplayer;
using Sandbox.Engine.Networking;
using Sandbox.Engine.Physics;
using Sandbox.Engine.Platform;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.World;
using VRage.Game.Components;
using VRage.Network;
using Part = ClusterPlugin.MainThreadTime.Part;

namespace Shared.Patches;

/// <summary>SE-3363: the frame around <see cref="MainThreadTime"/>'s parts.</summary>
[HarmonyPatch(typeof(Game), "UpdateInternal")]
internal static class MainThreadFramePatch
{
    [HarmonyPrefix]
    private static void Prefix()
    {
        if (ClusterRuntime.IsClustered)
            MainThreadTime.FrameStarts();
    }

    [HarmonyPostfix]
    private static void Postfix()
    {
        if (ClusterRuntime.IsClustered)
            MainThreadTime.FrameEnds();
    }
}

/// <summary>
/// SE-3363: the parts of the game thread's time (<see cref="MainThreadTime"/>). A part left by an exception ends with the
/// frame. The physics step has its part in <see cref="MyPhysicsPatch"/>.
/// </summary>
[HarmonyPatch]
internal static class MainThreadPartPatch
{
    private static readonly Dictionary<MethodBase, Part> Targets = new()
    {
        [Method(typeof(MyNetworkReader), nameof(MyNetworkReader.Process))] = Part.NetworkIn,
        [Method(typeof(MyReplicationServer), nameof(MyReplicationServer.UpdateBefore))] =
            Part.Replication,
        [Method(typeof(MyReplicationServer), nameof(MyReplicationServer.UpdateClientStateGroups))] =
            Part.Replication,
        [Method(typeof(MyReplicationServer), nameof(MyReplicationServer.SendUpdate))] =
            Part.Replication,
        [Method(typeof(Parallel), nameof(Parallel.RunCallbacks))] = Part.Callbacks,
        [Method(typeof(MySandboxGame), "ProcessInvoke")] = Part.Callbacks,
        [Method(typeof(MyEntities), nameof(MyEntities.UpdateBeforeSimulation))] = Part.Entities,
        [Method(typeof(MyEntities), nameof(MyEntities.Simulate))] = Part.Entities,
        [Method(typeof(MyEntities), nameof(MyEntities.UpdateAfterSimulation))] = Part.Entities,
        [Method(typeof(MyParallelEntityUpdateOrchestrator), "PerformParallelUpdate")] =
            Part.EntitiesParallel,
        [Method(typeof(MyProgrammableBlock), "ExecuteCode")] = Part.Scripts,
        [Method(typeof(MyPhysics), nameof(MyPhysics.Simulate))] = Part.Physics,
        [Method(typeof(ClusterRuntime), nameof(ClusterRuntime.Tick))] = Part.Cluster,
        [Method(typeof(ClusterRuntime), nameof(ClusterRuntime.Update))] = Part.Cluster,
    };

    private static MethodBase Method(Type type, string name) =>
        AccessTools.DeclaredMethod(type, name)
        ?? throw new MissingMethodException(type.FullName, name);

    private static IEnumerable<MethodBase> TargetMethods() => Targets.Keys;

    [HarmonyPrefix]
    private static void Prefix(MethodBase __originalMethod, out Part __state) =>
        __state = MainThreadTime.Enter(Targets[__originalMethod]);

    [HarmonyPostfix]
    private static void Postfix(Part __state) => MainThreadTime.Leave(__state);
}

/// <summary>
/// SE-3363: the session components' part. In a sampled frame this walks the components in the game's place, to time each
/// one; the walk is the game's, and Performance's version of it steps back for that frame.
/// </summary>
[HarmonyPatch(typeof(MySession), nameof(MySession.UpdateComponents))]
internal static class MainThreadComponentsPatch
{
    [HarmonyPrefix, HarmonyPriority(Priority.First)]
    private static bool Prefix(MySession __instance, out Part __state)
    {
        __state = MainThreadTime.Enter(Part.Components);
        if (!MainThreadTime.Sampling)
            return true;
        Walk(__instance, 1, component => component.UpdateBeforeSimulation());
        MyMultiplayer.Static?.ReplicationLayer.Simulate();
        Walk(__instance, 2, component => component.Simulate());
        Walk(__instance, 4, component => component.UpdateAfterSimulation());
        return false;
    }

    private static void Walk(MySession session, int phase, Action<MySessionComponentBase> update)
    {
        if (!session.m_sessionComponentsForUpdate.TryGetValue(phase, out var components))
            return;
        // A copy: a component may add or remove one while it updates.
        foreach (MySessionComponentBase component in components.ToArray())
            if (component.UpdatedBeforeInit() || MySandboxGame.IsGameReady)
                MainThreadTime.SampleComponent(component, () => update(component));
    }

    [HarmonyPostfix]
    private static void Postfix(Part __state) => MainThreadTime.Leave(__state);
}
