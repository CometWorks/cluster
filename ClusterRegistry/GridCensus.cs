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

internal sealed partial class DirectGateway
{
    /// <summary>Per node: its incarnation, when it answered the census, and that report with its grids. Census loop only.</summary>
    private readonly Dictionary<
        string,
        (long Epoch, DateTime At, PartitionReport Report)
    > _gridReports = new(StringComparer.Ordinal);
    private volatile GridCensusSnapshot? _gridCensus;

    /// <summary>census.gridsSeconds: seconds between census rounds, 0 = off.</summary>
    private double GridCensusSeconds => OfflineConfig("census.gridsSeconds", 10);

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
    /// One round: every node that owns a partition, Active or Closed and still draining, is asked for its report with
    /// grids (<c>?grids=1</c>, which only this poll pays for). A node that does not answer keeps its last report, which
    /// ages out into unknown.
    /// </summary>
    private async Task PollGridCensus(double seconds)
    {
        PartitionOwnership[] partitions = _registry!.Partitions();
        HashSet<string> owners = [.. partitions.Select(x => x.Node).OfType<string>()];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Task.WhenAll(
            _registry
                .Nodes()
                .Where(node => owners.Contains(node.Node) && node.ControlEndpoint != null)
                .Select(async node =>
                {
                    try
                    {
                        string json = await _http.GetStringAsync(
                            ClusterUrl(StripScheme(node.ControlEndpoint!), "partitions?grids=1"),
                            timeout.Token
                        );
                        PartitionReport report = JsonSerializer.Deserialize<PartitionReport>(json)!;
                        lock (_gridReports)
                            _gridReports[node.Node] = (node.Epoch, DateTime.UtcNow, report);
                    }
                    catch (Exception error)
                        when (error
                                is HttpRequestException
                                    or OperationCanceledException
                                    or JsonException
                        ) { }
                })
        );
        foreach (string gone in _gridReports.Keys.Where(x => !owners.Contains(x)).ToArray())
            _gridReports.Remove(gone);
        DateTime now = DateTime.UtcNow;
        _gridCensus = BuildGridCensus(
            partitions,
            _gridReports,
            _registry.OfflineGrids(null).Grids,
            _registry.OfflineGridsUnknown(),
            now - GridCensusStale(seconds),
            now
        );
    }

    /// <summary>
    /// The census by registry ownership: an owned partition's rows come only from its owner's report (that incarnation,
    /// no older than <paramref name="staleBefore"/>); one whose owner has no such report, does not list it or lists it
    /// with pending members (grids null) is unknown, and so is an offline row whose grids are not read yet unless its
    /// partition is owned and known. Offline rows follow, each grid once: an online row wins over a stale offline one.
    /// </summary>
    internal static GridCensusSnapshot BuildGridCensus(
        IEnumerable<PartitionOwnership> partitions,
        IReadOnlyDictionary<string, (long Epoch, DateTime At, PartitionReport Report)> reports,
        IEnumerable<OfflineGridRow> offline,
        IEnumerable<ulong> offlineUnknown,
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
        var listed = new Dictionary<string, Dictionary<ulong, PartitionInfo>>(
            StringComparer.Ordinal
        );
        foreach ((string node, (long _, DateTime at, PartitionReport report)) in reports)
            if (at >= staleBefore)
            {
                listed[node] = [];
                foreach (PartitionInfo partition in report.Partitions)
                    listed[node][partition.Id] = partition;
            }
        var unknown = new HashSet<ulong>(offlineUnknown);
        var grids = new Dictionary<long, Admin.GridCensusRow>();
        DateTime oldest = now;
        foreach (PartitionOwnership owner in partitions)
        {
            if (owner.Node == null)
                continue;
            if (
                listed.TryGetValue(owner.Node, out var known)
                && reports[owner.Node].Epoch == owner.Epoch
                && known.TryGetValue(owner.Partition, out PartitionInfo? partition)
                && partition.Grids is { } rows
            )
            {
                unknown.Remove(owner.Partition);
                if (reports[owner.Node].At < oldest)
                    oldest = reports[owner.Node].At;
                foreach (OfflineGrid grid in rows)
                    grids.TryAdd(grid.Id, Row(grid, owner.Partition, owner.Node, null));
            }
            else
                unknown.Add(owner.Partition);
        }
        foreach (OfflineGridRow row in offline)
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
