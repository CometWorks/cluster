#nullable enable
using System.Threading;

namespace ClusterPlugin;

internal sealed class MaintenancePause
{
    private volatile string? m_requested;
    private volatile string? m_held;
    private long m_pulse;

    internal string? Held => m_held;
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
}
