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
    private static readonly DelayLine Requests = new DelayLine(
        "ClusterTestLinkRequests",
        byDue: true
    );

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

    /// <summary>
    /// The delay before an outgoing call to <paramref name="target"/>; none to a node of this simulated host.
    /// <paramref name="pool"/> names the caller's connection pool (one per HttpClient handler): SE-2221, a new HttpClient
    /// opens a new TCP connection even while another client of this process keeps one to the same host warm.
    /// </summary>
    internal static Task Delay(Uri target = null, long pool = 0)
    {
        if (Milliseconds == 0 || target != null && PeerPorts.Contains(target.Port))
            return Task.CompletedTask;
        bool fresh = target != null && NewConnection(pool + "|" + target.Authority);
        if (fresh)
            Console.WriteLine(
                "[ClusterPlugin] test_link_new_connection to="
                    + target.Authority
                    + " pool="
                    + pool
                    + " path="
                    + target.AbsolutePath
            );
        return Task.Delay(Rounds(1 + (fresh ? 1 : 0)));
    }

    /// <summary>
    /// SE-2221: what a real link costs on top of one round trip per call, measured with netem 110 ± 10 ms each way
    /// between a .NET HttpClient and HttpListener: a call on a new TCP connection takes a round trip more (the
    /// handshake), and a body over the initial congestion window takes a round trip per window doubling (17 KB: 2
    /// round trips, 100 KB: 3, either way, also on a kept-alive connection that was idle). HttpListener drops a
    /// connection idle for 15 s, so the next call opens a new one.
    /// </summary>
    internal const int InitialWindowBytes = 16 * 1024;

    internal const int IdleCloseMilliseconds = 15000;

    private static readonly ConcurrentDictionary<string, long> Connections =
        new ConcurrentDictionary<string, long>();

    [ThreadStatic]
    private static bool t_serving;

    [ThreadStatic]
    private static long t_bodyDue;

    /// <summary>
    /// SE-2221: a deferred request is served when its headers arrive; the rest of a body over the initial window arrives
    /// the slow-start round trips later. Called before a handler reads the body, so what it does first (the grant check)
    /// overlaps them, as on a real link. Charging them before serving made an import to a remote node a round trip
    /// slower on the knob bench than with netem.
    /// </summary>
    internal static void AwaitBody()
    {
        long wait = (t_bodyDue - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency;
        if (wait > 0)
            Thread.Sleep((int)wait);
    }

    /// <summary>The action with what this thread knows of the request it serves, for another thread to run.</summary>
    internal static Action Carry(Action serve)
    {
        if (!t_serving)
            return serve;
        long due = t_bodyDue;
        return () =>
        {
            (t_serving, t_bodyDue) = (true, due);
            try
            {
                serve();
            }
            finally
            {
                (t_serving, t_bodyDue) = (false, 0);
            }
        };
    }

    /// <summary>The extra round trips a body of <paramref name="bytes"/> takes in slow start.</summary>
    internal static int BodyRounds(long bytes)
    {
        int rounds = 0;
        for (long window = InitialWindowBytes, sent = window; bytes > sent; sent += window)
        {
            window *= 2;
            rounds++;
        }
        return rounds;
    }

    /// <summary>Whether a call on <paramref name="connection"/> now opens a new TCP connection; marks it used.</summary>
    private static bool NewConnection(string connection)
    {
        long now = Stopwatch.GetTimestamp();
        bool fresh =
            !Connections.TryGetValue(connection, out long last)
            || (now - last) * 1000 / Stopwatch.Frequency > IdleCloseMilliseconds;
        Connections[connection] = now;
        return fresh;
    }

    private static int Rounds(int rounds)
    {
        int total = 0;
        for (int i = 0; i < rounds; i++)
            total += Current();
        return total;
    }

    /// <summary>
    /// SE-2221: an outgoing call across the link also waits the round trips its request and response bodies take in
    /// slow start (the far side is not a delayed node, so nobody else charges them).
    /// </summary>
    internal static Task AfterResponse(Uri target, long? requestBytes, long? responseBytes)
    {
        if (Milliseconds == 0 || target != null && PeerPorts.Contains(target.Port))
            return Task.CompletedTask;
        int rounds = BodyRounds(requestBytes ?? 0) + BodyRounds(responseBytes ?? 0);
        return rounds == 0 ? Task.CompletedTask : Task.Delay(Rounds(rounds));
    }

    /// <summary>
    /// SE-2221: called before a control response of <paramref name="bytes"/> is written; a response to a request from
    /// beyond the link waits the round trips its body takes in slow start.
    /// </summary>
    internal static void BeforeResponse(long bytes)
    {
        int rounds = t_serving ? BodyRounds(bytes) : 0;
        if (rounds > 0)
            Thread.Sleep(Rounds(rounds));
    }

    /// <summary>
    /// SE-2192: serves an incoming control request after the delay (in arrival order, on its own thread, so the listener
    /// keeps accepting), unless it came from a node of this simulated host. False: serve it now.
    /// </summary>
    internal static bool DeferRequest(HttpListenerContext context, Action serve)
    {
        if (Milliseconds == 0 || context.Request.Headers[GroupHeader] == Group)
            return false;
        bool fresh = NewConnection("in:" + context.Request.RemoteEndPoint);
        int rounds = 1 + (fresh ? 1 : 0);
        int bodyRounds = BodyRounds(Math.Max(0, context.Request.ContentLength64));
        if (fresh)
            Console.WriteLine(
                "[ClusterPlugin] test_link_new_connection from="
                    + context.Request.RemoteEndPoint
                    + " path="
                    + context.Request.Url.AbsolutePath
            );
        Requests.Defer(
            () =>
            {
                t_serving = true;
                t_bodyDue =
                    Stopwatch.GetTimestamp() + Rounds(bodyRounds) * Stopwatch.Frequency / 1000;
                try
                {
                    serve();
                }
                finally
                {
                    t_serving = false;
                    t_bodyDue = 0;
                }
            },
            rounds
        );
        return true;
    }

    /// <summary>
    /// Runs deferred actions on one thread. In order (Messages): a message waits for every one before it, as on one
    /// ordered stream. By due time (Requests, SE-2221): every request is served at its own time, as on a real link where
    /// concurrent calls ride their own connections; in order, a request charged a handshake (a save-file copy on a new
    /// connection) held up a release behind it by up to a round trip.
    /// </summary>
    private sealed class DelayLine
    {
        private readonly SortedDictionary<(long Due, long Sequence), Action> m_queue =
            new SortedDictionary<(long Due, long Sequence), Action>();
        private readonly string m_name;
        private readonly bool m_byDue;
        private long m_sequence;
        private long m_lastDue;
        private Thread m_worker;

        internal DelayLine(string name, bool byDue = false)
        {
            m_name = name;
            m_byDue = byDue;
        }

        internal void Defer(Action action, int rounds = 1)
        {
            if (Milliseconds == 0)
            {
                action();
                return;
            }
            long due = Stopwatch.GetTimestamp() + Rounds(rounds) * Stopwatch.Frequency / 1000;
            lock (m_queue)
            {
                if (m_worker == null)
                {
                    Console.WriteLine(
                        "[ClusterPlugin] test_link_delay ms=" + Milliseconds + " line=" + m_name
                    );
                    m_worker = new Thread(Loop) { IsBackground = true, Name = m_name };
                    m_worker.Start();
                }
                // In order: never before the one queued ahead of it.
                if (!m_byDue)
                    due = Math.Max(due, m_lastDue);
                m_lastDue = due;
                m_queue.Add((due, m_sequence++), action);
                Monitor.PulseAll(m_queue);
            }
        }

        private void Loop()
        {
            while (true)
            {
                Action action;
                lock (m_queue)
                {
                    while (true)
                    {
                        if (m_queue.Count != 0)
                        {
                            (long Due, long Sequence) next = m_queue.Keys.First();
                            long wait =
                                (next.Due - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency;
                            if (wait <= 0)
                                break;
                            Monitor.Wait(m_queue, (int)Math.Min(wait, int.MaxValue));
                        }
                        else
                            Monitor.Wait(m_queue);
                    }
                    (long Due, long Sequence) first = m_queue.Keys.First();
                    action = m_queue[first];
                    m_queue.Remove(first);
                }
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
