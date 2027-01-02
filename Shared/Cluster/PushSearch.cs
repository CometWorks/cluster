using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-3484: the shortest straight way on which a unit gets clear of the grids it is in (GhostGrids.PushOut.cs). Runs on
/// a worker thread with a copy of the cells. Each grid is in one of two roles:
///
/// - a ghost the unit is in now has no body: the unit passes through it, and only the end has to be clear of it;
/// - every other grid stays clear all along the way. One the unit touches already (it lies on it) may share no more
///   cells with it than at the start.
///
/// A safe zone keeps the grids it holds, and no grid goes into one from outside or deeper into one it is partly in
/// (<see cref="ZoneLimit"/>).
///
/// No game types, so Test/GhostGrids checks it without the game.
/// </summary>
internal sealed class PushSearch
{
    internal const double Step = 0.5;
    internal const double Reach = 30;

    /// <summary>A search that takes longer finds no way.</summary>
    private const int LimitMs = 5000;

    internal sealed record Obstacle(
        UnitOverlap.Body Body,
        BoundingBoxD Box,
        bool Ghost,
        long Id = 0
    );

    /// <summary><see cref="Meters"/> is 0 when there is no way.</summary>
    internal record struct Result(Vector3D Way, double Meters, int Tests, long Ms);

    /// <summary>A safe zone: a sphere, or a turned box when <see cref="Radius"/> is 0.</summary>
    internal readonly record struct Zone(MatrixD World, Vector3D Half, double Radius);

    private readonly Obstacle[] m_unit;
    private readonly Obstacle[] m_others;
    private readonly (long Id, Zone Zone)[] m_zones;
    private readonly Dictionary<long, (Zone Zone, ZoneLimit[] Limits)> m_limits = new();
    private (MatrixD World, Vector3D[] Points)[] m_outlines;
    private readonly List<Vector3D> m_ways;
    private readonly float m_tolerance;
    private int m_tests;

    internal PushSearch(
        IEnumerable<Obstacle> unit,
        IEnumerable<Obstacle> others,
        IEnumerable<(long Id, Zone Zone)> zones,
        IEnumerable<Vector3D> ways,
        float tolerance
    )
    {
        m_unit = unit.ToArray();
        m_others = others.ToArray();
        m_zones = zones.ToArray();
        m_ways = ways.ToList();
        m_tolerance = tolerance;
    }

    /// <summary>After <see cref="Run"/>: the ghosts the unit is in.</summary>
    internal long[] In { get; private set; } = [];

    internal Result Run()
    {
        Stopwatch watch = Stopwatch.StartNew();
        // Here and not on the game thread, which only copies the blocks.
        foreach (Obstacle[] grids in new[] { m_unit, m_others })
            for (int i = 0; i < grids.Length; i++)
                grids[i] = grids[i] with { Body = Indexed(grids[i].Body) };
        m_outlines = m_unit.Select(grid => (grid.Body.World, Outline(grid.Body))).ToArray();
        int[] before = m_others
            .Select(other => Shared(other, Vector3D.Zero, int.MaxValue))
            .ToArray();
        In = m_others.Where((other, i) => other.Ghost && before[i] > 0).Select(o => o.Id).ToArray();
        for (double meters = Step; meters <= Reach; meters += Step)
        for (int i = 0; i < m_ways.Count; )
        {
            if (watch.ElapsedMilliseconds > LimitMs)
                return new Result(default, 0, m_tests, watch.ElapsedMilliseconds);
            Vector3D way = m_ways[i];
            switch (Look(way * meters, before))
            {
                case Place.Clear:
                    return new Result(way, meters, m_tests, watch.ElapsedMilliseconds);
                case Place.Closed:
                    m_ways.RemoveAt(i);
                    break;
                default:
                    i++;
                    break;
            }
        }
        return new Result(default, 0, m_tests, watch.ElapsedMilliseconds);
    }

    private enum Place
    {
        Inside,
        Clear,
        Closed,
    }

    private Place Look(Vector3D by, int[] before)
    {
        if (ZoneInTheWay(m_zones, by, 0))
            return Place.Closed;
        bool inside = false;
        for (int i = 0; i < m_others.Length; i++)
        {
            bool passes = m_others[i].Ghost && before[i] > 0;
            // Nothing to learn from a second grid it passes through.
            if (passes && inside)
                continue;
            int most = passes ? 0 : before[i];
            if (Shared(m_others[i], by, most) <= most)
                continue;
            if (!passes)
                return Place.Closed;
            inside = true;
        }
        return inside ? Place.Inside : Place.Clear;
    }

    /// <summary>Whether a zone forbids the unit to be moved by <paramref name="by"/> from where the search found it. The
    /// slide asks again on its way, for zones that are new or changed, once <see cref="Run"/> is done.
    /// <paramref name="slack"/>: the meters a slide may be off the way.</summary>
    internal bool ZoneInTheWay(IEnumerable<(long Id, Zone Zone)> zones, Vector3D by, double slack)
    {
        foreach ((long id, Zone zone) in zones)
        {
            if (!m_limits.TryGetValue(id, out var known) || known.Zone != zone)
                m_limits[id] = known = (
                    zone,
                    m_outlines
                        .Select(grid => new ZoneLimit(zone, grid.World, grid.Points))
                        .ToArray()
                );
            foreach (ZoneLimit limit in known.Limits)
                if (limit.Forbids(by, slack))
                    return true;
        }
        return false;
    }

