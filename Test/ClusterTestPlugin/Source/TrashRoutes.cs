using System;
using System.Globalization;
using System.Linq;
using ClusterPlugin;
using Sandbox.Game.Entities;
using Sandbox.Game.SessionComponents;

namespace ClusterTestPlugin;

/// <summary>Routes of <see cref="TrashTestHarness"/>: trash probes and fixture grids.</summary>
internal static class TrashRoutes
{
    public static void Register()
    {
        TestRoutes.Add(
            "POST",
            "/trash-test-removal",
            context =>
            {
                long id = TestRoutes.Long(context, "entityId");
                string phase = TestRoutes.Query(context, "phase");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
                        if (phase == "arrival")
                            MySessionComponentTrashPatch.ProtectArrivals(new[] { id }, 2);
                        bool eligible = CleanupGroup.CanTrash(grid, null);
                        if (phase != "observe")
                        {
                            grid.MarkAsTrash();
                            MySessionComponentTrash.RemoveGrid(grid);
                        }
                        return new
                        {
                            eligible,
                            marked = grid.MarkedAsTrash,
                            closed = grid.MarkedForClose,
                        };
                    })
                );
            }
        );
        // POST /trash-test-spawn?x=&y=&z=[&builtBy=][&static=][&blocks=][&spin=rad/s][&npc=true][&owner=identity id][&cargoOwner=true][&mesKey=true][&batteries=N][&charge=MWh][&batteriesOff=true][&encounter=id, -1 = new][&mesSpawn=identifier:group]
        TestRoutes.Add(
            "POST",
            "/trash-test-spawn",
            context =>
            {
                double x = TestRoutes.Double(context, "x");
                double y = TestRoutes.Double(context, "y");
                double z = TestRoutes.Double(context, "z");
                long builtBy = long.TryParse(
                    context.Request.QueryString["builtBy"],
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out long parsedBuiltBy
                )
                    ? parsedBuiltBy
                    : 0;
                bool isStatic =
                    bool.TryParse(context.Request.QueryString["static"], out bool parsedStatic)
                    && parsedStatic;
                int blocks = int.TryParse(
                    context.Request.QueryString["blocks"],
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out int parsedBlocks
                )
                    ? parsedBlocks
                    : 1;
                double spin = double.TryParse(
                    context.Request.QueryString["spin"],
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out double parsedSpin
                )
                    ? parsedSpin
                    : 0;
                bool npc =
                    bool.TryParse(context.Request.QueryString["npc"], out bool parsedNpc)
                    && parsedNpc;
                long owner = long.TryParse(
                    context.Request.QueryString["owner"],
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out long parsedOwner
                )
                    ? parsedOwner
                    : 0;
                bool mesKey =
                    bool.TryParse(context.Request.QueryString["mesKey"], out bool parsedMesKey)
                    && parsedMesKey;
                int batteries = int.TryParse(
                    context.Request.QueryString["batteries"],
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out int parsedBatteries
                )
                    ? parsedBatteries
                    : 0;
                double charge = double.TryParse(
                    context.Request.QueryString["charge"],
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out double parsedCharge
                )
                    ? parsedCharge
                    : -1;
                bool batteriesOff =
                    bool.TryParse(context.Request.QueryString["batteriesOff"], out bool parsedOff)
                    && parsedOff;
                long encounter = long.TryParse(
                    context.Request.QueryString["encounter"],
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out long parsedEncounter
                )
                    ? parsedEncounter
                    : 0;
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        TrashTestHarness.Spawn(
                            x,
                            y,
                            z,
                            builtBy,
                            isStatic,
                            blocks,
                            spin,
                            npc,
                            owner,
                            mesKey,
                            batteries,
                            charge,
                            batteriesOff,
                            encounter,
                            cargoOwner: bool.TryParse(
                                context.Request.QueryString["cargoOwner"],
                                out bool cargoOwner
                            ) && cargoOwner,
                            mesSpawn: context.Request.QueryString["mesSpawn"]
                        )
                    )
                );
            }
        );
        // POST /npc-encounter-test?min=x,y,z&max=x,y,z[&limit=] - SE-2130: what a plugin on this node hears from the
        // encounter slots: the count in the box, and with a limit the answer to a request for one more place.
        TestRoutes.Add(
            "POST",
            "/npc-encounter-test",
            context =>
            {
                double[] box =
                [
                    .. $"{TestRoutes.Query(context, "min")},{TestRoutes.Query(context, "max")}"
                        .Split(',')
                        .Select(side => double.Parse(side, CultureInfo.InvariantCulture)),
                ];
                var count =
                    (Func<double[], int>)
                        AppDomain.CurrentDomain.GetData("CometWorks.Cluster.NpcEncounters.v1");
                var reserve =
                    (Func<double[], int, System.Threading.Tasks.Task<int>>)
                        AppDomain.CurrentDomain.GetData(
                            "CometWorks.Cluster.NpcEncounters.Reserve.v1"
                        );
                int? granted = int.TryParse(context.Request.QueryString["limit"], out int limit)
                    ? reserve(box, limit).GetAwaiter().GetResult()
                    : null;
                TestRoutes.Json(context, 200, new { count = count(box), granted });
            }
        );
        // POST /kept-grids-test?source=&grids=1,2 - SE-2130, World Authority: what a plugin with contracts of its own does.
        TestRoutes.Add(
            "POST",
            "/kept-grids-test",
            context =>
            {
                var keep =
                    (Action<string, long[]>)
                        AppDomain.CurrentDomain.GetData("CometWorks.Cluster.KeptGrids.v1");
                keep(
                    TestRoutes.Query(context, "source"),
                    [
                        .. TestRoutes
                            .Query(context, "grids")
                            .Split(',')
                            .Select(id => long.Parse(id, CultureInfo.InvariantCulture)),
                    ]
                );
                TestRoutes.Json(context, 200, new { });
            }
        );
        // POST /encounter-test-timer?encounter=&minutes= - SE-2152: the minutes left on a global encounter's vanilla
        // removal timer.
        TestRoutes.Add(
            "POST",
            "/encounter-test-timer",
            context =>
            {
                long encounter = TestRoutes.Long(context, "encounter");
                int minutes = int.Parse(
                    TestRoutes.Query(context, "minutes"),
                    CultureInfo.InvariantCulture
                );
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        TrashTestHarness.SetEncounterTimer(encounter, minutes)
                    )
                );
            }
        );
        // POST /test-close-entity?entity= - P1-MEM-05: destroy a bridging entity so a partition becomes
        // splittable with no member moving.
        TestRoutes.Add(
            "POST",
            "/test-close-entity",
            context =>
            {
                long entity = long.Parse(
                    TestRoutes.Query(context, "entity"),
                    CultureInfo.InvariantCulture
                );
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => TrashTestHarness.CloseEntity(entity))
                );
            }
        );
        // POST /test-remove-block?entity= - SE1-0086: remove a block from its grid (Trade Lanes registry removal)
        TestRoutes.Add(
            "POST",
            "/test-remove-block",
            context =>
            {
                long entity = long.Parse(
                    TestRoutes.Query(context, "entity"),
                    CultureInfo.InvariantCulture
                );
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => TrashTestHarness.RemoveBlock(entity))
                );
            }
        );
        // GET /trash-test-close?x=&y=&z=
        TestRoutes.Add(
            "GET",
            "/trash-test-close",
            context =>
            {
                double x = TestRoutes.Double(context, "x");
                double y = TestRoutes.Double(context, "y");
                double z = TestRoutes.Double(context, "z");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => TrashTestHarness.Close(x, y, z))
                );
            }
        );
        // GET /trash-test-state?entityId=
        TestRoutes.Add(
            "GET",
            "/trash-test-state",
            context =>
            {
                long entity = TestRoutes.Long(context, "entityId");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => TrashTestHarness.State(entity))
                );
            }
        );
    }
}
