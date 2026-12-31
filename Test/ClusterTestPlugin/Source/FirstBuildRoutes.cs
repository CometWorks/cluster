using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using ClusterPlugin;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.World;
using SpaceEngineers.Game.Entities.Blocks;
using VRage.Game;
using VRage.Game.Components;
using VRage.ObjectBuilders;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>SE-3335 (first_build_scenario.py): a large base with what must survive a load and a handover, and its state.</summary>
internal static class FirstBuildRoutes
{
    private const BindingFlags Any =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly Guid ToolKey = new("75BBB4F5-4FB9-4230-AAAA-BB79C9811618");

    private const string Script =
        @"int n;
public Program() { int.TryParse(Storage, out n); Runtime.UpdateFrequency = UpdateFrequency.Update10; }
public void Main(string argument, UpdateType updateSource) { n++; Storage = n.ToString(); Me.CustomData = Storage; }";

    public static void Register()
    {
        // POST /first-build-spawn?x=&y=&z=&blocks=&pilot=0|1&piston=0|1|2 (2: on the ship) -> {grid, blocks}: the base and a docked ship of a sixth of its size.
        TestRoutes.Add(
            "POST",
            "/first-build-spawn",
            context =>
            {
                Vector3D at = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                int blocks = (int)TestRoutes.Double(context, "blocks");
                bool pilot = TestRoutes.Double(context, "pilot") != 0;
                int piston = (int)TestRoutes.Double(context, "piston");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => Spawn(at, blocks, pilot, piston))
                );
            }
        );
        // POST /first-build-join?grid=: puts the rotor's and the piston's top on and docks the ship.
        TestRoutes.Add(
            "POST",
            "/first-build-join",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Join(Grid(id))));
            }
        );
        // POST /first-build-tools?grid=&active=0|1: switches the unit's ToolCore tools. -> {active}
        TestRoutes.Add(
            "POST",
            "/first-build-tools",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                bool active = TestRoutes.Double(context, "active") != 0;
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        object[] tools = Tools(Grid(id)).Select(tool => tool.Comp).ToArray();
                        foreach (object tool in tools)
                            tool.GetType().GetProperty("Activated", Any).SetValue(tool, active);
                        return new { active = tools.Select(tool => Value(tool, "Activated")) };
                    })
                );
            }
        );
        // POST /first-build-outdate?grid=&unit= (SE-3407): this node's ghost of that grid is built again at the next start.
        TestRoutes.Add(
            "POST",
            "/first-build-outdate",
            context =>
            {
                long id = TestRoutes.Long(context, "grid"),
                    unit = TestRoutes.Long(context, "unit");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        new { outdated = GhostGrids.Outdated(id, unit, "test") }
                    )
                );
            }
        );
        // GET /first-build-links: links of connectors that are not whole on this node (SE-3407).
        TestRoutes.Add(
            "GET",
            "/first-build-links",
            context =>
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => new { torn = FixedGridLinks.Torn() })
                )
        );
        // GET /first-build-state?grid=: the unit's grids and what connects them.
        TestRoutes.Add(
            "GET",
            "/first-build-state",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => State(id)));
            }
        );
    }

    private static MyCubeGrid Grid(long id) =>
        MyEntities.GetEntityById(id) as MyCubeGrid
        ?? throw new KeyNotFoundException("No grid " + id);

    private static MyCubeGrid[] Grids(MyCubeGrid grid) =>
        MyCubeGridGroups
            .Static.Physical.GetGroupNodes(grid)
            .Append(grid)
            .Distinct()
            .OrderBy(one => one.EntityId)
            .ToArray();

    private static object Value(object target, string name) =>
        target.GetType().GetProperty(name, Any)?.GetValue(target)
        ?? target.GetType().GetField(name, Any)?.GetValue(target);

    private static IEnumerable<(MyCubeBlock Block, object Comp)> Tools(MyCubeGrid grid)
    {
        foreach (MyCubeBlock block in Grids(grid).SelectMany(one => one.GetFatBlocks()))
        foreach (MyComponentBase component in block.Components)
            if (component.GetType().FullName == "ToolCore.Comp.ToolComp")
                yield return (block, component);
    }

    private static object Spawn(Vector3D at, int blocks, bool pilot, int piston)
    {
        long[] owners = MySession
            .Static.Players.GetAllIdentities()
            .Select(identity => identity.IdentityId)
            .Order()
            .Take(2)
            .ToArray();
        var station = new RichTestHarness.GridBuilder("first-build-base", at, 0)
        {
            IsStatic = true,
        };
        // Without voxels below it, it would turn into a ship.
        station.Builder.IsUnsupportedStation = true;
        int top = Slab(station, blocks, 40, 0);
        // Not every block of the slab has something to hold on to on top.
        for (int x = 0; x < 40; x++)
        for (int z = 0; z < 40; z++)
            station.Armor(x, top, z);
        top++;
        var up = new SerializableBlockOrientation(
            Base6Directions.Direction.Up,
            Base6Directions.Direction.Forward
        );
        station.Add<MyObjectBuilder_ShipConnector>("Connector", 5, top, 5, up);
        station.Add<MyObjectBuilder_MotorAdvancedStator>("LargeAdvancedStator", 20, top, 5);
        if (piston == 1)
            station.Add<MyObjectBuilder_ExtendedPistonBase>("LargePistonBase", 25, top, 5);
        station.Add<MyObjectBuilder_MergeBlock>("LargeShipMergeBlock", 20, top, 20);
        station.Add<MyObjectBuilder_MergeBlock>(
            "LargeShipMergeBlock",
            21,
            top,
            20,
            new SerializableBlockOrientation(
                Base6Directions.Direction.Backward,
                Base6Directions.Direction.Up
            )
        );
        for (int i = 0; i < 3; i++)
            station
                .Add<MyObjectBuilder_MyProgrammableBlock>(
                    "LargeProgrammableBlock",
                    25 + 2 * i,
                    top,
                    20
                )
                .Program = Script;
        for (int i = 0; i < 2; i++)
            station.Add<MyObjectBuilder_ConveyorSorter>("OmniArcBeam", 25 + 2 * i, top, 30);
        station.Add<MyObjectBuilder_Cockpit>("LargeBlockCockpit", 35, top, 35);

        // Connector faces 0.3 m apart.
        var ship = new RichTestHarness.GridBuilder(
            "first-build-ship",
            at + new Vector3D(5, top, 5) * 2.5 + new Vector3D(0, 2.8, 0),
            0
        );
        ship.Add<MyObjectBuilder_ShipConnector>(
            "Connector",
            0,
            0,
            0,
            new SerializableBlockOrientation(
                Base6Directions.Direction.Down,
                Base6Directions.Direction.Forward
            )
        );
        ship.Armor(0, 1, 0);
        int roof = Slab(ship, blocks / 6, 10, 2);
        ship.Armor(0, roof, 0);
        if (piston == 2)
            ship.Add<MyObjectBuilder_ExtendedPistonBase>("LargePistonBase", 0, roof + 1, 0);
        foreach (RichTestHarness.GridBuilder made in new[] { station, ship })
        {
            int n = 0;
            foreach (MyObjectBuilder_CubeBlock block in made.Builder.CubeBlocks)
            {
                block.BuiltBy = owners[0];
                if (block.TypeId == typeof(MyObjectBuilder_CubeBlock))
                    continue;
                // Half of them are the second player's.
                // Merge blocks of two owners don't connect.
                block.Owner =
                    block is MyObjectBuilder_MergeBlock ? owners[0] : owners[n++ % owners.Length];
                block.ShareMode = (MyOwnershipShareModeEnum)(n % 3);
                if (block is MyObjectBuilder_FunctionalBlock functional)
                    functional.Enabled = true;
            }
        }
        var grid = (MyCubeGrid)station.Build();
        ship.Build();
        if (pilot)
        {
            MyCockpit seat = grid.GetFatBlocks<MyCockpit>().First();
            seat.AttachPilot(
                MyCharacter.CreateCharacter(
                    seat.WorldMatrix,
                    Vector3.Zero,
                    "first-build-pilot",
                    "Default_Astronaut",
                    null,
                    null,
                    findNearPos: false,
                    addDefaultItems: false
                ),
                0,
                storeOriginalPilotWorld: false
            );
        }
        return new { grid = grid.EntityId, blocks = station.Builder.CubeBlocks.Count };
    }

    /// <summary>A solid slab from <paramref name="low"/> up, as in big_base_scenario.py: four blocks in ten are armor.
    /// The first free layer above it.</summary>
    private static int Slab(RichTestHarness.GridBuilder grid, int blocks, int side, int low)
    {
        int layer = side * side,
            layers = (blocks + layer - 1) / layer;
        for (int i = 0; i < layers * layer; i++)
        {
            int x = i % side,
                y = low + i / layer,
                z = i / side % side;
            // Shifted by layer: some of them hold on to the block below only.
            switch (i < layer ? 9 : (x + 3 * (i / layer)) % 10)
            {
                case 0:
                    grid.Add<MyObjectBuilder_CargoContainer>("LargeBlockSmallContainer", x, y, z);
                    break;
                case 1:
                    grid.Add<MyObjectBuilder_Reactor>("LargeBlockSmallGenerator", x, y, z);
                    break;
                case 2:
                    grid.Add<MyObjectBuilder_BatteryBlock>(
                        "LargeBlockBatteryBlock",
                        x,
                        y,
                        z
                    ).CurrentStoredPower = 1;
                    break;
                case 3:
                    grid.Add<MyObjectBuilder_TextPanel>("LargeTextPanel", x, y, z);
                    break;
                case 4:
                    grid.Add<MyObjectBuilder_Conveyor>("LargeBlockConveyor", x, y, z);
                    break;
                case 5:
                    grid.Add<MyObjectBuilder_Gyro>("LargeBlockGyro", x, y, z);
                    break;
                default:
                    grid.Armor(x, y, z);
                    break;
            }
        }
        return low + layers;
    }

    private static object Join(MyCubeGrid grid)
    {
        MyShipConnector connector = grid.GetFatBlocks<MyShipConnector>().First();
        if (!connector.Connected)
            connector.TryConnect();
        foreach (
            MyMechanicalConnectionBlockBase block in Grids(grid)
                .SelectMany(one => one.GetFatBlocks<MyMechanicalConnectionBlockBase>())
        )
            if (block.TopBlock == null)
                block.RecreateTop(
                    null,
                    MyMechanicalConnectionBlockBase.MyTopBlockSize.Normal,
                    true
                );
        return new { docked = connector.Connected };
    }

    private static object State(long id)
    {
        if (MyEntities.GetEntityById(id) is not MyCubeGrid root)
            return new { present = false };
        MyCubeGrid[] grids = Grids(root);
        MyCubeBlock[] fat = grids
            .SelectMany(grid => grid.GetFatBlocks())
            .OrderBy(block => block.EntityId)
            .ToArray();
        MySlimBlock[] slims = grids.SelectMany(grid => grid.CubeBlocks).ToArray();
        string HashOf(Func<MySlimBlock, string> text) =>
            slims
                .Select(block =>
                    Hash(block.CubeGrid.EntityId + "|" + block.Min + "|" + text(block))
                )
                .Aggregate(0UL, (sum, hash) => sum + hash)
                .ToString("x");
        return new
        {
            present = true,
            // What a load and a handover must not change.
            same = new
            {
                grids = grids.Select(grid => $"{grid.EntityId}:{grid.BlocksCount}:{grid.IsStatic}"),
                blocks = HashOf(block =>
                    $"{block.BlockDefinition.Id}|{block.Orientation}|{block.FatBlock?.EntityId ?? 0}"
                ),
                integrity = HashOf(block =>
                    $"{block.Integrity / block.MaxIntegrity:0.000}|{block.BuildLevelRatio:0.000}"
                ),
                owners = HashOf(block =>
                    $"{block.OwnerId}|{block.BuiltBy}|{(block.FatBlock?.IDModule)?.ShareMode}"
                ),
                enabled = HashOf(block => $"{(block.FatBlock as MyFunctionalBlock)?.Enabled}"),
                tops = fat.OfType<MyMechanicalConnectionBlockBase>()
                    .Select(block => $"{block.EntityId}>{block.TopBlock?.EntityId ?? 0}"),
                connectors = fat.OfType<MyShipConnector>()
                    .Select(block =>
                        $"{block.EntityId}:{((Sandbox.ModAPI.IMyShipConnector)block).Status}>{block.Other?.EntityId ?? 0}"
                    ),
                merges = fat.OfType<MyShipMergeBlock>()
                    .Select(block =>
                        $"{block.EntityId}:{((SpaceEngineers.Game.ModAPI.IMyShipMergeBlock)block).IsConnected}"
                    ),
                pilots = fat.OfType<MyCockpit>().Count(seat => seat.Pilot != null),
                tools = Tools(root)
                    .Select(tool =>
                        $"{tool.Block.EntityId}:{Value(tool.Comp, "Activated")}:{(tool.Block.Storage != null && tool.Block.Storage.TryGetValue(ToolKey, out string value) ? value : "")}"
                    )
                    .Order(),
            },
            powered = Tools(root).Count(tool => Equals(Value(tool.Comp, "Powered"), true)),
            scripts = fat.OfType<MyProgrammableBlock>()
                .Select(block =>
                    int.TryParse(((Sandbox.ModAPI.IMyTerminalBlock)block).CustomData, out int n)
                        ? n
                        : 0
                ),
            // Another entity: the grid was built again.
            entities = grids.ToDictionary(
                grid => grid.EntityId.ToString(),
                grid => RuntimeHelpers.GetHashCode(grid)
            ),
            physics = grids.Count(grid => grid.Physics is { Enabled: true }),
        };
    }

    /// <summary>The same on every node, unlike GetHashCode.</summary>
    private static ulong Hash(string text) =>
        text.Aggregate(14695981039346656037UL, (hash, c) => (hash ^ c) * 1099511628211UL);
}
