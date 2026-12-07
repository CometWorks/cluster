using System.Text.Json.Serialization;

namespace CometWorks.ClusterGateway.AdminContract.V1;

/// <summary>
/// GET /admin/v1/grids, available only with capabilities.features.gridCensus == "v1". AgeSeconds = of the oldest node
/// report the online rows come from. Unknown = partitions whose grids are not known: owned ones whose owner has not
/// reported them within the staleness bound, or reported them with members still loading, and offline ones not read
/// from their Final yet; with a partition filter, 1 or 0 for that partition. The answer is incomplete while it is not 0.
/// NextCursor = pass it as cursor for the next page; null on the last one.
/// </summary>
public sealed record GridCensus(
    double AgeSeconds,
    int Unknown,
    GridCensusRow[] Grids,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? NextCursor
);

/// <summary>
/// One grid, subgrids included. Owners = the big owners. Online rows carry the owning Node; offline rows carry
/// OfflineAt (the freeze) and, when the freeze recorded them, the nullable facts after it. Null fields are left out.
/// </summary>
public sealed record GridCensusRow(
    long Id,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name,
    bool Large,
    bool Static,
    int Blocks,
    double X,
    double Y,
    double Z,
    long[] Owners,
    ulong Partition,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Node,
    bool Offline,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        DateTimeOffset? OfflineAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? MassKg,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Group,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Functional,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Powered,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Station
);
