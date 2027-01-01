namespace ClusterRegistry;

/// <summary>
/// SE-2881: placement v1 of units (Docs/GhostGrids.md, "Placement"). The Gateway's unit control loop runs it on each
/// complete pass of node reports, when <c>unit.placement</c> is on. A unit follows the players:
///
/// - an offline unit loads on the node of the nearest player within <c>unit.wakeMeters</c>;
/// - a simulated unit is granted to the node of the nearest player when its owner has no player as near (the owners
///   flip what is granted; SE-2940: the players aboard go with it);
/// - a simulated unit with no player within 1.5 x <c>unit.wakeMeters</c> for <c>unit.idleSeconds</c> is unloaded, a
///   logged-off player's body aboard with it;
/// - SE-2969: that unload is withdrawn while it is pending once a player is within <c>unit.wakeMeters</c> again, so the
///   unit stays loaded in front of a player who comes back; SE-2970: also once the unit is pinned or summoned, or
///   held for a returning player whose body is aboard;
/// - SE-2981: the unload of a retiring node's unit stays pending, but a player (SE-3019: of the retiring node too), a
///   pin or a summons of another node still gets the unit by a grant;
/// - SE-3010: no grant and no unload while a connected client aboard the unit is still loading the world; on a
///   retiring node until the drain's patience for its units is over (<see cref="LoadingKeeps"/>);
/// - SE-3019: no unload while the living body of a connected player (a session admitted, loading or world-ready) is
///   aboard, wherever the players' places put that player; a pending idle unload is withdrawn. On a retiring node
///   such a unit is granted to the drain's receiver, which drops a pending unload, or that unload is withdrawn while
///   the client still loads (<see cref="DecideSessionAboard"/>);
/// - SE-2899: a fast player (on foot or riding, at <c>unit.fastMps</c> or more) counts for none of these until it slows
///   down;
/// - SE-3026: two units of different nodes on a contact course come onto one node before they touch
///   (<see cref="ContactPairs"/>), and no rule above grants one of them away until
///   <c>unit.contactQuietSeconds</c> after that course ended;
/// - SE-3476: three or more flying units linked by contact courses come onto one node (<see cref="UnitSwarms"/>).
///
/// SE-2940: the players are the online characters the nodes report (<see cref="GatewayRegistry.CharacterPlaces"/>).
///
/// Every decision is one the GhostFlip model lets placement make at any time (RegLoad, RegGrant, RegWithdraw,
/// RegUnload, RegKeep); the Registry's guards keep each one safe whatever this pass decides.
/// </summary>
internal sealed partial class DirectGateway
{
    /// <summary>A player's place: its character, the node that holds it and the speed it moves at.</summary>
    internal readonly record struct PlayerPlace(
        string Node,
        double X,
        double Y,
        double Z,
        double Speed,
        bool Fast = false,
        bool Aboard = false,
        bool Held = false
    );

    private readonly Dictionary<long, DateTime> _unitAsked = [];
    private readonly Dictionary<long, DateTime> _unitIdleSince = [];

    /// <summary>SE-2969: the unload placement asked of each unit because it was idle. Only that one is withdrawn when
    /// a player comes back: a retiring node's unit and an administrator's unload still leave. Kept in memory, so an
    /// unload pending over a Gateway restart completes.</summary>
    private readonly Dictionary<long, long> _unitIdleUnloads = [];

    /// <summary>SE-2913: since when placement has wanted each unit spread away from its player's node.</summary>
    private readonly Dictionary<long, DateTime> _unitFarSince = [];

    // SE-2945: log each plugin block once until it clears.
    private readonly Dictionary<long, string> _unitBlocked = [];

    /// <summary>SE-3010: the units placement is keeping for a loading client aboard, each logged once.</summary>
    private readonly HashSet<long> _unitLoadingNoted = [];

    /// <summary>SE-2945: whether the unit's place has a BlockedBy; logs it once per unit until it clears.</summary>
    private bool NoteBlocked(long unit, UnitPlace? place)
    {
        if (place?.BlockedBy is not { } by)
        {
            if (_unitBlocked.Remove(unit))
                Console.WriteLine($"Unit placement: unit {unit} is no longer blocked");
            return false;
        }
        if (!_unitBlocked.TryGetValue(unit, out string? logged) || logged != by)
        {
            _unitBlocked[unit] = by;
            Console.WriteLine(
                $"Unit placement: unit {unit} stays loaded, blocked by {by}: no idle unload, spread or region move"
            );
        }
        return true;
    }

    /// <summary>
    /// SE-2913 test pins: unit to node. Placement keeps a pinned unit on its node (loads or grants it there) and never
    /// unloads it, so a test can put a target on another node than the player's. Admin only, kept in memory.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, string> _unitPins =
        new();

    /// <summary>SE-3231: the units of retiring nodes whose grant was withdrawn: without a player near they unload.</summary>
    private readonly HashSet<long> _unitDrainFailed = [];

    /// <summary>A grant not flipped after this is withdrawn.</summary>
    private static readonly TimeSpan UnitGrantPatience = TimeSpan.FromSeconds(60);

    /// <summary>One decision per unit this often at most: a flip or a load takes a few seconds to show in the reports.</summary>
    private static readonly TimeSpan UnitDecisionSpacing = TimeSpan.FromSeconds(10);

    // On unless set to false: the handover config holds only the keys set at runtime, not ClusterConfig's defaults.
    private bool UnitSpreadOn =>
        _registry != null
        && (
            !_registry.HandoverConfig().Values.TryGetValue("unit.spread", out string? value)
            || !bool.TryParse(value, out bool on)
            || on
        );

    /// <summary>SE-2917: each node's sim load this pass, us/s: its units' measured load, plus and minus the units
    /// placement moved in the pass.</summary>
    private readonly Dictionary<string, double> _spreadLoad = [];

    /// <summary>A node's first figure for a unit comes 5 s after the start, plus the time until its next report.</summary>
    private static readonly TimeSpan UnmeasuredTime = TimeSpan.FromSeconds(10);

    private UnitSpread Spread(
        GatewayRegistry registry,
        UnitRow[] rows,
        (ServedNode Node, PartitionReport Report)[] reports,
        HashSet<string> served,
        HashSet<string> retiring,
        DateTime now
    )
    {
        var hosts = registry
            .Nodes()
            .Where(node => node.Role == NodeRole.Regular && !node.Spare)
            .ToDictionary(node => node.Node, node => node.Host ?? "");
        _spreadLoad.Clear();
        foreach ((ServedNode node, PartitionReport report) in reports)
            _spreadLoad[node.Node] = report.UnitsLoadUs;
        // SE-3363: a node measures a unit from 5 s after its start. Where nothing else is measured it reports no load at
        // all until then, and it would get the next large unit, too.
        var idle = reports
            .Where(x => x.Report.UnitsLoadUs == 0)
            .Select(x => x.Node.Node)
            .ToHashSet();
        foreach (UnitRow row in rows)
            if (
                !row.Offline
                && now - _unitArrived[row.Unit].At < UnmeasuredTime
                && idle.Contains(row.Owner.Node)
            )
                _spreadLoad[row.Owner.Node] += _unitLoads.GetValueOrDefault(row.Unit);
        // SE-3358: a unit on its way counts on its target. A large one takes half a minute to go, and its node gave more
        // away meanwhile.
        foreach (UnitRow row in rows)
            if (
                row is { Offline: false, Grant.Target.Node: var to }
                && _spreadLoad.ContainsKey(row.Owner.Node)
                && _spreadLoad.ContainsKey(to)
            )
                CountMoved(row.Owner.Node, to, registry.UnitPlaceOf(row.Unit)?.LoadUs ?? 0);
        string[] candidates =
        [
            .. hosts.Keys.Where(node =>
                served.Contains(node) && !retiring.Contains(node) && _spreadLoad.ContainsKey(node)
            ),
        ];
        double budget = HandoverSetting("unit.nodeLoadUs", 600000);
        double moveCost = HandoverSetting("unit.moveCostUs", 150000);
        double horizon = HandoverSetting("unit.moveHorizonSeconds", 120);
        double otherHost = HandoverSetting("unit.moveCostOtherHost", 4);
        bool SameHost(string a, string b) =>
            hosts.TryGetValue(a, out string? x)
            && x != ""
            && hosts.TryGetValue(b, out string? y)
            && x == y;
        // A move's cost by where it goes: the measured cost of a flip on the receiving node within a host, more to
        // another host (its ghosts answer over the network), never to another region.
        double Factor(string from, string to) =>
            SameHost(from, to) ? 1
            : RegionOfNode(from) == RegionOfNode(to) ? otherHost
            : double.PositiveInfinity;
        return new UnitSpread(
            (from, load) =>
                SpreadTarget(
                    from,
                    load,
                    candidates,
                    _spreadLoad,
                    budget,
                    moveCost,
                    horizon,
                    Factor
                ),
            (owner, player) => owner != player && Factor(owner, player) < double.PositiveInfinity,
            node => _spreadLoad.GetValueOrDefault(node) > budget,
            HandoverSetting("unit.nearMeters", 500),
            HandoverSetting("unit.nearSeconds", 10),
            (from, load, units, allowed) =>
                SpreadTarget(
                    from,
                    load,
                    candidates.Where(allowed),
                    _spreadLoad,
                    budget,
                    moveCost * units,
                    horizon,
                    Factor
                )
        );
    }

    /// <summary>SE-2917: where a unit of <paramref name="load"/> us/s goes from <paramref name="from"/>: a node that
    /// stays at 85% of <paramref name="budget"/> or under with it, where the load saved over <paramref name="horizon"/>
    /// seconds pays for the move (<paramref name="moveCost"/> us on the receiving node, times the route's factor); the
    /// cheapest route first, then the least loaded node. Null when no node qualifies.</summary>
    internal static string? SpreadTarget(
        string from,
        double load,
        IEnumerable<string> candidates,
        IReadOnlyDictionary<string, double> loads,
        double budget,
        double moveCost,
        double horizon,
        Func<string, string, double> factor
    ) =>
        candidates
            .Where(node =>
                node != from
                && loads.GetValueOrDefault(node) + load <= 0.85 * budget
                && load * horizon >= moveCost * factor(from, node)
            )
            .OrderBy(node => factor(from, node))
            .ThenBy(node => loads.GetValueOrDefault(node))
            .ThenBy(node => node, StringComparer.Ordinal)
            .FirstOrDefault();

    // SE-2946: on unless the key says "false". With partitions gone nothing else places a unit, so a missing key is on;
    // HandoverSetting reads numbers only.
    private bool UnitPlacementOn =>
        _registry != null
        && !(
            _registry.HandoverConfig().Values.TryGetValue("unit.placement", out string? value)
            && bool.TryParse(value, out bool on)
            && !on
        );

    /// <summary>The clock of the placement pass, for a self-test that replays minutes.</summary>
    internal DateTime? TestPlacementNow { get; set; }

