namespace ClusterRegistry;

/// <summary>
/// SE-3060: a unit that a plugin declares to belong to another one, like a station's shipyard. A plugin's code runs on
/// one node, so a feature that needs both units stops while they are on two. The owner reports the declaration with the
/// unit's place (<see cref="UnitPlace.KeepWith"/>, a grid of the other unit; <c>CometWorks.Cluster.KeepWith.v1</c> on
/// the node). The follower goes where its leader is, whatever moved the leader: a respawn, a region move, a player, a
/// contact course, a drain, a pin. <see cref="PinOf"/> holds it there, so no rule moves it alone:
///
/// - a summons of the follower brings the leader (<see cref="SummonUnit"/>), and the follower with it;
/// - the region tier counts the players aboard the follower as the leader's (<see cref="UnitRegionGroups"/>);
/// - the leader isn't unloaded for idleness while a plugin keeps the follower loaded (<see cref="WithFollowers"/>).
///
/// An administrator's pin and the lobby's win over it. One level only: a unit whose leader has a leader itself is on
/// its own, and so are two that name each other. Off with <c>unit.keepWith</c> false.
/// </summary>
internal sealed partial class DirectGateway
{
    /// <summary>Follower to leader, as of the last placement pass. Replaced as a whole: requests read it too.</summary>
    private volatile Dictionary<long, long> _unitLeaders = [];

    /// <summary>Since when each follower has been on another node than its leader, and whether that was logged.</summary>
    private readonly Dictionary<long, (DateTime Since, bool Logged)> _unitApartSince = [];

    /// <summary>A pair apart for longer than this is logged as a warning.</summary>
    internal static readonly TimeSpan UnitApartWarning = TimeSpan.FromSeconds(60);

    // On unless set to false, like unit.spread.
    private bool UnitKeepWithOn =>
        _registry != null
        && (
            !_registry.HandoverConfig().Values.TryGetValue("unit.keepWith", out string? value)
            || !bool.TryParse(value, out bool on)
            || on
        );

    /// <summary>The follower to leader map of the loaded units. A unit without a place (its new owner has not reported
    /// it yet) keeps its entry of <paramref name="known"/>, so a flip leaves no gap for the other rules.</summary>
    internal static Dictionary<long, long> UnitLeaders(
        IEnumerable<long> loaded,
        Func<long, UnitPlace?> placeOf,
        IReadOnlyDictionary<long, long> known
    )
    {
        var places = loaded.ToDictionary(unit => unit, placeOf);
        Dictionary<long, long> unitOf = [];
        foreach ((long unit, UnitPlace? place) in places)
        foreach (long grid in place?.ViewGrids ?? [])
            unitOf[grid] = unit;
        Dictionary<long, long> declared = [];
        foreach ((long unit, UnitPlace? place) in places)
        {
            if (place is { KeepWith: 0 })
                continue;
            if (place != null && unitOf.TryGetValue(place.KeepWith, out long leader))
            {
                if (leader != unit)
                    declared[unit] = leader;
            }
            else if (
                known.TryGetValue(unit, out long last)
                && places.TryGetValue(last, out UnitPlace? at)
                && (place == null || at == null)
            )
                declared[unit] = last;
        }
        return declared
            .Where(pair => !declared.ContainsKey(pair.Value))
            .ToDictionary(pair => pair.Key, pair => pair.Value);
    }

    /// <summary>Reads the pairs for this pass and warns about one that has been apart for a minute.</summary>
    private void ReadUnitPairs(GatewayRegistry registry, UnitRow[] rows, DateTime now)
    {
        var loaded = rows.Where(row => !row.Offline).ToDictionary(row => row.Unit);
        Dictionary<long, long> leaders = UnitKeepWithOn
            ? UnitLeaders(loaded.Keys, registry.UnitPlaceOf, _unitLeaders)
            : [];
        _unitLeaders = leaders;
        foreach ((long follower, long leader) in leaders)
        {
            string at = loaded[follower].Owner.Node,
                to = loaded[leader].Owner.Node;
            if (at == to)
            {
                if (_unitApartSince.Remove(follower, out var over) && over.Logged)
                    Console.WriteLine(
                        $"Unit placement: unit {follower} is with unit {leader} on {to} again after {(now - over.Since).TotalSeconds:F0} s"
                    );
                continue;
            }
            if (!_unitApartSince.TryGetValue(follower, out var apart))
                _unitApartSince[follower] = (now, false);
            else if (!apart.Logged && now - apart.Since > UnitApartWarning)
            {
                _unitApartSince[follower] = (apart.Since, true);
                Console.WriteLine(
                    $"WARNING: Unit placement: unit {follower} on {at} has been apart from unit {leader} on {to}, "
                        + $"which it belongs with, for {(now - apart.Since).TotalSeconds:F0} s"
                );
            }
        }
        foreach (long gone in _unitApartSince.Keys.Where(x => !leaders.ContainsKey(x)).ToArray())
            _unitApartSince.Remove(gone);
    }

    /// <summary>The unit that decides where <paramref name="unit"/> goes: its leader, else itself.</summary>
    private long LeaderOf(long unit) => _unitLeaders.GetValueOrDefault(unit, unit);

    /// <summary>The node a follower belongs on: its leader's, or the one the leader is granted to, so the two flip
    /// at about the same time. Null without a loaded leader, and while that node retires or serves no unit pass: then
    /// the follower's own rules hold until the leader has moved.</summary>
    private string? LeaderNodeOf(long unit, ISet<string> served, ISet<string> retiring) =>
        _unitLeaders.TryGetValue(unit, out long leader)
        && _registry?.UnitOwner(leader) is { Offline: false, Unload: 0 } row
        && (row.Grant?.Target.Node ?? row.Owner.Node) is var node
        && served.Contains(node)
        && !retiring.Contains(node)
            ? node
            : null;

    /// <summary>The leader's place with the reason a plugin has to keep one of its followers loaded, if the leader has
    /// none of its own: a shipyard's job needs its station.</summary>
    private UnitPlace? WithFollowers(GatewayRegistry registry, long unit, UnitPlace? place) =>
        place is not { BlockedBy: null }
            ? place
            : place with
            {
                BlockedBy = _unitLeaders
                    .Where(pair => pair.Value == unit)
                    .Select(pair => registry.UnitPlaceOf(pair.Key)?.BlockedBy)
                    .FirstOrDefault(by => by != null),
            };
}
