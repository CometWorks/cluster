using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Threading;

namespace ClusterPlugin;

/// <summary>
/// SE-3033: wall time between nodes. Nodes on two hosts stamp what they send each other (a ghost's movement record,
/// the time a shot showed a ghost, a flip's T) with their own wall clock, and the hosts' clocks differ. This is the one
/// place that knows by how much: per other node a <see cref="ClockOffset"/>, measured over the control link the ghost
/// messages use. A sender stamps with <see cref="UtcTicks"/>; a receiver passes every time of another node through
/// <see cref="ToLocal"/> once, at receipt, and from there on works in its own wall time.
///
/// A link is measured while something uses it: once a second until the window is full, then every 5 s, and no more a
/// minute after its last use. The estimate stays for the next use: hosts drift slowly, and a clock that was set
/// meanwhile shows in the first exchange (<see cref="ClockOffset.Steps"/>). <c>node.clockOffset=false</c> stops the exchanges and makes <see cref="ToLocal"/> return
/// its input, as before SE-3033.
///
/// A node of a build without the route (0.4.0) refuses the request and logs each one, so it is asked once a minute, and
/// its times are taken as they are, as that build does with this node's. When it comes back with a build that has the
/// route it asks this node in turn (<see cref="Asked"/>), and is measured from then on.
///
/// Tests: <c>node.testClockSkewMs</c> = <c>node:milliseconds</c> moves that node's <see cref="UtcTicks"/>, which is what
/// a host with a wrong clock looks like to the other nodes.
/// </summary>
internal static class NodeClock
{
    private const long WarnTicks = 250 * TimeSpan.TicksPerMillisecond;
    private const int UnusedMs = 60_000;
    private const int RefusedMs = 60_000;

    private sealed class Link
    {
        public readonly ClockOffset Offset = new();
        public long UsedMs;
        public long DueMs;
        public long SampledMs;
        public long Failures;

        /// <summary>The node answered 401, 403 or 404: its build has no such route.</summary>
        public volatile bool Refused;
    }

    private static readonly string Self =
        Environment.GetEnvironmentVariable("CLUSTER_NODE_ID") ?? "node";
    private static readonly ConcurrentDictionary<string, Link> Links = new();
    private static readonly Timer Poll = new(_ => Probe(), null, 1000, 1000);
    private static long m_revision = -1;
    private static long m_skewTicks;
    private static volatile bool m_on;
    private static int m_probing;
    private static long m_large;
    private static long m_warnedMs;

    /// <summary>This node's wall time, for everything another node will read or compare with its own.</summary>
    internal static long UtcTicks => DateTime.UtcNow.Ticks + SkewTicks;

    /// <summary>The test skew of this node, 0 in production: <see cref="UtcTicks"/> less this is the host's clock.</summary>
    internal static long SkewTicks
    {
        get
        {
            Refresh();
            return Volatile.Read(ref m_skewTicks);
        }
    }

    /// <summary>A wall time of <paramref name="node"/> (its <see cref="UtcTicks"/>) as this node's wall time. Unchanged
    /// for this node itself, with <c>node.clockOffset=false</c>, and until the link's first exchange is back.</summary>
    internal static long ToLocal(string node, long ticks) =>
        Track(node) is { } link ? ticks - link.Offset.Ticks : ticks;

    /// <summary><see cref="ToLocal"/> for Unix milliseconds.</summary>
    internal static long ToLocalMs(string node, long milliseconds) =>
        Track(node) is { } link
            ? milliseconds - link.Offset.Ticks / TimeSpan.TicksPerMillisecond
            : milliseconds;

    /// <summary>Starts or keeps the measurement of the link to <paramref name="node"/>. <see cref="ToLocal"/> does this
    /// too; a caller that knows the node before its first message has the estimate ready by then.</summary>
    internal static void Use(string node) => Track(node);

    /// <summary>Handler thread: <paramref name="node"/> asked for this node's time, so its build has the route.</summary>
    internal static void Asked(string node)
    {
        if (string.IsNullOrEmpty(node) || !Links.TryGetValue(node, out Link link) || !link.Refused)
            return;
        link.Refused = false;
        Volatile.Write(ref link.DueMs, 0);
    }

    private static Link Track(string node)
    {
        Refresh();
        if (!m_on || string.IsNullOrEmpty(node) || node == Self)
            return null;
        if (!Links.TryGetValue(node, out Link link))
        {
            link = Links.GetOrAdd(node, _ => new Link());
            Poll.Change(0, 1000);
        }
        Volatile.Write(ref link.UsedMs, Environment.TickCount64);
        return link;
    }

    /// <summary>The config is read when its revision changed: <see cref="UtcTicks"/> runs for every snapshot of a
    /// moving ghost.</summary>
    private static void Refresh()
    {
        long revision = ClusterConfig.Revision;
        if (Volatile.Read(ref m_revision) == revision)
            return;
        Volatile.Write(ref m_revision, revision);
        m_on = ClusterConfig.GetBool("node.clockOffset");
        string skew = ClusterConfig.Get("node.testClockSkewMs");
        int colon = skew.LastIndexOf(':');
        Volatile.Write(
            ref m_skewTicks,
            colon > 0 && skew.Substring(0, colon) == Self
                ? long.Parse(skew.Substring(colon + 1), CultureInfo.InvariantCulture)
                    * TimeSpan.TicksPerMillisecond
                : 0
        );
    }

