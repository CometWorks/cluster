using System;
using System.Linq;
using ClusterPlugin;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using VRage;
using VRage.Game;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>
/// SE-3032 rig (Test/ghost_seat_request_scenario.py), a client that wants to sit down in a ghost's seat.
/// <c>POST /seat-request-test-ship?x=&amp;y=&amp;z=&amp;owner=[&amp;static=true]</c> spawns a powered ship with a thruster that pushes it
/// along +Z and an open cockpit, a passenger seat and a cryo chamber in a row along world -X, all facing +Z;
/// <c>GET /seat-request-test-ship?grid=</c> says where it is here, whether it is a ghost and who sits in it.
/// </summary>
internal static class SeatRequestTestRoutes
{
    private static readonly string[] SeatTypes =
    {
        "OpenCockpitLarge",
        "PassengerSeatLarge",
        "LargeBlockCryoChamber",
    };

    public static void Register()
    {
        TestRoutes.Add(
            "POST",
            "/seat-request-test-ship",
            context =>
            {
                Vector3D at = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                long owner = TestRoutes.Long(context, "owner");
                bool station = TestRoutes.Query(context, "static", "false") == "true";
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => Spawn(at, owner, station))
                );
            }
        );
        TestRoutes.Add(
            "GET",
            "/seat-request-test-ship",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => State(grid)));
            }
        );
    }

    private static T Block<T>(string subtype)
        where T : MyObjectBuilder_CubeBlock, new() =>
        MyObjectBuilderSerializerKeen.CreateNewObject<T>(subtype);

    private static object Spawn(Vector3D at, long owner, bool station)
    {
        var builder = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeGrid>();
        builder.GridSizeEnum = MyCubeSize.Large;
        builder.IsStatic = station;
        builder.CreatePhysics = true;
        builder.PersistentFlags =
            MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.CastShadows;
        builder.PositionAndOrientation = new MyPositionAndOrientation(
            at,
            Vector3D.Backward,
            Vector3D.Up
        );
        builder.DisplayName = "se3032-seat-request-ship";
        void Add(MyObjectBuilder_CubeBlock block, int x, int y)
        {
            block.Min = new SerializableVector3I(x, y, 0);
            block.Owner = block.BuiltBy = owner;
            block.ShareMode = MyOwnershipShareModeEnum.All;
            builder.CubeBlocks.Add(block);
        }
        for (int x = 0; x < 2 * SeatTypes.Length; x++)
            Add(Block<MyObjectBuilder_CubeBlock>("LargeBlockArmorBlock"), x, 0);
        for (int i = 0; i < SeatTypes.Length; i++)
            Add(
                SeatTypes[i] == "LargeBlockCryoChamber"
                    ? Block<MyObjectBuilder_CryoChamber>(SeatTypes[i])
                    : Block<MyObjectBuilder_Cockpit>(SeatTypes[i]),
                2 * i,
                1
            );
        // Below the row: power, and a thruster whose flame points away from the player in front of the seats.
        var battery = Block<MyObjectBuilder_BatteryBlock>("LargeBlockBatteryBlock");
        battery.CurrentStoredPower = 3;
        battery.Enabled = true;
        Add(battery, 0, -1);
        var thrust = Block<MyObjectBuilder_Thrust>("LargeBlockSmallThrust");
        thrust.BlockOrientation = new SerializableBlockOrientation(
            Base6Directions.Direction.Backward,
            Base6Directions.Direction.Up
        );
        thrust.Enabled = true;
        Add(thrust, 2, -1);
        if (MyEntities.CreateFromObjectBuilderAndAdd(builder, false) is not MyCubeGrid grid)
            throw new InvalidOperationException("The ship was not created");
        return State(grid.EntityId);
    }

    private static double[] Triple(Vector3D v) => new[] { v.X, v.Y, v.Z };

    private static object State(long gridId)
    {
        if (MyEntities.GetEntityById(gridId) is not MyCubeGrid grid)
            return new { grid = gridId, present = false };
        return new
        {
            grid = gridId,
            present = true,
            ghost = GhostGrids.IsGhost(grid),
            position = Triple(grid.PositionComp.GetPosition()),
            seats = grid.GetFatBlocks<MyCockpit>()
                .Select(seat => new
                {
                    subtype = seat.BlockDefinition.Id.SubtypeName,
                    block = seat.EntityId,
                    position = Triple(seat.PositionComp.GetPosition()),
                    pilot = seat.Pilot?.EntityId ?? 0,
                    controller = seat.ControllerInfo?.ControllingIdentityId ?? 0,
                })
                .ToArray(),
        };
    }
}
