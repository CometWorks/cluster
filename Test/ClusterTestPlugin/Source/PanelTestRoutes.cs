using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using SpaceEngineers.Game.EntityComponents.Blocks;
using VRage;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.Entity;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>
/// SE-1133 bench: a block's maintenance panels (LargeCrate). <c>/panel-test?block=</c> reports each panel's live status,
/// whether its saved state is still pending (Deserialize kept the builder, the next-frame update has not applied it) and
/// the Open its component serializes; <c>&amp;open=SUBTYPE</c> (POST) first opens that panel the way a player's toggle
/// does on the server.
/// </summary>
internal static class PanelTestRoutes
{
    public static void Register()
    {
        TestRoutes.Add(
            "*",
            "/panel-test",
            context =>
            {
                long block = TestRoutes.Long(context, "block");
                string open = context.Request.QueryString["open"];
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Panels(block, open)));
            }
        );
        // POST /return-test-text?block=&text= writes a panel's text and the block's custom data.
        TestRoutes.Add(
            "POST",
            "/return-test-text",
            context =>
            {
                long block = TestRoutes.Long(context, "block");
                string text = TestRoutes.Query(context, "text");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var terminal = (MyTerminalBlock)MyEntities.GetEntityById(block);
                        terminal.CustomData = text;
                        (terminal as Sandbox.ModAPI.Ingame.IMyTextSurface)?.WriteText(text);
                        return new { text };
                    })
                );
            }
        );
        // POST /return-test-blocks?grid= removes the block at the grid's far corner and adds armor beside the near one.
        TestRoutes.Add(
            "POST",
            "/return-test-blocks",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
                        int before = grid.BlocksCount;
                        MySlimBlock near = grid.GetCubeBlock(grid.Min);
                        grid.RazeBlock(grid.Max);
                        grid.AddBlock(
                            new MyObjectBuilder_CubeBlock
                            {
                                SubtypeName = "LargeBlockArmorBlock",
                                Min = near.Position - new Vector3I(1, 0, 0),
                                EntityId = MyEntityIdentifier.AllocateId(),
                                Owner = near.OwnerId,
                                BuiltBy = near.BuiltBy,
                            },
                            false
                        );
                        return new { before, after = grid.BlocksCount };
                    })
                );
            }
        );
    }

    private static object Panels(long blockId, string open)
    {
        if (!MyEntities.TryGetEntityById(blockId, out MyEntity entity) || entity.MarkedForClose)
            return new { found = false, panels = Array.Empty<object>() };
        var panels = new List<MyMaintenancePanelComponent>();
        foreach (MyComponentBase component in (MyComponentContainer)entity.Components)
            if (component is MyMaintenancePanelComponent panel)
                panels.Add(panel);
        if (!string.IsNullOrEmpty(open))
        {
            MyMaintenancePanelComponent panel =
                panels.FirstOrDefault(candidate => candidate.SubType.String == open)
                ?? throw new ArgumentException(
                    "No maintenance panel " + open + " on block " + blockId
                );
            panel.OpenCloseToggle();
        }
        return new
        {
            found = true,
            panels = panels
                .Select(panel => new
                {
                    subtype = panel.SubType.String,
                    status = panel.Status.ToString(),
                    pending = panel.m_builderToInitFrom != null,
                    serializedOpen = (
                        (MyObjectBuilder_MaintenancePanelComponent)panel.Serialize()
                    ).Open,
                })
                .ToArray(),
        };
    }
}
