#nullable enable
using System.Threading;

namespace ClusterPlugin;

internal sealed class MaintenancePause
{
    private volatile string? m_requested;
    private volatile string? m_held;
    private long m_pulse;

    // SE-2943: counts the holds; the number of the hold a heartbeat built while held got its answer in.
    private long m_hold;
    private long m_reported;

    internal string? Held => m_held;
    internal bool Requested => m_requested != null;
    internal long Pulse => Interlocked.Read(ref m_pulse);

    internal void Request(string? id) => m_requested = string.IsNullOrEmpty(id) ? null : id;

    // Only the game thread can acknowledge a pause. A heartbeat thread can survive a deadlock.
    internal bool BeforeFrame(bool ready)
    {
        string? id = m_requested;
        if (id == null)
        {
            m_held = null;
            return false;
        }
        if (!ready && m_held == null)
            return false;
        Interlocked.Increment(ref m_pulse);
        if (m_held == null)
            Interlocked.Increment(ref m_hold);
        m_held = id;
        return true;
    }

    // A held game thread waiting out a command freeze is alive and simulates nothing, so it acknowledges the
    // current phase from the wait. Otherwise the freeze's fresh ID would go unanswered until stall detection drains it.
    internal void WhileWaiting()
    {
        string? id = m_requested;
        if (id == null || m_held == null)
            return;
        Interlocked.Increment(ref m_pulse);
        m_held = id;
    }

    /// <summary>SE-2943: the hold a heartbeat is built in, 0 when the game thread runs. Read before the heartbeat
    /// samples the node's units and bodies: from then on they are the held state.</summary>
    internal long Frozen => m_held != null ? Interlocked.Read(ref m_hold) : 0;

    /// <summary>SE-2943: the heartbeat built in hold <paramref name="frozen"/> was answered: the Registry has its unit
    /// and body reports of the held state.</summary>
    internal void Answered(long frozen)
    {
        if (frozen != 0)
            Interlocked.Exchange(ref m_reported, frozen);
    }

    /// <summary>
    /// SE-2943: the pause ID the heartbeat acknowledges, or null. The game thread holds, and nothing it started before
    /// the hold can still reach the Registry: no unit save, regroup or load is on its way
    /// (<paramref name="writesSettled"/>), and a heartbeat with the held unit and body reports was answered. So once
    /// every node acknowledges, the Registry's unit rows and saves stay as they are until the pause ends. A thread
    /// held in an earlier hold (the pause ended in between) has to report again.
    /// </summary>
    internal string? Acknowledgment(bool writesSettled)
    {
        string? held = m_held;
        return
            held != null
            && writesSettled
            && Interlocked.Read(ref m_reported) == Interlocked.Read(ref m_hold)
            ? held
            : null;
    }
}
