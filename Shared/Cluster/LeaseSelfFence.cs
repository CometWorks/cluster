#nullable enable
using System;

namespace ClusterPlugin;

/// <summary>
/// SE-2340: a node stops simulating before the Registry can give its partitions away. A node that no longer reaches
/// the Registry (a cut link, dropped packets, a long stall of its heartbeat loop) used to simulate on until it heard
/// from the Registry again, while after the lease TTL another node claimed its partitions and loaded their newest
/// save: two live copies for as long as the cut lasted (NodeLifecycle model, finding F1).
///
/// Every answered ownership heartbeat names the lease the Registry gave the node at that answer (the TTL, longer
/// inside a network-window hold). The lease runs from a moment after the heartbeat was sent, so the send time is a
/// safe start on the node's own monotonic clock. Once the lease less a margin has passed without another answer, the
/// node holds its simulation, checked on every frame; the next answered heartbeat lets it run on.
///
/// The Registry's stall kill (ExpireLeases, SimulationStallKill) releases the partitions of a node that still
/// heartbeats, so that lease stays fresh. It needs a game thread that reported no frame for 90 s, so after a frame gap
/// of <see cref="FrameGapMilliseconds"/> the node holds its simulation until a heartbeat sent after the gap is
/// answered: a stall-killed node gets 409 for it and never runs again.
/// </summary>
/// <remarks>Thread-safe: the heartbeat thread reports answers, the game thread asks. Times are
/// Environment.TickCount64 milliseconds. Nothing holds before the first answer that names a lease.</remarks>
internal sealed class LeaseSelfFence
{
    /// <summary>A frame gap this long or longer asks for a heartbeat answered after it. Below the Registry's
    /// SimulationStallKill (90 s), so no frame runs between a stall kill and the 409 that follows it.</summary>
    internal const long FrameGapMilliseconds = 30_000;

    private readonly object m_lock = new object();
    private long m_answeredSend;
    private long m_lease;
    private long m_lastFrame;
    private long m_recheckFrom = long.MinValue;

    /// <summary>How long after the send of its last answered heartbeat a node holds: the lease less one heartbeat
    /// period (1 s), and never less than half the lease.</summary>
    internal static long FenceAfter(long leaseMilliseconds) =>
        Math.Max(leaseMilliseconds / 2, leaseMilliseconds - 1000);

    /// <summary>An ownership heartbeat sent at <paramref name="sendMilliseconds"/> was answered with a lease of
    /// <paramref name="leaseMilliseconds"/> (0 or less: the Registry named none, and nothing holds).</summary>
    internal void Answered(long sendMilliseconds, long leaseMilliseconds)
    {
        lock (m_lock)
        {
            if (sendMilliseconds > m_answeredSend)
                m_answeredSend = sendMilliseconds;
            m_lease = Math.Max(0, leaseMilliseconds);
        }
    }

    /// <summary>The game thread starts a frame, whether or not it then simulates.</summary>
    internal void Frame(long nowMilliseconds)
    {
        lock (m_lock)
        {
            if (m_lastFrame != 0 && nowMilliseconds - m_lastFrame >= FrameGapMilliseconds)
                m_recheckFrom = nowMilliseconds;
            m_lastFrame = nowMilliseconds;
        }
    }

    /// <summary>
    /// SE-2344: the registry hold (no split, merge or new partition id) is due: half the lease has passed since the
    /// last answered heartbeat was sent. The hold also sets when a registry request times out, but the heartbeat
    /// client's 10 s timeout came after a lease of 11 s or less had lapsed already.
    /// </summary>
    internal bool HoldDue(long nowMilliseconds)
    {
        lock (m_lock)
            return m_lease > 0 && nowMilliseconds - m_answeredSend >= m_lease / 2;
    }

    /// <summary>Why the node must not simulate now, or null.</summary>
    internal string? Held(long nowMilliseconds)
    {
        lock (m_lock)
        {
            if (m_lease <= 0)
                return null;
            long quiet = nowMilliseconds - m_answeredSend;
            if (quiet >= FenceAfter(m_lease))
                return $"no heartbeat answered for {quiet / 1000.0:F1} s against a lease of {m_lease / 1000.0:F1} s";
            if (m_recheckFrom >= m_answeredSend)
                return "the game thread stalled; waiting for a heartbeat sent after it to be answered";
            return null;
        }
    }
}