    private void PlaceUnits((ServedNode Node, PartitionReport Report)[] reports)
    {
        GatewayRegistry? registry = _registry;
        if (registry == null || reports.Length == 0 || !UnitPlacementOn)
            return;
        double wake = HandoverSetting("unit.wakeMeters", 3000);
        TimeSpan idle = TimeSpan.FromSeconds(HandoverSetting("unit.idleSeconds", 120));
        DateTime now = TestPlacementNow ?? DateTime.UtcNow;
        var served = reports.Select(x => x.Node.Node).ToHashSet();
        foreach ((ServedNode node, _) in reports)
            _nodeSilences.Heard(node.Node, node.Epoch, now);
        // SE-2899: a player passing by fast (a trade lane) wakes no unit and pulls none to its node until it slows down.
        // SE-2913: fast for placement is unit.fastMps (500 m/s), not the partitions' fast.enterMps: a ship flying at
        // 360 m/s past a station still pulls the units it may hit.
        double fastMps = HandoverSetting("unit.fastMps", 500);
        // SE-2913: grants and loads are paced. A rotation once moved a player's partition and placement granted all 214
        // units around it to the new node in one pass: their 214 shadow streams and flips starved both nodes' thread
        // pools, the old node missed its lease and held its simulation, and the player saw the world freeze. Now each
        // node has at most unit.maxPendingMoves grants in flight and takes as many loads per pass, the units nearest
        // to a player first. No unit goes to a retiring node.
        int cap = Math.Max(1, (int)HandoverSetting("unit.maxPendingMoves", 8));
        var retiring = registry.RetiringNodes().ToHashSet();
        List<PlayerPlace> players = PlayersOf(
            registry.CharacterPlaces(),
            served,
            fastMps,
            carrier => PinOf(carrier, now, served, retiring) != null
        );
        UnitRow[] rows = registry.Units();
        NoteArrivals(registry, rows, now);
        DiscoverGrids(registry, rows, served, fastMps, wake, now);
        DiscoverCharacters(registry, rows, served);
        var pending = rows.Where(row => row.Grant != null)
            .GroupBy(row => row.Grant!.Target.Node)
            .ToDictionary(group => group.Key, group => group.Count());
        var pacer = new UnitMovePacer(cap, retiring, pending);
        UnitSpread? spread = UnitSpreadOn
            ? Spread(registry, rows, reports, served, retiring, now)
            : null;
        // SE-2943: no move into or out of a node cut off inside a link-loss window (the Registry refuses it too).
        IReadOnlySet<string> held = registry.LapsedHeldNodes();
        FindHomeNodes(rows, served, retiring, held);
        // SE-3010: the units with a client aboard who is still loading the world.
        HashSet<long> loadingAboard =
        [
            .. registry
                .CharacterUnits()
                .Where(x =>
                    x.Value is { Carrier: not 0, Character: not 0, Dead: false }
                    && ClientLoading(x.Key)
                )
                .Select(x => x.Value.Carrier),
        ];
        _unitLoadingNoted.IntersectWith(loadingAboard);
        // SE-3019: the units with a connected player's living body aboard, by the players' rows. A node reports the
        // place of such a player only once the client controls its body, seconds after it is world-ready.
        HashSet<long> sessionAboard =
        [
            .. registry
                .CharacterUnits()
                .Where(x =>
                    x.Value is { Carrier: not 0, Character: not 0, Dead: false }
                    && _clients.ContainsKey(x.Key)
                )
                .Select(x => x.Value.Carrier),
        ];
        bool DrainIsOverdue(string node) =>
            DrainOverdue(
                retiring.Contains(node),
                _retiringUnitsSince.TryGetValue(node, out DateTime since) ? now - since : null,
                UnitDrainPatience
            );
        bool LoadingKeepsUnit(UnitRow row, UnitDecision decision)
        {
            if (
                !LoadingKeeps(
                    decision,
                    DrainIsOverdue(row.Owner.Node),
                    loadingAboard.Contains(row.Unit)
                )
            )
                return false;
            if (_unitLoadingNoted.Add(row.Unit))
                Console.WriteLine(
                    $"Unit placement: unit {row.Unit} stays on {row.Owner.Node} while a client aboard loads the world "
                        + $"(no {decision.Move.ToString().ToLowerInvariant()}: {decision.Why})"
                );
            return true;
        }
        // SE-3436: a grant given before such a client connected goes back, or the flip would end its session.
        foreach (UnitRow row in rows)
            if (
                row is { Grant: { } grant, Probing: false }
                && loadingAboard.Contains(row.Unit)
                && served.Contains(row.Owner.Node)
                && !DrainIsOverdue(row.Owner.Node)
                && !held.Contains(row.Owner.Node)
                && !held.Contains(grant.Target.Node)
                && registry.WithdrawUnit(row.Unit)
            )
            {
                _unitSentAway.Remove(row.Unit);
                Console.WriteLine(
                    $"Unit placement: unit {row.Unit} grant to {grant.Target.Node} withdrawn: a client aboard loads the world"
                );
            }
        if (spread != null)
            PlaceGroups(
                registry,
                rows,
                served,
                retiring,
                held,
                loadingAboard,
                spread,
                wake,
                fastMps,
                now
            );
        Dictionary<string, string?> receivers = [];
        string? DrainTo(string node) =>
            receivers.TryGetValue(node, out string? known)
                ? known
                : receivers[node] = DrainReceiver(registry, node, served, retiring);
        // SE-3230: a takeover the target refused (the unit is inside a grid there) is not ordered again at once.
        HashSet<(long Unit, string Node)> refused = registry.RefusedGrants(
            TimeSpan.FromSeconds(HandoverSetting("unit.refusedSeconds", 300))
        );
        // SE-3377: nor is a flip that failed with the unit standing still.
        HashSet<(long Unit, string Node)> failed = registry.FailedFlips(
            TimeSpan.FromSeconds(HandoverSetting("unit.refusedSeconds", 300))
        );
        refused.UnionWith(failed);
        // SE-2943: units resting on each other on two nodes come together first, ahead of every rule below; until then
        // (and until a node's unit pass merged a pair on one node) the rules below move neither.
        HashSet<long> restBound = PlaceRestPairs(
            registry,
            rows,
            served,
            retiring,
            held,
            pacer,
            now,
            LoadingKeepsUnit,
            refused,
            spread
        );
        HashSet<long> contactHeld =
        [
            .. _unitContacts.Keys.SelectMany(key => new[] { key.Item1, key.Item2 }),
            .. _swarmHeld,
        ];
        double join = HandoverSetting("unit.restJoinMeters", 1);
        int pullMax = (int)HandoverSetting("unit.restPullMax", 10);
        List<UnitRestPlacement.Body> offline =
        [
            .. rows.Select(UnitRestPlacement.OfflineBody).OfType<UnitRestPlacement.Body>(),
        ];
        HashSet<long> loaded = [];
        // SE-3063: what an offline unit rests on, or what rests on it, loads with it, so it loads at home as well.
        foreach (
            UnitRestPlacement.Body body in rows.Where(row =>
                    row is { Offline: true, StayHome: true }
                )
                .Select(UnitRestPlacement.OfflineBody)
                .OfType<UnitRestPlacement.Body>()
                .ToArray()
        )
        {
            (long[] supports, long[] riders, _) = UnitRestPlacement.Neighbors(
                body,
                offline,
                join,
                pullMax
            );
            foreach (UnitRow row in rows)
                row.StayHome |= supports.Contains(row.Unit) || riders.Contains(row.Unit);
        }
        // SE-2943: an offline unit loads with the offline units it rests on, first, and those resting on it, after it,
        // all on its node and in this pass. Such a group may take the node over its load cap: split over two passes, a
        // ship would load a pass before its pad.
        string Load(UnitRow row, string node)
        {
            (long[] supports, long[] riders, int dropped) = UnitRestPlacement.OfflineBody(row)
                is { } body
                ? UnitRestPlacement.Neighbors(
                    body,
                    offline.Where(other =>
                        !loaded.Contains(other.Unit)
                        && (PinOf(other.Unit, now, served, retiring) is not { } pin || pin == node)
                    ),
                    join,
                    pullMax
                )
                : ([], [], 0);
            if (dropped > 0)
                Console.WriteLine(
                    $"Unit placement: unit {row.Unit} loads with its {pullMax} nearest rest neighbors, {dropped} more left offline (unit.restPullMax)"
                );
            long[] withSupports = [.. supports.Where(unit => LoadNeighbor(unit, node))];
            registry.LoadUnit(row.Unit, node);
            loaded.Add(row.Unit);
            long[] withRiders = [.. riders.Where(unit => LoadNeighbor(unit, node))];
            return (
                    withSupports.Length > 0
                        ? $", after the units it rests on: {string.Join(",", withSupports)}"
                        : ""
                )
                + (
                    withRiders.Length > 0
                        ? $", before the units resting on it: {string.Join(",", withRiders)}"
                        : ""
                );
        }
        bool LoadNeighbor(long unit, string node)
        {
            try
            {
                registry.LoadUnit(unit, node);
            }
            catch (RegistryConflictException exception)
            {
                Console.WriteLine(
                    $"Unit placement: unit {unit} not loaded with its neighbor ({exception.Message})"
                );
                return false;
            }
            loaded.Add(unit);
            pacer.Count(node);
            _unitAsked[unit] = now;
            return true;
        }
        // SE-2943: units a player comes back to (a node kill, a reconnect) are held and load first, within the pacer.
        Dictionary<long, string> aboard = registry.HeldCarriers(
            _clients.Keys.ToHashSet(),
            TimeSpan.FromSeconds(HandoverSetting("unit.joinHoldSeconds", 300))
        );
        Dictionary<long, KeepOrder> keep = PlanKept(
            registry,
            rows,
            reports,
            players,
            served,
            retiring,
            held,
            spread,
            wake,
            now
        );
        PlanHeld(registry, rows, SteadyNodes(rows, served, retiring, held), keep, now); // SE-3366
        _unitDrainFailed.IntersectWith(
            rows.Where(row => retiring.Contains(row.Owner.Node)).Select(row => row.Unit)
        );
        // SE-3231: the drain's receiver gave the unit back, did not take it in time or is cut off.
        bool DrainRefused(UnitRow row) =>
            retiring.Contains(row.Owner.Node)
            && DrainTo(row.Owner.Node) is { } receiver
            && (
                _unitDrainFailed.Contains(row.Unit)
                || refused.Contains((row.Unit, receiver))
                || held.Contains(receiver)
            );
        foreach (
            UnitRow row in rows.OrderBy(row => aboard.ContainsKey(row.Unit) ? 0 : 1)
                .ThenBy(row => PlayerGap(registry, row, players))
        )
        {
            if (
                _unitAsked.TryGetValue(row.Unit, out DateTime asked)
                && now - asked < UnitDecisionSpacing
            )
                continue;
            if (
                loaded.Contains(row.Unit)
                // A grant in flight still gets withdrawn when it does not flip, and a pending unload when a player
                // is back (SE-2969).
                || restBound.Contains(row.Unit)
                    && row.Grant == null
                    && row.Unload == 0
                    && !retiring.Contains(row.Owner.Node)
                    && PinOf(row.Unit, now, served, retiring) == null
            )
                continue;
            try
            {
                if (
                    PlaceUnit(
                        registry,
                        row,
                        players,
                        served,
                        wake,
                        idle,
                        now,
                        retiring,
                        decision =>
                        {
                            if (
                                decision.Move != UnitMove.Idle
                                && (
                                    held.Contains(row.Owner.Node)
                                    || decision.Node != null && held.Contains(decision.Node)
                                )
                            )
                                return false;
                            if (LoadingKeepsUnit(row, decision))
                                return false;
                            // SE-3377: a summons waits, too: the player it is for may be aboard. An administrator's pin
                            // and a node that closes don't.
                            if (
                                decision is { Move: UnitMove.Grant, Node: { } next }
                                && failed.Contains((row.Unit, next))
                                && !retiring.Contains(row.Owner.Node)
                                && !_unitPins.ContainsKey(row.Unit)
                            )
                                return false;
                            // SE-3026: a unit the contact rule brought to its partner is not granted away by another
                            // rule, and none is granted to the node of a unit it touches before the takeover is
                            // over (SE-3029). A drain and a pin still move it.
                            if (
                                decision.Move == UnitMove.Grant
                                && (
                                    contactHeld.Contains(row.Unit)
                                    || decision.Node != null
                                        && (
                                            _unitLate.Contains((row.Unit, decision.Node))
                                            || refused.Contains((row.Unit, decision.Node))
                                        )
                                )
                                && !retiring.Contains(row.Owner.Node)
                                && PinOf(row.Unit, now, served, retiring) == null
                                // SE-3063: nor does a ship beside it keep a unit abroad that stays home.
                                && HomeFor(row, row.Owner.Node) == row.Owner.Node
                            )
                                return false;
                            if (!pacer.Admit(decision))
                                return false;
                            if (
                                spread != null
                                && decision is { Move: UnitMove.Grant, Node: { } to }
                                && registry.UnitPlaceOf(row.Unit) is { LoadUs: var load }
                            )
                            {
                                _spreadLoad[to] = _spreadLoad.GetValueOrDefault(to) + load;
                                _spreadLoad[row.Owner.Node] =
                                    _spreadLoad.GetValueOrDefault(row.Owner.Node) - load;
                            }
                            return true;
                        },
                        spread,
                        DrainTo,
                        Load,
                        aboard,
                        sessionAboard.Contains(row.Unit),
                        loadingAboard.Contains(row.Unit) && !DrainIsOverdue(row.Owner.Node),
                        DrainRefused(row),
                        keep.TryGetValue(row.Unit, out KeepOrder kept) ? kept : null
                    ) is
                    { } decision
                )
                {
                    _unitAsked[row.Unit] = now;
                    Console.WriteLine($"Unit placement: unit {row.Unit} {decision}");
                }
            }
            catch (RegistryConflictException exception)
            {
                // The row moved between the read and the decision; the next pass sees the new one.
                _unitAsked[row.Unit] = now;
                Console.WriteLine($"Unit placement: unit {row.Unit} skipped ({exception.Message})");
            }
        }
        foreach (
            long gone in _unitIdleSince
                .Keys.Concat(_unitFarSince.Keys)
                .Concat(_unitIdleUnloads.Keys)
                .Where(id => registry.UnitOwner(id) == null)
                .ToArray()
        )
        {
            _unitIdleSince.Remove(gone);
            _unitFarSince.Remove(gone);
            _unitBlocked.Remove(gone);
            _unitIdleUnloads.Remove(gone);
        }
    }

