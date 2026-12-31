using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using ClusterPlugin;
using HarmonyLib;
using ObjectBuilders.SafeZone;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.World;
using SpaceEngineers.Game.Entities.Blocks;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.ModAPI;
using VRage.Game.ObjectBuilders.ComponentSystem;
using VRage.ObjectBuilders;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>SE-3335 (first_build_scenario.py): a large base with what must survive a load and a handover, and its state.</summary>
internal static class FirstBuildRoutes
{
    private const BindingFlags Any =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly Guid ToolKey = new("75BBB4F5-4FB9-4230-AAAA-BB79C9811618");

    internal const string Script =
        @"int n;
public Program() { int.TryParse(Storage, out n); Runtime.UpdateFrequency = UpdateFrequency.Update10; }
public void Main(string argument, UpdateType updateSource) { n++; Storage = n.ToString(); Me.CustomData = Storage; }";

    /// <summary>SE-3407, /unit-fault?failUndock=: undocking throws where the connectors have let go of each other, but have
    /// their links yet.</summary>
    private static void RemoveConstraintPrefix(
        MyShipConnector __instance,
        MyShipConnector otherConnector
    )
    {
        if (!__instance.IsDetaching || !UnitFaults.Take(ref UnitFaults.FailUndock))
            return;
        foreach (MyShipConnector half in new[] { __instance, otherConnector })
        {
            half.Connected = false;
            half.UnsetConstraint();
        }
        throw new InvalidOperationException("test fault");
    }

