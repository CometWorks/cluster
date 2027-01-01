using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using Sandbox.Game.Entities;
using Shared.Tools;
using VRage.Game.Entity;
using VRage.ModAPI;
using VRage.Utils;

namespace ClusterPlugin;

/// <summary>
/// T-0124. Writes <see cref="MyEntitySeams.SimCostTicks"/>, the per-entity CPU term of the node load (NodeLoad).
///
/// WHY THIS EXISTS. The load sample (NodeLoad.SampleSimLoad) sums `entity.SimCostTicks` deltas over the
/// node's grids, and that field HAD NO WRITER: nothing charged it from
/// MyParallelEntityUpdateOrchestrator's dispatch loops. So the term was identically zero cluster-wide and the
/// per-grid load was the physics share alone - the whole node's Havok step handed out pro
/// rata by active-body count, which tracks MOVEMENT and is close to orthogonal to the cost of
/// holding content. T-0120 patched around it by charging the unattributed main-thread remainder
/// spread by member count; that fixed the per-NODE total but left the metric with no per-entity
/// measurement at all. This restores one.
///
/// HOW. Every call the orchestrator makes into an entity's update is redirected to a timing
/// wrapper of the same signature. The alternative - rewriting the loop bodies to keep a chained
/// timestamp - is one Stopwatch read per entity instead of two, but it has
/// to reconstruct the loop shape from IL and breaks silently when the game's loops change. A
/// call redirect asserts an exact site count and throws when the count moves.
///
/// COST. Two Stopwatch.GetTimestamp() calls per entity-update. The each-frame lists dominate:
/// ~1500 entities x 60 Hz x 2 reads is ~180k reads/s, order 4 ms/s of wall time on one thread
/// against the ~1000 ms/s budget a node has. Measured, not assumed - see the ticket. It is gated
/// anyway: `balance.entityCostSampling` defaults on but turns the wrapper into a straight
/// passthrough when off, so the cost can be removed live without a redeploy.
/// </summary>
[HarmonyPatch(typeof(MyParallelEntityUpdateOrchestrator))]
internal static class MyEntitySimCostPatch
{
    /// <summary>
    /// Read once per dispatch rather than per entity: ClusterConfig.Get walks a dictionary and
    /// does a string compare, which is not something to do 90,000 times a second. Refreshed by
    /// <see cref="RefreshEnabled"/> from the orchestrator's own dispatch entry points.
    /// </summary>
    private static bool m_enabled = true;

    internal static bool Enabled => m_enabled;

    internal static void RefreshEnabled()
    {
        m_enabled =
            ClusterRuntime.IsClustered && ClusterConfig.GetBool("balance.entityCostSampling");
    }

    // ---- the timing wrappers -------------------------------------------------------------
    //
    // Each has the signature of the call it replaces, receiver first. The inner call is a
    // virtual dispatch made from THIS assembly, which Harmony has not patched, so there is no
    // recursion. The serial wrappers do not catch: an entity that throws out of its update did so
    // before this patch existed too, and swallowing it here would hide it. The two parallel ones
    // do (SE-1583), see below.

    internal static void Charge(MyEntity entity, long started)
    {
        // Interlocked inside AddSimCostTicks: the parallel handlers run on worker threads.
        // SE-2483: to the top of the entity's hierarchy, the grid or character. A functional block registers for
        // updates itself, so a grid's programmable blocks, AI blocks, turrets and thrusters were charged to block
        // entities nobody reads, and the grid's own ticks held only its grid-level update. The parent walk is two
        // or three field reads.
        long ticks = Stopwatch.GetTimestamp() - started;
        MyEntity top = entity.GetTopMostParent();
        top.AddSimCostTicks(ticks);
        if (MainThreadTime.Sampling) // SE-3363
            MainThreadTime.Sample(entity, top, ticks);
    }

    public static void UpdateBeforeSimulation(MyEntity entity)
    {
        if (!m_enabled)
        {
            entity.UpdateBeforeSimulation();
            return;
        }
        long started = Stopwatch.GetTimestamp();
        try
        {
            entity.UpdateBeforeSimulation();
        }
        finally
        {
            Charge(entity, started);
        }
    }

    public static void UpdateBeforeSimulation10(MyEntity entity)
    {
        if (!m_enabled)
        {
            entity.UpdateBeforeSimulation10();
            return;
        }
        long started = Stopwatch.GetTimestamp();
        try
        {
            entity.UpdateBeforeSimulation10();
        }
        finally
        {
            Charge(entity, started);
        }
    }

    public static void UpdateBeforeSimulation100(MyEntity entity)
    {
        if (!m_enabled)
        {
            entity.UpdateBeforeSimulation100();
            return;
        }
        long started = Stopwatch.GetTimestamp();
        try
        {
            entity.UpdateBeforeSimulation100();
        }
        finally
        {
            Charge(entity, started);
        }
    }

