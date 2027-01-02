using System.Linq;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using Sandbox.ModAPI;
using VRage;
using VRage.Game;
using VRage.ObjectBuilders;
using VRage.Utils;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>SE-3377 (large_move_scenario.py): a base whose projectors hold most of what its state weighs.</summary>
internal static class ProjectorBaseRoutes
{
    public static void Register()
    {
        // POST /projector-base-spawn?x=&y=&z=&blocks=&projectors=&blueprint= -> {grid}: a static base, blueprint blocks in each projector.
        TestRoutes.Add(
            "POST",
            "/projector-base-spawn",
            context =>
            {
                Vector3D at = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                int blocks = (int)TestRoutes.Double(context, "blocks");
                int projectors = (int)TestRoutes.Double(context, "projectors");
                int blueprint = (int)TestRoutes.Double(context, "blueprint");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => Spawn(at, blocks, projectors, blueprint))
                );
            }
        );
        // POST /projector-base-remap?grid=: new ids in the blueprints, as after each build of the grid.
        TestRoutes.Add(
            "POST",
            "/projector-base-remap",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        foreach (
                            MyProjectorBase projector in (
                                (MyCubeGrid)MyEntities.GetEntityById(id)
                            ).GetFatBlocks<MyProjectorBase>()
                        )
                            projector.Remap();
                        return new { };
                    })
                );
            }
        );
        // POST /projector-base-paint?grid=: another color for a container, which no shadow can take in place.
        TestRoutes.Add(
            "POST",
            "/projector-base-paint",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var grid = MyEntities.GetEntityById(id) as MyCubeGrid;
                        bool painted = grid?.Physics is { Enabled: true };
                        if (painted)
                        {
                            MySlimBlock block = grid.GetFatBlocks<MyCargoContainer>()
                                .First()
                                .SlimBlock;
                            float hue = block.ColorMaskHSV.X < 0.5f ? 0.7f : 0.2f;
                            grid.SkinBlocks(
                                block.Position,
                                block.Position,
                                new Vector3(hue, 0.5f, 0.2f),
                                null,
                                false
                            );
                        }
                        return new { painted };
                    })
                );
            }
        );
        // POST /projector-base-damage?grid=&armor=&destroy=: a scratch on a container, and with armor=true on the armor block
        // that has the most left. destroy=true: the armor block with the fewest neighbors is destroyed instead, and
        // never one that holds the grid together.
        TestRoutes.Add(
            "POST",
            "/projector-base-damage",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                bool armor = context.Request.QueryString["armor"] == "true";
                bool destroy = context.Request.QueryString["destroy"] == "true";
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var grid = MyEntities.GetEntityById(id) as MyCubeGrid;
                        bool hit = grid?.Physics is { Enabled: true };
                        if (hit && destroy)
                            grid.GetBlocks()
                                .Where(block => block.FatBlock == null)
                                .OrderBy(block => block.Neighbours.Count)
                                .First(block => !grid.WillRemoveBlockSplitGrid(block))
                                .DoDamage(
                                    1e6f,
                                    MyDamageType.Bullet,
                                    sync: false,
                                    hitInfo: null,
                                    attackerId: 0
                                );
                        else if (hit)
                            Scratch(grid.GetFatBlocks<MyCargoContainer>().First().SlimBlock);
                        if (hit && armor && !destroy)
                            Scratch(
                                grid.GetBlocks()
                                    .Where(block => block.FatBlock == null)
                                    .MaxBy(block => block.Integrity)
                            );
                        return new { hit };
                    })
                );
            }
        );
        // GET /projector-base-state?grid= -> {present, ghost, blocks, scripts, projected}
        TestRoutes.Add(
            "GET",
            "/projector-base-state",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => State(id)));
            }
        );
    }

    private static void Scratch(MySlimBlock block) =>
        block.DoDamage(5f, MyDamageType.Grind, sync: false, hitInfo: null, attackerId: 0);

    private static object Spawn(Vector3D at, int blocks, int projectors, int blueprint)
    {
        var station = new RichTestHarness.GridBuilder("projector-base", at, 0) { IsStatic = true };
        station.Builder.IsUnsupportedStation = true;
        int top = FirstBuildRoutes.Slab(station, blocks, 40, 0);
        for (int x = 0; x < 40; x++)
        for (int z = 0; z < 40; z++)
            station.Armor(x, top, z);
        top++;
        // Something in every state: a script that counts.
        for (int i = 0; i < 3; i++)
            station
                .Add<MyObjectBuilder_MyProgrammableBlock>("LargeProgrammableBlock", 2 * i, top, 0)
                .Program = FirstBuildRoutes.Script;
        for (int i = 0; i < projectors; i++)
        {
            var plan = new RichTestHarness.GridBuilder("projector-plan", Vector3D.Zero, 0);
            FirstBuildRoutes.Slab(plan, blueprint, 40, 0);
            // As much text in a block as a player's blueprint has.
            foreach (var block in plan.Builder.CubeBlocks.OfType<MyObjectBuilder_TerminalBlock>())
            {
                block.CustomName = "Block " + block.Min.X + " " + block.Min.Y + " " + block.Min.Z;
                block.EntityId = MyEntityIdentifier.AllocateId();
            }
            var projector = station.Add<MyObjectBuilder_Projector>("LargeProjector", 3 * i, top, 6);
            projector.ProjectedGrids = [plan.Builder];
            projector.ProjectionOffset = new SerializableVector3I(0, 10 * (i + 1), 0);
            projector.KeepProjection = true;
            projector.Enabled = true;
        }
        return new { grid = station.Build().EntityId };
    }

    private static object State(long id)
    {
        if (MyEntities.GetEntityById(id) is not MyCubeGrid grid)
            return new { present = false };
        return new
        {
            present = true,
            simulates = grid.Physics is { Enabled: true },
            blocks = grid.BlocksCount,
            scripts = grid.GetFatBlocks<MyProgrammableBlock>()
                .Select(block =>
                    int.TryParse(((IMyTerminalBlock)block).CustomData, out int n) ? n : 0
                ),
            projected = grid.GetFatBlocks<MyProjectorBase>()
                .Select(block =>
                    (
                        (MyObjectBuilder_ProjectorBase)block.GetObjectBuilderCubeBlock(true)
                    ).ProjectedGrids?.Sum(plan => plan.CubeBlocks.Count) ?? 0
                ),
        };
    }
}
