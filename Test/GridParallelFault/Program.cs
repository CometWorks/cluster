using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using ClusterPlugin;
using HarmonyLib;
using Sandbox.Game.Entities;

// SE-3467: a grid's parallel update threw, MyEntitySimCostPatch caught it, and the grid's next update on the game thread
// stopped the node with "An update queue is already being dispatched for this entity". This runs the production wrappers
// on a MyCubeGrid's real update queues: the exception must leave the grid usable and its other callbacks must run.
// "old" as the argument leaves out MyCubeGridDispatchPatch, which has to fail.

string dedicated64 = typeof(GridParallelFaultChecks)
    .Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
    .First(a => a.Key == "Dedicated64Dir")
    .Value;
AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
{
    string path = Path.Combine(dedicated64, new AssemblyName(e.Name).Name + ".dll");
    return File.Exists(path) ? Assembly.LoadFrom(path) : null;
};
return GridParallelFaultChecks.Run(args.Length > 0 && args[0] == "old");

static class GridParallelFaultChecks
{
    static bool s_ok = true;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Run(bool old)
    {
        Assembly plugin = typeof(MyEntitySeams).Assembly;
        if (!old)
            new Harmony("SE-3467.test")
                .CreateClassProcessor(plugin.GetType("ClusterPlugin.MyCubeGridDispatchPatch", true))
                .Patch();
        Type wrappers = plugin.GetType("ClusterPlugin.MyEntitySimCostPatch", true);
        var parallel =
            (Action<IMyParallelUpdateable>)
                wrappers
                    .GetMethod("UpdateBeforeSimulationParallel")
                    .CreateDelegate(typeof(Action<IMyParallelUpdateable>));
        PropertyInfo faults = wrappers.GetProperty(
            "ParallelUpdateFaults",
            BindingFlags.NonPublic | BindingFlags.Static
        );

        MyCubeGrid grid = Grid();
        var ran = new List<string>();
        Action thrower = () =>
        {
            ran.Add("throws");
            throw new ArgumentException("An item with the same key has already been added.");
        };
        grid.Schedule(MyCubeGrid.UpdateQueue.OnceBeforeSimulation, () => ran.Add("once1"), 1, true);
        grid.Schedule(MyCubeGrid.UpdateQueue.OnceBeforeSimulation, thrower, 2, true);
        grid.Schedule(MyCubeGrid.UpdateQueue.OnceBeforeSimulation, () => ran.Add("once2"), 3, true);
        grid.Schedule(MyCubeGrid.UpdateQueue.BeforeSimulation, () => ran.Add("each"), 1, true);
        grid.Schedule(MyCubeGrid.UpdateQueue.BeforeSimulation, () => ran.Add("serial"), 1, false);

        for (int frame = 1; frame <= 2; frame++)
        {
            ran.Clear();
            try
            {
                parallel(grid);
                grid.UpdateBeforeSimulation();
            }
            catch (Exception exception)
            {
                ran.Add(exception.GetType().Name + ": " + exception.Message);
            }
            string expected = frame == 1 ? "once1, throws, once2, each, serial" : "each, serial";
            Check("frame " + frame + " ran: " + string.Join(", ", ran), ran, expected);
        }
        Check("the exception was counted once", new[] { faults.GetValue(null).ToString() }, "1");

        // On the game thread an exception still gets out.
        ran.Clear();
        MyCubeGrid serial = Grid();
        serial.Schedule(MyCubeGrid.UpdateQueue.BeforeSimulation, thrower, 1, false);
        try
        {
            serial.UpdateBeforeSimulation();
        }
        catch (ArgumentException)
        {
            ran.Add("out");
        }
        Check("a game thread callback still throws: " + string.Join(", ", ran), ran, "throws, out");

        Console.WriteLine(s_ok ? "PASS" : "FAIL");
        return s_ok ? 0 : 1;
    }

    /// <summary>A grid with its update queues and nothing else; the constructor needs a running game.</summary>
    static MyCubeGrid Grid()
    {
        var grid = (MyCubeGrid)RuntimeHelpers.GetUninitializedObject(typeof(MyCubeGrid));
        FieldInfo queues = AccessTools.Field(typeof(MyCubeGrid), "m_updateQueues");
        queues.SetValue(grid, Array.CreateInstance(queues.FieldType.GetElementType(), 4));
        return grid;
    }

    static void Check(string what, IEnumerable<string> got, string expected)
    {
        bool ok = string.Join(", ", got) == expected;
        s_ok &= ok;
        Console.WriteLine(
            (ok ? "PASS: " : "FAIL: ") + what + (ok ? "" : " (expected " + expected + ")")
        );
    }
}
