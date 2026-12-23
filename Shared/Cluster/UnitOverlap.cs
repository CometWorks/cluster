using System;
using System.Collections.Generic;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-3029: whether the blocks of two grids interpenetrate, for the node that is about to make a unit physical next to
/// the grids it simulates. A ship taken over while it sat inside another one was torn apart with it in 0.1 s.
///
/// A grid is its occupied cells. A cell of one grid reaches into the other when one of nine points of it (the center
/// and the corners, pulled in by the tolerance) lies in an occupied cell of the other. Two cubes that overlap by more
/// than the tolerance on every axis have such a point; cubes that touch, or sink a few centimeters into each other as
/// a landing gear on a pad does, have none.
///
/// Cells are cubes, blocks often are not: a rover on a ramp, a ship parked beside a thin wall or a sloped hull lying on
/// a pad shares a cell with a block without touching it. So for two grids at rest relative to each other the cells
/// only say which blocks to look at: the caller asks for the cells found (<c>found</c>) and tests the shapes of
/// their blocks (GhostGrids.ShapeOverlap). <c>cubesOnly</c> counts only a full armor cube inside a full armor cube,
/// which is never a way to park: what decides at rest with the shape test off. A ship at speed inside any block's
/// cell is held all the same: the cost is a takeover a moment later.
///
/// No game types, so Test/GhostGrids checks it without the game.
/// </summary>
internal static class UnitOverlap
{
    internal const int Empty = 0;
    internal const int Block = 1;

    /// <summary>A full armor cube: its cell is solid all through.</summary>
    internal const int Cube = 2;

    /// <summary>A grid as the test reads it. Cell <c>c</c> is the cube of <see cref="CellSize"/> around
    /// <c>c * CellSize</c> in the grid's frame.</summary>
    internal sealed class Body
    {
        public MatrixD World;
        public float CellSize;
        public Vector3I Min;
        public Vector3I Max;

        /// <summary>The number of blocks, or 0 when unknown: with it a small grid next to a big one is tested by the
        /// big one's cells around it and not by all its blocks.</summary>
        public int Count;

        /// <summary>The cell range of every block, and whether it is a full armor cube.</summary>
        public IEnumerable<(Vector3I Min, Vector3I Max, bool Cube)> Blocks;

        /// <summary><see cref="Empty"/>, <see cref="Block"/> or <see cref="Cube"/> for a cell.</summary>
        public Func<Vector3I, int> At;
    }

    /// <summary>
    /// The cells of one grid that reach into the other deeper than <paramref name="tolerance"/> (meters), and the
    /// deepest reach found. The grid with the smaller cells is sampled against the other; grids of one cell size are
    /// sampled both ways, since a corner of either can be the only point inside the other. <paramref name="found"/>
    /// takes the cells of <paramref name="a"/> that are part of it.
    /// </summary>
    internal static (int Cells, float Depth) Test(
        Body a,
        Body b,
        float tolerance,
        bool cubesOnly,
        ICollection<Vector3I> found = null
    )
    {
        bool swapped = a.CellSize > b.CellSize;
        if (swapped)
            (a, b) = (b, a);
        (int cells, float depth) = Reach(
            a,
            b,
            tolerance,
            cubesOnly,
            swapped ? null : found,
            swapped ? found : null
        );
        if (a.CellSize == b.CellSize)
        {
            (int more, float deeper) = Reach(b, a, tolerance, cubesOnly, null, found);
            cells += more;
            depth = Math.Max(depth, deeper);
        }
        return (cells, depth);
    }

