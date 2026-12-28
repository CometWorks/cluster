namespace ClusterRegistry;

/// <summary>
/// SE-3293: a node over its load budget hands a whole group of players, with the units around them, to a node with
/// room. The spread rule (SE-2917) moves only units beyond a player's near range and never a player, so players at
/// places far from each other stayed on one node once a start or a drain had put them there.
/// </summary>
internal sealed partial class DirectGateway
{
    /// <summary>A player or a unit of an overloaded node, as the grouping sees it. <c>Unit</c> is 0 for a player.</summary>
    internal readonly record struct GroupMember(
        double X,
        double Y,
        double Z,
        double Radius = 0,
        long Unit = 0,
        double LoadUs = 0,
        ulong Client = 0,
        bool Fixed = false
    );

    /// <summary>Players that belong together and the units around them. <c>Fixed</c>: something holds the group on
    /// its node for now.</summary>
    internal sealed record PlayerGroup(
        ulong[] Clients,
        long[] Units,
        double LoadUs,
        double[] At,
        bool Fixed
    );

    /// <summary>A group on its way: its units are held on the target like summoned ones until <c>Until</c>.</summary>
    private sealed record GroupMove(
        string Source,
        string Target,
        ulong[] Clients,
        long[] Units,
        DateTime Until
    );

    private readonly List<GroupMove> _groupMoves = [];

    // Since when each node has been over its load budget, and when it last gave or took a group.
    private readonly Dictionary<string, DateTime> _overloadedSince = [];
    private readonly Dictionary<string, DateTime> _groupMovedAt = [];

    /// <summary>How long the units of a group are held on the target. The grants are paced by
    /// <c>unit.maxPendingMoves</c>; what has not moved by then follows its nearest player.</summary>
    private static readonly TimeSpan GroupMoveHold = TimeSpan.FromSeconds(120);

    // On unless set to false, like unit.spread.
    private bool UnitGroupMovesOn =>
        _registry != null
        && (
            !_registry.HandoverConfig().Values.TryGetValue("unit.groupMoves", out string? value)
            || !bool.TryParse(value, out bool on)
            || on
        );

    /// <summary>
    /// The groups of a node's <paramref name="players"/>: two players are in one group when a chain of players leads
    /// from one to the other with steps of <paramref name="link"/> m at most. A unit belongs to the group of its
    /// nearest player when that one is within half of <paramref name="link"/>, so no unit is in reach of two groups.
    /// A group with a player of another node (<paramref name="others"/>) within <paramref name="link"/> is fixed:
    /// a move would divide, or keep divided, players who are near each other.
    /// </summary>
    internal static List<PlayerGroup> PlayerGroups(
        IReadOnlyList<GroupMember> players,
        IReadOnlyList<GroupMember> units,
        IReadOnlyList<GroupMember> others,
        double link
    )
    {
        static double Gap(GroupMember a, GroupMember b) =>
            Math.Sqrt(
                (a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y) + (a.Z - b.Z) * (a.Z - b.Z)
            )
            - a.Radius
            - b.Radius;
        List<List<GroupMember>> groups = [];
        foreach (GroupMember player in players)
        {
            List<GroupMember>[] near =
            [
                .. groups.Where(group => group.Any(other => Gap(player, other) <= link)),
            ];
            groups.RemoveAll(near.Contains);
            groups.Add([player, .. near.SelectMany(group => group)]);
        }
        List<GroupMember>[] around = [.. groups.Select(_ => new List<GroupMember>())];
        foreach (GroupMember unit in units)
        {
            (int index, double gap) = groups
                .Select((group, i) => (i, Gap: group.Min(player => Gap(player, unit))))
                .DefaultIfEmpty((-1, double.MaxValue))
                .MinBy(x => x.Item2);
            if (index >= 0 && gap <= link / 2)
                around[index].Add(unit);
        }
        return
        [
            .. groups.Select(
                (group, i) =>
                    new PlayerGroup(
                        [.. group.Select(player => player.Client)],
                        [.. around[i].Select(unit => unit.Unit)],
                        around[i].Sum(unit => unit.LoadUs),
                        [group[0].X, group[0].Y, group[0].Z],
                        group.Any(player => player.Fixed)
                            || around[i].Any(unit => unit.Fixed)
                            || others.Any(other => group.Any(player => Gap(player, other) <= link))
                    )
            ),
        ];
    }

    /// <summary>
    /// The group a node of load <paramref name="load"/> gives away and where to: the move that leaves the lower
    /// maximum of the two nodes' loads. Null when the node has fewer than two groups, or no group fits: the target
    /// stays at 85% of the budget or under, and the group's load over the horizon pays for its units' moves
    /// (<paramref name="target"/> answers both).
    /// </summary>
    internal static (PlayerGroup Group, string Node)? ChooseGroupMove(
        IReadOnlyCollection<PlayerGroup> groups,
        double load,
        IReadOnlyDictionary<string, double> loads,
        Func<PlayerGroup, string?> target
    ) =>
        groups.Count < 2
            ? null
            : groups
                .Where(group => !group.Fixed && group.Units.Length > 0)
                .Select(group => (Group: group, Node: target(group)))
                .Where(x => x.Node != null)
                .OrderBy(x =>
                    Math.Max(
                        load - x.Group.LoadUs,
                        loads.GetValueOrDefault(x.Node!) + x.Group.LoadUs
                    )
                )
                .ThenBy(x => x.Group.Units.Length)
                .Select(x => ((PlayerGroup, string)?)(x.Group, x.Node!))
                .FirstOrDefault();

