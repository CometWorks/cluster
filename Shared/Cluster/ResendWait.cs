using System;

namespace ClusterPlugin;

/// <summary>
/// SE-2849: how long a client back from a link loss is left to receive what is on its way, before
/// <see cref="ResumedClientView"/> takes the rest for lost. A part of a stream can be 1 MB, and the client answers only
/// when it has all of it, so silence alone says nothing about a slow client. The wait is the interval plus the time the
/// bytes take at 50 KB/s, 40 s at most, and it starts again whenever something arrived or the next part went out.
/// Self-test <c>resend-wait</c>.
/// </summary>
internal sealed class ResendWait
{
    private const double SlowBytesPerSecond = 50_000;
    private const double SlowMaxSeconds = 40;

    private readonly int m_seconds;
    private (int Pending, long BitsLeft) m_last = (-1, 0);
    private DateTime m_since;

    public ResendWait(int seconds, DateTime now)
    {
        m_seconds = seconds;
        m_since = now;
    }

    /// <param name="sent">Replicables whose answer is awaited.</param>
    /// <param name="pending">Those and the ones not sent yet.</param>
    /// <param name="bytes">The size of the sent ones.</param>
    /// <param name="bitsLeft">What the node still has to send of all.</param>
    public bool Over(DateTime now, int sent, int pending, long bytes, long bitsLeft)
    {
        bool first = m_last.Pending < 0;
        if (m_last != (pending, bitsLeft))
        {
            m_last = (pending, bitsLeft);
            // The first look has nothing to compare with; it only knows the time since the resume.
            if (!first)
                m_since = now;
        }
        return sent != 0
            && (now - m_since).TotalSeconds
                >= m_seconds + Math.Min(bytes / SlowBytesPerSecond, SlowMaxSeconds);
    }
}
