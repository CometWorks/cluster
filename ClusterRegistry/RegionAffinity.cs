using System.Text.Json;

namespace ClusterRegistry;

/// <summary>
/// SE-2195 (clustering-plan Plan/MultiRegion.md §6): what the balancer needs to know about regions in one pass.
/// <c>NodeRegions</c> is parallel to the pass's nodes; <c>ClientRegion</c> is the ingress region of a connected
/// client (null when it has no session); <c>PlayerHome</c> the home region of a grid owner.
/// </summary>
internal sealed record RegionInputs(
    string[] NodeRegions,
    Func<ulong, string?> ClientRegion,
    Func<ulong, string> PlayerHome,
    string HomeRegion
)
{
    /// <summary>The regions of the pass, in a fixed order (index = region index of <see cref="RegionIndex"/>).</summary>
    public string[] Regions { get; } = [.. NodeRegions.Distinct().Order(StringComparer.Ordinal)];

    public int RegionIndex(string region) => Array.IndexOf(Regions, region);

    /// <summary>A region term applies only with nodes in two regions or more.</summary>
    public bool Active => Regions.Length > 1;
}

/// <summary>
/// SE-2195: the balancer's region memory, held by the caller so the planners stay pure. Per partition: the region the
/// unit holding it prefers and since when, and its last region move. Plus the counters of §6.4.
/// </summary>
internal sealed class RegionAffinityState
{
    public readonly Dictionary<ulong, (string Region, DateTime Since)> Preferred = [];
    public readonly Dictionary<ulong, DateTime> LastMove = [];

    /// <summary>Region moves of the last hour: when, from, to, whether players were in the unit.</summary>
    public readonly List<(DateTime At, string From, string To, bool WithPlayers)> Moves = [];
    public long RegionMoves;
    public long RegionMovesWithPlayers;

    public void Moved(
        IEnumerable<ulong> members,
        string from,
        string to,
        bool withPlayers,
        DateTime now
    )
    {
        foreach (ulong id in members)
        {
            LastMove[id] = now;
            Preferred.Remove(id);
        }
        Moves.Add((now, from, to, withPlayers));
        Moves.RemoveAll(x => (now - x.At).TotalHours > 1);
        RegionMoves++;
        if (withPlayers)
            RegionMovesWithPlayers++;
    }

    /// <summary>Forget partitions no report names any more, so the maps stay the size of the world.</summary>
    public void Retain(IReadOnlySet<ulong> live)
    {
        foreach (ulong id in Preferred.Keys.Where(id => !live.Contains(id)).ToArray())
            Preferred.Remove(id);
        foreach (ulong id in LastMove.Keys.Where(id => !live.Contains(id)).ToArray())
            LastMove.Remove(id);
    }
}

/// <summary>
/// SE-2195 §6.1: where each player plays from. Session minutes per ingress region with a 14-day half-life; the home
/// region is the one with most minutes. Kept in <c>player-regions.json</c> beside the registry.
/// </summary>
internal sealed class PlayerRegions
{
    public const double HalfLifeDays = 14;
    private readonly Dictionary<ulong, Dictionary<string, double>> _minutes = [];
    private readonly object _lock = new();
    private readonly string? _path;
    private DateTime _decayedAt;

    public PlayerRegions(string? path, DateTime now)
    {
        _path = path;
        _decayedAt = now;
        if (path == null || !File.Exists(path))
            return;
        try
        {
            var saved = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, double>>>(
                File.ReadAllText(path)
            );
            foreach ((string id, Dictionary<string, double> regions) in saved ?? [])
                if (ulong.TryParse(id, out ulong steamId))
                    _minutes[steamId] = regions;
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            Console.WriteLine($"WARNING: player regions not read from {path}: {e.Message}");
        }
    }

