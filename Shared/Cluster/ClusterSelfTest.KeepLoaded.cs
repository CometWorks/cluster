using System;
using System.Linq;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>SE-3366: the list of a source that stopped calling is dropped, the others' stay.</summary>
    private static void KeepLoadedRules()
    {
        void Check(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("keep-loaded: " + message);
        }
        const long Silent = 1;
        const long Speaks = 2;
        bool Has(long[][] groups, long grid) => groups.Any(x => x.Contains(grid));
        var lists = new KeptLists();
        void Say(string source, long grid) =>
            lists.Keep(
                source,
                [
                    [grid],
                ]
            );

        Say("silent", Silent);
        for (int i = 0; i < KeptLists.SilentChecks; i++)
        {
            Say("speaks", Speaks);
            Check(Has(lists.Current(), Silent), $"kept at check {i + 1}");
        }
        long[][] groups = lists.Current();
        Check(!Has(groups, Silent), "a silent source is dropped");
        Check(Has(groups, Speaks), "one that speaks stays");
        Say("silent", Silent);
        Check(Has(lists.Current(), Silent), "it counts again once it speaks");
    }
}
