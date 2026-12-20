namespace ClusterRegistry;

/// <summary>
/// SE-2881: placement v1 of units (Docs/GhostGrids.md, "Placement"). The Gateway's automatic loop runs it on the same
/// partition reports as the offline wake pass, when <c>unit.placement</c> is on. A unit follows the players:
///
/// - an offline unit loads on the node of the nearest player within <c>unit.wakeMeters</c>;
/// - a simulated unit is granted to the node of the nearest player when its owner has no player as near (the owners
///   flip what is granted, unless a player sits in the unit: SE-2861);
/// - a simulated unit with no player within 1.5 x <c>unit.wakeMeters</c> for <c>unit.idleSeconds</c>, and nobody
///   seated in it, is unloaded;
/// - SE-2899: a fast player (its partition fast, or riding a fast unit) counts for none of these until it slows down.
///
/// Every decision is one the GhostFlip model lets placement make at any time (RegLoad, RegGrant, RegWithdraw,
/// RegUnload); the Registry's guards keep each one safe whatever this pass decides.
/// </summary>
internal sealed partial class DirectGateway
{
    /// <summary>A player's place: the partition with a client and the node that owns it.</summary>
    internal readonly record struct PlayerPlace(string Node, PartitionInfo Partition);

    private readonly Dictionary<long, DateTime> _unitAsked = [];
    private readonly Dictionary<long, DateTime> _unitIdleSince = [];

    /// <summary>SE-2913: since when placement has wanted each unit spread away from its player's node.</summary>
    private readonly Dictionary<long, DateTime> _unitFarSince = [];

    /// <summary>
    /// SE-2913 test pins: unit to node. Placement keeps a pinned unit on its node (loads or grants it there) and never
    /// unloads it, so a test can put a target on another node than the player's. Admin only, kept in memory.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, string> _unitPins =
        new();

    /// <summary>A grant not flipped after this is withdrawn: its owner may hold it for a seated player for good.</summary>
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

    /// <summary>SE-2917: each node's sim load this pass, us/s: its partitions' measured load (units included), plus
    /// and minus the units placement moved in the pass.</summary>
    private readonly Dictionary<string, double> _spreadLoad = [];

