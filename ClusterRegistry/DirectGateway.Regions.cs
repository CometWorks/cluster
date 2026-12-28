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

    /// <summary>The unit loop's last region picture (UnitRegionSnapshot) for /admin/v1/regions.</summary>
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
    /// GET /admin/v1/regions (SE-2198's contract on SE-2194): per region the players online by ingress region, those
    /// playing on a node of another region, the region moves of the last hour, and its relay; per region relay its
    /// link, with the round trip of the relay IPC's heartbeats (null without samples, SE-2273).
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
                    var roundTrip = relay.Server.RoundTrip;
                    return new
                    {
                        hostA = gatewayHost,
                        hostB = relay.Id,
                        rttP50Ms = roundTrip?.P50,
                        rttP99Ms = roundTrip?.P99,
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
            // SE-2943: the unit region tier's pause.
            balancingPaused = _unitPauseText,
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
