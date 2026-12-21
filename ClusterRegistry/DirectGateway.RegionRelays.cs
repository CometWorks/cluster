using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;

namespace ClusterRegistry;

/// <summary>
/// SE-2194: one relay the Registry drives. The main relay (gateway-rs on this host, Unix socket) is
/// one; each region relay (gateway-rs on a region host, TCP on the trusted link) is another. A client
/// belongs to the relay it connected through: its session updates, node frames and Steam calls go
/// there. Global and Plugin frames always use the main relay's node links (Plan/MultiRegion.md §4).
/// </summary>
internal sealed class RelayContext(
    string id,
    string region,
    RelayIpcServer server,
    RegionRelayOptions? options
)
{
    /// <summary>The hosts-file host of a region relay; empty for the main relay.</summary>
    public string Id => id;
    public string Region => region;
    public RelayIpcServer Server => server;

    /// <summary>Null for the main relay.</summary>
    public RegionRelayOptions? Options => options;
    public bool IsMain => options == null;

    /// <summary>Region relays only: this relay's node links, as its LinkState events report them.</summary>
    public readonly ConcurrentDictionary<IPEndPoint, ManualResetEventSlim> Links = new();

    /// <summary>Region relays only: its Steam GameServer id, 0 until known.</summary>
    public ulong SteamServerId;
    public long NextSteamIdentityPoll;
    public int SteamIdentityPolling;

    /// <summary>Region relays only: UTC ticks the IPC was lost at; 0 while connected. Its sessions are held
    /// until <see cref="RegionRelayOptions.HoldSeconds"/> after it (§4.5).</summary>
    public long LostAtTicks;

    /// <summary>
    /// SE-2510: since when the IPC connection has been down (UTC ticks), 0 while connected. Before the first connection
    /// it is the Gateway's start: a Gateway restarted during a cut has not seen the relay come back.
    /// </summary>
    public long DownSinceTicks = DateTimeOffset.UtcNow.UtcTicks;

    /// <summary>SE-2364: UTC ticks the IPC last came back within its hold, and that hold's start. A loss soon after
    /// the return continues that hold (<see cref="ClusterPlugin.LinkLossHold"/>).</summary>
    public long BackAtTicks;
    public long HeldSinceTicks;

    /// <summary>SE-2478: counts this relay's IPC connections, one more on each Hello. A join is tagged with the
    /// connection it arrived on, so a SessionsSnapshot reconciles only the sessions from before its own
    /// connection.</summary>
    public long Connection;

    /// <summary>SE-2417: the current hold ends with the link-loss window the cut continued, not after its own length.</summary>
    public volatile bool HoldFollowsWindow;
    public bool SteamPublishDirty = true;
    public long NextSteamPublish;

    public bool LinkUp(IPEndPoint endpoint) =>
        Links.TryGetValue(endpoint, out ManualResetEventSlim? up) && up.IsSet;

    public ManualResetEventSlim LinkSignal(IPEndPoint endpoint) =>
        Links.GetOrAdd(endpoint, _ => new ManualResetEventSlim(false));
}

internal sealed partial class DirectGateway
{
    private RelayContext? _mainRelay;
    private RelayContext[] _regionRelays = [];
    private Timer? _regionSweep;

    /// <summary>The relay that terminates <paramref name="session"/>; the main one when it names none.</summary>
    private RelayIpcServer? RelayServerOf(ClientSession? session) =>
        session?.Relay?.Server ?? _relay;

    /// <summary>
    /// SE-2943: the relay a client's Attach, Detach or Credit goes through: the one its session came in by
    /// (<paramref name="session"/>, when the caller has the session), else the one of the session the client has now,
    /// else <paramref name="main"/>. The detach of an ended session asked by client id alone: the session was gone
    /// from _clients, so a region relay client's detach went to the main relay, and the node it left kept the player
    /// (units-only region rig r8: node-4 kept client 1 in a ghost cockpit and force-reconnected it for 10 minutes).
    /// </summary>
    internal static T? ClientFrameRelay<T>(T? session, Func<T?> byClient, T? main)
        where T : class => session ?? byClient() ?? main;

