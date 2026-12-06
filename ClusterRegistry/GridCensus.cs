using System.Net;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

internal sealed partial class DirectGateway
{
    /// <summary>
    /// GET /admin/v1/grids: the grids online on every serving node (the last COMPLETE report pass, as the NPC census reads
    /// it) plus those in offline partitions, of one big owner and one partition or all. Unknown also counts the online
    /// partitions of a node that predates the census. 503 before the first complete pass: no online answer is not "no
    /// grids online".
    /// </summary>
    private void AdminGrids(HttpListenerContext context)
    {
        long? owner = ParseLong(context, "owner");
        string? rawPartition = context.Request.QueryString["partition"];
        ulong? partition = null;
        if (rawPartition != null)
            partition = ulong.TryParse(rawPartition, out ulong parsed)
                ? parsed
                : throw new ArgumentException("Query parameter 'partition' must be a partition id");
        if (_lastPartitionReports is not { } reports)
        {
            WriteAdminError(
                context,
                503,
                "census_unavailable",
                "No complete partition report pass yet."
            );
            return;
        }
        OfflineGridsAnswer offline = _registry!.OfflineGrids(null);
        WriteAdminEnvelope(
            context,
            new Admin.GridCensus(
                Math.Round(Math.Max(0, (DateTime.UtcNow - reports.At).TotalSeconds), 1),
                offline.Unknown
                    + reports.Reports.Sum(x => x.Report.Partitions.Count(p => p.Grids == null)),
                [
                    .. MergeGridCensus(reports.Reports, offline.Grids)
                        .Where(row =>
                            (owner == null || row.Owners.Contains(owner.Value))
                            && (partition == null || row.Partition == partition)
                        ),
                ]
            )
        );
    }

    /// <summary>
    /// One row per grid id, online rows first. An offline row's grid that is also online (a load the table has not caught up
    /// with) counts once, as the online row; so does a grid two nodes report at once (a handover between their passes).
    /// The filters apply to the merged rows, so a stale offline row never answers for a grid that is online elsewhere.
    /// </summary>
    internal static Admin.GridCensusRow[] MergeGridCensus(
        IEnumerable<(string Node, PartitionReport Report)> reports,
        IEnumerable<OfflineGridRow> offline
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
        var grids = new Dictionary<long, Admin.GridCensusRow>();
        foreach ((string node, PartitionReport report) in reports)
        foreach (PartitionInfo partition in report.Partitions)
        foreach (OfflineGrid grid in partition.Grids ?? [])
            grids.TryAdd(grid.Id, Row(grid, partition.Id, node, null));
        foreach (OfflineGridRow row in offline)
            grids.TryAdd(row.Grid.Id, Row(row.Grid, row.Partition, null, row.OfflineAt));
        return [.. grids.Values];
    }
}
