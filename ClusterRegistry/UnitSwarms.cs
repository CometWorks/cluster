namespace ClusterRegistry;

/// <summary>
/// SE-3476: one node for all units that contact courses link. The contact rule (<see cref="UnitContactCourse"/>) picks the
/// keeper of each pair by itself. In a swarm of flying drones a unit has another partner every few seconds, often on
/// another node, so the drones kept changing nodes: one moved 14 times in 24 minutes, mostly between two regions.
///
/// Three or more units that fly and are linked by contact courses are a swarm. Two of them on a contact course still come
/// onto one node, but that is the swarm's node for every pair of the swarm. Each move brings the swarm closer together
/// and none takes it apart. A pair of two units alone goes by the contact rule.
///
/// Stations, units held on their node and parked ships are no members. A swarm that flies at one that keeps its node comes
/// to that node, and a parked ship that does not keep comes to the swarm's. Two stations on two nodes still pull the
/// units between them back and forth.
/// </summary>
internal static class UnitSwarms
{
    internal const int MinUnits = 3;

    /// <summary>A node that has to take the whole swarm in stays at this share of the load budget or under, as for a
    /// unit moved for load. The node that has most of the swarm already may use the full budget, so a load near the
    /// limit does not send the swarm back and forth.</summary>
    internal const double NewNodeShare = 0.85;

    /// <summary>A unit of a swarm: the node it runs on or is on its way to, that node's region, its players and its
    /// measured load.</summary>
    internal readonly record struct Member(
        long Unit,
        string Node,
        string Region,
        int Players,
        double LoadUs
    );

    /// <summary>A swarm: its units, the node it comes together on (null while it has none to go to) and the units that
    /// keep their node against it.</summary>
    internal sealed class Swarm(long[] units, string? node, IReadOnlySet<long> keepers)
    {
        internal IReadOnlySet<long> Keepers => keepers;
        internal long[] Units => units;
        internal string? Node => node;
    }

    /// <summary>The groups of <paramref name="units"/> that <paramref name="links"/> connect, each of
    /// <see cref="MinUnits"/> or more.</summary>
    internal static List<long[]> Groups(
        IReadOnlySet<long> units,
        IEnumerable<(long A, long B)> links
    )
    {
        var group = units.ToDictionary(unit => unit);
        long Find(long unit)
        {
            while (group[unit] != unit)
                unit = group[unit] = group[group[unit]];
            return unit;
        }
        foreach ((long a, long b) in links)
            if (units.Contains(a) && units.Contains(b))
                group[Find(a)] = Find(b);
        return
        [
            .. units
                .GroupBy(Find)
                .Select(members => members.Order().ToArray())
                .Where(members => members.Length >= MinUnits),
        ];
    }

    /// <summary>
    /// The node a swarm comes together on, one of those its units are on. The region with more of its players comes first,
    /// since the others would play across the region link (<see cref="UnitContactCourse.KeepsAcross"/>). Then a node that
    /// stays within <paramref name="budget"/> with the whole swarm, then the one with most of the swarm, so few units
    /// move. What a node simulates besides the swarm decides whether it fits, so the moves of the swarm itself don't
    /// change the answer. Null when <paramref name="usable"/> takes none of them.
    /// </summary>
    internal static string? NodeOf(
        IReadOnlyCollection<Member> swarm,
        Func<string, double> loadOf,
        double budget,
        Func<string, bool> usable
    )
    {
        double load = swarm.Sum(x => x.LoadUs);
        int most = swarm.GroupBy(x => x.Node).Max(x => x.Count());
        return swarm
            .GroupBy(x => x.Node)
            .Where(node => usable(node.Key))
            .Select(node =>
                (
                    Node: node.Key,
                    Players: swarm.Where(x => x.Region == node.First().Region).Sum(x => x.Players),
                    Fits: loadOf(node.Key) - node.Sum(x => x.LoadUs) + load
                        <= budget * (node.Count() == most ? 1 : NewNodeShare),
                    Units: node.Count()
                )
            )
            .OrderByDescending(x => x.Players)
            .ThenByDescending(x => x.Fits)
            .ThenByDescending(x => x.Units)
            .ThenBy(x => x.Node, StringComparer.Ordinal)
            .Select(x => x.Node)
            .FirstOrDefault();
    }
}

internal sealed partial class DirectGateway
{
    /// <summary>SE-3476: the pairs of units that were on a contact course, by (lower id, higher id), and when they were
    /// last. Kept for <c>unit.contactQuietSeconds</c>, since in a swarm the courses come and go every second.</summary>
    private readonly Dictionary<(long, long), DateTime> _swarmLinks = [];