    private RelayIpcServer? RelayServerOfClient(ulong clientId) =>
        _clients.TryGetValue(clientId, out ClientSession? session)
            ? RelayServerOf(session)
            : _relay;

    /// <summary>Every relay the Registry drives, the main one first.</summary>
    private IEnumerable<RelayContext> AllRelays()
    {
        if (_mainRelay != null)
            yield return _mainRelay;
        foreach (RelayContext relay in _regionRelays)
            yield return relay;
    }

    /// <summary>
    /// Whether <paramref name="link"/> can carry frames for <paramref name="session"/>: the node link of the
    /// session's own relay is up. For the main relay and the in-process relay that is the link itself.
    /// </summary>
    private static bool LinkUp(ClientSession session, NodeLink link) =>
        session.Relay is { IsMain: false } relay ? relay.LinkUp(link.Endpoint) : link.IsConnected;

    private static ManualResetEventSlim LinkSignal(ClientSession session, NodeLink link) =>
        session.Relay is { IsMain: false } relay ? relay.LinkSignal(link.Endpoint) : link.Connected;

    /// <summary>SE-2195 reads this: the ingress region of a connected client, null when it has no session.</summary>
    internal string? IngressRegionOf(ulong clientId) =>
        _clients.TryGetValue(clientId, out ClientSession? session) ? session.IngressRegion : null;

    /// <summary>SE-2510: for the link-loss window, since when the region relay of <paramref name="host"/> is disconnected.</summary>
    private DateTimeOffset? RegionRelayDownSince(string host) =>
        Policy.HostRegions?.GetValueOrDefault(host) is { } region
            ? RegionRelayDownSinceOf(region)
            : null;

    internal DateTimeOffset? RegionRelayDownSinceOf(string region) =>
        _regionRelays.FirstOrDefault(relay => relay.Region == region) is { } relay
        && Interlocked.Read(ref relay.DownSinceTicks) is var ticks and not 0
            ? new DateTimeOffset(ticks, TimeSpan.Zero)
            : null;

    private void StartRegionRelays()
    {
        _mainRelay = new RelayContext("", _options.Region, _relay!, null);
        if (_options.RegionRelays is not { Length: > 0 } configured)
            return;
        string token = _options.JoinToken ?? string.Empty;
        _regionRelays = configured
            .Select(options => new RelayContext(
                options.Id,
                options.Region,
                new RelayIpcServer(
                    options.IpcListen,
                    options.Id,
                    token,
                    TimeSpan.FromSeconds(options.DeadSeconds)
                ),
                options
            ))
            .ToArray();
        foreach (RelayContext relay in _regionRelays)
        {
            relay.Server.PeerReady += () => OnRegionRelayReady(relay);
            relay.Server.PeerLost += reason => OnRegionRelayLost(relay, reason);
            relay.Server.Message += message => OnRelayMessage(relay, message);
            relay.Server.Start();
            Console.WriteLine(
                $"Relay: region relay {relay.Id} ({relay.Region}) on tcp://{relay.Server.Address}; waiting for it to connect"
            );
        }
        if (_registry != null)
            _registry.RegionRelayDownSince = RegionRelayDownSince;
        // Its own timer: the routing refresh runs only with a registry, the hold must end without one too.
        _regionSweep = new Timer(
            _ =>
            {
                try
                {
                    SweepRegionRelays();
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine("Region relay sweep failed: " + e.Message);
                }
            },
            null,
            1000,
            1000
        );
    }

