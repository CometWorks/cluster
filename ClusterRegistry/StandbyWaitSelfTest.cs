using System.Diagnostics;
using System.Net.Http;
using ClusterPlugin;

namespace ClusterRegistry;

/// <summary>SE-2422 (Shared/Cluster/StandbyWait.cs): a parked standby World Authority that no Gateway answers gives up
/// at the registration deadline, counted from the last answer. It used to ask forever, and the Host refused the next
/// activation while it ran.</summary>
internal static partial class SelfTest
{
    private static void TestStandbyGivesUp()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("standby-gives-up: " + what);
        }
        TimeSpan giveUp = TimeSpan.FromMilliseconds(300);
        TimeSpan interval = TimeSpan.FromMilliseconds(10);

        // Runs the wait on its own thread, so a wait that never ends fails the section instead of hanging it.
        static (StandbyWait.Outcome? Outcome, TimeSpan Took, int Failed) Wait(
            Func<(bool Stop, bool Promote)> ask,
            TimeSpan giveUp,
            TimeSpan interval
        )
        {
            StandbyWait.Outcome? outcome = null;
            int failed = 0;
            var took = Stopwatch.StartNew();
            var thread = new Thread(() =>
                outcome = StandbyWait.Run(ask, giveUp, interval, (_, _) => failed++)
            )
            {
                IsBackground = true,
            };
            thread.Start();
            return thread.Join(TimeSpan.FromSeconds(5))
                ? (outcome, took.Elapsed, failed)
                : (null, took.Elapsed, failed);
        }

        // The Gateway stopped before the standby's first answer: nothing ever answers.
        var gone = Wait(
            () => throw new HttpRequestException("Connection refused (127.0.0.1:27300)"),
            giveUp,
            interval
        );
        Check(
            gone.Outcome == StandbyWait.Outcome.GatewayGone,
            $"no answer at all ends the wait as GatewayGone, got {gone.Outcome?.ToString() ?? "still asking after 5 s"}"
        );
        Check(
            gone.Took >= giveUp && gone.Took < TimeSpan.FromSeconds(2),
            $"it gives up at the deadline ({gone.Took.TotalMilliseconds:F0} ms)"
        );
        Check(gone.Failed > 1, $"it asked again until then ({gone.Failed} failed asks)");

        // The Gateway answered for a while, then went away: the deadline counts from the last answer.
        var answered = Stopwatch.StartNew();
        var late = Wait(
            () =>
                answered.Elapsed < TimeSpan.FromMilliseconds(400)
                    ? (false, false)
                    : throw new HttpRequestException("Connection refused (127.0.0.1:27300)"),
            giveUp,
            interval
        );
        Check(
            late.Outcome == StandbyWait.Outcome.GatewayGone
                && late.Took >= TimeSpan.FromMilliseconds(650),
            $"the deadline runs from the last answer ({late.Outcome}, {late.Took.TotalMilliseconds:F0} ms)"
        );

        // A Gateway outage shorter than the deadline (a Gateway swap) keeps the standby waiting.
        int asks = 0;
        var swap = Wait(
            () =>
                ++asks switch
                {
                    < 10 => throw new HttpRequestException("Connection refused (127.0.0.1:27300)"),
                    < 20 => (false, false),
                    _ => (false, true),
                },
            giveUp,
            interval
        );
        Check(
            swap.Outcome == StandbyWait.Outcome.Promoted,
            $"a short outage, then a promotion, promotes it ({swap.Outcome})"
        );

        var stop = Wait(() => (true, false), giveUp, interval);
        Check(
            stop.Outcome == StandbyWait.Outcome.Stop,
            $"a Stop answer ends it as Stop ({stop.Outcome})"
        );
    }
}