    public static void Register()
    {
        new Harmony("ClusterTestPlugin.first-build").Patch(
            AccessTools.Method(typeof(MyShipConnector), "RemoveConstraint"),
            prefix: new HarmonyMethod(typeof(FirstBuildRoutes), nameof(RemoveConstraintPrefix))
        );
        // POST /first-build-spawn?x=&y=&z=&blocks=&pilot=0|1&piston=0|1|2 (2: on the ship)&pair=0|1|2 -> {grid, blocks, near}: the base and a docked ship of a sixth of its size. A pair: a second one beside the first, docked (1) or not (2, near).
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
                int pair = (int)TestRoutes.Double(context, "pair");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => Spawn(at, blocks, pilot, piston, pair))
                );
            }
        );
        // POST /big-base-spawn?x=&y=&z=&blocks=&pilot=0|1 -> {grid, blocks, grids}: a base of 77 grids, as the one of SE-3358.
        TestRoutes.Add(
            "POST",
            "/big-base-spawn",
            context =>
            {
                Vector3D at = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                int blocks = (int)TestRoutes.Double(context, "blocks");
                bool pilot = TestRoutes.Double(context, "pilot") != 0;
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => SpawnBig(at, blocks, pilot))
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
        // GET /first-build-links: links of connectors that are not whole on this node, and connectors stuck in their undocking (SE-3407).
        TestRoutes.Add(
            "GET",
            "/first-build-links",
            context =>
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        new
                        {
                            torn = GroupLinks.Torn(Sandbox.Engine.Physics.MyFixedGrids.Static),
                            stuck = MyEntities
                                .GetEntities()
                                .OfType<MyCubeGrid>()
                                .SelectMany(grid => grid.GetFatBlocks<MyShipConnector>())
                                .Count(connector => connector.IsDetaching),
                        }
                    )
                )
        );
        // GET /first-build-state?grid=[&light=true]: the unit's grids and what connects them; light only what costs nothing.
        TestRoutes.Add(
            "GET",
            "/first-build-state",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                bool light = context.Request.QueryString["light"] == "true";
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => State(id, light)));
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

    private static object Spawn(Vector3D at, int blocks, bool pilot, int piston, int pair)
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
        int[] docks = pair == 1 ? new[] { 5, 15 } : new[] { 5 };
        foreach (int z in docks)
            station.Add<MyObjectBuilder_ShipConnector>("Connector", 5, top, z, up);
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
        List<RichTestHarness.GridBuilder> ships = new();
        foreach (int z in pair == 0 ? docks : new[] { 5, 15 })
        {
            var ship = new RichTestHarness.GridBuilder(
                "first-build-ship",
                at + new Vector3D(5, top, z) * 2.5 + new Vector3D(0, 2.8, 0),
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
            ships.Add(ship);
        }
        Own(owners, ships.Prepend(station).ToArray());
        var grid = (MyCubeGrid)station.Build();
        long[] made = ships.Select(ship => ship.Build().EntityId).ToArray();
        if (pilot)
            SeatPilot(grid);
        return new
        {
            grid = grid.EntityId,
            blocks = station.Builder.CubeBlocks.Count,
            docked = made[0],
            near = pair == 2 ? made[1] : 0,
        };
    }

    private static void Own(long[] owners, params RichTestHarness.GridBuilder[] grids)
    {
        foreach (RichTestHarness.GridBuilder made in grids)
        {
            int n = 0;
            foreach (MyObjectBuilder_CubeBlock block in made.Builder.CubeBlocks)
            {
                block.BuiltBy = owners[0];
                if (block.TypeId == typeof(MyObjectBuilder_CubeBlock))
                    continue;
                // Half of them are the second player's.
                // Merge blocks and connectors of two owners don't connect.
                block.Owner = block is MyObjectBuilder_MergeBlock or MyObjectBuilder_ShipConnector
                    ? owners[0]
                    : owners[n++ % owners.Length];
                block.ShareMode = (MyOwnershipShareModeEnum)(n % 3);
                if (block is MyObjectBuilder_FunctionalBlock functional)
                    functional.Enabled = true;
            }
        }
    }

    private static void SeatPilot(MyCubeGrid grid)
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

    private const int Deck = 80,
        Pitch = 10,
        Docked = 50,
        Geared = 7,
        Rotors = 10,
        Pistons = 9;

    /// <summary>A static base of a third of the blocks, 50 ships at its connectors, 7 on their landing gears and 19 tops of
    /// rotors and pistons. Six of the ships have two thirds of the other blocks.</summary>
    private static object SpawnBig(Vector3D at, int blocks, bool pilot)
    {
        long[] owners = MySession
            .Static.Players.GetAllIdentities()
            .Select(identity => identity.IdentityId)
            .Order()
            .Take(2)
            .ToArray();
        var station = new RichTestHarness.GridBuilder("big-base", at, 0) { IsStatic = true };
        station.Builder.IsUnsupportedStation = true;
        int top = Slab(station, blocks / 3 - Deck * Deck, Deck, 0);
        for (int x = 0; x < Deck; x++)
        for (int z = 0; z < Deck; z++)
            station.Armor(x, top, z);
        top++;
        List<RichTestHarness.GridBuilder> ships = new();
        int rest = blocks - station.Builder.CubeBlocks.Count;
        for (int i = 0; i < Docked + Geared; i++)
        {
            int x = i % (Deck / Pitch) * Pitch + Pitch / 2,
                z = i / (Deck / Pitch) * Pitch + Pitch / 2;
            bool docked = i < Docked;
            // Connector faces 0.3 m apart; a gear stands on the deck.
            var ship = new RichTestHarness.GridBuilder(
                "big-base-ship",
                at + new Vector3D(x, top, z) * 2.5 + new Vector3D(0, docked ? 2.8 : 0.05, 0),
                0
            );
            if (docked)
            {
                station.Add<MyObjectBuilder_ShipConnector>("Connector", x, top, z, Up);
                ship.Add<MyObjectBuilder_ShipConnector>("Connector", 0, 0, 0, Down);
            }
            else
                ship.Add<MyObjectBuilder_LandingGear>("LargeBlockLandingGear", 0, 0, 0).AutoLock =
                    false;
            // The gear is two high and three long.
            for (int j = 0; j < (docked ? 1 : 3); j++)
                ship.Armor(0, docked ? 1 : 2, j);
            Slab(ship, i < 6 ? rest * 2 / 18 : rest / 3 / (Docked + Geared - 6), 8, docked ? 2 : 3);
            ships.Add(ship);
        }
        // The last row of the deck has room for what turns, slides and works.
        const int Free = 7 * Pitch + 2;
        for (int i = 0; i < Rotors; i++)
            station.Add<MyObjectBuilder_MotorAdvancedStator>(
                "LargeAdvancedStator",
                12 + 3 * i,
                top,
                Free
            );
        for (int i = 0; i < Pistons; i++)
            station.Add<MyObjectBuilder_ExtendedPistonBase>(
                "LargePistonBase",
                42 + 3 * i,
                top,
                Free
            );
        station.Add<MyObjectBuilder_MergeBlock>("LargeShipMergeBlock", 20, top, Free + 4);
        station.Add<MyObjectBuilder_MergeBlock>(
            "LargeShipMergeBlock",
            21,
            top,
            Free + 4,
            new SerializableBlockOrientation(
                Base6Directions.Direction.Backward,
                Base6Directions.Direction.Up
            )
        );
        for (int i = 0; i < 6; i++)
            station
                .Add<MyObjectBuilder_MyProgrammableBlock>(
                    "LargeProgrammableBlock",
                    25 + 2 * i,
                    top,
                    Free + 4
                )
                .Program = Script;
        for (int i = 0; i < 2; i++)
            station.Add<MyObjectBuilder_ConveyorSorter>("OmniArcBeam", 40 + 2 * i, top, Free + 4);
        station.Add<MyObjectBuilder_Cockpit>("LargeBlockCockpit", 46, top, Free + 4);
        station.Add<MyObjectBuilder_SafeZoneBlock>("SafeZoneBlock", 50, top, Free + 4);
        Own(owners, ships.Append(station).ToArray());
        var grid = (MyCubeGrid)station.Build();
        foreach (RichTestHarness.GridBuilder ship in ships)
            ship.Build();
        if (pilot)
            SeatPilot(grid);
        return new
        {
            grid = grid.EntityId,
            blocks = station.Builder.CubeBlocks.Count,
            grids = 1 + ships.Count + Rotors + Pistons,
        };
    }

    private static readonly SerializableBlockOrientation Up = new(
        Base6Directions.Direction.Up,
        Base6Directions.Direction.Forward
    );
    private static readonly SerializableBlockOrientation Down = new(
        Base6Directions.Direction.Down,
        Base6Directions.Direction.Forward
    );

    /// <summary>A solid slab from <paramref name="low"/> up, as in big_base_scenario.py: four blocks in ten are armor.
    /// The first free layer above it.</summary>
    internal static int Slab(RichTestHarness.GridBuilder grid, int blocks, int side, int low)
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
                    Fill(
                        grid.Add<MyObjectBuilder_CargoContainer>(
                            "LargeBlockSmallContainer",
                            x,
                            y,
                            z
                        ),
                        i
                    );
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

    private static void Fill(MyObjectBuilder_CargoContainer container, int amount)
    {
        var inventory = new MyObjectBuilder_Inventory();
        inventory.Items.Add(
            new MyObjectBuilder_InventoryItem
            {
                Amount = 1 + amount % 50,
                PhysicalContent = new MyObjectBuilder_Ore { SubtypeName = "Iron" },
            }
        );
        container.ComponentContainer = new MyObjectBuilder_ComponentContainer();
        container.ComponentContainer.Components.Add(
            new MyObjectBuilder_ComponentContainer.ComponentData
            {
                TypeId = "MyInventoryBase",
                Component = inventory,
            }
        );
    }

    private static object Join(MyCubeGrid grid)
    {
        MyShipConnector[] connectors = grid.GetFatBlocks<MyShipConnector>().ToArray();
        foreach (MyShipConnector connector in connectors)
            if (!connector.Connected)
                connector.TryConnect();
        // A ship that stands on its gear is in no group with the base before it holds on to it.
        BoundingBoxD box = grid.PositionComp.WorldAABB.GetInflated(5);
        MyLandingGear[] gears = MyEntities
            .GetEntities()
            .OfType<MyCubeGrid>()
            .Where(one => one.PositionComp.WorldAABB.Intersects(box))
            .SelectMany(one => one.GetFatBlocks<MyLandingGear>())
            .ToArray();
        foreach (MyLandingGear gear in gears)
            if (gear.LockMode != SpaceEngineers.Game.ModAPI.Ingame.LandingGearMode.Locked)
                ((SpaceEngineers.Game.ModAPI.IMyLandingGear)gear).Lock();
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
        return new
        {
            docked = connectors.All(connector => connector.Connected),
            geared = gears.All(gear =>
                gear.LockMode == SpaceEngineers.Game.ModAPI.Ingame.LandingGearMode.Locked
            ),
            left = connectors.Count(connector => !connector.Connected)
                + " connectors, "
                + string.Join(" ", gears.Select(gear => gear.LockMode)),
        };
    }

    private static object State(long id, bool light)
    {
        if (MyEntities.GetEntityById(id) is not MyCubeGrid root)
            return new { present = false };
        MyCubeGrid[] grids = Grids(root);
        int physics = grids.Count(grid => grid.Physics is { Enabled: true });
        if (light)
            return new { present = true, physics };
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
        int Count(GridLinkTypeEnum link) =>
            MyCubeGridGroups.Static.GetGroups(link).GetGroupNodes(root).Count;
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
                gears = fat.OfType<MyLandingGear>()
                    .Select(block =>
                        $"{block.EntityId}:{block.LockMode}>{(((SpaceEngineers.Game.ModAPI.IMyLandingGear)block).GetAttachedEntity()?.EntityId ?? 0)}"
                    ),
                items = HashOf(block =>
                    block.FatBlock is { HasInventory: true } holder
                        ? string.Join(
                            ",",
                            Enumerable
                                .Range(0, holder.InventoryCount)
                                .SelectMany(i =>
                                    ((MyInventory)holder.GetInventoryBase(i)).GetItems()
                                )
                                .Select(item => $"{item.Content.SubtypeName}:{item.Amount}")
                        )
                        : ""
                ),
                conveyors = grids.Sum(grid =>
                    grid.GridSystems.ConveyorSystem.ConveyorEndpointBlocks.Count
                ),
                groups = $"{Count(GridLinkTypeEnum.Mechanical)}/{Count(GridLinkTypeEnum.Logical)}/{Count(GridLinkTypeEnum.Electrical)}",
                working = HashOf(block => $"{(block.FatBlock as MyFunctionalBlock)?.IsWorking}"),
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
            physics,
        };
    }

    /// <summary>The same on every node, unlike GetHashCode.</summary>
    private static ulong Hash(string text) =>
        text.Aggregate(14695981039346656037UL, (hash, c) => (hash ^ c) * 1099511628211UL);
}