    /// <summary>Adds <paramref name="minutes"/> for each online player at its ingress region, after decaying everything.</summary>
    public void Observe(
        IEnumerable<(ulong SteamId, string Region)> online,
        double minutes,
        DateTime now
    )
    {
        lock (_lock)
        {
            double factor = Math.Pow(0.5, (now - _decayedAt).TotalDays / HalfLifeDays);
            _decayedAt = now;
            if (factor < 1)
                foreach (ulong id in _minutes.Keys.ToArray())
                {
                    Dictionary<string, double> regions = _minutes[id];
                    foreach (string region in regions.Keys.ToArray())
                        regions[region] *= factor;
                    if (regions.Values.Sum() < 0.01)
                        _minutes.Remove(id);
                }
            foreach ((ulong id, string region) in online)
            {
                if (!_minutes.TryGetValue(id, out Dictionary<string, double>? regions))
                    _minutes[id] = regions = [];
                regions[region] = regions.GetValueOrDefault(region) + minutes;
            }
        }
    }

    /// <summary>The region with most minutes; <paramref name="fallback"/> for a player never seen.</summary>
    public string HomeOf(ulong steamId, string fallback)
    {
        lock (_lock)
            return
                _minutes.TryGetValue(steamId, out Dictionary<string, double>? regions)
                && regions.Count != 0
                ? regions
                    .OrderByDescending(x => x.Value)
                    .ThenBy(x => x.Key, StringComparer.Ordinal)
                    .First()
                    .Key
                : fallback;
    }

    public void Save()
    {
        if (_path == null)
            return;
        string json;
        lock (_lock)
            json = JsonSerializer.Serialize(
                _minutes.ToDictionary(x => x.Key.ToString(), x => x.Value)
            );
        string temporary = _path + ".tmp";
        File.WriteAllText(temporary, json);
        File.Move(temporary, _path, true);
    }
}

internal sealed partial class DirectGateway
{
    /// <summary>
    /// SE-2268: whether a balance unit on <paramref name="node"/> stays where it is for the load tiers: RegionKeepPlayers
    /// is on, the node is on a region host (not the home region), a player who counts for regions is aboard, and the
    /// node is not overloaded.
    /// </summary>
    internal static bool KeptInRegion(
        PartitionInfo[] members,
        int node,
        RegionInputs? inputs,
        CostModel model,
        bool overloaded
    ) =>
        model.RegionKeepPlayers
        && !overloaded
        && inputs is { Active: true }
        && inputs.NodeRegions[node] != inputs.HomeRegion
        && members.Any(m => m.Clients.Any(c => !IgnoredForRegion(c, model)));

    private static bool IgnoredForRegion(ulong steamId, CostModel model) =>
        steamId >= model.RegionIgnoreClientIdsFrom && steamId <= model.RegionIgnoreClientIdsTo;

    /// <summary>
    /// §6.2: want(u, r) = players of u in region r (bots weigh 0) + W × the PCU share of u's owners whose home is r.
    /// Indexed by <see cref="RegionInputs.RegionIndex"/>; a region outside the pass's node regions is dropped.
    /// </summary>
    internal static double[] RegionWant(
        PartitionInfo[] members,
        RegionInputs inputs,
        CostModel model
    )
    {
        double[] want = new double[inputs.Regions.Length];
        void Add(string region, double amount)
        {
            int index = inputs.RegionIndex(region);
            if (index >= 0)
                want[index] += amount;
        }
        foreach (PartitionInfo member in members)
        foreach (ulong client in member.Clients)
            if (!IgnoredForRegion(client, model))
                Add(inputs.ClientRegion(client) ?? inputs.HomeRegion, 1);
        if (model.RegionOwnerWeight > 0)
        {
            var owners = members
                .SelectMany(m => m.Owners ?? [])
                .Where(row => row.Length == 2 && row[1] > 0 && !IgnoredForRegion(row[0], model))
                .ToArray();
            double total = owners.Sum(row => (double)row[1]);
            foreach (ulong[] row in owners)
                Add(inputs.PlayerHome(row[0]), model.RegionOwnerWeight * row[1] / total);
        }
        return want;
    }

