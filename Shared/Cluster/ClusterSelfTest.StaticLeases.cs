using System.Linq;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>SE-3252: which ghosts go when no player is near.</summary>
    private static void StaticLeaseRules()
    {
        const long Now = 1_000_000;
        static string Over(params GhostGrids.Lease[] away) =>
            string.Concat(
                GhostGrids
                    .LeaseOver(Now, away, 10_000, 300_000, 1000)
                    .Select(over => over ? 'x' : '-')
            );
        static GhostGrids.Lease Away(
            int seconds,
            bool still = true,
            int owned = 3,
            int blocks = 100
        ) => new(Now - seconds * 1000, Now - owned * 1000, still, blocks);

        Assert(Over(Away(9), Away(9, still: false)) == "--", "none goes within the short lease");
        Assert(Over(Away(60), Away(60, still: false)) == "-x", "only a static grid stays longer");
        Assert(Over(Away(299), Away(300)) == "-x", "and not for ever");
        Assert(Over(Away(60, owned: 9), Away(60, owned: 10)) == "-x", "nor without its source");
        Assert(
            Over(Away(5, owned: 60)) == "-",
            "a silent source changes nothing while the short lease runs"
        );
        Assert(
            Over(Away(90, blocks: 500), Away(30, blocks: 500), Away(60, blocks: 500)) == "x--",
            "over the limit the longest unvisited goes"
        );
        Assert(
            Over(Away(5, blocks: 5000), Away(30, blocks: 1000)) == "--",
            "what a player was near just now doesn't count"
        );
        Assert(
            Over(Away(20, blocks: 1001), Away(60), Away(90)) == "x--",
            "one that is larger than the limit goes, and the others stay"
        );

        // A player arrives somewhere on the node.
        Assert(
            GhostGrids.LeaseRenewed(Now - 9_000, Now, 10_000) == Now
                && GhostGrids.LeaseRenewed(Now - 60_000, Now, 10_000) == Now - 60_000,
            "an arrival renews the short lease, and not what waits for a player"
        );
    }
}
