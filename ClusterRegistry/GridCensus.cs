using System.Net;
using System.Text.Json;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

/// <summary>
/// One round of the grid census: when it was built, the oldest node report its online rows come from, the partitions
/// whose grids are not known, and every grid ordered by id.
/// </summary>
internal sealed record GridCensusSnapshot(
    DateTime BuiltAt,
    DateTime OldestReport,
    HashSet<ulong> Unknown,
    Admin.GridCensusRow[] Grids
);

/// <summary>A node's answer to the census poll: the incarnation asked, when it answered, and its report with grids.</summary>
internal sealed record NodeGridReport(long Epoch, DateTime At, PartitionReport Report);

/// <summary>
/// The partition table as the grid census reads it, under one lock: each live partition's owner by partition id; the
/// partitions whose grids the table can't tell (nobody owns them and they are not offline, or an offline row whose grids
/// are not read yet); and the grids of the offline rows.
/// </summary>
internal sealed record GridCensusTable(
    (ulong Partition, string Node, long Epoch)[] Owned,
    ulong[] Unknown,
    OfflineGridRow[] Offline
);

internal sealed partial class GatewayRegistry
{
    public GridCensusTable GridCensusTable()
    {
        lock (_lock)
        {
            var owned = new List<(ulong, string, long)>();
            var unknown = new List<ulong>();
            foreach (PartitionOwnership row in _state.Partitions.Values)
                if (IsRetired(row.Partition))
                    continue;
                else if (row.Node != null)
                    owned.Add((row.Partition, row.Node, row.Epoch));
                else if (!_state.OfflinePartitions.ContainsKey(row.Partition))
                    unknown.Add(row.Partition);
            OfflineGridsAnswer offline = OfflineGrids(null);
            unknown.AddRange(
                _state
                    .OfflinePartitions.Values.Where(row => row.Grids == null)
                    .Select(row => row.Partition)
            );
            return new([.. owned.OrderBy(x => x.Item1)], [.. unknown], offline.Grids);
        }
    }
}

internal sealed partial class DirectGateway
{
    /// <summary>Each node's last answer to the census poll. Census loop only.</summary>
    private readonly Dictionary<string, NodeGridReport> _gridReports = new(StringComparer.Ordinal);
    private volatile GridCensusSnapshot? _gridCensus;

    /// <summary>census.gridsSeconds: seconds between census rounds, 0 = off; outside 0..3600 the default.</summary>
    private double GridCensusSeconds =>
        OfflineConfig("census.gridsSeconds", 10) is var seconds && seconds is >= 0 and <= 3600
            ? seconds
            : 10;

    /// <summary>A node report older than this counts its partitions as unknown; a census this old is not answered.</summary>
    private static TimeSpan GridCensusStale(double seconds) =>
        TimeSpan.FromSeconds(Math.Max(30, 3 * seconds));

    private async Task RunGridCensus()
    {
        while (_running)
        {
            double seconds = GridCensusSeconds;
            try
            {
                if (seconds > 0)
                    await PollGridCensus(seconds);
                else
                {
                    _gridCensus = null;
                    _gridReports.Clear();
                }
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("Grid census: " + SecretRedactor.Redact(error.Message));
            }
            await Task.Delay(TimeSpan.FromSeconds(seconds > 0 ? seconds : 5));
        }
    }

    /// <summary>
    /// One round: every regular node, Active or Closed and still draining, is asked for its report with grids
    /// (<c>?grids=1</c>, which only this poll pays for; gzipped from a node across a region link). A node that does not
    /// answer keeps its last report, which ages out into unknown. The partition table is read after the answers, so a
    /// partition that changed hands meanwhile is unknown rather than missing.
    /// </summary>
    private async Task PollGridCensus(double seconds)
    {
        NodeRegistration[] nodes =
        [
            .. _registry!
                .Nodes()
                .Where(node =>
                    node is { Role: NodeRole.Regular, State: NodeState.Active or NodeState.Closed }
                    && node.ControlEndpoint != null
                ),
        ];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        (string Node, NodeGridReport? Report)[] answers = await Task.WhenAll(
            nodes.Select(async node =>
            {
                try
                {
                    // Across a region link the answer comes gzipped (CaptureBody); a node without it answers plain.
                    string action = CaptureAcrossRegions(node.Node)
                        ? "partitions?grids=1&encoding=gzip"
                        : "partitions?grids=1";
                    using HttpResponseMessage response = await _http.GetAsync(
                        ClusterUrl(StripScheme(node.ControlEndpoint!), action),
                        timeout.Token
                    );
                    response.EnsureSuccessStatusCode();
                    byte[] body = CaptureBody(
                        response,
                        await response.Content.ReadAsByteArrayAsync(timeout.Token)
                    );
                    return (
                        node.Node,
                        new NodeGridReport(
                            node.Epoch,
                            DateTime.UtcNow,
                            JsonSerializer.Deserialize<PartitionReport>(body)!
                        )
                    );
                }
                catch (Exception error)
                    when (error
                            is HttpRequestException
                                or OperationCanceledException
                                or JsonException
                    )
                {
                    return (node.Node, (NodeGridReport?)null);
                }
            })
        );
        foreach (
            string gone in _gridReports
                .Keys.Where(x => !nodes.Any(node => node.Node == x))
                .ToArray()
        )
            _gridReports.Remove(gone);
        foreach ((string node, NodeGridReport? report) in answers)
            if (report != null)
                _gridReports[node] = report;
        DateTime now = DateTime.UtcNow;
        _gridCensus = BuildGridCensus(
            _registry.GridCensusTable(),
            _gridReports,
            now - GridCensusStale(seconds),
            now
        );
    }