    /// <summary>SE-3476: when each unit last moved. One that did within <c>unit.contactQuietSeconds</c> flies: a drone that
    /// stops for a moment stays in its swarm. The others are parked.</summary>
    private readonly Dictionary<long, DateTime> _unitFlew = [];

    /// <summary>SE-3476: the units of the swarms that the contact rule moved a unit of. No other rule grants one of them
    /// away: the contact rule would fetch it back. A swarm on a node over its load budget is not held while another node
    /// of the region has room for all of it: the first unit that goes there for load takes the others along.</summary>
    private HashSet<long> _swarmHeld = [];

    /// <summary>SE-3476: whether a swarm comes onto one node. On unless <c>unit.contactSwarm</c> is false.</summary>
    private bool UnitContactSwarmOn =>
        _registry != null
        && (
            !_registry.HandoverConfig().Values.TryGetValue("unit.contactSwarm", out string? value)
            || !bool.TryParse(value, out bool on)
            || on
        );

    /// <summary>
    /// SE-3476: finds the swarms (<see cref="UnitSwarms"/>) among <paramref name="crafts"/>. Returns each member's swarm.
    /// A swarm comes to the node of a unit that keeps its node and that one of its units is on a contact course with: a
    /// station, a unit that can't move, or a parked ship that is the pair's keeper and has as many players aboard as the
    /// swarm or more. Of several the ones that can't move come first, then the one with most players.
    ///
    /// SE-3055: a player's ship at <c>unit.passMps</c> or more that flies past slower units takes none of them along. While
    /// one is in the swarm, only the slower units decide on the node, and a parked ship keeps its node. A ship that is held on its node is no such ship.
    /// </summary>
    private Dictionary<long, UnitSwarms.Swarm> FindSwarms(
        GatewayRegistry registry,
        IReadOnlyList<UnitContactCourse.Craft> crafts,
        IReadOnlyList<UnitRestPlacement.Pair> courses,
        Func<long, bool> pinned,
        Func<string, bool> usable,
        bool loadCounts,
        DateTime now
    )
    {
        _swarmHeld = [];
        Dictionary<long, UnitSwarms.Swarm> swarmOf = [];
        if (!UnitContactSwarmOn)
        {
            _swarmLinks.Clear();
            _unitFlew.Clear();
            return swarmOf;
        }
        // No unit comes to one an administrator pinned.
        Dictionary<long, UnitContactCourse.Craft> byUnit = crafts
            .Where(x => !_unitPins.ContainsKey(x.Body.Unit))
            .ToDictionary(x => x.Body.Unit);
        bool Stays(UnitContactCourse.Craft craft) =>
            craft.Body.Static || craft.StaysHome || pinned(craft.Body.Unit);
        foreach (UnitRestPlacement.Pair pair in courses)
            if (
                pair.Course is { AtRest: false }
                && byUnit.ContainsKey(pair.Mover.Unit)
                && byUnit.ContainsKey(pair.Keeper.Unit)
            )
                _swarmLinks[ContactKey(pair.Mover.Unit, pair.Keeper.Unit)] = now;
        foreach (long unit in byUnit.Values.Where(x => x.Moving).Select(x => x.Body.Unit))
            _unitFlew[unit] = now;
        double seconds = HandoverSetting("unit.contactQuietSeconds", 40);
        foreach (
            (long, long) over in _swarmLinks
                .Where(x => (now - x.Value).TotalSeconds > seconds)
                .Select(x => x.Key)
                .ToArray()
        )
            _swarmLinks.Remove(over);
        foreach (
            long parked in _unitFlew
                .Where(x => (now - x.Value).TotalSeconds > seconds)
                .Select(x => x.Key)
                .ToArray()
        )
            _unitFlew.Remove(parked);
        HashSet<long> flying =
        [
            .. byUnit
                .Values.Where(x => !Stays(x) && _unitFlew.ContainsKey(x.Body.Unit))
                .Select(x => x.Body.Unit),
        ];
        List<long[]> groups = UnitSwarms.Groups(flying, _swarmLinks.Keys);
        if (groups.Count == 0)
            return swarmOf;
        Dictionary<long, int> aboard = PlayersAboard(registry);
        double budget = loadCounts ? HandoverSetting("unit.nodeLoadUs", 600000) : double.MaxValue;
        foreach (long[] group in groups)
        {
            HashSet<long> units = [.. group];
            UnitSwarms.Member Member(long unit)
            {
                string at = registry.UnitOwner(unit)?.Grant?.Target.Node ?? byUnit[unit].Body.Node;
                return new UnitSwarms.Member(
                    unit,
                    at,
                    RegionOfNode(at),
                    aboard.GetValueOrDefault(unit),
                    registry.UnitPlaceOf(unit)?.LoadUs ?? 0
                );
            }
            UnitSwarms.Member[] all = [.. group.Select(Member)];
            double pass = UnitPassMps;
            bool passing =
                pass > 0
                && group.Any(unit =>
                    byUnit[unit] is { Manned: true, Held: false } ship && ship.Speed >= pass
                );
            UnitSwarms.Member[] slower =
            [
                .. all.Where(x => passing && byUnit[x.Unit].Speed < pass && usable(x.Node)),
            ];
            UnitSwarms.Member[] deciding = slower.Length > 0 ? slower : all;
            UnitSwarms.Member[] others = [.. all.Except(deciding)];
            int players = deciding.Sum(x => x.Players);
            bool Keeps(long unit, long member) =>
                byUnit.TryGetValue(unit, out var craft)
                && byUnit.TryGetValue(member, out var flyer)
                && usable(craft.Body.Node)
                && (
                    Stays(craft)
                    || passing && craft.Speed < pass
                    || UnitContactCourse.Keeps(craft, flyer)
                        && aboard.GetValueOrDefault(unit) >= players
                );
            HashSet<long> keepers =
            [
                .. _swarmLinks
                    .Keys.Where(key => units.Contains(key.Item1) != units.Contains(key.Item2))
                    .Select(key => units.Contains(key.Item1) ? (key.Item2, key.Item1) : key)
                    .Where(x => Keeps(x.Item1, x.Item2))
                    .Select(x => x.Item1),
            ];
            string? node =
                keepers.Count > 0
                    ? keepers
                        .GroupBy(unit =>
                            (Stays(byUnit[unit]), Players: aboard.GetValueOrDefault(unit))
                        )
                        .MaxBy(x => x.Key)!
                        .Select(unit => byUnit[unit].Body)
                        .Aggregate((a, b) => UnitRestPlacement.Keeps(a, b) ? a : b)
                        .Node
                    : UnitSwarms.NodeOf(
                        deciding,
                        // The others come along, so their load counts too.
                        x =>
                            _spreadLoad.GetValueOrDefault(x)
                            + others.Where(other => other.Node != x).Sum(other => other.LoadUs),
                        budget,
                        usable
                    );
            // A parked ship on another node than the one the swarm comes to can go there as well. A station can't.
            keepers.RemoveWhere(unit => byUnit[unit].Body.Node != node && !Stays(byUnit[unit]));
            var swarm = new UnitSwarms.Swarm(group, node, keepers);
            foreach (long unit in group)
                swarmOf[unit] = swarm;
            double load = all.Sum(x => x.LoadUs);
            bool relief =
                keepers.Count == 0
                && node != null
                && _spreadLoad.GetValueOrDefault(node) > budget
                && _spreadLoad.Any(x =>
                    x.Key != node
                    && usable(x.Key)
                    && RegionOfNode(x.Key) == RegionOfNode(node)
                    && x.Value + load <= budget * UnitSwarms.NewNodeShare
                );
            if (!relief && _unitContacts.Any(x => units.Contains(x.Value.Mover)))
                _swarmHeld.UnionWith(group);
        }
        return swarmOf;
    }

