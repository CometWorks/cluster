using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ClusterPlugin;

/// <summary>
/// SE-2483: the per-grid cost of the node load report (NodeLoad), apart from the game types so that it can be
/// checked and timed without the game.
/// </summary>
internal static class MemberCosts
{
    /// <summary>SE-3363: how long a grid isn't measured after its unit started here.</summary>
    internal const double SettleSeconds = 5;

    /// <summary>
    /// SE-3363: a grid's update ticks since the last sample, null while it isn't measured: in its first sample and for
    /// <see cref="SettleSeconds"/> after it. A ghost keeps the counter from when its unit was simulated here before, which
    /// would count as the work of one interval; then come the one-off updates of the start. Until it is measured it has
    /// no cost, which the Registry reads as unknown. <paramref name="seen"/> gets the entry for the next sample.
    /// </summary>
    internal static long? Delta(
        Dictionary<long, (long Ticks, double Since)> last,
        Dictionary<long, (long Ticks, double Since)> seen,
        long id,
        long ticks,
        double nowSeconds
    )
    {
        bool known = last.TryGetValue(id, out (long Ticks, double Since) before);
        double since = known ? before.Since : nowSeconds;
        seen[id] = (ticks, since);
        return known && nowSeconds - since > SettleSeconds ? ticks - before.Ticks : null;
    }

    /// <summary>
    /// The next smoothed cost of every member, us/s: its own update ticks since the last sample (with its blocks',
    /// subparts' and game logic components', which MyEntitySimCostPatch and MyGameLogicSimCostPatch charge to it)
    /// plus its share of the physics step, an equal share per active body (NodeLoad.SampleSimLoad). A new dictionary, so a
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
}
