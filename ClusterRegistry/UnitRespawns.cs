using System.Text.Json.Nodes;

namespace ClusterRegistry;

/// <summary>
/// SE-2911: the respawn points (medical rooms, survival kits) of units. A unit's grids are in no partition, so no
/// partition's report or offline row lists them. The node that simulates a unit reports its points here, the converter
/// seeds them for the units it makes, and the World Authority lists them on every respawn screen with the origin
/// <c>unit:ID</c>. A respawn there summons the unit to the player's node first (Docs/GhostGrids.md, "Respawning in a
/// unit"). The points are ClusterRespawnPoint[] JSON; the Registry keeps them as the node sent them.
/// </summary>
internal sealed partial class GatewayRegistry
{
    internal sealed record UnitRespawnReport(long Unit, string Points);

    /// <summary>The owner of <paramref name="unit"/> reports its points; false when <paramref name="node"/> doesn't own
    /// it (a late report after a flip) or nothing changed.</summary>
    internal bool ReportUnitRespawns(string node, long unit, string points)
    {
        // A unit without rooms (most of them) stores nothing.
        string? value = points is { Length: > 2 } ? points : null;
        lock (_lock)
        {
            if (
                !_state.Units.TryGetValue(unit, out UnitRow? row)
                || row.Offline
                || row.Owner.Node != node
                || row.RespawnPoints == value
            )
                return false;
            row.RespawnPoints = value;
            _state.Units[unit] = row;
            Persist();
            return true;
        }
    }

    /// <summary>The units that have respawn points, for the World Authority's list.</summary>
    internal UnitRespawnReport[] UnitRespawns()
    {
        lock (_lock)
            return
            [
                .. _state
                    .Units.Values.Where(row => row.RespawnPoints is { Length: > 2 })
                    .Select(row => new UnitRespawnReport(row.Unit, row.RespawnPoints!)),
            ];
    }

    /// <summary>
    /// SE-2911: a converted registry's offline partitions kept the respawn points of grids the converter moved into units
    /// (SE-2882 before this fix). Each such point named a medical room no partition holds any more: the respawn screen
    /// listed it, and a respawn there loaded the partition and waited for a room that never came. Points whose grid is no
    /// longer a member are dropped. A registry without units, and a row that lists no members, are left alone.
    /// </summary>
    private void DropMovedRespawnPoints()
    {
        if (_state.UnitFormat < 1)
            return;
        foreach (OfflinePartition row in _state.OfflinePartitions.Values)
            if (row.Members.Length != 0)
                row.RespawnPoints = PointsOfGrids(row.RespawnPoints, row.Members.ToHashSet());
    }

    /// <summary>The points of <paramref name="points"/> on one of <paramref name="grids"/>; the input when none moved.</summary>
    internal static string? PointsOfGrids(string? points, ISet<long> grids)
    {
        if (points is not { Length: > 2 } || JsonNode.Parse(points) is not JsonArray all)
            return points;
        JsonNode?[] kept = [.. all.Where(point => grids.Contains(GridOf(point)))];
        return kept.Length == all.Count
            ? points
            : new JsonArray([.. kept.Select(point => point?.DeepClone())]).ToJsonString();
    }

    internal static long GridOf(JsonNode? point) => point?["GridEntityId"]?.GetValue<long>() ?? 0;

    internal static long RespawnEntityOf(JsonNode? point) =>
        point?["RespawnEntityId"]?.GetValue<long>() ?? 0;
}
