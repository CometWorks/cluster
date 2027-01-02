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
/// No game types, so Test/GhostGrids checks it without the game.
/// </summary>
internal sealed class PushSearch
{
    internal const double Step = 0.5;
    internal const double Reach = 30;

    /// <summary>A search that takes longer finds no way.</summary>
    private const int LimitMs = 5000;

    internal sealed record Obstacle(UnitOverlap.Body Body, BoundingBoxD Box, bool Ghost);

    /// <summary><see cref="Meters"/> is 0 when there is no way.</summary>
    internal record struct Result(Vector3D Way, double Meters, int Tests, long Ms);

    private readonly Obstacle[] m_unit;
    private readonly Obstacle[] m_others;
    private readonly BoundingBoxD[] m_zones;
    private readonly List<Vector3D> m_ways;
    private readonly float m_tolerance;
    private int m_tests;

    internal PushSearch(
        IEnumerable<Obstacle> unit,
        IEnumerable<Obstacle> others,
        IEnumerable<BoundingBoxD> zones,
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

    internal Result Run()
    {
        Stopwatch watch = Stopwatch.StartNew();
        // Here and not on the game thread, which only copies the blocks.
        foreach (Obstacle[] grids in new[] { m_unit, m_others })
            for (int i = 0; i < grids.Length; i++)
                grids[i] = grids[i] with { Body = Indexed(grids[i].Body) };
        int[] before = m_others
            .Select(other => Shared(other, Vector3D.Zero, int.MaxValue))
            .ToArray();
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
        foreach (BoundingBoxD zone in m_zones)
            if (m_unit.Any(grid => grid.Box.Translate(by).Intersects(zone)))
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
}
