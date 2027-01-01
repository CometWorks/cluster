namespace ClusterRegistry;

/// <summary>
/// SE-3293: a node over its load budget hands a whole group of players, with the units around them, to a node with
/// room. The spread rule (SE-2917) moves only units beyond a player's near range and never a player, so players at
/// places far from each other stayed on one node once a start or a drain had put them there.
/// </summary>
internal sealed partial class DirectGateway
{
    /// <summary>A player or a unit of an overloaded node, as the grouping sees it. <c>Unit</c> is 0 for a player.
    /// <c>Near</c> is a player's near range. <c>Stays</c>: the unit is on its way to another node or has just arrived, so
    /// no group takes it along (SE-3358). <c>Loaded</c>: it has arrived by a load, not by a move.</summary>
    internal readonly record struct GroupMember(
        double X,
        double Y,
        double Z,
        double Radius = 0,
        long Unit = 0,
        double LoadUs = 0,
        ulong Client = 0,
        bool Fixed = false,
        double Near = 0,
        bool Stays = false,
        bool Loaded = false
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
    /// a move would divide, or keep divided, players who are near each other. A unit that stays (<c>Stays</c>) is left
    /// out of its group, load included. Within a player's near range it would follow that player to the target, so it
    /// fixes the group instead. A unit that was only loaded doesn't: after a start or a crash all of them were, and the
    /// players would share a node that is too slow for them.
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
        HashSet<int> bound = [];
        foreach (GroupMember unit in units)
        {
            (int index, double gap) = groups
                .Select((group, i) => (i, Gap: group.Min(player => Gap(player, unit))))
                .DefaultIfEmpty((-1, double.MaxValue))
                .MinBy(x => x.Item2);
            if (index < 0 || gap > link / 2)
                continue;
            bool near = groups[index].Any(player => Gap(player, unit) < player.Near);
            if (!unit.Stays || near && unit.Loaded)
                around[index].Add(unit);
            else if (near)
                bound.Add(index);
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
                        bound.Contains(i)
                            || group.Any(player => player.Fixed)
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
            // The rest of the group counts on the target already, so the spread sends nothing else there for it. A unit
            // with a grant is counted there by Spread.
            double rest = move
                .Units.Where(x =>
                    online.GetValueOrDefault(x) is { Grant: null } row
                    && row.Owner.Node == move.Source
                )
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
                        || x.Carrier == 0 && ClientLoading(x.Client),
                    Near: spread.NearOf(new(x.Node, x.X, x.Y, x.Z, x.Speed))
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
                            Fixed: PinOf(row.Unit, now, served, retiring) != null,
                            Stays: row.Grant != null || LoadMoveWaits(row.Unit, now),
                            Loaded: row.Grant == null && _unitArrived[row.Unit].Loaded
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

    /// <summary>SE-3358: the node each unit is on, null while it is offline, and when it got there by a load or a move.
    /// A unit first seen loaded (made there, or the Gateway restarted) counts as settled. <c>Loaded</c>: it was offline
    /// before. <c>Noted</c>: its wait is in the log.</summary>
    private readonly Dictionary<
        long,
        (string? Node, DateTime At, bool Loaded, bool Noted)
    > _unitArrived = [];

    /// <summary>The load each unit last had, us/s: a node reports none for a unit that is offline or started a few seconds
    /// ago.</summary>
    private readonly Dictionary<long, double> _unitLoads = [];

    private void NoteArrivals(GatewayRegistry registry, UnitRow[] rows, DateTime now)
    {
        foreach (UnitRow row in rows)
        {
            string? node = row.Offline ? null : row.Owner.Node;
            if (node != null && registry.UnitPlaceOf(row.Unit) is { LoadUs: > 0 and var load })
                _unitLoads[row.Unit] = load;
            if (!_unitArrived.TryGetValue(row.Unit, out var known))
                _unitArrived[row.Unit] = (node, default, false, false);
            else if (known.Node != node)
            {
                _unitArrived[row.Unit] = (node, now, known.Node == null, false);
                if (_unitSentAway.TryGetValue(row.Unit, out var sent) && sent.To != node)
                    _unitSentAway.Remove(row.Unit);
            }
        }
        if (_unitArrived.Count == rows.Length)
            return;
        var here = rows.Select(row => row.Unit).ToHashSet();
        foreach (long gone in _unitArrived.Keys.Where(unit => !here.Contains(unit)).ToArray())
        {
            _unitArrived.Remove(gone);
            _unitSentAway.Remove(gone);
            _unitLoads.Remove(gone);
        }
    }

    /// <summary>SE-3364: the units whose last grant was for load, by unit: the node that gave the unit away and the one it
    /// went to. <c>Noted</c>: it is in the log that the unit stays there.</summary>
    private readonly Dictionary<long, (string From, string To, bool Noted)> _unitSentAway = [];

    /// <summary>
    /// SE-3364: whether a unit that was moved off <paramref name="player"/>'s node for load stays where it is although
    /// that player is the nearest. On Octahedron 11 of 32 such units came straight back: a player at 100 m/s is near
    /// everything within 1,000 m, and most of them flew past. The unit stays for <c>unit.loadMoveQuietSeconds</c> at
    /// most, and only while the node is too slow or would be over its budget with the unit.
    ///
    /// The player has to be out of reach, since tools, seats and inventories don't work on a ghost: farther away than
    /// <c>unit.contactMeters</c>, and on foot also more than <c>unit.contactSeconds</c>. A ship that flies at the unit is
    /// on a contact course, which has its real heading and comes first. All players of that node count: the nearest is the
    /// one who may arrive first, so a ship flying past would keep the unit from someone on foot beside it.
    /// </summary>
    private bool StaysAway(
        UnitRow row,
        UnitPlace? place,
        IReadOnlyList<PlayerPlace> players,
        PlayerPlace player,
        double gap,
        double seconds,
        DateTime now
    )
    {
        if (
            place is not { } at
            || !_unitSentAway.TryGetValue(row.Unit, out var sent)
            || sent.From != player.Node
            || sent.To != row.Owner.Node
            || !LoadMoveWaits(row.Unit, now)
        )
            return false;
        double reach = HandoverSetting("unit.contactMeters", 50);
        double horizon = HandoverSetting("unit.contactSeconds", 7);
        bool Reaches(Func<PlayerPlace, bool> which, double meters, double seconds) =>
            Soonest(players, at.X, at.Y, at.Z, at.Radius, which, meters).Seconds < seconds;
        if (
            horizon <= 0
            || Reaches(x => x.Node == sent.From, reach, double.MaxValue)
            || Reaches(x => x.Node == sent.From && !x.Aboard, double.MaxValue, horizon)
        )
            return false;
        bool slow = _keeper.TooSlow(sent.From);
        if (
            !slow
            && _spreadLoad.GetValueOrDefault(sent.From) + _unitLoads.GetValueOrDefault(row.Unit)
                <= HandoverSetting("unit.nodeLoadUs", 600000)
        )
            return false;
        if (!sent.Noted)
        {
            _unitSentAway[row.Unit] = sent with { Noted = true };
            Console.WriteLine(
                $"Unit placement: unit {row.Unit} stays on {sent.To}, its player on {sent.From} is {gap:F0} m and "
                    + $"{seconds:F0} s away: {sent.From} gave it away for load and "
                    + (slow ? "is still too slow" : "would be over its load budget with it")
            );
        }
        return true;
    }

    /// <summary>SE-3358: whether the unit came to its node within <c>unit.loadMoveQuietSeconds</c>. Until then neither the
    /// spread nor a group move takes it on; <see cref="UnitKeeper"/> gets the time and asks the same. A base of 31,468
    /// blocks went on 9 s after its arrival, and each node froze for 7 to 9 s to build it. The other rules (a player
    /// nearby, a contact course, a retiring node, a pin, a summons, the region tier) don't ask.</summary>
    private bool LoadMoveWaits(long unit, DateTime now) =>
        _unitArrived.TryGetValue(unit, out var known)
        && (now - known.At).TotalSeconds < HandoverSetting("unit.loadMoveQuietSeconds", 300);

    private void NoteLoadMoveWait(UnitRow row, string? target, DateTime now)
    {
        var known = _unitArrived[row.Unit];
        if (known.Noted)
            return;
        _unitArrived[row.Unit] = known with { Noted = true };
        Console.WriteLine(
            $"Unit placement: unit {row.Unit} stays on {row.Owner.Node}, which is over its load budget, not to {target}: it "
                + $"came {(now - known.At).TotalSeconds:F0} s ago (unit.loadMoveQuietSeconds)"
        );
    }

    /// <summary>Why <see cref="PinOf"/> holds the unit on <paramref name="node"/>, for the log.</summary>
    private string PinReason(long unit, string node) =>
        _unitPins.ContainsKey(unit) ? "pinned"
        : LobbyPinOf(unit) != null ? "pinned as the lobby's unit"
        : GroupMoveOf(unit, node) is { } group
            ? $"its group of players moves there, {group.Source} was over its load budget"
        : "summoned there";

    private GroupMove? GroupMoveOf(long unit, string node) =>
        _groupMoves.Find(move => move.Target == node && move.Units.Contains(unit));

    private void CountMoved(string source, string target, double load)
    {
        _spreadLoad[source] = _spreadLoad.GetValueOrDefault(source) - load;
        _spreadLoad[target] = _spreadLoad.GetValueOrDefault(target) + load;
    }
}
