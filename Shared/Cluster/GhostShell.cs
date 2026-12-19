using System.Collections.Generic;
using System.Linq;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-2849: the outer shell of a grid, the detail a ghost has beyond weapon range. A block is in the shell when one of
/// its cells touches a cell that open space reaches from outside the grid's box; rooms closed off inside the hull do
/// not count as outside. Blocks are taken as filling their whole box, so a slope or a window counts as solid.
/// </summary>
internal static class GhostShell
{
    /// <summary>The blocks of <paramref name="blocks"/> in the shell, in their order.</summary>
    /// <param name="cells">The cells each block fills, inclusive bounds.</param>
    internal static List<T> Filter<T>(
        IReadOnlyList<T> blocks,
        IReadOnlyList<(Vector3I Min, Vector3I Max)> cells
    )
    {
        if (blocks.Count == 0)
            return new List<T>();
        Vector3I min = cells[0].Min,
            max = cells[0].Max;
        foreach ((Vector3I lo, Vector3I hi) in cells)
        {
            min = Vector3I.Min(min, lo);
            max = Vector3I.Max(max, hi);
        }
        // One free layer around the box, so the flood starts outside and wraps the whole hull.
        min -= Vector3I.One;
        max += Vector3I.One;
        Vector3I size = max - min + Vector3I.One;
        int Index(Vector3I p) => ((p.X - min.X) * size.Y + (p.Y - min.Y)) * size.Z + (p.Z - min.Z);
        bool[] solid = new bool[size.X * size.Y * size.Z];
        foreach ((Vector3I lo, Vector3I hi) in cells)
            for (int x = lo.X; x <= hi.X; x++)
            for (int y = lo.Y; y <= hi.Y; y++)
            for (int z = lo.Z; z <= hi.Z; z++)
                solid[Index(new Vector3I(x, y, z))] = true;
        bool[] outside = new bool[solid.Length];
        Stack<Vector3I> open = new Stack<Vector3I>();
        open.Push(min);
        outside[Index(min)] = true;
        while (open.Count > 0)
        {
            Vector3I p = open.Pop();
            foreach (Vector3I step in Base6Directions.IntDirections)
            {
                Vector3I q = p + step;
                if (
                    q.X < min.X
                    || q.Y < min.Y
                    || q.Z < min.Z
                    || q.X > max.X
                    || q.Y > max.Y
                    || q.Z > max.Z
                )
                    continue;
                int i = Index(q);
                if (outside[i] || solid[i])
                    continue;
                outside[i] = true;
                open.Push(q);
            }
        }
        List<T> shell = new List<T>();
        for (int b = 0; b < blocks.Count; b++)
        {
            (Vector3I lo, Vector3I hi) = cells[b];
            if (Touches(lo, hi, outside, Index))
                shell.Add(blocks[b]);
        }
        return shell;
    }

    private static bool Touches(
        Vector3I lo,
        Vector3I hi,
        bool[] outside,
        System.Func<Vector3I, int> index
    )
    {
        for (int x = lo.X; x <= hi.X; x++)
        for (int y = lo.Y; y <= hi.Y; y++)
        for (int z = lo.Z; z <= hi.Z; z++)
            foreach (Vector3I step in Base6Directions.IntDirections)
                if (outside[index(new Vector3I(x, y, z) + step)])
                    return true;
        return false;
    }
}
