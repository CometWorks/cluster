using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using ClusterPlugin;
using HarmonyLib;
using VRage.Game.Components;
using VRage.Game.Entity;
using VRage.Game.Entity.EntityComponents.Interfaces;

// SE-2483: a functional block registers for updates itself, so MyEntitySimCostPatch used to charge a grid's
// programmable blocks, turrets and AI blocks to the block entities, which no partition report reads. It now charges
// the top of the hierarchy. This runs the production wrapper (UpdateBeforeSimulation) on a real MyEntity that is a
// hierarchy child of another, checks where the ticks land, and times the wrapper on a child against one on a top-level
// entity: the difference is what the parent walk costs per update.

string dedicated64 = typeof(SimCostChargeChecks)
    .Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
    .First(a => a.Key == "Dedicated64Dir")
    .Value;
AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
{
    string path = Path.Combine(dedicated64, new AssemblyName(e.Name).Name + ".dll");
    return File.Exists(path) ? Assembly.LoadFrom(path) : null;
};
return SimCostChargeChecks.Run();

static class SimCostChargeChecks
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Run()
    {
        var update =
            (Action<MyEntity>)
                typeof(MyEntitySeams)
                    .Assembly.GetType("ClusterPlugin.MyEntitySimCostPatch", true)
                    .GetMethod("UpdateBeforeSimulation", BindingFlags.Public | BindingFlags.Static)
                    .CreateDelegate(typeof(Action<MyEntity>));
        MyEntity grid = new MyEntity(true) { EntityId = 1 };
        MyEntity block = new MyEntity(true) { EntityId = 2 };
        MyEntity subpart = new MyEntity(true) { EntityId = 3 };
        block.Hierarchy.Parent = grid.Hierarchy;
        subpart.Hierarchy.Parent = block.Hierarchy;

        update(block);
        update(subpart);
        bool charged =
            grid.SimCostTicks > 0 && block.SimCostTicks == 0 && subpart.SimCostTicks == 0;
        Console.WriteLine(
            $"{(charged ? "PASS" : "FAIL")}: a block's and a subpart's updates are charged to the grid "
                + $"(grid {grid.SimCostTicks}, block {block.SimCostTicks}, subpart {subpart.SimCostTicks} ticks)"
        );

        MyEntity alone = new MyEntity(true) { EntityId = 4 };
        const int Calls = 5_000_000;
        double top = 0,
            child = 0,
            nested = 0;
        for (int round = 0; round < 5; round++) // the best of five, after a warm-up round
        {
            double t = Time(update, alone, Calls),
                c = Time(update, block, Calls),
                n = Time(update, subpart, Calls);
            if (round == 0)
                continue;
            top = top == 0 ? t : Math.Min(top, t);
            child = child == 0 ? c : Math.Min(child, c);
            nested = nested == 0 ? n : Math.Min(nested, n);
        }
        Console.WriteLine(
            $"TIME wrapper per update: top-level {top:F1} ns, block (1 parent) {child:F1} ns, subpart (2 parents) {nested:F1} ns; "
                + $"the parent walk adds {child - top:F1} / {nested - top:F1} ns"
        );
        // 2. A game logic component that MyGameLogic updates (entityUpdate false), as a PB's script component: its
        // time goes to the grid too, through MyGameLogicSimCostPatch; the entity path (true) is left to the wrapper.
        new Harmony("SE-2483.test")
            .CreateClassProcessor(
                typeof(MyEntitySeams).Assembly.GetType(
                    "ClusterPlugin.MyGameLogicSimCostPatch",
                    true
                )
            )
            .Patch();
        MyEntity pbGrid = new MyEntity(true) { EntityId = 5 };
        MyEntity pb = new MyEntity(true) { EntityId = 6 };
        pb.Hierarchy.Parent = pbGrid.Hierarchy;
        var script = new SpinLogic();
        pb.GameLogic = script;
        var logic = (IMyGameLogicComponent)script;
        logic.UpdateAfterSimulation(true);
        long viaEntity = pbGrid.SimCostTicks;
        for (int i = 0; i < 10; i++)
            logic.UpdateAfterSimulation(false);
        double chargedMs = pbGrid.SimCostTicks * 1000.0 / Stopwatch.Frequency;
        bool logicCharged =
            viaEntity == 0 && chargedMs >= 10 * SpinLogic.Ms && pb.SimCostTicks == 0;
        Console.WriteLine(
            $"{(logicCharged ? "PASS" : "FAIL")}: 10 MyGameLogic updates of a component spinning {SpinLogic.Ms} ms each "
                + $"charge {chargedMs:F2} ms to the grid (the entity-path call charged {viaEntity} ticks)"
        );
        double logicNs = 0;
        var idle = new IdleLogic();
        new MyEntity(true) { EntityId = 7 }.GameLogic = idle;
        var idleLogic = (IMyGameLogicComponent)idle;
        for (int round = 0; round < 5; round++)
        {
            long started = Stopwatch.GetTimestamp();
            for (int i = 0; i < Calls; i++)
                idleLogic.UpdateAfterSimulation(false);
            double ns = (Stopwatch.GetTimestamp() - started) * 1e9 / Stopwatch.Frequency / Calls;
            if (round != 0)
                logicNs = logicNs == 0 ? ns : Math.Min(logicNs, ns);
        }
        Console.WriteLine($"TIME a timed game logic update (empty body): {logicNs:F1} ns");

        bool ok = charged && logicCharged;
        Console.WriteLine(ok ? "PASS" : "FAIL");
        return ok ? 0 : 1;
    }

    sealed class IdleLogic : MyGameLogicComponent { }

    sealed class SpinLogic : MyGameLogicComponent
    {
        public const double Ms = 0.2;

        public override void UpdateAfterSimulation()
        {
            long until = Stopwatch.GetTimestamp() + (long)(Ms * Stopwatch.Frequency / 1000);
            while (Stopwatch.GetTimestamp() < until) { }
        }
    }

    static double Time(Action<MyEntity> update, MyEntity entity, int calls)
    {
        long started = Stopwatch.GetTimestamp();
        for (int i = 0; i < calls; i++)
            update(entity);
        return (Stopwatch.GetTimestamp() - started) * 1e9 / Stopwatch.Frequency / calls;
    }
}