    /// <summary>
    /// The census by registry ownership: an owned partition's rows come only from its owner's report (that incarnation,
    /// no older than <paramref name="staleBefore"/>); one whose owner has no such report, does not list it or lists it
    /// with pending members (grids null) is unknown, as are the table's own unknowns unless owned and known. Offline
    /// rows follow, each grid once: an online row wins over a stale offline one, and a grid two owned partitions list
    /// at once (a transfer between their owners' reports) is listed under the lower partition id.
    /// </summary>
    internal static GridCensusSnapshot BuildGridCensus(
        GridCensusTable table,
        IReadOnlyDictionary<string, NodeGridReport> reports,
        DateTime staleBefore,
        DateTime now
    )
    {
        static Admin.GridCensusRow Row(
            OfflineGrid grid,
            ulong partition,
            string? node,
            DateTimeOffset? offlineAt
        ) =>
            new(
                grid.Id,
                grid.Name,
                grid.Large,
                grid.Static,
                grid.Blocks,
                grid.X,
                grid.Y,
                grid.Z,
                grid.Owners,
                partition,
                node,
                offlineAt != null,
                offlineAt,
                grid.MassKg,
                grid.Group,
                grid.Functional,
                grid.Powered,
                grid.Station
            );
        var unknown = new HashSet<ulong>(table.Unknown);
        var grids = new Dictionary<long, Admin.GridCensusRow>();
        DateTime oldest = now;
        foreach ((ulong partition, string node, long epoch) in table.Owned)
        {
            if (
                reports.TryGetValue(node, out NodeGridReport? report)
                && report.Epoch == epoch
                && report.At >= staleBefore
                && report.Report.Partitions.FirstOrDefault(x => x.Id == partition)?.Grids
                    is { } rows
            )
            {
                unknown.Remove(partition);
                if (report.At < oldest)
                    oldest = report.At;
                foreach (OfflineGrid grid in rows)
                    grids.TryAdd(grid.Id, Row(grid, partition, node, null));
            }
            else
                unknown.Add(partition);
        }
        foreach (OfflineGridRow row in table.Offline)
            grids.TryAdd(row.Grid.Id, Row(row.Grid, row.Partition, null, row.OfflineAt));
        return new(now, oldest, unknown, [.. grids.Values.OrderBy(x => x.Id)]);
    }

    /// <summary>
    /// GET /admin/v1/grids: the last census round, of one big owner and one partition or all, a page of rows by id after
    /// <c>cursor</c>. 503 while the census is off, before its first round, or when its last round is older than the
    /// staleness bound: no answer is not "no grids".
    /// </summary>
    private void AdminGrids(HttpListenerContext context)
    {
        long? owner = ParseLong(context, "owner");
        long? cursor = ParseLong(context, "cursor");
        long limit = ParseLong(context, "limit") ?? 1000;
        if (limit is < 1 or > 10000)
            throw new ArgumentException("Query parameter 'limit' must be between 1 and 10000");
        string? rawPartition = context.Request.QueryString["partition"];
        ulong? partition = null;
        if (rawPartition != null)
            partition = ulong.TryParse(rawPartition, out ulong parsed)
                ? parsed
                : throw new ArgumentException("Query parameter 'partition' must be a partition id");
        double seconds = GridCensusSeconds;
        if (
            seconds <= 0
            || _gridCensus is not { } census
            || DateTime.UtcNow - census.BuiltAt > GridCensusStale(seconds)
        )
        {
            WriteAdminError(
                context,
                503,
                "census_unavailable",
                "The grid census is off (census.gridsSeconds 0), has not run yet, or its last round is stale."
            );
            return;
        }
        Admin.GridCensusRow[] page =
        [
            .. census
                .Grids.Where(row =>
                    (cursor == null || row.Id > cursor)
                    && (owner == null || row.Owners.Contains(owner.Value))
                    && (partition == null || row.Partition == partition)
                )
                .Take((int)limit + 1),
        ];
        bool more = page.Length > limit;
        WriteAdminEnvelope(
            context,
            new Admin.GridCensus(
                Math.Round(Math.Max(0, (DateTime.UtcNow - census.OldestReport).TotalSeconds), 1),
                partition == null ? census.Unknown.Count
                    : census.Unknown.Contains(partition.Value) ? 1
                    : 0,
                more ? page[..(int)limit] : page,
                more ? page[(int)limit - 1].Id : null
            )
        );
    }
}