    /// <summary>Timer thread, once a second: one exchange with every link that is due.</summary>
    private static void Probe()
    {
        if (Interlocked.Exchange(ref m_probing, 1) == 1)
            return;
        try
        {
            Refresh();
            if (!m_on)
                Links.Clear();
            foreach (string node in Links.Keys)
            {
                long now = Environment.TickCount64;
                if (
                    !Links.TryGetValue(node, out Link link)
                    || now < Volatile.Read(ref link.DueMs)
                    || now - Volatile.Read(ref link.UsedMs) > UnusedMs
                )
                    continue;
                bool answered = Exchange(node, link);
                Volatile.Write(
                    ref link.DueMs,
                    now
                        + (
                            link.Refused ? RefusedMs
                            : answered && link.Offset.Samples < ClockOffset.Window ? 1000
                            : 5000
                        )
                );
            }
        }
        catch (Exception exception)
        {
            GhostGrids.Log("clock offsets not measured: " + exception.Message);
        }
        finally
        {
            Interlocked.Exchange(ref m_probing, 0);
        }
    }

    /// <summary>GET /cluster/ghost-clock on the node: it answers its <see cref="UtcTicks"/>, which is both the time it
    /// received and the time it sent, the handler does nothing in between. This side's two times are one reading of
    /// the wall clock and the monotonic time to the answer, so a clock set during the exchange does not spoil it.</summary>
    private static bool Exchange(string node, Link link)
    {
        try
        {
            string control = SpawnDirectorService.ResolveNodeControl(node).Control;
            using CancellationTokenSource timeout = new(2000);
            long sent = UtcTicks;
            long started = Stopwatch.GetTimestamp();
            using HttpResponseMessage response = GhostGrids
                .Http.GetAsync(
                    control.TrimEnd('/')
                        + "/cluster/ghost-clock?source="
                        + Uri.EscapeDataString(Self),
                    timeout.Token
                )
                .GetAwaiter()
                .GetResult();
            long received =
                sent
                + (long)(
                    (Stopwatch.GetTimestamp() - started)
                    * (double)TimeSpan.TicksPerSecond
                    / Stopwatch.Frequency
                );
            link.Refused = (int)response.StatusCode is 401 or 403 or 404;
            response.EnsureSuccessStatusCode();
            long theirs = long.Parse(
                response.Content.ReadAsStringAsync().GetAwaiter().GetResult(),
                CultureInfo.InvariantCulture
            );
            link.Offset.Add(sent, theirs, theirs, received);
            Volatile.Write(ref link.SampledMs, Environment.TickCount64);
            Warn(node, link.Offset);
            return true;
        }
        catch (Exception)
        {
            // A node that is down or restarting: the last estimate stays, and the status shows its age.
            Interlocked.Increment(ref link.Failures);
            return false;
        }
    }

    private static void Warn(string node, ClockOffset offset)
    {
        if (Math.Abs(offset.Ticks) <= WarnTicks)
            return;
        Interlocked.Increment(ref m_large);
        long now = Environment.TickCount64;
        long warned = Volatile.Read(ref m_warnedMs);
        if (
            warned != 0 && now - warned < 60_000
            || Interlocked.CompareExchange(ref m_warnedMs, now, warned) != warned
        )
            return;
        GhostGrids.Log(
            "the wall clock of "
                + node
                + " is "
                + Ms(Math.Abs(offset.Ticks)).ToString("F0", CultureInfo.InvariantCulture)
                + " ms "
                + (offset.Ticks > 0 ? "ahead of" : "behind")
                + " this node's (round trip "
                + Ms(offset.RoundTripTicks).ToString("F1", CultureInfo.InvariantCulture)
                + " ms). The ghosts are corrected for it; the hosts' time synchronization needs a look"
        );
    }

    /// <summary>For GET /cluster/ghosts: the estimate per link, and how often one was past 250 ms.</summary>
    internal static object Status(bool reset)
    {
        Refresh();
        long now = Environment.TickCount64;
        return new
        {
            enabled = m_on,
            testSkewMs = Ms(Volatile.Read(ref m_skewTicks)),
            largeOffsets = reset
                ? Interlocked.Exchange(ref m_large, 0)
                : Interlocked.Read(ref m_large),
            links = Links
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new
                {
                    node = pair.Key,
                    offsetMs = Ms(pair.Value.Offset.Ticks),
                    roundTripMs = Ms(pair.Value.Offset.RoundTripTicks),
                    ageMs = pair.Value.Offset.Samples == 0
                        ? -1
                        : now - Volatile.Read(ref pair.Value.SampledMs),
                    samples = pair.Value.Offset.Samples,
                    steps = pair.Value.Offset.Steps,
                    failures = Interlocked.Read(ref pair.Value.Failures),
                    refused = pair.Value.Refused,
                })
                .ToArray(),
        };
    }

    private static double Ms(long ticks) =>
        Math.Round(ticks / (double)TimeSpan.TicksPerMillisecond, 3);
}
