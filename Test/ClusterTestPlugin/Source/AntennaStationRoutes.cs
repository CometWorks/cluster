using System;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.World;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>SE-2849: stations with powered antennas, for the cost of many units with antennas on one node.</summary>
internal static class AntennaStationRoutes
{
    private const string Name = "antenna-station";

    public static void Register()
    {
        // POST /antenna-station-spawn?x=&y=&z=[&size=6][&owner=][&remote=1][&laser=1][&more=0] -> {grid, blocks}: a static armor
        // cube with a battery and a radio antenna on top, and optionally a remote control and a laser antenna
        // and more radio antennas in rows behind them
        TestRoutes.Add(
            "POST",
            "/antenna-station-spawn",
            context =>
            {
                var at = new Vector3D(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                int size = Math.Max(5, int.Parse(TestRoutes.Query(context, "size", "6")));
                long owner = long.Parse(TestRoutes.Query(context, "owner", "0"));
                bool remote = TestRoutes.Query(context, "remote", "0") == "1";
                int more = int.Parse(TestRoutes.Query(context, "more", "0"));
                bool laser = TestRoutes.Query(context, "laser", "0") == "1";
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => Spawn(at, size, owner, remote, laser, more))
                );
            }
        );
        // POST /antenna-station-radius?grid=&radius= -> {antennas}: the radius of its radio antennas, as the terminal sets it
        TestRoutes.Add(
            "POST",
            "/antenna-station-radius",
            context =>
            {
                long grid = long.Parse(TestRoutes.Query(context, "grid", "0"));
                float radius = (float)TestRoutes.Double(context, "radius");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        MyRadioAntenna[] antennas = ((MyCubeGrid)MyEntities.GetEntityById(grid))
                            .GetFatBlocks<MyRadioAntenna>()
                            .ToArray();
                        foreach (MyRadioAntenna antenna in antennas)
                            ((Sandbox.ModAPI.Ingame.IMyRadioAntenna)antenna).Radius = radius;
                        return (object)new { antennas = antennas.Length };
                    })
                );
            }
        );
        // GET /antenna-station-state -> how many of the stations and their blocks are here and work, and the frame counter
        TestRoutes.Add(
            "GET",
            "/antenna-station-state",
            context => TestRoutes.Json(context, 200, TestRoutes.OnGameThread(State))
        );
    }

    private static object Spawn(
        Vector3D at,
        int size,
        long owner,
        bool remote,
        bool laser,
        int more
    )
    {
        // No player is near: the game's trash removal would close most of the stations within a minute.
        MySession.Static.Settings.TrashRemovalEnabled = false;
        var builder = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeGrid>();
        builder.GridSizeEnum = MyCubeSize.Large;
        builder.IsStatic = true;
        builder.CreatePhysics = true;
        builder.PersistentFlags =
            MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.CastShadows;
        builder.PositionAndOrientation = new MyPositionAndOrientation(
            at,
            Vector3D.Forward,
            Vector3D.Up
        );
        builder.DisplayName = Name;
        for (int x = 0; x < size; x++)
        for (int y = 0; y < size; y++)
        for (int z = 0; z < size; z++)
            Add<MyObjectBuilder_CubeBlock>(builder, "LargeBlockArmorBlock", x, y, z, 0);
        Add<MyObjectBuilder_BatteryBlock>(
            builder,
            "LargeBlockBatteryBlock",
            2,
            size,
            0,
            owner
        ).CurrentStoredPower = 3f;
        var antenna = Add<MyObjectBuilder_RadioAntenna>(
            builder,
            "LargeBlockRadioAntenna",
            0,
            size,
            0,
            owner
        );
        antenna.BroadcastRadius = 1000;
        antenna.EnableBroadcasting = true;
        // An antenna is one block wide and two deep.
        for (int n = 0; n < more; n++)
        {
            var extra = Add<MyObjectBuilder_RadioAntenna>(
                builder,
                "LargeBlockRadioAntenna",
                n % size,
                size,
                2 + n / size * 2,
                owner
            );
            extra.BroadcastRadius = 1000;
            extra.EnableBroadcasting = true;
        }
        if (remote)
            Add<MyObjectBuilder_RemoteControl>(
                builder,
                "LargeBlockRemoteControl",
                3,
                size,
                0,
                owner
            );
        if (laser)
            Add<MyObjectBuilder_LaserAntenna>(builder, "LargeBlockLaserAntenna", 4, size, 0, owner);
        MyEntity grid =
            MyEntities.CreateFromObjectBuilderAndAdd(builder, fadeIn: false)
            ?? throw new InvalidOperationException("Could not spawn the antenna station");
        return new { grid = grid.EntityId, blocks = ((MyCubeGrid)grid).BlocksCount };
    }

    private static T Add<T>(
        MyObjectBuilder_CubeGrid grid,
        string subtype,
        int x,
        int y,
        int z,
        long owner
    )
        where T : MyObjectBuilder_CubeBlock, new()
    {
        var block = MyObjectBuilderSerializerKeen.CreateNewObject<T>(subtype);
        block.Min = new SerializableVector3I(x, y, z);
        block.Owner = owner;
        block.ShareMode = MyOwnershipShareModeEnum.Faction;
        if (block is MyObjectBuilder_FunctionalBlock functional)
            functional.Enabled = true;
        grid.CubeBlocks.Add(block);
        return block;
    }

    private static object State()
    {
        MyCubeGrid[] grids = MyEntities
            .GetEntities()
            .OfType<MyCubeGrid>()
            .Where(grid => grid.DisplayName == Name && !grid.MarkedForClose)
            .ToArray();
        return new
        {
            stations = grids.Length,
            blocks = grids.Sum(grid => grid.BlocksCount),
            antennas = grids.Sum(grid =>
                grid.GetFatBlocks<MyRadioAntenna>().Count(x => x.IsWorking)
            ),
            remotes = grids.Sum(grid =>
                grid.GetFatBlocks<MyRemoteControl>().Count(x => x.IsWorking)
            ),
            lasers = grids.Sum(grid => grid.GetFatBlocks<MyLaserAntenna>().Count(x => x.IsWorking)),
            frame = MySession.Static.GameplayFrameCounter,
        };
    }
}
