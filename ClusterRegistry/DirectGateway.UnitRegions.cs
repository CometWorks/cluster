using System.Text.Json;

namespace ClusterRegistry;

/// <summary>
/// SE-2943: the region tier on units (clustering-plan Plan/MultiRegion.md §6.3, as the partition tier built it in
/// RegionAffinity.cs). A player plays where the player's body is; the units near the player follow the body by
/// placement. So the tier moves the body, alone or with the unit it is aboard:
///
/// - a group is a unit with the players aboard it (a carrier), or a player's body alone;
/// - want(group, region) = the group's players who come in through that region's relay (bots weigh 0) +
///   <c>RegionOwnerWeight</c> (0.5) x the PCU share of the carrier's builders whose home region it is;
/// - the group moves when its preferred region beats its current one by <c>RegionHysteresis</c> (0.5), has done so
///   without a break for <c>RegionConfirmSeconds</c> (120 s), and none of its players or its carrier moved between
///   regions in the last <c>RegionMinDwellSeconds</c> (600 s);
/// - to the node of that region with the fewest units that is serving, not retiring and not engaged in another region
///   move of this pass; one move per region pair and pass; a carrier by a grant (the players aboard follow the flip), a
///   body alone by a send (DirectGateway.UnitControl.cs);
/// - SE-3010: a group waits while one of its players is still loading the world (<see cref="LoadingHolds"/>). Its
///   confirmation runs on, so it moves on the first pass after the last one is world-ready;
/// - SE-3026: a carrier waits while a unit that stays behind is in contact range of it on its node
///   (<see cref="RegionMoveWaitsFor"/>): placement's contact course would bring it straight back;
/// - SE-3026: a carrier that is pinned or summoned to a node waits for the end of that hold;
/// - SE-3026: players on foot beside a carrier (<c>unit.regionOnFoot</c>) count for its region like those aboard, and a
///   body alone goes nowhere while it is beside a unit of its node. A visitor docked at a station took the station to
///   another region from under its owner, who stood beside it; the owner's body was then sent back alone and hopped
///   after the station, again at every dwell.
///
/// Inside a region, units spread by placement's own rules, which never cross a region.
/// </summary>
internal sealed partial class DirectGateway
{
    private readonly RegionAffinityState _unitRegionState = new();

    /// <summary>SE-3010: the clients a region move is waiting for, each logged once.</summary>
    private readonly HashSet<ulong> _regionLoadingNoted = [];

    /// <summary>SE-3026: the carriers a region move leaves beside a unit, with that unit (0: the carrier is pinned or
    /// summoned, -1: it stays home), and the clients whose body stays beside a unit, each logged once.</summary>
    private HashSet<(long Carrier, long Partner)> _regionContactNoted = [];

    /// <summary>A unit, or a body alone, and the players with it changed region: their dwell starts
    /// (<c>RegionMinDwellSeconds</c>) and GET /admin/v1/regions counts the move.</summary>
    private void NoteUnitRegionMove(
        IEnumerable<ulong> keys,
        string from,
        string to,
        bool withPlayers,
        DateTime now
    )
    {
        _unitRegionState.Moved(keys, from, to, withPlayers, now);
        _regionState.Moves.Add((now, from, to, withPlayers));
        _regionState.Moves.RemoveAll(x => (now - x.At).TotalHours > 1);
        _regionState.RegionMoves++;
        if (withPlayers)
            _regionState.RegionMovesWithPlayers++;
    }

