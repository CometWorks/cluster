using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using ClusterPlugin;
using HarmonyLib;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.EntityComponents;
using Sandbox.Game.Multiplayer;
using Sandbox.ModAPI;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.ObjectBuilders.ComponentSystem;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRage.Scripting;
using VRage.Serialization;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>
/// SE-855 test seam: programmable blocks that really run scripts on a node, for testing the Performance plugin's
/// parallel PB phase on a cluster (scenarios_pb_worker.py). A station is a line of armor with a battery on each end,
/// an antenna, an LCD, lights and the PBs, so that razing the middle of the line splits it in two working grids.
/// SE-2383 (pb_offline_scenario.py) spawns PBs disabled or with an argument and custom data, reads them back with their
/// UpdateFrequency, and takes the same station as XML (/pb-test-builder) for a stock server's world.
/// </summary>
internal static class PbTestHarness
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>SE-2383: Enabled, Argument (the terminal's run argument) and CustomData default to on and empty.</summary>
    private sealed record PbSpec(
        string Name,
        string Program,
        string Storage,
        bool? Enabled = null,
        string Argument = null,
        string CustomData = null
    );

    private sealed record StationSpec(
        string Name,
        long Owner,
        double Lateral,
        int Length,
        PbSpec[] Pbs
    );

    private static readonly FieldInfo Instance = Field("m_instance");
    private static readonly FieldInfo Termination = Field("m_terminationReason");
    private static readonly FieldInfo ProgramData = Field("m_programData");
    private static readonly FieldInfo ScriptComponent = Field("m_scriptComponent");
    private static readonly MethodInfo Recompile = typeof(MyProgrammableBlock).GetMethod(
        "Recompile",
        BindingFlags.NonPublic | BindingFlags.Instance
    );

    private static FieldInfo Field(string name) =>
        typeof(MyProgrammableBlock).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);

    public static void Register()
    {
        TestRoutes.Add(
            "POST",
            "/pb-test-spawn",
            context =>
            {
                StationSpec spec =
                    JsonSerializer.Deserialize<StationSpec>(TestRoutes.Body(context), JsonOptions)
                    ?? throw new ArgumentException("Missing spawn body");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Spawn(spec)));
            }
        );
        TestRoutes.Add(
            "POST",
            "/pb-test-builder",
            context =>
            {
                StationSpec spec =
                    JsonSerializer.Deserialize<StationSpec>(TestRoutes.Body(context), JsonOptions)
                    ?? throw new ArgumentException("Missing spawn body");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        new { xml = Serialize(Build(spec, Vector3D.Zero)) }
                    )
                );
            }
        );
        TestRoutes.Add(
            "GET",
            "/pb-test-state",
            context =>
            {
                bool all = TestRoutes.Query(context, "all", "false") == "true";
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => State(all)));
            }
        );
        TestRoutes.Add(
            "GET",
            "/pb-test-scheduler",
            context => TestRoutes.Json(context, 200, TestRoutes.OnGameThread(Scheduler))
        );
        TestRoutes.Add(
            "POST",
            "/pb-test-program",
            context =>
            {
                long block = TestRoutes.Long(context, "block");
                string program = JsonSerializer.Deserialize<string>(TestRoutes.Body(context));
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => SetProgram(block, program))
                );
            }
        );
        // SE-3480: every compile of a script takes this much longer on this node, from now on
        TestRoutes.Add(
            "POST",
            "/pb-test-slow-compile",
            context =>
            {
                int ms = (int)TestRoutes.Long(context, "ms");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => SlowCompile(ms)));
            }
        );
        TestRoutes.Add(
            "POST",
            "/pb-test-weld",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                string program = JsonSerializer.Deserialize<string>(TestRoutes.Body(context));
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Weld(grid, program)));
            }
        );
        TestRoutes.Add(
            "POST",
            "/pb-test-raze",
            context =>
            {
                long block = TestRoutes.Long(context, "block");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Raze(block)));
            }
        );
        TestRoutes.Add(
            "POST",
            "/pb-test-op",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                string op = TestRoutes.Query(context, "op");
                long other = long.Parse(context.Request.QueryString["other"] ?? "0");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => Operate(grid, op, other))
                );
            }
        );
    }

    /// <summary>A terminal block's custom data, where vanilla keeps it: its mod storage under the terminal's key.</summary>
    private static MyObjectBuilder_ComponentContainer CustomData(string text)
    {
        var storage =
            MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_ModStorageComponent>();
        storage.Storage = new SerializableDictionary<Guid, string>
        {
            [new Guid("74DE02B3-27F9-4960-B1C4-27351F2B06D1")] = text,
        };
        var container = new MyObjectBuilder_ComponentContainer();
        container.Components.Add(
            new MyObjectBuilder_ComponentContainer.ComponentData
            {
                TypeId = "MyModStorageComponentBase",
                Component = storage,
            }
        );
        return container;
    }

    private static T Block<T>(string subtype, int x, int y, long owner, string name = null)
        where T : MyObjectBuilder_CubeBlock, new()
    {
        T block = MyObjectBuilderSerializerKeen.CreateNewObject<T>(subtype);
        block.Min = new SerializableVector3I(x, y, 0);
        block.Owner = owner;
        block.BuiltBy = owner;
        block.ShareMode = MyOwnershipShareModeEnum.Faction;
        if (block is MyObjectBuilder_TerminalBlock terminal && name != null)
            terminal.CustomName = name;
        return block;
    }

    private static object Spawn(StationSpec spec)
    {
        // As IgcTestHarness: 20 km above the players, a lateral offset apart; an isolated position is a partition
        ClusterPlayerPosition anyPlayer =
            PositionRegistryService.Players.FirstOrDefault(player => player.ClientId != 0)
            ?? throw new InvalidOperationException(
                "No cluster player position to anchor the station"
            );
        Vector3D reference = new(anyPlayer.X, anyPlayer.Y, anyPlayer.Z);
        MyPlanet planet = MyGamePruningStructure.GetClosestPlanet(reference);
        Vector3D up =
            planet == null
                ? Vector3D.Up
                : Vector3D.Normalize(reference - planet.PositionComp.GetPosition());
        Vector3D position =
            reference + up * 20000.0 + Vector3D.CalculatePerpendicularVector(up) * spec.Lateral;
        MyObjectBuilder_CubeGrid builder = Build(spec, position);
        MyEntity spawned =
            MyEntities.CreateFromObjectBuilderAndAdd(builder, fadeIn: false)
            ?? throw new InvalidOperationException("Could not spawn the station");
        return new
        {
            grid = spawned.EntityId,
            length = builder.CubeBlocks.Count(b => b.Min.Y == 0),
        };
    }

    /// <summary>SE-2383: the station as a sector object, for a stock server's world (the reference save/reload).</summary>
    private static string Serialize(MyObjectBuilder_CubeGrid builder)
    {
        builder.EntityId = MyEntityIdentifier.AllocateId();
        using var stream = new System.IO.MemoryStream();
        MyObjectBuilderSerializerKeen.SerializeXML(stream, builder);
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static MyObjectBuilder_CubeGrid Build(StationSpec spec, Vector3D position)
    {
        var builder = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeGrid>();
        builder.GridSizeEnum = MyCubeSize.Large;
        builder.IsStatic = true;
        builder.CreatePhysics = true;
        builder.PersistentFlags =
            MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.CastShadows;
        builder.PositionAndOrientation = new MyPositionAndOrientation(
            position,
            Vector3D.Forward,
            Vector3D.Up
        );
        builder.DisplayName = spec.Name;

        int length = Math.Max(spec.Length, spec.Pbs.Length * 2 + 8);
        for (int x = 0; x < length; x++)
            builder.CubeBlocks.Add(
                Block<MyObjectBuilder_CubeBlock>("LargeBlockArmorBlock", x, 0, spec.Owner)
            );

        foreach (int x in new[] { 0, length - 1 })
        {
            var battery = Block<MyObjectBuilder_BatteryBlock>(
                "LargeBlockBatteryBlock",
                x,
                1,
                spec.Owner,
                $"pbw-battery-{x}"
            );
            battery.CurrentStoredPower = 3f;
            battery.Enabled = true;
            builder.CubeBlocks.Add(battery);
        }

        var antenna = Block<MyObjectBuilder_RadioAntenna>(
            "LargeBlockRadioAntenna",
            1,
            1,
            spec.Owner,
            spec.Name + "-antenna"
        );
        antenna.Enabled = true;
        antenna.BroadcastRadius = 50000f;
        antenna.EnableBroadcasting = true;
        builder.CubeBlocks.Add(antenna);

        for (int x = 0; x < length; x += 3)
        {
            var light = Block<MyObjectBuilder_InteriorLight>(
                "SmallLight",
                x,
                -1,
                spec.Owner,
                $"pbw-light-{x}"
            );
            light.Enabled = true;
            builder.CubeBlocks.Add(light);
        }

        int at = 2;
        foreach (PbSpec pb in spec.Pbs)
        {
            at += 1;
            var block = Block<MyObjectBuilder_MyProgrammableBlock>(
                "LargeProgrammableBlock",
                at,
                1,
                spec.Owner,
                pb.Name
            );
            block.Enabled = pb.Enabled ?? true;
            block.Program = pb.Program;
            block.Storage = pb.Storage ?? "";
            block.DefaultRunArgument = pb.Argument;
            if (pb.CustomData != null)
                block.ComponentContainer = CustomData(pb.CustomData);
            builder.CubeBlocks.Add(block);
        }

        var panel = Block<MyObjectBuilder_TextPanel>(
            "LargeTextPanel",
            length - 2,
            1,
            spec.Owner,
            "pbw-lcd"
        );
        panel.Enabled = true;
        builder.CubeBlocks.Add(panel);

        return builder;
    }

    /// <param name="all">Also the programmable blocks this harness did not spawn.</param>
    private static object State(bool all) =>
        new
        {
            pbs = MyEntities
                .GetEntities()
                .OfType<MyCubeGrid>()
                .SelectMany(grid => grid.GetFatBlocks<MyProgrammableBlock>())
                .Where(pb => all || pb.CustomName.ToString().StartsWith("pbw-"))
                .Select(pb => new
                {
                    id = pb.EntityId,
                    grid = pb.CubeGrid.EntityId,
                    gridName = pb.CubeGrid.DisplayName,
                    name = pb.CustomName.ToString(),
                    working = pb.IsWorking,
                    instance = Instance.GetValue(pb) != null,
                    termination = Termination.GetValue(pb)?.ToString(),
                    customData = pb.CustomData,
                    info = pb.DetailedInfo?.ToString(),
                    storage = ((IMyProgrammableBlock)pb).StorageData,
                    enabled = pb.Enabled,
                    argument = pb.TerminalRunArgument,
                    frequency = (
                        ScriptComponent.GetValue(pb) as MyIngameScriptComponent
                    )?.UpdateFrequency.ToString(),
                })
                .ToArray(),
            grids = MyEntities
                .GetEntities()
                .OfType<MyCubeGrid>()
                .Where(grid =>
                    grid.GetFatBlocks<MyBatteryBlock>()
                        .Any(b => b.CustomName.ToString().StartsWith("pbw-"))
                )
                .Select(grid => new { id = grid.EntityId, blocks = grid.BlocksCount })
                .ToArray(),
            simRatio = Sync.ServerSimulationRatio,
        };

    private static object Scheduler()
    {
        Type type = AppDomain
            .CurrentDomain.GetAssemblies()
            .Select(assembly => assembly.GetType("Shared.Patches.ScriptScheduler"))
            .FirstOrDefault(found => found != null);
        if (type == null)
            return new { found = false };
        const BindingFlags flags =
            BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;
        object Read(string name) =>
            type.GetField(name, flags)?.GetValue(null)
            ?? type.GetProperty(name, flags)?.GetValue(null);
        Type runner = type.Assembly.GetType("Shared.Patches.ScriptRunner");
        return new
        {
            found = true,
            perThread = runner?.GetField("CounterPerThread", flags)?.GetValue(null),
            enabled = Read("Enabled"),
            parallel = Read("Parallel"),
            threads = Read("Threads"),
            frames = Read("frames"),
            dueRuns = Read("dueRuns"),
            ranRuns = Read("ranRuns"),
            parallelRuns = Read("parallelRuns"),
            overloadFrames = Read("overloadFrames"),
            failedWrites = Read("failedWrites"),
        };
    }

    private static object SetProgram(long block, string program)
    {
        if (
            !MyEntities.TryGetEntityById(block, out MyEntity entity)
            || entity is not MyProgrammableBlock pb
        )
            throw new KeyNotFoundException("No programmable block " + block);
        ProgramData.SetValue(pb, program);
        Recompile.Invoke(pb, new object[] { true });
        return new { block };
    }

    private static bool compilePatched;
    private static volatile int slowCompileMs;

    private static object SlowCompile(int ms)
    {
        if (!compilePatched)
        {
            new Harmony("ClusterTestPlugin.SlowCompile").Patch(
                AccessTools.Method(
                    MyVRage.Platform.Scripting.GetType(),
                    nameof(IVRageScripting.CompileAsync)
                ),
                postfix: new HarmonyMethod(typeof(PbTestHarness), nameof(AfterCompile))
            );
            compilePatched = true;
        }
        slowCompileMs = ms;
        return new { ms };
    }

    private static void AfterCompile(MyApiTarget target, ref Task<Assembly> __result)
    {
        int ms = slowCompileMs;
        if (ms > 0 && target == MyApiTarget.Ingame)
            __result = Later(__result, ms);
    }

    private static async Task<Assembly> Later(Task<Assembly> compile, int ms)
    {
        await Task.Delay(ms).ConfigureAwait(false);
        return await compile.ConfigureAwait(false);
    }

    /// <summary>A programmable block on top of the ship's first one, built as a welder builds it from a projection: it
    /// has its program from the start and gets its owner right after, before its first update.</summary>
    private static object Weld(long gridId, string program)
    {
        if (
            !MyEntities.TryGetEntityById(gridId, out MyEntity entity)
            || entity is not MyCubeGrid grid
        )
            throw new KeyNotFoundException("No grid " + gridId);
        MyProgrammableBlock first = grid.GetFatBlocks<MyProgrammableBlock>().First();
        var builder = Block<MyObjectBuilder_MyProgrammableBlock>(
            "LargeProgrammableBlock",
            first.Position.X,
            first.Position.Y + 1,
            0,
            "welded"
        );
        builder.Min = first.Position + Vector3I.Up;
        builder.BuiltBy = first.OwnerId;
        builder.Enabled = true;
        builder.Program = program;
        if (
            ((VRage.Game.ModAPI.IMyCubeGrid)grid).AddBlock(builder, false)?.FatBlock
            is not MyProgrammableBlock pb
        )
            throw new InvalidOperationException("The block was not built");
        pb.ChangeOwner(first.OwnerId, MyOwnershipShareModeEnum.Faction);
        return new { block = pb.EntityId };
    }

    private static object Raze(long block)
    {
        if (
            !MyEntities.TryGetEntityById(block, out MyEntity entity)
            || entity is not MyProgrammableBlock pb
        )
            throw new KeyNotFoundException("No programmable block " + block);
        pb.CubeGrid.RazeBlock(pb.Position);
        return new { block };
    }

    private static object Operate(long gridId, string op, long other)
    {
        if (
            !MyEntities.TryGetEntityById(gridId, out MyEntity entity)
            || entity is not MyCubeGrid grid
        )
            throw new KeyNotFoundException("No grid " + gridId);
        switch (op)
        {
            case "split":
                // The middle of the armor line
                int max = grid.GetBlocks().Where(b => b.Position.Y == 0).Max(b => b.Position.X);
                grid.RazeBlock(new Vector3I(max / 2, 0, 0));
                return new { op, at = max / 2 };
            case "merge":
                if (
                    !MyEntities.TryGetEntityById(other, out MyEntity otherEntity)
                    || otherEntity is not MyCubeGrid otherGrid
                )
                    throw new KeyNotFoundException("No grid " + other);
                // Back where it was split off: both grids keep the station's coordinates
                MyCubeGrid merged = grid.MergeGrid_MergeBlock(
                    otherGrid,
                    Vector3I.Zero,
                    checkMergeOrder: false
                );
                return new { op, grid = merged?.EntityId ?? 0 };
            case "close":
                grid.Close();
                return new { op };
            case "owner":
                foreach (MyProgrammableBlock pb in grid.GetFatBlocks<MyProgrammableBlock>())
                    pb.ChangeOwner(other, MyOwnershipShareModeEnum.Faction);
                return new { op };
            case "enable":
                // SE-2391: turn the PBs a quota took off back on, as their player would
                foreach (MyProgrammableBlock pb in grid.GetFatBlocks<MyProgrammableBlock>())
                    pb.Enabled = true;
                return new { op };
            default:
                throw new ArgumentException("Unknown op " + op);
        }
    }
}
