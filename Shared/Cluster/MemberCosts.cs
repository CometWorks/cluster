using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ClusterPlugin;

/// <summary>
/// SE-2483: the per-member cost of the partition report, apart from PartitionManager so that Test/PartitionBridges can
/// check and time it without the game.
/// </summary>
internal static class MemberCosts
{
    /// <summary>
    /// The next smoothed cost of every member, us/s: its own update ticks since the last sample (with its blocks',
    /// subparts' and game logic components', which MyEntitySimCostPatch and MyGameLogicSimCostPatch charge to it)
    /// plus its share of the physics step, an equal share per active body, as PartitionManager.SampleSimLoad attributes it to partitions. A new dictionary, so a
    /// reader holding the previous one never sees it change; a member that left is dropped.
    /// </summary>
    internal static Dictionary<long, double> Smooth(
        Dictionary<long, double> previous,
        List<(long Id, double Ticks, bool Active)> rows,
        double physDeltaTicks,
        double totalActiveBodies,
        double ticksToUsPerSecond,
        double alpha
    )
    {
        double physShare = totalActiveBodies > 0 ? physDeltaTicks / totalActiveBodies : 0;
        Dictionary<long, double> next = new Dictionary<long, double>(rows.Count);
        foreach ((long id, double ticks, bool active) in rows)
        {
            double sample = Math.Max(0, (ticks + (active ? physShare : 0)) * ticksToUsPerSecond);
            next[id] = previous.TryGetValue(id, out double ema)
                ? ema + alpha * (sample - ema)
                : sample;
        }
        return next;
    }

    /// <summary>The report's "cost" rows: the <paramref name="top"/> costliest members at 1 us/s or more, costliest
    /// first, as <c>{"id":..,"us":..}</c>.</summary>
    internal static string TopJson(
        IEnumerable<long> members,
        Dictionary<long, double> costs,
        int top
    )
    {
        if (top <= 0)
            return string.Empty;
        return string.Join(
            ',',
            members
                .Select(id => (Id: id, Us: costs.TryGetValue(id, out double us) ? us : 0))
                .Where(x => x.Us >= 1)
                .OrderByDescending(x => x.Us)
                .ThenBy(x => x.Id)
                .Take(top)
                .Select(x =>
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "{{\"id\":{0},\"us\":{1}}}",
                        x.Id,
                        (long)Math.Round(x.Us)
                    )
                )
        );
    }
}