    /// <summary>The Config, pause, Steam row and node links a (re)connected region relay needs (§4).</summary>
    private void OnRegionRelayReady(RelayContext relay)
    {
        RegionRelayOptions options = relay.Options!;
        // On the IPC receive thread, before any message of this connection is dispatched.
        Interlocked.Increment(ref relay.Connection);
        Interlocked.Exchange(ref relay.DownSinceTicks, 0);
        long heldSince = Interlocked.Exchange(ref relay.LostAtTicks, 0);
        bool wasHeld = heldSince != 0;
        if (wasHeld)
            relay.HeldSinceTicks = heldSince;
        Interlocked.Exchange(ref relay.BackAtTicks, wasHeld ? DateTimeOffset.UtcNow.UtcTicks : 0);
        Volatile.Write(ref relay.SteamServerId, 0UL);
        Interlocked.Exchange(ref relay.NextSteamIdentityPoll, 0);
        Console.WriteLine(
            $"relay IPC: region relay {relay.Id} ({relay.Region}) connected{(wasHeld ? " within its hold" : "")}"
        );
        relay.Server.Send(
            RelayIpcType.Config,
            0,
            new
            {
                direct = new
                {
                    enabled = options.Direct != null,
                    bind = options.Direct?.Address.ToString() ?? "0.0.0.0",
                    port = options.Direct?.Port ?? 0,
                    dualStack = true,
                },
                steam = new
                {
                    enabled = options.Steam != null,
                    bind = options.Steam?.Address.ToString(),
                    port = options.Steam?.Port ?? 0,
                    version = AdmissionBook.BuildNumber(GameVersion.Current),
                },
                backlog = new
                {
                    clientBytes = 4 * 1024 * 1024,
                    clientAgeMs = 10000,
                    serverBytes = ServerBacklogBytes,
                },
                credit = new
                {
                    joinWindow = NodeLinkCreditBytes,
                    withholdAbove = 4096,
                    releaseBelow = 3072,
                },
                timeouts = new { clientDisconnectMs = 120000, nodeDisconnectMs = 30000 },
                joinHoldSeconds = JoinHold.TotalSeconds,
                joinToken = _options.JoinToken ?? string.Empty,
                acceptAll = options.Direct != null,
                nodeLinkChannels = NodeLinkChannels,
                // SE-2220: this relay's node links to main-host nodes cross the region link.
                nodeLinkMtu = ClusterPlugin.LinkMtu.Cap(options.LinkMtu),
                holdSeconds = options.HoldSeconds,
                networkStabilizer = _options.NetworkStabilizer,
            }
        );
        try
        {
            relay.Server.Send(RelayIpcType.Paused, 0, new { paused = RelayPaused });
        }
        catch (IOException) { }
        PushLinkLossContinuation(relay);
        relay.SteamPublishDirty = true;
        PushRegionSteamPublish(relay, force: true);
        foreach (NodeLink link in _nodes.Values)
            EnsureRegionLink(relay, link.Endpoint);
    }

