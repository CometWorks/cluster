using System.Net;
using System.Text.Json.Serialization;

namespace ClusterRegistry;

/// <summary>
/// SE-810: one grid of an offline partition as it was at the freeze. Nothing can change it while the partition is offline, so
/// plugins can answer "whose grids are where" without loading anything: Essentials' grid list, Octahedron's salvage contracts.
/// Owners = the grid's big owners. A null fact is unknown: a row read back from a Final has no live blocks to ask.
/// Group = the smallest entity id of the grid's physical group (connectors and landing gear too). Mechanical = the same of its
/// mechanical group (rotors, pistons, hinges: one ship), so a list can show a ship docked to another as its own (SE-2492). Powered = a functional
/// working power source (a charged battery, a fueled producer, any other). Functional = a functional terminal block.
/// Station = a registered faction station. Usage = what its blocks count against their builders' block limits, null while not
/// known (SE-2021). SafeZones = its safe zone blocks whose zone was on, null while not known (SE-2477).
/// </summary>
internal sealed record OfflineGrid(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("n")] string? Name,
    [property: JsonPropertyName("l")] bool Large,
    [property: JsonPropertyName("s")] bool Static,
    [property: JsonPropertyName("b")] int Blocks,
    [property: JsonPropertyName("x")] double X,
    [property: JsonPropertyName("y")] double Y,
    [property: JsonPropertyName("z")] double Z,
    [property: JsonPropertyName("o")] long[] Owners,
    [property: JsonPropertyName("m"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        double? MassKg = null,
    [property: JsonPropertyName("g"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        long? Group = null,
    [property: JsonPropertyName("f"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        bool? Functional = null,
    [property: JsonPropertyName("p"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        bool? Powered = null,
    [property: JsonPropertyName("t"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        bool? Station = null,
    [property: JsonPropertyName("u"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        OfflineUsage[]? Usage = null,
    [property: JsonPropertyName("mg"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        long? Mechanical = null,
    [property: JsonPropertyName("sz"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        OfflineSafeZone[]? SafeZones = null
);

/// <summary>SE-2477: a safe zone block whose zone was on at the freeze: block id, owner, builder.</summary>
internal sealed record OfflineSafeZone(
    [property: JsonPropertyName("i")] long Block,
    [property: JsonPropertyName("o")] long Owner,
    [property: JsonPropertyName("b")] long Builder
)
{
    /// <summary>A row's zones; null while any of its grids' zones are unknown.</summary>
    public static OfflineSafeZone[]? All(OfflineGrid[]? grids) =>
        grids == null || grids.Any(grid => grid.SafeZones == null)
            ? null
            : [.. grids.SelectMany(grid => grid.SafeZones!)];
}

/// <summary>
/// SE-2021: what one builder's blocks add to the block limits, as MySlimBlock.AddAuthorship counts them: PCU (the definition's
/// for a functional block, 1 for one under construction), blocks, and the blocks of each type the world limits by type.
/// The World Authority adds an offline partition's usage to the PCU ledger, since its grids are loaded on no node.
/// </summary>
internal sealed record OfflineUsage(
    [property: JsonPropertyName("i")] long Builder,
    [property: JsonPropertyName("p")] int Pcu,
    [property: JsonPropertyName("b")] int Blocks,
    [property: JsonPropertyName("t"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        Dictionary<string, int>? Types = null
)
{
    /// <summary>A row's usage summed per builder; null while any of its grids' usage is unknown.</summary>
    public static OfflineUsage[]? Total(OfflineGrid[]? grids) =>
        grids == null || grids.Any(grid => grid.Usage == null)
            ? null
            :
            [
                .. grids
                    .SelectMany(grid => grid.Usage!)
                    .GroupBy(usage => usage.Builder)
                    .OrderBy(builder => builder.Key)
                    .Select(builder => new OfflineUsage(
                        builder.Key,
                        builder.Sum(usage => usage.Pcu),
                        builder.Sum(usage => usage.Blocks),
                        builder
                            .Where(usage => usage.Types != null)
                            .SelectMany(usage => usage.Types!)
                            .GroupBy(type => type.Key, StringComparer.Ordinal)
                            .ToDictionary(
                                type => type.Key,
                                type => type.Sum(x => x.Value),
                                StringComparer.Ordinal
                            )
                            is { Count: > 0 } types
                            ? types
                            : null
                    )),
            ];
}

/// <summary>A grid with the offline row it is in, as GET /registry/partitions/offline/grids answers.</summary>
internal sealed record OfflineGridRow(
    [property: JsonPropertyName("partition")] ulong Partition,
    [property: JsonPropertyName("offlineAt")] DateTimeOffset OfflineAt,
    [property: JsonPropertyName("grid")] OfflineGrid Grid
);

/// <summary>Unknown = offline rows whose grids aren't known yet, so an answer can say it is incomplete.</summary>
internal sealed record OfflineGridsAnswer(
    [property: JsonPropertyName("unknown")] int Unknown,
    [property: JsonPropertyName("grids")] OfflineGridRow[] Grids
);

internal sealed record OfflineGridsRequest(
    ulong Partition,
    long Generation,
    long Sequence,
    OfflineGrid[] Grids
);

internal sealed partial class GatewayRegistry
{
    /// <summary>The grids in offline partitions, of one big owner or all. A row a load has claimed is still listed until it
    /// drops: the caller prefers what the nodes report for the same id.</summary>
    public OfflineGridsAnswer OfflineGrids(long? owner)
    {
        lock (_lock)
            return new OfflineGridsAnswer(
                _state.OfflinePartitions.Values.Count(row => row.Grids == null),
                [
                    .. _state
                        .OfflinePartitions.Values.Where(row => row.Grids != null)
                        .SelectMany(row =>
                            row.Grids!.Where(grid =>
                                    owner == null || grid.Owners.Contains(owner.Value)
                                )
                                .Select(grid => new OfflineGridRow(
                                    row.Partition,
                                    row.OfflineAt,
                                    grid
                                ))
                        ),
                ]
            );
    }

    /// <summary>The saves of the next rows whose grids, or their usage (SE-2021), aren't known, after a partition id: the caller
    /// walks them round.</summary>
    public SaveId[] OfflineGridsMissing(ulong after, int limit)
    {
        lock (_lock)
        {
            SaveId[] missing =
            [
                .. _state
                    .OfflinePartitions.Values.Where(row =>
                        row.Grids == null || row.Grids.Any(Incomplete)
                    )
                    .Select(row => row.Save)
                    .OrderBy(x => x.Partition),
            ];
            return
            [
                .. missing
                    .Where(x => x.Partition > after)
                    .Concat(missing.Where(x => x.Partition <= after))
                    .Take(limit),
            ];
        }
    }

    /// <summary>A grid frozen before the offers carried its usage (SE-2021) or its safe zones (SE-2477).</summary>
    private static bool Incomplete(OfflineGrid grid) =>
        grid.Usage == null || grid.SafeZones == null;

    /// <summary>A node read the grids of a row from its Final. A row that has since woken, or gone offline again, stays as it is.
    /// A row whose grids are known takes only the usage and safe zones they lack (rows frozen before the offers carried them), so
    /// the facts only a live grid can tell stay. A grid the Final doesn't have counts nothing.</summary>
    public bool SetOfflineGrids(OfflineGridsRequest request)
    {
        lock (_lock)
        {
            if (
                !_state.OfflinePartitions.TryGetValue(request.Partition, out OfflinePartition? row)
                || row.Save != new SaveId(request.Partition, request.Generation, request.Sequence)
            )
                return false;
            if (row.Grids == null)
                row.Grids = request.Grids;
            else if (row.Grids.Any(Incomplete))
            {
                Dictionary<long, OfflineGrid> read = request
                    .Grids.GroupBy(grid => grid.Id)
                    .ToDictionary(grid => grid.Key, grid => grid.First());
                if (read.Values.Any(Incomplete))
                    return false;
                row.Grids =
                [
                    .. row.Grids.Select(grid =>
                        grid with
                        {
                            Usage = grid.Usage ?? read.GetValueOrDefault(grid.Id)?.Usage ?? [],
                            SafeZones =
                                grid.SafeZones ?? read.GetValueOrDefault(grid.Id)?.SafeZones ?? [],
                        }
                    ),
                ];
            }
            else
                return false;
            // The table carries the rows' usage and safe zones now: the World Authority's poll sees it
            _state.OfflineRevision++;
            Persist();
            return true;
        }
    }
}

internal sealed partial class DirectGateway
{
    private void HandleOfflineGridRoutes(HttpListenerContext context, string path)
    {
        if (
            context.Request.HttpMethod == "GET"
            && path.Equals("/registry/partitions/offline/grids", StringComparison.OrdinalIgnoreCase)
        )
        {
            WriteJson(
                context,
                200,
                _registry!.OfflineGrids(
                    context.Request.QueryString["owner"] is { } owner ? long.Parse(owner) : null
                )
            );
            return;
        }
        if (
            context.Request.HttpMethod == "POST"
            && path.Equals("/registry/partitions/offline/grids", StringComparison.OrdinalIgnoreCase)
        )
        {
            WriteJson(
                context,
                200,
                new { set = _registry!.SetOfflineGrids(ReadJson<OfflineGridsRequest>(context)) }
            );
            return;
        }
        if (
            context.Request.HttpMethod == "GET"
            && path.Equals(
                "/registry/partitions/offline/grids/missing",
                StringComparison.OrdinalIgnoreCase
            )
        )
        {
            WriteJson(
                context,
                200,
                _registry!.OfflineGridsMissing(
                    ulong.Parse(context.Request.QueryString["after"] ?? "0"),
                    int.Parse(context.Request.QueryString["limit"] ?? "1")
                )
            );
            return;
        }
        WriteJson(context, 404, new { error = "no such route" });
    }
}
