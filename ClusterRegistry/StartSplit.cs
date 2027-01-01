namespace ClusterRegistry;

/// <summary>
/// SE-3439: where the units that were loaded at the stop start. They all went to the first node of their region that
/// registered: one node loaded every online grid of the region and ran below sim speed 0.95 for minutes, next to nodes
/// with nothing to do. Now they wait for the region's other nodes to register (<c>unit.startWaitSeconds</c> at most),
/// which takes less time than the first node's world load, and are divided by load and size. Units in contact range of
/// each other stay together.
/// </summary>
internal static class StartSplit
{
    /// <summary>A unit to start. <paramref name="At"/>: its last sphere [x, y, z, r], null when unknown.
    /// <paramref name="LoadUs"/>: its last measured load, 0 when unknown. <paramref name="Bytes"/>: the size of its
    /// save.</summary>
    internal readonly record struct Item(
        long Unit,
        string Home,
        double[]? At,
        double LoadUs,
        long Bytes
    );

    /// <summary>How far over the average a node may go to get back what it had.</summary>
    private const double HomeShare = 1.1;

    /// <summary>
    /// Each unit's node, of <paramref name="nodes"/>. Units with a gap of <paramref name="link"/> m or less are one
    /// group, by any chain of them; units without a known place are one group per node they were on, as that node may
    /// have held them together. The nodes get even shares of the load, which they carry from then on, and of the saves'
    /// bytes, which is what loading the units takes: a node is as full as the larger of its two shares. Largest group
    /// first, each goes back to the node that had most of it while that node stays near the average, else to the one it
    /// fills least.
    /// </summary>
    internal static Dictionary<long, string> Plan(
        IReadOnlyList<Item> items,
        IReadOnlyCollection<string> nodes,
        double link
    )
    {
        // A unit without a measured load is expected to cost what its size costs in the others.
        Item[] measured = [.. items.Where(x => x.LoadUs > 0)];
        double perByte = measured.Sum(x => x.LoadUs) / Math.Max(1.0, measured.Sum(x => x.Bytes));
        double Load(Item item) => item.LoadUs > 0 ? item.LoadUs : item.Bytes * perByte;
        double allLoad = Math.Max(1.0, items.Sum(Load));
        double allBytes = Math.Max(1.0, items.Sum(x => x.Bytes));

        int[] parent = [.. Enumerable.Range(0, items.Count)];
        int Root(int i)
        {
            while (parent[i] != i)
                i = parent[i] = parent[parent[i]];
            return i;
        }
        for (int i = 0; i < items.Count; i++)
        for (int j = 0; j < i; j++)
            if (Together(items[i], items[j], link))
                parent[Root(i)] = Root(j);

        var groups = Enumerable
            .Range(0, items.Count)
            .GroupBy(Root, i => items[i])
            .Select(group =>
                (
                    Units: group.ToArray(),
                    Load: group.Sum(Load) / allLoad,
                    Bytes: group.Sum(x => x.Bytes) / allBytes,
                    Home: group
                        .GroupBy(x => x.Home)
                        .OrderByDescending(x =>
                            x.Sum(Load) / allLoad + x.Sum(y => y.Bytes) / allBytes
                        )
                        .ThenBy(x => x.Key, StringComparer.Ordinal)
                        .First()
                        .Key
                )
            )
            .OrderByDescending(x => Math.Max(x.Load, x.Bytes))
            .ThenBy(x => x.Units.Min(unit => unit.Unit))
            .ToArray();
        var shares = nodes.ToDictionary(x => x, _ => (Load: 0.0, Bytes: 0.0));
        var plan = new Dictionary<long, string>();
        foreach (var group in groups)
        {
            double Full(string node) =>
                Math.Max(shares[node].Load + group.Load, shares[node].Bytes + group.Bytes);
            string to =
                shares.ContainsKey(group.Home) && Full(group.Home) <= HomeShare / nodes.Count
                    ? group.Home
                    : shares
                        .Keys.OrderBy(Full)
                        .ThenBy(x => shares[x].Load + shares[x].Bytes)
                        .ThenBy(x => x == group.Home ? 0 : 1)
                        .ThenBy(x => x, StringComparer.Ordinal)
                        .First();
            shares[to] = (shares[to].Load + group.Load, shares[to].Bytes + group.Bytes);
            foreach (Item unit in group.Units)
                plan[unit.Unit] = to;
        }
        return plan;
    }