    /// <summary>
    /// §4.5: a region relay keeps forwarding for its clients while its IPC is gone, so their sessions stay
    /// (no handover can involve them: their channel reports not connected) until the hold ends.
    /// </summary>
    private void OnRegionRelayLost(RelayContext relay, string reason)
    {
        if (!_running)
            return;
        foreach (ManualResetEventSlim up in relay.Links.Values)
            up.Reset();
        int held = _clients.Values.Count(session => ReferenceEquals(session.Relay, relay));
        long now = DateTimeOffset.UtcNow.UtcTicks;
        // SE-2364: a loss soon after a return from a hold continues that hold (one clock with the Registry's window).
        long since = ClusterPlugin.LinkLossHold.Start(
            now,
            Interlocked.Read(ref relay.BackAtTicks),
            relay.HeldSinceTicks
        );
        long hold = TimeSpan.FromSeconds(relay.Options!.HoldSeconds).Ticks;
        // SE-2417: a loss that continues the Registry's window ends the hold by that window's end, also when this
        // relay's own hold ended before the return or never started.
        bool followsWindow = false;
        if (
            LinkLossContinuationOf(relay) is { } window
            && now < window.Before.UtcTicks
            && (window.Ends - ContinuedHoldLead).UtcTicks - hold < since
        )
        {
            since = (window.Ends - ContinuedHoldLead).UtcTicks - hold;
            followsWindow = true;
        }
        relay.HoldFollowsWindow = followsWindow;
        Interlocked.Exchange(ref relay.LostAtTicks, since);
        double left = Math.Max(0, TimeSpan.FromTicks(since + hold - now).TotalSeconds);
        Interlocked.Exchange(ref relay.DownSinceTicks, now);
        Console.WriteLine(
            $"WARNING: region relay {relay.Id} ({relay.Region}) lost ({reason}); holding {held} session(s) for "
                + (
                    followsWindow
                        ? $"the {left:F0} s left of the link-loss window the cut continues (SE-2417)"
                    : since == now ? $"{relay.Options.HoldSeconds:F0} s"
                    : $"the {left:F0} s left of its hold (the link flapped: the hold continues, SE-2364)"
                )
        );
        if (relay.Options.HoldSeconds <= 0)
            EndRegionHold(relay, "relay lost");
    }

    /// <summary>1 Hz: ends the hold of region relays that did not come back in time.</summary>
    private void SweepRegionRelays()
    {
        foreach (RelayContext relay in _regionRelays)
        {
            long lost = Interlocked.Read(ref relay.LostAtTicks);
            if (
                lost != 0
                && DateTimeOffset.UtcNow.UtcTicks - lost
                    >= TimeSpan.FromSeconds(relay.Options!.HoldSeconds).Ticks
                && Interlocked.CompareExchange(ref relay.LostAtTicks, 0, lost) == lost
            )
                EndRegionHold(
                    relay,
                    relay.HoldFollowsWindow
                        ? "relay not back before the link-loss window its cut continued ran out (SE-2417)"
                        : $"relay not back within {relay.Options.HoldSeconds:F0} s"
                );
            if (relay.Server.Connected)
            {
                PushRegionSteamPublish(relay, force: false);
                PushLinkLossContinuation(relay);
            }
        }
    }

    /// <summary>SE-2417: a region relay's hold that follows a continued link-loss window ends this long before it.</summary>
    internal static readonly TimeSpan ContinuedHoldLead = TimeSpan.FromSeconds(5);

    /// <summary>SE-2417, self-tests: stands in for <see cref="GatewayRegistry.LinkLossContinuation"/>.</summary>
    internal static Func<
        string,
        (DateTimeOffset Before, DateTimeOffset Ends)?
    >? LinkLossContinuationForTest;

    /// <summary>
    /// SE-2417: while a cut of the relay's host would continue the Registry's link-loss window, until when and when that
    /// window ends. The relay's IPC timeout is the slack: it notices the cut that much after it starts.
    /// </summary>
    private (DateTimeOffset Before, DateTimeOffset Ends)? LinkLossContinuationOf(
        RelayContext relay
    ) =>
        LinkLossContinuationForTest != null
            ? LinkLossContinuationForTest(relay.Id)
            : _registry?.LinkLossContinuation(
                relay.Id,
                TimeSpan.FromSeconds(relay.Options!.DeadSeconds)
            );

    /// <summary>
    /// SE-2417: tells a connected region relay how a cut now would end its hold. Sent on its (re)connect and each second
    /// of the quiet after a window's return, while the link is up, because the relay cannot ask during the cut.
    /// </summary>
    private void PushLinkLossContinuation(RelayContext relay)
    {
        if (LinkLossContinuationOf(relay) is not { } window)
            return;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        double continueSeconds = (window.Before - now).TotalSeconds;
        if (continueSeconds <= 0)
            return;
        try
        {
            relay.Server.Send(
                RelayIpcType.LinkLossWindow,
                0,
                new
                {
                    continueSeconds,
                    holdLeftSeconds = Math.Max(
                        0,
                        (window.Ends - ContinuedHoldLead - now).TotalSeconds
                    ),
                }
            );
        }
        catch (IOException) { }
    }

