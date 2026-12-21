using System.Net;

namespace ClusterRegistry;

/// <summary>
/// SE-2195 (Plan/MultiRegion.md §6): the live side of region affinity. Each balance pass builds the
/// <see cref="RegionInputs"/>, runs the region tier and pins its plans; a minute timer adds the online players'
/// minutes to <see cref="PlayerRegions"/>; <c>GET /admin/v1/regions</c> serves the §6.4 numbers.
/// </summary>
internal sealed partial class DirectGateway
{
    private readonly RegionAffinityState _regionState = new();
    private PlayerRegions? _playerRegions;
    private Timer? _playerRegionTimer;

    /// <summary>The last pass's region picture for /admin/v1/regions and /transport/status.</summary>
    private volatile RegionSnapshot? _regionSnapshot;

    internal sealed record RegionSnapshot(
        DateTime At,
        Dictionary<string, int> Players,
        Dictionary<string, int> CrossRegionPlayers,
        Dictionary<string, int> CrossRegionPairs
    );

    private PlayerRegions PlayerRegionsStore => _playerRegions ??= StartPlayerRegions();

    private PlayerRegions StartPlayerRegions()
    {
        string? path = _options.RegistryDirectory is { } directory
            ? Path.Combine(directory, "player-regions.json")
            : null;
        var store = new PlayerRegions(path, DateTime.UtcNow);
        _playerRegionTimer = new Timer(
            _ =>
            {
                try
                {
                    store.Observe(
                        _clients
                            .Values.Where(s => s.DisconnectReason == null)
                            .Select(s => (s.ClientId, s.IngressRegion)),
                        1,
                        DateTime.UtcNow
                    );
                    store.Save();
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine("Player regions update failed: " + e.Message);
                }
            },
            null,
            60_000,
            60_000
        );
        return store;
    }

    /// <summary>region-scenario: node regions without a registry or hosts file.</summary>
    internal Dictionary<string, string>? TestNodeRegions;

    /// <summary>A node's region: its host's region from the hosts file or the region relays file's hostRegions, else
    /// the main relay's.</summary>
    private string RegionOfNode(string node) =>
        TestNodeRegions?.GetValueOrDefault(node)
        ?? _registry?.RegionOfNode(node)
        ?? (
            _registry?.HostOf(node) is { } host ? Policy.HostRegions?.GetValueOrDefault(host) : null
        )
        ?? _options.Region;

    /// <summary>
    /// region-scenario: the region part of one balance pass on the given reports and clock, as the loop runs it.
    /// A pin whose partition already reports on its target is dropped first, as its arrival would drop it.
    /// </summary>
    internal RegionInputs? RegionPassForTest(
        (PartitionReport Report, string Node)[] nodes,
        CostModel model,
        DateTime now,
        out RegionPlan[] plans
    )
    {
        lock (_balanceMigrations)
            foreach ((PartitionReport report, string node) in nodes)
            foreach (PartitionInfo partition in report.Partitions)
                if (_balanceMigrations.TryGetValue(partition.Id, out var pin) && pin.Target == node)
                    _balanceMigrations.Remove(partition.Id);
        List<RegionPlan> made = [];
        var reports = nodes
            .Select(x =>
                (new ServedNode(x.Node, 1, "", new IPEndPoint(IPAddress.Loopback, 0)), x.Report)
            )
            .ToArray();
        UpdateHeavy(reports, [], model, partial: false);
        RegionInputs? inputs = RegionPass(reports, model, [], out _, now, made);
        plans = [.. made];
        return inputs;
    }

    private RegionInputs RegionInputsOf(string[] nodes)
    {
        PlayerRegions players = PlayerRegionsStore;
        return new RegionInputs(
            [.. nodes.Select(RegionOfNode)],
            IngressRegionOf,
            id => players.HomeOf(id, _options.Region),
            _options.Region
        );
    }