    /// <summary>The cells of <paramref name="from"/> to sample: those of its blocks, or when the other grid's box
    /// covers fewer cells than it has blocks, the occupied cells in that box.</summary>
    private static IEnumerable<Vector3I> Cells(Body from, Body into, bool cubesOnly)
    {
        if (from.Count > 0)
        {
            // The other grid's box, a cell wider, in the cells of `from`.
            MatrixD local = into.World * MatrixD.Invert(from.World);
            BoundingBoxD box = new BoundingBoxD(
                ((Vector3D)into.Min - 1.5) * into.CellSize,
                ((Vector3D)into.Max + 1.5) * into.CellSize
            ).TransformFast(local);
            Vector3I low = Vector3I.Max(Vector3I.Floor(box.Min / from.CellSize), from.Min);
            Vector3I high = Vector3I.Min(Vector3I.Ceiling(box.Max / from.CellSize), from.Max);
            Vector3I size = high - low + 1;
            if (size.X <= 0 || size.Y <= 0 || size.Z <= 0)
                yield break;
            if ((long)size.X * size.Y * size.Z < from.Count)
            {
                int wanted = cubesOnly ? Cube : Block;
                for (int i = low.X; i <= high.X; i++)
                for (int j = low.Y; j <= high.Y; j++)
                for (int k = low.Z; k <= high.Z; k++)
                    if (from.At(new Vector3I(i, j, k)) >= wanted)
                        yield return new Vector3I(i, j, k);
                yield break;
            }
        }
        foreach ((Vector3I min, Vector3I max, bool cube) in from.Blocks)
        {
            if (cubesOnly && !cube)
                continue;
            for (int i = min.X; i <= max.X; i++)
            for (int j = min.Y; j <= max.Y; j++)
            for (int k = min.Z; k <= max.Z; k++)
                yield return new Vector3I(i, j, k);
        }
    }

    private static (int Cells, float Depth) Reach(
        Body from,
        Body into,
        float tolerance,
        bool cubesOnly,
        ICollection<Vector3I> foundFrom,
        ICollection<Vector3I> foundInto
    )
    {
        // Everything below is in the cells of `into`.
        double scale = 1.0 / into.CellSize;
        float pull = Math.Min(tolerance, from.CellSize / 2);
        // A cell smaller than twice the tolerance has only its center to offer: the rest of the tolerance is taken
        // off the other cell's faces.
        double inside = 0.5 - (tolerance - pull) * scale;
        if (inside < 0)
            return (0, 0);
        MatrixD local = from.World * MatrixD.Invert(into.World);
        double corner = from.CellSize / 2 - pull;
        Vector3D x = Vector3D.TransformNormal(new Vector3D(corner, 0, 0), local) * scale;
        Vector3D y = Vector3D.TransformNormal(new Vector3D(0, corner, 0), local) * scale;
        Vector3D z = Vector3D.TransformNormal(new Vector3D(0, 0, corner), local) * scale;
        Vector3D low = (Vector3D)into.Min - 1;
        Vector3D high = (Vector3D)into.Max + 1;
        int wanted = cubesOnly ? Cube : Block;
        int cells = 0;
        float depth = 0;
        foreach (Vector3I sampled in Cells(from, into, cubesOnly))
        {
            Vector3D center = Vector3D.Transform((Vector3D)sampled * from.CellSize, local) * scale;
            // Outside the other grid's cell range: the common case, and the oriented box filter.
            if (
                center.X < low.X
                || center.Y < low.Y
                || center.Z < low.Z
                || center.X > high.X
                || center.Y > high.Y
                || center.Z > high.Z
            )
                continue;
            float deepest = -1;
            for (int point = 0; point < 9; point++)
            {
                Vector3D at =
                    point == 8
                        ? center
                        : center
                            + ((point & 1) == 0 ? -x : x)
                            + ((point & 2) == 0 ? -y : y)
                            + ((point & 4) == 0 ? -z : z);
                Vector3I cell = Vector3I.Round(at);
                double off = (at - (Vector3D)cell).AbsMax();
                if (off > inside || into.At(cell) < wanted)
                    continue;
                foundInto?.Add(cell);
                deepest = Math.Max(
                    deepest,
                    (float)((0.5 - off) * into.CellSize) + (point == 8 ? from.CellSize / 2 : pull)
                );
            }
            if (deepest < 0)
                continue;
            foundFrom?.Add(sampled);
            cells++;
            depth = Math.Max(depth, deepest);
        }
        return (cells, depth);
    }
}
