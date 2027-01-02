using System;
using System.Linq;
using System.Threading;
using HarmonyLib;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.GameSystems;
using VRage.Game;
using VRage.ObjectBuilders.Private;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>SE-3460 (room_copy_scenario.py): a ship with sealed rooms whose room rebuilds take long, and its oxygen.</summary>
internal static class RoomCopyRoutes
{
    /// <summary>Cells in the middle of the two rooms. The second one lacks a wall block until /room-copy-add?close=1.</summary>
    private static readonly Vector3I Sealed = new(2, 2, 2),
        Open = new(12, 2, 2),
        Gap = new(12, 4, 2);
    private static readonly Vector3I Arms = new(160, 90, 90);
    private static int m_during;

    // Of any grid: the scenario has just this one with rooms
    private static void CopyPrefix(MyGridGasSystem __instance)
    {
        if (__instance.m_isProcessingData && !__instance.m_backgroundTask.IsComplete)
            Interlocked.Increment(ref m_during);
    }

    public static void Register()
    {
        new Harmony("ClusterTestPlugin.room-copy").Patch(
            AccessTools.Method(typeof(MyGridGasSystem), nameof(MyGridGasSystem.GetOxygenAmount)),
            prefix: new HarmonyMethod(typeof(RoomCopyRoutes), nameof(CopyPrefix))
            {
                priority = Priority.First,
            }
        );
        // POST /room-copy-spawn?x=&y=&z= -> {grid}
        TestRoutes.Add(
            "POST",
            "/room-copy-spawn",
            context =>
            {
                Vector3D at = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Spawn(at)));
            }
        );
        // POST /room-copy-fill?grid=&part=0..1: that part of what the sealed room holds.
        TestRoutes.Add(
            "POST",
            "/room-copy-fill",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                float part = (float)TestRoutes.Double(context, "part");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        MyCubeGrid grid = Grid(id);
                        Vector3I cell = Sealed;
                        var room = grid.GridSystems.GasSystem.GetOxygenRoomForCubeGridPosition(
                            ref cell
                        );
                        room.OxygenAmount = room.MaxOxygen(grid.GridSize) * part;
                        return State(grid);
                    })
                );
            }
        );
        // POST /room-copy-add?grid=&close=0|1: a block on an arm, which starts a rebuild, or the open room's last one.
        TestRoutes.Add(
            "POST",
            "/room-copy-add",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                bool close = TestRoutes.Double(context, "close") != 0;
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        MyCubeGrid grid = Grid(id);
                        Vector3I cell = close ? Gap : NextOnArm(grid);
                        var armor =
                            MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeBlock>(
                                "LargeBlockArmorBlock"
                            );
                        armor.Min = cell;
                        return new
                        {
                            added = grid.AddBlock(armor, false) != null,
                            grid.BlocksCount,
                        };
                    })
                );
            }
        );
        // GET /room-copy-state?grid=
        TestRoutes.Add(
            "GET",
            "/room-copy-state",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => State(Grid(id))));
            }
        );
    }

    private static MyCubeGrid Grid(long id) =>
        MyEntities.GetEntityById(id) as MyCubeGrid
        ?? throw new InvalidOperationException($"no grid {id}");

    private static Vector3I NextOnArm(MyCubeGrid grid)
    {
        foreach (Vector3I side in Base6Directions.IntDirections)
            for (int x = 20; x < Arms.X; x++)
                if (side.X == 0 && !grid.CubeExists(new Vector3I(x, 0, 0) + side))
                    return new Vector3I(x, 0, 0) + side;
        throw new InvalidOperationException("the arm is full");
    }

    private static object Spawn(Vector3D at)
    {
        var ship = new RichTestHarness.GridBuilder("room-ship", at, 0);
        foreach (int left in new[] { 0, 10 })
            for (int x = 0; x <= 4; x++)
            for (int y = 0; y <= 4; y++)
            for (int z = 0; z <= 4; z++)
            {
                Vector3I cell = new(left + x, y, z);
                bool wall = x is 0 or 4 || y is 0 or 4 || z is 0 or 4;
                // The vent stands in the sealed room; without one the game makes no rooms
                if (wall && cell != Gap)
                    ship.Armor(cell.X, cell.Y, cell.Z);
            }
        ship.Add<MyObjectBuilder_AirVent>("", 1, 1, 1).Enabled = false;
        for (int x = 5; x < Arms.X; x++)
            if (x is < 10 or > 14)
                ship.Armor(x, 0, 0);
        for (int y = 5; y < Arms.Y; y++)
            ship.Armor(0, y, 0);
        for (int z = 5; z < Arms.Z; z++)
            ship.Armor(0, 0, z);
        return new { grid = ship.Build().EntityId };
    }

    private static object State(MyCubeGrid grid)
    {
        MyGridGasSystem system = grid.GridSystems.GasSystem;
        bool rebuilding = system.m_isProcessingData;
        object Room(Vector3I cell)
        {
            var room = rebuilding ? null : system.GetOxygenRoomForCubeGridPosition(ref cell);
            return room == null
                ? null
                : new
                {
                    airtight = room.IsAirtight,
                    oxygen = room.OxygenAmount,
                    max = room.MaxOxygen(grid.GridSize),
                };
        }
        return new
        {
            rebuilding,
            pending = system.m_savedRooms != null,
            during = m_during,
            blocks = grid.BlocksCount,
            hull = Room(Sealed),
            second = Room(Open),
        };
    }
}
