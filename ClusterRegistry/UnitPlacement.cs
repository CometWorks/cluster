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
        UnitPlace[] rides = registry
            .Units()
            .Select(row => registry.UnitPlaceOf(row.Unit))
            .OfType<UnitPlace>()
            .Where(place => place.Aboard && place.Fast)
            .ToArray();
        players.RemoveAll(player => FastPlayer(player, rides));
        var served = reports.Select(x => x.Node.Node).ToHashSet();
        foreach (UnitRow row in registry.Units())
        {
            if (
                _unitAsked.TryGetValue(row.Unit, out DateTime asked)
                && now - asked < UnitDecisionSpacing
            )
                continue;
            try
            {
                if (PlaceUnit(registry, row, players, served, wake, idle, now) is { } decision)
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
            long gone in _unitIdleSince.Keys.Where(id => registry.UnitOwner(id) == null).ToArray()
        )
            _unitIdleSince.Remove(gone);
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
        string Why = ""
    );

    /// <summary>The decision for one unit, made through the Registry, as a line for the log; null for none.</summary>
    private string? PlaceUnit(
        GatewayRegistry registry,
        UnitRow row,
        List<PlayerPlace> players,
        HashSet<string> served,
        double wake,
        TimeSpan idle,
        DateTime now
    )
    {
        TimeSpan? idleFor = _unitIdleSince.TryGetValue(row.Unit, out DateTime since)
            ? now - since
            : null;
        UnitDecision decision = _unitPins.TryGetValue(row.Unit, out string? pin)
            ? DecidePinned(row, pin, registry.UnitGrantAge(row.Unit), served)
            : DecideUnit(
                row,
                registry.UnitPlaceOf(row.Unit),
                registry.UnitGrantAge(row.Unit),
                players,
                served,
                wake,
                idleFor,
                idle
            );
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
        TimeSpan idle
    )
    {
        if (row.Offline)
        {
            if (row.Sphere is not [var x, var y, var z, var r])
                return default;
            (PlayerPlace? near, double gap) = Nearest(players, x, y, z, r, _ => true);
            return near is { } player && gap < wake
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
        if (closest.Node == row.Owner.Node || at.Aboard || nearestGap >= wake)
            return default;
        (_, double ownGap) = Nearest(
            players,
            at.X,
            at.Y,
            at.Z,
            at.Radius,
            p => p.Node == row.Owner.Node
        );
        // Hysteresis: a player of the owner's node about as near keeps the unit where it is.
        if (ownGap < nearestGap + Math.Max(200, 0.1 * wake))
            return default;
        return new UnitDecision(
            UnitMove.Grant,
            closest.Node,
            $"its player is {nearestGap:F0} m away, {row.Owner.Node}'s "
                + (ownGap == double.MaxValue ? "none" : ownGap.ToString("F0") + " m")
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

    /// <summary>SE-2913: pin <paramref name="unit"/> to <paramref name="node"/>; null or empty unpins it.</summary>
    internal void PinUnit(long unit, string? node)
    {
        if (string.IsNullOrEmpty(node))
            _unitPins.TryRemove(unit, out _);
        else
            _unitPins[unit] = node;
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

    /// <summary>SE-2899: the player's partition is fast, or the player rides a fast unit (a member of its partition
    /// is inside the sphere of a fast unit with a player aboard).</summary>
    internal static bool FastPlayer(PlayerPlace player, IReadOnlyList<UnitPlace> rides)
    {
        if (player.Partition.Fast)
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
