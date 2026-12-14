namespace ClusterRegistry;

internal sealed partial class GatewayRegistry
{
    // Experimental comparison. A null source leaves the deployed selector in place.
    internal Func<(string Node, PartitionReport Report)[]>? JoinReports;

    // A client retries while its home loads. Count that demand once, including the
    // gap between ownership and the first report with the player on the node.
    private readonly Dictionary<ulong, (ulong Partition, DateTimeOffset Until)> _waitingJoins = [];

    private void NoteJoin(ulong client, ulong partition)
    {
        if (JoinReports != null && _state.OfflinePartitions.ContainsKey(partition))
            _waitingJoins[client] = (partition, _clock() + OfflineLoadRequestTtl);
    }

    // One game thread is 1,000,000 sim-us/s. Reserve at least 1% per joining
    // client and use 0.1% per member until a partition has a measured cost.
    internal static long JoinWork(long measured, long members, int clients) =>
        Math.Max(measured > 0 ? measured : Math.Max(1, members) * 1000, clients * 10000L);

    private Func<string, ulong, long> JoinCosts(
        DateTimeOffset now,
        (string Node, PartitionReport Report)[] reports
    )
    {
        var joining = _waitingJoins
            .Where(x => x.Value.Until > now)
            .ToLookup(x => x.Value.Partition, x => x.Key);
        Dictionary<(string, ulong), PartitionInfo> measured = [];
        foreach (var (node, report) in reports)
        foreach (var info in report.Partitions)
            measured[(node, info.Id)] = info;

        return (node, partition) =>
        {
            _state.OfflinePartitions.TryGetValue(partition, out var row);
            measured.TryGetValue((node, partition), out var info);
            int clients = joining[partition].Union(info?.Clients ?? []).Count();
            if (row?.LoadReason == "join")
                clients = Math.Max(1, clients);
            long cost = info?.SimLoadUs is > 0 ? info.SimLoadUs : row?.LastSimLoadUs ?? 0;
            long members = info?.MemberCount is > 0
                ? info.MemberCount
                : row?.Members.Length ?? _state.PartitionWeights.GetValueOrDefault(partition);
            return JoinWork(cost, members, clients);
        };
    }
}