    /// <summary>
    /// SE-3026: the unit that keeps <paramref name="carrier"/> on its node when the region tier wants it in
    /// <paramref name="preferred"/>, 0 for none. Placement brings two units of two regions on a contact course onto
    /// one node (<see cref="ContactPairs"/>), and one of them is then away from its players' region. The tier takes
    /// it home, but not while it is within <c>unit.contactMeters</c> (spheres) of a unit that stays: it would be a
    /// ghost to the station it docks at, and the contact course would fetch it back.
    ///
    /// A unit stays when a player who stays is at it: aboard it or within the same range of it, and neither aboard
    /// a carrier that prefers the same region nor a body alone that does. A unit nobody stays at follows its nearest
    /// player by placement's own rule, so a pilot parked at an empty base takes the base along as before. A carrier
    /// that prefers the same region counts through to what it is near in turn, and the keeper among such carriers
    /// (<see cref="UnitContactCourse.KeepsAcross"/>) goes first: the contact course then brings the others to its
    /// new node, where the other order would bring it back to theirs. So ships that came together go home together
    /// or not at all. Off with the contact course of two regions (<c>unit.contactRegionSeconds</c> 0) or the whole
    /// rule (<c>unit.contactSeconds</c> 0).
    /// </summary>
    internal long RegionMoveWaitsFor(
        long carrier,
        string preferred,
        IReadOnlyCollection<UnitRow> units,
        Func<long, UnitPlace?> placeOf,
        IReadOnlyDictionary<long, int> aboard,
        IEnumerable<CharacterPlace> players
    )
    {
        if (
            HandoverSetting("unit.contactSeconds", 7) <= 0
            || HandoverSetting("unit.contactRegionSeconds", 10) <= 0
            || units.FirstOrDefault(row => row.Unit == carrier) is not { Offline: false } own
            || placeOf(carrier) is not { } start
        )
            return 0;
        double meters = HandoverSetting("unit.contactMeters", 50);
        bool Leaves(ulong key) =>
            _unitRegionState.Preferred.TryGetValue(key, out var wants) && wants.Region == preferred;
        bool Within(UnitPlace place, double x, double y, double z, double radius) =>
            Math.Sqrt(
                (place.X - x) * (place.X - x)
                    + (place.Y - y) * (place.Y - y)
                    + (place.Z - z) * (place.Z - z)
            )
                - place.Radius
                - radius
            <= meters;
        var near = units
            .Where(row => !row.Offline && row.Owner.Node == own.Owner.Node && row.Unit != carrier)
            .Select(row => (Row: row, Place: placeOf(row.Unit)))
            .Where(x => x.Place != null)
            .ToArray();
        CharacterPlace[] staying = [.. StayingPlayers(own.Owner.Node, carrier, preferred, players)];
        HashSet<long> seen = [];
        Queue<UnitPlace> open = new([start]);
        while (open.TryDequeue(out UnitPlace? at))
            foreach ((UnitRow row, UnitPlace? place) in near)
            {
                if (seen.Contains(row.Unit) || !Within(place!, at.X, at.Y, at.Z, at.Radius))
                    continue;
                // SE-3063: what is at a unit that stays home stays with it.
                if (StaysHere(row))
                    return row.Unit;
                if (!Leaves((ulong)row.Unit))
                {
                    if (staying.Any(player => Within(place!, player.X, player.Y, player.Z, 0)))
                        return row.Unit;
                    continue;
                }
                if (
                    UnitContactCourse.KeepsAcross(
                        ContactBody(row, place!),
                        aboard.GetValueOrDefault(row.Unit),
                        ContactBody(own, start),
                        aboard.GetValueOrDefault(carrier)
                    )
                )
                    return row.Unit;
                seen.Add(row.Unit);
                open.Enqueue(place!);
            }
        return 0;
    }

    /// <summary>SE-3026: the players of <paramref name="node"/> who stay when the unit <paramref name="leaving"/>
    /// goes to <paramref name="region"/>: not aboard it, no bot, and the tier prefers that region neither for the
    /// carrier they are aboard nor for their body alone.</summary>
    private IEnumerable<CharacterPlace> StayingPlayers(
        string node,
        long leaving,
        string region,
        IEnumerable<CharacterPlace> players
    ) =>
        players.Where(player =>
            player.Node == node
            && player.Carrier != leaving
            && !IgnoredForRegion(player.Client, _costModel)
            && !(
                _unitRegionState.Preferred.TryGetValue(
                    player.Carrier != 0 ? (ulong)player.Carrier : BodyKey(player.Client),
                    out var wants
                )
                && wants.Region == region
            )
        );

    /// <summary>A region move candidate: a carrier unit with its players aboard, or a body alone (Carrier 0).</summary>
    internal sealed record UnitRegionGroup(ulong Key, long Carrier, ulong[] Clients, string Node);

    internal sealed record UnitRegionMove(
        UnitRegionGroup Group,
        string From,
        string To,
        string Target,
        double[] Want,
        double ConfirmedSeconds
    );

    /// <summary>The key a body alone keeps its region memory under; a carrier's is its unit id.</summary>
    internal static ulong BodyKey(ulong client) => client;