    // On unless set to false, like unit.spread: the nodes' unit pass, which merges units resting on each other.
    private bool UnitLifecycleOn =>
        _registry != null
        && (
            !_registry.HandoverConfig().Values.TryGetValue("unit.lifecycle", out string? value)
            || !bool.TryParse(value, out bool on)
            || on
        );

    /// <summary>
    /// SE-2943: grants that bring units resting on each other onto one node (<see cref="UnitRestPlacement"/>); the units
    /// of every such pair are returned, for the other rules to leave alone this pass. A pair already on one node is
    /// left alone only while the nodes' unit pass runs (<c>unit.lifecycle</c>), which merges it into one unit within a
    /// second, and for <see cref="UnitRestMergeWait"/> at most; the merged unit then follows the rules as one. A pinned unit stays: the other one of its pair comes to
    /// it, and a pair of two pinned units is the pins' business.
    /// </summary>
    /// <summary>SE-2943: since when each unit has had a rest partner on its own node, not merged yet.</summary>
    private readonly Dictionary<long, DateTime> _unitRestSince = [];

    /// <summary>SE-2943: the unit pass merges a pair on one node within a second or two; this is ample.</summary>
    private static readonly TimeSpan UnitRestMergeWait = TimeSpan.FromSeconds(30);

    private HashSet<long> PlaceRestPairs(
        GatewayRegistry registry,
        UnitRow[] rows,
        HashSet<string> served,
        HashSet<string> retiring,
        IReadOnlySet<string> held,
        UnitMovePacer pacer,
        DateTime now,
        Func<UnitRow, UnitDecision, bool> loadingKeeps,
        HashSet<(long Unit, string Node)> refused,
        UnitSpread? spread = null
    )
    {
        var byUnit = rows.ToDictionary(row => row.Unit);
        List<UnitRestPlacement.Pair> pairs = UnitRestPlacement.Pairs(
            rows.Where(row => !row.Offline && served.Contains(row.Owner.Node))
                .Select(row => UnitRestPlacement.PlacedBody(row, registry.UnitPlaceOf(row.Unit)))
                .OfType<UnitRestPlacement.Body>(),
            HandoverSetting("unit.restJoinMeters", 1)
        );
        HashSet<long> bound = [];
        // A pair on one node that the unit pass has not merged within UnitRestMergeWait (a regroup refused, say) is
        // left to the other rules again, so no unit is held forever.
        HashSet<long> together = [];
        if (UnitLifecycleOn)
            foreach (UnitRestPlacement.Pair pair in pairs.Where(pair => !pair.Split))
            foreach (long unit in new[] { pair.Mover.Unit, pair.Keeper.Unit })
            {
                together.Add(unit);
                if (!_unitRestSince.TryGetValue(unit, out DateTime since))
                    _unitRestSince[unit] = since = now;
                if (now - since < UnitRestMergeWait)
                    bound.Add(unit);
            }
        foreach (long unit in _unitRestSince.Keys.Where(unit => !together.Contains(unit)).ToArray())
            _unitRestSince.Remove(unit);
        bool Pinned(long unit) => PinOf(unit, now, served, retiring) != null;
        // SE-3063: a unit that stays home comes to none of another region, like one pinned at home.
        bool Fixed(UnitRestPlacement.Body body, UnitRestPlacement.Body other) =>
            Pinned(body.Unit) || StaysHere(byUnit[body.Unit]) && !IsHome(other.Node);
        bool Busy(long unit) =>
            byUnit.TryGetValue(unit, out UnitRow? row)
            && (row.Grant != null || row.Unload != 0 || row.Probing);
        // SE-3020: units whose players would not see each other come together the same way, after the resting ones.
        // Not onto a node over its load budget: a busy base whose manned ships all came to the station's node would
        // slow it down, and a slow node is worse for its players than two of them not seeing each other.
        double meet = HandoverSetting("unit.playersMeetMeters", 50);
        if (meet > 0)
        {
            HashSet<long> carriers =
            [
                .. registry.CharacterPlaces().Where(x => x.Carrier != 0).Select(x => x.Carrier),
            ];
            pairs =
            [
                .. pairs,
                .. UnitRestPlacement
                    .MeetPairs(
                        [
                            .. rows.Where(row =>
                                    !row.Offline
                                    && served.Contains(row.Owner.Node)
                                    && carriers.Contains(row.Unit)
                                )
                                .Select(row => (Row: row, Place: registry.UnitPlaceOf(row.Unit)))
                                .Where(x => x.Place is { Fast: false })
                                .Select(x =>
                                    (
                                        new UnitRestPlacement.Body(
                                            x.Row.Unit,
                                            x.Row.Owner.Node,
                                            x.Place!.Box ?? [],
                                            x.Place.GridBoxes ?? [],
                                            x.Place.AtRest,
                                            x.Place.Static
                                        ),
                                        new[] { x.Place.X, x.Place.Y, x.Place.Z, x.Place.Radius },
                                        RegionOfNode(x.Row.Owner.Node)
                                    )
                                ),
                        ],
                        meet,
                        Pinned
                    )
                    .Where(pair => spread?.Overloaded(pair.Keeper.Node) != true),
            ];
        }
        // SE-3026: units on a contact course come together too. A node over its load budget takes them all the same:
        // two ships that pass through each other are worse than a slow node.
        pairs =
        [
            .. pairs,
            .. ContactPairs(
                registry,
                rows,
                served,
                now,
                unit => PinOf(unit, now, served, retiring),
                spread != null,
                node => served.Contains(node) && !retiring.Contains(node) && !held.Contains(node)
            ),
        ];
        foreach (
            UnitRestPlacement.Pair pair in UnitRestPlacement.Moves(
                pairs
                    // SE-3029: no pair brings a unit to the node of one it touches before the takeover is over.
                    .Where(pair => !_unitLate.Contains((pair.Mover.Unit, pair.Keeper.Node)))
                    .Where(pair =>
                        !(Fixed(pair.Mover, pair.Keeper) && Fixed(pair.Keeper, pair.Mover))
                    )
                    .Select(pair =>
                        Fixed(pair.Mover, pair.Keeper)
                            ? pair with
                            {
                                Mover = pair.Keeper,
                                Keeper = pair.Mover,
                            }
                            : pair
                    )
                    // SE-3230: such a pair binds neither unit, so a drain or an idle unload goes ahead.
                    .Where(pair => !refused.Contains((pair.Mover.Unit, pair.Keeper.Node)))
            )
        )
        {
            bound.UnionWith([pair.Mover.Unit, pair.Keeper.Unit]);
            if (
                _unitAsked.TryGetValue(pair.Mover.Unit, out DateTime asked)
                && now - asked
                    < (pair.Course is { AtRest: false } ? UnitContactSpacing : UnitDecisionSpacing)
            )
                continue;
            UnitDecision decision = UnitRestPlacement.Decide(pair, Busy, retiring, held);
            if (
                decision.Move != UnitMove.Grant
                || loadingKeeps(byUnit[pair.Mover.Unit], decision)
                || !pacer.Admit(decision)
            )
                continue;
            try
            {
                long epoch = registry.GrantUnit(pair.Mover.Unit, decision.Node!);
                _unitSentAway.Remove(pair.Mover.Unit);
                string from = RegionOfNode(pair.Mover.Node),
                    to = RegionOfNode(decision.Node!);
                bool regions = pair.Course != null && from != to;
                Console.WriteLine(
                    $"Unit placement: unit {pair.Mover.Unit} granted to {decision.Node} at {epoch}: {decision.Why}"
                        + (
                            pair.Course != null && spread?.Overloaded(decision.Node!) == true
                                ? $"; {decision.Node} is over its load budget and takes it all the same"
                                : ""
                        )
                        + (regions ? $"; a region move, {to}<-{from}" : "")
                );
                if (regions)
                    NoteRegionGrant(registry, pair.Mover.Unit, from, to);
                if (pair.Course != null)
                {
                    if (Pinned(pair.Keeper.Unit))
                        _unitHeldMoves[pair.Mover.Unit] = (pair.Keeper.Node, now, false);
                    // The mover left the partners this rule brought it to before.
                    foreach (
                        (long, long) left in _unitContacts
                            .Where(x => x.Value.Mover == pair.Mover.Unit)
                            .Select(x => x.Key)
                            .ToArray()
                    )
                        _unitContacts.Remove(left);
                    _unitContacts[ContactKey(pair.Mover.Unit, pair.Keeper.Unit)] = (
                        pair.Mover.Unit,
                        now
                    );
                }
                if (registry.UnitPlaceOf(pair.Mover.Unit) is { LoadUs: var load })
                {
                    _spreadLoad[decision.Node!] =
                        _spreadLoad.GetValueOrDefault(decision.Node!) + load;
                    _spreadLoad[pair.Mover.Node] =
                        _spreadLoad.GetValueOrDefault(pair.Mover.Node) - load;
                }
            }
            catch (RegistryConflictException exception)
            {
                Console.WriteLine(
                    $"Unit placement: unit {pair.Mover.Unit} skipped ({exception.Message})"
                );
            }
            _unitAsked[pair.Mover.Unit] = now;
        }
        return bound;
    }

    /// <summary>SE-3026: the last move of each unit to a held unit's node, for <c>unit.contactHeldSeconds</c>, and
    /// whether the unit got there.</summary>
    private readonly Dictionary<long, (string Node, DateTime At, bool Arrived)> _unitHeldMoves = [];

    /// <summary>SE-3026: each loaded unit's place at the last pass and the heading known then.</summary>
    private Dictionary<long, (double[] At, double[]? Heading)> _unitHeadings = [];

    /// <summary>SE-3026: the pairs the contact rule brought together, by (lower id, higher id): the unit it moved and
    /// when the two were last on a contact course. Kept in memory: after a Gateway restart the other rules are free
    /// to move such a unit at once.</summary>
    private readonly Dictionary<(long, long), (long Mover, DateTime OnCourse)> _unitContacts = [];

    /// <summary>SE-3029: the units no rule grants to the given node in this pass: a unit of that node is on a contact
    /// course with it and they touch before a takeover would be over (<see cref="UnitRestPlacement.Approach.Late"/>).
    /// Kept from pass to pass so the log names a pair once.</summary>
    private HashSet<(long Unit, string Node)> _unitLate = [];

