namespace Shared.Tools;

/// <summary>Lets one log line through per interval and counts the lines held back in between, so the next line can
/// say how many. Not thread safe: the caller locks.</summary>
internal struct LogGate(long intervalMs)
{
    private long m_next = long.MinValue;
    private int m_held;

    /// <summary>True when a line may be written at nowMs (any steady millisecond clock); held is the number of
    /// lines held back since the last one written.</summary>
    public bool Pass(long nowMs, out int held)
    {
        if (nowMs < m_next)
        {
            m_held++;
            held = 0;
            return false;
        }
        m_next = nowMs + intervalMs;
        held = m_held;
        m_held = 0;
        return true;
    }
}
