using System;
using System.Linq;
using ClusterPlugin;

namespace ClusterTestPlugin;

/// <summary>
/// SE-2483: the per-grid cost and bridge slots as the Octahedron plugin reads them, through the AppDomain, with no
/// reference to the cluster assembly.
/// </summary>
internal static class GridCostRoutes
{
    private const string GridCostSlot = "CometWorks.Cluster.GridCost.v1";
    private const string BridgesSlot = "CometWorks.Cluster.Bridges.v1";

    public static void Register()
    {
        // GET /test-grid-cost?entities=a,b - each entity's cost from the slot, and the bridge members.
        TestRoutes.Add(
            "GET",
            "/test-grid-cost",
            context =>
            {
                long[] entities = (context.Request.QueryString["entities"] ?? "")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(long.Parse)
                    .ToArray();
                var cost = AppDomain.CurrentDomain.GetData(GridCostSlot) as Func<long, double>;
                var bridges = AppDomain.CurrentDomain.GetData(BridgesSlot) as Func<long[]>;
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        new
                        {
                            published = cost != null && bridges != null,
                            cost = entities.ToDictionary(x => x.ToString(), x => cost?.Invoke(x)),
                            bridges = bridges?.Invoke(),
                        }
                    )
                );
            }
        );
        // GET /test-grid-ticks?grid= - the SimCostTicks of a grid and of its blocks by type, and whether the timing
        // wrappers are on: where a grid's update time is charged.
        TestRoutes.Add(
            "GET",
            "/test-grid-ticks",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        Sandbox.Game.Entities.MyEntities.TryGetEntityById(
                            id,
                            out VRage.Game.Entity.MyEntity entity
                        );
                        var grid = entity as Sandbox.Game.Entities.MyCubeGrid;
                        object enabled = typeof(ClusterPlugin.MyEntitySeams)
                            .Assembly.GetType("ClusterPlugin.MyEntitySimCostPatch")
                            ?.GetField(
                                "m_enabled",
                                System.Reflection.BindingFlags.NonPublic
                                    | System.Reflection.BindingFlags.Static
                            )
                            ?.GetValue(null);
                        return new
                        {
                            enabled,
                            grid = grid == null ? (long?)null : grid.SimCostTicks,
                            blocks = grid
                                ?.GetFatBlocks()
                                .GroupBy(b => b.GetType().Name)
                                .ToDictionary(g => g.Key, g => g.Sum(b => b.SimCostTicks)),
                        };
                    })
                );
            }
        );
    }
}
