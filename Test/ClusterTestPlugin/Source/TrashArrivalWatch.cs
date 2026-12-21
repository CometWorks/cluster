using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ClusterPlugin;
using Sandbox.Game.Entities;

namespace ClusterTestPlugin;

/// <summary>
/// SE-2961: what the trash would decide about a unit's grids in the frames after they start on this node. A rotor base
/// whose head is not attached yet reads as a lone grid, and vanilla trash removed one 1.34 s after it entered. Every
/// frame from the first one a grid of a watched unit is simulated here (no ghost), <see cref="CleanupGroup.CanTrash"/>
/// is asked for it, as the trash sweep asks.
///
///   POST /trash-test-arrival-watch?units=ID,ID[&amp;frames=300]   arm the watch (frames per grid)
///   GET  /trash-test-arrival-watch                              per grid: its unit, frames watched, frames the trash
///                                                               could take it (eligible), frames it stood alone (single),
///                                                               the first eligible frame (-1 none), and now: eligible,
///                                                               grace
/// </summary>
internal static class TrashArrivalWatch
{
    private sealed class Watch
    {
        public long Unit;
        public int Frames;
        public int Eligible;
        public int Single;
        public int FirstEligible = -1;
    }

    private static readonly object Gate = new();
    private static long[] m_units = [];
    private static readonly Dictionary<long, Watch> Watched = new();
    private static int m_limit;

    public static void Register()
    {
        TestRoutes.Add(
            "POST",
            "/trash-test-arrival-watch",
            context =>
            {
                long[] units = TestRoutes
                    .Query(context, "units")
                    .Split(',')
                    .Select(id => long.Parse(id, CultureInfo.InvariantCulture))
                    .ToArray();
                int frames = int.Parse(
                    TestRoutes.Query(context, "frames", "300"),
                    CultureInfo.InvariantCulture
                );
                lock (Gate)
                {
                    m_units = units;
                    Watched.Clear();
                    m_limit = frames;
                }
                TestRoutes.Json(context, 200, new { watching = units, frames });
            }
        );
        TestRoutes.Add(
            "GET",
            "/trash-test-arrival-watch",
            context =>
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        lock (Gate)
                            return Watched
                                .Select(pair =>
                                {
                                    MyCubeGrid grid = Real(pair.Key);
                                    return new
                                    {
                                        grid = pair.Key,
                                        unit = pair.Value.Unit,
                                        frames = pair.Value.Frames,
                                        eligible = pair.Value.Eligible,
                                        single = pair.Value.Single,
                                        firstEligible = pair.Value.FirstEligible,
                                        present = grid != null,
                                        eligibleNow = grid != null
                                            && CleanupGroup.CanTrash(grid, null),
                                        graceNow = MySessionComponentTrashPatch.InImportGrace(
                                            pair.Key
                                        ),
                                    };
                                })
                                .ToArray();
                    })
                )
        );
    }

    private static MyCubeGrid Real(long id) =>
        MyEntities.GetEntityById(id)
            is MyCubeGrid { InScene: true, Closed: false, MarkedForClose: false } grid
        && !GhostGrids.IsGhost(grid)
            ? grid
            : null;

    /// <summary>Game thread, every frame.</summary>
    public static void Update()
    {
        lock (Gate)
            foreach (long unit in m_units)
            foreach (long id in UnitService.GridIdsOf(unit).Append(unit).Distinct())
            {
                if (Real(id) is not { } grid)
                    continue;
                if (!Watched.TryGetValue(id, out Watch watch))
                    Watched[id] = watch = new Watch { Unit = unit };
                if (watch.Frames >= m_limit)
                    continue;
                if (CleanupGroup.Single(grid))
                    watch.Single++;
                if (CleanupGroup.CanTrash(grid, null))
                {
                    if (watch.FirstEligible < 0)
                        watch.FirstEligible = watch.Frames;
                    watch.Eligible++;
                }
                watch.Frames++;
            }
    }
}
