using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using VRage.Groups;

namespace ClusterPlugin;

/// <summary>
/// SE-3407, game thread: links between grids in the game's groups (<see cref="MyGroups{TNode,TGroupData}"/>). Both grids
/// of a link hold it under the entity id of the block that made it. A grid that is built again has the same ids. When the
/// closed one still has its links, the new one's take their place in the other grid, and the closed one keeps halves of
/// links. <c>BreakAllLinks</c> then breaks a link of the new grid, and a <c>BreakLink</c> walks into a grid that is back in
/// the pool, a NullReferenceException.
/// </summary>
internal static class GroupLinks
{
    /// <summary>
    /// The grid leaves the scene. The game takes it out of its other groups there, but not out of
    /// <see cref="MyFixedGrids"/>.
    /// </summary>
    internal static void LeftScene(MyCubeGrid grid)
    {
        if (MyFixedGrids.Static is not { } groups || MyEntities.IsClosingAll)
            return;
        try
        {
            Release(groups, grid);
        }
        catch (Exception exception)
        {
            // The sweep of closed grids tries it again.
            GhostGrids.Log("links of grid " + grid.EntityId + " as it leaves: " + exception);
        }
    }

    /// <summary>
    /// A closed grid lets go of its links, and only of those. A link of another grid with the same id stays. False when it
    /// is still there.
    /// </summary>
    internal static bool Release<TNode, TData>(MyGroups<TNode, TData> groups, TNode closed)
        where TNode : class
        where TData : IGroupData<TNode>, new()
    {
        if (groups.GetNode(closed) is not { } node)
            return true;
        try
        {
            foreach (var other in DropTornHalves(node))
                Regroup(groups, other, node);
            groups.BreakAllLinks(closed);
        }
        catch (Exception exception)
        {
            GhostGrids.Log("links of the closed " + closed + ": " + exception);
            Mend(groups);
            groups.BreakAllLinks(closed);
        }
        // One that had no links, or groups that keep single grids.
        if (groups.GetNode(closed) == node)
            groups.TryReleaseNode(node);
        return groups.GetNode(closed) == null;
    }

    /// <summary>
    /// After a change of links that threw: drops every half of a link whose other grid doesn't have it, then splits the
    /// groups that nothing holds together anymore.
    /// </summary>
    internal static void Mend<TNode, TData>(MyGroups<TNode, TData> groups)
        where TNode : class
        where TData : IGroupData<TNode>, new()
    {
        var nodes = groups.m_nodes.Values.ToArray();
        foreach (var node in nodes)
            DropTornHalves(node);
        foreach (var node in nodes)
        foreach (var member in node.Group?.m_members.ToArray() ?? [])
            Regroup(groups, member, node);
    }

    /// <summary>Tests: links that only one of their grids has.</summary>
    internal static int Torn<TNode, TData>(MyGroups<TNode, TData> groups)
        where TNode : class
        where TData : IGroupData<TNode>, new() =>
        groups.m_nodes.Values.Sum(node =>
            node.m_parents.Count(link => !Has(link.Value.m_children, link.Key, node))
            + node.m_children.Count(link => !HasChild(link.Value, link.Key, node))
        );

    private static bool Has<T>(IDictionary<long, T> links, long id, T node)
        where T : class => links.TryGetValue(id, out T held) && held == node;

    /// <summary>
    /// The other end of a link to a child. <c>ReplaceRoot</c> of the physical hierarchy leaves a link as a child on both
    /// ends when two grids are linked twice or docked in a ring.
    /// </summary>
    private static bool HasChild<TNode, TData>(
        MyGroups<TNode, TData>.Node child,
        long id,
        MyGroups<TNode, TData>.Node node
    )
        where TNode : class
        where TData : IGroupData<TNode>, new() =>
        Has(child.m_parents, id, node) || Has(child.m_children, id, node);

    private static List<MyGroups<TNode, TData>.Node> DropTornHalves<TNode, TData>(
        MyGroups<TNode, TData>.Node node
    )
        where TNode : class
        where TData : IGroupData<TNode>, new()
    {
        List<MyGroups<TNode, TData>.Node> others = new();
        foreach (var (id, parent) in node.m_parents.ToArray())
            if (!Has(parent.m_children, id, node) && node.m_parents.Remove(id))
                others.Add(parent);
        foreach (var (id, child) in node.m_children.ToArray())
            if (!HasChild(child, id, node) && node.m_children.Remove(id))
                others.Add(child);
        return others;
    }

    /// <summary>What the game does after it broke a link. The other one can be back in the pool or serve another grid.</summary>
    private static void Regroup<TNode, TData>(
        MyGroups<TNode, TData> groups,
        MyGroups<TNode, TData>.Node other,
        MyGroups<TNode, TData>.Node node
    )
        where TNode : class
        where TData : IGroupData<TNode>, new() =>
        groups.RecalculateConnectivity(other.Group == node.Group ? other : node, node);
}