    private static bool Together(Item a, Item b, double link)
    {
        if (a.At is not [var ax, var ay, var az, var ar])
            return b.At == null && a.Home == b.Home;
        if (b.At is not [var bx, var by, var bz, var br])
            return false;
        double reach = link + ar + br;
        return (ax - bx) * (ax - bx) + (ay - by) * (ay - by) + (az - bz) * (az - bz)
            <= reach * reach;
    }
}

internal sealed partial class GatewayRegistry
{
    /// <summary>
    /// SE-3439: the targets of the units that were loaded at the stop, for <see cref="ReconcileUnits"/>; null for a unit
    /// that waits for more nodes of its region. A unit that isn't in it goes by <see cref="ReassignTarget"/>: the owner
    /// was lost later, a node of the region kept running (a Gateway restart), or no regular node of it is there yet.
    /// Caller holds _lock.
    /// </summary>
    private Dictionary<long, UnitNode?> StartTargets()
    {
        var targets = new Dictionary<long, UnitNode?>();
        if (_maintenanceId != null || !StartSplitOn)
            return targets;
        UnitRow[] waiting =
        [
            .. _state.Units.Values.Where(row =>
                !row.Offline
                && row.Grant == null
                && !_registeredHere.Contains(row.Owner)
                && UnitNodeLost(row.Owner)
                && !PreviousTakesBack(row)
            ),
        ];
        if (waiting.Length == 0)
            return targets;
        NodeRegistration[] active =
        [
            .. _state.Nodes.Values.Where(x =>
                x.Role == NodeRole.Regular && x.State == NodeState.Active
            ),
        ];
        foreach (var units in waiting.GroupBy(row => UnitNodeRegion(row.Owner.Node)))
        {
            NodeRegistration[] here = [.. active.Where(x => UnitNodeRegion(x.Node) == units.Key)];
            if (here.Any(x => !_registeredHere.Contains(new UnitNode(x.Node, x.Epoch))))
                continue;
            Dictionary<string, UnitNode> nodes = here.Where(x =>
                    !_state.SpareNodes.Contains(x.Node) && !_state.Scale.Retiring.Contains(x.Node)
                )
                .ToDictionary(x => x.Node, x => new UnitNode(x.Node, x.Epoch));
            if (nodes.Count == 0)
                continue;
            if (
                StartWaitHolds()
                && PlannedRegulars()
                    .Any(node => !nodes.ContainsKey(node) && UnitNodeRegion(node) == units.Key)
            )
            {
                foreach (UnitRow row in units)
                    targets[row.Unit] = null;
                continue;
            }
            StartSplit.Item[] items =
            [
                .. units.Select(row =>
                {
                    UnitSave? save = _state.UnitSaves.GetValueOrDefault(row.Unit);
                    return new StartSplit.Item(
                        row.Unit,
                        row.Owner.Node,
                        save?.Place ?? save?.Sphere,
                        save?.LoadUs ?? 0,
                        save?.BodyLength() ?? 0
                    );
                }),
            ];
            Dictionary<long, string> plan = StartSplit.Plan(
                items,
                nodes.Keys,
                HandoverNumber("unit.nearMeters", 500)
            );
            foreach ((long unit, string node) in plan)
                targets[unit] = nodes[node];
            Console.WriteLine(
                $"Unit start: {items.Length} units loaded at the stop go to "
                    + string.Join(
                        ", ",
                        items
                            .GroupBy(x => plan[x.Unit])
                            .OrderBy(x => x.Key, StringComparer.Ordinal)
                            .Select(x =>
                                $"{x.Key} ({x.Count()} units, {x.Sum(unit => unit.LoadUs):F0} us/s, {x.Sum(unit => unit.Bytes) / 1024} KB)"
                            )
                    )
                    + $", of {nodes.Count} nodes"
            );
        }
        return targets;
    }

    /// <summary>The regular nodes this start is to have, by the node plan and by node control, without the hot spares
    /// and those on their way out. Caller holds _lock.</summary>
    private IEnumerable<string> PlannedRegulars() =>
        _state
            .NodePlan.Values.Where(x =>
                x.Role == NodeRole.Regular && x.Desired == NodeDesiredState.Wanted
            )
            .Select(x => x.SlotKey)
            .Concat(
                Control
                    .Live.Values.Where(x => x.Intent == NodeIntent.Serving && Counted(x))
                    .Select(x => x.Node)
            )
            .Where(x => !_state.SpareNodes.Contains(x) && !_state.Scale.Retiring.Contains(x));

    private bool StartSplitOn =>
        !HandoverConfig().Values.TryGetValue("unit.startSplit", out string? value)
        || !bool.TryParse(value, out bool on)
        || on;
}