    private void EndRegionHold(RelayContext relay, string why)
    {
        foreach (ClientSession session in _clients.Values)
            if (ReferenceEquals(session.Relay, relay))
            {
                (session.Client as ExternalClientChannel)?.MarkDisconnected();
                Console.WriteLine(
                    $"Client {session.ClientId} disconnected: region relay {relay.Id} {why}"
                );
                RemoveSession(session);
            }
    }

    /// <summary>
    /// §4.5: what a reconnected region relay still serves. A session the Registry no longer has is ended on
    /// the relay; a session of this relay the relay no longer has is removed here; the rest is restated.
    /// SE-2478: gateway-rs takes the snapshot when the IPC is up again, and a join it forwards at that moment is not in
    /// it. Such a join arrived on the snapshot's own <paramref name="connection"/>, and is not removed for being
    /// unlisted: if the relay loses that client, it reports it as usual.
    /// </summary>
    private void OnSessionsSnapshot(RelayContext relay, JsonElement body, long connection)
    {
        var listed = new Dictionary<ulong, ulong>();
        foreach (JsonElement entry in body.GetProperty("sessions").EnumerateArray())
            listed[entry.GetProperty("clientId").GetUInt64()] = entry
                .GetProperty("session")
                .GetUInt64();
        int kept = 0,
            ended = 0,
            removed = 0;
        foreach ((ulong clientId, ulong relaySession) in listed)
        {
            if (
                _clients.TryGetValue(clientId, out ClientSession? session)
                && ReferenceEquals(session.Relay, relay)
                && session.RelaySession == relaySession
                // SE-2330: a session the Gateway ended during the hold (its disconnect could not reach the relay) is
                // not kept: the relay drops it below and the session is removed.
                && session.DisconnectReason == null
                && session.Client is not ExternalClientChannel { Ended: true }
            )
            {
                kept++;
                PushRouting(session);
                WatchKeptSession(relay, session);
                continue;
            }
            ended++;
            try
            {
                relay.Server.Send(
                    RelayIpcType.Disconnect,
                    0,
                    new
                    {
                        clientId,
                        session = relaySession,
                        reason = "unknown after reconnect",
                    }
                );
            }
            catch (IOException) { }
        }
        foreach (ClientSession session in _clients.Values)
            if (
                ReferenceEquals(session.Relay, relay)
                && session.RelayConnection < connection
                && (
                    listed.GetValueOrDefault(session.ClientId) != session.RelaySession
                    || session.DisconnectReason != null
                    || session.Client is ExternalClientChannel { Ended: true }
                )
            )
            {
                removed++;
                (session.Client as ExternalClientChannel)?.MarkDisconnected();
                Console.WriteLine(
                    $"Client {session.ClientId} disconnected: region relay {relay.Id} no longer serves it"
                );
                RemoveSession(session);
            }
        if (listed.Count > 0 || removed > 0)
            Console.WriteLine(
                $"Region relay {relay.Id} reconciled: {kept} session(s) kept, {ended} ended on the relay, {removed} removed"
            );
    }

    /// <summary>How long a session the region relay kept through its hold may stay unattached to its node.</summary>
    internal static TimeSpan KeptAttachLimit = TimeSpan.FromSeconds(30);