    private void UnitRegionPass(
        (ServedNode Node, PartitionReport Report)[] reports,
        CostModel model,
        DateTime now
    )
    {
        GatewayRegistry registry = _registry!;
        if (reports.Length < 2 || model.RegionMsPerPlayer <= 0)
            return;
        RegionInputs inputs = RegionInputsOf([.. reports.Select(x => x.Node.Node)]);
        if (!inputs.Active)
            return;
        HashSet<string> served = [.. reports.Select(x => x.Node.Node)];
        bool keepMoved = UnitKeepMovedOn;
        HashSet<string> retiring = [.. registry.RetiringNodes()];
        IReadOnlySet<string> held = registry.LapsedHeldNodes();
        var units = registry.Units();
        var owned = units
            .Where(row => !row.Offline)
            .GroupBy(row => row.Owner.Node)
            .ToDictionary(group => group.Key, group => group.Count());
        Dictionary<string, List<string>> byRegion = [];
        foreach (string node in reports.Select(x => x.Node.Node))
            if (!retiring.Contains(node) && !held.Contains(node))
            {
                string region = RegionOfNode(node);
                if (!byRegion.TryGetValue(region, out List<string>? list))
                    byRegion[region] = list = [];
                list.Add(node);
            }
        foreach (List<string> list in byRegion.Values)
            list.Sort(
                (a, b) =>
                    owned.GetValueOrDefault(a).CompareTo(owned.GetValueOrDefault(b))
                        is var c
                            and not 0
                        ? c
                        : string.CompareOrdinal(a, b)
            );
        UnitRegionGroup[] groups = UnitRegionGroups(
            registry.CharacterUnits(),
            units.ToDictionary(row => row.Unit),
            client =>
                _clients.TryGetValue(client, out ClientSession? session) && session.Client != null,
            held
        );
        Dictionary<long, ulong> clientOf = registry
            .CharacterUnits()
            .Where(x => x.Value.Identity != 0)
            .GroupBy(x => x.Value.Identity)
            .ToDictionary(group => group.Key, group => group.First().Key);
        HashSet<(long Carrier, long Partner)> waiting = [];
        Dictionary<long, int> aboard = PlayersAboard(registry);
        CharacterPlace[] players = registry.CharacterPlaces();
        // Beside is where the hop rule brings a body back from (CharacterUnits.NearUnit): by the unit's sphere.
        double reach = UnitRegionOnFootOn ? HandoverSetting("character.hopMeters", 50) : 0;
        bool Beside(long unit, CharacterPlace body) =>
            reach > 0
            && registry.UnitPlaceOf(unit) is { } at
            && Math.Sqrt(
                (at.X - body.X) * (at.X - body.X)
                    + (at.Y - body.Y) * (at.Y - body.Y)
                    + (at.Z - body.Z) * (at.Z - body.Z)
            ) - at.Radius
                <= reach;
        UnitRegionMove[] moves = ChooseUnitRegionMoves(
            groups,
            inputs,
            RegionOfNode,
            carrier =>
                registry
                    .UnitBuilderPcu(carrier)
                    .Where(x => clientOf.ContainsKey(x.Builder))
                    .Select(x => (clientOf[x.Builder], x.Pcu))
                    .ToArray(),
            region => byRegion.GetValueOrDefault(region) ?? [],
            model,
            _unitRegionState,
            now,
            client =>
            {
                if (!ClientLoading(client))
                    return false;
                if (_regionLoadingNoted.Add(client))
                    Console.WriteLine(
                        $"Region move: waits for client {client} to finish loading the world"
                    );
                return true;
            },
            (group, preferred) =>
            {
                if (group.Carrier == 0)
                {
                    if (
                        players.FirstOrDefault(x => x.Client == group.Clients[0]) is not { } body
                        || units.FirstOrDefault(row =>
                            !row.Offline && row.Owner.Node == group.Node && Beside(row.Unit, body)
                        )
                            is not { } unit
                    )
                        return false;
                    if (
                        waiting.Add(((long)body.Client, unit.Unit))
                        && !_regionContactNoted.Contains(((long)body.Client, unit.Unit))
                    )
                        Console.WriteLine(
                            $"Region move: client {body.Client}'s body alone stays on {group.Node}, not to {preferred}: "
                                + $"it is beside unit {unit.Unit}"
                        );
                    return true;
                }
                // SE-3063: placement brings such a unit home itself.
                if (
                    _homeNodes.Length > 0
                    && units.Any(row => row.Unit == group.Carrier && row.StayHome)
                )
                {
                    if (
                        waiting.Add((group.Carrier, -1))
                        && !_regionContactNoted.Contains((group.Carrier, -1))
                    )
                        Console.WriteLine(
                            $"Region move: unit {group.Carrier} stays on {group.Node}, not to {preferred}: it stays in "
                                + "the home region"
                        );
                    return true;
                }
                // SE-3026: placement would take a pinned or summoned unit back 3 s after the move, and the tier would
                // move it again once the dwell is over. A respawn holds the unit of its room for 90 s this way.
                if (keepMoved && PinOf(group.Carrier, now, served, retiring) is { } pin)
                {
                    if (
                        waiting.Add((group.Carrier, 0))
                        && !_regionContactNoted.Contains((group.Carrier, 0))
                    )
                        Console.WriteLine(
                            $"Region move: unit {group.Carrier} stays on {group.Node}, not to {preferred}: it is pinned "
                                + $"or summoned to {pin}"
                        );
                    return true;
                }
                if (
                    RegionMoveWaitsFor(
                        group.Carrier,
                        preferred,
                        units,
                        unit => registry.UnitPlaceOf(unit),
                        aboard,
                        players
                    )
                    is not (not 0 and var partner)
                )
                    return false;
                if (
                    waiting.Add((group.Carrier, partner))
                    && !_regionContactNoted.Contains((group.Carrier, partner))
                )
                    Console.WriteLine(
                        $"Region move: unit {group.Carrier} stays on {group.Node}, not to {preferred}: unit "
                            + $"{partner}, in contact range of it or of a unit that goes with it, stays with a "
                            + "player there or goes first"
                    );
                return true;
            },
            group =>
                players
                    .Where(body =>
                        body.Carrier == 0
                        && body.Node == group.Node
                        && _clients.TryGetValue(body.Client, out ClientSession? session)
                        && session.Client != null
                        && Beside(group.Carrier, body)
                    )
                    .Select(body => body.Client)
        );
        _regionContactNoted = waiting;
        _regionLoadingNoted.RemoveWhere(client => !ClientLoading(client));
        foreach (UnitRegionMove move in moves)
        {
            string wants = string.Join(
                "/",
                inputs.Regions.Select((r, i) => $"{r} {move.Want[i]:0.##}")
            );
            string what =
                move.Group.Carrier != 0
                    ? $"unit {move.Group.Carrier} with client(s) {string.Join(" ", move.Group.Clients)}"
                    : $"client {move.Group.Clients[0]}'s body alone";
            // SE-2945: a blocked unit stays on its node (placement's rule, DecideUnit).
            if (
                move.Group.Carrier != 0
                && NoteBlocked(move.Group.Carrier, registry.UnitPlaceOf(move.Group.Carrier))
            )
                continue;
            try
            {
                if (move.Group.Carrier != 0)
                    registry.GrantUnit(move.Group.Carrier, move.Target);
                else if (
                    !SendBodyAlone(
                        move.Group.Clients[0],
                        move.Group.Node,
                        move.Target,
                        $"region move to {move.To}"
                    )
                )
                    continue;
            }
            catch (RegistryConflictException conflict)
            {
                Console.WriteLine(
                    $"Region move: {what} {move.From} -> {move.To} skipped: {conflict.Message}"
                );
                continue;
            }
            List<ulong> keys = [move.Group.Key, .. move.Group.Clients.Select(BodyKey)];
            if (move.Group.Carrier != 0)
                keys.Add((ulong)move.Group.Carrier);
            NoteUnitRegionMove(keys, move.From, move.To, move.Group.Clients.Length != 0, now);
            Console.WriteLine(
                $"Region move: {what} {move.To}<-{move.From}, {move.Group.Node}->{move.Target}, want {wants}, "
                    + $"confirmed {move.ConfirmedSeconds:F0} s"
            );
        }
    }

