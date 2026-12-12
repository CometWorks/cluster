using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using HarmonyLib;
using Sandbox;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Engine.Voxels;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.GameSystems;
using Sandbox.Game.Weapons;
using Sandbox.Game.World;
using VRage;
using VRage.Game;
using VRage.ModAPI;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRage.Voxels;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>Trace drill dispatch, the worker write, notification and completion independently.
/// Only the test sphere or drill can be held or vetoed. No player receives a synthetic cut or ore.</summary>
internal static class VoxelHookRoutes
{
    private static readonly Queue<object> Events = new();
    private static readonly Stopwatch Clock = new();
    private static bool installed;
    private static volatile bool on;
    private static Action held;
    private static volatile object probe;
    private static string mode;

    [ThreadStatic]
    private static object cutting;

    public static void Register()
    {
        const string path = "/test-voxel-hooks";
        void Route(string method, string suffix, Func<HttpListenerContext, object> handler) =>
            TestRoutes.Add(
                method,
                path + suffix,
                context =>
                    TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => handler(context)))
            );
        Route("GET", "", _ => Snapshot());
        Route(
            "POST",
            "",
            context =>
            {
                if (probe != null && held == null)
                    throw new InvalidOperationException("Drill callback pending");
                on = false;
                held = null;
                if (probe is MyShipDrill drill)
                    drill.CubeGrid.Close();
                probe = null;
                if (TestRoutes.Query(context, "on") == "1")
                {
                    Install();
                    lock (Events)
                    {
                        Events.Clear();
                        Clock.Restart();
                        on = true;
                    }
                }
                return Snapshot();
            }
        );
        Route("POST", "-cut", Cut);
        Route(
            "POST",
            "-release",
            _ =>
            {
                var resume = held ?? throw new InvalidOperationException("No held cut");
                held = null;
                mode = "run";
                resume();
                return Snapshot();
            }
        );
        Route("POST", "-silent", _ => SilentWrite());
        Route("POST", "-sample", Sample);
    }

    private static object Snapshot()
    {
        lock (Events)
            return new
            {
                on,
                held = held != null,
                busy = probe != null,
                events = Events.ToArray(),
            };
    }

    private static void Trace(
        string phase,
        uint storage,
        Vector3I? min = null,
        Vector3I? max = null,
        double amount = 0
    )
    {
        if (!on)
            return;
        static int[] Coord(Vector3I? v) => v is { } p ? new[] { p.X, p.Y, p.Z } : null;
        lock (Events)
        {
            if (Events.Count == 256)
                Events.Dequeue();
            Events.Enqueue(
                new
                {
                    phase,
                    storage,
                    thread = Environment.CurrentManagedThreadId,
                    game = Thread.CurrentThread == MySandboxGame.Static.UpdateThread,
                    us = Clock.Elapsed.TotalMicroseconds,
                    min = Coord(min),
                    max = Coord(max),
                    amount,
                }
            );
        }
    }

    private static object Cut(HttpListenerContext context)
    {
        if (!on || probe != null)
            throw new InvalidOperationException("Arm the probe and wait for the previous callback");
        var map =
            MySession.Static.VoxelMaps.TryGetVoxelMapByName(TestRoutes.Query(context, "storage"))
            ?? throw new ArgumentException("Unknown storage");
        if (MySession.Static.Players.GetOnlinePlayerCount() != 0)
            throw new InvalidOperationException("Run the cut without players");
        int Axis(string key) =>
            int.Parse(TestRoutes.Query(context, key), CultureInfo.InvariantCulture);
        var center = new Vector3I(Axis("x"), Axis("y"), Axis("z"));
        ClusterPlugin.ClusterControlServer.RequireInsideStorage(map, center - 5, center + 5);
        var position = Vector3D.Transform(
            (Vector3D)(center - map.StorageMin) - map.SizeInMetresHalf,
            map.PositionComp.WorldMatrixRef
        );
        mode = TestRoutes.Query(context, "mode", "run");
        if (mode is not ("run" or "hold" or "veto"))
            throw new ArgumentException("Expected run, hold or veto");
        bool ship = TestRoutes.Query(context, "tool", "hand") == "ship";
        probe = ship ? MakeDrill(position) : new MyShapeSphere(position, 2f);
        void Dispatch()
        {
            try
            {
                if (map.MarkedForClose || map.Storage == null)
                    throw new InvalidOperationException("Storage unloaded");
                if (probe is MyShipDrill drill)
                {
                    drill.TryDrillVoxel(
                        map,
                        position,
                        collectOre: true,
                        applyDamagedMaterial: false
                    );
                    return;
                }
                map.CutOutShapeWithPropertiesAsync(
                    (_, _, materials) =>
                    {
                        Trace(
                            "result",
                            map.Storage?.StorageId ?? 0,
                            amount: materials.Values.Sum()
                        );
                        probe = null;
                    },
                    (MyShapeSphere)probe
                );
            }
            catch
            {
                if (probe is MyShipDrill drill)
                    drill.CubeGrid.Close();
                probe = null;
                throw;
            }
        }
        Dispatch();
        if (mode == "hold" && probe != null)
            held = Dispatch;
        return Snapshot();
    }

    // A disabled one-block grid makes exactly one server request. Place the drill head
    // at the requested sample, independent of the block's local pivot and tool offset.
    private static MyShipDrill MakeDrill(Vector3D position)
    {
        var builder = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeGrid>();
        builder.GridSizeEnum = MyCubeSize.Large;
        builder.IsStatic = true;
        builder.CreatePhysics = true;
        builder.PersistentFlags = MyPersistentEntityFlags2.InScene;
        builder.PositionAndOrientation = new MyPositionAndOrientation(
            position,
            Vector3D.Forward,
            Vector3D.Up
        );
        builder.DisplayName = "voxel-hook-probe";
        var block = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_Drill>(
            "LargeBlockDrill"
        );
        block.Enabled = false;
        block.UseConveyorSystem = false;
        builder.CubeBlocks.Add(block);
        var grid = (MyCubeGrid)MyEntities.CreateFromObjectBuilderAndAdd(builder, fadeIn: false);
        try
        {
            var drill = grid.GetFatBlocks<MyShipDrill>().Single();
            var head = drill.GetDrillingSphere().Center;
            grid.PositionComp.SetPosition(
                position - Vector3D.TransformNormal(head, grid.WorldMatrix)
            );
            return drill;
        }
        catch
        {
            grid.Close();
            throw;
        }
    }

    private static void Install()
    {
        if (installed)
            return;
        var harmony = new Harmony("ClusterTestPlugin.VoxelHooks");
        static HarmonyMethod Patch(string name) => new(typeof(VoxelHookRoutes), name);
        harmony.Patch(
            AccessTools.Method(typeof(MyVoxelBase), "CutOutShapeWithPropertiesAsync"),
            prefix: Patch(nameof(DispatchPrefix))
        );
        harmony.Patch(
            AccessTools.Method(typeof(MyVoxelGenerator), "CutOutShapeWithProperties"),
            prefix: Patch(nameof(Begin)),
            finalizer: Patch(nameof(End))
        );
        // WriteRange itself can be inlined. Hook the operator instantiation it calls.
        harmony.Patch(
            AccessTools
                .Method(typeof(MyStorageBase), "ExecuteOperationFast")
                .MakeGenericMethod(typeof(MyStorageDataWriteOperator)),
            prefix: Patch(nameof(Write)),
            postfix: Patch(nameof(Written))
        );
        harmony.Patch(
            AccessTools.Method(typeof(MyStorageBase), "OnRangeChanged"),
            prefix: Patch(nameof(Notify))
        );
        harmony.Patch(
            AccessTools.Method(typeof(MyShipMiningSystem), "RequestCutOut"),
            prefix: Patch(nameof(RequestShip))
        );
        harmony.Patch(
            AccessTools.Method(typeof(MyShipMiningSystem.ClusterCutOut), "DoWork"),
            prefix: Patch(nameof(BeginShip)),
            finalizer: Patch(nameof(End))
        );
        harmony.Patch(
            AccessTools.Method(typeof(MyShipMiningSystem.ClusterCutOut), "Finish"),
            prefix: Patch(nameof(FinishShip)),
            postfix: Patch(nameof(Inventory))
        );
        installed = true;
    }

    private static bool DispatchPrefix(MyVoxelBase __instance, MyShape shape)
    {
        return Dispatch(shape, __instance);
    }

    private static bool RequestShip(MyShipDrill drill, MyVoxelBase voxel) => Dispatch(drill, voxel);

    private static bool Dispatch(object tool, MyVoxelBase map)
    {
        bool hold = on && tool != null && tool == probe && mode == "hold";
        Trace(hold ? "held" : "dispatch", map.Storage?.StorageId ?? 0);
        return !hold;
    }

    private static MyShipDrill Drill(MyShipMiningSystem.ClusterCutOut job) =>
        on && !job.IsClient && job.m_cutOuts.Length > 0 ? job.m_cutOuts[0].Drill : null;

    private static void BeginShip(MyShipMiningSystem.ClusterCutOut __instance, out object __state)
    {
        __state = cutting;
        cutting = Drill(__instance);
        Trace("worker", __instance.m_storage.StorageId);
    }

    // Finish returns the job's arrays to a pool. Keep only the test drill across the call.
    private static void FinishShip(
        MyShipMiningSystem.ClusterCutOut __instance,
        out MyShipDrill __state
    )
    {
        __state = Drill(__instance);
        if (__state != null && __state == probe)
            Trace(
                "shipYield",
                __instance.m_storage.StorageId,
                amount: __instance.m_cutOuts[0].CutOutMaterials.Sum()
            );
    }

    private static void Inventory(MyShipDrill __state)
    {
        if (__state == null || __state != probe)
            return;
        Trace(
            "result",
            0,
            amount: __state.GetInventory().GetItems().Sum(item => (double)item.Amount)
        );
        __state.CubeGrid.Close();
        probe = null;
    }

    private static void Begin(MyVoxelBase voxelMap, MyShape shape, out object __state)
    {
        __state = cutting;
        cutting = shape;
        Trace("worker", voxelMap?.Storage?.StorageId ?? 0);
    }

    private static void End(object __state) => cutting = __state;

    private static bool Write(
        MyStorageBase __instance,
        Vector3I voxelRangeMin,
        Vector3I voxelRangeMax
    )
    {
        bool veto = on && cutting != null && cutting == probe && mode == "veto";
        Trace(veto ? "veto" : "write", __instance.StorageId, voxelRangeMin, voxelRangeMax);
        return !veto;
    }

    private static void Written(MyStorageBase __instance, bool __runOriginal)
    {
        if (__runOriginal)
            Trace("written", __instance.StorageId);
    }

    private static void Notify(
        MyStorageBase __instance,
        Vector3I voxelRangeMin,
        Vector3I voxelRangeMax
    ) => Trace("notify", __instance.StorageId, voxelRangeMin, voxelRangeMax);

    // A mod can change a sample without requesting a range notification.
    private static object Sample(HttpListenerContext context)
    {
        if (!on || MySession.Static.Players.GetOnlinePlayerCount() != 0)
            throw new InvalidOperationException("Run the probe without players");
        var map =
            MySession.Static.VoxelMaps.TryGetVoxelMapByName(TestRoutes.Query(context, "storage"))
            ?? throw new ArgumentException("Missing test map");
        Vector3I min = ClusterPlugin.ClusterControlServer.QueryVector(context);
        ClusterPlugin.ClusterControlServer.RequireInsideStorage(map, min, min);
        Vector3I max = min;
        VRage.ModAPI.IMyStorage storage = (VRage.ModAPI.IMyStorage)map.Storage;
        Fill op = new(0);
        storage.ExecuteOperationFast(
            ref op,
            MyStorageDataTypeFlags.Content,
            ref min,
            ref max,
            false
        );
        return new { storage = map.Storage.StorageId };
    }

    private readonly struct Fill(byte value) : IVoxelOperator
    {
        public VoxelOperatorFlags Flags => VoxelOperatorFlags.WriteAll;

        public void Op(ref Vector3I position, MyStorageDataTypeEnum dataType, ref byte content) =>
            content = value;
    }

    private static object SilentWrite()
    {
        if (!on)
            throw new InvalidOperationException("Arm the probe first");
        var tree = new MyOctreeStorage(null, new Vector3I(64));
        try
        {
            VRage.ModAPI.IMyStorage storage = tree;
            int notifications = 0;
            ((VRage.Game.Voxels.IMyStorage)tree).RangeChanged += (_, _, _) => notifications++;
            var min = new Vector3I(32);
            var max = min;
            var data = new MyStorageData(MyStorageDataTypeFlags.Content);
            data.Resize(min, max);
            byte Read()
            {
                storage.ReadRange(data, MyStorageDataTypeFlags.Content, 0, min, max);
                return data.Content(0);
            }
            byte before = Read();
            Fill op = new(255);
            storage.ExecuteOperationFast(
                ref op,
                MyStorageDataTypeFlags.Content,
                ref min,
                ref max,
                false
            );
            return new
            {
                storage = tree.StorageId,
                before,
                after = Read(),
                notifications,
            };
        }
        finally
        {
            tree.Close();
        }
    }
}
