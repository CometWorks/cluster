namespace CometWorks.ClusterGateway.AdminContract.V1;

/// <summary>
/// GET /admin/v1/grids, available only with capabilities.features.gridCensus == "v1". AgeSeconds = since the complete
/// partition report pass the online rows come from. Unknown = partitions whose grids are not known: offline ones not read
/// from their Final yet, online ones on a node that predates the census. The answer is incomplete while it is not 0.
/// </summary>
public sealed record GridCensus(double AgeSeconds, int Unknown, GridCensusRow[] Grids);

/// <summary>
/// One grid, subgrids included. Owners = the big owners. Online rows carry the reporting Node; offline rows carry
/// OfflineAt (the freeze) and, when the freeze recorded them, the nullable facts after it.
/// </summary>
public sealed record GridCensusRow(
    long Id,
    string? Name,
    bool Large,
    bool Static,
    int Blocks,
    double X,
    double Y,
    double Z,
    long[] Owners,
    ulong Partition,
    string? Node,
    bool Offline,
    DateTimeOffset? OfflineAt,
    double? MassKg,
    long? Group,
    bool? Functional,
    bool? Powered,
    bool? Station
);