    /// <summary>
    /// The groups of this pass: each carrier unit with the connected players aboard it, and each connected player's body
    /// alone. A dead player, a body on its way, one on a node cut off by a link-loss window or aboard a unit in a flip
    /// takes no part.
    /// </summary>
    internal static UnitRegionGroup[] UnitRegionGroups(
        IReadOnlyDictionary<ulong, CharacterUnitRow> rows,
        IReadOnlyDictionary<long, UnitRow> units,
        Func<ulong, bool> connected,
        IReadOnlySet<string> held
    )
    {
        List<UnitRegionGroup> groups = [];
        Dictionary<long, List<ulong>> aboard = [];
        foreach ((ulong client, CharacterUnitRow row) in rows.OrderBy(x => x.Key))
        {
            if (row.Dead || row.Transit || row.Character == 0 || !connected(client))
                continue;
            if (row.Carrier == 0)
            {
                if (!held.Contains(row.Node))
                    groups.Add(new UnitRegionGroup(BodyKey(client), 0, [client], row.Node));
                continue;
            }
            if (!aboard.TryGetValue(row.Carrier, out List<ulong>? list))
                aboard[row.Carrier] = list = [];
            list.Add(client);
        }
        foreach ((long carrier, List<ulong> clients) in aboard.OrderBy(x => x.Key))
            if (
                units.TryGetValue(carrier, out UnitRow? unit)
                && !unit.Offline
                && unit.Grant == null
                && unit.Unload == 0
                && !held.Contains(unit.Owner.Node)
            )
                groups.Add(
                    new UnitRegionGroup((ulong)carrier, carrier, [.. clients], unit.Owner.Node)
                );
        return [.. groups];
    }