    /// <summary>
    /// Starts at most one group move per pass, from a node that has been over <c>unit.nodeLoadUs</c> for
    /// <c>unit.spreadSeconds</c>, and carries on with those under way. The group's units are summoned to the target, so
    /// the pass grants them there, those with players aboard first; the players ride along. Bodies alone are sent.
    /// A node that gave or took a group waits <c>unit.groupMoveQuietSeconds</c> for its load to be measured again.
    /// </summary>
    private void PlaceGroups(
        GatewayRegistry registry,
        UnitRow[] rows,
        HashSet<string> served,
        HashSet<string> retiring,
        IReadOnlySet<string> held,
        HashSet<long> loadingAboard,
        UnitSpread spread,
        double wake,
        double fastMps,
        DateTime now
    )
    {
        CharacterPlace[] characters = registry.CharacterPlaces();
        _groupMoves.RemoveAll(move =>
            move.Until <= now || !served.Contains(move.Target) || retiring.Contains(move.Target)
        );
        var online = rows.Where(x => !x.Offline).ToDictionary(x => x.Unit);
        foreach (GroupMove move in _groupMoves)
        {
            foreach (
                CharacterPlace body in characters.Where(x =>
                    x.Carrier == 0 && x.Node == move.Source && move.Clients.Contains(x.Client)
                )
            )
                SendBodyAlone(body.Client, move.Source, move.Target, "its group moves");
            // The rest of the group counts on the target already, so the spread sends nothing else there for it.
            double rest = move
                .Units.Where(x => online.GetValueOrDefault(x)?.Owner.Node == move.Source)
                .Sum(x => registry.UnitPlaceOf(x)?.LoadUs ?? 0);
            CountMoved(move.Source, move.Target, rest);
        }

        foreach (string node in _overloadedSince.Keys.Where(x => !spread.Overloaded(x)).ToArray())
            _overloadedSince.Remove(node);
        foreach (string node in served.Where(spread.Overloaded))
            _overloadedSince.TryAdd(node, now);
        if (!UnitGroupMovesOn)
            return;

        TimeSpan patience = TimeSpan.FromSeconds(HandoverSetting("unit.spreadSeconds", 60));
        TimeSpan quiet = TimeSpan.FromSeconds(HandoverSetting("unit.groupMoveQuietSeconds", 180));
        bool Quiet(string node) =>
            _groupMovedAt.TryGetValue(node, out DateTime at) && now - at < quiet;
        double link = 3 * wake;
        foreach (
            string source in _overloadedSince
                .Where(x => now - x.Value >= patience)
                .Select(x => x.Key)
                .Where(node => !retiring.Contains(node) && !held.Contains(node) && !Quiet(node))
                .OrderByDescending(node => _spreadLoad.GetValueOrDefault(node))
                .ThenBy(node => node, StringComparer.Ordinal)
        )
        {
            // A fast player is on its way elsewhere and belongs to no place (SE-2899).
            GroupMember Player(CharacterPlace x) =>
                new(
                    x.X,
                    x.Y,
                    x.Z,
                    Client: x.Client,
                    Fixed: loadingAboard.Contains(x.Carrier)
                        || x.Carrier == 0 && ClientLoading(x.Client)
                );
            CharacterPlace[] slow = [.. characters.Where(x => !x.Fast && x.Speed < fastMps)];
            List<GroupMember> units = [];
            foreach (UnitRow row in rows.Where(x => !x.Offline && x.Owner.Node == source))
                if (registry.UnitPlaceOf(row.Unit) is { Fast: false } place)
                    units.Add(
                        new(
                            place.X,
                            place.Y,
                            place.Z,
                            place.Radius,
                            row.Unit,
                            place.LoadUs,
                            // A pin or a summons (remote use, a respawn) holds the unit where it is for as long as it
                            // lasts.
                            Fixed: PinOf(row.Unit, now, served, retiring) != null
                        )
                    );
            List<PlayerGroup> groups = PlayerGroups(
                [.. slow.Where(x => x.Node == source).Select(Player)],
                units,
                [.. slow.Where(x => x.Node != source && served.Contains(x.Node)).Select(Player)],
                link
            );
            double load = _spreadLoad.GetValueOrDefault(source);
            if (
                ChooseGroupMove(
                    groups,
                    load,
                    _spreadLoad,
                    group =>
                        spread.GroupTarget?.Invoke(
                            source,
                            group.LoadUs,
                            group.Units.Length,
                            node => !Quiet(node) && !held.Contains(node)
                        )
                )
                is not var (group, target)
            )
                continue;
            Console.WriteLine(
                $"Unit placement: {source} is over its load budget ({load:F0} us/s) with {groups.Count} groups of players; "
                    + $"the one at {group.At[0]:F0}, {group.At[1]:F0}, {group.At[2]:F0} moves to {target} "
                    + $"({_spreadLoad.GetValueOrDefault(target):F0} us/s): {group.Clients.Length} players, "
                    + $"{group.Units.Length} units, {group.LoadUs:F0} us/s"
            );
            foreach (long unit in group.Units)
                _unitSummons[unit] = (target, now + GroupMoveHold);
            _groupMoves.Add(new(source, target, group.Clients, group.Units, now + GroupMoveHold));
            _groupMovedAt[source] = _groupMovedAt[target] = now;
            CountMoved(source, target, group.LoadUs);
            return;
        }
    }

    private void CountMoved(string source, string target, double load)
    {
        _spreadLoad[source] = _spreadLoad.GetValueOrDefault(source) - load;
        _spreadLoad[target] = _spreadLoad.GetValueOrDefault(target) + load;
    }
}
