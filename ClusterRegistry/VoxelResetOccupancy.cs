using System.Text.Json.Serialization;

namespace ClusterRegistry;

/// <summary>
/// SE-1595: everything the World Authority's voxel reset must keep away from, as [x,y,z,r] spheres. SE-2941: every unit,
/// online where its owner last reported it, offline at its parked sphere, and the far riders it carries. Complete is
/// false while a unit has no known position (made, and its owner has not reported yet). SE-2946: there are no
/// partitions; the partition fields stay in the answer for World Authorities before SE-2946.
/// </summary>
internal sealed record VoxelResetOccupancy(
    [property: JsonPropertyName("complete")] bool Complete,
    [property: JsonPropertyName("reason")] string? Reason,
    // wire: World Authorities before SE-2946 require ageSeconds; it is always 0, the occupancy being built at each ask.
    [property: JsonPropertyName("ageSeconds")] double AgeSeconds,
    [property: JsonPropertyName("spheres")] double[][] Spheres,
    // wire: World Authorities before SE-2946 read these two; there are no partitions to remember.
    [property: JsonPropertyName("remembered")] int Remembered = 0,
    [property: JsonPropertyName("memberless")] int Memberless = 0
)
{
    /// <summary>One unit's spheres as Build counts them. Node: the owner, null for an offline unit.</summary>
    internal readonly record struct Occupant(
        string? Node,
        bool Offline,
        double[][] Spheres,
        bool Fast,
        long Unit
    );

    /// <summary>SE-2941: a unit as the occupancy counts it. Sphere is [x, y, z, r]: where its owner last reported it,
    /// or its parked sphere when it is offline; null while the Gateway knows no position of it. Node is the owner, null
    /// for an offline unit.</summary>
    internal readonly record struct UnitOccupant(
        long Unit,
        string? Node,
        bool Offline,
        double[]? Sphere,
        bool Fast,
        double[][]? Riders = null
    );

    /// <summary>The radius around a far rider of a unit (a bag or a logged-off body, SE-2939) that the reset keeps out.</summary>
    internal const double RiderMeters = 10;

    /// <summary>The units behind <see cref="Spheres"/>, one each.</summary>
    [JsonIgnore]
    public Occupant[] Occupants { get; init; } = [];

    internal static VoxelResetOccupancy Build(IEnumerable<UnitOccupant> units)
    {
        var spheres = new List<double[]>();
        var occupants = new List<Occupant>();
        var unplaced = new List<long>();
        foreach (UnitOccupant unit in units)
        {
            if (unit.Sphere is not [_, _, _, _] sphere)
            {
                unplaced.Add(unit.Unit);
                continue;
            }
            double[][] riders =
            [
                .. (unit.Riders ?? [])
                    .Where(x => x is [_, _, _])
                    .Select(x => (double[])[x[0], x[1], x[2], RiderMeters]),
            ];
            spheres.Add(sphere);
            spheres.AddRange(riders);
            occupants.Add(new(unit.Node, unit.Offline, [sphere, .. riders], unit.Fast, unit.Unit));
        }
        string? reason =
            unplaced.Count == 0
                ? null
                : $"units without a known position: {string.Join(",", unplaced.Take(4))}"
                    + (unplaced.Count > 4 ? $" (+{unplaced.Count - 4})" : "");
        return new(reason == null, reason, 0, spheres.ToArray()) { Occupants = [.. occupants] };
    }
}

internal sealed partial class GatewayRegistry
{
    /// <summary>SE-2941: every unit with where it is: an online one where its owner last reported it (the newest report,
    /// however old: its grids may be there still), else its parked sphere; an offline one at its parked sphere. The
    /// sphere grows by <c>unit.looseMeters</c> (1000 m): the floating objects and bags a unit adopts ride with it that far
    /// outside its grids (SE-2939).</summary>
    public VoxelResetOccupancy.UnitOccupant[] UnitOccupants()
    {
        lock (_lock)
        {
            double loose =
                _state.HandoverConfig.TryGetValue("unit.looseMeters", out string? value)
                && double.TryParse(
                    value,
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out double parsed
                )
                    ? parsed
                    : 1000;
            double[]? Grown(double[]? sphere) =>
                sphere is { Length: >= 4 }
                    ? [sphere[0], sphere[1], sphere[2], sphere[3] + loose]
                    : sphere;
            return
            [
                .. _state.Units.Values.Select(row =>
                    row.Offline
                        ? new VoxelResetOccupancy.UnitOccupant(
                            row.Unit,
                            null,
                            true,
                            Grown(row.Sphere),
                            false,
                            _state.UnitRiders.GetValueOrDefault(row.Unit)
                        )
                    : _unitPlaces.TryGetValue(row.Unit, out var place)
                        ? new VoxelResetOccupancy.UnitOccupant(
                            row.Unit,
                            row.Owner.Node,
                            false,
                            Grown([
                                place.Place.X,
                                place.Place.Y,
                                place.Place.Z,
                                place.Place.Radius,
                            ]),
                            place.Place.Fast,
                            _state.UnitRiders.GetValueOrDefault(row.Unit)
                        )
                    : new VoxelResetOccupancy.UnitOccupant(
                        row.Unit,
                        row.Owner.Node,
                        false,
                        Grown(row.Sphere),
                        false,
                        _state.UnitRiders.GetValueOrDefault(row.Unit)
                    )
                ),
            ];
        }
    }
}