    /// <summary>
    /// The region tier's decision for one pass, without side effects but on <paramref name="state"/>'s memory of
    /// preferences (updated here) and moves (the caller records the moves it makes). <paramref name="owners"/> gives a
    /// carrier's builders as (client, PCU); <paramref name="nodesOf"/> a region's candidate nodes, best first;
    /// <paramref name="loading"/> whether a client holds its group because it is still loading the world (SE-3010);
    /// <paramref name="stays"/> whether a group due for the given region stays for a unit beside it (SE-3026);
    /// <paramref name="beside"/> the players on foot beside a carrier, who count for its region like those aboard.
    /// </summary>
    internal static UnitRegionMove[] ChooseUnitRegionMoves(
        UnitRegionGroup[] groups,
        RegionInputs inputs,
        Func<string, string> regionOf,
        Func<long, (ulong Client, int Pcu)[]> owners,
        Func<string, IReadOnlyList<string>> nodesOf,
        CostModel model,
        RegionAffinityState state,
        DateTime now,
        Func<ulong, bool>? loading = null,
        Func<UnitRegionGroup, string, bool>? stays = null,
        Func<UnitRegionGroup, IEnumerable<ulong>>? beside = null
    )
    {
        List<UnitRegionMove> moves = [];
        HashSet<ulong> seen = [];
        if (!inputs.Active || model.RegionMsPerPlayer <= 0)
            return [];
        HashSet<string> engaged = [];
        HashSet<(string, string)> pairs = [];
        foreach (UnitRegionGroup group in groups)
        {
            seen.Add(group.Key);
            foreach (ulong client in group.Clients)
                seen.Add(BodyKey(client));
            double[] want = new double[inputs.Regions.Length];
            void Add(string region, double amount)
            {
                int index = inputs.RegionIndex(region);
                if (index >= 0)
                    want[index] += amount;
            }
            IEnumerable<ulong> onFoot = group.Carrier != 0 && beside != null ? beside(group) : [];
            foreach (ulong client in group.Clients.Concat(onFoot))
                if (!IgnoredForRegion(client, model))
                    Add(inputs.ClientRegion(client) ?? inputs.HomeRegion, 1);
            if (group.Carrier != 0 && model.RegionOwnerWeight > 0)
            {
                var builders = owners(group.Carrier)
                    .Where(x => x.Pcu > 0 && !IgnoredForRegion(x.Client, model))
                    .ToArray();
                double total = builders.Sum(x => (double)x.Pcu);
                foreach ((ulong client, int pcu) in builders)
                    Add(inputs.PlayerHome(client), model.RegionOwnerWeight * pcu / total);
            }
            string current = regionOf(group.Node);
            int currentIndex = inputs.RegionIndex(current);
            if (currentIndex < 0)
                continue;
            int best = currentIndex;
            for (int r = 0; r < want.Length; r++)
                if (want[r] > want[best])
                    best = r;
            if (
                best == currentIndex
                || want[best] - want[currentIndex] < Math.Max(model.RegionHysteresis, 1e-9)
            )
            {
                state.Preferred.Remove(group.Key);
                continue;
            }
            string preferred = inputs.Regions[best];
            DateTime since =
                state.Preferred.TryGetValue(group.Key, out var known) && known.Region == preferred
                    ? known.Since
                    : now;
            state.Preferred[group.Key] = (preferred, since);
            double confirmed = (now - since).TotalSeconds;
            if (confirmed < model.RegionConfirmSeconds)
                continue;
            IEnumerable<ulong> dwellKeys = group.Clients.Select(BodyKey).Append(group.Key);
            if (
                dwellKeys.Any(key =>
                    state.LastMove.TryGetValue(key, out DateTime at)
                    && (now - at).TotalSeconds < model.RegionMinDwellSeconds
                )
            )
                continue;
            // SE-3010: asked last, so only a move that is due waits and gets logged. Every client is asked.
            if (loading != null && group.Clients.Count(loading) != 0)
                continue;
            if (stays?.Invoke(group, preferred) == true)
                continue;
            if (engaged.Contains(group.Node) || pairs.Contains((current, preferred)))
                continue;
            string? target = nodesOf(preferred).FirstOrDefault(node => !engaged.Contains(node));
            if (target == null)
                continue;
            engaged.Add(group.Node);
            engaged.Add(target);
            pairs.Add((current, preferred));
            moves.Add(new UnitRegionMove(group, current, preferred, target, want, confirmed));
        }
        // The memory keeps the keys of this pass and every move of the last dwell, so a player who logs off for a minute
        // comes back with its dwell.
        foreach (
            ulong key in state
                .LastMove.Where(x => (now - x.Value).TotalSeconds < model.RegionMinDwellSeconds)
                .Select(x => x.Key)
        )
            seen.Add(key);
        state.Retain(seen);
        return [.. moves];
    }