    /// <summary>
    /// The region part of one balance pass: the inputs for the cost term (null with one region), the region tier's
    /// pins, and the §6.4 snapshot. <paramref name="engaged"/> gets the nodes of this pass's region moves.
    /// </summary>
    private RegionInputs? RegionPass(
        (ServedNode Node, PartitionReport Report)[] reports,
        CostModel model,
        HashSet<ulong> routed,
        out HashSet<string> engaged,
        DateTime? at = null,
        List<RegionPlan>? made = null
    )
    {
        engaged = [];
        RegionInputs inputs = RegionInputsOf([.. reports.Select(x => x.Node.Node)]);
        UpdateRegionSnapshot(reports, inputs, model);
        if (!inputs.Active)
            return null;
        DateTime now = at ?? DateTime.UtcNow;
        RegionPlan[] plans = ChooseRegionPlans(
            [.. reports.Select(x => (x.Report, x.Node.Node))],
            model,
            inputs,
            _regionState,
            id => !InHandoverBackoff(id) && !ValidationBlocked(id) && !MigrationPinned(id),
            BusyMigrationNodes(reports),
            new HashSet<string>(_heavyNodes),
            routed,
            now,
            _heavy,
            id => HeavyCooling(id, now, model)
        );
        foreach (RegionPlan region in plans)
        {
            RebalancePlan plan = region.Plan;
            made?.Add(region);
            PinMigration(plan.Members, plan.Target);
            if (region.HeavyClients > 0)
                HeavyMoved(plan.Members.Select(m => m.Id), region.HeavyClients, now);
            _regionState.Moved(
                plan.Members.Select(m => m.Id),
                region.From,
                region.To,
                region.WithPlayers,
                now
            );
            engaged.Add(plan.Source);
            engaged.Add(plan.Target);
            string wants = string.Join(
                "/",
                inputs.Regions.Select((r, i) => $"{r} {region.Want[i]:0.##}")
            );
            Console.WriteLine(
                $"Region move: unit [{string.Join(" ", plan.Members.Take(8).Select(m => m.Id))}{(plan.Members.Length > 8 ? " ..." : "")}]"
                    + $" {region.To}<-{region.From}, {plan.Source}->{plan.Target}, want {wants},"
                    + $" confirmed {region.ConfirmedSeconds:F0} s, {(region.WithPlayers ? "with players" : "empty")},"
                    + $" load {plan.ComponentLoad} {plan.LoadUnit}, estimated migration lag {plan.CostMs:F0} ms"
            );
        }
        return inputs;
    }

    /// <summary>A load or idle pin that crossed regions starts the unit's dwell too, so the region tier does not
    /// pull it straight back.</summary>
    private void RegionCrossed(
        RegionInputs? inputs,
        (PartitionReport Report, string Node)[] nodes,
        RebalancePlan plan
    )
    {
        if (inputs == null)
            return;
        int source = Array.FindIndex(nodes, x => x.Node == plan.Source),
            target = Array.FindIndex(nodes, x => x.Node == plan.Target);
        if (source < 0 || target < 0 || inputs.NodeRegions[source] == inputs.NodeRegions[target])
            return;
        DateTime now = DateTime.UtcNow;
        foreach (PartitionInfo member in plan.Members)
            _regionState.LastMove[member.Id] = now;
    }

    private void UpdateRegionSnapshot(
        (ServedNode Node, PartitionReport Report)[] reports,
        RegionInputs inputs,
        CostModel model
    )
    {
        Dictionary<string, int> players = [],
            cross = [],
            pairs = [];
        for (int n = 0; n < reports.Length; n++)
            foreach (PartitionInfo partition in reports[n].Report.Partitions)
            foreach (ulong client in partition.Clients)
            {
                if (IgnoredForRegion(client, model))
                    continue;
                string ingress = IngressRegionOf(client) ?? inputs.HomeRegion;
                players[ingress] = players.GetValueOrDefault(ingress) + 1;
                if (ingress == inputs.NodeRegions[n])
                    continue;
                cross[ingress] = cross.GetValueOrDefault(ingress) + 1;
                string pair = $"{ingress}->{inputs.NodeRegions[n]}";
                pairs[pair] = pairs.GetValueOrDefault(pair) + 1;
            }
        _regionSnapshot = new RegionSnapshot(DateTime.UtcNow, players, cross, pairs);
    }

