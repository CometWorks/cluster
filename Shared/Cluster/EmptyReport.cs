using System;

namespace ClusterPlugin;

/// <summary>
/// SE-3181: when a closing node may exit. It reports itself Empty once its finals are in, and the Registry's yes ends
/// it. That answer can get lost while the Registry keeps the node as Empty; the next heartbeat then says so, and that
/// is the same yes. A node that never sent the report doesn't exit on an Empty row.
/// </summary>
internal sealed class EmptyReport
{
    private bool m_sent;

    /// <param name="closed">The heartbeat answer has the node Closed.</param>
    /// <param name="empty">The heartbeat answer has the node Empty.</param>
    /// <param name="finalsIn">Whether every final save of this node is registered.</param>
    /// <param name="post">Sends the report; returns only when the Registry accepted it.</param>
    public bool Accepted(bool closed, bool empty, Func<bool> finalsIn, Action post)
    {
        if (empty)
            return m_sent;
        if (!closed || !finalsIn())
            return false;
        m_sent = true;
        post();
        return true;
    }
}
