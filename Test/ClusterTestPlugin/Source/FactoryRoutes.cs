using System;
using System.Linq;
using ClusterPlugin;
using HarmonyLib;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Definitions;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.GameSystems.Conveyors;
using Sandbox.Game.World;
using SpaceEngineers.Game.Entities.Blocks;
using VRage;
using VRage.Game;
using VRage.ObjectBuilders;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>SE-3421 (offline_cutoff_scenario.py): a base whose offline production takes long to calculate, and a clock that
/// jumps ahead while it is offline.</summary>
internal static class FactoryRoutes
{
    private static long m_shift;

    private static void Shift(
        ref (string Epoch, long Frame, long Generation, long SunTicks) __result
    ) => __result.Frame += m_shift;

    public static void Register()
    {
        new Harmony("ClusterTestPlugin.factory").Patch(
            AccessTools.Method(typeof(AccountingClock), "ReadFresh"),
            postfix: new HarmonyMethod(typeof(FactoryRoutes), nameof(Shift))
        );
        // POST /accounting-clock-shift?frames=: this node's accounting clock is that far ahead of the cluster's.
        TestRoutes.Add(
            "POST",
            "/accounting-clock-shift",
            context =>
            {
                m_shift = TestRoutes.Long(context, "frames");
                TestRoutes.Json(context, 200, new { frames = m_shift });
            }
        );
        // POST /factory-spawn?x=&y=&z=&stock= -> {grid, blocks}; stock multiplies ore, iron, uranium and queues
        TestRoutes.Add(
            "POST",
            "/factory-spawn",
            context =>
            {
                Vector3D at = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                int stock = (int)TestRoutes.Long(context, "stock");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Spawn(at, stock)));
            }
        );
        // POST /conveyor-spawn?x=&y=&z= -> {grid, blocks, conveyors, gas} (SE-3435)
        TestRoutes.Add(
            "POST",
            "/conveyor-spawn",
            context =>
            {
                Vector3D at = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => SpawnConveyors(at)));
            }
        );
        // GET /factory-state?grid=: what it holds
        TestRoutes.Add(
            "GET",
            "/factory-state",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => State(id)));
            }
        );
    }

    /// <summary>SE-3435: two blocks of conveyors with air vents and containers all through them. Sorters in the wall
    /// between them let gas through one way only. Refineries and batteries give the absence something to credit.</summary>
    private static object SpawnConveyors(Vector3D at)
    {
        const int wide = 31,
            high = 8,
            deep = 24;
        long owner = MySession.Static.Players.GetAllIdentities().Min(one => one.IdentityId);
        var base_ = new RichTestHarness.GridBuilder("conveyors", at, owner) { IsStatic = true };
        base_.Builder.IsUnsupportedStation = true;
        for (int x = 0; x < wide; x++)
        for (int z = 0; z < deep + 12; z++)
            base_.Armor(x, 0, z);
        for (int x = 0; x < wide; x++)
        for (int y = 1; y <= high; y++)
        for (int z = 0; z < deep; z++)
        {
            int mix = (x + 2 * y + 3 * z) % 7;
            if (x == wide / 2 && mix != 0)
                base_.Armor(x, y, z);
            else if (x == wide / 2)
                base_.Add<MyObjectBuilder_ConveyorSorter>(
                    "LargeBlockConveyorSorter",
                    x,
                    y,
                    z,
                    new SerializableBlockOrientation(
                        Base6Directions.Direction.Left,
                        Base6Directions.Direction.Up
                    )
                );
            else if (mix == 0)
                base_.Add<MyObjectBuilder_AirVent>("", x, y, z);
            else if (mix == 3)
                base_.Add<MyObjectBuilder_CargoContainer>("LargeBlockSmallContainer", x, y, z);
            else
                base_.Add<MyObjectBuilder_Conveyor>("LargeBlockConveyor", x, y, z);
        }
        // Seven refineries against them, with conveyors on the other sides.
        for (int x = 0; x < wide; x++)
        for (int y = 1; y <= 5; y++)
        for (int z = deep; z < deep + 3; z++)
        {
            bool refinery = x != wide / 2 && (x < wide / 2 ? x : x - wide / 2 - 1) % 4 is 1 or 2;
            if (x == wide / 2)
                base_.Armor(x, y, z);
            else if (!refinery || y == 5 || z == deep + 2)
                base_.Add<MyObjectBuilder_Conveyor>("LargeBlockConveyor", x, y, z);
            else if ((x < wide / 2 ? x : x - wide / 2 - 1) % 4 == 1 && y == 1 && z == deep)
                base_.Add<MyObjectBuilder_Refinery>("LargeRefinery", x, y, z);
        }
        for (int i = 0; i < wide; i++)
        {
            base_.Add<MyObjectBuilder_Reactor>("LargeBlockSmallGenerator", i, 1, deep + 8);
            base_
                .Add<MyObjectBuilder_BatteryBlock>("LargeBlockBatteryBlock", i, 1, deep + 10)
                .CurrentStoredPower = 1f;
        }
        foreach (var block in base_.Builder.CubeBlocks.OfType<MyObjectBuilder_FunctionalBlock>())
            block.Enabled = true;
        var grid = (MyCubeGrid)base_.Build();
        foreach (MyRefinery refinery in grid.GetFatBlocks<MyRefinery>())
            Add(refinery.InputInventory, new MyObjectBuilder_Ore(), "Cobalt", 20000);
        foreach (MyReactor reactor in grid.GetFatBlocks<MyReactor>())
            Add(reactor.GetInventory(), new MyObjectBuilder_Ingot(), "Uranium", 50);
        var blocks = grid.GetFatBlocks();
        return new
        {
            grid = grid.EntityId,
            blocks = grid.BlocksCount,
            conveyors = blocks.OfType<IMyConveyorEndpointBlock>().Count(),
            gas = blocks.OfType<MyAirVent>().Count(),
        };
    }

    private static object Spawn(Vector3D at, int stock)
    {
        const int side = 60;
        long owner = MySession.Static.Players.GetAllIdentities().Min(one => one.IdentityId);
        var base_ = new RichTestHarness.GridBuilder("factory", at, owner) { IsStatic = true };
        base_.Builder.IsUnsupportedStation = true;
        for (int x = 0; x < side; x++)
        for (int z = 0; z < side; z++)
            base_.Armor(x, 0, z);
        for (int i = 0; i < 72; i++)
        {
            int x = i % 12 * 5 + 1,
                z = i / 12 * 5 + 1;
            if (i % 2 == 0)
                base_.Add<MyObjectBuilder_Refinery>("LargeRefinery", x, 1, z);
            else
                base_.Add<MyObjectBuilder_Assembler>("LargeAssembler", x, 1, z);
        }
        for (int i = 0; i < 12 * side; i++)
        {
            int x = i % side,
                z = 34 + i / side * 2;
            if (i % 12 < 4)
                base_.Add<MyObjectBuilder_Reactor>("LargeBlockSmallGenerator", x, 1, z);
            else if (i % 12 < 7)
                base_
                    .Add<MyObjectBuilder_BatteryBlock>("LargeBlockBatteryBlock", x, 1, z)
                    .CurrentStoredPower = 1f;
            else
                base_.Add<MyObjectBuilder_CargoContainer>("LargeBlockSmallContainer", x, 1, z);
        }
        foreach (var block in base_.Builder.CubeBlocks.OfType<MyObjectBuilder_FunctionalBlock>())
            block.Enabled = true;
        var grid = (MyCubeGrid)base_.Build();
        int n = 0;
        foreach (MyRefinery refinery in grid.GetFatBlocks<MyRefinery>())
            Add(
                refinery.InputInventory,
                new MyObjectBuilder_Ore(),
                n++ % 2 == 0 ? "Cobalt" : "Silver",
                10000 * stock
            );
        foreach (MyAssembler assembler in grid.GetFatBlocks<MyAssembler>())
        {
            Add(assembler.InputInventory, new MyObjectBuilder_Ingot(), "Iron", 5000 * stock);
            // The second one lacks what it needs.
            foreach (string name in new[] { "SteelPlate", "ComputerComponent" })
                assembler.InsertQueueItemRequest(
                    -1,
                    MyDefinitionManager.Static.GetBlueprintDefinition(
                        MyDefinitionId.Parse("MyObjectBuilder_BlueprintDefinition/" + name)
                    ),
                    5000 * stock
                );
        }
        foreach (MyReactor reactor in grid.GetFatBlocks<MyReactor>())
            Add(reactor.GetInventory(), new MyObjectBuilder_Ingot(), "Uranium", 20 * stock);
        foreach (MyCargoContainer cargo in grid.GetFatBlocks<MyCargoContainer>())
            Add(cargo.GetInventory(), new MyObjectBuilder_Ingot(), "Nickel", 100);
        return new { grid = grid.EntityId, blocks = grid.BlocksCount };
    }

    private static void Add(
        MyInventory to,
        MyObjectBuilder_PhysicalObject what,
        string name,
        int amount
    )
    {
        what.SubtypeName = name;
        to.AddItems(amount, what);
    }

    private static object State(long id)
    {
        if (MyEntities.GetEntityById(id) is not MyCubeGrid grid)
            return new { present = false };
        var blocks = grid.GetFatBlocks();
        return new
        {
            present = true,
            blocks = grid.BlocksCount,
            fat = blocks.Count,
            physics = grid.Physics is { Enabled: true },
            producing = blocks.OfType<MyProductionBlock>().Count(one => one.IsProducing),
            energy = blocks.OfType<MyBatteryBlock>().Sum(one => (double)one.CurrentStoredPower),
            items = blocks
                .SelectMany(one =>
                    Enumerable.Range(0, one.InventoryCount).Select(i => one.GetInventory(i))
                )
                .SelectMany(one => one.GetItems())
                .GroupBy(one => one.Content.GetId().ToString())
                .ToDictionary(one => one.Key, one => one.Sum(item => (double)item.Amount)),
        };
    }
}