    /// <summary>SE-3055: a player this fast takes no slower unit away from its node (<c>unit.passMps</c>; 0: every player
    /// does). It needs the contact course, which brings the player's ship to a unit it comes close to.</summary>
    private double UnitPassMps =>
        HandoverSetting("unit.contactSeconds", 7) > 0 ? HandoverSetting("unit.passMps", 30) : 0;

    /// <summary>SE-3026: a contact course asks again this soon after the last decision on its mover.
    /// <see cref="UnitDecisionSpacing"/> is longer than the whole horizon. A pair at rest has that time.</summary>
    private static readonly TimeSpan UnitContactSpacing = TimeSpan.FromSeconds(2);

    private static (long, long) ContactKey(long a, long b) => a < b ? (a, b) : (b, a);

    /// <summary>
    /// SE-3026: the pairs of loaded units on a contact course (<see cref="UnitContactCourse"/>) whose two nodes differ,
    /// the soonest contact first, for <see cref="PlaceRestPairs"/> to grant the mover to the keeper's node. The units
    /// are not merged. <c>unit.contactSeconds</c> is the horizon (7 s; 0 turns the rule off), <c>unit.contactMeters</c>
    /// the contact range (50 m), <c>unit.contactSteerMps2</c> the sideways acceleration a pilot may turn in with
    /// (10 m/s2). The closing speed is the pair's own and counts up to twice <c>lookahead.maxSpeed</c>, the world's top
    /// speed, where a deployment sets it. A unit moves when its owner reports <c>unit.restSpeedCms</c> or more; a
    /// fast unit (SE-2899) is left out. A pinned or summoned unit never moves for a course. A mover still comes to a
    /// summoned unit and to the lobby unit, but not to one an administrator pinned (<see cref="PinUnit"/>): a test
    /// keeps a target on another node than the ship flying at it that way.
    ///
    /// A ship that a player steers by remote control, or that another player uses from afar while its pilot docks, is
    /// summoned for as long as that lasts, so it could not dock at a unit of another node. When it approaches one
    /// within the contact range, slower than <c>unit.contactWaitMps</c>, that unit comes to it instead
    /// (<c>unit.contactHeld</c>, false turns that off): within a region, not when that unit is held as well or is
    /// beside another held unit on its own node, and not when it would take the node over <c>unit.nodeLoadUs</c>. It
    /// stays until the quiet time after the two parted or the hold ended, and comes to a held ship again no sooner than
    /// <c>unit.contactHeldSeconds</c> (120 s) after the last time.
    ///
    /// A player's ship at <c>unit.passMps</c> or more is the mover of a pair with a slower unit, whatever their sizes
    /// (SE-3055), unless it is pinned or summoned.
    ///
    /// The horizon covers the time from the units crossing its distance to the mover running on the keeper's node.
    /// The owner measures a place once a second, its heartbeat carries it once a second and this pass runs once a
    /// second, so the grant comes up to 3 s after the crossing, 1.5 s on average. From the grant to the unit running
    /// on the new node took 0.8 to 2.3 s in the test flights of SE-3026 and SE-3029;
    /// <c>unit.contactTakeoverSeconds</c> (2.5 s) is what a takeover may take. A pair whose boxes touch sooner than
    /// that, counted from places as old as they may be, and that closes in at <c>unit.contactWaitMps</c> (15 m/s) or
    /// faster is not ordered at all (SE-3029): the takeover would end with the units inside each other. A slower
    /// pair and one whose boxes overlap already are ordered; the node holds a takeover while blocks touch. The first
    /// pass that sees a pair sees it up to 2 s inside the horizon and needs up to 4.5 s to contact, which is why the
    /// horizon is 7 s.
    ///
    /// Three or more flying units linked by such courses come onto one node, whichever pairs they are in
    /// (<see cref="UnitSwarms"/>; <c>unit.contactSwarm</c>, false turns that off).
    ///
    /// No pair goes back and forth. A unit this rule moved stays with that partner while their course lasts, so a
    /// ship between two stations of two nodes moves once. The other rules grant neither unit of such a pair away until
    /// <c>unit.contactQuietSeconds</c> (40 s) after the course ended (<see cref="_unitContacts"/>); a new contact
    /// course still moves it at once.
    ///
    /// Two units on nodes of two regions are a pair as well, with a horizon of their own,
    /// <c>unit.contactRegionSeconds</c> (10 s; 0 leaves such pairs alone), and
    /// <c>unit.contactRegionTakeoverSeconds</c> (3.5 s) for the takeover across the region link. The mover's players
    /// play across that link afterwards, so the unit with more players aboard keeps
    /// (<see cref="UnitContactCourse.KeepsAcross"/>), and the region tier takes the mover home once it has left
    /// (<see cref="RegionMoveWaitsFor"/>).
    ///
    /// Units at rest come together as well, around a ship that a player is aboard or beside
    /// (<see cref="UnitContactCourse.Parked"/>; <c>unit.contactAtRest</c>, false turns that off): such a ship can
    /// be at a connector 12 m away before a takeover ordered at its first movement is over. The players are the
    /// online bodies the nodes report (<see cref="GatewayRegistry.CharacterPlaces"/>), bots included.
    /// </summary>
    private List<UnitRestPlacement.Pair> ContactPairs(
        GatewayRegistry registry,
        UnitRow[] rows,
        HashSet<string> served,
        DateTime now,
        Func<long, string?> pinOf,
        bool loadCounts,
        Func<string, bool> usable
    )
    {
        bool pinned(long unit) => pinOf(unit) != null;
        double seconds = HandoverSetting("unit.contactSeconds", 7);
        if (seconds <= 0)
        {
            _unitHeadings.Clear();
            _unitContacts.Clear();
            _swarmLinks.Clear();
            _unitFlew.Clear();
            _swarmHeld = [];
            _unitLate = [];
            return [];
        }
        double restMps = HandoverSetting("unit.restSpeedCms", 50) / 100;
        double fastMps = HandoverSetting("unit.fastMps", 500);
        double regionSeconds = HandoverSetting("unit.contactRegionSeconds", 10);
        double passMps = UnitPassMps;
        Dictionary<long, int> aboard = regionSeconds > 0 ? PlayersAboard(registry) : [];
        double meters = HandoverSetting("unit.contactMeters", 50);
        CharacterPlace[] bodies = registry.CharacterPlaces();
        HashSet<long> manned = [.. bodies.Select(body => body.Carrier)];
        // A ship that may fly off at any moment: a player of its node is aboard it, or on foot within the contact
        // range of it. A station goes nowhere, whoever stands on it.
        bool Crewed(UnitRow row, UnitPlace place) =>
            !place.Static
            && bodies.Any(body =>
                body.Node == row.Owner.Node
                && (
                    body.Carrier == row.Unit
                    || body.Carrier == 0 && BodyGap(place, body.X, body.Y, body.Z) <= meters
                )
            );
        Dictionary<long, UnitPlace> placed = [];
        var crafts = new List<UnitContactCourse.Craft>();
        var headings = new Dictionary<long, (double[] At, double[]? Heading)>();
        foreach (UnitRow row in rows)
        {
            if (
                row.Offline
                || !served.Contains(row.Owner.Node)
                || registry.UnitPlaceOf(row.Unit) is not { } place
            )
                continue;
            double[] at = [place.X, place.Y, place.Z];
            double[]? heading = UnitContactCourse.Heading(
                _unitHeadings.TryGetValue(row.Unit, out var seen) ? seen : null,
                at
            );
            headings[row.Unit] = (at, heading);
            // The owner measures the speed from positions, so one teleport (a jump drive, a respawn) reads as
            // thousands of m/s for a sample: such a unit is left out like a fast one.
            if (place.Fast || place.Speed >= fastMps)
                continue;
            bool moving = place.Speed >= restMps;
            placed[row.Unit] = place;
            crafts.Add(
                new UnitContactCourse.Craft(
                    ContactBody(row, place),
                    [.. at, place.Radius],
                    !moving ? [0, 0, 0]
                        : heading is [var x, var y, var z]
                            ? [x * place.Speed, y * place.Speed, z * place.Speed]
                        : null,
                    moving,
                    RegionOfNode(row.Owner.Node),
                    // The owner measured the place up to 1 s before the heartbeat that carried it.
                    registry.UnitPlaceAge(row.Unit) + 1,
                    place.Speed,
                    aboard.GetValueOrDefault(row.Unit),
                    UnitContactAtRestOn && !moving && Crewed(row, place),
                    StaysHere(row),
                    manned.Contains(row.Unit),
                    pinned(row.Unit)
                )
            );
        }
        _unitHeadings = headings;
        // The world's top speed, where the deployment sets it (360 with Relative Top Speed at 360 m/s).
        double topSpeed = HandoverSetting("lookahead.maxSpeed", 0);
        List<UnitRestPlacement.Pair> courses = UnitContactCourse.Pairs(
            crafts,
            meters,
            seconds,
            HandoverSetting("unit.contactSteerMps2", 10),
            topSpeed > 0 ? 2 * topSpeed : double.MaxValue,
            HandoverSetting("unit.contactTakeoverSeconds", 2.5),
            HandoverSetting("unit.contactWaitMps", 15),
            regionSeconds,
            HandoverSetting("unit.contactRegionTakeoverSeconds", 3.5),
            UnitContactAtRestOn,
            // Between two regions units at rest come together only where the region tier would leave the mover:
            // at a keeper that a player who stays is at, or that stays home itself.
            (keeper, mover) =>
                keeper.StaysHome
                || StayingPlayers(keeper.Body.Node, mover.Body.Unit, mover.Region, bodies)
                    .Any(body =>
                        BodyGap(placed[keeper.Body.Unit], body.X, body.Y, body.Z) <= meters
                    ),
            passMps
        );
        // SE-3029: a takeover that ends while the two units are inside each other tears both apart. A fast pair
        // whose boxes touch sooner than a takeover may take is not ordered, by this rule or another one, until the
        // units have passed or stopped; passing through each other as ghosts harms neither.
        HashSet<(long Unit, string Node)> late = [];
        // A pair whose grant is in flight comes inside the takeover's time on every flight: it is not late, it is
        // on its way, and the log must not say that it was refused.
        HashSet<(long Unit, string Node)> granted =
        [
            .. rows.Where(row => row.Grant != null)
                .Select(row => (row.Unit, row.Grant!.Target.Node)),
        ];
        foreach (
            UnitRestPlacement.Pair pair in courses.Where(pair =>
                pair.Split
                && pair.Course is { Late: true }
                && !granted.Contains((pair.Mover.Unit, pair.Keeper.Node))
                && !granted.Contains((pair.Keeper.Unit, pair.Mover.Node))
            )
        )
        {
            late.Add((pair.Mover.Unit, pair.Keeper.Node));
            late.Add((pair.Keeper.Unit, pair.Mover.Node));
            if (
                !_unitLate.Contains((pair.Mover.Unit, pair.Keeper.Node))
                && pair.Course is var (closing, _, contact, takeover, _, _)
            )
                Console.WriteLine(
                    $"Unit placement: unit {pair.Mover.Unit} not granted to {pair.Keeper.Node}: on a contact course "
                        + $"with unit {pair.Keeper.Unit} (gap {pair.Gap:F0} m, closing {closing:F0} m/s), contact in "
                        + $"{contact:F1} s is sooner than a takeover within {takeover:F1} s; "
                        + "they stay on two nodes until they have passed or stopped"
                );
        }
        _unitLate = late;
        foreach (UnitRestPlacement.Pair pair in courses)
        {
            (long, long) key = ContactKey(pair.Mover.Unit, pair.Keeper.Unit);
            if (_unitContacts.TryGetValue(key, out var together))
                _unitContacts[key] = (together.Mover, now);
        }
        bool heldDocks = UnitContactHeldOn;
        double budget = HandoverSetting("unit.nodeLoadUs", 600000);
        double dockMps = HandoverSetting("unit.contactWaitMps", 15);
        // A unit held on its node by a summons, not by an administrator's or the lobby's pin.
        bool Summoned(UnitRestPlacement.Body body) =>
            pinOf(body.Unit) == body.Node
            && !_unitPins.ContainsKey(body.Unit)
            && LobbyPinOf(body.Unit) == null;
        // The mover may not leave its node: the keeper comes to it, when the mover approaches it as slowly as a ship
        // that docks. A keeper that is held, or beside another held unit on its own node, stays.
        bool KeeperComes(UnitRestPlacement.Pair pair) =>
            heldDocks
            && pair.Course is { AtRest: false, Closing: > 0 } course
            && course.Closing < dockMps
            && pair.Gap <= meters
            && Summoned(pair.Mover)
            && !_unitHeldMoves.GetValueOrDefault(pair.Keeper.Unit).Arrived
            && !pinned(pair.Keeper.Unit)
            && RegionOfNode(pair.Mover.Node) == RegionOfNode(pair.Keeper.Node)
            && !(
                loadCounts
                && _spreadLoad.GetValueOrDefault(pair.Mover.Node)
                    + (registry.UnitPlaceOf(pair.Keeper.Unit)?.LoadUs ?? 0)
                    > budget
            )
            && !courses.Any(other =>
                !other.Split
                && (
                    other.Mover.Unit == pair.Keeper.Unit && pinned(other.Keeper.Unit)
                    || other.Keeper.Unit == pair.Keeper.Unit && pinned(other.Mover.Unit)
                )
            );
        // One such move per unit in unit.contactHeldSeconds: two held ships taking turns, or one that comes and goes
        // while a player elsewhere takes the unit back, would move a base every few seconds. A grant that never got
        // the unit there does not count.
        TimeSpan apart = TimeSpan.FromSeconds(HandoverSetting("unit.contactHeldSeconds", 120));
        foreach ((long unit, (string node, DateTime at, bool arrived)) in _unitHeldMoves.ToArray())
            if (now - at >= apart)
                _unitHeldMoves.Remove(unit);
            else if (!arrived && registry.UnitOwner(unit)?.Owner.Node == node)
                _unitHeldMoves[unit] = (node, at, true);
        // A unit that came to a held one stays while the two are in contact range, also when the held one stops: the
        // other rules would take it back to its nearest player and the next movement would fetch it again.
        if (heldDocks)
            foreach (((long a, long b) key, (long mover, _)) in _unitContacts.ToArray())
                if (
                    pinned(mover == key.a ? key.b : key.a)
                    && placed.TryGetValue(key.a, out UnitPlace? one)
                    && placed.TryGetValue(key.b, out UnitPlace? two)
                    && BodyGap(one, two.X, two.Y, two.Z) - two.Radius <= meters
                )
                    _unitContacts[key] = (mover, now);
        TimeSpan quiet = TimeSpan.FromSeconds(HandoverSetting("unit.contactQuietSeconds", 40));
        Dictionary<long, UnitSwarms.Swarm> swarmOf = FindSwarms(
            registry,
            crafts,
            courses,
            pinned,
            usable,
            loadCounts,
            now
        );
        foreach (
            (long, long) over in _unitContacts
                .Where(x => now - x.Value.OnCourse > quiet && !_swarmHeld.Contains(x.Value.Mover))
                .Select(x => x.Key)
                .ToArray()
        )
            _unitContacts.Remove(over);
        Dictionary<long, long> staysWith = [];
        foreach (((long a, long b), (long mover, DateTime onCourse)) in _unitContacts)
            if (onCourse == now)
                staysWith[mover] = mover == a ? b : a;
        // SE-3476: a pair of two units of one swarm, or of one and a parked ship that comes to it, goes by the swarm. A
        // pair with a unit that keeps its node against the swarm goes by the rule above.
        UnitSwarms.Swarm? SwarmOf(UnitRestPlacement.Pair pair)
        {
            UnitSwarms.Swarm? a = swarmOf.GetValueOrDefault(pair.Mover.Unit),
                b = swarmOf.GetValueOrDefault(pair.Keeper.Unit);
            return pair.Course is not { AtRest: false } || a != null && b != null && a != b ? null
                : a == b ? a
                : _unitPins.ContainsKey(pair.Mover.Unit)
                || _unitPins.ContainsKey(pair.Keeper.Unit)
                || KeepsNode(pair) != null
                    ? null
                : a ?? b;
        }
        long? KeepsNode(UnitRestPlacement.Pair pair) =>
            swarmOf.GetValueOrDefault(pair.Mover.Unit)?.Keepers.Contains(pair.Keeper.Unit) == true
                ? pair.Keeper.Unit
            : swarmOf.GetValueOrDefault(pair.Keeper.Unit)?.Keepers.Contains(pair.Mover.Unit) == true
                ? pair.Mover.Unit
            : null;
        HashSet<long> docks =
        [
            .. courses
                .Where(pair => pair.Course is { AtRest: false } && KeepsNode(pair) != null)
                .Select(pair =>
                    KeepsNode(pair) == pair.Keeper.Unit ? pair.Mover.Unit : pair.Keeper.Unit
                ),
        ];
        HashSet<long> lateUnits = [.. late.Select(x => x.Unit)];
        Dictionary<UnitSwarms.Swarm, UnitRestPlacement.Body> settled = crafts
            .Select(x => x.Body)
            .Where(body =>
                swarmOf.TryGetValue(body.Unit, out UnitSwarms.Swarm? swarm)
                && swarm.Node == body.Node
                && registry.UnitOwner(body.Unit) is { Grant: null, Unload: 0, Probing: false }
            )
            .GroupBy(body => swarmOf[body.Unit])
            .ToDictionary(x => x.Key, x => x.First());
        return
        [
            // Those with a station first: a unit that others of its swarm come to could not go there in this pass.
            .. courses
                .Where(pair => pair.Split && SwarmOf(pair) == null)
                // The swarm decided which unit keeps its node, also against a bigger one of its units.
                .Select(pair =>
                    KeepsNode(pair) == pair.Mover.Unit
                        ? pair with
                        {
                            Mover = pair.Keeper,
                            Keeper = pair.Mover,
                        }
                        : pair
                )
                .Select(pair =>
                    KeeperComes(pair)
                        ? pair with
                        {
                            Mover = pair.Keeper,
                            Keeper = pair.Mover,
                        }
                        : pair
                )
                .Where(pair =>
                    !pinned(pair.Mover.Unit)
                    && !_unitPins.ContainsKey(pair.Keeper.Unit)
                    && !(
                        staysWith.TryGetValue(pair.Mover.Unit, out long partner)
                        && partner != pair.Keeper.Unit
                        // A unit that came to its swarm still comes to a station it flies to.
                        && !(
                            swarmOf.ContainsKey(pair.Mover.Unit)
                            && swarmOf.ContainsKey(partner)
                            && KeepsNode(pair) == pair.Keeper.Unit
                        )
                    )
                ),
            .. courses
                .Where(pair => pair.Split)
                .Select(pair => (Pair: pair, Swarm: SwarmOf(pair)))
                .Where(x => x.Swarm != null)
                .SelectMany(x =>
                    SwarmMoves(
                        x.Pair,
                        x.Swarm!,
                        settled.TryGetValue(x.Swarm!, out var onNode) ? onNode : null,
                        docks,
                        lateUnits
                    )
                ),
        ];
    }

