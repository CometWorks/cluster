using System.Collections.Generic;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using SpaceEngineers.Game.EntityComponents.Blocks;
using VRage;
using VRage.Game;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>SE-3398 (body_alone_scenario.py): a large ship with broadcast controllers and antennas. The game took seconds to
/// build one, since each controller looked up all antennas again with every block.</summary>
internal static class AntennaShipRoutes
{
    public static void Register()
    {
        // POST /antenna-ship-spawn?x=&y=&z=&blocks=&controllers=&antennas=&name= -> {grid, blocks, ms}
        TestRoutes.Add(
            "POST",
            "/antenna-ship-spawn",
            context =>
            {
                Vector3D at = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                int blocks = (int)TestRoutes.Double(context, "blocks");
                int controllers = (int)TestRoutes.Double(context, "controllers");
                int antennas = (int)TestRoutes.Double(context, "antennas");
                string name = TestRoutes.Query(context, "name", "antenna-ship");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => Spawn(at, blocks, controllers, antennas, name))
                );
            }
        );
        // GET /antenna-ship-state?grid= -> {found: [antennas each controller knows]}
        TestRoutes.Add(
            "GET",
            "/antenna-ship-state",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        new
                        {
                            found = ((MyCubeGrid)MyEntities.GetEntityById(id))
                                .GetFatBlocks()
                                .Select(block =>
                                    block.Components.TryGet(
                                        out MyChatBroadcastEntityComponent controller
                                    )
                                        ? controller
                                        : null
                                )
                                .Where(controller => controller != null)
                                .Select(controller => controller.m_antennas.Count)
                                .ToArray(),
                        }
                    )
                );
            }
        );
    }

    private static object Spawn(Vector3D at, int blocks, int controllers, int antennas, string name)
    {
        var builder = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeGrid>();
        builder.GridSizeEnum = MyCubeSize.Large;
        builder.IsStatic = true;
        builder.CreatePhysics = true;
        builder.PersistentFlags =
            MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.CastShadows;
        builder.PositionAndOrientation = new MyPositionAndOrientation(
            at,
            Vector3.Forward,
            Vector3.Up
        );
        builder.DisplayName = name;
        List<MyObjectBuilder_CubeBlock> made = builder.CubeBlocks;
        for (int i = 0; i < blocks; i++)
            made.Add(
                new MyObjectBuilder_CubeBlock
                {
                    SubtypeName = "LargeBlockArmorBlock",
                    Min = new Vector3I(i % 100, 0, i / 100),
                }
            );
        // On top, with room for what is larger than one block.
        for (int i = 0; i < controllers; i++)
            made.Insert(
                0,
                new MyObjectBuilder_BroadcastController
                {
                    SubtypeName = "LargeBlockBroadcastController",
                    Min = new Vector3I(i * 3, 1, 0),
                }
            );
        for (int i = 0; i < antennas; i++)
            made.Insert(
                controllers,
                new MyObjectBuilder_Beacon
                {
                    SubtypeName = "LargeBlockBeacon",
                    Min = new Vector3I(i % 30 * 3, 1, 5 + i / 30 * 5),
                }
            );
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var grid = (MyCubeGrid)MyEntities.CreateFromObjectBuilderAndAdd(builder, false);
        return new
        {
            grid = grid.EntityId,
            blocks = grid.BlocksCount,
            ms = timer.ElapsedMilliseconds,
        };
    }
}
