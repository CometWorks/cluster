namespace ClusterRegistry;

/// <summary>A drone its online owner picked, in the owner's order. <paramref name="Node"/> is where it is loaded, null
/// while it is offline. <paramref name="Fixed"/>: a player is near or something else holds it where it is, so the plan
/// neither moves nor pauses it.</summary>
internal sealed record KeepUnit(long Unit, string? Node, double LoadUs, string Region, bool Fixed);

/// <summary>A serving node that takes units. <paramref name="Limit"/>: how many kept drones of one player it takes.</summary>
internal sealed record KeepNode(string Name, string Region, double LoadUs, double Sim, int Limit);

internal sealed record KeepSettings(
    int Low,
    int High,
    double BudgetUs,
    double StartSim = 0.95,
    double StopSim = 0.9,
    double SustainSeconds = 60,
    double StepSeconds = 30
);

/// <summary>What the plan wants of a drone: loaded, on <paramref name="Node"/> when it is offline or has to move there;
/// null leaves it where it is.</summary>
internal readonly record struct KeepOrder(string? Node, string Why);

/// <summary>
/// SE-3262: which picked drones stay loaded with no player near, and where. The first <c>Low</c> picks of a player always
/// do. The next ones, up to <c>High</c>, do while there is room: one starts on a node that stays at 85% of its load
/// budget with it and has kept up its simulation speed for a while; a node over its budget, or too slow, for as long moves
/// or pauses one of them every <c>StepSeconds</c>. A drone in neither list follows placement's normal rules, which unload
/// it. <c>Low</c> wins over a full node and over a node's limit, except a limit of 0.
///
/// No clock and no Registry in here: the caller passes the time, the drones and the nodes of each pass. Only the paused
/// drones and the nodes' timers are kept, in memory. After a Gateway restart a loaded drone counts as running and a node
/// without room pauses it again.
/// </summary>
internal sealed class UnitKeeper
{
    private readonly Dictionary<string, DateTime> _slowSince = [];
    private readonly Dictionary<string, DateTime> _steadySince = [];
    private readonly Dictionary<string, DateTime> _stepped = [];
    private readonly HashSet<long> _paused = [];
    private readonly HashSet<long> _warned = [];

    /// <summary>The picks beyond a player's <c>High</c>, and those that wait for room, as of the last plan.</summary>
    internal HashSet<long> Waiting { get; } = [];

