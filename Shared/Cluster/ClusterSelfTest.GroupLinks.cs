using System.Linq;
using VRage.Groups;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    private sealed class NoData : IGroupData<string>
    {
        public void OnCreate<T>(MyGroups<string, T>.Group group)
            where T : IGroupData<string>, new() { }

        public void OnPostCreate() { }

        public void OnPreRelease() { }

        public void OnRelease() { }

        public void OnNodeAdded<T>(string entity, T prevGroup)
            where T : IGroupData<string>, new() { }

        public void OnPostNodeAdded<T>(string entity, T prevGroup)
            where T : IGroupData<string>, new() { }

        public void OnNodeRemoved<T>(string entity, T nextGroup)
            where T : IGroupData<string>, new() { }

        public void OnPreNodeRemoved<T>(string entity, T nextGroup)
            where T : IGroupData<string>, new() { }

        public void OnChangeComplete() { }
    }

    /// <summary>
    /// SE-3407: "old" was closed with its links in place, and "new" is the same grid built again, so link 1 is in both. Link 2
    /// holds "new" to one more grid, which is what the game walks into.
    /// </summary>
    private static void GroupLinksSection()
    {
        foreach (bool keepsSingle in new[] { false, true })
        foreach (bool parent in new[] { true, false })
        {
            string name = $"(single grids {keepsSingle}, built again as parent {parent})";
            var groups = new MyGroups<string, NoData>(keepsSingle);
            void Link(long id, string built, string other) =>
                groups.CreateLink(id, parent ? built : other, parent ? other : built);
            bool Linked(long id, string built, string other) =>
                groups.LinkExists(id, parent ? built : other, parent ? other : built);
            void Rebuild()
            {
                Link(1, "old", "ship");
                Link(1, "new", "ship");
                Link(2, "new", "third");
            }

            // The sweep of closed grids after the new one docked.
            Rebuild();
            Assert(GroupLinks.Release(groups, "old"), "the closed grid is gone " + name);
            Assert(Linked(1, "new", "ship"), "the new grid's link stays " + name);
            Assert(GroupLinks.Torn(groups) == 0, "no half of a link is left " + name);
            Assert(
                groups.GetGroup("new").Nodes.Count == 3,
                "the three grids are one group " + name
            );
            groups.BreakLink(1, parent ? "new" : "ship", parent ? "ship" : "new");
            Assert(
                !groups.HasSameGroup("new", "ship") && groups.HasSameGroup("new", "third"),
                "undocked, the ship is on its own " + name
            );

            // The new one docks and undocks before the sweep.
            groups = new MyGroups<string, NoData>(keepsSingle);
            Rebuild();
            Link(3, "old", "fourth");
            groups.BreakLink(1, parent ? "new" : "ship", parent ? "ship" : "new");
            Assert(GroupLinks.Release(groups, "old"), "the closed grid is gone, undocked " + name);
            Assert(GroupLinks.Torn(groups) == 0, "no half of a link is left, undocked " + name);
            Assert(
                Linked(2, "new", "third") && !groups.HasSameGroup("new", "fourth"),
                "the groups are split where nothing holds them together " + name
            );

            // What the old sweep left: half of a link to a grid in the pool, and the groups after Mend.
            groups = new MyGroups<string, NoData>(keepsSingle);
            Rebuild();
            groups.BreakAllLinks("old");
            Assert(GroupLinks.Torn(groups) > 0, "the game breaks the new grid's link " + name);
            GroupLinks.Mend(groups);
            Assert(GroupLinks.Torn(groups) == 0, "no half of a link is left, mended " + name);
            groups.BreakLink(2, parent ? "new" : "third", parent ? "third" : "new");
            Assert(
                groups.m_nodes.Values.All(node => node.Group != null),
                "every grid has a group, mended " + name
            );
            // A closed grid that has no links any more.
            groups.GetOrCreateNode("empty").m_group = groups.AcquireGroup();
            groups.GetNode("empty").m_group.m_members.Add(groups.GetNode("empty"));
            Assert(GroupLinks.Release(groups, "empty"), "one without links is gone " + name);
        }

        // Linked twice, one of the links ends up as a child of both.
        var hierarchy = new MyGroups<string, NoData>(true) { SupportsChildToChild = true };
        hierarchy.CreateLink(1, "a", "b");
        hierarchy.CreateLink(2, "a", "b");
        hierarchy.ReplaceRoot("a");
        Assert(
            hierarchy.GetNode("b").m_children.Count == 1,
            "the hierarchy has a link that is a child on both ends"
        );
        Assert(GroupLinks.Torn(hierarchy) == 0, "such a link is whole");
        GroupLinks.Mend(hierarchy);
        Assert(hierarchy.GetNode("a").LinkCount == 2, "and stays when the groups are mended");
        Assert(GroupLinks.Release(hierarchy, "b"), "the closed grid is gone from the hierarchy");
        Assert(hierarchy.GetNode("a").LinkCount == 0, "and nothing links to it any more");
    }
}
