using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace ClusterPlugin;

/// <summary>
/// SE-2193 test knob: CLUSTER_TEST_LINK_DELAY_MS makes this node behave as if it ran on a host that far (round trip)
/// from the Gateway, Registry and World Authority, without tc or root. Global-state messages from the Gateway (WA
/// answers and snapshots) arrive that much later, in order, and every node HTTP call (Registry, peers) starts that
/// much later. 0 or unset in production.
/// </summary>
internal static class TestLinkDelay
{
    internal static readonly int Milliseconds = Read();
    private static readonly BlockingCollection<(long Due, Action Action)> Queue = new();
    private static readonly object Sync = new object();
    private static Thread m_worker;

    private static int Read() =>
        int.TryParse(Environment.GetEnvironmentVariable("CLUSTER_TEST_LINK_DELAY_MS"), out int ms)
        && ms > 0
            ? ms
            : 0;

    /// <summary>Runs <paramref name="action"/> after the delay, in the order of the calls; at once without one.</summary>
    internal static void Defer(Action action)
    {
        if (Milliseconds == 0)
        {
            action();
            return;
        }
        lock (Sync)
            if (m_worker == null)
            {
                Console.WriteLine("[ClusterPlugin] test_link_delay ms=" + Milliseconds);
                m_worker = new Thread(Loop) { IsBackground = true, Name = "ClusterTestLinkDelay" };
                m_worker.Start();
            }
        Queue.Add((Stopwatch.GetTimestamp() + Milliseconds * Stopwatch.Frequency / 1000, action));
    }

    internal static Task Delay() =>
        Milliseconds == 0 ? Task.CompletedTask : Task.Delay(Milliseconds);

    private static void Loop()
    {
        foreach ((long due, Action action) in Queue.GetConsumingEnumerable())
        {
            long wait = (due - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency;
            if (wait > 0)
                Thread.Sleep((int)wait);
            try
            {
                action();
            }
            catch (Exception exception)
            {
                Console.WriteLine("[ClusterPlugin] test_link_delay error=" + exception.Message);
            }
        }
    }
}
