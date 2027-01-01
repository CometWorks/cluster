using System.Collections.Generic;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>SE-3363: what a grid cost before its unit started here doesn't count as load.</summary>
    private static void LoadAfterStart()
    {
        const long Base = 1,
            Neighbor = 2;
        // Ticks are microseconds.
        double now = 100;
        Dictionary<long, (long Ticks, double Since)> last = new() { [Neighbor] = (0, 0) };
        Dictionary<long, double> costs = new() { [Neighbor] = 20_000 };

        void Sample(params (long Id, long Ticks)[] grids)
        {
            now += 0.5;
            List<(long, double, bool)> rows = new();
            Dictionary<long, (long Ticks, double Since)> seen = new();
            foreach ((long id, long ticks) in grids)
                if (MemberCosts.Delta(last, seen, id, ticks, now) is { } delta)
                    rows.Add((id, delta, false));
            last = seen;
            costs = MemberCosts.Smooth(costs, rows, 0, 0, 2, 0.05);
        }

        // The base was simulated here before: 55 s of work are in its counter. The start costs 0.4 s, then 0.1 s a sample.
        void Start(long ticks)
        {
            Sample((Base, ticks), (Neighbor, last[Neighbor].Ticks + 10_000));
            for (int i = 0; i <= 2 * MemberCosts.SettleSeconds; i++)
            {
                Assert(
                    !costs.ContainsKey(Base),
                    $"load-after-start: no cost {i / 2.0} s after the start"
                );
                ticks += i == 0 ? 400_000 : 100_000;
                Sample((Base, ticks), (Neighbor, last[Neighbor].Ticks + 10_000));
            }
            Assert(costs[Base] == 200_000, "load-after-start: then what it costs now");
            Assert(costs[Neighbor] == 20_000, "load-after-start: another grid's cost stays");
        }

        Start(55_000_000);
        // It left and came back.
        Sample((Neighbor, last[Neighbor].Ticks + 10_000));
        Start(60_000_000);
    }
}
