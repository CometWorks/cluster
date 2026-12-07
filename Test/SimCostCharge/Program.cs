using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using ClusterPlugin;
using VRage.Game.Entity;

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
        Console.WriteLine(charged ? "PASS" : "FAIL");
        return charged ? 0 : 1;
    }

    static double Time(Action<MyEntity> update, MyEntity entity, int calls)
    {
        long started = Stopwatch.GetTimestamp();
        for (int i = 0; i < calls; i++)
            update(entity);
        return (Stopwatch.GetTimestamp() - started) * 1e9 / Stopwatch.Frequency / calls;
    }
}
