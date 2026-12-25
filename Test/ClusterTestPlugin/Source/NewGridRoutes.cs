using System;
using System.Linq;
using ClusterPlugin;
using HarmonyLib;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
using VRage;
using VRage.Game;
using VRage.Network;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>
/// SE-3170 rig (Test/new_grid_scenario.py). <c>POST /new-grid-raze?grid=&amp;x=&amp;y=&amp;z=</c> removes a block the way a
/// grinder's last hit does. <c>POST /new-grid-station?grid=</c> makes a ship a station the way the terminal's button
/// does, so it carries the game's flag for unsupported stations. <c>POST /new-grid-lose-flag</c>: from then on the parts
/// split off such a station on this node lose the flag, as a world's plugin can do it. <c>POST /new-grid-plates?body=</c>: steel plates into the body's suit.
/// <c>POST /new-grid-push?grids=&amp;mps=</c>: down, away from the station. <c>GET /new-grid-list</c>: every grid with its physics.
/// </summary>
internal static class NewGridRoutes
{
    private static readonly Action<MyCubeGrid, bool> SetUnsupported = AccessTools.MethodDelegate<
        Action<MyCubeGrid, bool>
    >(AccessTools.PropertySetter(typeof(MyCubeGrid), nameof(MyCubeGrid.IsUnsupportedStation)));
    private static bool patched;

    public static void Register()
    {
        TestRoutes.Add(
            "POST",
            "/new-grid-raze",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                var at = new Vector3I(
                    (int)TestRoutes.Double(context, "x"),
                    (int)TestRoutes.Double(context, "y"),
                    (int)TestRoutes.Double(context, "z")
                );
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
                        bool present = grid.GetCubeBlock(at) != null;
                        grid.RazeBlock(at);
                        return new { present };
                    })
                );
            }
        );
        TestRoutes.Add(
            "POST",
            "/new-grid-station",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => ToStation(id)));
            }
        );
        TestRoutes.Add(
            "POST",
            "/new-grid-push",
            context =>
            {
                long[] ids = TestRoutes
                    .Query(context, "grids")
                    .Split(',')
                    .Select(long.Parse)
                    .ToArray();
                float mps = (float)TestRoutes.Double(context, "mps");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        foreach (long id in ids)
                            MyEntities.GetEntityById(id).Physics.LinearVelocity = new Vector3(
                                0,
                                -mps,
                                0
                            );
                        return new { pushed = ids.Length };
                    })
                );
            }
        );
        TestRoutes.Add(
            "POST",
            "/new-grid-plates",
            context =>
            {
                long id = TestRoutes.Long(context, "body");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        new
                        {
                            given = MyEntityExtensions
                                .GetInventory(MyEntities.GetEntityById(id))
                                .AddItems(
                                    100,
                                    new MyObjectBuilder_Component { SubtypeName = "SteelPlate" }
                                ),
                        }
                    )
                );
            }
        );
        TestRoutes.Add(
            "POST",
            "/new-grid-lose-flag",
            context => TestRoutes.Json(context, 200, TestRoutes.OnGameThread(LoseFlag))
        );
        TestRoutes.Add(
            "GET",
            "/new-grid-list",
            context =>
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        MyEntities
                            .GetEntities()
                            .OfType<MyCubeGrid>()
                            .Where(grid => !grid.MarkedForClose)
                            .Select(grid => new
                            {
                                id = grid.EntityId,
                                blocks = grid.BlocksCount,
                                first = grid.CubeBlocks.FirstOrDefault()?.Position.ToString(),
                                ghost = GhostGrids.IsGhost(grid),
                                isStatic = grid.IsStatic,
                                flagged = grid.IsUnsupportedStation,
                                physics = grid.Physics != null,
                            })
                            .ToArray()
                    )
                )
        );
    }

    private static object LoseFlag()
    {
        if (!patched)
        {
            new Harmony("ClusterTestPlugin.NewGrid").Patch(
                AccessTools.Method(typeof(MyCubeGrid), "CreateGridForSplit"),
                postfix: new HarmonyMethod(typeof(NewGridRoutes), nameof(PartIsNoStation))
            );
            patched = true;
        }
        return new { patched };
    }

    private static object ToStation(long id)
    {
        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
        grid.Physics.ClearSpeed();
        MyMultiplayer.RaiseEvent(grid, x => x.ConvertToStatic);
        return new { grid.IsStatic, flagged = grid.IsUnsupportedStation };
    }

    private static void PartIsNoStation(MyCubeGrid originalGrid, MyCubeGrid __result)
    {
        if (__result is { IsUnsupportedStation: true } && originalGrid.IsStatic)
            SetUnsupported(__result, false);
    }
}