    /// <summary>SE-3026: whether units at rest around a crewed ship come together
    /// (<see cref="UnitContactCourse.Parked"/>). On unless <c>unit.contactAtRest</c> is false.</summary>
    private bool UnitContactAtRestOn =>
        _registry != null
        && (
            !_registry.HandoverConfig().Values.TryGetValue("unit.contactAtRest", out string? value)
            || !bool.TryParse(value, out bool on)
            || on
        );

    /// <summary>SE-3026: whether a unit comes to a ship that a summons holds on its node and that approaches it to
    /// dock. On unless <c>unit.contactHeld</c> is false.</summary>
    private bool UnitContactHeldOn =>
        _registry != null
        && (
            !_registry.HandoverConfig().Values.TryGetValue("unit.contactHeld", out string? value)
            || !bool.TryParse(value, out bool on)
            || on
        );

    /// <summary>SE-3026: whether the region tier leaves pinned and summoned units alone. On unless
    /// <c>unit.keepMoved</c> is false, which turns off the Registry's part as well (CharacterPlaces).</summary>
    private bool UnitKeepMovedOn =>
        _registry != null
        && (
            !_registry.HandoverConfig().Values.TryGetValue("unit.keepMoved", out string? value)
            || !bool.TryParse(value, out bool on)
            || on
        );

    /// <summary>SE-3026: whether the region tier counts the players on foot beside a carrier and leaves a body alone
    /// beside a unit where it is. On unless <c>unit.regionOnFoot</c> is false.</summary>
    private bool UnitRegionOnFootOn =>
        _registry != null
        && (
            !_registry.HandoverConfig().Values.TryGetValue("unit.regionOnFoot", out string? value)
            || !bool.TryParse(value, out bool on)
            || on
        );

    /// <summary>How far a body at the point is from a unit: from its nearest grid box where the owner reports
    /// them, else from its sphere. 0 inside.</summary>
    internal static double BodyGap(UnitPlace place, double x, double y, double z)
    {
        double[] point = [x, y, z, x, y, z];
        return place.GridBoxes is { Length: > 0 } boxes
            ? boxes.Min(box => UnitRestPlacement.BoxGap(point, box))
            : Math.Max(
                0,
                Math.Sqrt(
                    (place.X - x) * (place.X - x)
                        + (place.Y - y) * (place.Y - y)
                        + (place.Z - z) * (place.Z - z)
                ) - place.Radius
            );
    }

    /// <summary>A unit as the contact rule ranks it. A moving unit reports no grid boxes: its union box decides the
    /// keeper.</summary>
    private static UnitRestPlacement.Body ContactBody(UnitRow row, UnitPlace place) =>
        new(
            row.Unit,
            row.Owner.Node,
            place.Box ?? [],
            place.GridBoxes ?? (place.Box is { Length: 6 } box ? [box] : []),
            place.AtRest,
            place.Static
        );

    /// <summary>How many connected players are aboard each unit, for the keeper of a pair of two regions. Bots
    /// weigh nothing, as in the region tier.</summary>
    private Dictionary<long, int> PlayersAboard(GatewayRegistry registry) =>
        registry
            .CharacterUnits()
            .Where(x =>
                x.Value is { Carrier: not 0, Character: not 0, Dead: false }
                && _clients.ContainsKey(x.Key)
                && !IgnoredForRegion(x.Key, _costModel)
            )
            .GroupBy(x => x.Value.Carrier)
            .ToDictionary(group => group.Key, group => group.Count());

    /// <summary>SE-2940: placement's players: the characters on serving nodes, without the fast ones (SE-2899).
    /// <paramref name="held"/>: whether a pin or a summons keeps a ship on its node.</summary>
    internal static List<PlayerPlace> PlayersOf(
        IEnumerable<CharacterPlace> places,
        ISet<string> served,
        double fastMps,
        Func<long, bool>? held = null
    ) =>
        places
            .Where(x => served.Contains(x.Node) && !x.Fast && x.Speed < fastMps)
            .Select(x => new PlayerPlace(
                x.Node,
                x.X,
                x.Y,
                x.Z,
                x.Speed,
                x.Fast,
                x.Carrier != 0,
                x.Carrier != 0 && held?.Invoke(x.Carrier) == true
            ))
            .ToList();

    internal enum UnitMove
    {
        None,
        Load,
        Grant,
        Withdraw,
        Idle,
        Unload,

        /// <summary>SE-2969: the pending idle unload is withdrawn, the unit stays loaded.</summary>
        Keep,
    }

    internal readonly record struct UnitDecision(
        UnitMove Move,
        string? Node = null,
        string Why = "",
        bool Spread = false
    );

