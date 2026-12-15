using System;
using System.Collections.Generic;

namespace ClusterPlugin;

// The WA can see its own send queue, but not the Gateway's queue across a region link.
// A gap during catch-up must not restart retries for every snapshot still in transit.
internal sealed class SnapshotRequests
{
    private readonly Dictionary<string, (double Next, int Delay)> pending = new(
        StringComparer.Ordinal
    );

    internal IEnumerable<string> Keys => pending.Keys;
    internal int Count => pending.Count;

    internal void Add(string subsystem) => pending.TryAdd(subsystem, (0, 1000));

    internal void Remove(string subsystem) => pending.Remove(subsystem);

    internal void Clear() => pending.Clear();

    internal string[] Due(double now, bool acrossRegions)
    {
        List<string> due = null;
        foreach (var request in pending)
            if (request.Value.Next <= now)
                (due ??= new()).Add(request.Key);
        if (due == null)
            return Array.Empty<string>();
        foreach (string key in due)
        {
            int delay = acrossRegions ? pending[key].Delay : 1000;
            pending[key] = (now + delay, acrossRegions ? Math.Min(delay * 2, 30000) : 1000);
        }
        return due.ToArray();
    }
}