    /// <summary>Corners of blocks, in the world, that have the hull of the whole grid: of each column of cells the
    /// first and the last one.</summary>
    private static Vector3D[] Outline(UnitOverlap.Body body)
    {
        Dictionary<(int, int), (int Min, int Max)> columns = new();
        foreach ((Vector3I min, Vector3I max, _) in body.Blocks)
            for (int x = min.X; x <= max.X; x++)
            for (int y = min.Y; y <= max.Y; y++)
                columns[(x, y)] = columns.TryGetValue((x, y), out var z)
                    ? (Math.Min(z.Min, min.Z), Math.Max(z.Max, max.Z))
                    : (min.Z, max.Z);
        HashSet<Vector3D> corners = new();
        foreach (((int x, int y), (int min, int max)) in columns)
            for (int i = 0; i < 8; i++)
                corners.Add(
                    new Vector3D(
                        x + ((i & 1) == 0 ? -0.5 : 0.5),
                        y + ((i & 2) == 0 ? -0.5 : 0.5),
                        (i & 4) == 0 ? min - 0.5 : max + 0.5
                    )
                );
        return corners
            .Select(corner => Vector3D.Transform(corner * body.CellSize, body.World))
            .ToArray();
    }

    /// <summary>The cells of the unit moved by <paramref name="by"/> that reach into the other grid; stops counting
    /// above <paramref name="most"/>.</summary>
    private int Shared(Obstacle other, Vector3D by, int most)
    {
        int cells = 0;
        foreach (Obstacle grid in m_unit)
        {
            if (!grid.Box.Translate(by).Intersects(other.Box))
                continue;
            MatrixD world = grid.Body.World;
            world.Translation += by;
            m_tests++;
            cells += UnitOverlap
                .Test(Moved(grid.Body, world), other.Body, m_tolerance, cubesOnly: false)
                .Cells;
            if (cells > most)
                break;
        }
        return cells;
    }

    private static UnitOverlap.Body Moved(
        UnitOverlap.Body body,
        MatrixD world,
        Func<Vector3I, int> at = null
    ) =>
        new()
        {
            World = world,
            CellSize = body.CellSize,
            Min = body.Min,
            Max = body.Max,
            Count = body.Count,
            Blocks = body.Blocks,
            At = at ?? body.At,
        };

    private static UnitOverlap.Body Indexed(UnitOverlap.Body body)
    {
        HashSet<Vector3I> cells = new();
        foreach ((Vector3I min, Vector3I max, _) in body.Blocks)
            for (int x = min.X; x <= max.X; x++)
            for (int y = min.Y; y <= max.Y; y++)
            for (int z = min.Z; z <= max.Z; z++)
                cells.Add(new Vector3I(x, y, z));
        return Moved(
            body,
            body.World,
            cell => cells.Contains(cell) ? UnitOverlap.Block : UnitOverlap.Empty
        );
    }

    /// <summary>What one safe zone allows one grid. A zone is convex, so on a straight way a grid that left it or went
    /// deeper into it doesn't get better by going on.</summary>
    private sealed class ZoneLimit
    {
        /// <summary>Kept to the zone's edge, on either side.</summary>
        private const double Margin = 0.25;

        private readonly Zone m_zone;

        // In this frame the grid is the points, and the zone sits at the origin.
        private readonly MatrixD m_frame;
        private readonly Vector3D[] m_points;
        private readonly BoundingBoxD m_box;
        private readonly bool m_held;
        private readonly double m_limit;

        internal ZoneLimit(Zone zone, MatrixD grid, Vector3D[] points)
        {
            m_zone = zone;
            // A sphere has no axes of its own: with the grid's the box around the grid is tight.
            m_frame = MatrixD.Transpose((zone.Radius > 0 ? grid : zone.World).GetOrientation());
            m_points = points
                .Select(point => Vector3D.TransformNormal(point - zone.World.Translation, m_frame))
                .ToArray();
            m_box = BoundingBoxD.CreateFromPoints(m_points);
            double outside = Outside(Vector3D.Zero);
            m_held = outside <= 0;
            m_limit = m_held ? Math.Max(outside, -Margin) : Math.Min(Gap(Vector3D.Zero), Margin);
        }

        internal bool Forbids(Vector3D by, double slack)
        {
            by = Vector3D.TransformNormal(by, m_frame);
            slack += 0.001;
            return m_held ? Outside(by) > m_limit + slack : Gap(by) < m_limit - slack;
        }

        /// <summary>How far the grid reaches out of the zone; not above 0 when the zone holds all of it.</summary>
        private double Outside(Vector3D by)
        {
            if (m_zone.Radius > 0)
                return Math.Sqrt(m_points.Max(point => (point + by).LengthSquared()))
                    - m_zone.Radius;
            Vector3D over = Vector3D.Max(m_box.Max + by, -(m_box.Min + by)) - m_zone.Half;
            return over.Max();
        }

        /// <summary>The meters between the grid's box and the zone; below 0 how deep they are in each other.</summary>
        private double Gap(Vector3D by)
        {
            Vector3D apart = Vector3D.Abs(m_box.Center + by) - m_box.HalfExtents;
            if (m_zone.Radius <= 0)
                apart -= m_zone.Half;
            return Vector3D.Max(apart, Vector3D.Zero).Length()
                + Math.Min(apart.Max(), 0)
                - m_zone.Radius;
        }
    }
}