    /// <summary>
    /// The disruption a load move pays for taking a unit out of a region it wants more than the target's (§6.3, as
    /// built): <c>RegionMsPerPlayer × max(0, want(home region) − want(target region))</c> per node. Only leaving
    /// costs; arriving never earns, so the load tiers never plan a region move on their own: that is the region
    /// tier's, after its confirmation and dwell. Null when the term is off or the pass has one region.
    /// </summary>
    internal static double[]? RegionPenalty(
        PartitionInfo[] members,
        int homeNode,
        RegionInputs? inputs,
        CostModel model
    )
    {
        if (inputs is not { Active: true } || model.RegionMsPerPlayer <= 0)
            return null;
        double[] want = RegionWant(members, inputs, model);
        double home = want[inputs.RegionIndex(inputs.NodeRegions[homeNode])];
        return
        [
            .. inputs.NodeRegions.Select(region =>
                model.RegionMsPerPlayer * Math.Max(0, home - want[inputs.RegionIndex(region)])
            ),
        ];
    }

    /// <summary>One region move the region tier planned, with what decided it (for the log line of §6.4).</summary>
    internal readonly record struct RegionPlan(
        RebalancePlan Plan,
        string From,
        string To,
        double[] Want,
        double ConfirmedSeconds,
        bool WithPlayers,
        int HeavyClients
    );

