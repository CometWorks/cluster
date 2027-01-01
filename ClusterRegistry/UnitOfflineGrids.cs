using System.Net;
using System.Text.Json.Serialization;

namespace ClusterRegistry;

/// <summary>
/// SE-2945: the grids of an offline unit, for the Entity List, its PCU tab and cycling and <c>!grids list</c>. The
/// offline partitions' rows listed parked ships before; without these a parked ship was in no list. A node reads the
/// rows of one save of the unit: the owner from its live grids when it parks the unit, any node from the save body when
/// they are missing (an older build parked it, or the converter made it). They hold for that save only: a newer save
/// makes them stale.
/// </summary>
internal sealed class UnitGridRows
{
    public long Unit { get; set; }

    /// <summary>The stamp of the save they were read from.</summary>
    public long Stamp { get; set; }
    public OfflineGrid[] Grids { get; set; } = [];

    /// <summary>SE-3227: the positions [x, y, z] of the save's inventory bags, for the voxel reset. Null when an older
    /// build wrote the rows: the reset then keeps <c>unit.looseMeters</c> more distance until a node reads them from the
    /// save.</summary>
    public double[][]? Bags { get; set; }

    /// <summary>SE-3262: null when an older build wrote the rows.</summary>
    public UnitKeep? Keep { get; set; }

    /// <summary>SE-2130: null when an older build wrote the rows.</summary>
    public UnitNpcFacts? Npc { get; set; }
}

/// <summary>A grid with the offline unit it is in, as GET /registry/units/offline/grids answers.</summary>
internal sealed record OfflineUnitGridRow(
    [property: JsonPropertyName("unit")] long Unit,
    [property: JsonPropertyName("offlineAt")] DateTimeOffset? OfflineAt,
    [property: JsonPropertyName("grid")] OfflineGrid Grid
);

/// <summary>Unknown = offline units whose grids aren't known yet, so an answer can say it is incomplete.</summary>
internal sealed record OfflineUnitGridsAnswer(
    [property: JsonPropertyName("unknown")] int Unknown,
    [property: JsonPropertyName("grids")] OfflineUnitGridRow[] Grids
);

/// <summary>Bags = the positions [x, y, z] of the save's inventory bags; null from an older build.</summary>
internal sealed record UnitGridsRequest(
    long Unit,
    long Stamp,
    OfflineGrid[] Grids,
    double[][]? Bags = null,
    UnitKeep? Keep = null,
    UnitNpcFacts? Npc = null
);

internal sealed record UnitGridsMissing(
    [property: JsonPropertyName("unit")] long Unit,
    [property: JsonPropertyName("stamp")] long Stamp
);

internal sealed partial class GatewayRegistry
{
    private UnitGridRows? CurrentGridRows(long unit) =>
        _state.UnitGridRows.TryGetValue(unit, out UnitGridRows? rows)
        && _state.UnitSaves.TryGetValue(unit, out UnitSave? save)
        && save.Stamp == rows.Stamp
            ? rows
            : null;

    /// <summary>The grids of the offline units, of one big owner or all, by unit and grid id.</summary>
    internal OfflineUnitGridsAnswer OfflineUnitGrids(long? owner)
    {
        lock (_lock)
        {
            int unknown = 0;
            var grids = new List<OfflineUnitGridRow>();
            foreach (UnitRow row in _state.Units.Values.Where(x => x.Offline).OrderBy(x => x.Unit))
            {
                if (CurrentGridRows(row.Unit) is not { } rows)
                {
                    unknown++;
                    continue;
                }
                long wall = _state.UnitSaves[row.Unit].WallTicks;
                DateTimeOffset? at =
                    wall > 0 && wall <= DateTimeOffset.MaxValue.UtcTicks
                        ? new DateTimeOffset(wall, TimeSpan.Zero)
                        : null;
                grids.AddRange(
                    rows.Grids.Where(grid => owner == null || grid.Owners.Contains(owner.Value))
                        .OrderBy(grid => grid.Id)
                        .Select(grid => new OfflineUnitGridRow(row.Unit, at, grid))
                );
            }
            return new OfflineUnitGridsAnswer(unknown, [.. grids]);
        }
    }

    /// <summary>The next offline units whose grids or bags aren't known, after a unit id, with the stamp of the save to read:
    /// the caller walks them round.</summary>
    internal UnitGridsMissing[] OfflineUnitGridsMissing(long after, int limit)
    {
        lock (_lock)
        {
            UnitGridsMissing Missing(UnitRow row) =>
                new(row.Unit, _state.UnitSaves[row.Unit].Stamp);
            UnitRow[] missing =
            [
                .. _state
                    .Units.Values.Where(row =>
                        row.Offline
                        && _state.UnitSaves.ContainsKey(row.Unit)
                        && (
                            CurrentGridRows(row.Unit) is not { Bags: not null, Keep: not null } rows
                            // Only an NPC's unit has anything to tell.
                            || rows.Npc == null
                                && _state
                                    .UnitLedgers.GetValueOrDefault(row.Unit)
                                    ?.Npc?.Any(grid => grid.IsNpc) == true
                        )
                    )
                    .OrderBy(row => row.Unit),
            ];
            // SE-3262: the ships of the players on the server first, they may have to load.
            var here = _state.CharacterUnits.Values.Select(x => x.Identity).ToHashSet();
            bool First(UnitRow row) =>
                CurrentGridRows(row.Unit)
                    ?.Grids.Any(grid => grid.Powered != false && grid.Owners.Any(here.Contains))
                == true;
            return
            [
                .. missing
                    .Where(x => x.Unit > after && First(x))
                    .Concat(missing.Where(x => x.Unit > after))
                    .Concat(missing.Where(x => x.Unit <= after))
                    .DistinctBy(x => x.Unit)
                    .Take(limit)
                    .Select(Missing),
            ];
        }
    }

