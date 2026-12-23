using System;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>
/// SE-3029 rig (Test/flip_scenario.py, the overlap, wall and seat cases). <c>POST /overlap-test-seat?grid=</c> adds a
/// cockpit to a shadow-test station and seats a body nobody controls in it; <c>GET /overlap-test-seat?grid=</c> shows
/// the grid's seats and their pilots. <c>POST /overlap-test-row?x=&amp;y=&amp;z=&amp;subtype=&amp;count=&amp;name=</c>
/// spawns a ship that is one row of a large block (a catwalk by default: two such rows half a cell apart share cells
/// and touch nowhere).
/// </summary>
internal static class OverlapTestRoutes
{
    public static void Register()
    {
        TestRoutes.Add(
            "POST",
            "/overlap-test-seat",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Seat(grid)));
            }
        );
        TestRoutes.Add(
            "GET",
            "/overlap-test-seat",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Seats(grid)));
            }
        );
        TestRoutes.Add(
            "POST",
            "/overlap-test-row",
            context =>
            {
                Vector3D at = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                string subtype = TestRoutes.Query(context, "subtype", "LargeSteelCatwalk");
                int count = int.Parse(TestRoutes.Query(context, "count", "8"));
                string name = TestRoutes.Query(context, "name", "overlap-row");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => Row(at, subtype, count, name))
                );
            }
        );
    }

    private static MyCubeGrid Grid(long id) =>
        MyEntities.GetEntityById(id) as MyCubeGrid
        ?? throw new InvalidOperationException("No grid " + id + " on this node");

    private static object Seat(long gridId)
    {
        MyCubeGrid grid = Grid(gridId);
        var builder = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_Cockpit>(
            "LargeBlockCockpit"
        );
        // The free cell of the station's upper row, beside the medical room's.
        builder.Min = new SerializableVector3I(2, 1, 0);
        builder.ShareMode = MyOwnershipShareModeEnum.All;
        if (grid.AddBlock(builder, false)?.FatBlock is not MyCockpit cockpit)
            throw new InvalidOperationException("No cockpit added to grid " + gridId);
        MyCharacter character = MyCharacter.CreateCharacter(
            cockpit.WorldMatrix,
            Vector3.Zero,
            "se3029-pilot",
            "Default_Astronaut",
            null,
            null,
            findNearPos: false,
            addDefaultItems: false
        );
        cockpit.AttachPilot(character, 0, storeOriginalPilotWorld: false);
        return Seats(gridId);
    }

    private static object Seats(long gridId)
    {
        MyCockpit[] seats = Grid(gridId).GetFatBlocks<MyCockpit>().ToArray();
        return new
        {
            grid = gridId,
            seats = seats.Length,
            seated = seats.Count(seat => seat.Pilot is { MarkedForClose: false }),
            pilots = seats
                .Where(seat => seat.Pilot != null)
                .Select(seat => seat.Pilot.EntityId)
                .ToArray(),
            // Bodies nobody sits in, within 10 m: a pilot the game put beside its seat.
            beside = MyEntities
                .GetEntities()
                .OfType<MyCharacter>()
                .Count(body =>
                    body.Parent == null
                    && !body.MarkedForClose
                    && Grid(gridId)
                        .PositionComp.WorldAABB.GetInflated(10)
                        .Contains(body.PositionComp.GetPosition()) == ContainmentType.Contains
                ),
        };
    }

    private static object Row(Vector3D at, string subtype, int count, string name)
    {
        var builder = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeGrid>();
        builder.GridSizeEnum = MyCubeSize.Large;
        builder.IsStatic = false;
        builder.CreatePhysics = true;
        builder.PersistentFlags =
            MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.CastShadows;
        builder.PositionAndOrientation = new MyPositionAndOrientation(
            at,
            Vector3D.Forward,
            Vector3D.Up
        );
        builder.DisplayName = name;
        for (int x = 0; x < count; x++)
        {
            var block = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeBlock>(
                subtype
            );
            block.Min = new SerializableVector3I(x, 0, 0);
            builder.CubeBlocks.Add(block);
        }
        if (MyEntities.CreateFromObjectBuilderAndAdd(builder, false) is not MyCubeGrid grid)
            throw new InvalidOperationException("The row of " + subtype + " was not created");
        return new { grid = grid.EntityId, blocks = grid.BlocksCount };
    }
}
