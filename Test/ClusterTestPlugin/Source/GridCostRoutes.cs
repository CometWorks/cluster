using System;
using System.Linq;
using ClusterPlugin;
using Sandbox.Game.Entities;
using Sandbox.Game.SessionComponents;
using VRage.Game.ModAPI;

namespace ClusterTestPlugin;

/// <summary>
/// SE-2483: the per-grid cost and bridge slots as the Octahedron plugin reads them, and (SE-2484) the bridge moves and a
/// stand-in for the Octahedron plugin's BeforeBridgeRemove hook, through the AppDomain, with no
/// reference to the cluster assembly.
/// </summary>
internal static class GridCostRoutes
{
    private const string GridCostSlot = "CometWorks.Cluster.GridCost.v1";
    private const string BridgesSlot = "CometWorks.Cluster.Bridges.v1";
    private const string MovesSlot = "CometWorks.Cluster.BridgeMoves.v1";
    private const string BeforeRemoveSlot = "CometWorks.Cluster.BeforeBridgeRemove.v1";

    // SE-2484: the BeforeBridgeRemove calls since the hook was installed: the ids, and whether each grid was still there.
    private static readonly System.Collections.Concurrent.ConcurrentQueue<object> m_removeCalls =
        new();

    public static void Register()
    {
        // A logical link can outlive a physical link. Reproduce that window and
        // ask the game's real trash collector to remove the child.
        TestRoutes.Add(
            "POST",
            "/test-bridge-group",
            context =>
            {
                long parent = TestRoutes.Long(context, "parent");
                long child = TestRoutes.Long(context, "child");
                string action = TestRoutes.Query(context, "action");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var a = (MyCubeGrid)MyEntities.GetEntityById(parent);
                        var b = (MyCubeGrid)MyEntities.GetEntityById(child);
                        var groups = MyCubeGridGroups.Static;
                        switch (action)
                        {
                            case "priority":
                                a.Physics.RigidBody.Deactivate();
                                b.Physics.RigidBody.Activate();
                                break;
                            case "inspect":
                                break;
                            case "outside":
                                MySessionComponentTrash.RemoveGrid(b, isOutsideWorldLimits: true);
                                return (object)
                                    new { closed = a.MarkedForClose && b.MarkedForClose };
                            case "logical":
                                b.MarkAsTrash();
                                groups.CreateLink(GridLinkTypeEnum.Logical, child, a, b);
                                MySessionComponentTrash.RemoveGrid(b);
                                break;
                            case "attach":
                                groups.CreateLink(GridLinkTypeEnum.Physical, child, a, b);
                                groups.CreateLink(GridLinkTypeEnum.Mechanical, child, a, b);
                                break;
                            case "detach":
                                groups.BreakLink(GridLinkTypeEnum.Mechanical, child, a, b);
                                groups.BreakLink(GridLinkTypeEnum.Physical, child, a, b);
                                groups.BreakLink(GridLinkTypeEnum.Logical, child, a, b);
                                break;
                            default:
                                throw new ArgumentException(action);
                        }
                        return new
                        {
                            present = !a.MarkedForClose && !b.MarkedForClose,
                            marked = b.MarkedAsTrash,
                            logical = groups.Logical.GetGroupNodes(a).Count,
                            physical = groups.Physical.GetGroupNodes(a).Count,
                            mechanical = groups.Mechanical.GetGroupNodes(a).Count,
                            whole = CleanupGroup.Whole(groups.Physical.GetGroupNodes(a)),
                            hangar = CleanupGroup.ForHangar(groups.Physical.GetGroupNodes(a)),
                            moves = (
                                AppDomain.CurrentDomain.GetData(MovesSlot) as Func<long[]>
                            )?.Invoke(),
                        };
                    })
                );
            }
        );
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
                var moves = AppDomain.CurrentDomain.GetData(MovesSlot) as Func<long[]>;
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        new
                        {
                            published = cost != null && bridges != null,
                            cost = entities.ToDictionary(x => x.ToString(), x => cost?.Invoke(x)),
                            bridges = bridges?.Invoke(),
                            moves = moves?.Invoke(),
                        }
                    )
                );
            }
        );
        // POST /test-bridge-hook - SE-2484: installs a BeforeBridgeRemove.v1 hook that records its calls, as the Octahedron
        // plugin installs its payment; GET returns the calls.
        TestRoutes.Add(
            "POST",
            "/test-bridge-hook",
            context =>
            {
                AppDomain.CurrentDomain.SetData(
                    BeforeRemoveSlot,
                    (Action<long[]>)(
                        ids =>
                            m_removeCalls.Enqueue(
                                new
                                {
                                    ids,
                                    present = ids.Select(id =>
                                            Sandbox.Game.Entities.MyEntities.TryGetEntityById(
                                                id,
                                                out VRage.Game.Entity.MyEntity entity
                                            ) && !entity.MarkedForClose
                                        )
                                        .ToArray(),
                                }
                            )
                    )
                );
                TestRoutes.Json(context, 200, new { installed = true });
            }
        );
        TestRoutes.Add(
            "GET",
            "/test-bridge-hook",
            context => TestRoutes.Json(context, 200, new { calls = m_removeCalls.ToArray() })
        );
        // POST /test-grid-ticks?grid=&ms= - SE-3363: adds to the SimCostTicks of a grid, as a long time simulated here does.
        TestRoutes.Add(
            "POST",
            "/test-grid-ticks",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                double ms = TestRoutes.Double(context, "ms");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var entity = Sandbox.Game.Entities.MyEntities.GetEntityById(id);
                        long before = entity.SimCostTicks;
                        entity.AddSimCostTicks(
                            (long)(ms / 1000 * System.Diagnostics.Stopwatch.Frequency)
                        );
                        return new
                        {
                            beforeMs = before * 1000.0 / System.Diagnostics.Stopwatch.Frequency,
                        };
                    })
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
