using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using ClusterPlugin;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.EntityComponents;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using SpaceEngineers.Game.EntityComponents.Blocks;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>
/// SE-3050: a ship that flies itself, by a programmable block that drives thrust and gyro overrides or by the AI blocks,
/// and a track of where it was, for flights that change nodes on the way (flight_handover_scenario.py). A large grid
/// with a thruster on every side, two gyros, two batteries and a connector out in front.
/// </summary>
internal static class FlightTestRoutes
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const int SampleFrames = 3;
    private const int MaxSamples = 20_000;

    /// <summary>Kind: script, timers, patrol, circle, recorder. Rotor adds a second grid, which a node always builds again.
    /// Display is the program of a second programmable block, none when empty. Owner is an identity, 0 for an NPC.</summary>
    private sealed record ShipSpec(
        string Kind,
        double[] At,
        double[][] Route,
        string Program = "",
        string Display = "",
        float Speed = 20,
        bool Rotor = false,
        bool Drill = false,
        long Owner = 0,
        bool Cockpit = false
    );

    private sealed record StationSpec(double[] At, bool SafeZone);

    private sealed record Sample(
        long Ms,
        double X,
        double Y,
        double Z,
        double Speed,
        string Aim,
        int Blocks,
        string Controls
    );

    private static readonly Dictionary<long, List<Sample>> Tracks = new();
    private static int frame;

    public static void Register()
    {
        TestRoutes.Add(
            "POST",
            "/flight-test-spawn",
            context =>
            {
                ShipSpec spec = JsonSerializer.Deserialize<ShipSpec>(
                    TestRoutes.Body(context),
                    JsonOptions
                );
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Spawn(spec)));
            }
        );
        TestRoutes.Add(
            "POST",
            "/flight-test-start",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                string argument = JsonSerializer.Deserialize<string>(TestRoutes.Body(context));
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Start(grid, argument)));
            }
        );
        // A static station whose connector waits at the position, facing +z: where a ship docks.
        TestRoutes.Add(
            "POST",
            "/flight-test-station",
            context =>
            {
                StationSpec spec = JsonSerializer.Deserialize<StationSpec>(
                    TestRoutes.Body(context),
                    JsonOptions
                );
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Station(spec)));
            }
        );
        // POST /flight-test-watch?grid=: this node samples the grid while it simulates it.
        TestRoutes.Add(
            "POST",
            "/flight-test-watch",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        Tracks[grid] = new List<Sample>();
                        return new { watched = grid };
                    })
                );
            }
        );
        TestRoutes.Add(
            "GET",
            "/flight-test-track",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                int from = int.Parse(TestRoutes.Query(context, "from", "0"));
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Track(grid, from)));
            }
        );
    }

    public static void Update()
    {
        if (Tracks.Count == 0 || ++frame % SampleFrames != 0)
            return;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach ((long id, List<Sample> samples) in Tracks)
        {
            if (
                samples.Count >= MaxSamples
                || MyEntities.GetEntityById(id) is not MyCubeGrid { MarkedForClose: false } grid
                || GhostGrids.IsGhost(grid)
                || grid.Physics == null
            )
                continue;
            Vector3D at = grid.PositionComp.GetPosition();
            samples.Add(
                new Sample(
                    now,
                    at.X,
                    at.Y,
                    at.Z,
                    grid.Physics.LinearVelocity.Length(),
                    Aim(grid),
                    grid.BlocksCount,
                    Controls(grid)
                )
            );
        }
    }

    /// <summary>What the ship flies to: the script's own word in its custom data, or the AI's waypoint.</summary>
    private static string Aim(MyCubeGrid grid)
    {
        foreach (MyTerminalBlock block in grid.GetFatBlocks<MyTerminalBlock>())
            if (block.Components.TryGet(out MyAutopilotComponent pilot) && pilot.AutoPilotEnabled)
                return pilot.CurrentWaypoint?.IsPathfindingVertex == true
                    ? "detour"
                    : pilot.CurrentWaypointName;
        MyProgrammableBlock pb = grid.GetFatBlocks<MyProgrammableBlock>().FirstOrDefault();
        return pb == null ? null : ((IMyTerminalBlock)pb).CustomData;
    }

    /// <summary>"thrust overrides/gyro overrides/dampeners".</summary>
    private static string Controls(MyCubeGrid grid) =>
        grid.GetFatBlocks<MyThrust>().Count(block => block.ThrustOverride > 0)
        + "/"
        + grid.GetFatBlocks<MyGyro>().Count(block => block.GyroOverride)
        + "/"
        + (grid.DampenersEnabled ? "on" : "off");

    private static object Track(long id, int from) =>
        Tracks.TryGetValue(id, out List<Sample> samples)
            ? new
            {
                count = samples.Count,
                samples = samples
                    .Skip(from)
                    .Select(s =>
                        new object[] { s.Ms, s.X, s.Y, s.Z, s.Speed, s.Aim, s.Blocks, s.Controls }
                    )
                    .ToArray(),
                connected = (MyEntities.GetEntityById(id) as MyCubeGrid)
                    ?.GetFatBlocks<MyShipConnector>()
                    .Any(block => block.Connected),
                info = (MyEntities.GetEntityById(id) as MyCubeGrid)
                    ?.GetFatBlocks<MyProgrammableBlock>()
                    .Select(block => block.DetailedInfo.ToString())
                    .FirstOrDefault(),
            }
            : throw new ArgumentException("Grid " + id + " is not watched here");

    private static long owner;

    private static long Owner() =>
        owner != 0
            ? owner
            : owner = MySession.Static.Players.CreateNewNpcIdentity("flight-test").IdentityId;

    private static T Block<T>(
        string subtype,
        int x,
        int y,
        int z,
        Base6Directions.Direction forward = Base6Directions.Direction.Forward,
        Base6Directions.Direction up = Base6Directions.Direction.Up,
        string name = null
    )
        where T : MyObjectBuilder_CubeBlock, new()
    {
        T block = MyObjectBuilderSerializerKeen.CreateNewObject<T>(subtype);
        block.Min = new SerializableVector3I(x, y, z);
        block.BlockOrientation = new SerializableBlockOrientation(forward, up);
        block.Owner = Owner();
        block.BuiltBy = Owner();
        block.ShareMode = MyOwnershipShareModeEnum.All;
        if (block is MyObjectBuilder_TerminalBlock terminal && name != null)
            terminal.CustomName = name;
        if (block is MyObjectBuilder_FunctionalBlock functional)
            functional.Enabled = true;
        return block;
    }

    private static MyObjectBuilder_CubeGrid Grid(double[] at, bool isStatic, string name)
    {
        var grid = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeGrid>();
        grid.GridSizeEnum = MyCubeSize.Large;
        grid.IsStatic = isStatic;
        grid.CreatePhysics = true;
        grid.PersistentFlags =
            MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.CastShadows;
        grid.PositionAndOrientation = new MyPositionAndOrientation(
            new Vector3D(at[0], at[1], at[2]),
            Vector3.Forward,
            Vector3.Up
        );
        grid.DisplayName = name;
        grid.DampenersEnabled = true;
        return grid;
    }

    private static MyCubeGrid Add(MyObjectBuilder_CubeGrid builder) =>
        MyEntities.CreateFromObjectBuilderAndAdd(builder, fadeIn: false) as MyCubeGrid
        ?? throw new InvalidOperationException("Could not spawn " + builder.DisplayName);

    private static object Spawn(ShipSpec spec)
    {
        if (spec.Owner != 0)
            owner = spec.Owner;
        MyObjectBuilder_CubeGrid ship = Grid(spec.At, false, "flight-test-" + spec.Kind);
        List<MyObjectBuilder_CubeBlock> blocks = ship.CubeBlocks;
        void Armor(int x, int y, int z) =>
            blocks.Add(Block<MyObjectBuilder_CubeBlock>("LargeBlockArmorBlock", x, y, z));
        for (int i = -2; i <= 2; i++)
        {
            Armor(i, 0, 0);
            if (i != 0)
                Armor(0, 0, i);
        }
        Armor(0, 1, 0);
        Armor(0, -1, 0);
        // Each flame points away from the ship. A thruster is two cubes long.
        void Thruster(int x, int y, int z, Base6Directions.Direction flame) =>
            blocks.Add(
                Block<MyObjectBuilder_Thrust>(
                    "LargeBlockSmallThrust",
                    x,
                    y,
                    z,
                    flame,
                    Base6Directions.GetPerpendicular(flame)
                )
            );
        Thruster(3, 0, 0, Base6Directions.Direction.Right);
        Thruster(-4, 0, 0, Base6Directions.Direction.Left);
        Thruster(0, 2, 0, Base6Directions.Direction.Up);
        Thruster(0, -3, 0, Base6Directions.Direction.Down);
        Thruster(0, 0, 3, Base6Directions.Direction.Backward);
        Thruster(0, 0, -4, Base6Directions.Direction.Forward);
        foreach (int x in new[] { -1, 1 })
        {
            var battery = Block<MyObjectBuilder_BatteryBlock>("LargeBlockBatteryBlock", x, 1, 0);
            battery.CurrentStoredPower = 3f;
            blocks.Add(battery);
            blocks.Add(Block<MyObjectBuilder_Gyro>("LargeBlockGyro", x, -1, 0));
        }
        for (int z = -1; z >= -5; z--)
            Armor(1, 0, z);
        blocks.Add(
            spec.Drill
                ? Block<MyObjectBuilder_Drill>("LargeBlockDrill", 1, 0, -8)
                : Block<MyObjectBuilder_ShipConnector>("Connector", 1, 0, -6, name: "dock")
        );
        if (spec.Drill)
            ((MyObjectBuilder_FunctionalBlock)blocks[^1]).Enabled = false;
        blocks.Add(
            Block<MyObjectBuilder_RemoteControl>("LargeBlockRemoteControl", -2, 1, 0, name: "rc")
        );
        if (spec.Cockpit)
            blocks.Add(Block<MyObjectBuilder_Cockpit>("LargeBlockCockpit", 0, 1, 1));
        if (spec.Kind is "script" or "timers")
        {
            var pb = Block<MyObjectBuilder_MyProgrammableBlock>("LargeProgrammableBlock", 2, 1, 0);
            pb.Program = spec.Program;
            blocks.Add(pb);
            if (spec.Kind == "timers")
                AddTimers(blocks, pb);
            if (spec.Display != "")
            {
                pb = Block<MyObjectBuilder_MyProgrammableBlock>("LargeProgrammableBlock", 2, 0, -1);
                pb.Program = spec.Display;
                blocks.Add(pb);
            }
        }
        else
        {
            blocks.Add(Block<MyObjectBuilder_FlightMovementBlock>("LargeFlightMovement", 2, -1, 0));
            blocks.Add(
                spec.Kind == "recorder"
                    ? Block<MyObjectBuilder_PathRecorderBlock>("LargePathRecorderBlock", -2, -1, 0)
                    : Block<MyObjectBuilder_BasicMissionBlock>("LargeBasicMission", -2, -1, 0)
            );
        }
        if (spec.Rotor)
            blocks.Add(Block<MyObjectBuilder_MotorAdvancedStator>("LargeAdvancedStator", 0, 1, 2));
        MyCubeGrid grid = Add(ship);
        if (spec.Rotor)
            typeof(MyMechanicalConnectionBlockBase)
                .GetMethod(
                    "CreateTopPartAndAttach",
                    System.Reflection.BindingFlags.Instance
                        | System.Reflection.BindingFlags.NonPublic
                )
                .Invoke(
                    grid.GetFatBlocks<MyMechanicalConnectionBlockBase>().First(),
                    new object[]
                    {
                        Owner(),
                        MyMechanicalConnectionBlockBase.MyTopBlockSize.Normal,
                        true,
                    }
                );
        if (spec.Kind is not ("script" or "timers"))
            Route(grid, spec);
        return new
        {
            grid = grid.EntityId,
            blocks = grid.BlocksCount,
            seat = grid.GetFatBlocks<MyCockpit>().FirstOrDefault()?.EntityId ?? 0,
        };
    }

    /// <summary>"once" counts down 25 s, "loop" 3 s and starts itself again, "tick" triggers itself in every frame. Each
    /// runs the script with its name.</summary>
    private static void AddTimers(
        List<MyObjectBuilder_CubeBlock> blocks,
        MyObjectBuilder_MyProgrammableBlock pb
    )
    {
        pb.EntityId = MyEntityIdentifier.AllocateId();
        int z = -1;
        foreach (
            (string name, int seconds, string again) in new[]
            {
                ("once", 25, null),
                ("loop", 3, "Start"),
                ("tick", 1, "TriggerNow"),
            }
        )
        {
            var timer = Block<MyObjectBuilder_TimerBlock>("TimerBlockLarge", 2, 0, z--, name: name);
            timer.EntityId = MyEntityIdentifier.AllocateId();
            timer.Delay = seconds * 1000;
            timer.Silent = true;
            timer.Toolbar =
                MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_Toolbar>();
            timer.Toolbar.ToolbarType = MyToolbarType.ButtonPanel;
            void Item(long block, string action, string argument = null)
            {
                var item =
                    MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_ToolbarItemTerminalBlock>();
                item.BlockEntityId = block;
                item._Action = action;
                if (argument != null)
                    item.Parameters.Add(
                        new MyObjectBuilder_ToolbarItemActionParameter
                        {
                            TypeCode = TypeCode.String,
                            Value = argument,
                        }
                    );
                timer.Toolbar.Slots.Add(
                    new MyObjectBuilder_Toolbar.Slot
                    {
                        Index = timer.Toolbar.Slots.Count,
                        Data = item,
                    }
                );
            }
            Item(pb.EntityId, "Run", name);
            if (again != null)
                Item(timer.EntityId, again);
            blocks.Add(timer);
        }
    }

    private static void Route(MyCubeGrid grid, ShipSpec spec)
    {
        Vector3D[] route = spec.Route.Select(p => new Vector3D(p[0], p[1], p[2])).ToArray();
        var flight = grid.GetFatBlocks<SpaceEngineers.Game.Entities.Blocks.MyFlightMovementBlock>()
            .Single();
        flight.SpeedLimit = spec.Speed;
        flight.Components.Get<MyAutopilotComponent>().m_useCollisionAvoidance.Value = true;
        if (spec.Kind == "recorder")
        {
            var block = grid.GetFatBlocks<SpaceEngineers.Game.Entities.Blocks.MyPathRecorderBlock>()
                .Single();
            var recorder = block.Components.Get<MyPathRecorderComponent>();
            foreach (Vector3D point in route)
                recorder.AddWaypoint(MatrixD.CreateTranslation(point));
            recorder.m_repeatPath.Value = true;
            return;
        }
        var mission = grid.GetFatBlocks<SpaceEngineers.Game.Entities.Blocks.MyBasicMissionBlock>()
            .Single();
        var basic = mission.Components.Get<MyBasicMissionAutopilot>();
        mission.SelectedMissionId = basic.UniqueSelectionId;
        basic.SetMode(
            spec.Kind == "circle"
                ? Sandbox.ModAPI.Ingame.FlightMode.Circle
                : Sandbox.ModAPI.Ingame.FlightMode.Patrol
        );
        Sandbox.Engine.Multiplayer.MyMultiplayer.RaiseEvent(
            basic,
            x => x.AddWaypoints,
            route,
            route.Select((_, i) => "wp" + (i + 1)).ToArray()
        );
    }

    /// <summary>Runs the script with the argument, or switches the AI blocks on.</summary>
    private static object Start(long id, string argument)
    {
        var grid =
            MyEntities.GetEntityById(id) as MyCubeGrid
            ?? throw new ArgumentException("No grid " + id);
        MyProgrammableBlock pb = grid.GetFatBlocks<MyProgrammableBlock>().FirstOrDefault();
        if (pb != null)
            return new { ran = ((Sandbox.ModAPI.Ingame.IMyProgrammableBlock)pb).TryRun(argument) };
        foreach (
            MyFunctionalBlock block in grid.GetFatBlocks<MyFunctionalBlock>()
                .OrderBy(block => block is not IMyFlightMovementBlock)
        )
            if (
                block.Components.TryGet(out IMyAiBlockComponent found)
                && found is MyAiBlockComponent ai
            )
            {
                ai.IsActivated = true;
                block.Components.Get<MyPathRecorderComponent>()?.Play();
            }
        return new { ran = true };
    }

    private static object Station(StationSpec spec)
    {
        // The connector is the grid's origin; the station stretches away from the ship that comes along -z.
        MyObjectBuilder_CubeGrid station = Grid(spec.At, true, "flight-test-station");
        station.CubeBlocks.Add(
            Block<MyObjectBuilder_ShipConnector>(
                "Connector",
                0,
                0,
                0,
                Base6Directions.Direction.Backward,
                name: "station-dock"
            )
        );
        for (int z = -1; z >= -12; z--)
            station.CubeBlocks.Add(
                Block<MyObjectBuilder_CubeBlock>("LargeBlockArmorBlock", 0, 0, z)
            );
        var battery = Block<MyObjectBuilder_BatteryBlock>("LargeBlockBatteryBlock", 0, 1, -10);
        battery.CurrentStoredPower = 3f;
        station.CubeBlocks.Add(battery);
        if (spec.SafeZone)
            station.CubeBlocks.Add(
                Block<ObjectBuilders.SafeZone.MyObjectBuilder_SafeZoneBlock>(
                    "SafeZoneBlock",
                    0,
                    -2,
                    -12
                )
            );
        MyCubeGrid grid = Add(station);
        return new
        {
            grid = grid.EntityId,
            safezone = grid.GetFatBlocks<SpaceEngineers.Game.Entities.Blocks.SafeZone.MySafeZoneBlock>()
                .FirstOrDefault()
                ?.EntityId
                ?? 0,
        };
    }
}