    public static void UpdateAfterSimulation(MyEntity entity)
    {
        if (!m_enabled)
        {
            entity.UpdateAfterSimulation();
            return;
        }
        long started = Stopwatch.GetTimestamp();
        try
        {
            entity.UpdateAfterSimulation();
        }
        finally
        {
            Charge(entity, started);
        }
    }

    public static void UpdateAfterSimulation10(MyEntity entity)
    {
        if (!m_enabled)
        {
            entity.UpdateAfterSimulation10();
            return;
        }
        long started = Stopwatch.GetTimestamp();
        try
        {
            entity.UpdateAfterSimulation10();
        }
        finally
        {
            Charge(entity, started);
        }
    }

    public static void UpdateAfterSimulation100(MyEntity entity)
    {
        if (!m_enabled)
        {
            entity.UpdateAfterSimulation100();
            return;
        }
        long started = Stopwatch.GetTimestamp();
        try
        {
            entity.UpdateAfterSimulation100();
        }
        finally
        {
            Charge(entity, started);
        }
    }

    public static void Simulate(MyEntity entity)
    {
        if (!m_enabled)
        {
            entity.Simulate();
            return;
        }
        long started = Stopwatch.GetTimestamp();
        try
        {
            entity.Simulate();
        }
        finally
        {
            Charge(entity, started);
        }
    }

    // The parallel handlers take IMyParallelUpdateable, not MyEntity. Every implementer in the
    // orchestrator's lists is a MyEntity, but the static type is not, so the charge is skipped
    // rather than cast-and-throw: an un-chargeable implementer must not take the update with it.
    //
    // SE-1583: unlike the serial wrappers above, these two DO catch. A throw on a worker thread
    // fails the whole ParallelTasks.ForEach, which the game loop turns into a server stop: one
    // imported character stopped seven nodes in a row on 2026-11-15. The entity skips the rest of
    // its update for this frame, the first throw of each entity is logged with its stack, and
    // every throw is counted.
    public static void UpdateBeforeSimulationParallel(IMyParallelUpdateable entity)
    {
        long started = Stopwatch.GetTimestamp();
        try
        {
            entity.UpdateBeforeSimulationParallel();
        }
        catch (Exception exception)
        {
            Fault(entity, nameof(UpdateBeforeSimulationParallel), exception);
        }
        finally
        {
            if (m_enabled && entity is MyEntity charged)
                Charge(charged, started);
        }
    }

    public static void UpdateAfterSimulationParallel(IMyParallelUpdateable entity)
    {
        long started = Stopwatch.GetTimestamp();
        try
        {
            entity.UpdateAfterSimulationParallel();
        }
        catch (Exception exception)
        {
            Fault(entity, nameof(UpdateAfterSimulationParallel), exception);
        }
        finally
        {
            if (m_enabled && entity is MyEntity charged)
                Charge(charged, started);
        }
    }

    private static readonly ConcurrentDictionary<long, byte> s_faulted =
        new ConcurrentDictionary<long, byte>();
    private static long s_faults;

    /// <summary>Exceptions caught in the parallel entity updates since start.</summary>
    internal static long ParallelUpdateFaults => Interlocked.Read(ref s_faults);

    internal static void Fault(IMyParallelUpdateable entity, string update, Exception exception)
    {
        Interlocked.Increment(ref s_faults);
        MyEntity named = entity as MyEntity;
        if (!s_faulted.TryAdd(named?.EntityId ?? 0, 0))
            return;
        // SE-3467: to the game log too. On the console alone it was missing from the log that showed the node stop.
        string line =
            "[ClusterPlugin] parallel_update_fault update="
            + update
            + " entity="
            + (named?.EntityId ?? 0)
            + " type="
            + entity.GetType().Name
            + " name="
            + named?.DisplayName
            + " (logged once per entity; what threw is skipped for this frame, the node keeps running): "
            + exception;
        if (MyLog.Default != null)
            MyLog.Default.WriteLineAndConsole(line);
        else
            Console.WriteLine(line);
    }

    // ---- the redirects -------------------------------------------------------------------