    /// <summary>
    /// The region tier (§6.3): runs before the load gates. A balance unit whose preferred region (highest want) beats
    /// its current region by at least <see cref="CostModel.RegionHysteresis"/>, has done so for
    /// <see cref="CostModel.RegionConfirmSeconds"/> without a break, and last moved between regions at least
    /// <see cref="CostModel.RegionMinDwellSeconds"/> ago, goes to the least loaded node of that region that is not busy
    /// or closed, if that does not lift the target over the pass's peak beyond the tolerance (an overloaded region
    /// takes no region move). Heavy units need an empty target and must finish their heavy cooldown.
    /// Node-disjoint, one move per region pair per pass. Updates
    /// <paramref name="state"/>'s preferences; the caller records the moves it pins.
    /// </summary>
    internal static RegionPlan[] ChooseRegionPlans(
        (PartitionReport Report, string Node)[] nodes,
        CostModel model,
        RegionInputs inputs,
        RegionAffinityState state,
        Func<ulong, bool> movable,
        IReadOnlySet<string>? busyNodes,
        IReadOnlySet<string>? closedNodes,
        HashSet<ulong> routed,
        DateTime now,
        IReadOnlySet<ulong>? heavy = null,
        Func<ulong, bool>? heavyCooling = null
    )
    {
        if (!inputs.Active || model.RegionMsPerPlayer <= 0 || nodes.Length < 2)
            return [];
        bool simLoad = nodes.All(n => n.Report.SimLoadSupported);
        long[] load = [.. nodes.Select(n => EffectiveNodeLoad(n.Report, simLoad))];
        long oldPeak = load.Max();
        HashSet<string> engaged = [.. busyNodes ?? new HashSet<string>()];
        HashSet<(string, string)> pairs = [];
        List<RegionPlan> plans = [];
        HashSet<ulong> seen = [];
        for (int n = 0; n < nodes.Length; n++)
        {
            PartitionReport report = nodes[n].Report;
            (PartitionInfo Partition, bool OnSource)[] all =
            [
                .. report.Partitions.Select(p => (p, true)),
            ];
            int[] labels = Components(all, report.SyncDistance + report.Margin, model, units: true);
            string current = inputs.NodeRegions[n];
            int currentIndex = inputs.RegionIndex(current);
            foreach (
                IGrouping<int, int> group in Enumerable.Range(0, all.Length).GroupBy(i => labels[i])
            )
            {
                PartitionInfo[] members = [.. group.Select(i => all[i].Partition)];
                foreach (PartitionInfo m in members)
                    seen.Add(m.Id);
                double[] want = RegionWant(members, inputs, model);
                int best = currentIndex;
                for (int r = 0; r < want.Length; r++)
                    if (want[r] > want[best])
                        best = r;
                // 1. hysteresis: the preferred region must beat the current one by H; a tie never moves.
                if (
                    best == currentIndex
                    || want[best] - want[currentIndex] < Math.Max(model.RegionHysteresis, 1e-9)
                )
                {
                    foreach (PartitionInfo m in members)
                        state.Preferred.Remove(m.Id);
                    continue;
                }
                string preferred = inputs.Regions[best];
                // 2. confirmation: the unit has preferred this region without a break for D. A member that preferred
                // something else (or nothing) restarts the clock for the whole unit.
                DateTime since = now;
                bool known = true;
                foreach (PartitionInfo m in members)
                    if (state.Preferred.TryGetValue(m.Id, out var p) && p.Region == preferred)
                        since = p.Since < since ? p.Since : since;
                    else
                        known = false;
                if (!known)
                    since = now;
                foreach (PartitionInfo m in members)
                    state.Preferred[m.Id] = (preferred, since);
                double confirmed = (now - since).TotalSeconds;
                if (confirmed < model.RegionConfirmSeconds)
                    continue;
                // 3. dwell: no region move of any member within M.
                if (
                    members.Any(m =>
                        state.LastMove.TryGetValue(m.Id, out DateTime at)
                        && (now - at).TotalSeconds < model.RegionMinDwellSeconds
                    )
                )
                    continue;
                // Keep the routed-client fallback while reports settle. Known bots still cost a
                // switch below, but their numbers must not pin a player to the wrong region.
                int clients = members.Sum(m => ClientCount(m, routed));
                int regionClients =
                    clients - members.Sum(m => m.Clients.Count(c => IgnoredForRegion(c, model)));
                bool isHeavy = model.IsHeavy(
                    clients,
                    heavy != null && members.Any(m => heavy.Contains(m.Id))
                );
                if (
                    !members.All(m =>
                        movable(m.Id) && !m.Fast && m.RemoteUsers is not { Length: > 0 }
                    )
                    || model.IsHeavy(regionClients, latched: true)
                    || (isHeavy && heavyCooling != null && members.Any(m => heavyCooling(m.Id)))
                    || engaged.Contains(nodes[n].Node)
                    || pairs.Contains((current, preferred))
                )
                    continue;
                long unitLoad = members.Sum(m => PartitionLoad(m, simLoad));
                int target = -1;
                for (int t = 0; t < nodes.Length; t++)
                    if (
                        inputs.NodeRegions[t] == preferred
                        && !engaged.Contains(nodes[t].Node)
                        && closedNodes?.Contains(nodes[t].Node) != true
                        // The next load pass would evacuate every neighbour of a heavy arrival.
                        && (
                            !isHeavy
                            || !nodes[t]
                                .Report.Partitions.Any(p => p.Pcu > 0 || ClientCount(p, routed) > 0)
                        )
                        && (target < 0 || load[t] < load[target])
                    )
                        target = t;
                if (target < 0)
                    continue;
                long[] adjusted = (long[])load.Clone();
                adjusted[n] -= unitLoad;
                adjusted[target] += unitLoad;
                long newPeak = adjusted.Max();
                double meanOthers = (adjusted.Sum() - newPeak) / (double)(nodes.Length - 1);
                // Below the load floor nothing is overloaded, as for the load tiers.
                if (
                    newPeak > oldPeak
                    && newPeak >= model.BalanceMinPeakLoad
                    && (newPeak - meanOthers) / Math.Max(meanOthers, 1.0)
                        > model.BalanceRiskTolerance
                )
                    continue;
                double cost = members.Sum(m =>
                    model.FreezeMs(m.EstimatedSnapshotBytes, m.MemberCount)
                    + model.GammaPerSwitch * ClientCount(m, routed)
                );
                engaged.Add(nodes[n].Node);
                engaged.Add(nodes[target].Node);
                pairs.Add((current, preferred));
                load = adjusted;
                plans.Add(
                    new RegionPlan(
                        new RebalancePlan(
                            members,
                            nodes[n].Node,
                            nodes[target].Node,
                            unitLoad,
                            oldPeak,
                            newPeak,
                            cost,
                            0,
                            simLoad ? "sim-us/s" : "PCU",
                            "",
                            RebalanceKind.Region
                        ),
                        current,
                        preferred,
                        want,
                        confirmed,
                        members.Any(m => m.Clients.Any(c => !IgnoredForRegion(c, model))),
                        isHeavy ? clients : 0
                    )
                );
            }
        }
        state.Retain(seen);
        return [.. plans];
    }
}