    /// <summary>
    /// SE-2943: the region picture of /admin/v1/regions by the character rows: per ingress region its connected players
    /// and those of them playing on a node of another region, and per "ingress->node region" pair how many play that
    /// way. A player plays on the node of its row, or on its carrier's owner when aboard a unit that is online.
    /// <paramref name="ingressOf"/> is null for a client that is not connected.
    /// </summary>
    internal static RegionSnapshot UnitRegionSnapshot(
        IReadOnlyDictionary<ulong, CharacterUnitRow> rows,
        Func<long, UnitRow?> unitOf,
        Func<ulong, string?> ingressOf,
        Func<string, string> regionOf,
        Func<ulong, bool> ignored,
        DateTime now
    )
    {
        Dictionary<string, int> players = [],
            cross = [],
            pairs = [];
        foreach ((ulong client, CharacterUnitRow row) in rows)
        {
            if (ignored(client) || ingressOf(client) is not { } ingress)
                continue;
            string node =
                row.Carrier != 0 && unitOf(row.Carrier) is { Offline: false } carrier
                    ? carrier.Owner.Node
                    : row.Node;
            players[ingress] = players.GetValueOrDefault(ingress) + 1;
            string region = regionOf(node);
            if (region == ingress)
                continue;
            cross[ingress] = cross.GetValueOrDefault(ingress) + 1;
            string pair = $"{ingress}->{region}";
            pairs[pair] = pairs.GetValueOrDefault(pair) + 1;
        }
        return new RegionSnapshot(now, players, cross, pairs);
    }

    /// <summary>SE-2943: the cross-region chat notice (SE-2196 §12.2) by the character rows: a connected player whose
    /// body is on a node of another region than its relay's hears it.</summary>
    private void UnitRegionNoticePass(CostModel model, DateTime now)
    {
        RegionPolicy policy = Policy;
        if (!policy.Notice.Enabled || _registry is not { } registry)
            return;
        ServedNode[] served = ServedNodes();
        RegionNoticeOnce(
            registry
                .CharacterUnits()
                .Where(x => !x.Value.Dead && !x.Value.Transit && x.Value.Character != 0)
                .Select(x =>
                    (
                        Client: x.Key,
                        Node: x.Value.Carrier != 0
                        && registry.UnitOwner(x.Value.Carrier) is { Offline: false } carrier
                            ? carrier.Owner.Node
                            : x.Value.Node
                    )
                )
                .Select(x => (x.Client, Node: served.FirstOrDefault(n => n.Node == x.Node)))
                .Where(x => x.Node != null)
                .Select(x => (x.Client, x.Node!)),
            model,
            now
        );
    }
}

internal sealed partial class GatewayRegistry
{
    /// <summary>SE-2943: a unit's builders and their PCU, from its ledger (SE-2941); empty without one.</summary>
    internal (long Builder, int Pcu)[] UnitBuilderPcu(long unit)
    {
        string? usage;
        lock (_lock)
            usage = _state.UnitLedgers.GetValueOrDefault(unit)?.Usage;
        if (string.IsNullOrEmpty(usage))
            return [];
        try
        {
            using JsonDocument document = JsonDocument.Parse(usage);
            return
            [
                .. document
                    .RootElement.EnumerateArray()
                    .Where(x => x.TryGetProperty("i", out _) && x.TryGetProperty("p", out _))
                    .Select(x => (x.GetProperty("i").GetInt64(), x.GetProperty("p").GetInt32())),
            ];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