    /// <summary>The decision for one unit, made through the Registry, as a line for the log; null for none.</summary>
    private string? PlaceUnit(
        GatewayRegistry registry,
        UnitRow row,
        List<PlayerPlace> players,
        HashSet<string> served,
        double wake,
        TimeSpan idle,
        DateTime now,
        HashSet<string> retiring,
        Func<UnitDecision, bool> admit,
        UnitSpread? spread,
        Func<string, string?> drainTo,
        Func<UnitRow, string, string> load,
        IReadOnlyDictionary<long, string> aboard,
        bool sessionAboard = false,
        bool loadingWaits = false,
        bool drainRefused = false,
        KeepOrder? keep = null
    )
    {
        TimeSpan? idleFor = _unitIdleSince.TryGetValue(row.Unit, out DateTime since)
            ? now - since
            : null;
        NoteBlocked(row.Unit, registry.UnitPlaceOf(row.Unit));
        // Once the owner retires, the unit has to leave it: that unload is no longer withdrawn.
        bool idleUnload =
            _unitIdleUnloads.TryGetValue(row.Unit, out long asked)
            && asked == row.Unload
            && !retiring.Contains(row.Owner.Node);
        if (!idleUnload)
            _unitIdleUnloads.Remove(row.Unit);
        string? pinned = PinOf(row.Unit, now, served, retiring);
        // SE-3063: a player of another region counts as one of the node the unit stays on.
        if (row.StayHome)
            players = [.. players.Select(x => x with { Node = HomeFor(row, x.Node) })];
        UnitDecision decision = pinned is { } pin
            ? DecidePinned(
                row,
                pin,
                registry.UnitGrantAge(row.Unit),
                served,
                idleUnload,
                retiring.Contains(row.Owner.Node),
                PinReason(row.Unit, pin)
            )
            : DecideUnit(
                row,
                registry.UnitPlaceOf(row.Unit),
                registry.UnitGrantAge(row.Unit),
                players,
                served,
                wake,
                idleFor,
                idle,
                retiring.Contains(row.Owner.Node),
                spread,
                retiring.Contains(row.Owner.Node) ? drainTo(row.Owner.Node) : null,
                idleUnload,
                drainRefused,
                spread == null
                    ? null
                    : (player, gap, seconds) =>
                        StaysAway(
                            row,
                            registry.UnitPlaceOf(row.Unit),
                            players,
                            player,
                            gap,
                            seconds,
                            now
                        ),
                UnitPassMps,
                HandoverSetting("unit.contactSeconds", 7)
            );
        if (pinned == null)
            decision = GoHome(row, registry.UnitPlaceOf(row.Unit), decision);
        // The spread, a group move and the plan for kept units move a unit for load.
        bool forLoad =
            decision.Spread || pinned != null && GroupMoveOf(row.Unit, pinned) is not null;
        // SE-3262: it stays loaded for its owner.
        if (pinned == null && keep is { } order)
        {
            bool idling = decision.Move is UnitMove.Idle or UnitMove.Unload;
            decision = DecideKept(
                row,
                decision,
                order,
                idleUnload,
                retiring.Contains(row.Owner.Node)
            );
            forLoad |= idling && decision.Move == UnitMove.Grant;
            if (idling && decision.Move == UnitMove.None)
            {
                // How long nobody has been near still counts: no longer kept, it unloads without a new wait.
                _unitIdleSince.TryAdd(row.Unit, now);
                if (!sessionAboard)
                    return null;
            }
        }
        // SE-2943: a unit a player comes back to (HeldCarriers, unit.joinHoldSeconds) loads on the node the player goes
        // to, and stays there: no unload for idleness, no grant away. A drain still moves it, a pin still wins.
        if (pinned == null && aboard.TryGetValue(row.Unit, out string? goingTo))
        {
            if (row.Offline)
                decision = new UnitDecision(
                    UnitMove.Load,
                    goingTo,
                    "a living body of a returning player is aboard"
                );
            // SE-2970: the unit was asked to unload before the player came back. The body would unload with it and
            // the join would wait for the park and a load.
            else if (idleUnload)
                decision = new UnitDecision(
                    UnitMove.Keep,
                    null,
                    "a living body of a returning player is aboard"
                );
            else if (
                !retiring.Contains(row.Owner.Node)
                && decision.Move is UnitMove.Unload or UnitMove.Idle or UnitMove.Grant
            )
                decision = default;
        }
        if (pinned == null && sessionAboard)
            decision = DecideSessionAboard(
                row,
                decision,
                retiring.Contains(row.Owner.Node),
                retiring.Contains(row.Owner.Node) ? drainTo(row.Owner.Node) : null,
                idleUnload,
                loadingWaits
            );
        // SE-2943: a retiring node is never a load or grant target. Its players move to its drain's receiver, so the unit
        // goes there instead; without a receiver it stays where it is (the pacer refused such a move and the unit
        // waited, offline or on its node, while its player was drained away).
        if (
            decision.Move is UnitMove.Load or UnitMove.Grant
            && decision.Node is { } to
            && retiring.Contains(to)
        )
            decision =
                drainTo(to) is { } receiver
                && (decision.Move == UnitMove.Load || receiver != row.Owner.Node)
                    ? decision with
                    {
                        Node = receiver,
                        Why = $"{decision.Why}; {to} retires, to its drain's receiver",
                    }
                    : default;
        // SE-3063: the returning player's node and a drain's receiver may be abroad.
        if (
            pinned == null
            && decision.Move is UnitMove.Load or UnitMove.Grant
            && decision.Node is { } wanted
            && HomeFor(row, wanted) is var home
            && home != wanted
        )
            decision =
                decision.Move == UnitMove.Load || home != row.Owner.Node
                    ? decision with
                    {
                        Node = home,
                        Why = $"{decision.Why}; it stays in the home region",
                    }
                    : default;
        // SE-2913: a unit is spread away only once it has stayed beyond its player's near range for unit.spreadSeconds.
        // The near range follows the player's speed, so a unit a flying player passes at a steady distance went back and
        // forth with every change of speed.
        if (decision.Spread)
        {
            if (!_unitFarSince.TryGetValue(row.Unit, out DateTime far))
                _unitFarSince[row.Unit] = far = now;
            if (now - far < TimeSpan.FromSeconds(HandoverSetting("unit.spreadSeconds", 60)))
                return null;
            if (LoadMoveWaits(row.Unit, now))
            {
                NoteLoadMoveWait(row, decision.Node, now);
                return null;
            }
        }
        else
            _unitFarSince.Remove(row.Unit);
        if (!admit(decision))
            return null;
        if (decision.Move == UnitMove.Idle)
        {
            if (idleFor == null)
                _unitIdleSince[row.Unit] = now;
            return null;
        }
        _unitIdleSince.Remove(row.Unit);
        switch (decision.Move)
        {
            case UnitMove.Load:
                string with = load(row, decision.Node!);
                return $"loaded on {decision.Node}: {decision.Why}{with}";
            case UnitMove.Grant:
                long epoch = registry.GrantUnit(row.Unit, decision.Node!);
                if (forLoad)
                    _unitSentAway[row.Unit] = (row.Owner.Node, decision.Node!, false);
                else
                    _unitSentAway.Remove(row.Unit);
                if (
                    row.StayHome
                    && RegionOfNode(row.Owner.Node) is var from
                    && RegionOfNode(decision.Node!) is var region
                    && from != region
                )
                    NoteRegionGrant(registry, row.Unit, from, region);
                return $"granted to {decision.Node} at {epoch}: {decision.Why}";
            case UnitMove.Withdraw:
                registry.WithdrawUnit(row.Unit);
                _unitSentAway.Remove(row.Unit);
                if (retiring.Contains(row.Owner.Node))
                    _unitDrainFailed.Add(row.Unit);
                return "grant withdrawn: " + decision.Why;
            case UnitMove.Unload:
                long unload = registry.UnloadUnit(row.Unit);
                // DecideUnit unloads a unit of a retiring node whoever is near; every other unload is for idleness.
                if (!retiring.Contains(row.Owner.Node))
                    _unitIdleUnloads[row.Unit] = unload;
                return $"unloaded (unload {unload}): {decision.Why}";
            case UnitMove.Keep:
                return registry.KeepUnit(row.Unit, row.Unload)
                    ? $"kept loaded (unload {row.Unload} withdrawn): {decision.Why}"
                    : null;
            default:
                return null;
        }
    }

    /// <summary>
    /// SE-3019: placement's rule for a unit with the living body of a connected player aboard (a session admitted,
    /// loading or world-ready), applied to <paramref name="decision"/>, the answer of <see cref="DecideUnit"/> and of
    /// the hold for a returning player. The players' places do not show such a player until its client controls the
    /// body, so a retiring node's ship was unloaded in the second its pilot became world-ready, and an unload ordered
    /// before the join ran to its end under the pilot. The unit is in use:
    ///
    /// - it is never unloaded and never counted as idle, and its pending idle unload is withdrawn;
    /// - on a retiring node it is granted to the drain's receiver, which drops a pending unload; while the client
    ///   still loads and the drain's patience lasts (<paramref name="loadingWaits"/>, SE-3010), or with no receiver,
    ///   it stays and the pending unload is withdrawn instead.
    ///
    /// A grant, a withdrawal or a keep already decided stands, and so does an administrator's unload of a unit on a
    /// node that stays.
    /// </summary>
    internal static UnitDecision DecideSessionAboard(
        UnitRow row,
        UnitDecision decision,
        bool ownerRetiring,
        string? drainTo,
        bool idleUnload,
        bool loadingWaits
    )
    {
        if (
            row.Offline
            || row.Grant != null
            || decision.Move is not (UnitMove.None or UnitMove.Idle or UnitMove.Unload)
        )
            return decision;
        UnitDecision keep =
            row.Unload != 0 && (idleUnload || ownerRetiring)
                ? new UnitDecision(UnitMove.Keep, null, "a connected player is aboard")
                : default;
        // SE-3010 holds and logs the unload or the idle time of a unit whose client loads; only a pending unload has
        // to go here, as the owner would park the unit under that client.
        if (loadingWaits)
            return keep.Move == UnitMove.Keep ? keep : decision;
        return ownerRetiring && drainTo != null && drainTo != row.Owner.Node
            ? new UnitDecision(
                UnitMove.Grant,
                drainTo,
                $"its node {row.Owner.Node} retires, a connected player is aboard; to the drain's receiver"
            )
            : keep;
    }

