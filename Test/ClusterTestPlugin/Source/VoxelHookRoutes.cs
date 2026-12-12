using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using HarmonyLib;
using Sandbox;
using Sandbox.Engine.Voxels;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using VRage.ModAPI;
using VRage.Voxels;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>Trace drill dispatch, the worker write, notification and completion independently.
/// Only the test sphere can be held or vetoed. No player receives a synthetic cut or ore.</summary>
internal static class VoxelHookRoutes
{
    private static readonly Queue<object> Events = new();
    private static readonly Stopwatch Clock = new();
    private static bool installed;
    private static volatile bool on;
    private static Action held;
    private static volatile MyShapeSphere probe;
    private static string mode;

    [ThreadStatic]
    private static MyShape cutting;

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
        int amount = 0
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
        if (Sandbox.Game.Multiplayer.Sync.Players?.GetOnlinePlayers()?.Count > 0)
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
        probe = new MyShapeSphere(position, 2f);
        void Dispatch()
        {
            try
            {
                if (map.MarkedForClose || map.Storage == null)
                    throw new InvalidOperationException("Storage unloaded");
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
                    probe
                );
            }
            catch
            {
                probe = null;
                throw;
            }
        }
        Dispatch();
        if (mode == "hold" && probe != null)
            held = Dispatch;
        return Snapshot();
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
        installed = true;
    }

    private static bool DispatchPrefix(MyVoxelBase __instance, MyShape shape)
    {
        bool hold = on && shape != null && shape == probe && mode == "hold";
        Trace(hold ? "held" : "dispatch", __instance.Storage?.StorageId ?? 0);
        return !hold;
    }

    private static void Begin(MyVoxelBase voxelMap, MyShape shape, out MyShape __state)
    {
        __state = cutting;
        cutting = shape;
        Trace("worker", voxelMap?.Storage?.StorageId ?? 0);
    }

    private static void End(MyShape __state) => cutting = __state;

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

    // Mods can supply their own operator type and suppress RangeChanged. Keep this
    // unreported edit on a disposable octree, away from the session's terrain.
    private readonly struct Fill : IVoxelOperator
    {
        public VoxelOperatorFlags Flags => VoxelOperatorFlags.WriteAll;

        public void Op(ref Vector3I position, MyStorageDataTypeEnum dataType, ref byte content) =>
            content = 255;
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
            Fill op = new();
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
