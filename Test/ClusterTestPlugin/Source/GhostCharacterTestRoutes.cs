using System;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.World;
using VRage;
using VRage.Game;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>
/// SE-3032 test seam (ghost_characters_scenario.py): a station of one cockpit on an armor block, on request with a
/// character no player has in the seat. The Registry's body reports know only players, so nothing but the seat itself
/// can tell another node of that pilot.
/// </summary>
internal static class GhostCharacterTestRoutes
{
    public static void Register()
    {
        // POST /ghost-character-test-seat?x=&y=&z=[&npc=true] -> {grid, block, pilot (0: empty seat)}
        TestRoutes.Add(
            "POST",
            "/ghost-character-test-seat",
            context =>
            {
                Vector3D at = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                bool npc = TestRoutes.Query(context, "npc", "false") == "true";
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Spawn(at, npc)));
            }
        );
        // POST /ghost-character-test-sit?block=[&client=] -> {pilot}: the client's body takes the seat; without a client the seat is emptied.
        TestRoutes.Add(
            "POST",
            "/ghost-character-test-sit",
            context =>
            {
                bool leave = string.IsNullOrEmpty(TestRoutes.Query(context, "client", ""));
                ulong client = leave ? 0 : (ulong)TestRoutes.Long(context, "client");
                long block = TestRoutes.Long(context, "block");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var seat = (MyCockpit)MyEntities.GetEntityById(block);
                        if (leave)
                            seat.RemovePilot();
                        else
                            seat.AttachPilot(
                                MySession
                                    .Static.Players.GetOnlinePlayers()
                                    .First(player => player.Id.SteamId == client)
                                    .Character,
                                0
                            );
                        return new { pilot = seat.Pilot?.EntityId ?? 0 };
                    })
                );
            }
        );
        // POST /ghost-character-test-crowd?x=&y=&z=&count= -> {characters}: bodies nobody plays, 2 m apart along x.
        TestRoutes.Add(
            "POST",
            "/ghost-character-test-crowd",
            context =>
            {
                Vector3D at = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                int count = (int)TestRoutes.Long(context, "count");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        new
                        {
                            characters = Enumerable
                                .Range(0, count)
                                .Select(i => Body(at + new Vector3D(2 * i, 0, 0)).EntityId)
                                .ToArray(),
                        }
                    )
                );
            }
        );
        // DELETE /ghost-character-test-crowd?ids=id,id: closes them.
        TestRoutes.Add(
            "DELETE",
            "/ghost-character-test-crowd",
            context =>
            {
                long[] ids = TestRoutes
                    .Query(context, "ids")
                    .Split(',')
                    .Select(long.Parse)
                    .ToArray();
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        foreach (long id in ids)
                            MyEntities.GetEntityById(id)?.Close();
                        return new { closed = ids.Length };
                    })
                );
            }
        );
    }

    internal static MyCharacter Body(Vector3D at) =>
        MyCharacter.CreateCharacter(
            MatrixD.CreateTranslation(at),
            Vector3.Zero,
            "ghost-character-npc",
            null,
            null,
            null,
            findNearPos: false,
            useInventory: false
        );

    private static object Spawn(Vector3D at, bool npc)
    {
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
        builder.DisplayName = "ghost-character-seat";
        builder.CubeBlocks.Add(
            MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeBlock>(
                "LargeBlockArmorBlock"
            )
        );
        var seat = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_Cockpit>(
            "OpenCockpitLarge"
        );
        seat.Min = new SerializableVector3I(0, 1, 0);
        builder.CubeBlocks.Add(seat);
        MyCubeGrid grid =
            MyEntities.CreateFromObjectBuilderAndAdd(builder, fadeIn: false) as MyCubeGrid
            ?? throw new InvalidOperationException("Could not spawn the seat");
        MyCockpit block = grid.GetFirstBlockOfType<MyCockpit>();
        MyCharacter pilot = null;
        if (npc)
        {
            pilot = Body(block.WorldMatrix.Translation);
            block.AttachPilot(pilot, 0, storeOriginalPilotWorld: false, calledFromInit: true);
        }
        return new
        {
            grid = grid.EntityId,
            block = block.EntityId,
            pilot = pilot?.EntityId ?? 0,
        };
    }
}
