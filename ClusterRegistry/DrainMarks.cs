namespace ClusterRegistry;

/// <summary>
/// T-0235: nodes a drain is emptying, with when. A drain moves a node's partitions off one by one through
/// /handover?drain=true and closes the node only at the end, and its paced moves outlast the 90 s spare-activation
/// window of GatewayRegistry.RotationCause: on 2026-09-24 14:42:17 (rotation 12, 92 s after node-4's activation) the
/// balancer pinned partition 65715 INTO node-3 while node-3 was being drained; it went unowned at the close and was
/// recovered from its Final save. Each drain move re-arms the mark for <c>window</c>, so balancing stays paused, and
/// pins into the node are dropped, for as long as the drain keeps moving.
///
/// SE-2199: a mark refreshed for longer than <c>bound</c> in a row stops counting and warns once. Every plain operator
/// handover used to mark its source, so the region soak's handover every 30 s paused balancing for 45 minutes, unlogged.
/// </summary>
internal sealed class DrainMarks(
    Func<DateTime> clock,
    TimeSpan window,
    TimeSpan bound,
    Action<string> warn
)
{
    private sealed class Mark(DateTime at)
    {
        public DateTime First = at;
        public DateTime Last = at;
        public bool Warned;
    }

    private readonly Dictionary<string, Mark> _marks = new(StringComparer.Ordinal);

    public void Note(string node)
    {
        DateTime now = clock();
        lock (_marks)
        {
            if (_marks.TryGetValue(node, out Mark? mark) && now - mark.Last < window)
                mark.Last = now;
            else
                _marks[node] = new Mark(now);
        }
    }

    /// <summary>The nodes a drain marked within the window, sorted.</summary>
    public string[] Draining()
    {
        DateTime now = clock();
        List<string> draining = [];
        lock (_marks)
            foreach ((string node, Mark mark) in _marks)
            {
                if (now - mark.Last >= window)
                    continue;
                if (now - mark.First <= bound)
                    draining.Add(node);
                else if (!mark.Warned)
                {
                    mark.Warned = true;
                    warn(
                        $"WARNING: {node} has been marked as a drain source for {(now - mark.First).TotalMinutes:0.0} min in a row; "
                            + "it no longer pauses balancing (SE-2199)"
                    );
                }
            }
        draining.Sort(StringComparer.Ordinal);
        return [.. draining];
    }
}
