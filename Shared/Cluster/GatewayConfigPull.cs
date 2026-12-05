using System;
using System.Text.Json;

namespace ClusterPlugin;

/// <summary>
/// HandoverImprovements.md §2: the gateway's handover-config document wins. A node that missed the PUT fan-out, or
/// refused it because the document names a key this build does not know, converges by pulling the document when a
/// heartbeat answer names a revision it has not applied. SE-2036: both heartbeats offer their answer here. The World
/// Authority runs only the registration heartbeat, which did not pull, so a push it refused was lost until its next start.
/// </summary>
internal sealed class GatewayConfigPull
{
    private readonly object m_lock = new object();
    private long m_applied = -1;

    /// <summary>
    /// Fetches and applies the document when the heartbeat names another revision than the last one applied. Returns
    /// whether it fetched. Only an applied revision is latched: latching it regardless turned an unreadable document
    /// into a permanent, silent divergence (w22, 2026-08-21). An exception of <paramref name="fetch"/> passes through.
    /// </summary>
    public bool Offer(
        JsonElement heartbeat,
        Func<JsonDocument> fetch,
        Func<JsonElement, bool> apply
    )
    {
        if (
            !heartbeat.TryGetProperty("HandoverConfigRevision", out JsonElement revision)
            || revision.ValueKind != JsonValueKind.Number
        )
            return false;
        long wanted = revision.GetInt64();
        lock (m_lock)
        {
            if (wanted == m_applied)
                return false;
            using JsonDocument config = fetch();
            if (apply(config.RootElement))
                m_applied = wanted;
            return true;
        }
    }
}
