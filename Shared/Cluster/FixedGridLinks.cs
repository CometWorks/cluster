using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using Node = VRage.Groups.MyGroups<
    Sandbox.Game.Entities.MyCubeGrid,
    Sandbox.Engine.Physics.MyFixedGrids.MyFixedGridsGroupData
>.Node;

namespace ClusterPlugin;

/// <summary>
/// SE-3407, game thread: connector links in <see cref="MyFixedGrids"/>, the one list of links that the game doesn't clear when a
/// grid closes. Both grids of a link hold it under the connector's entity id. A grid that is built again has the same ids, so
/// its new link takes the place of the closed grid's in the grid it is docked to, but not in the closed grid itself. The
/// game's <c>BreakAllLinks</c> of the closed grid then breaks half of the new link, and the next change of that group throws
/// a NullReferenceException once a node of it went back to the pool.
/// </summary>
internal static class FixedGridLinks
{
    /// <summary>A closed grid lets go of its links, and only of those. True when nothing of it is left.</summary>
    internal static bool Release(MyCubeGrid closed)
    {
        if (MyFixedGrids.Static?.GetNode(closed) is not { } node)
            return true;
        try
        {
            foreach (Node other in DropTornHalves(node))
                Regroup(other, node);
            MyFixedGrids.Static.BreakAllLinks(closed);
        }
        catch (Exception exception)
        {
            GhostGrids.Log("fixed links of closed grid " + closed.EntityId + ": " + exception);
            Mend();
            MyFixedGrids.Static.BreakAllLinks(closed);
        }
        return MyFixedGrids.Static.GetNode(closed) == null;
    }

    /// <summary>After a change of links that threw: drops every half of a link whose other grid doesn't have it, then splits
    /// the groups that nothing holds together anymore.</summary>
    internal static void Mend()
    {
        Node[] nodes = MyFixedGrids.Static.m_nodes.Values.ToArray();
        foreach (Node node in nodes)
            DropTornHalves(node);
        foreach (Node node in nodes)
        foreach (Node member in node.Group?.m_members.ToArray() ?? [])
            Regroup(member, node);
    }

    /// <summary>Test routes: links that only one of their grids has, or that lead to a grid that is closed.</summary>
    internal static int Torn() =>
        MyFixedGrids.Static.m_nodes.Values.Sum(node =>
            node.m_parents.Count(link => !Has(link.Value.m_children, link.Key, node))
            + node.m_children.Count(link => !Has(link.Value.m_parents, link.Key, node))
            + (node.NodeData.Closed ? 1 : 0)
        );

    private static bool Has(IDictionary<long, Node> links, long id, Node node) =>
        links.TryGetValue(id, out Node held) && held == node;

    private static List<Node> DropTornHalves(Node node)
    {
        List<Node> others = new();
        foreach ((long id, Node parent) in node.m_parents.ToArray())
            if (!Has(parent.m_children, id, node) && node.m_parents.Remove(id))
                others.Add(parent);
        foreach ((long id, Node child) in node.m_children.ToArray())
            if (!Has(child.m_parents, id, node) && node.m_children.Remove(id))
                others.Add(child);
        return others;
    }

    /// <summary>What the game does after it broke a link. The other node can be back in the pool or serve another grid.</summary>
    private static void Regroup(Node other, Node node) =>
        MyFixedGrids.Static.RecalculateConnectivity(other.Group == node.Group ? other : node, node);
}