    /// <summary>
    /// Replace every call to <paramref name="target"/> with a call to the same-named wrapper on
    /// this class, and THROW if the number of sites is not exactly <paramref name="expected"/>.
    ///
    /// The count assertion is the whole safety argument. A silent zero-replacement transpiler
    /// leaves SimCostTicks at 0 - which is indistinguishable from the bug this patch exists to
    /// fix, and would be read as "the port did not help" rather than "the port did not apply".
    /// A count that grows is equally a signal: the game added an update path this does not know
    /// about, and the metric would be quietly missing part of the cost.
    /// </summary>
    private static IEnumerable<CodeInstruction> Redirect(
        IEnumerable<CodeInstruction> instructions,
        MethodBase original,
        MethodInfo target,
        int expected
    )
    {
        MethodInfo wrapper =
            AccessTools.Method(typeof(MyEntitySimCostPatch), target.Name)
            ?? throw new CodeInstructionNotFound(
                $"{original.Name}: no wrapper named {target.Name}"
            );
        List<CodeInstruction> il = instructions.ToList();
        List<int> sites = il.FindAllIndex(ci => ci.Calls(target));
        if (sites.Count != expected)
            throw new CodeInstructionNotFound(
                $"{original.Name}: expected {expected} call(s) to {target.DeclaringType?.Name}.{target.Name}, found {sites.Count}"
            );
        foreach (int site in sites)
        {
            il[site].opcode = OpCodes.Call;
            il[site].operand = wrapper;
        }
        return il;
    }

    private static MethodInfo Entity(string name) =>
        AccessTools.DeclaredMethod(typeof(MyEntity), name, Type.EmptyTypes)
        ?? throw new CodeInstructionNotFound($"MyEntity.{name} not found");

    private static MethodInfo Parallel(string name) =>
        AccessTools.DeclaredMethod(typeof(IMyParallelUpdateable), name, Type.EmptyTypes)
        ?? throw new CodeInstructionNotFound($"IMyParallelUpdateable.{name} not found");

    // Site counts read off the current decompiled orchestrator: the *10 and *100 loops each walk
    // a plain list and a "Heavy" list, hence two per method; UpdateAfterSimulation walks
    // m_entitiesForUpdate and m_entitiesForUpdateAfter. 14 sites total.

    [HarmonyTranspiler, HarmonyPatch("UpdateBeforeSimulation")]
    private static IEnumerable<CodeInstruction> BeforeTranspiler(
        IEnumerable<CodeInstruction> il,
        MethodBase original
    ) => Redirect(il, original, Entity(nameof(MyEntity.UpdateBeforeSimulation)), 1);

    [HarmonyTranspiler, HarmonyPatch("UpdateBeforeSimulation10")]
    private static IEnumerable<CodeInstruction> Before10Transpiler(
        IEnumerable<CodeInstruction> il,
        MethodBase original
    ) => Redirect(il, original, Entity(nameof(MyEntity.UpdateBeforeSimulation10)), 2);

    [HarmonyTranspiler, HarmonyPatch("UpdateBeforeSimulation100")]
    private static IEnumerable<CodeInstruction> Before100Transpiler(
        IEnumerable<CodeInstruction> il,
        MethodBase original
    ) => Redirect(il, original, Entity(nameof(MyEntity.UpdateBeforeSimulation100)), 2);

    [HarmonyTranspiler, HarmonyPatch("UpdateAfterSimulation")]
    private static IEnumerable<CodeInstruction> AfterTranspiler(
        IEnumerable<CodeInstruction> il,
        MethodBase original
    ) => Redirect(il, original, Entity(nameof(MyEntity.UpdateAfterSimulation)), 2);

    [HarmonyTranspiler, HarmonyPatch("UpdateAfterSimulation10")]
    private static IEnumerable<CodeInstruction> After10Transpiler(
        IEnumerable<CodeInstruction> il,
        MethodBase original
    ) => Redirect(il, original, Entity(nameof(MyEntity.UpdateAfterSimulation10)), 2);

    [HarmonyTranspiler, HarmonyPatch("UpdateAfterSimulation100")]
    private static IEnumerable<CodeInstruction> After100Transpiler(
        IEnumerable<CodeInstruction> il,
        MethodBase original
    ) => Redirect(il, original, Entity(nameof(MyEntity.UpdateAfterSimulation100)), 2);

    [HarmonyTranspiler, HarmonyPatch(nameof(MyParallelEntityUpdateOrchestrator.DispatchSimulate))]
    private static IEnumerable<CodeInstruction> SimulateTranspiler(
        IEnumerable<CodeInstruction> il,
        MethodBase original
    ) => Redirect(il, original, Entity(nameof(MyEntity.Simulate)), 1);

    [HarmonyTranspiler, HarmonyPatch("ParallelUpdateHandlerBeforeSimulation")]
    private static IEnumerable<CodeInstruction> ParallelBeforeTranspiler(
        IEnumerable<CodeInstruction> il,
        MethodBase original
    ) =>
        Redirect(
            il,
            original,
            Parallel(nameof(IMyParallelUpdateable.UpdateBeforeSimulationParallel)),
            1
        );

