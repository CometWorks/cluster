using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Havok;
using Sandbox.Definitions;
using Sandbox.Game.Entities.Cube;
using Shared.Tools;
using VRage.Game;
using VRage.Utils;
using VRageMath;

namespace Shared.Patches;

/// <summary>
/// SE-2906: live nodes died with SIGSEGV on the game thread in Havok's HkWorld_GetPenetrationsShape. In every kept
/// core the query's list shape holds a convex hull without vertices (null vertex pointer, -inf bounds), and Havok
/// reads the hull's first vertex. The blocks are plain armor (small light armor cube and slope, large heavy armor
/// slope 2x1 base). Their placement check, MyCubeGrid.TestBlockPlacementArea, builds the hull from the block's cube
/// topology with the static MyCubeBlockCollector.AddConvexShape right before the query. Why Havok now and then
/// returns a hull without vertices from the same fixed vertex table is not known.
///
/// This postfix looks at the hulls that call appended. When one is empty it logs the block, builds the block's hulls
/// once more, and when the second try is empty as well it puts a box of the block's cell in their place, so the
/// placement is still tested against something of the right size. CLUSTER_EMPTY_HULL_FIX=0 turns it off.
///
/// References: each hull comes with one reference, its creator's, and nothing else holds it yet. The postfix drops
/// that reference of every hull it takes out of the list, which frees them, and the shapes it puts in come with one
/// creator's reference each, as the game's hulls do. What happens to them later is the caller's business either
/// way: the game's list shape leaves that reference alone (its hulls leak, with or without this patch), and with
/// Bugfixes' PlacementTestShapeLeakPatch the list shape takes it over and frees them.
///
/// The instance overload, which builds grid bodies, is left alone: no core shows it, it runs for every block of
/// every grid body built, and its shapes come with ShapeInfos entries that a replacement would have to keep in step.
/// </summary>
[HarmonyPatch]
public static class EmptyPlacementHullPatch
{
    /// <summary>Empty hulls seen, and how each case ended.</summary>
    internal static long Seen,
        Rebuilt,
        Boxed;

    /// <summary>The line of the last case, written to the log or held back (for tests).</summary>
    internal static string LastLine;

    private static readonly object LogLock = new();
    private static LogGate m_logGate = new(1000);

    [ThreadStatic]
    private static bool m_rebuilding;

    [ThreadStatic]
    private static List<HkShape> m_scratch;

    internal static readonly bool Enabled =
        Environment.GetEnvironmentVariable("CLUSTER_EMPTY_HULL_FIX") != "0";

    private static bool Prepare() => Enabled;

    private static MethodBase TargetMethod() =>
        AccessTools.Method(
            typeof(MyCubeBlockCollector),
            nameof(MyCubeBlockCollector.AddConvexShape),
            new[]
            {
                typeof(Vector3I),
                typeof(Vector3I),
                typeof(MyCubeBlockDefinition),
                typeof(MyBlockOrientation),
                typeof(float),
                typeof(List<HkShape>),
            }
        );

    [HarmonyPrefix]
    private static void Prefix(List<HkShape> shapes, out int __state) =>
        __state = shapes?.Count ?? 0;

    [HarmonyPostfix]
    private static void Postfix(
        Vector3I min,
        MyCubeBlockDefinition def,
        MyBlockOrientation orientation,
        float gridSize,
        List<HkShape> shapes,
        int __state
    )
    {
        if (m_rebuilding)
            return;
        for (int i = __state; i < shapes.Count; i++)
            if (IsEmptyHull(shapes[i]))
            {
                Replace(min, def, orientation, gridSize, shapes, __state, i);
                return;
            }
    }

    private static void Replace(
        Vector3I min,
        MyCubeBlockDefinition def,
        MyBlockOrientation orientation,
        float gridSize,
        List<HkShape> shapes,
        int first,
        int empty
    )
    {
        int added = shapes.Count - first;
        int vertices = ((HkConvexVerticesShape)shapes[empty]).VertexCount;

        List<HkShape> rebuilt = m_scratch ??= new List<HkShape>();
        rebuilt.Clear();
        m_rebuilding = true;
        try
        {
            // Max plays no part in the hull: the game builds it for the cell at min
            MyCubeBlockCollector.AddConvexShape(min, min, def, orientation, gridSize, rebuilt);
        }
        finally
        {
            m_rebuilding = false;
        }
        bool usable = rebuilt.Count > 0 && !rebuilt.Exists(IsEmptyHull);

        Release(shapes, first);
        if (usable)
            shapes.AddRange(rebuilt);
        else
        {
            Release(rebuilt, 0);
            shapes.Add(CellBox(min, gridSize));
        }
        rebuilt.Clear();

        long seen = Interlocked.Increment(ref Seen);
        Interlocked.Increment(ref usable ? ref Rebuilt : ref Boxed);
        string line =
            $"[ClusterPlugin] SE-2906: placement hull {empty - first + 1} of {added} of {def.Id} is empty: topology {def.CubeDefinition.CubeTopology}, orientation {orientation.Forward}/{orientation.Up}, grid size {gridSize}, {vertices} vertices; "
            + (
                usable
                    ? "built again"
                    : "the hull built again is empty too, a box of the block's cell is tested instead"
            )
            + $" (case {seen})";
        lock (LogLock)
        {
            LastLine = line;
            if (m_logGate.Pass(Environment.TickCount64, out int held))
                MyLog.Default?.WriteLine(
                    held > 0 ? $"{line}, {held} more since the last line" : line
                );
        }
    }

    /// <summary>Drops the creator's reference of the shapes from index first on and takes them off the list.</summary>
    private static void Release(List<HkShape> shapes, int first)
    {
        for (int i = first; i < shapes.Count; i++)
            shapes[i].RemoveReference();
        shapes.RemoveRange(first, shapes.Count - first);
    }

    /// <summary>A convex hull without vertices, or with a bounding box that is not a box (the crashed nodes' hulls
    /// had -inf half extents).</summary>
    internal static bool IsEmptyHull(HkShape shape)
    {
        if (!shape.IsValid || shape.ShapeType != HkShapeType.ConvexVertices)
            return false;
        if (((HkConvexVerticesShape)shape).VertexCount == 0)
            return true;
        shape.GetLocalAABB(0f, out Vector4 min, out Vector4 max);
        return !(min.X <= max.X && min.Y <= max.Y && min.Z <= max.Z)
            || !float.IsFinite(min.X + min.Y + min.Z + max.X + max.Y + max.Z);
    }

    /// <summary>The cell at min as a box, where the hull would be.</summary>
    private static HkShape CellBox(Vector3I min, float gridSize)
    {
        var box = new HkBoxShape(new Vector3(gridSize / 2f));
        if (min == Vector3I.Zero)
            return box;
        return new HkConvexTranslateShape(box, min * gridSize, HkReferencePolicy.TakeOwnership);
    }
}