    /// <summary>
    /// GET /admin/v1/regions (SE-2198's contract on SE-2194): per region the players online by ingress region, those
    /// playing on a node of another region, the region moves of the last hour, and its relay; per region relay its
    /// link. Fields the cluster does not measure yet are null: the IPC round trip
    /// (Plan/MultiRegion.md §4.2).
    /// </summary>
    internal object RegionsStatus()
    {
        DateTime now = DateTime.UtcNow;
        RegionSnapshot? snapshot = _regionSnapshot;
        var moves = _regionState.Moves.Where(x => (now - x.At).TotalHours <= 1).ToArray();
        Dictionary<string, int> online = [];
        foreach (ClientSession session in _clients.Values)
            if (session.DisconnectReason == null)
                online[session.IngressRegion] = online.GetValueOrDefault(session.IngressRegion) + 1;
        string gatewayHost = _registry?.GatewayHost ?? Environment.MachineName.Split('.')[0];
        object RelayOf(RelayContext? relay, bool main) =>
            new
            {
                host = main ? gatewayHost : relay!.Id,
                main,
                ipc = main ? (_relay == null || _relay.Connected ? "up" : "lost")
                : relay!.Server.Connected ? "up"
                : Interlocked.Read(ref relay.LostAtTicks) != 0 ? "held"
                : "lost",
                holdSecondsLeft = HoldSecondsLeft(relay, now),
                steamLoggedOn = (
                    main
                        ? Volatile.Read(ref _steamServerId)
                        : Volatile.Read(ref relay!.SteamServerId)
                ) != 0,
                steamServerId = (
                    main
                        ? Volatile.Read(ref _steamServerId)
                        : Volatile.Read(ref relay!.SteamServerId)
                )
                    is var id
                && id != 0
                    ? id.ToString()
                    : null,
                clients = _clients.Values.Count(s =>
                    main ? s.Relay is null or { IsMain: true } : ReferenceEquals(s.Relay, relay)
                ),
            };
        IReadOnlyList<RegionLinkState> linkLoss = _registry?.LinkLossStatus() ?? [];
        string[] names =
        [
            .. new[] { _options.Region }
                .Concat(_regionRelays.Select(r => r.Region))
                .Concat(snapshot?.Players.Keys ?? Enumerable.Empty<string>())
                .Distinct()
                .Order(StringComparer.Ordinal),
        ];
        return new
        {
            homeRegion = _options.Region,
            regions = names
                .Select(name => new
                {
                    name,
                    playersOnline = online.GetValueOrDefault(name),
                    crossRegionPlayers = snapshot?.CrossRegionPlayers.GetValueOrDefault(name) ?? 0,
                    regionMovesPerHour = moves.Count(x => x.From == name || x.To == name),
                    reserve = Policy.Reserve.GetValueOrDefault(name),
                    relay = name == _options.Region ? RelayOf(_mainRelay, true)
                    : _regionRelays.FirstOrDefault(r => r.Region == name) is { } relay
                        ? RelayOf(relay, false)
                    : null,
                })
                .ToArray(),
            // SE-2199: a link is down when the relay's IPC is or when the Registry's link-loss window (SE-2197) for the
            // region host is open, whichever saw it; both run on regionLink.holdSeconds.
            links = _regionRelays
                .Select(relay =>
                {
                    RegionLinkState? window = linkLoss.FirstOrDefault(x =>
                        string.Equals(x.Host, relay.Id, StringComparison.OrdinalIgnoreCase)
                    );
                    string relayState =
                        relay.Server.Connected ? "up"
                        : Interlocked.Read(ref relay.LostAtTicks) != 0 ? "hold"
                        : "lost";
                    string state =
                        window?.State == "lost" || relayState == "lost" ? "lost"
                        : window?.State == "held" || relayState == "hold" ? "hold"
                        : "up";
                    int? left =
                        state != "hold" ? null
                        : window?.State == "held" ? WholeSeconds(window.HoldSecondsLeft)
                        : HoldSecondsLeft(relay, now);
                    return new
                    {
                        hostA = gatewayHost,
                        hostB = relay.Id,
                        rttP50Ms = (double?)null,
                        rttP99Ms = (double?)null,
                        state,
                        holdSecondsLeft = left,
                    };
                })
                .ToArray(),
            // SE-2197 (§11): the Registry's side of each region host's link, from its nodes' heartbeats.
            linkLoss = linkLoss
                .Select(x => new
                {
                    host = x.Host,
                    state = x.State,
                    holdSeconds = x.HoldSeconds,
                    holdSecondsLeft = WholeSeconds(x.HoldSecondsLeft),
                    openedAt = x.Opened,
                    resumedAt = x.Resumed,
                })
                .ToArray(),
            // SE-2943: with partitions off the unit region tier's pause.
            balancingPaused = PartitionsOnNow ? _balancePauseText : _unitPauseText,
            regionMoves = _regionState.RegionMoves,
            regionMovesWithPlayers = _regionState.RegionMovesWithPlayers,
            crossRegionPairs = snapshot?.CrossRegionPairs,
            regionNotices = new { sent = _regionNoticesSent, held = _regionNoticesHeld },
        };
    }

    /// <summary>Whole seconds, rounded up: Quasar (SE-2198) reads <c>holdSecondsLeft</c> as an integer.</summary>
    private static int? WholeSeconds(double? seconds) =>
        seconds is double value ? (int)Math.Ceiling(Math.Max(0, value)) : null;

    private static int? HoldSecondsLeft(RelayContext? relay, DateTime now)
    {
        long lost = relay == null ? 0 : Interlocked.Read(ref relay.LostAtTicks);
        if (lost == 0)
            return null;
        return WholeSeconds(
            relay!.Options!.HoldSeconds - (now - new DateTime(lost, DateTimeKind.Utc)).TotalSeconds
        );
    }
}
