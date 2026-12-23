using System;
using System.Threading;

namespace ClusterPlugin;

/// <summary>
/// SE-3033: how far another host's wall clock is ahead of this one, from exchanges of four wall times as in NTP: this
/// side sends at <c>sent</c>, the other side receives at <c>theirReceived</c> and answers at <c>theirSent</c>, this side
/// has the answer at <c>received</c>. One exchange gives the offset as the mean of the two differences, exact when the
/// way there takes as long as the way back and off by half the difference when it does not, so never by more than half
/// the round trip. The exchange with the shortest round trip of the last <see cref="Window"/> has the least room for
/// that error: the estimate follows it, a quarter of the way per exchange. Ticks throughout. No game types: the checks
/// in Test/GhostGrids compile this file. One writer (<see cref="NodeClock"/>'s poll), any reader.
/// </summary>
internal sealed class ClockOffset
{
    internal const int Window = 8;

    /// <summary>Two exchanges with one clock differ by at most half their round trips; this much more is drift between
    /// them and the grain of the timers. Past it the other clock was set, and what was measured before is void.</summary>
    private const long SlackTicks = 10 * TimeSpan.TicksPerMillisecond;

    private readonly (long Offset, long RoundTrip)[] m_window = new (long, long)[Window];
    private int m_count;
    private int m_next;
    private long m_ticks;
    private long m_roundTrip;

    /// <summary>Their clock minus this one.</summary>
    internal long Ticks => Volatile.Read(ref m_ticks);

    /// <summary>The round trip of the exchange the estimate follows: the offset is right within half of it.</summary>
    internal long RoundTripTicks => Volatile.Read(ref m_roundTrip);
    internal long Samples { get; private set; }

    /// <summary>How often the other clock was found set to another time.</summary>
    internal long Steps { get; private set; }

    internal void Add(long sent, long theirReceived, long theirSent, long received)
    {
        long roundTrip = Math.Max(0, received - sent - (theirSent - theirReceived));
        long offset = (theirReceived - sent + (theirSent - received)) / 2;
        (long Offset, long RoundTrip) best = Best();
        bool stepped =
            m_count > 0
            && Math.Abs(offset - best.Offset) > (roundTrip + best.RoundTrip) / 2 + SlackTicks;
        if (stepped)
        {
            m_count = m_next = 0;
            Steps++;
        }
        bool first = m_count == 0;
        m_window[m_next] = (offset, roundTrip);
        m_next = (m_next + 1) % Window;
        m_count = Math.Min(m_count + 1, Window);
        best = Best();
        Volatile.Write(ref m_ticks, first ? offset : m_ticks + (best.Offset - m_ticks) / 4);
        Volatile.Write(ref m_roundTrip, best.RoundTrip);
        Samples++;
    }

    private (long Offset, long RoundTrip) Best()
    {
        (long Offset, long RoundTrip) best = m_window[0];
        for (int index = 1; index < m_count; index++)
            if (m_window[index].RoundTrip < best.RoundTrip)
                best = m_window[index];
        return best;
    }
}
