using System.Collections.Generic;
using System.Linq;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;

namespace ClusterPlugin;

/// <summary>Cleanup must never take a subset when the game's group indexes disagree.</summary>
internal static class CleanupGroup
{
    // A hinge, piston or rotor head can briefly look independent during reattachment.
    // Keep it even if the game has already removed all three links.
    // Vanilla can mark one grid as trash and close it later. Leave connected builds to
    // the group-aware sweeps. Missing group data during initialization also means wait.
    internal static bool Single(MyCubeGrid grid) =>
        grid is { Closed: false, MarkedForClose: false, InScene: true }
        && MyCubeGridGroups.Static is { } trees
        && trees.Logical.GetGroup(grid)?.Nodes.Count == 1
        && trees.Physical.GetGroup(grid)?.Nodes.Count == 1
        && trees.Mechanical.GetGroup(grid)?.Nodes.Count == 1
        && !grid.GetFatBlocks<MyAttachableTopBlockBase>().Any();

    internal static bool Whole(IReadOnlyList<MyCubeGrid> group)
    {
        if (group.Count == 1)
            return Single(group[0]);
        if (group.Count == 0 || MyCubeGridGroups.Static is not { } trees)
            return false;
        MyCubeGrid root = group[0];
        var logical = trees.Logical.GetGroup(root);
        var physical = trees.Physical.GetGroup(root);
        var mechanical = trees.Mechanical.GetGroup(root);
        return logical?.Nodes.Count == group.Count
            && physical?.Nodes.Count == group.Count
            && mechanical?.Nodes.Count == group.Count
            && group.All(g =>
                g.InScene
                && !g.Closed
                && !g.MarkedForClose
                && trees.Logical.GetGroup(g) == logical
                && trees.Physical.GetGroup(g) == physical
                && trees.Mechanical.GetGroup(g) == mechanical
                && g.GetFatBlocks<MyAttachableTopBlockBase>()
                    .All(top =>
                        top.Stator?.CubeGrid is { } parent
                        && trees.Logical.GetGroup(parent) == logical
                    )
            );
    }
}