    /// <summary>
    /// Placement's rule for one unit, without side effects. <paramref name="idleFor"/> is how long the unit has had no
    /// player near (null: it had one at the last pass); the caller keeps that time from the <see cref="UnitMove.Idle"/>
    /// answers. <paramref name="idleUnload"/>: the row's pending unload is one placement asked for idleness.
    /// <paramref name="drainRefused"/>: <paramref name="drainTo"/> can't take the unit over now, so without a player near
    /// it unloads. <paramref name="staysAway"/>: whether the unit stays where it is although this player, so many meters and
    /// seconds away, is the nearest (<see cref="StaysAway"/>). <paramref name="passMps"/>: a player this fast takes no
    /// slower unit away from its node (SE-3055); 0: none is too fast. <paramref name="passReach"/>: one on foot, or in a
    /// ship that is held on its node, does when it may be at the unit within so many seconds.
    /// </summary>
    internal static UnitDecision DecideUnit(
        UnitRow row,
        UnitPlace? place,
        TimeSpan? grantAge,
        IReadOnlyList<PlayerPlace> players,
        ISet<string> served,
        double wake,
        TimeSpan? idleFor,
        TimeSpan idle,
        bool ownerRetiring = false,
        UnitSpread? spread = null,
        string? drainTo = null,
        bool idleUnload = false,
        bool drainRefused = false,
        Func<PlayerPlace, double, double, bool>? staysAway = null,
        double passMps = 0,
        double passReach = 0
    )
    {
        if (row.Offline)
        {
            if (row.Sphere is not [var x, var y, var z, var r])
                return default;
            (PlayerPlace? near, double gap, _) = Soonest(players, x, y, z, r, _ => true, wake);
            return near is { } player
                ? new UnitDecision(UnitMove.Load, player.Node, $"a player {gap:F0} m away")
                : default;
        }
        if (!served.Contains(row.Owner.Node))
            return default;
        if (row.Grant is { } grant)
            return grantAge > UnitGrantPatience
                ? new UnitDecision(
                    UnitMove.Withdraw,
                    grant.Target.Node,
                    $"not flipped to {grant.Target.Node} after {grantAge.Value.TotalSeconds:F0} s"
                )
                : default;
        if (place is not { } at)
            return default;
        // SE-2969: a player is back within wakeMeters while the owner still prepares the park (it profiles the unit
        // for offline.observeSeconds first): the unit would load again as soon as it went offline, so it stays
        // loaded. The unload was asked beyond 1.5 x wakeMeters, which keeps a player at the edge from flapping it.
        // SE-2981: the unload of a retiring owner's unit is not withdrawn here, but a player within wakeMeters still
        // gets the unit by a grant, which drops the unload (the rules below). The player would wait for the park, the
        // offer and a load. SE-3019: DecideSessionAboard withdraws it for a connected player aboard who can't move yet.
        if (row.Unload != 0 && !ownerRetiring)
            return
                idleUnload
                && Soonest(players, at.X, at.Y, at.Z, at.Radius, _ => true, wake)
                    is ({ }, var backGap, _)
                ? new UnitDecision(UnitMove.Keep, null, $"a player is back, {backGap:F0} m away")
                : default;
        (PlayerPlace? nearest, double nearestGap) = Nearest(
            players,
            at.X,
            at.Y,
            at.Z,
            at.Radius,
            _ => true
        );
        // SE-2913: of the players within wakeMeters, the unit goes to the one that may reach it first.
        (PlayerPlace? soonest, double soonGap, double soonSeconds) = Soonest(
            players,
            at.X,
            at.Y,
            at.Z,
            at.Radius,
            _ => true,
            wake
        );
        if (soonest != null)
            (nearest, nearestGap) = (soonest, soonGap);
        // SE-2913: a retiring node's unit leaves it: to the node of a player within wakeMeters, else to the receiver. A
        // unit at the edge of a player's range used to stay, and the node closed with it after the drain's patience.
        // A unit near a player of the retiring node itself waits for that player to move first.
        if (ownerRetiring)
        {
            // SE-3231: a unit nobody is near goes to the drain's receiver, which unloads it later. An unload here
            // profiles the unit first, for up to 240 s (offline.observeSeconds), and the drain waited for it.
            UnitDecision Leave(string why) =>
                drainTo != null && drainTo != row.Owner.Node && !drainRefused
                    ? new UnitDecision(UnitMove.Grant, drainTo, $"{why}; to the drain's receiver")
                : row.Unload != 0 ? default
                : new UnitDecision(UnitMove.Unload, null, why);
            if (nearest is not { } near || nearestGap >= 1.5 * wake)
                return Leave($"its node {row.Owner.Node} retires, no player is near");
            // SE-2943: a player of the retiring node itself moves to the drain's receiver (the hot spare of a rotation):
            // a body aboard goes with the unit, a body alone is sent there (DrainBodiesAlone). Waiting for that player
            // to leave first held the unit, and a pilot aboard it, until the drain's patience ran out.
            // SE-3019: also with an unload pending, which the grant drops, as for a player of another node (SE-2981).
            // The unload used to run to its end in front of that player, and the unit loaded again on the receiver.
            if (near.Node == row.Owner.Node)
                return drainTo != null && drainTo != row.Owner.Node
                    ? new UnitDecision(
                        UnitMove.Grant,
                        drainTo,
                        $"its node {row.Owner.Node} retires, its player there is {nearestGap:F0} m away; to the drain's receiver"
                    )
                    : default;
            string heir =
                spread is { } across && nearestGap >= across.NearOf(near)
                    ? across.Target(near.Node, at.LoadUs) ?? near.Node
                    : near.Node;
            return nearestGap < wake
                ? new UnitDecision(
                    UnitMove.Grant,
                    heir,
                    $"its node {row.Owner.Node} retires, its player is {nearestGap:F0} m away"
                )
                : Leave($"its node {row.Owner.Node} retires, no player within {wake:F0} m");
        }
        // Plugin blockers prevent idle unload, spread and region moves. Player contact still takes priority.
        if (nearest is not { } closest || nearestGap >= 1.5 * wake)
            return at.BlockedBy != null ? default
                : idleFor >= idle
                    ? new UnitDecision(
                        UnitMove.Unload,
                        null,
                        $"no player within {1.5 * wake:F0} m for {idle.TotalSeconds:F0} s"
                    )
                : new UnitDecision(UnitMove.Idle);
        // SE-2913: only a unit the player may reach soon has to be on the player's node; a ghost there is enough for the
        // rest. Beyond the player's near range (unit.nearMeters, or its speed times unit.nearSeconds) a unit goes to the
        // node on the player's host with the fewest units, and stays on any node of that host. It still loads on the
        // player's node first: the flip away leaves that node the unit's ghost, which a direct load elsewhere would not.
        if (spread is { } s)
        {
            double near = s.NearOf(closest);
            if (nearestGap >= near + Math.Max(200, 0.1 * near))
            {
                if (s.Keeps(row.Owner.Node, closest.Node))
                    return default;
                // SE-2917: the player's node sends a unit away only while it is over its load budget, and only where
                // the load it saves pays for the move.
                if (!s.Overloaded(row.Owner.Node) || at.BlockedBy != null)
                    return default;
                return s.Target(row.Owner.Node, at.LoadUs) is { } target
                    ? new UnitDecision(
                        UnitMove.Grant,
                        target,
                        $"its player is {nearestGap:F0} m away, beyond its near range of {near:F0} m, and "
                            + $"{row.Owner.Node} is over its load budget; the unit costs {at.LoadUs:F0} us/s",
                        true
                    )
                    : default;
            }
            if (nearestGap >= near)
                return default;
        }
        // SE-3055: a player who flies past would take a whole base along and lose it again seconds later. Only a player
        // who is slow enough to stay takes a unit that is slower than that; a ghost is enough for the others. A ship that
        // comes close goes to the unit's node by the contact course. Nothing moves a body alone or a held ship there
        // in time, so the unit still comes to those.
        if (at.Speed < passMps)
        {
            (soonest, nearestGap, soonSeconds) = Soonest(
                players,
                at.X,
                at.Y,
                at.Z,
                at.Radius,
                p =>
                    p.Speed < passMps
                    || (!p.Aboard || p.Held)
                        && Nearest([p], at.X, at.Y, at.Z, at.Radius, _ => true).Gap
                            <= p.Speed * passReach,
                wake
            );
            if (
                soonest is not { } stays
                || spread is { } reach && nearestGap >= reach.NearOf(stays)
            )
                return default;
            closest = stays;
        }
        if (closest.Node == row.Owner.Node || nearestGap >= wake)
            return default;
        (_, double ownGap, double ownSeconds) = Soonest(
            players,
            at.X,
            at.Y,
            at.Z,
            at.Radius,
            p => p.Node == row.Owner.Node,
            double.MaxValue
        );
        // Hysteresis: a player of the owner's node that may reach the unit about as soon keeps it where it is.
        if (ownSeconds < soonSeconds + Math.Max(UnitContactHysteresisSeconds, 0.1 * soonSeconds))
            return default;
        if (staysAway?.Invoke(closest, nearestGap, soonSeconds) == true)
            return default;
        return new UnitDecision(
            UnitMove.Grant,
            closest.Node,
            $"its player is {nearestGap:F0} m and {soonSeconds:F0} s away, {row.Owner.Node}'s "
                + (ownGap == double.MaxValue ? "none" : $"{ownGap:F0} m and {ownSeconds:F0} s")
        );
    }

    /// <summary>SE-2913: a pinned unit loads on or moves to its pin node and stays there, whoever is near.
    /// SE-2970: one whose idle unload is pending (<paramref name="idleUnload"/>) is kept loaded first, on the pin's
    /// node too: a summons is a player's respawn or remote use, which would wait for the park and a load. The grant
    /// to another pin node follows on a later pass.</summary>
    internal static UnitDecision DecidePinned(
        UnitRow row,
        string pin,
        TimeSpan? grantAge,
        ISet<string> served,
        bool idleUnload = false,
        bool ownerRetiring = false,
        string why = "pinned"
    )
    {
        if (!served.Contains(pin))
            return default;
        if (row.Offline)
            return new UnitDecision(UnitMove.Load, pin, why);
        if (!served.Contains(row.Owner.Node))
            return default;
        // SE-2981: a retiring owner's unload stays, but the unit pinned or summoned to another node is granted there,
        // which drops the unload.
        if (row.Unload != 0 && !(ownerRetiring && row.Owner.Node != pin))
            return idleUnload
                ? new UnitDecision(UnitMove.Keep, null, $"pinned or summoned to {pin}")
                : default;
        if (row.Owner.Node == pin)
            return default;
        if (row.Grant is { } grant)
            return grant.Target.Node != pin && grantAge > UnitGrantPatience
                ? new UnitDecision(UnitMove.Withdraw, grant.Target.Node, "pinned elsewhere")
                : default;
        return new UnitDecision(UnitMove.Grant, pin, why);
    }

    /// <summary>SE-2911: units a respawn asked for, held on the respawning player's node until the time given.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<
        long,
        (string Node, DateTime Until)
    > _unitSummons = new();

    /// <summary>
    /// SE-2911: a player respawns at a medical room of <paramref name="unit"/> on <paramref name="node"/>. Placement
    /// loads the unit there, or moves it there, and holds it like a pin for <c>unit.summonSeconds</c> (90 s): the
    /// player has no body yet, so no player pulls the unit while the node waits to respawn it. Once the player is
    /// aboard, placement keeps the unit with the player anyway. A manual pin wins over a summons.
    /// </summary>
    /// <paramref name="reason"/> is the node's, for the log: "remote use" or "remote pull" from OfflineUnitService, none
    /// (a respawn) from UnitRespawns.
    /// SE-2943: a retiring node or one that is not Active is never a summons target: the call answers null and
    /// placement leaves the unit to its other rules (a retiring node's unit goes to the drain's receiver with the
    /// players aboard it).
    /// SE-2967: nor is a hot spare, which the unit pass leaves out (<see cref="PinOf"/> counts a summons to one as
    /// none). Taken, it replaced a serving node's summons of the same unit, and that node's respawn waited too.
    internal DateTime? SummonUnit(long unit, string node, string? reason = null)
    {
        if (
            _registry is { } registry
            && (
                registry.IsRetiring(node)
                || !registry
                    .Nodes()
                    .Any(row => row.Node == node && row.State == NodeState.Active && !row.Spare)
            )
        )
        {
            Console.WriteLine(
                $"Unit placement: unit {unit} stays where placement puts it, the summons to {node} for "
                    + $"{SummonReason(reason)} refused: that node retires, is not active or is a hot spare"
            );
            return null;
        }
        DateTime until = DateTime.UtcNow.AddSeconds(HandoverSetting("unit.summonSeconds", 90));
        _unitSummons[unit] = (node, until);
        Console.WriteLine(
            $"Unit placement: unit {unit} summoned to {node} for {SummonReason(reason)}"
        );
        // A remote use or pull names itself and brings one unit. A respawn and its spawn point preview name nothing:
        // they put a new body beside the unit.
        if (string.IsNullOrWhiteSpace(reason))
            SummonRespawnNeighbors(unit, node, until);
        return until;
    }

    /// <summary>SE-3020: a respawn's summons takes at most this many neighbors along, the nearest.</summary>
    internal const int RespawnNeighborMax = 16;

