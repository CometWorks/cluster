using System;
using System.Collections.Generic;
using System.Linq;
using ClusterPlugin;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using VRage.Voxels;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>
/// The rock under a ship at the frames in which this node starts and stops simulating it, for the flip of a mining ship.
/// Every frame: with drill set, a ship simulated here has the topmost layer of the box that still holds rock cut away
/// every that many frames, as a miner digs down until its node stops at T and goes on where the target starts. In the
/// first frame the ship is simulated here and the first it no longer is, the rock cells of every layer are counted.
///
///   POST /voxel-flip-test-watch?grid=&amp;storage=&amp;x=&amp;y=&amp;z=&amp;side=&amp;layers=[&amp;drill=FRAMES]
///        the box: side x layers x side voxels from (x,y,z); the top layer is the highest y
///   GET  /voxel-flip-test-watch   the events (start or stop, wall ms, rock per layer from the top, position, blocks),
///                                 the way since the start here and now, the blocks now, and
///                                 beside an asteroid the most rock cells the box held in one frame since the start
/// </summary>
internal static class VoxelFlipWatch
{
    private static long m_grid;
    private static string m_storage;
    private static Vector3I m_min;
    private static Vector3I m_max;
    private static int m_drill;
    private static int m_frame;
    private static bool m_live;
    private static int m_cuts;
    private static Vector3D m_from;
    private static Vector3D m_last;
    private static double m_farthest;
    private static float m_fastest;
    private static int m_mostRock;
    private static readonly List<object> Events = new();

    public static void Register()
    {
        TestRoutes.Add(
            "POST",
            "/voxel-flip-test-watch",
            context =>
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        int Number(string name, string missing = null) =>
                            int.Parse(TestRoutes.Query(context, name, missing));
                        m_storage = TestRoutes.Query(context, "storage");
                        m_min = new Vector3I(Number("x"), Number("y"), Number("z"));
                        int side = Number("side");
                        m_max = m_min + new Vector3I(side, Number("layers"), side) - 1;
                        m_drill = Number("drill", "0");
                        m_grid = TestRoutes.Long(context, "grid");
                        Events.Clear();
                        (m_live, m_cuts, m_frame) = (false, 0, 0);
                        return (object)new { watching = m_grid };
                    })
                )
        );
        TestRoutes.Add(
            "GET",
            "/voxel-flip-test-watch",
            context =>
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        (object)
                            new
                            {
                                live = m_live,
                                events = Events.ToArray(),
                                cuts = m_cuts,
                                farthest = m_farthest,
                                fastest = m_fastest,
                                mostRock = m_mostRock,
                                moved = Real() is { } grid
                                    ? Vector3D.Distance(grid.PositionComp.GetPosition(), m_from)
                                    : -1,
                                blocks = Real()?.BlocksCount ?? 0,
                                rock = m_grid == 0 ? null : Rock(),
                            }
                    )
                )
        );
    }

    private static MyCubeGrid Real() =>
        MyEntities.GetEntityById(m_grid)
            is MyCubeGrid { InScene: true, Closed: false, MarkedForClose: false } grid
        && !GhostGrids.IsGhost(grid)
            ? grid
            : null;

    private static MyVoxelBase Voxel() =>
        MySession.Static.VoxelMaps.TryGetVoxelMapByName(m_storage);

    /// <summary>Rock cells (more than half full) per layer, from the top.</summary>
    private static int[] Rock()
    {
        int[] rock = new int[m_max.Y - m_min.Y + 1];
        // An asteroid may not have been generated here yet.
        if (Voxel()?.Storage is not { } storage)
            return rock;
        MyStorageData data = new(MyStorageDataTypeFlags.Content);
        data.Resize(m_min, m_max);
        storage.ReadRange(data, MyStorageDataTypeFlags.Content, 0, m_min, m_max);
        Vector3I size = m_max - m_min + 1;
        for (int z = 0; z < size.Z; z++)
        for (int y = 0; y < size.Y; y++)
        for (int x = 0; x < size.X; x++)
        {
            Vector3I at = new(x, y, z);
            if (data.Content(ref at) > 127)
                rock[size.Y - 1 - y]++;
        }
        return rock;
    }

    /// <summary>Game thread, every frame.</summary>
    public static void Update()
    {
        if (m_grid == 0 || MySession.Static?.Ready != true)
            return;
        MyCubeGrid grid = Real();
        if (grid != null != m_live)
        {
            m_live = grid != null;
            Vector3D at = grid?.PositionComp.GetPosition() ?? m_last;
            Events.Add(
                new
                {
                    kind = m_live ? "start" : "stop",
                    ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    rock = Rock(),
                    speed = grid?.Physics?.LinearVelocity.Length() ?? 0,
                    position = new[] { at.X, at.Y, at.Z },
                    blocks = grid?.BlocksCount ?? 0,
                }
            );
            if (m_live)
                (m_from, m_farthest, m_fastest, m_mostRock) = (at, 0, 0, 0);
        }
        if (grid == null)
            return;
        m_last = grid.PositionComp.GetPosition();
        m_farthest = Math.Max(
            m_farthest,
            Vector3D.Distance(grid.PositionComp.GetPosition(), m_from)
        );
        m_fastest = Math.Max(m_fastest, grid.Physics?.LinearVelocity.Length() ?? 0);
        if (Voxel() is MyVoxelMap)
            m_mostRock = Math.Max(m_mostRock, Rock().Sum());
        if (m_drill <= 0 || ++m_frame % m_drill != 0)
            return;
        int layer = Array.FindIndex(Rock(), cells => cells > 0);
        if (layer < 0)
            return;
        Vector3I min = new(m_min.X, m_max.Y - layer, m_min.Z);
        Vector3I max = new(m_max.X, m_max.Y - layer, m_max.Z);
        int count = (max - min + 1).Size;
        Voxel()
            .Storage.WriteRange(
                new MyStorageData(max - min + 1, new byte[count], new byte[count]),
                MyStorageDataTypeFlags.ContentAndMaterial,
                min,
                max
            );
        m_cuts++;
    }
}