    /// <summary>A node read the grids of the unit's save of <see cref="UnitGridsRequest.Stamp"/>. Kept only while that
    /// is the unit's newest save, and only the first answer for it: the park report and a backfill read the same. The bags
    /// can come later than the grids (SE-3227), which then stay as they are.</summary>
    internal bool SetUnitGrids(UnitGridsRequest request)
    {
        lock (_lock)
        {
            if (
                !_state.UnitSaves.TryGetValue(request.Unit, out UnitSave? save)
                || save.Stamp != request.Stamp
            )
                return false;
            if (request.Bags?.Any(bag => bag is not { Length: 3 } || bag.Any(double.IsNaN)) == true)
                throw new ArgumentException("a bag is [x, y, z]");
            UnitGridRows? known = CurrentGridRows(request.Unit);
            if (
                known != null
                && (known.Bags != null || request.Bags == null)
                && (known.Keep != null || request.Keep == null)
                && (known.Npc != null || request.Npc == null)
            )
                return false;
            _state.UnitGridRows[request.Unit] = new UnitGridRows
            {
                Unit = request.Unit,
                Stamp = request.Stamp,
                Grids = known?.Grids ?? request.Grids ?? [],
                Bags = known?.Bags ?? request.Bags,
                Keep = known?.Keep ?? request.Keep,
                Npc = known?.Npc ?? request.Npc,
            };
            // The rows of ended units go with the next write.
            foreach (
                long gone in _state
                    .UnitGridRows.Keys.Where(x => !_state.Units.ContainsKey(x))
                    .ToArray()
            )
                _state.UnitGridRows.Remove(gone);
            Persist();
            return true;
        }
    }

    /// <summary>The converter's (UnitConverter.cs) rows by grid: the offline partitions' from the freeze, and those of
    /// the units' lists that hold for their newest save. Read before apply changes any save.</summary>
    private static Dictionary<long, OfflineGrid> KnownGridRows(RegistryState state)
    {
        var known = new Dictionary<long, OfflineGrid>();
        foreach (UnitGridRows rows in state.UnitGridRows.Values)
            if (state.UnitSaves.GetValueOrDefault(rows.Unit)?.Stamp == rows.Stamp)
                foreach (OfflineGrid grid in rows.Grids)
                    known[grid.Id] = grid;
        foreach (OfflinePartition row in state.OfflinePartitions.Values)
        foreach (OfflineGrid grid in row.Grids ?? [])
            known[grid.Id] = grid;
        return known;
    }

    /// <summary>The converter: a unit's list for its new save when every grid of it is known, else none, so the nodes'
    /// backfill reads the whole unit (it skips a unit with a list). Returns 1 when listed.</summary>
    private static int ListUnitGrids(
        RegistryState state,
        long unit,
        long stamp,
        long[] grids,
        Dictionary<long, OfflineGrid> known
    )
    {
        if (!grids.All(known.ContainsKey))
            return 0;
        state.UnitGridRows[unit] = new UnitGridRows
        {
            Unit = unit,
            Stamp = stamp,
            Grids = [.. grids.Select(id => known[id])],
        };
        return 1;
    }
}

internal sealed partial class DirectGateway
{
    /// <summary>SE-2945: GET /registry/units/offline/grids[?owner=], POST /registry/units/offline/grids (a node's rows of
    /// one save, UnitGridsRequest JSON) and GET /registry/units/offline/grids/missing?after=&amp;limit=.</summary>
    private void HandleUnitOfflineGrids(HttpListenerContext context, string path)
    {
        GatewayRegistry registry = _registry!;
        string tail = path.Substring("/registry/units/offline/grids".Length).Trim('/');
        switch (tail.ToLowerInvariant(), context.Request.HttpMethod)
        {
            case ("", "GET"):
                WriteJson(
                    context,
                    200,
                    registry.OfflineUnitGrids(
                        context.Request.QueryString["owner"] is { } owner ? long.Parse(owner) : null
                    )
                );
                return;
            case ("", "POST"):
                WriteJson(
                    context,
                    200,
                    new { set = registry.SetUnitGrids(ReadJson<UnitGridsRequest>(context)) }
                );
                return;
            case ("missing", "GET"):
                WriteJson(
                    context,
                    200,
                    registry.OfflineUnitGridsMissing(
                        long.Parse(context.Request.QueryString["after"] ?? "0"),
                        int.Parse(context.Request.QueryString["limit"] ?? "1")
                    )
                );
                return;
            default:
                WriteJson(context, 404, new { error = "no such route" });
                return;
        }
    }
}
