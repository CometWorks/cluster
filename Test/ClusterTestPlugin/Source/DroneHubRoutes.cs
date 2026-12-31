using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.EntityComponents;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using SpaceEngineers.Game.Entities.Blocks;
using VRage.Game;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>SE-3363 (drone_hub_scenario.py): a static base with docked drones that each project themselves and welders
/// around them, whose parts can be switched off one by one to see what each costs.</summary>
internal static class DroneHubRoutes
{
    private const int Pitch = 10;

    private const string Script =
        @"int n; List<IMyTerminalBlock> all = new List<IMyTerminalBlock>();
public Program() { Runtime.UpdateFrequency = UpdateFrequency.Update10; }
public void Main(string argument, UpdateType updateSource) { n++; GridTerminalSystem.GetBlocks(all);
double sum = 0; foreach (var block in all) sum += block.GetPosition().Length(); Echo(n + "" "" + sum); }";

    public static void Register()
    {
        // POST /drone-hub-spawn?x=&y=&z=&drones=&missing=&welders= -> {grid, grids, blocks}; missing: blocks each drone
        // lacks of its own blueprint; welders: per drone, 0 to 4.
        TestRoutes.Add(
            "POST",
            "/drone-hub-spawn",
            context =>
            {
                Vector3D at = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                int drones = (int)TestRoutes.Double(context, "drones");
                int missing = (int)TestRoutes.Double(context, "missing");
                int welders = (int)TestRoutes.Double(context, "welders");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => Spawn(at, drones, missing, welders))
                );
            }
        );
        // POST /drone-hub-switch?grid=&what=projectors|welders|scripts&on=0|1 -> {switched}
        TestRoutes.Add(
            "POST",
            "/drone-hub-switch",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                string what = context.Request.QueryString["what"];
                bool on = TestRoutes.Double(context, "on") != 0;
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        MyFunctionalBlock[] blocks = Near(id)
                            .SelectMany(grid => grid.GetFatBlocks())
                            .OfType<MyFunctionalBlock>()
                            .Where(block =>
                                what switch
                                {
                                    "projectors" => block is MyProjectorBase,
                                    "welders" => block is MyShipWelder,
                                    "scripts" => block is MyProgrammableBlock,
                                    _ => throw new ArgumentException("what=" + what),
                                }
                            )
                            .ToArray();
                        foreach (MyFunctionalBlock block in blocks)
                            block.Enabled = on;
                        return new { switched = blocks.Length };
                    })
                );
            }
        );
        // POST /drone-hub-dock?grid= -> {docked}
        TestRoutes.Add(
            "POST",
            "/drone-hub-dock",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var hub = (MyCubeGrid)MyEntities.GetEntityById(id);
                        MyShipConnector[] all = hub.GetFatBlocks<MyShipConnector>().ToArray();
                        foreach (MyShipConnector one in all)
                            if (!one.Connected)
                                one.TryConnect();
                        return new { docked = all.Count(one => one.Connected) };
                    })
                );
            }
        );
        // GET /drone-hub-state?grid= -> what runs, and the load as the server reports it.
        TestRoutes.Add(
            "GET",
            "/drone-hub-state",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => State(id)));
            }
        );
    }

    private static double loadSum;
    private static int loadCount;

    /// <summary>Game thread, each frame: sums the frame load.</summary>
    public static void Update()
    {
        loadSum += Sync.ServerCPULoad;
        loadCount++;
    }

    private static double MeanLoad()
    {
        double mean = loadSum / Math.Max(1, loadCount);
        loadSum = loadCount = 0;
        return Math.Round(mean, 1);
    }

    private static MyCubeGrid[] Near(long id)
    {
        var hub = (MyCubeGrid)MyEntities.GetEntityById(id);
        BoundingBoxD box = hub.PositionComp.WorldAABB.GetInflated(20);
        return MyEntities
            .GetEntities()
            .OfType<MyCubeGrid>()
            .Where(grid => !grid.MarkedForClose && grid.PositionComp.WorldAABB.Intersects(box))
            .ToArray();
    }

    private static object State(long id)
    {
        MyCubeGrid[] grids = Near(id);
        MyFunctionalBlock[] blocks = grids
            .SelectMany(grid => grid.GetFatBlocks())
            .OfType<MyFunctionalBlock>()
            .ToArray();
        return new
        {
            grids = grids.Length,
            blocks = grids.Sum(grid => grid.BlocksCount),
            docked = blocks.OfType<MyShipConnector>().Count(one => one.Connected) / 2,
            projecting = blocks.OfType<MyProjectorBase>().Count(one => one.ProjectedGrid != null),
            remaining = blocks
                .OfType<MyProjectorBase>()
                .Sum(one => ((Sandbox.ModAPI.Ingame.IMyProjector)one).RemainingBlocks),
            buildable = blocks
                .OfType<MyProjectorBase>()
                .Sum(one => ((Sandbox.ModAPI.Ingame.IMyProjector)one).BuildableBlocksCount),
            welders = blocks.OfType<MyShipWelder>().Count(one => one.IsWorking),
            scripts = blocks.OfType<MyProgrammableBlock>().Count(one => one.IsWorking),
            // 0 here: the game makes a ship docked to a station a fixed body.
            awake = grids.Count(grid => grid.Physics?.IsActive == true),
            frameLoad = MeanLoad(),
            simSpeed = Sync.ServerSimulationRatio,
            cpuLoad = Sync.ServerCPULoadSmooth,
            threadLoad = Sync.ServerThreadLoadSmooth,
        };
    }

    private static object Spawn(Vector3D at, int drones, int missing, int welders)
    {
        long owner = MySession
            .Static.Players.GetAllIdentities()
            .Select(identity => identity.IdentityId)
            .Order()
            .First();
        var hub = new RichTestHarness.GridBuilder("drone-hub", at, owner) { IsStatic = true };
        hub.Builder.IsUnsupportedStation = true;
        int side = (int)Math.Ceiling(Math.Sqrt(drones));
        for (int x = 0; x < side * Pitch; x++)
        for (int z = 0; z < side * Pitch; z++)
            hub.Armor(x, 0, z);
        hub.Add<MyObjectBuilder_Reactor>("LargeBlockLargeGenerator", 0, 1, 0);
        for (int x = 4; x < side * Pitch - 4; x += Pitch / 2)
            hub.Add<MyObjectBuilder_BatteryBlock>(
                "LargeBlockBatteryBlock",
                x,
                1,
                0
            ).CurrentStoredPower = 3;
        List<RichTestHarness.GridBuilder> made = new();
        for (int i = 0; i < drones; i++)
        {
            int x = i % side * Pitch + Pitch / 2,
                z = i / side * Pitch + Pitch / 2;
            hub.Add<MyObjectBuilder_ShipConnector>("Connector", x, 1, z, Facing(Dir.Up)).Enabled =
                true;
            // The welders stand around the drone at its height and face it.
            for (int w = 0; w < welders; w++)
            {
                (int dx, int dz, Dir face) = w switch
                {
                    0 => (2, 0, Dir.Left),
                    1 => (-3, 0, Dir.Right),
                    2 => (0, 2, Dir.Forward),
                    _ => (0, -3, Dir.Backward),
                };
                hub.Armor(x + (dx > 0 ? 3 : dx), 1, z + (dz > 0 ? 3 : dz));
                hub.Add<MyObjectBuilder_ShipWelder>(
                    "LargeShipWelder",
                    x + dx,
                    2,
                    z + dz,
                    Facing(face)
                ).Enabled = true;
            }
            // Large connector's face at 1.5 cells, the small one's 0.25 m below its first cell's center, 0.3 m apart.
            made.Add(Drone(at + new Vector3D(x * 2.5, 1.5 * 2.5 + 0.55, z * 2.5), owner, missing));
        }
        var grid = (MyCubeGrid)hub.Build();
        foreach (RichTestHarness.GridBuilder drone in made)
            drone.Build();
        return new
        {
            grid = grid.EntityId,
            ids = Near(grid.EntityId).Select(one => one.EntityId).ToArray(),
            grids = 1 + made.Count,
            blocks = hub.Builder.CubeBlocks.Count + made.Sum(one => one.Builder.CubeBlocks.Count),
        };
    }

    private enum Dir
    {
        Up,
        Down,
        Left,
        Right,
        Forward,
        Backward,
    }

    private static SerializableBlockOrientation Facing(Dir forward) =>
        new(
            Enum.Parse<Base6Directions.Direction>(forward.ToString()),
            forward is Dir.Up or Dir.Down
                ? Base6Directions.Direction.Forward
                : Base6Directions.Direction.Up
        );

    /// <summary>About 560 blocks with what a drone of the base on live has (SE-2526): 48 small batteries, 38 thrusters, 8
    /// gyros, 7 decoys, 6 timers, a script, a projector with the drone itself. Without weapons.</summary>
    private static RichTestHarness.GridBuilder Drone(Vector3D at, long owner, int missing)
    {
        RichTestHarness.GridBuilder Body(int without)
        {
            var body = new RichTestHarness.GridBuilder("hub-drone", at, owner);
            body.Builder.GridSizeEnum = MyCubeSize.Small;
            // First: a projection stands where its first block is at the projector.
            var projector = body.Add<MyObjectBuilder_Projector>("SmallProjector", 0, 4, 0);
            projector.Enabled = true;
            projector.KeepProjection = true;
            body.Add<MyObjectBuilder_ShipConnector>(
                "ConnectorMedium",
                -1,
                0,
                -1,
                Facing(Dir.Down)
            ).Enabled = true;
            int n = 0;
            for (int y = 2; y < 8; y++)
            for (int x = -5; x < 5; x++)
            for (int z = -5; z < 5; z++)
            {
                if (y == 4 && x == 0 && z == 0)
                    continue;
                if (y == 4 && n < 76)
                {
                    switch (n++)
                    {
                        case < 48:
                            body.Add<MyObjectBuilder_BatteryBlock>(
                                "SmallBlockSmallBatteryBlock",
                                x,
                                y,
                                z
                            ).CurrentStoredPower = 0.05f;
                            break;
                        case < 56:
                            body.Add<MyObjectBuilder_Gyro>("SmallBlockGyro", x, y, z);
                            break;
                        case < 62:
                            body.Add<MyObjectBuilder_TimerBlock>(
                                "TimerBlockSmall",
                                x,
                                y,
                                z
                            ).Toolbar = new MyObjectBuilder_Toolbar(); // A projection's remap needs one.
                            break;
                        case < 69:
                            body.Add<MyObjectBuilder_Decoy>("SmallDecoy", x, y, z);
                            break;
                        case 69:
                            body.Add<MyObjectBuilder_MyProgrammableBlock>(
                                "SmallProgrammableBlock",
                                x,
                                y,
                                z
                            ).Program = Script;
                            break;
                        case 70:
                            body.Add<MyObjectBuilder_RemoteControl>(
                                "SmallBlockRemoteControl",
                                x,
                                y,
                                z
                            );
                            break;
                        default:
                            body.Armor(x, y, z, "SmallBlockArmorBlock");
                            break;
                    }
                    continue;
                }
                // 38 thrusters, two cells long each.
                int pair = (x + 5) * 5 + (z + 5) / 2;
                if (y == 5 && pair < 38)
                {
                    if ((z + 5) % 2 == 0)
                        body.Add<MyObjectBuilder_Thrust>("SmallBlockSmallThrust", x, y, z);
                    continue;
                }
                body.Armor(x, y, z, "SmallBlockArmorBlock");
            }
            List<MyObjectBuilder_CubeBlock> blocks = body.Builder.CubeBlocks;
            blocks.RemoveRange(blocks.Count - without, without);
            return body;
        }
        RichTestHarness.GridBuilder drone = Body(missing);
        ((MyObjectBuilder_Projector)drone.Builder.CubeBlocks[0]).ProjectedGrids = [Body(0).Builder];
        return drone;
    }
}
