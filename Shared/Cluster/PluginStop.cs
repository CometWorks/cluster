using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace ClusterPlugin;

/// <summary>
/// SE-3353: the plugins' own stop, once, when the Registry closes this node. A node ends with a plain process exit, so
/// this is where a plugin finishes what it still has to send. Every handler runs on a thread of its own, so one that
/// hangs holds up no other plugin. The node waits for them before it reports itself Empty, because a host may kill an
/// Empty node at once and the Gateway leaves when every node is Empty. The wait ends at the limit, counted from the
/// close: a handler that takes longer runs on until the process exits.
/// </summary>
internal sealed class PluginStop
{
    private readonly Action<string> m_log;
    private readonly object m_sync = new object();
    private readonly List<string> m_running = new List<string>();
    private long m_startedMs;
    private long m_limitMs;
    private bool m_begun;
    private bool m_over;

    public PluginStop(Action<string> log) => m_log = log;

    /// <summary>Starts the handlers; every call after the first does nothing.</summary>
    /// <param name="handlers">Each handler with the plugin's name for the log.</param>
    /// <param name="limitMs">How long after this call the node waits for them at most.</param>
    public void Begin(IReadOnlyCollection<(string Plugin, Action Stop)> handlers, long limitMs)
    {
        lock (m_sync)
        {
            if (m_begun)
                return;
            m_begun = true;
            m_startedMs = Environment.TickCount64;
            m_limitMs = limitMs;
            m_over = handlers.Count == 0;
            m_running.AddRange(handlers.Select(x => x.Plugin));
        }
        foreach ((string plugin, Action stop) in handlers)
            new Thread(() => Run(plugin, stop))
            {
                IsBackground = true,
                Name = "ClusterPluginStop",
            }.Start();
    }

    private void Run(string plugin, Action stop)
    {
        try
        {
            stop();
        }
        catch (Exception exception)
        {
            m_log("plugin stop: " + plugin + " failed: " + exception);
        }
        lock (m_sync)
        {
            m_running.Remove(plugin);
            if (m_running.Count == 0 && !m_over)
            {
                m_over = true;
                m_log("plugin stop: done after " + Elapsed + " ms");
            }
            Monitor.PulseAll(m_sync);
        }
    }

    private long Elapsed => Environment.TickCount64 - m_startedMs;

    /// <summary>
    /// Whether the node may leave: every handler returned, the limit passed, or there was nothing to wait for.
    /// </summary>
    /// <param name="waitMs">Waits this long for them first, so that quick handlers don't cost the caller a round.</param>
    public bool Over(int waitMs = 0)
    {
        lock (m_sync)
        {
            if (!m_begun || m_over)
                return true;
            long left = m_limitMs - Elapsed;
            if (waitMs > 0 && left > 0)
            {
                Monitor.Wait(m_sync, (int)Math.Min(waitMs, left));
                if (m_over)
                    return true;
                left = m_limitMs - Elapsed;
            }
            if (left > 0)
                return false;
            m_over = true;
            m_log(
                "plugin stop: ERROR: not done after "
                    + Elapsed
                    + " ms, the node leaves without waiting for "
                    + string.Join(", ", m_running)
            );
            return true;
        }
    }
}
