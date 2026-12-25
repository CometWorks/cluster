using System;

namespace ClusterPlugin;

/// <summary>
/// SE-3181: a save's registration, done once however often the steps after it are retried. The Registry refuses a save of
/// a node it has as Empty, so a World Authority whose Empty answer got lost must not register its Final again.
/// </summary>
internal sealed class RegisterOnce
{
    private bool m_done;

    public void Run(Action register)
    {
        if (m_done)
            return;
        register();
        m_done = true;
    }
}