    private UnitSpread Spread(
        GatewayRegistry registry,
        (ServedNode Node, PartitionReport Report)[] reports,
        HashSet<string> served,
        HashSet<string> retiring
    )
    {
        var hosts = registry
            .Nodes()
            .Where(node => node.Role == NodeRole.Regular && !node.Spare)
            .ToDictionary(node => node.Node, node => node.Host ?? "");
        _spreadLoad.Clear();
        foreach ((ServedNode node, PartitionReport report) in reports)
            // SE-2939: plus the node's units, whose grids are in no partition.
            _spreadLoad[node.Node] =
                report.Partitions.Sum(partition => (double)partition.SimLoadUs)
                + report.UnitsLoadUs;
        string[] candidates =
        [
            .. hosts.Keys.Where(node =>
                served.Contains(node) && !retiring.Contains(node) && _spreadLoad.ContainsKey(node)
            ),
        ];
        double budget = OfflineConfig("unit.nodeLoadUs", 600000);
        double moveCost = OfflineConfig("unit.moveCostUs", 150000);
        double horizon = OfflineConfig("unit.moveHorizonSeconds", 120);
        double otherHost = OfflineConfig("unit.moveCostOtherHost", 4);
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
            OfflineConfig("unit.nearMeters", 500),
            OfflineConfig("unit.nearSeconds", 10)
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

    // A boolean key ("true"/"false", ClusterConfig's defaults); OfflineConfig reads numbers only.
    private bool UnitPlacementOn =>
        _registry != null
        && _registry.HandoverConfig().Values.TryGetValue("unit.placement", out string? value)
        && bool.TryParse(value, out bool on)
        && on;

    private void PlaceUnits(
        (ServedNode Node, PartitionReport Report)[] reports,
        HashSet<ulong> routed
    )
    {
        GatewayRegistry? registry = _registry;
        if (registry == null || reports.Length == 0 || !UnitPlacementOn)
            return;
        double wake = OfflineConfig("unit.wakeMeters", 3000);
        TimeSpan idle = TimeSpan.FromSeconds(OfflineConfig("unit.idleSeconds", 120));
        DateTime now = DateTime.UtcNow;
        var players = new List<PlayerPlace>();
        foreach ((ServedNode node, PartitionReport report) in reports)
        {
            HashSet<ulong> owned = registry
                .PartitionsOwnedBy(node.Node, node.Epoch)
                .Select(x => x.Partition)
                .ToHashSet();
            foreach (PartitionInfo partition in report.Partitions)
                if (
                    owned.Contains(partition.Id)
                    && (partition.Clients.Length != 0 || routed.Contains(partition.Id))
                )
                    players.Add(new PlayerPlace(node.Node, partition));
        }
        // SE-2899: a player passing by fast (a trade lane) wakes no unit and pulls none to its node until it slows down.
        // SE-2913: fast for placement is unit.fastMps (500 m/s), not the partitions' fast.enterMps: a ship flying at
        // 360 m/s past a station still pulls the units it may hit.
        double fastMps = OfflineConfig("unit.fastMps", 500);
        UnitPlace[] rides = registry
            .Units()
            .Select(row => registry.UnitPlaceOf(row.Unit))
            .OfType<UnitPlace>()
            .Where(place => place.Aboard && place.Speed >= fastMps)
            .ToArray();
        players.RemoveAll(player => FastPlayer(player, rides, fastMps));
        var served = reports.Select(x => x.Node.Node).ToHashSet();
        // SE-2913: grants and loads are paced. A rotation once moved a player's partition and placement granted all 214
        // units around it to the new node in one pass: their 214 shadow streams and flips starved both nodes' thread
        // pools, the old node missed its lease and held its simulation, and the player saw the world freeze. Now each
        // node has at most unit.maxPendingMoves grants in flight and takes as many loads per pass, the units nearest
        // to a player first. No unit goes to a retiring node; an idle unit of one unloads at once.
        int cap = Math.Max(1, (int)OfflineConfig("unit.maxPendingMoves", 8));
        var retiring = registry.RetiringNodes().ToHashSet();
        UnitRow[] rows = registry.Units();
        var pending = rows.Where(row => row.Grant != null)
            .GroupBy(row => row.Grant!.Target.Node)
            .ToDictionary(group => group.Key, group => group.Count());
        var pacer = new UnitMovePacer(cap, retiring, pending);
        UnitSpread? spread = UnitSpreadOn ? Spread(registry, reports, served, retiring) : null;
        foreach (UnitRow row in rows.OrderBy(row => PlayerGap(registry, row, players)))
        {
            if (
                _unitAsked.TryGetValue(row.Unit, out DateTime asked)
                && now - asked < UnitDecisionSpacing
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
                        spread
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
                .Where(id => registry.UnitOwner(id) == null)
                .ToArray()
        )
        {
            _unitIdleSince.Remove(gone);
            _unitFarSince.Remove(gone);
        }
    }

    internal enum UnitMove
    {
        None,
        Load,
        Grant,
        Withdraw,
        Idle,
        Unload,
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
        UnitSpread? spread
    )
    {
        TimeSpan? idleFor = _unitIdleSince.TryGetValue(row.Unit, out DateTime since)
            ? now - since
            : null;
        UnitDecision decision = PinOf(row.Unit, now) is { } pin
            ? DecidePinned(row, pin, registry.UnitGrantAge(row.Unit), served)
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
                spread
            );
        // SE-2913: a unit is spread away only once it has stayed beyond its player's near range for unit.spreadSeconds.
        // The near range follows the player's speed, so a unit a flying player passes at a steady distance went back and
        // forth with every change of speed.
        if (decision.Spread)
        {
            if (!_unitFarSince.TryGetValue(row.Unit, out DateTime far))
                _unitFarSince[row.Unit] = far = now;
            if (now - far < TimeSpan.FromSeconds(OfflineConfig("unit.spreadSeconds", 60)))
                return null;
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
                registry.LoadUnit(row.Unit, decision.Node!);
                return $"loaded on {decision.Node}: {decision.Why}";
            case UnitMove.Grant:
                long epoch = registry.GrantUnit(row.Unit, decision.Node!);
                return $"granted to {decision.Node} at {epoch}: {decision.Why}";
            case UnitMove.Withdraw:
                registry.WithdrawUnit(row.Unit);
                return "grant withdrawn: " + decision.Why;
            case UnitMove.Unload:
                long unload = registry.UnloadUnit(row.Unit);
                return $"unloaded (unload {unload}): {decision.Why}";
            default:
                return null;
        }
    }

    /// <summary>
    /// Placement's rule for one unit, without side effects. <paramref name="idleFor"/> is how long the unit has had no
    /// player near (null: it had one at the last pass); the caller keeps that time from the <see cref="UnitMove.Idle"/>
    /// answers.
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
        UnitSpread? spread = null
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
        if (row.Unload != 0 || place is not { } at)
            return default;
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
        // SE-2913: a retiring node's unit leaves it: to the node of a player within wakeMeters, else to the Registry. A
        // unit at the edge of a player's range used to stay, and the node closed with it after the drain's patience.
        // A unit near a player of the retiring node itself waits for that player's partition to move first.
        if (ownerRetiring && !at.Aboard)
        {
            if (nearest is not { } near || nearestGap >= 1.5 * wake)
                return new UnitDecision(
                    UnitMove.Unload,
                    null,
                    $"its node {row.Owner.Node} retires"
                );
            if (near.Node == row.Owner.Node)
                return default;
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
                : new UnitDecision(
                    UnitMove.Unload,
                    null,
                    $"its node {row.Owner.Node} retires, no player within {wake:F0} m"
                );
        }
        if (nearest is not { } closest || nearestGap >= 1.5 * wake)
        {
            if (at.Aboard)
                return default;
            return idleFor >= idle
                ? new UnitDecision(
                    UnitMove.Unload,
                    null,
                    $"no player within {1.5 * wake:F0} m for {idle.TotalSeconds:F0} s"
                )
                : new UnitDecision(UnitMove.Idle);
        }
        // SE-2913: only a unit the player may reach soon has to be on the player's node; a ghost there is enough for the
        // rest. Beyond the player's near range (unit.nearMeters, or its speed times unit.nearSeconds) a unit goes to the
        // node on the player's host with the fewest units, and stays on any node of that host. It still loads on the
        // player's node first: the flip away leaves that node the unit's ghost, which a direct load elsewhere would not.
        if (spread is { } s && !at.Aboard)
        {
            double near = s.NearOf(closest);
            if (nearestGap >= near + Math.Max(200, 0.1 * near))
            {
                if (s.Keeps(row.Owner.Node, closest.Node))
                    return default;
                // SE-2917: the player's node sends a unit away only while it is over its load budget, and only where
                // the load it saves pays for the move.
                if (!s.Overloaded(row.Owner.Node))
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
        if (closest.Node == row.Owner.Node || at.Aboard || nearestGap >= wake)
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
        return new UnitDecision(
            UnitMove.Grant,
            closest.Node,
            $"its player is {nearestGap:F0} m and {soonSeconds:F0} s away, {row.Owner.Node}'s "
                + (ownGap == double.MaxValue ? "none" : $"{ownGap:F0} m and {ownSeconds:F0} s")
        );
    }

    /// <summary>SE-2913: a pinned unit loads on or moves to its pin node and stays there, whoever is near.</summary>
    internal static UnitDecision DecidePinned(
        UnitRow row,
        string pin,
        TimeSpan? grantAge,
        ISet<string> served
    )
    {
        if (!served.Contains(pin))
            return default;
        if (row.Offline)
            return new UnitDecision(UnitMove.Load, pin, "pinned");
        if (!served.Contains(row.Owner.Node) || row.Owner.Node == pin || row.Unload != 0)
            return default;
        if (row.Grant is { } grant)
            return grant.Target.Node != pin && grantAge > UnitGrantPatience
                ? new UnitDecision(UnitMove.Withdraw, grant.Target.Node, "pinned elsewhere")
                : default;
        return new UnitDecision(UnitMove.Grant, pin, "pinned");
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
    internal DateTime SummonUnit(long unit, string node)
    {
        DateTime until = DateTime.UtcNow.AddSeconds(OfflineConfig("unit.summonSeconds", 90));
        _unitSummons[unit] = (node, until);
        Console.WriteLine($"Unit placement: unit {unit} summoned to {node} for a respawn");
        return until;
    }

    /// <summary>The node <paramref name="unit"/> is pinned or summoned to, null for none; drops an expired summons.</summary>
    private string? PinOf(long unit, DateTime now)
    {
        if (_unitPins.TryGetValue(unit, out string? pin))
            return pin;
        // lobbyUnit=v1: lobby mode keeps the lobby unit online on a serving node (AdminLobby.cs).
        if (LobbyPinOf(unit) is { } lobby)
            return lobby;
        if (!_unitSummons.TryGetValue(unit, out (string Node, DateTime Until) summons))
            return null;
        if (summons.Until > now)
            return summons.Node;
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

    /// <summary>SE-2899: the player's partition moves at <paramref name="fastMps"/> or more, or the player rides a fast
    /// unit (a member of its partition is inside the sphere of one of <paramref name="rides"/>).</summary>
    internal static bool FastPlayer(
        PlayerPlace player,
        IReadOnlyList<UnitPlace> rides,
        double fastMps
    )
    {
        if (Math.Max(player.Partition.MaxMemberSpeed, player.Partition.FastSpeed) >= fastMps)
            return true;
        if (rides.Count == 0)
            return false;
        IEnumerable<double[]> spheres = player.Partition.MemberSpheres is { Length: > 0 } members
            ? members
            :
            [
                [
                    player.Partition.Sphere.X,
                    player.Partition.Sphere.Y,
                    player.Partition.Sphere.Z,
                    0,
                ],
            ];
        return spheres.Any(s =>
            rides.Any(ride =>
            {
                double dx = s[0] - ride.X,
                    dy = s[1] - ride.Y,
                    dz = s[2] - ride.Z;
                return Math.Sqrt(dx * dx + dy * dy + dz * dz) <= ride.Radius;
            })
        );
    }

    /// <summary>The nearest player and its gap to a sphere: centers apart minus both radii, by member when the
    /// partition reports its members.</summary>
    /// <summary>SE-2913: the slowest closing speed time to contact counts with, in m/s (a player on foot or jetpack).</summary>
    internal const double UnitMinClosingSpeed = 10;

    /// <summary>SE-2913: a unit stays with its owner's player unless another may reach it this much sooner, or 10%.</summary>
    internal const double UnitContactHysteresisSeconds = 20;

    /// <summary>
    /// SE-2913: of the players <paramref name="which"/> selects within <paramref name="maxGap"/> of the unit, the one with
    /// the shortest time to contact: the gap over the player's speed (the partition's fastest member, at least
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
            double seconds =
                Math.Max(0, gap) / Math.Max(UnitMinClosingSpeed, player.Partition.MaxMemberSpeed);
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
            IEnumerable<double[]> spheres = player.Partition.MemberSpheres
                is { Length: > 0 } members
                ? members
                :
                [
                    [
                        player.Partition.Sphere.X,
                        player.Partition.Sphere.Y,
                        player.Partition.Sphere.Z,
                        player.Partition.Sphere.Radius,
                    ],
                ];
            foreach (double[] s in spheres)
            {
                double dx = s[0] - x,
                    dy = s[1] - y,
                    dz = s[2] - z;
                double gap = Math.Sqrt(dx * dx + dy * dy + dz * dz) - s[3] - radius;
                if (gap < bestGap)
                {
                    bestGap = gap;
                    best = player;
                }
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
    double NearSeconds
)
{
    internal double NearOf(DirectGateway.PlayerPlace player) =>
        Math.Max(NearMeters, player.Partition.MaxMemberSpeed * NearSeconds);
}