    internal Dictionary<long, KeepOrder> Plan(
        DateTime now,
        IReadOnlyDictionary<long, KeepUnit[]> picks,
        IReadOnlyCollection<KeepNode> nodes,
        KeepSettings settings,
        Action<string> log
    )
    {
        int high = Math.Max(settings.Low, settings.High);
        var load = nodes.ToDictionary(node => node.Name, node => node.LoadUs);
        var byName = nodes.ToDictionary(node => node.Name);
        Dictionary<long, KeepOrder> orders = [];
        Waiting.Clear();

        // Each drone once, with its best rank: one unit may hold the picks of two players docked to each other.
        List<Pick> all = [];
        Dictionary<long, Pick> seen = [];
        foreach ((long owner, KeepUnit[] units) in picks)
        {
            int rank = 0;
            foreach (KeepUnit unit in units.Take(high))
            {
                var pick = new Pick(owner, unit, rank++);
                if (!seen.TryGetValue(unit.Unit, out Pick? known) || pick.Rank < known.Rank)
                    seen[unit.Unit] = pick;
            }
        }
        all.AddRange(seen.Values.OrderBy(pick => pick.Rank).ThenBy(pick => pick.Unit.Unit));
        _paused.IntersectWith(seen.Keys);
        _warned.IntersectWith(seen.Keys);

        Dictionary<(long Owner, string Node), int> counts = [];
        int Count(long owner, string node) => counts.GetValueOrDefault((owner, node));
        void Place(Pick pick, string node, int by)
        {
            counts[(pick.Owner, node)] = Count(pick.Owner, node) + by;
        }
        void Move(Pick pick, string to, string why)
        {
            if (pick.Unit.Node is { } from && load.ContainsKey(from))
            {
                load[from] -= pick.Unit.LoadUs;
                Place(pick, from, -1);
            }
            load[to] += pick.Unit.LoadUs;
            Place(pick, to, 1);
            _paused.Remove(pick.Unit.Unit);
            orders[pick.Unit.Unit] = new KeepOrder(to, why);
        }

        foreach (KeepNode node in nodes)
        {
            Since(_steadySince, node.Name, node.Sim >= settings.StartSim, now);
            // Those already paused leave soon: their load counts as gone, or a node would pause them all.
            double leaving = all.Where(pick =>
                    pick.Unit.Node == node.Name
                    && _paused.Contains(pick.Unit.Unit)
                    && !pick.Unit.Fixed
                )
                .Sum(pick => pick.Unit.LoadUs);
            Since(
                _slowSince,
                node.Name,
                node.LoadUs - leaving > settings.BudgetUs || node.Sim < settings.StopSim,
                now
            );
        }
        bool For(Dictionary<string, DateTime> since, string node) =>
            since.TryGetValue(node, out DateTime at)
            && (now - at).TotalSeconds >= settings.SustainSeconds;
        bool Due(string node) =>
            !_stepped.TryGetValue(node, out DateTime at)
            || (now - at).TotalSeconds >= settings.StepSeconds;
        bool Fits(string node, double more) => load[node] + more <= 0.85 * settings.BudgetUs;
        // Room for a drone above Low.
        bool Room(Pick pick, KeepNode node) =>
            node.Name != pick.Unit.Node
            && Count(pick.Owner, node.Name) < node.Limit
            && For(_steadySince, node.Name)
            && Fits(node.Name, pick.Unit.LoadUs);
        string? RoomFor(Pick pick) =>
            nodes
                .Where(node => Room(pick, node) && Due(node.Name))
                .OrderBy(node => node.Region == pick.Unit.Region ? 0 : 1)
                .ThenBy(node => load[node.Name])
                .ThenBy(node => node.Name, StringComparer.Ordinal)
                .FirstOrDefault()
                ?.Name;

        foreach (Pick pick in all)
            if (pick.Unit.Node is { } at && !_paused.Contains(pick.Unit.Unit))
                Place(pick, at, 1);

        // The loaded ones.
        foreach (Pick pick in all)
        {
            if (pick.Unit.Node is not { } at)
                continue;
            byName.TryGetValue(at, out KeepNode? node);
            bool low = pick.Rank < settings.Low;
            // Its node retires or is cut off: placement's rules for that decide, and it stays loaded.
            if (node == null || pick.Unit.Fixed)
            {
                orders[pick.Unit.Unit] = new KeepOrder(null, Picked(pick));
                continue;
            }
            bool over = Count(pick.Owner, at) > node.Limit;
            if (low)
            {
                if (_paused.Remove(pick.Unit.Unit))
                    Place(pick, at, 1);
                string? better = node.Limit == 0 || over ? LowTarget(pick, node.Limit != 0) : null;
                if (better != null)
                    Move(pick, better, $"{Picked(pick)}; {at} takes {node.Limit} of one player");
                else if (node.Limit > 0)
                    orders[pick.Unit.Unit] = new KeepOrder(null, Picked(pick));
                continue;
            }
            if (_paused.Contains(pick.Unit.Unit))
            {
                // It has not unloaded yet, or a player came near and left. Its load is in the node's already.
                if (
                    Count(pick.Owner, at) < node.Limit
                    && For(_steadySince, at)
                    && Fits(at, 0)
                    && Due(at)
                )
                {
                    _paused.Remove(pick.Unit.Unit);
                    _stepped[at] = now;
                    Place(pick, at, 1);
                    orders[pick.Unit.Unit] = new KeepOrder(null, Picked(pick));
                }
                else
                    Waiting.Add(pick.Unit.Unit);
                continue;
            }
            if (!over)
            {
                orders[pick.Unit.Unit] = new KeepOrder(null, Picked(pick));
                continue;
            }
            if (RoomFor(pick) is { } other)
            {
                _stepped[other] = now;
                Move(pick, other, $"{Picked(pick)}; {at} takes {node.Limit} of one player");
            }
            else
                Pause(pick, at, $"{at} takes {node.Limit} of one player");
        }

        // A node out of room: one step at a time, the drone of the player with the most above Low, last picked first.
        foreach (KeepNode node in nodes)
        {
            if (!For(_slowSince, node.Name) || !Due(node.Name))
                continue;
            Pick[] here =
            [
                .. all.Where(pick =>
                    pick.Unit.Node == node.Name
                    && !pick.Unit.Fixed
                    && orders.TryGetValue(pick.Unit.Unit, out KeepOrder order)
                    && order.Node == null
                ),
            ];
            var above = all.Where(pick =>
                    pick.Rank >= settings.Low && orders.ContainsKey(pick.Unit.Unit)
                )
                .GroupBy(pick => pick.Owner)
                .ToDictionary(group => group.Key, group => group.Count());
            string why =
                $"load {node.LoadUs:F0} of {settings.BudgetUs:F0} us/s, simulation speed {node.Sim:F2}";
            Pick? last = here.Where(pick => pick.Rank >= settings.Low)
                .OrderByDescending(pick => above[pick.Owner])
                .ThenByDescending(pick => pick.Rank)
                .ThenBy(pick => pick.Unit.Unit)
                .FirstOrDefault();
            // A drone up to Low is never paused, but it moves to a node with room.
            last ??= here.OrderByDescending(pick => pick.Rank)
                .ThenBy(pick => pick.Unit.Unit)
                .FirstOrDefault();
            if (last == null)
                continue;
            if (RoomFor(last) is { } other)
            {
                _stepped[node.Name] = _stepped[other] = now;
                Move(last, other, $"{Picked(last)}; {node.Name} is out of room: {why}");
            }
            else if (last.Rank >= settings.Low)
            {
                _stepped[node.Name] = now;
                Place(last, node.Name, -1);
                Pause(last, node.Name, $"{node.Name} is out of room: {why}");
            }
        }

        // The offline ones.
        foreach (Pick pick in all.Where(pick => pick.Unit.Node == null))
        {
            if (pick.Rank < settings.Low)
            {
                string? to = LowTarget(pick, false);
                if (to == null)
                {
                    Waiting.Add(pick.Unit.Unit);
                    // No node at all: the cluster starts or stops.
                    if (nodes.Count > 0 && _warned.Add(pick.Unit.Unit))
                        log($"unit {pick.Unit.Unit}: no node takes it (unit.keepNode is 0 on all)");
                    continue;
                }
                if (Fits(to, pick.Unit.LoadUs))
                    _warned.Remove(pick.Unit.Unit);
                else if (_warned.Add(pick.Unit.Unit))
                    log(
                        $"unit {pick.Unit.Unit}, {Picked(pick)}, loads on {to} although no node has room "
                            + $"({load[to]:F0} of {settings.BudgetUs:F0} us/s): the first {settings.Low} of a player always run"
                    );
                Move(pick, to, Picked(pick));
            }
            else if (RoomFor(pick) is { } to)
            {
                _stepped[to] = now;
                Move(pick, to, Picked(pick));
            }
            else
                Waiting.Add(pick.Unit.Unit);
        }
        return orders;

        string Picked(Pick pick) => $"its owner's running drone {pick.Rank + 1} of {high}";
        void Pause(Pick pick, string at, string why)
        {
            _paused.Add(pick.Unit.Unit);
            Waiting.Add(pick.Unit.Unit);
            orders.Remove(pick.Unit.Unit);
            log($"unit {pick.Unit.Unit}, {Picked(pick)}, is paused for capacity: {why}");
        }
        // The node for a drone up to Low: one with room, else the least loaded; its region first. A node's limit
        // counts only while another node is under its own.
        string? LowTarget(Pick pick, bool underLimit) =>
            nodes
                .Where(node =>
                    node.Limit > 0
                    && node.Name != pick.Unit.Node
                    && (!underLimit || Count(pick.Owner, node.Name) < node.Limit)
                )
                .OrderBy(node => Count(pick.Owner, node.Name) < node.Limit ? 0 : 1)
                .ThenBy(node => Fits(node.Name, pick.Unit.LoadUs) ? 0 : 1)
                .ThenBy(node => node.Region == pick.Unit.Region ? 0 : 1)
                .ThenBy(node => load[node.Name])
                .ThenBy(node => node.Name, StringComparer.Ordinal)
                .FirstOrDefault()
                ?.Name;
    }

    private sealed record Pick(long Owner, KeepUnit Unit, int Rank);

    private static void Since(
        Dictionary<string, DateTime> since,
        string node,
        bool holds,
        DateTime now
    )
    {
        if (!holds)
            since.Remove(node);
        else
            since.TryAdd(node, now);
    }
}
