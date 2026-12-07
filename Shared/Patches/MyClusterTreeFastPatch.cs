using System.Diagnostics;
using System.Globalization;
using ClusterPlugin;
using HarmonyLib;
using Sandbox.Game.Entities;
using VRage.Game.Entity;
using VRage.Utils;
using VRageMath;
using VRageMath.Spatial;

namespace Shared.Patches;

/// <summary>
/// SE-2505 (physics.fastSoloCluster): a fast member leaving its Havok cluster moves into a cluster of its own instead
/// of reordering the clusters around it (FastClusterMove). Inert for bodies that are not fast or stay in their cluster:
/// one dictionary lookup only when a body's box has left its cluster's box.
/// </summary>
[HarmonyPatch(typeof(MyClusterTree), nameof(MyClusterTree.MoveObject))]
public static class MyClusterTreeFastPatch
{
    [HarmonyPrefix]
    private static bool Prefix(MyClusterTree __instance, ulong id, BoundingBoxD aabb)
    {
        if (
            !ClusterConfig.GetBool("physics.fastSoloCluster")
            || !FastClusterMove.TryMoveAlone(__instance, id, aabb, IsFastBody, out int left)
        )
            return true;
        if (left > 0)
            MyLog.Default?.WriteLine(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "[ClusterPlugin] fast_cluster_solo object={0} at {1:F0},{2:F0},{3:F0}: left its Havok cluster alone,"
                        + " {4} bodies stay in place (vanilla would reorder them)",
                    id,
                    aabb.Center.X,
                    aabb.Center.Y,
                    aabb.Center.Z,
                    left
                )
            );
        return false;
    }

    /// <summary>The fast tracker knows top-level grids; a cluster object may be a subpart's or a detector's body.</summary>
    private static bool IsFastBody(long entityId) =>
        FastClusterMove.IsFast(
            MyEntities.TryGetEntityById(entityId, out MyEntity entity)
                ? entity.GetTopMostParent().EntityId
                : entityId
        );
}

/// <summary>
/// SE-2505: one log line per Havok cluster reorder that removes and re-adds at least <see cref="LogMoved"/> objects
/// (a reorder wakes every body it moves): the cost the live Moon node paid on each lane departure, now visible.
/// </summary>
[HarmonyPatch(typeof(MyClusterTree), nameof(MyClusterTree.ReorderClusters))]
public static class ClusterReorderLogPatch
{
    private const int LogMoved = 50;

    [System.ThreadStatic]
    private static int t_depth,
        t_moved;

    [System.ThreadStatic]
    private static long t_start;

    internal static void CountMove()
    {
        if (t_depth > 0)
            t_moved++;
    }

    [HarmonyPrefix]
    private static void Prefix()
    {
        if (t_depth++ != 0)
            return;
        t_moved = 0;
        t_start = Stopwatch.GetTimestamp();
    }

    [HarmonyFinalizer]
    private static void Finalizer()
    {
        if (t_depth == 0 || --t_depth != 0 || t_moved < LogMoved)
            return;
        MyLog.Default?.WriteLine(
            string.Format(
                CultureInfo.InvariantCulture,
                "[ClusterPlugin] cluster_reorder moved={0} ms={1:F1}",
                t_moved,
                (Stopwatch.GetTimestamp() - t_start) * 1000.0 / Stopwatch.Frequency
            )
        );
    }
}

[HarmonyPatch(typeof(MyClusterTree), "AddObjectToCluster")]
public static class ClusterReorderMovePatch
{
    [HarmonyPrefix]
    private static void Prefix() => ClusterReorderLogPatch.CountMove();
}
