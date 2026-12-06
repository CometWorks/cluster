using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;

namespace ClusterPlugin;

/// <summary>
/// SE-2445, World Authority: refuses voxel journal entries written by a node epoch the Registry has as Dead. Such an
/// epoch ran on after its partitions were recovered from saves (a region host cut off past its window, a hung node),
/// and its outbox sends that timeline's edits when it can reach the World Authority again, before its heartbeat gets
/// the 409, or from a restarted process on the same data root. Its grids were rolled back, so its terrain edits are
/// too.
/// <para>
/// The answer comes from the Registry's node rows (<c>/registry/nodes</c>), read at most once per <see cref="MaxAge"/>
/// (a link that returns or a restart takes longer than that, so the Dead row is in the copy by then). An epoch is Dead when its row says so, or when it
/// is at or below the row's <c>DeadEpoch</c>, the newest epoch of that node that was Dead or replaced while live.
/// An epoch that ended Closed, a node the Registry does not list and an entry without an epoch (a 0.3.5x node, an
/// entry a 0.3.5x node left in the outbox) are accepted, as before. A Registry that cannot be read keeps the last
/// copy; with none yet the append fails and the node retries it.
/// </para>
/// </summary>
internal sealed class VoxelEpochFence(Func<VoxelEpochFence.Row[]> fetch, Func<long> milliseconds = null)
{
    internal readonly record struct Row(string Node, long Epoch, bool Dead, long DeadEpoch);

    internal static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(1);

    private readonly Func<long> m_milliseconds =
        milliseconds ?? (() => (long)(Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency));
    private readonly object m_sync = new();
    private Dictionary<string, Row> m_rows;
    private long m_read;

    public bool Refuses(string node, long epoch)
    {
        if (string.IsNullOrEmpty(node) || epoch <= 0)
            return false;
        lock (m_sync)
        {
            long now = m_milliseconds();
            // A failed read is not retried for MaxAge either, so a Gateway outage costs one request a second.
            if (m_rows == null || now - m_read >= MaxAge.TotalMilliseconds)
            {
                m_read = now;
                try
                {
                    m_rows = fetch().ToDictionary(x => x.Node, StringComparer.Ordinal);
                }
                catch (Exception) when (m_rows != null) { }
            }
            return m_rows.TryGetValue(node, out Row row)
                && (epoch <= row.DeadEpoch || epoch == row.Epoch && row.Dead);
        }
    }

    /// <summary>The rows of <c>/registry/nodes</c>. State is a number there (2 is Dead); a name is read too.</summary>
    public static Row[] Parse(JsonElement nodes) =>
        nodes
            .EnumerateArray()
            .Select(node => new Row(
                node.GetProperty("Node").GetString(),
                node.GetProperty("Epoch").GetInt64(),
                node.GetProperty("State") is var state
                    && (
                        state.ValueKind == JsonValueKind.Number
                            ? state.GetInt32() == 2
                            : state.GetString() == "Dead"
                    ),
                node.TryGetProperty("DeadEpoch", out JsonElement dead) ? dead.GetInt64() : 0
            ))
            .ToArray();
}

/// <summary>SE-2445: the World Authority refused a voxel journal entry of a Dead epoch. Answered 409.</summary>
internal sealed class VoxelEpochFencedException(string node, long epoch)
    : InvalidOperationException(
        "voxel-epoch-fenced: node " + node + " epoch " + epoch + " is Dead in the Registry"
    );
