using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace ClusterPlugin;

/// <summary>
/// SE-2193 test knob: CLUSTER_TEST_LINK_DELAY_MS makes this node behave as if it ran on a host that far (round trip)
/// from the Gateway, Registry and World Authority, without tc or root. Global-state messages from the Gateway (WA
/// answers and snapshots) arrive that much later, in order, and every node HTTP call (Registry, peers) starts that
/// much later. SE-2192: control requests that reach this node (the gateway's capture, import, adopt ...) are served
/// that much later too. CLUSTER_TEST_LINK_PEER_PORTS lists the control ports of the nodes on the same simulated
/// remote host: calls between them are not delayed in either direction. CLUSTER_TEST_LINK_JITTER_MS varies each delay
/// by up to that much either way (220 ± 20 ms), and while the file CLUSTER_TEST_LINK_SPIKE_FILE exists, the first second
/// of every 10 s delays by CLUSTER_TEST_LINK_SPIKE_MS instead (a 500 ms spike). 0 or unset in production.
/// </summary>
internal static class TestLinkDelay
{
    internal static readonly int Milliseconds = Read();

    /// <summary>The control ports of this node's simulated host; calls to them stay on the host.</summary>
    private static readonly HashSet<int> PeerPorts = new HashSet<int>(
        (Environment.GetEnvironmentVariable("CLUSTER_TEST_LINK_PEER_PORTS") ?? string.Empty)
            .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(port => int.Parse(port.Trim()))
    );

    /// <summary>Names this node's simulated host on its outgoing calls, so a peer of the same host serves them at once.</summary>
    internal const string GroupHeader = "X-Cluster-Test-Link-Group";
    internal static readonly string Group =
        Milliseconds == 0 ? null : "ports:" + string.Join(",", PeerPorts.OrderBy(port => port));

    private static readonly DelayLine Messages = new DelayLine("ClusterTestLinkDelay");
    private static readonly DelayLine Requests = new DelayLine("ClusterTestLinkRequests");

    private static readonly int JitterMs = Read("CLUSTER_TEST_LINK_JITTER_MS");
    private static readonly int SpikeMs = Read("CLUSTER_TEST_LINK_SPIKE_MS");
    private static readonly string SpikeFile = Environment.GetEnvironmentVariable(
        "CLUSTER_TEST_LINK_SPIKE_FILE"
    );
    private static readonly Random Jitter = new Random();
    private static long m_spikes;

    private static int Read(string name = "CLUSTER_TEST_LINK_DELAY_MS") =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out int ms) && ms > 0 ? ms : 0;

    /// <summary>The delay of one message or call sent now: the base, its jitter, or a spike.</summary>
    private static int Current()
    {
        if (
            SpikeMs > 0
            && SpikeFile != null
            && Stopwatch.GetTimestamp() / Stopwatch.Frequency % 10 == 0
            && System.IO.File.Exists(SpikeFile)
        )
        {
            if (Interlocked.Increment(ref m_spikes) % 100 == 1)
                Console.WriteLine(
                    "[ClusterPlugin] test_link_spike ms=" + SpikeMs + " delayed=" + m_spikes
                );
            return SpikeMs;
        }
        if (JitterMs == 0)
            return Milliseconds;
        lock (Jitter)
            return Math.Max(0, Milliseconds + Jitter.Next(-JitterMs, JitterMs + 1));
    }

    /// <summary>Runs <paramref name="action"/> after the delay, in the order of the calls; at once without one.</summary>
    internal static void Defer(Action action) => Messages.Defer(action);

    /// <summary>The delay before an outgoing call to <paramref name="target"/>; none to a node of this simulated host.</summary>
    internal static Task Delay(Uri target = null) =>
        Milliseconds == 0 || target != null && PeerPorts.Contains(target.Port)
            ? Task.CompletedTask
            : Task.Delay(Current());

    /// <summary>
    /// SE-2192: serves an incoming control request after the delay (in arrival order, on its own thread, so the listener
    /// keeps accepting), unless it came from a node of this simulated host. False: serve it now.
    /// </summary>
    internal static bool DeferRequest(HttpListenerContext context, Action serve)
    {
        if (Milliseconds == 0 || context.Request.Headers[GroupHeader] == Group)
            return false;
        Requests.Defer(serve);
        return true;
    }

    private sealed class DelayLine
    {
        private readonly BlockingCollection<(long Due, Action Action)> m_queue =
            new BlockingCollection<(long Due, Action Action)>();
        private readonly string m_name;
        private Thread m_worker;

        internal DelayLine(string name) => m_name = name;

        internal void Defer(Action action)
        {
            if (Milliseconds == 0)
            {
                action();
                return;
            }
            lock (m_queue)
                if (m_worker == null)
                {
                    Console.WriteLine(
                        "[ClusterPlugin] test_link_delay ms=" + Milliseconds + " line=" + m_name
                    );
                    m_worker = new Thread(Loop) { IsBackground = true, Name = m_name };
                    m_worker.Start();
                }
            m_queue.Add(
                (Stopwatch.GetTimestamp() + Current() * Stopwatch.Frequency / 1000, action)
            );
        }

        private void Loop()
        {
            foreach ((long due, Action action) in m_queue.GetConsumingEnumerable())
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
}
