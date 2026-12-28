using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using HarmonyLib;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.Replication;
using VRage;
using VRage.Game;
using VRage.Network;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>SE-3259: what the plugin's scrub, once a minute on the game thread, costs with many objects loaded.</summary>
internal static class ScrubTimingRoutes
{
    public static void Register()
    {
        // POST /scrub-load?grids=5&first=0&blocks=500&row=0&gap=100&z=60000&name=scrub -> {grids}: static cubes of cargo containers in one row
        TestRoutes.Add(
            "POST",
            "/scrub-load",
            context =>
            {
                int grids = int.Parse(TestRoutes.Query(context, "grids", "5"));
                int first = int.Parse(TestRoutes.Query(context, "first", "0"));
                int blocks = int.Parse(TestRoutes.Query(context, "blocks", "500"));
                int row = int.Parse(TestRoutes.Query(context, "row", "0"));
                double gap = double.Parse(
                    TestRoutes.Query(context, "gap", "100"),
                    CultureInfo.InvariantCulture
                );
                double z = double.Parse(
                    TestRoutes.Query(context, "z", "60000"),
                    CultureInfo.InvariantCulture
                );
                string name = TestRoutes.Query(context, "name", "scrub");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        Load(grids, blocks, new Vector3D(first * gap, row * gap, z), gap, name)
                    )
                );
            }
        );
        // POST /scrub-close?name= -> {grids}: closes the grids of that name
        TestRoutes.Add(
            "POST",
            "/scrub-close",
            context =>
            {
                string name = TestRoutes.Query(context, "name");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Close(name)));
            }
        );
        // GET /scrub-timing?runs=20[&part=neighbors] -> {objects, looked, filled, closed, scrubMs, neighborsMs}: the plugin's scrub, RUNS times,
        // or only the part that clears neighbor lists.
        // Before it, looked: objects the plugin remembers for the scrub, filled: grids with others in their neighbor
        // lists, closed: closed objects in those
        TestRoutes.Add(
            "GET",
            "/scrub-timing",
            context =>
            {
                int runs = int.Parse(TestRoutes.Query(context, "runs", "20"));
                bool part = TestRoutes.Query(context, "part", "") == "neighbors";
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Time(runs, part)));
            }
        );
    }

    private static object Load(int grids, int blocks, Vector3D at, double gap, string name)
    {
        Sandbox.Game.World.MySession.Static.Settings.TrashRemovalEnabled = false;
        int side = (int)Math.Ceiling(Math.Pow(blocks, 1 / 3.0));
        for (int number = 0; number < grids; number++)
        {
            var builder = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeGrid>();
            builder.GridSizeEnum = MyCubeSize.Large;
            builder.IsStatic = true;
            builder.CreatePhysics = true;
            builder.PersistentFlags =
                MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.CastShadows;
            builder.PositionAndOrientation = new MyPositionAndOrientation(
                at + new Vector3D(number * gap, 0, 0),
                Vector3D.Forward,
                Vector3D.Up
            );
            builder.DisplayName = name;
            for (int i = 0; i < blocks; i++)
            {
                var block =
                    MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CargoContainer>(
                        "LargeBlockSmallContainer"
                    );
                block.Min = new SerializableVector3I(i % side, i / side % side, i / side / side);
                builder.CubeBlocks.Add(block);
            }
            _ =
                MyEntities.CreateFromObjectBuilderAndAdd(builder, fadeIn: false)
                ?? throw new InvalidOperationException("Could not spawn the grid");
        }
        return new { grids };
    }

    private static object Close(string name)
    {
        MyCubeGrid[] grids = MyEntities
            .GetEntities()
            .OfType<MyCubeGrid>()
            .Where(grid => grid.DisplayName == name && !grid.MarkedForClose)
            .ToArray();
        foreach (MyCubeGrid grid in grids)
            grid.Close();
        return new { grids = grids.Length };
    }

    private static readonly AccessTools.FieldRef<
        MyEntityReplicableBase<MyCubeGrid>,
        HashSet<IMyReplicable>
    > Neighbors = AccessTools.FieldRefAccess<
        MyEntityReplicableBase<MyCubeGrid>,
        HashSet<IMyReplicable>
    >("m_physicalDependencies");

    private static List<MyExternalReplicable> All()
    {
        var all = new List<MyExternalReplicable>();
        MyExternalReplicable.m_objectExternalReplicables.GetValues(all);
        return all;
    }

    private static object Time(int runs, bool part)
    {
        List<MyExternalReplicable> all = All();
        HashSet<IMyReplicable>[] lists = all.OfType<MyCubeGridReplicable>()
            .Select(g => Neighbors(g))
            .Where(set => set?.Count > 1)
            .ToArray();
        var looked =
            AccessTools
                .TypeByName("ClusterPlugin.ClosedGridLinks") // not in every version
                ?.GetField("m_looked", AccessTools.all)
                ?.GetValue(null) as HashSet<MyExternalReplicable>;
        return new
        {
            objects = all.Count,
            looked = looked?.Count,
            filled = lists.Length,
            closed = lists.Sum(set => set.Count(n => n is MyExternalReplicable { IsValid: false })),
            // The whole scrub first: only its first run meets what closed since the last one.
            scrubMs = part ? null : Run("ClusterPlugin.GroupPoolScrubber:Scrub", runs),
            neighborsMs = Run("ClusterPlugin.ClosedGridLinks:ScrubNeighbors", runs),
        };
    }

    /// <summary>Each run's time, in order; null when this version of the plugin hasn't got the method.</summary>
    private static double[] Run(string name, int runs)
    {
        if (AccessTools.Method(name) is not { } method)
            return null;
        var times = new double[runs];
        for (int i = 0; i < runs; i++)
        {
            long begin = Stopwatch.GetTimestamp();
            method.Invoke(null, null);
            times[i] = Math.Round(
                (Stopwatch.GetTimestamp() - begin) * 1000.0 / Stopwatch.Frequency,
                3
            );
        }
        return times;
    }
}
