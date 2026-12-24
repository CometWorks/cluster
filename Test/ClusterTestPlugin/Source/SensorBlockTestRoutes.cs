using System.Linq;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using SpaceEngineers.Game.Entities.Blocks;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.Models;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>
/// SE-3069 rig (Test/flip_scenario.py, the start-*-bodies cases), for a ship spawned with <c>bodies=1</c> or <c>small</c>.
/// <c>GET /sensor-blocks?grid=</c>: what the ship's collector and merge blocks do.
/// <c>POST /sensor-blocks-ore?grid=</c>: iron ore in the collector's mouth.
/// <c>POST /sensor-blocks-partner?grid=</c>: a small ship with a merge block in front of the ship's merge block.
/// <c>POST /sensor-blocks-switch?grid=&amp;on=0|1</c>: switches the collector and the merge blocks.
/// </summary>
internal static class SensorBlockTestRoutes
{
    public static void Register()
    {
        TestRoutes.Add("GET", "/sensor-blocks", context => Answer(context, _ => { }));
        TestRoutes.Add("POST", "/sensor-blocks-ore", context => Answer(context, Ore));
        TestRoutes.Add("POST", "/sensor-blocks-partner", context => Answer(context, Partner));
        TestRoutes.Add(
            "POST",
            "/sensor-blocks-switch",
            context =>
            {
                bool on = TestRoutes.Query(context, "on", "1") == "1";
                Answer(
                    context,
                    grid =>
                    {
                        Collector(grid).Enabled = on;
                        foreach (MyShipMergeBlock merge in grid.GetFatBlocks<MyShipMergeBlock>())
                            merge.Enabled = on;
                    }
                );
            }
        );
    }

    private static void Answer(
        System.Net.HttpListenerContext context,
        System.Action<MyCubeGrid> action
    )
    {
        long id = TestRoutes.Long(context, "grid");
        TestRoutes.Json(
            context,
            200,
            TestRoutes.OnGameThread(() =>
            {
                var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
                action(grid);
                return State(grid);
            })
        );
    }

    private static MyCollector Collector(MyCubeGrid grid) =>
        grid.GetFatBlocks<MyCollector>().First();

    private static object State(MyCubeGrid grid)
    {
        MyCollector collector = Collector(grid);
        return new
        {
            blocks = grid.BlocksCount,
            collector = new
            {
                on = collector.Enabled,
                working = collector.IsWorking,
                inWorld = collector.Physics.RigidBody.InWorld,
                kg = (double)collector.GetInventory(0).CurrentMass,
            },
            merge = grid.GetFatBlocks<MyShipMergeBlock>()
                .Select(merge => new
                {
                    on = merge.Enabled,
                    working = merge.IsWorking,
                    inWorld = merge.Physics.RigidBody.InWorld,
                    sees = merge.GridCount,
                    locked = merge.IsLocked,
                })
                .ToArray(),
        };
    }

    private static void Ore(MyCubeGrid grid)
    {
        MyCollector collector = Collector(grid);
        Matrix mouth = MyModels
            .GetModelOnlyDummies(collector.BlockDefinition.Model)
            .Dummies.First(dummy => dummy.Key.ToLower().Contains("collector"))
            .Value.Matrix;
        MatrixD block = collector.WorldMatrix;
        MyFloatingObjects.Spawn(
            new MyPhysicalInventoryItem(
                (MyFixedPoint)5,
                new MyObjectBuilder_Ore { SubtypeName = "Iron" }
            ),
            Vector3D.Transform((Vector3D)mouth.Translation, block),
            block.Forward,
            block.Up,
            grid.Physics
        );
    }

    private static void Partner(MyCubeGrid grid)
    {
        MyShipMergeBlock merge = grid.GetFatBlocks<MyShipMergeBlock>().First();
        MatrixD facing = MatrixD.CreateWorld(
            merge.WorldMatrix.Translation + merge.GetMergeNormalWorld() * 0.6f,
            merge.WorldMatrix.Backward,
            merge.WorldMatrix.Up
        );
        var builder = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeGrid>();
        builder.GridSizeEnum = MyCubeSize.Small;
        builder.CreatePhysics = true;
        builder.PersistentFlags =
            MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.CastShadows;
        // The merge block is 1x3x3 blocks, so its middle is not at the grid's origin.
        builder.PositionAndOrientation = new MyPositionAndOrientation(
            Vector3D.Transform(new Vector3D(0, -0.5, -0.5), facing),
            facing.Forward,
            facing.Up
        );
        builder.LinearVelocity = grid.Physics.LinearVelocity;
        builder.DisplayName = "sensor-blocks-partner";
        var other = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_MergeBlock>(
            "SmallShipMergeBlock"
        );
        other.Enabled = true;
        other.ShareMode = MyOwnershipShareModeEnum.All;
        builder.CubeBlocks.Add(other);
        var battery = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_BatteryBlock>(
            "SmallBlockSmallBatteryBlock"
        );
        battery.Min = new Vector3I(0, 1, 1) - Base6Directions.GetIntVector(merge.m_forward);
        battery.CurrentStoredPower = 0.05f;
        battery.Enabled = true;
        builder.CubeBlocks.Add(battery);
        MyEntities.CreateFromObjectBuilderAndAdd(builder, false);
    }
}