    /// <summary>
    /// SE-3020: a respawn's summons of <paramref name="unit"/> also summons the loaded units of other nodes within
    /// <c>unit.respawnNeighborMeters</c> (50 m, 0: none) of it, to the same node and until the same time. A body
    /// alone beside the summoned unit hops after it only when no unit of its own node is within
    /// <c>character.hopMeters</c> (<see cref="GatewayRegistry.CharacterHopsDue"/>); a neighbor left behind kept such
    /// a body on the old node, a few meters from the respawned player and invisible to it. The gap is between the
    /// units' places, the bounding spheres the hop rule measures against.
    /// A neighbor with players aboard comes too and its players ride it, as in any other move of a unit: a player
    /// standing on the neighbor is as invisible to the respawned one as a body alone. Placement holds the grant while
    /// a client aboard still loads the world (<see cref="LoadingKeeps"/>).
    /// Left where they are: a fast unit (a ship in flight), one with a grant, an unload or a probe under way, a
    /// pinned one and one summoned to another node. Only direct neighbors of the summoned unit come, never theirs,
    /// and at most <see cref="RespawnNeighborMax"/>.
    /// </summary>
    private void SummonRespawnNeighbors(long unit, string node, DateTime until)
    {
        double meters = HandoverSetting("unit.respawnNeighborMeters", 50);
        if (meters <= 0 || _registry is not { } registry)
            return;
        UnitRow[] rows = registry.Units();
        double[]? at = registry.UnitPlaceOf(unit) is { } place
            ? [place.X, place.Y, place.Z, place.Radius]
            : rows.FirstOrDefault(row => row.Unit == unit)?.Sphere;
        if (at == null)
            return;
        DateTime now = DateTime.UtcNow;
        (long[] taken, int dropped) = RespawnNeighbors(
            at,
            rows.Where(row =>
                    row.Unit != unit
                    && row is { Offline: false, Grant: null, Unload: 0, Probing: false }
                    && row.Owner.Node != node
                    && !_unitPins.ContainsKey(row.Unit)
                    && LobbyPinOf(row.Unit) == null
                    && HomeFor(row, node) == node
                    && !(
                        _unitSummons.TryGetValue(row.Unit, out var other)
                        && other.Node != node
                        && other.Until > now
                    )
                )
                .Select(row => (row.Unit, Place: registry.UnitPlaceOf(row.Unit)))
                .Where(x => x.Place is { Fast: false })
                .Select(x => (x.Unit, x.Place!)),
            meters,
            RespawnNeighborMax
        );
        foreach (long neighbor in taken)
            _unitSummons[neighbor] = (node, until);
        if (taken.Length > 0)
            Console.WriteLine(
                $"Unit placement: unit {unit}'s respawn summons takes its neighbors within {meters:F0} m to {node}: "
                    + string.Join(",", taken)
                    + (
                        dropped > 0
                            ? $"; {dropped} more stay, over the cap of {RespawnNeighborMax}"
                            : ""
                    )
            );
    }

    /// <summary>SE-3020: the units of <paramref name="loaded"/> whose sphere is within <paramref name="meters"/> of the
    /// sphere <paramref name="at"/> ([x, y, z, r]), the nearest first, at most <paramref name="max"/>; <c>Dropped</c>
    /// counts the rest.</summary>
    internal static (long[] Taken, int Dropped) RespawnNeighbors(
        double[] at,
        IEnumerable<(long Unit, UnitPlace Place)> loaded,
        double meters,
        int max
    )
    {
        long[] near =
        [
            .. loaded
                .Select(x =>
                    (
                        x.Unit,
                        Gap: Math.Sqrt(
                            (x.Place.X - at[0]) * (x.Place.X - at[0])
                                + (x.Place.Y - at[1]) * (x.Place.Y - at[1])
                                + (x.Place.Z - at[2]) * (x.Place.Z - at[2])
                        )
                            - at[3]
                            - x.Place.Radius
                    )
                )
                .Where(x => x.Gap <= meters)
                .OrderBy(x => x.Gap)
                .ThenBy(x => x.Unit)
                .Select(x => x.Unit),
        ];
        return ([.. near.Take(max)], Math.Max(0, near.Length - max));
    }

    /// <summary>A node's summons reason as the log shows it: a respawn without one, else its first line, at most 40
    /// characters of letters, digits, spaces and dashes.</summary>
    internal static string SummonReason(string? reason)
    {
        string text = new string(
            (reason ?? "")
                .Split('\n')[0]
                .Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-')
                .Take(40)
                .ToArray()
        ).Trim();
        return text.Length == 0 ? "a respawn" : text;
    }

    /// <summary>The node <paramref name="unit"/> is pinned or summoned to, null for none; drops an expired summons.
    /// SE-2943: a summons to a retiring node, or one that serves no unit pass, counts as none. A node's remote use
    /// renewed the summons to the retiring node every 30 s, so placement kept a station there with a player aboard
    /// instead of granting it to the drain's receiver, and the node closed with the player's body after 5 min.</summary>
    private string? PinOf(long unit, DateTime now, ISet<string> served, ISet<string> retiring)
    {
        if (_unitPins.TryGetValue(unit, out string? pin))
            return pin;
        // lobbyUnit=v1: lobby mode keeps the lobby unit online on a serving node (AdminLobby.cs).
        if (LobbyPinOf(unit) is { } lobby)
            return lobby;
        if (!_unitSummons.TryGetValue(unit, out (string Node, DateTime Until) summons))
            return null;
        if (summons.Until > now)
            return
                served.Contains(summons.Node)
                && !retiring.Contains(summons.Node)
                // SE-3063: a summons from before the unit was known to stay home.
                && (
                    IsHome(summons.Node)
                    || HomeFor(_registry?.UnitOwner(unit), summons.Node) == summons.Node
                )
                ? summons.Node
                : null;
        _unitSummons.TryRemove(unit, out _);
        return null;
    }

    /// <summary>SE-2913: pin <paramref name="unit"/> to <paramref name="node"/>; null or empty unpins it.</summary>
    internal void PinUnit(long unit, string? node)
    {
        if (string.IsNullOrEmpty(node))
            _unitPins.TryRemove(unit, out _);
        else
            _unitPins[unit] = node;
    }

    /// <summary>SE-2913: how far the unit is from the nearest player, for placement's order (nearest first).</summary>
    private static double PlayerGap(
        GatewayRegistry registry,
        UnitRow row,
        List<PlayerPlace> players
    )
    {
        double[]? at = registry.UnitPlaceOf(row.Unit) is { } place
            ? [place.X, place.Y, place.Z, place.Radius]
            : row.Sphere;
        return at is [var x, var y, var z, var r] && players.Count != 0
            ? Nearest(players, x, y, z, r, _ => true).Gap
            : double.MaxValue;
    }

    /// <summary>SE-2913: the unit whose grids are nearest to a point (its place if loaded, its parked sphere if not).</summary>
    private static long NearestUnit(GatewayRegistry registry, double x, double y, double z)
    {
        long best = 0;
        double bestGap = double.MaxValue;
        foreach (UnitRow row in registry.Units())
        {
            double[]? at = registry.UnitPlaceOf(row.Unit) is { } place
                ? [place.X, place.Y, place.Z, place.Radius]
                : row.Sphere;
            if (at is not [var ux, var uy, var uz, var r])
                continue;
            double gap =
                Math.Sqrt((ux - x) * (ux - x) + (uy - y) * (uy - y) + (uz - z) * (uz - z)) - r;
            if (gap < bestGap)
                (best, bestGap) = (row.Unit, gap);
        }
        return best != 0 ? best : throw new ArgumentException("no unit with a known place");
    }

    internal IReadOnlyDictionary<long, string> UnitPins => _unitPins;

    /// <summary>SE-2913: the slowest closing speed time to contact counts with, in m/s (a player on foot or jetpack).</summary>
    internal const double UnitMinClosingSpeed = 10;

    /// <summary>SE-2913: a unit stays with its owner's player unless another may reach it this much sooner, or 10%.</summary>
    internal const double UnitContactHysteresisSeconds = 20;

    /// <summary>
    /// SE-2913: of the players <paramref name="which"/> selects within <paramref name="maxGap"/> of the unit, the one with
    /// the shortest time to contact: the gap over the player's speed (its character's reported speed, at least
    /// <see cref="UnitMinClosingSpeed"/>). The reports carry no headings, so this is the time if the player heads
    /// straight for the unit; a tie (both inside the unit's reach) goes to the nearer.
    /// </summary>
    private static (PlayerPlace? Player, double Gap, double Seconds) Soonest(
        IReadOnlyList<PlayerPlace> players,
        double x,
        double y,
        double z,
        double radius,
        Func<PlayerPlace, bool> which,
        double maxGap
    )
    {
        (PlayerPlace? Player, double Gap, double Seconds) best = (
            null,
            double.MaxValue,
            double.MaxValue
        );
        foreach (PlayerPlace player in players.Where(which))
        {
            double gap = Nearest([player], x, y, z, radius, _ => true).Gap;
            if (gap >= maxGap)
                continue;
            double seconds = Math.Max(0, gap) / Math.Max(UnitMinClosingSpeed, player.Speed);
            if (seconds < best.Seconds || (seconds == best.Seconds && gap < best.Gap))
                best = (player, gap, seconds);
        }
        return best;
    }

    private static (PlayerPlace? Player, double Gap) Nearest(
        IReadOnlyList<PlayerPlace> players,
        double x,
        double y,
        double z,
        double radius,
        Func<PlayerPlace, bool> which
    )
    {
        PlayerPlace? best = null;
        double bestGap = double.MaxValue;
        foreach (PlayerPlace player in players.Where(which))
        {
            double dx = player.X - x,
                dy = player.Y - y,
                dz = player.Z - z;
            double gap = Math.Sqrt(dx * dx + dy * dy + dz * dz) - radius;
            if (gap < bestGap)
            {
                bestGap = gap;
                best = player;
            }
        }
        return (best, bestGap);
    }
}

/// <summary>
/// SE-2913: placement's pace. A grant or a load to a retiring node is refused; each node takes at most
/// <c>cap</c> grants in flight (<c>pending</c> counts those of earlier passes) and <c>cap</c> loads per pass.
/// </summary>
internal sealed class UnitMovePacer(int cap, ISet<string> retiring, Dictionary<string, int> pending)
{
    private readonly Dictionary<string, int> _loads = [];

    internal bool Admit(DirectGateway.UnitDecision decision)
    {
        if (decision.Move is not (DirectGateway.UnitMove.Grant or DirectGateway.UnitMove.Load))
            return true;
        string target = decision.Node!;
        if (retiring.Contains(target))
            return false;
        Dictionary<string, int> counts =
            decision.Move == DirectGateway.UnitMove.Grant ? pending : _loads;
        int count = counts.GetValueOrDefault(target);
        if (count >= cap)
            return false;
        counts[target] = count + 1;
        return true;
    }

    /// <summary>SE-2943: a load that comes with another one (a rest neighbor) counts against the cap, past it if need
    /// be.</summary>
    internal void Count(string target) => _loads[target] = _loads.GetValueOrDefault(target) + 1;
}

/// <summary>
/// SE-2913, SE-2917: placement sends units a player cannot reach soon away from an overloaded node.
/// <c>Target(from, load)</c> is the node a unit of that load goes to from <c>from</c>: one with room for it, where the
/// load saves pays for the move, the cheapest move first (same host, then another host of the region), then the least
/// loaded; null for none. <c>Keeps(owner, player)</c>: a unit on <c>owner</c> stays there while the player of node
/// <c>player</c> is beyond the near range. <c>Overloaded(node)</c>: the node's load is over <c>unit.nodeLoadUs</c>.
/// </summary>
internal sealed record UnitSpread(
    Func<string, double, string?> Target,
    Func<string, string, bool> Keeps,
    Func<string, bool> Overloaded,
    double NearMeters,
    double NearSeconds,
    // SE-3293: the same for a group of so many units, among the nodes the last argument allows.
    Func<string, double, int, Func<string, bool>, string?>? GroupTarget = null
)
{
    internal double NearOf(DirectGateway.PlayerPlace player) =>
        Math.Max(NearMeters, player.Speed * NearSeconds);
}
