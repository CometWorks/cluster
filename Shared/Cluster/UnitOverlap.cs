using System;
using System.Collections.Generic;
using System.Linq;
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
/// a pad shares a cell with a block without touching it. So for two grids at rest relative to each other the caller
/// counts only a full armor cube inside a full armor cube (<c>cubesOnly</c>), which is never a way to park. A ship at
/// speed inside any block's cell is held all the same: the cost is a takeover a moment later.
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

        /// <summary>The cell range of every block, and whether it is a full armor cube.</summary>
        public IEnumerable<(Vector3I Min, Vector3I Max, bool Cube)> Blocks;

        /// <summary><see cref="Empty"/>, <see cref="Block"/> or <see cref="Cube"/> for a cell.</summary>
        public Func<Vector3I, int> At;
    }

    /// <summary>
    /// The cells of one grid that reach into the other deeper than <paramref name="tolerance"/> (meters), and the
    /// deepest reach found. The grid with the smaller cells is sampled against the other; grids of one cell size are
    /// sampled both ways, since a corner of either can be the only point inside the other.
    /// </summary>
    internal static (int Cells, float Depth) Test(Body a, Body b, float tolerance, bool cubesOnly)
    {
        if (a.CellSize > b.CellSize)
            (a, b) = (b, a);
        (int cells, float depth) = Reach(a, b, tolerance, cubesOnly);
        if (a.CellSize == b.CellSize)
        {
            (int more, float deeper) = Reach(b, a, tolerance, cubesOnly);
            cells += more;
            depth = Math.Max(depth, deeper);
        }
        return (cells, depth);
    }

    private static (int Cells, float Depth) Reach(
        Body from,
        Body into,
        float tolerance,
        bool cubesOnly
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
        foreach (
            (Vector3I min, Vector3I max, _) in cubesOnly
                ? from.Blocks.Where(block => block.Cube)
                : from.Blocks
        )
            for (int i = min.X; i <= max.X; i++)
            for (int j = min.Y; j <= max.Y; j++)
            for (int k = min.Z; k <= max.Z; k++)
            {
                Vector3D center =
                    Vector3D.Transform(new Vector3D(i, j, k) * from.CellSize, local) * scale;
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
                    deepest = Math.Max(
                        deepest,
                        (float)((0.5 - off) * into.CellSize)
                            + (point == 8 ? from.CellSize / 2 : pull)
                    );
                }
                if (deepest < 0)
                    continue;
                cells++;
                depth = Math.Max(depth, deepest);
            }
        return (cells, depth);
    }
}
