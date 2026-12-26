using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ClusterRegistry;

/// <summary>
/// SE-1595: everything the World Authority's voxel reset must keep away from, as [x,y,z,r] spheres. SE-2941: every unit,
/// online where its owner last reported it, offline at its parked sphere, and the bags it carries outside its sphere, and
/// (SE-3227) every logged-off body that stands alone. Complete is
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

    /// <summary>The radius of a unit's rider (a bag, SE-2939) or a logged-off body.</summary>
    internal const double RiderMeters = 10;

    /// <summary>The units behind <see cref="Spheres"/>, one each.</summary>
    [JsonIgnore]
    public Occupant[] Occupants { get; init; } = [];

    internal static VoxelResetOccupancy Build(
        IEnumerable<UnitOccupant> units,
        IEnumerable<double[]>? bodies = null
    )
    {
        List<double[]> spheres =
        [
            .. (bodies ?? []).Select(x => (double[])[x[0], x[1], x[2], RiderMeters]),
        ];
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
    /// however old: its grids may be there still), else its parked sphere; an offline one at its parked sphere. SE-3227:
    /// the sphere is the unit's own, and its bags outside it are riders. It grows by <c>unit.looseMeters</c> (1000 m) only
    /// while the unit moves, or while an older build's report or save leaves its bags unknown: they can be that far
    /// out.</summary>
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
            VoxelResetOccupancy.UnitOccupant Occupant(UnitRow row)
            {
                UnitPlace? place =
                    !row.Offline && _unitPlaces.TryGetValue(row.Unit, out var seen)
                        ? seen.Place
                        : null;
                double[][]? saved = row.Offline ? CurrentGridRows(row.Unit)?.Bags : null;
                // A moving unit keeps the margin too: it can be nearer by the time the World Authority resets.
                bool exact = saved != null || place is { BagsTold: true, Speed: < 1 };
                double[]? sphere =
                    place != null ? [place.X, place.Y, place.Z, place.Radius] : row.Sphere;
                return new(
                    row.Unit,
                    row.Offline ? null : row.Owner.Node,
                    row.Offline,
                    !exact && sphere is { Length: >= 4 }
                        ? [sphere[0], sphere[1], sphere[2], sphere[3] + loose]
                        : sphere,
                    place?.Fast == true,
                    saved ?? _state.UnitRiders.GetValueOrDefault(row.Unit)
                );
            }
            return [.. _state.Units.Values.Select(Occupant)];
        }
    }

    /// <summary>SE-3227: where the saved bodies stand that no unit carries, for the voxel reset. A body aboard is in its
    /// unit's sphere, and an online player keeps <c>voxelReset.playerMeters</c> besides.</summary>
    internal double[][] LoneBodies()
    {
        string[] bodies;
        lock (_lock)
            bodies =
            [
                .. _state
                    .CharacterSaves.Where(save =>
                        _state.CharacterUnits.GetValueOrDefault(save.Key)
                            is not { Dead: true }
                                and not { Carrier: not 0 }
                    )
                    .Select(save => save.Value.Body),
            ];
        return [.. bodies.Select(BodyPosition).OfType<double[]>()];
    }

    /// <summary>The position in a saved body (<see cref="CharacterSave.Body"/>); null when it has none.</summary>
    internal static double[]? BodyPosition(string body)
    {
        Match at = BodyAt()
            .Match(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(body)));
        return at.Success
            ?
            [
                .. at
                    .Groups.Values.Skip(1)
                    .Select(x =>
                        double.Parse(x.Value, System.Globalization.CultureInfo.InvariantCulture)
                    ),
            ]
            : null;
    }

    [GeneratedRegex("<Position x=\"([^\"]+)\" y=\"([^\"]+)\" z=\"([^\"]+)\"")]
    private static partial Regex BodyAt();
}