    /// <summary>
    /// SE-2330 backstop: a session the relay kept through its hold is attached to its node again within
    /// <see cref="KeptAttachLimit"/>, or it is reconnected (the client is told and rejoins) instead of being left in
    /// the world with nothing arriving.
    /// </summary>
    private void WatchKeptSession(RelayContext relay, ClientSession session)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(KeptAttachLimit);
            if (
                !_clients.TryGetValue(session.ClientId, out ClientSession? current)
                || !ReferenceEquals(current, session)
                || session.DisconnectReason != null
                || session.SwitchingBackend
                || !relay.Server.Connected
                // Only a player who was in the world: a join still waiting (a paused Gateway, an admission) attaches
                // on its own schedule.
                || !session.WorldReady
                || RelayPaused
            )
                return;
            NodeLink? link = session.Link;
            if (link != null && ReferenceEquals(session.AttachedLink, link))
                return;
            Console.WriteLine(
                $"Client {session.ClientId} not attached to {link?.Endpoint.ToString() ?? "a node"} {KeptAttachLimit.TotalSeconds:0} s after region relay {relay.Id} came back; reconnecting it (SE-2330)"
            );
            ForceReconnect(session, "not attached after the region relay came back");
        });
    }

    private void OnRegionLinkState(RelayContext relay, JsonElement body)
    {
        IPEndPoint endpoint = EndpointParser.Parse(
            body.GetProperty("endpoint").GetString()!,
            DirectTransportConstants.DefaultPort
        );
        bool connected = body.GetProperty("connected").GetBoolean();
        string reason = body.TryGetProperty("reason", out JsonElement r) ? r.GetString() ?? "" : "";
        ManualResetEventSlim up = relay.LinkSignal(endpoint);
        if (connected)
        {
            if (up.IsSet)
                return;
            Console.WriteLine($"Connected node link {endpoint} (region relay {relay.Id})");
            up.Set();
            // As OnLinkConnected for the main relay: attaches that waited for this link go out now.
            if (_nodes.TryGetValue(endpoint, out NodeLink? connectedLink))
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    // SE-2199: a stale target binding's detach goes out first, through each client's relay.
                    SendStaleTargetDetaches(connectedLink);
                    foreach (ClientSession session in connectedLink.Clients.Values)
                        if (ReferenceEquals(session.Relay, relay))
                        {
                            // SE-2330: the link was down (or unknown: its loss may have fallen into a cut of the
                            // relay's own link, which reports nothing). A node across hosts holds the client until an
                            // Attach comes on the relay's new link, and an attachment from before would make
                            // SendAttach skip it: cross-region players stayed frozen after a 60 s cut.
                            lock (session.RelayLock)
                            {
                                if (ReferenceEquals(session.AttachedLink, connectedLink))
                                    session.AttachedLink = null;
                                if (ReferenceEquals(session.AttachingLink, connectedLink))
                                    session.AttachingLink = null;
                            }
                            SendAttach(connectedLink, session);
                            if (!session.SwitchingBackend)
                                FlushClientBacklog(session);
                        }
                });
            return;
        }
        if (!up.IsSet)
            return;
        up.Reset();
        Console.WriteLine(
            $"Node link {endpoint} of region relay {relay.Id} disconnected: {reason}"
        );
        // The clients this relay routes to that node lost their path: reconnect them, as a lost main link does. A link
        // that crosses to the main host from a region host under link loss holds them for the window instead (SE-2197).
        // A link to a node on a region host (the relay's own, say) does not cross to the main host: no hold.
        TimeSpan? hold =
            LinkLossHoldAt(endpoint) != null ? null
            : LinkLossHoldForTest != null ? LinkLossHoldForTest(relay.Id)
            : _registry?.LinkLossHoldOfHost(relay.Id);
        if (_nodes.TryGetValue(endpoint, out NodeLink? link))
            foreach (ClientSession session in link.Clients.Values)
                if (
                    ReferenceEquals(session.Relay, relay)
                    && ReferenceEquals(session.Link, link)
                    && !session.SwitchingBackend
                    && session.DisconnectReason == null
                )
                {
                    if (hold is { } window)
                        HoldForLinkLoss(
                            session,
                            link,
                            window,
                            $"node link {endpoint} of region relay {relay.Id}",
                            () => up.IsSet,
                            () =>
                                (
                                    LinkLossHoldForTest != null
                                        ? LinkLossHoldForTest(relay.Id)
                                        : _registry?.LinkLossHoldOfHost(relay.Id)
                                ) != null,
                            "region-relay-node-link-lost"
                        );
                    else
                        ThreadPool.QueueUserWorkItem(_ =>
                            ForceReconnect(session, "region-relay-node-link-lost")
                        );
                }
    }

    private static void EnsureRegionLink(RelayContext relay, IPEndPoint endpoint)
    {
        if (relay.LinkUp(endpoint))
            return;
        try
        {
            relay.Server.Send(RelayIpcType.EnsureLink, 0, new { endpoint = endpoint.ToString() });
        }
        catch (IOException) { }
    }

    /// <summary>ConnectBackend's region half: every region relay holds a link to every node (§4.3).</summary>
    private void EnsureRegionLinks(NodeLink link)
    {
        foreach (RelayContext relay in _regionRelays)
            if (relay.Server.Connected)
                EnsureRegionLink(relay, link.Endpoint);
    }

    /// <summary>
    /// §5.1: the same row as the main relay's (cluster-wide players and cap, shared tags) under this relay's
    /// own server name, so its GameServer lists apart.
    /// </summary>
    private void PushRegionSteamPublish(RelayContext relay, bool force)
    {
        RegionRelayOptions options = relay.Options!;
        if (options.Steam == null || !relay.Server.Connected)
            return;
        long now = Environment.TickCount64;
        if (
            !force
            && !relay.SteamPublishDirty
            && now < Interlocked.Read(ref relay.NextSteamPublish)
        )
            return;
        relay.SteamPublishDirty = false;
        Interlocked.Exchange(ref relay.NextSteamPublish, now + 5000);
        try
        {
            relay.Server.Send(
                RelayIpcType.SteamPublish,
                0,
                SteamPublishBody(RegionServerName(relay))
            );
        }
        catch (IOException) { }
        PollRegionSteamServerId(relay);
    }

    /// <summary>§3: the configured name, else the main row's name with the region upper-cased.</summary>
    private string RegionServerName(RelayContext relay) =>
        relay.Options?.ServerName
        ?? $"{_admission.Settings.ServerName} {relay.Region.ToUpperInvariant()}";

    private void PollRegionSteamServerId(RelayContext relay)
    {
        if (
            Volatile.Read(ref relay.SteamServerId) != 0
            || Interlocked.Exchange(ref relay.SteamIdentityPolling, 1) != 0
        )
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                JsonElement status = (
                    await relay.Server.RequestAsync(
                        RelayIpcType.Status,
                        new { purpose = "steam-identity" },
                        // SE-2199: a region relay is a region link away (SE-2192's base + k × rtt).
                        TimeSpan.FromSeconds(2)
                            + 2 * LinkRoundTrip()
                    )
                ).Json;
                if (SteamServerIdOf(status) is ulong serverId)
                    Volatile.Write(ref relay.SteamServerId, serverId);
            }
            catch (Exception) { }
            finally
            {
                Interlocked.Exchange(ref relay.SteamIdentityPolling, 0);
            }
        });
    }

    /// <summary>The region relays for /transport/status (§13 builds on it).</summary>
    private object[] RegionRelayStatus() =>
        _regionRelays
            .Select(relay =>
                (object)
                    new
                    {
                        id = relay.Id,
                        region = relay.Region,
                        ipc = relay.Server.Address,
                        connected = relay.Server.Connected,
                        held = Interlocked.Read(ref relay.LostAtTicks) != 0,
                        lastReceived = relay.Server.LastReceived,
                        build = relay.Server.PeerBuild,
                        sessions = _clients.Values.Count(session =>
                            ReferenceEquals(session.Relay, relay)
                        ),
                        nodeLinks = relay.Links.Count(link => link.Value.IsSet),
                        steamServerId = Volatile.Read(ref relay.SteamServerId),
                    }
            )
            .ToArray();
}