    [HarmonyTranspiler, HarmonyPatch("ParallelUpdateHandlerAfterSimulation")]
    private static IEnumerable<CodeInstruction> ParallelAfterTranspiler(
        IEnumerable<CodeInstruction> il,
        MethodBase original
    ) =>
        Redirect(
            il,
            original,
            Parallel(nameof(IMyParallelUpdateable.UpdateAfterSimulationParallel)),
            1
        );

    // The config read, hung off the two dispatch entry points so the knob is live-switchable.
    [
        HarmonyPrefix,
        HarmonyPatch(nameof(MyParallelEntityUpdateOrchestrator.DispatchBeforeSimulation))
    ]
    private static void RefreshBefore() => RefreshEnabled();
}

/// <summary>
/// SE-3467. A grid runs its parallel updates from queues of callbacks and marks the queue as in progress
/// meanwhile. A callback that threw left <see cref="MyCubeGrid"/>.Dispatch before the mark was cleared, and the
/// grid's next update stopped the node with "An update queue is already being dispatched for this entity", so the
/// catch in <see cref="MyEntitySimCostPatch"/> did not help for grids. Here each parallel callback is caught on its
/// own: the grid's other callbacks run, Dispatch removes the ones that run once and clears the mark. Callbacks on
/// the game thread still throw, as in vanilla.
/// </summary>
[HarmonyPatch(typeof(MyCubeGrid), "Dispatch")]
internal static class MyCubeGridDispatchPatch
{
    [HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> Transpiler(
        IEnumerable<CodeInstruction> instructions
    )
    {
        MethodInfo invoke =
            AccessTools.DeclaredMethod(typeof(MyCubeGrid), "Invoke")
            ?? throw new CodeInstructionNotFound("MyCubeGrid.Invoke not found");
        List<CodeInstruction> il = instructions.ToList();
        List<int> sites = il.FindAllIndex(ci => ci.Calls(invoke));
        if (sites.Count != 1)
            throw new CodeInstructionNotFound(
                $"MyCubeGrid.Dispatch: expected 1 call to Invoke, found {sites.Count}"
            );
        il[sites[0]].opcode = OpCodes.Call;
        il[sites[0]].operand = AccessTools.Method(typeof(MyCubeGridDispatchPatch), nameof(Invoke));
        return il;
    }

    private static void Invoke(
        MyCubeGrid grid,
        in MyCubeGrid.Update update,
        MyCubeGrid.UpdateQueue queue
    )
    {
        if (!update.Parallel)
        {
            update.Callback();
            return;
        }
        try
        {
            update.Callback();
        }
        catch (Exception exception)
        {
            MyEntitySimCostPatch.Fault(grid, queue.ToString(), exception);
        }
    }
}

/// <summary>
/// SE-2483. The other half of the per-entity time: game logic components that the game updates from
/// <see cref="MyGameLogic"/>'s own lists, not through their entity. A programmable block's script runs there
/// (MyIngameScriptComponent), as do mod game logic components. On the 2026-12-07 bench a PB spinning 0.3 ms a
/// run at 60 runs a second added under 1 ms/s to its grid without this. MyGameLogic calls each with entityUpdate
/// false (the orchestrator path passes true, and MyEntitySimCostPatch times that one already), through these
/// seven explicit interface methods of MyGameLogicComponent. A composite component implements them anew and
/// forwards to its children, so a child is timed once. Charged like the orchestrator's calls, to the top of the
/// hierarchy.
/// </summary>
[HarmonyPatch]
internal static class MyGameLogicSimCostPatch
{
    private static readonly string[] Updates =
    {
        "UpdateOnceBeforeFrame",
        "UpdateBeforeSimulation",
        "UpdateBeforeSimulation10",
        "UpdateBeforeSimulation100",
        "UpdateAfterSimulation",
        "UpdateAfterSimulation10",
        "UpdateAfterSimulation100",
    };

    private static IEnumerable<MethodBase> TargetMethods()
    {
        InterfaceMapping map = typeof(VRage.Game.Components.MyGameLogicComponent).GetInterfaceMap(
            typeof(VRage.Game.Entity.EntityComponents.Interfaces.IMyGameLogicComponent)
        );
        foreach (string name in Updates)
        {
            int at = Array.FindIndex(
                map.InterfaceMethods,
                x => x.Name == name && x.GetParameters().Length == 1
            );
            if (at < 0)
                throw new CodeInstructionNotFound($"IMyGameLogicComponent.{name}(bool) not found");
            yield return map.TargetMethods[at];
        }
    }

    private static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();

    private static void Postfix(
        VRage.Game.Components.MyGameLogicComponent __instance,
        bool entityUpdate,
        long __state
    )
    {
        if (!entityUpdate && MyEntitySimCostPatch.Enabled && __instance.Entity is MyEntity entity)
            MyEntitySimCostPatch.Charge(entity, __state);
    }
}
