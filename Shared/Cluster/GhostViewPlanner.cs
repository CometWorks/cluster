namespace ClusterPlugin;

/// <summary>
/// SE-3007: what a viewer does with a discovered ghost when a new view of nearby grids arrives. Without the game, so
/// Test/GhostGrids checks it.
/// </summary>
internal static class GhostViewPlanner
{
    internal enum Step
    {
        /// <summary>Nothing changes.</summary>
        Keep,

        /// <summary>Another node owns the grid now: the ghost stays and follows that node's feed. Its content is
        /// compared with the new owner's snapshot afterwards.</summary>
        Repoint,

        /// <summary>The ghost's entity is closed.</summary>
        Drop,
    }

    /// <param name="source">The node the ghost follows.</param>
    /// <param name="viewSource">The owner the view names for the grid, null when the view lacks the grid.</param>
    /// <param name="discovered">A view named the grid before (a ghost the stop at T made has no lease until then).</param>
    /// <param name="idleMs">Time since a view last named the grid.</param>
    /// <param name="keepOnOwnerChange"><c>ghost.keepOnOwnerChange</c> and <c>ghost.keepEntity</c>.</param>
    /// <param name="entityAlive">The ghost has an entity that is not closing.</param>
    internal static Step OnView(
        string source,
        string viewSource,
        bool discovered,
        long idleMs,
        long leaseMs,
        bool keepOnOwnerChange,
        bool entityAlive
    )
    {
        if (viewSource == null)
            return discovered && idleMs >= leaseMs ? Step.Drop : Step.Keep;
        if (viewSource == source)
            return Step.Keep;
        return keepOnOwnerChange && entityAlive ? Step.Repoint : Step.Drop;
    }

    /// <summary>One block of a shell, as the ghost shows it or as the new owner's snapshot has it.</summary>
    internal readonly record struct ShellBlock(long Key, string Type, float Integrity, float Build);

    /// <summary>Why a shell ghost is built again from the new owner's snapshot, null when it shows the same blocks:
    /// the same cells hold the same block types at the same integrity and build level. Settings and colors are not
    /// compared: a shell is shown beyond weapon range, and a plain ghost follows no block changes anyway.</summary>
    internal static string ShellCause(
        System.Collections.Generic.IReadOnlyDictionary<long, ShellBlock> shown,
        System.Collections.Generic.IReadOnlyCollection<ShellBlock> snapshot
    )
    {
        if (shown.Count != snapshot.Count)
            return "block count";
        foreach (ShellBlock block in snapshot)
        {
            if (!shown.TryGetValue(block.Key, out ShellBlock was))
                return "block added";
            if (was.Type != block.Type)
                return "block type";
            if (
                System.Math.Abs(was.Integrity - block.Integrity) > 0.01f
                || System.Math.Abs(was.Build - block.Build) > 0.01f
            )
                return "integrity";
        }
        return null;
    }
}
