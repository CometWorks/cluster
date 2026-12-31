using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.World;

namespace ClusterPlugin;

/// <summary>Cleanup can take one complete physical group, including all of its logical and mechanical subgroups.</summary>
internal static class CleanupGroup
{
    /// <summary>
    /// SE-1711: a server plugin's say on grids that no owner, block or player nearby protects, such as an armor-only
    /// ship that waits in a shipyard for the player who paid for it. A <c>Func&lt;long, bool&gt;</c> of a grid's id in
    /// the AppDomain, true: no cleanup takes the grid, nor what is attached to it. Asked on the game thread for grids
    /// that are due only.
    /// </summary>
    internal const string InUseSlot = "CometWorks.Cluster.GridInUse.v1";

    private static bool m_inUseFailed;

    internal static bool InUse(MyCubeGrid grid)
    {
        if (AppDomain.CurrentDomain.GetData(InUseSlot) is not Func<long, bool> inUse)
            return false;
        try
        {
            bool kept = inUse(grid.EntityId);
            m_inUseFailed = false;
            return kept;
        }
        catch (Exception error)
        {
            // A removal can't be undone, so the grid stays
            if (!m_inUseFailed)
                Console.WriteLine("[ClusterPlugin] " + InUseSlot + " threw: " + error);
            m_inUseFailed = true;
            return true;
        }
    }

    private sealed class LooseHead
    {
        public readonly double Since = ClusterRuntime.LocalMilliseconds;
        public double? FirstRemoval;
    }

    // Loaded loose parts have no detach event. Start their grace on first observation.
    // Key by block so that a grid split cannot transfer an expired timer to a new head.
    private static readonly ConditionalWeakTable<MyAttachableTopBlockBase, LooseHead> Loose = new();

    internal static void Detached(MyAttachableTopBlockBase top) =>
        Loose.AddOrUpdate(top, new LooseHead());

    private static bool Settling(MyAttachableTopBlockBase top, bool removingAssembly = false)
    {
        var head = Loose.GetOrCreateValue(top);
        double now = ClusterRuntime.LocalMilliseconds;
        // A player can keep a loose assembly nearby past its detach grace. Give
        // them one reconnect window when vanilla first tries to remove it.
        if (removingAssembly)
            head.FirstRemoval ??= now;
        return now - (head.FirstRemoval ?? head.Since)
            < ClusterConfig.GetInt("cleanup.looseHeadGraceSeconds") * 1000d;
    }

    // Vanilla can mark a single grid and close it later. Outside the world bounds
    // RemoveGrid closes the physical group, so check that whole set before allowing it.
    internal static bool CanTrash(MyCubeGrid grid, bool? outside)
    {
        if (!ClusterRuntime.IsClustered)
            return true;
        // A ghost is another node's grid shown here (SE-2849): only its source may trash it.
        if (GhostGrids.IsGhost(grid))
            return false;
        if (grid is not { InScene: true, Closed: false, MarkedForClose: false })
            return false;
        if (outside ?? !MySession.IsInsideWorld(grid.PositionComp.GetPosition()))
            return MyCubeGridGroups.Static is { } trees
                && Whole(trees.Physical.GetGroupNodes(grid), outside: true);
        // A unit's grids that just started here may not have their mechanical links yet (SE-2961).
        return !MySessionComponentTrashPatch.InImportGrace(grid.EntityId)
            // Not asked in vanilla's pass over all grids (outside null), only when it removes one
            && !(outside == false && InUse(grid))
            && Single(grid, removingAssembly: outside == false && grid.BlocksCount > 1);
    }

    internal static bool Single(MyCubeGrid grid, bool removingAssembly = false) =>
        grid is { Closed: false, MarkedForClose: false, InScene: true }
        && MyCubeGridGroups.Static is { } trees
        && trees.Logical.GetGroup(grid)?.Nodes.Count == 1
        && trees.Physical.GetGroup(grid)?.Nodes.Count == 1
        && trees.Mechanical.GetGroup(grid)?.Nodes.Count == 1
        && !HasProtectedHead(grid, removingAssembly);

    private static bool HasProtectedHead(MyCubeGrid grid, bool removingAssembly)
    {
        bool settling = false;
        foreach (var top in grid.GetFatBlocks<MyAttachableTopBlockBase>())
        {
            if (top.Stator != null)
                return true;
            // Start every loose head's timer on the same pass.
            settling |= Settling(top, removingAssembly);
        }
        return settling;
    }

    // Octahedron stores the mechanical group. It cannot take a docked neighbor with it.
    internal static bool ForHangar(IReadOnlyList<MyCubeGrid> group) =>
        Whole(group)
        && MyCubeGridGroups.Static.Logical.GetGroup(group[0]).Nodes.Count == group.Count
        && MyCubeGridGroups.Static.Mechanical.GetGroup(group[0]).Nodes.Count == group.Count;

    internal static bool Whole(IReadOnlyList<MyCubeGrid> group, bool outside = false)
    {
        if (!outside && group.Count == 1)
            return Single(group[0]);
        if (group.Count == 0 || MyCubeGridGroups.Static is not { } trees)
            return false;
        var physical = trees.Physical.GetGroup(group[0]);
        if (physical?.Nodes.Count != group.Count)
            return false;
        var members = new HashSet<MyCubeGrid>(group);
        if (members.Count != group.Count || physical.Nodes.Any(n => !members.Contains(n.NodeData)))
            return false;

        // A connector joins logical groups but leaves the mechanical groups separate.
        // Landing gear can join only the physical group. Check each subgroup once.
        var checkedGroups = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (MyCubeGrid grid in group)
        {
            var logical = trees.Logical.GetGroup(grid);
            var mechanical = trees.Mechanical.GetGroup(grid);
            if (
                !grid.InScene
                || grid.Closed
                || grid.MarkedForClose
                || logical == null
                || mechanical == null
                || (
                    checkedGroups.Add(logical)
                    && logical.Nodes.Any(n => !members.Contains(n.NodeData))
                )
                || (
                    checkedGroups.Add(mechanical)
                    && mechanical.Nodes.Any(n => !members.Contains(n.NodeData))
                )
            )
                return false;
            foreach (var top in grid.GetFatBlocks<MyAttachableTopBlockBase>())
                if (
                    top.Stator is { } stator
                        ? !members.Contains(stator.CubeGrid)
                            || trees.Logical.GetGroup(stator.CubeGrid) != logical
                        : !outside && Settling(top)
                )
                    return false;
        }
        return true;
    }
}