    /// <summary>SE-3476: the moves for <paramref name="pair"/>, two units of one swarm, or one of it and a parked ship, on
    /// two nodes: whichever of them is not on the swarm's node goes there. One that is on a contact course with a unit that
    /// keeps its node goes by that course (<paramref name="docks"/>), and none goes while it touches another unit before a
    /// takeover is over (SE-3029).</summary>
    private static IEnumerable<UnitRestPlacement.Pair> SwarmMoves(
        UnitRestPlacement.Pair pair,
        UnitSwarms.Swarm swarm,
        UnitRestPlacement.Body? onNode,
        IReadOnlySet<long> docks,
        IReadOnlySet<long> late
    )
    {
        foreach (
            (UnitRestPlacement.Body unit, UnitRestPlacement.Body partner) in new[]
            {
                (pair.Mover, pair.Keeper),
                (pair.Keeper, pair.Mover),
            }
        )
            if (
                unit.Node != swarm.Node
                && !docks.Contains(unit.Unit)
                && !late.Contains(unit.Unit)
                && (partner.Node == swarm.Node || onNode != null)
            )
                yield return pair with
                {
                    Mover = unit,
                    Keeper = partner.Node == swarm.Node ? partner : onNode!.Value,
                    Swarm = (swarm.Units.Length, partner),
                };
    }
}
