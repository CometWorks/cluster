using System;
using System.Diagnostics;
using System.Threading;

namespace ClusterPlugin;

/// <summary>
/// SE-2096, SE-2155, SE-2422: the wait of a warm standby World Authority (ClusterRuntime.WaitAsStandby). It asks the
/// Gateway until a swap promotes it or the Gateway tells it the cluster stops. When no Gateway answers for
/// <c>giveUp</c> (a node's registration deadline, CLUSTER_NODE_READY_TIMEOUT), the standby gives up too: the cluster
/// stopped before its first answer, or the Gateway is gone and nobody starts it again. It used to ask forever, and the
/// Host refused the next activation while it ran.
/// </summary>
internal static class StandbyWait
{
    internal enum Outcome
    {
        Promoted,
        Stop,
        GatewayGone,
    }

    /// <summary><paramref name="ask"/> returns the Gateway's answer and throws when there is none; it ends the
    /// process itself on a refusal. <paramref name="failed"/> hears every failed ask with the count before it.</summary>
    internal static Outcome Run(
        Func<(bool Stop, bool Promote)> ask,
        TimeSpan giveUp,
        TimeSpan interval,
        Action<Exception, int> failed
    )
    {
        var sinceAnswer = Stopwatch.StartNew();
        int failures = 0;
        while (true)
        {
            try
            {
                (bool stop, bool promote) = ask();
                sinceAnswer.Restart();
                failures = 0;
                if (stop)
                    return Outcome.Stop;
                if (promote)
                    return Outcome.Promoted;
            }
            catch (Exception exception)
            {
                failed(exception, failures++);
                if (sinceAnswer.Elapsed >= giveUp)
                    return Outcome.GatewayGone;
            }
            Thread.Sleep(interval);
        }
    }
}
