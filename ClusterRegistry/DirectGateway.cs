using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LiteNetLib;
using LiteNetLib.Utils;

namespace ClusterRegistry;

internal sealed partial class DirectGateway : INetEventListener, IDisposable
{
    private const byte NodeLinkChannels = 16;
    private readonly GatewayOptions _options;
    private readonly NetManager _front;
    private readonly NetManager _back;
    private readonly ConcurrentDictionary<ulong, ClientSession> _clients = new();
    private readonly ConcurrentDictionary<IPEndPoint, NodeLink> _nodes = new();
    private readonly ConcurrentDictionary<long, PendingGatewayCommand> _gatewayCommands = new();
    private readonly object _identitySnapshotLock = new();
    private long _identitySnapshotGeneration;
    private long _identitySnapshotSequence;
    private readonly ConcurrentDictionary<string, HandoverPause> _handoverPauses = new();
    private readonly HandoverTelemetry _handoverTelemetry = new();

    // T-0391: replaceable at run time through POST /balance/cost-model (a live balancer A/B); every pass reads it anew.
    // #1278 (F35): written only by OverrideCostModel under _costModelSwap; a pass reads it ONCE (CostModel model = _costModel).
    private volatile CostModel _costModel;
    private readonly object _costModelSwap = new();

    private readonly ManualResetEventSlim _stop = new(false);
    private readonly HttpClient _http;
    private readonly HttpClient _importHttp;
    private readonly SemaphoreSlim _rotation = new(1, 1);

    /// <summary>SE1-0084: set by POST /registry/report-now, a node whose member entered or left the fast state.
    /// The automatic loop then starts its next pass at once instead of after its one second wait.</summary>
    private readonly AutoResetEvent _passNow = new(false);

    /// <summary>
    /// T-0392 (CH 2026-10-06 12:13, pacing A/B term 6): every handover runs under <see cref="_rotation"/>, so a slower
    /// import (import.activateMsPerSecond) costs cluster-wide rotation time, not one node's. Logs how long a handover
    /// waited for the semaphore: always for pull demands, forced handovers and close-node (one line per handover), and
    /// for the automatic loop's pass only when it waited a second or more (it takes the semaphore every pass).
    /// </summary>
    private void WaitRotation(string source, ulong? partition, bool always)
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        _rotation.Wait();
        LogRotationWait(source, partition, always, started);
    }

    private async Task WaitRotationAsync(string source, bool always)
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        await _rotation.WaitAsync();
        LogRotationWait(source, null, always, started);
    }

    private static void LogRotationWait(string source, ulong? partition, bool always, long started)
    {
        double ms = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (always || ms >= 1000)
            Console.WriteLine(
                "rotation_wait source="
                    + source
                    + " partition="
                    + (
                        partition?.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        ?? "-"
                    )
                    + " ms="
                    + ms.ToString("F0", System.Globalization.CultureInfo.InvariantCulture)
            );
    }

    // Stamped on every completed handover; read by the --unthrottled admin release only. The old
    // per-partition balance dwell that consumed it is gone with the global rebalance design.
    private readonly Dictionary<ulong, DateTime> _lastHandover = new();

    private DateTime _lastBalanceMove = DateTime.MinValue;

    private readonly Dictionary<ulong, (string Target, DateTime Expires)> _balanceMigrations =
        new();

    // Edge-triggered marker for the balance pause (recovery or rotation), so the 1 Hz loop logs
    // the pause once on entry and once on exit instead of every second.
    private string? _balancePauseReason;
    private DateTime _balanceResumedAt = DateTime.MinValue;

    // How long after a spare activation the load distribution is treated as rotation-transient.
    // Measured w23 rotations (activation -> node back) run 41-70 s; 90 covers them with slack.
    // Not a balance-behavior limit - an operational filter on WHEN the balancer trusts its
    // snapshot, the same class as the recovery pause.
    private const double RotationSettlingSeconds = 90;

    // The balance pause of a node rotation; the log line and the regions view add its cause (SE-2199).
    private const string RotationPause = "node rotation in flight";

    private DateTime _lastCatalogGc = DateTime.MinValue;

    /// <summary>
    /// How often the save catalogue is garbage-collected. Nothing ever called PlanRetention on a
    /// running cluster before 2026-08-19: the node side of retention (poll /registry/deletions,
    /// unlink, tombstone, ack) has always run every replication cycle, but no directive was ever
    /// produced for it, so the catalogue only grew. After three hours of w18 it held 8361 saves
    /// for 1451 partitions - 93.8% of a 10.3 MB registry, of which 87% belonged to partitions
    /// that lineage had already retired - and the registry is re-serialised in full on every
    /// mutation, so that dead catalogue was being written to disk about six times a second.
    /// </summary>
    private const double CatalogGcSeconds = 60;
    private readonly ConcurrentQueue<DisconnectEvent> _disconnects = new();
    private readonly GatewayRegistry? _registry;
    private readonly AdmissionBook _admission;
    private readonly SteamFrontend? _steam;
    private readonly EosFrontend? _eos;
    private readonly object _authorityClockLock = new();
    private readonly object _pauseLock = new();
    private long _authorityClockGeneration;
    private double _authorityClockMilliseconds;
    private double _authorityClockObservedMilliseconds;
    private HttpListener? _control;
    private Thread? _frontThread;
    private Thread? _backThread;
    private Thread? _controlThread;
    private Thread? _automaticThread;
    private readonly object _pullLock = new();
    private readonly Dictionary<ulong, DateTimeOffset> _pullCooldowns = new();
    private Thread? _leaseThread;
    private volatile bool _running;
    private volatile bool _paused;

    // AdmissionOpen gates new joins. Existing sessions remain routed while their
    // authority binding is current; only an explicit/persistence pause holds relay.
    private bool RelayPaused => _paused || _registry is { PersistenceFailed: true };

    /// <summary>Set by the graceful shutdown's notice phase: no new joins while players are told and
    /// sent to the menu. Never persisted, so the next start admits everyone again (no kick cooldown).</summary>
    private volatile bool _joiningClosed;
    private bool JoiningClosed => _joiningClosed || _registry is { AdmissionOpen: false };

    /// <summary>Self-test: the first step of the graceful shutdown, alone.</summary>
    internal void CloseJoiningForSelfTest() => _joiningClosed = true;

    internal GatewayRegistry? RegistryForSelfTest => _registry;

    private volatile bool _automaticSuspended;
    private long _clientPackets,
        _clientBytes,
        _nodePackets,
        _nodeBytes,
        _relayTicks,
        _relayAllocations,
        _duplicateServerData,
        _queueOverflows;
    private long _globalMessages,
        _rejectedGlobalMessages,
        _admissionRejections,
        _singleFlightRefusals;

    /// <summary>A test verdict armed for the next joining client, -1 when none. See §9 items 1-2.</summary>
    private int _armedTicketVerdict = -1;
    private long _gatewayCommandSequence;

    //: Round-robin cursor for clients the registry has no partition route for.
    private long _unroutedCursor;
    private readonly AdminTokenFile? _adminTokens;
    private readonly EventLog _events;
    private readonly BanStore? _banStore;
    private readonly ArtifactStore? _artifacts;

    public DirectGateway(GatewayOptions options)
    {
        // Read on every start from the DS the nodes run, so a game update needs no cluster release.
        string gameVersion = GameVersion.Current;
        Console.WriteLine(
            $"Game version {gameVersion} (DedicatedServer64 SpaceEngineersGame.SE_VERSION)"
        );
        string? expectedVersion = Environment.GetEnvironmentVariable(
            "CLUSTER_DIRECT_TRANSPORT_VERSION"
        );
        if (expectedVersion != null && expectedVersion != gameVersion)
            throw new InvalidOperationException(
                $"The cluster's DedicatedServer64 is game {gameVersion}, not {expectedVersion} (CLUSTER_DIRECT_TRANSPORT_VERSION)"
            );
        _options = options;
        // SE-2221: one connection pool for both clients, so the import goes out on a connection the balance pass keeps
        // open instead of opening one (a TCP handshake, a round trip across a region link).
        NodeCallHandler nodeCalls = new(this) { InnerHandler = new HttpClientHandler() };
        _http = new HttpClient(nodeCalls, disposeHandler: false);
        _http.Timeout = NodeCallTimeout;
        // SE-1759: the import call's deadline is sized per transfer (ImportTimeout), so its client has none.
        _importHttp = new HttpClient(nodeCalls, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        if (options.AdminToken != null)
            _http.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", options.AdminToken);
        _paused = options.Paused;
        _costModel = CostModel.Load(options.CostModelPath);
        _adminTokens =
            options.AdminTokensPath == null ? null : AdminTokenFile.Load(options.AdminTokensPath);
        _events = new EventLog(options.RegistryDirectory);
        _registry =
            options.RegistryDirectory == null
                ? null
                : new GatewayRegistry(
                    options.RegistryDirectory,
                    options.Admission!,
                    leaseTtl: options.LeaseTtl,
                    managedDeployment: GatewayRegistry.ReadManagedDeployment(),
                    gatewayHost: Environment.GetEnvironmentVariable("CLUSTER_GATEWAY_HOST")
                        is { Length: > 0 } gatewayHost
                        ? gatewayHost
                        : null
                );
        // SE-2094: a Gateway started over running nodes (an update by quick reconnect) must be able to run next to them.
        if (_registry?.AdoptionRefusal() is { } refusal)
            throw new InvalidOperationException(
                "This Gateway build cannot take over the running nodes: " + refusal
            );
        // SE-2199: regionLink.rttMs from the deployment (hosts file or managed spec, through the relays file) is the
        // handover config value every RTT-aware timeout reads, on the nodes and here (LinkRoundTrip).
        if (
            _registry != null
            && options.RegionPolicy?.RegionLinkRttMs is int rttMs
            && (
                !_registry
                    .HandoverConfig()
                    .Values.TryGetValue("regionLink.rttMs", out string? current)
                || current != rttMs.ToString(CultureInfo.InvariantCulture)
            )
        )
            _registry.SetHandoverConfig(
                new Dictionary<string, string?>
                {
                    ["regionLink.rttMs"] = rttMs.ToString(CultureInfo.InvariantCulture),
                }
            );
        // SE-2104: started by a Gateway swap; frozen before any node link can bring a frame.
        ResumeGatewaySwap();
        if (_registry != null)
        {
            _registry.EventSink = (type, target, data) =>
            {
                _events.Append(type, target: target, data: data);
                // Invoked inside the registry lock: only queue the reaction (T-0244).
                if (
                    type == "node.dead"
                    && data != null
                    && data.TryGetValue("endpoint", out string? endpoint)
                )
                    ThreadPool.QueueUserWorkItem(_ => OnRegistryNodeDead(target, endpoint));
            };
            // T-0321 P4: lease hold for remote nodes inside the configured network windows (off unless configured).
            _registry.LeaseHold = NetworkWindows.FromEnvironment();
            // SE-2197: link-loss windows for the region hosts (relay hosts, CLUSTER_REGION_LINK_HOSTS).
            _registry.RegionLinkHosts = GatewayRegistry.RegionLinkHostsFrom(options.RegionRelays);
            // SE-2931: rotation keeps a node's place in its region by the region tier's own lookup.
            _registry.NodeRegion = RegionOfNode;
            // SE-2943: a saved body loads in its player's region.
            _registry.ClientRegion = id =>
                IngressRegionOf(id) ?? PlayerRegionsStore.HomeOf(id, _options.Region);
            // SE-2235: a source held for an unreachable target waits at least the longest region link hold.
            if (_registry.RegionLinkHosts.Count != 0)
                HeldSourceFloor = TimeSpan.FromSeconds(
                    Math.Max(HeldSourceFloor.TotalSeconds, _registry.RegionLinkHosts.Values.Max())
                );
            HeldPartitionChanged = HeldPartitionNotice;
            if (_registry.RegionLinkHosts.Count != 0)
                Console.WriteLine(
                    "Region link loss: "
                        + string.Join(
                            ", ",
                            _registry.RegionLinkHosts.Select(x => $"{x.Key} holds {x.Value:0.#} s")
                        )
                );
            if (_registry.LeaseHold is { } hold)
                Console.WriteLine(
                    $"Network windows: {string.Join(", ", hold.Windows.Select(w => w.Start.ToString(@"hh\:mm") + "-" + w.End.ToString(@"hh\:mm")))} (+{hold.Grace.TotalSeconds:0} s); "
                        + $"leases of nodes not on {hold.GatewayHost} are held inside them"
                );
        }
        _admission = new AdmissionBook(
            AdmissionSettings.Load(options.AdmissionConfig),
            options.RegistryDirectory,
            _registry is null ? null : "cluster:" + _registry.AdminStatus(0).ClusterId,
            PlayerAccessLaunchIntent.FromEnvironment()
        );
        _banStore = BanStore.Open(options.RegistryDirectory);
        // The persisted admin overrides go over the configured bans (#1859).
        _admission.ApplyBanOverrides(_banStore?.Load() ?? BanOverrides.None);
        _artifacts = options.ExportRoot == null ? null : new ArtifactStore(options.ExportRoot);
        _eos =
            options.EosListen == null
                ? null
                : new EosFrontend(options.EosListen, GameVersion.Current);
        // T-0229: with --relay external gateway-rs is the Steam frontend; C# keeps the decisions.
        _steam =
            options.SteamListen == null || options.ExternalRelay
                ? null
                : new SteamFrontend(
                    options.SteamListen,
                    GameVersion.Current,
                    _admission,
                    acceptAllTag: options.DirectFrontend
                )
                {
                    SessionRequested = OpenSteamSession,
                    Received = OnSteamPacket,
                    SessionFailed = (userId, reason) =>
                        CloseSteamSession(userId, "steam-session-failed: " + reason),
                    SessionClosed = userId => CloseSteamSession(userId, "steam-session-closed"),
                    TicketValidated = OnSteamTicket,
                    GroupStatus = OnSteamGroupStatus,
                    Players = ClusterPlayers,
                };
        _front = CreateManager(this);
        // A client re-streaming its whole world view after a cross-node respawn switch can go silent
        // longer than the default 30s (observed ~50s), and a front timeout tears the session down -
        // detaching the new node, which kicks the vanilla player while the oblivious client keeps
        // playing as a zombie. Node links keep the short timeout: WA-death detection depends on it.
        _front.DisconnectTimeout = 120000;
        _back = CreateManager(this);
    }

    public void Run()
    {
        // SE-842: not Stop(), which disconnects the nodes: they stay up for the respawn.
        using PosixSignalRegistration sigterm = PosixSignalRegistration.Create(
            PosixSignal.SIGTERM,
            _ => ExitOnSigterm(_registry)
        );
        if (
            _registry != null
            && _options.SourceControl != null
            && _options.TargetControl != null
            && _options.TargetBackend != null
        )
        {
            try
            {
                ReconcileHandovers().GetAwaiter().GetResult();
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("Startup handover reconciliation failed: " + e.Message);
            }
        }
        if (!_options.ExternalRelay && _options.NetworkStabilizer)
            Console.WriteLine(
                "Network Stabilizer: only gateway-rs (--relay external) runs it; the in-process relay keeps client links plain"
            );
        if (_options.ExternalRelay)
            StartExternalRelay();
        else if (_options.DirectFrontend)
        {
            // The v6 socket has to follow the v4 bind: IPv6Any next to a loopback --listen would put the
            // accept-all frontend on every v6 interface, which is exactly what Security.md §3.6 forbids and
            // what the loopback check in GatewayOptions promises against.
            IPAddress listenV6 = IPAddress.IsLoopback(_options.Listen.Address)
                ? IPAddress.IPv6Loopback
                : IPAddress.IPv6Any;
            if (!_front.Start(_options.Listen.Address, listenV6, _options.Listen.Port))
                throw new InvalidOperationException($"Failed to bind gateway on {_options.Listen}");
            Console.WriteLine(
                "WARNING: the Direct Transport frontend is enabled on "
                    + $"{_options.Listen} with accept-all admission (Security.md §3.6)"
            );
        }
        if (!_options.ExternalRelay)
        {
            if (!_back.Start())
                throw new InvalidOperationException("Failed to start backend UDP socket");
            _steam?.Start();
            _eos?.Start();
        }

        _running = true;
        _frontThread =
            _options.DirectFrontend && !_options.ExternalRelay
                ? StartPollThread("Gateway-Client-Poll", _front)
                : null;
        StartSessionMaintenance();
        if (_registry != null)
            _ = Task.Run(RunLobbyWorker);
        if (_registry != null)
            _ = Task.Run(KeepControlLinksWarm);
        _backThread = _options.ExternalRelay
            ? null
            : StartPollThread("Gateway-Backend-Poll", _back);
        StartControl();
        StartLeaseExpiry();
        StartAutomaticHandover();

        Console.WriteLine(
            $"Gateway listening on {(_options.DirectFrontend ? _options.Listen.ToString() + " (direct)" : "")}"
                + $"{(!SteamEnabled ? "" : (_options.DirectFrontend ? " " : "") + _options.SteamListen + " (steam)")}"
                + $"{(_eos == null ? "" : " " + _options.EosListen + " (eos, login only)")}"
                + $", backend {_options.Backend}"
        );
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            Stop();
        };
        _stop.Wait();
    }

    /// <summary>
    /// SIGTERM is a stop of this process, not of the cluster: commit what the Registry holds and exit
    /// with the status the signal would have given. The restarted Registry recovers as after a crash,
    /// short of nothing it acknowledged. A stuck commit costs that guarantee, never the exit.
    /// </summary>
    internal static void ExitOnSigterm(GatewayRegistry? registry)
    {
        bool committed = registry?.FlushAndHold(SigtermFlushTimeout) ?? true;
        Console.WriteLine(
            committed
                ? "SIGTERM: Registry state committed, exiting"
                : $"WARNING: SIGTERM: Registry state not committed within {SigtermFlushTimeout.TotalSeconds:0} s, exiting without it"
        );
        Environment.Exit(143);
    }

    private static readonly TimeSpan SigtermFlushTimeout = TimeSpan.FromSeconds(5);

    public void Stop()
    {
        _running = false;
        foreach (ClientSession session in _clients.Values)
            session.SessionCancellation.Cancel();
        foreach (HandoverPause pause in _handoverPauses.Values)
            pause.Release.TrySetResult();
        _stop.Set();
        try
        {
            _front.Stop();
        }
        catch { }
        try
        {
            _eos?.Stop();
        }
        catch { }
        try
        {
            _back.Stop();
        }
        catch { }
        // The relays go first: a relay dropped while the node links' events are disposed reached OnRelayLost on a
        // disposed event (ObjectDisposedException on the accept loop thread, self-test teardown).
        try
        {
            _relay?.Dispose();
            _regionSweep?.Dispose();
            _playerRegionTimer?.Dispose();
            _playerRegions?.Save();
            foreach (RelayContext region in _regionRelays)
                region.Server.Dispose();
        }
        catch { }
        foreach (NodeLink link in _nodes.Values)
            link.Connected.Dispose();
        _clients.Clear();
        _nodes.Clear();
        try
        {
            _control?.Stop();
        }
        catch { }
        try
        {
            _steamPublishTimer?.Dispose();
        }
        catch { }
    }

    public void Dispose()
    {
        Stop();
        try
        {
            _frontThread?.Join(500);
        }
        catch { }
        try
        {
            _backThread?.Join(500);
        }
        catch { }
        try
        {
            _controlThread?.Join(500);
        }
        catch { }
        try
        {
            _automaticThread?.Join(500);
        }
        catch { }
        try
        {
            _leaseThread?.Join(500);
        }
        catch { }
        _steam?.Dispose();
        _stop.Dispose();
        _http.Dispose();
        _importHttp.Dispose();
        _registry?.Dispose();
        _events.Dispose();
    }

    private void StartLeaseExpiry()
    {
        if (_registry == null)
            return;
        _leaseThread = new Thread(() =>
        {
            while (_running)
            {
                try
                {
                    _registry.ExpireLeases();
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine("Lease expiry failed: " + e.Message);
                }
                try
                {
                    _registry.CompleteStrandedShutdown();
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine("Stranded shutdown completion failed: " + e.Message);
                }
                // T-0320: node-control lifecycle, drain deadlines and the per-host planner (registry-only, no I/O).
                try
                {
                    _registry.NodeControlPass();
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine("Node control pass failed: " + e.Message);
                }
                RefreshPlayerAdmissions();
                foreach (
                    NodeRegistration node in _registry
                        .Nodes()
                        .Where(node => node.State == NodeState.Active)
                )
                {
                    try
                    {
                        NodeLink link = GetNodeLink(
                            EndpointParser.Parse(
                                node.Endpoint,
                                DirectTransportConstants.DefaultPort
                            )
                        );
                        ConnectBackend(link);
                    }
                    catch (Exception e)
                    {
                        Console.Error.WriteLine("Node-link connect failed: " + e.Message);
                    }
                }
                try
                {
                    RefreshExternalRouting();
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine("Relay routing refresh failed: " + e.Message);
                }
                Thread.Sleep(1000);
            }
        })
        {
            Name = "Gateway-Lease-Expiry",
            IsBackground = true,
        };
        _leaseThread.Start();
    }

    private void StartAutomaticHandover()
    {
        if (_registry == null)
            return;
        _automaticThread = new Thread(RegistryFlushLoop)
        {
            Name = "Gateway-Registry-Flush",
            IsBackground = true,
        };
        _automaticThread.Start();
        StartUnitControl();
    }

    /// <summary>SE-2237: how long the target holds an adopt-ready request for a client that is not ready yet.</summary>
    internal static readonly TimeSpan AdoptReadyWait = TimeSpan.FromSeconds(5);

    /// <summary>A node the automatic loop may move partitions between: registered active regular,
    /// or one side of the configured pair when running without a registry.</summary>
    private sealed record ServedNode(string Node, long Epoch, string Control, IPEndPoint Backend);

    /// <summary>
    /// SE-2221: a node's HttpListener closes a control connection idle for 15 s, and the next call to it opens a new one,
    /// a TCP handshake: a round trip across a region link, which a handover paid on its import or commit (netem 220 ms:
    /// the import reached a remote target 2.5 round trips after it was sent). Every <see cref="KeepWarmInterval"/> the
    /// Gateway asks each node on another host a question that costs it nothing (an unknown transfer's tee status, off
    /// the game thread), so one connection to it stays open.
    /// </summary>
    internal static readonly TimeSpan KeepWarmInterval = TimeSpan.FromSeconds(10);

    private async Task KeepControlLinksWarm()
    {
        while (_running)
        {
            await Task.Delay(KeepWarmInterval);
            ServedNode[] served;
            try
            {
                served = ServedNodes();
            }
            catch (Exception)
            {
                continue;
            }
            await Task.WhenAll(
                served
                    .Where(node => !OnGatewayHost(StripScheme(node.Control)))
                    .Select(async node =>
                    {
                        try
                        {
                            using HttpResponseMessage _ = await _http.GetAsync(
                                ClusterUrl(StripScheme(node.Control), "tee-status")
                                    + "?transferId="
                                    + Guid.NewGuid()
                            );
                        }
                        catch (Exception) { }
                    })
            );
        }
    }

    private ServedNode[] ServedNodes() =>
        _registry != null
            ?
            [
                .. _registry
                    .Nodes()
                    .Where(x =>
                        x.Role == NodeRole.Regular
                        && x.State == NodeState.Active
                        && x.Serving
                        && !x.Spare
                        && x.ControlEndpoint != null
                    )
                    .OrderBy(x => x.Node, StringComparer.Ordinal)
                    .Select(x => new ServedNode(
                        x.Node,
                        x.Epoch,
                        StripScheme(x.ControlEndpoint!),
                        EndpointParser.Parse(x.Endpoint, DirectTransportConstants.DefaultPort)
                    )),
            ]
            :
            [
                new ServedNode("source", 0, _options.SourceControl!, _options.Backend),
                new ServedNode("target", 0, _options.TargetControl!, _options.TargetBackend!),
            ];

    /// <summary>
    /// Marks superseded saves for deletion on the schedule the nodes are already polling for.
    /// Retention itself is unchanged and deliberately conservative - PlanRetention keeps the three
    /// newest saves of EVERY partition (retired ones included), every save pinned by a retained
    /// snapshot, and the full recovery cover of every live partition - so this only ever removes
    /// registrations that no recovery path can reach. Failures are logged and swallowed: a
    /// catalogue that stays too big is a performance problem, but an exception here would take
    /// down the handover loop, which is a correctness one.
    /// </summary>
    private void CollectSaveCatalog()
    {
        if (_registry == null || (DateTime.UtcNow - _lastCatalogGc).TotalSeconds < CatalogGcSeconds)
            return;
        _lastCatalogGc = DateTime.UtcNow;
        try
        {
            DeleteDirective[] deletions = _registry.PlanRetention();
            if (deletions.Length != 0)
                Console.WriteLine(
                    $"Save catalogue GC marked {deletions.Length} superseded save copies for deletion"
                );
            // T-0323: then the rows of stopped nodes that nothing names any more. Takes the registry lock itself, twice,
            // and scans the archive between the two holds without it.
            _registry.ReleaseGoneRows();
        }
        catch (Exception exception)
        {
            Console.WriteLine(
                "WARNING: save catalogue GC did not run this round: "
                    + SecretRedactor.Redact(exception.Message)
            );
        }
    }

    /// <summary>
    /// The Registry's durability flush and save catalogue GC, once a second on a thread of their own: the unit loop
    /// (DirectGateway.UnitControl.cs) talks to nodes over HTTP and can throw for as long as a node is unreachable, and a
    /// durability flush must not be starved by somebody else's network problem (Docs/StateDurability.md).
    /// </summary>
    private void RegistryFlushLoop()
    {
        while (_running)
        {
            try
            {
                if (_registry?.FlushDue == true)
                    _registry.Flush();
                CollectSaveCatalog();
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("Registry flush failed: " + e.Message);
                if (PassLogDue(_passFailureLogged, "flush|" + e.Message, DateTime.UtcNow))
                    Console.Error.WriteLine("Registry flush failure detail: " + DescribeFailure(e));
            }
            Thread.Sleep(1000);
        }
    }

    // T-0373: what the automatic pass last logged about an item it skipped, and about its own failures. Touched by
    // the automatic handover loop only.
    private readonly Dictionary<string, DateTime> _passFailureLogged = new();
    internal const double PassFailureLogSeconds = 60;

    /// <summary>T-0373: whether <paramref name="key"/> is due a log line: not logged within <see cref="PassFailureLogSeconds"/>.</summary>
    internal static bool PassLogDue(Dictionary<string, DateTime> logged, string key, DateTime now)
    {
        if (
            logged.TryGetValue(key, out DateTime last)
            && (now - last).TotalSeconds < PassFailureLogSeconds
        )
            return false;
        // Bounded: messages can carry ids, so the distinct keys of a long run are swept once they are stale.
        if (logged.Count >= 256)
            foreach (
                string stale in logged
                    .Where(x => (now - x.Value).TotalSeconds >= PassFailureLogSeconds)
                    .Select(x => x.Key)
                    .ToArray()
            )
                logged.Remove(stale);
        logged[key] = now;
        return true;
    }

    /// <summary>T-0373: an exception as type, message and the first stack frame inside this assembly.</summary>
    internal static string DescribeFailure(Exception e)
    {
        string? frame = e
            .StackTrace?.Split('\n')
            .Select(line => line.Trim())
            .FirstOrDefault(line =>
                line.StartsWith("at ClusterRegistry.", StringComparison.Ordinal)
            );
        return $"{e.GetType().FullName}: {SecretRedactor.Redact(e.Message)}; first frame: {frame ?? "none of ours"}";
    }

    private string? _missingReports;

    /// <summary>
    /// T-0296 r4: the partition reports of one automatic pass. The loop asked every serving node in turn and the first
    /// one that did not answer (connection refused while its row is still Active, or /partitions waiting more than the
    /// 10 s timeout for a stalled game thread: the node answers it ON the game thread) threw out of the whole pass:
    /// no offline wake, no co-location, no drain catch-up for ANY node until it answered or its row left the serving
    /// set (live 2026-09-30 20:27:45-20:31:01: 44 passes in a row, "Connection refused"). A node that fails at the
    /// transport is listed in <paramref name="silent"/> and the pass goes on with the others; anything else (a
    /// malformed report) still fails the pass.
    ///
    /// SE-2512: the pass holds <see cref="_rotation"/> while it collects, so a forced handover, a pull demand or a
    /// close waited behind a stalled node's 10 s (0.3.66/0.3.67 P2-HND-DIES-ROLLBACK: rotation_wait source=forced
    /// ms=9851 and 9844, the body's 5 s countdown long over by the capture). The nodes are asked in parallel and
    /// each answer has <see cref="PartitionReportTimeout"/>, so the semaphore is held for the slowest answer up to that
    /// bound, not for the sum of every node's wait.
    /// </summary>
    internal static (T Node, PartitionReport Report)[] CollectReports<T>(
        IEnumerable<T> served,
        Func<T, PartitionReport> fetch,
        List<(T Node, string Error)> silent
    )
    {
        T[] nodes = [.. served];
        Task<PartitionReport>[] fetches = [.. nodes.Select(node => Task.Run(() => fetch(node)))];
        List<(T, PartitionReport)> reports = [];
        for (int i = 0; i < nodes.Length; i++)
        {
            T node = nodes[i];
            try
            {
                reports.Add((node, fetches[i].GetAwaiter().GetResult()));
            }
            catch (Exception exception)
                when (exception is HttpRequestException or OperationCanceledException or IOException
                )
            {
                silent.Add((node, SecretRedactor.Redact(exception.Message)));
            }
        }
        return [.. reports];
    }

    /// <summary>Why a pass with silent nodes plans no rebalance, or null for a full pass. Loads and components of a
    /// silent node are unknown, and a plan made without them is the half-loaded-data plan the recovery pause exists for.</summary>
    internal static string? MissingReportPause(IReadOnlyCollection<string> silent) =>
        silent.Count == 0
            ? null
            : "no partition report from " + string.Join(", ", silent.Order(StringComparer.Ordinal));

    /// <summary>
    /// SE-2512: how long the automatic pass waits for one node's partition report before it counts the node as silent
    /// for that pass (<see cref="CollectReports"/>). The node answers on its game thread, so this is a game-thread stall
    /// bound, not a network one: a region node 300 ms away answers in well under a second. CLUSTER_PARTITION_REPORT_
    /// TIMEOUT_SECONDS, default 3 s; at most 10 s, the HttpClient timeout (<see cref="NodeCallTimeout"/>, which is
    /// declared further down and so not yet initialized here).
    /// </summary>
    internal static readonly TimeSpan PartitionReportTimeout = TimeSpan.FromSeconds(
        Math.Min(
            10,
            double.TryParse(
                Environment.GetEnvironmentVariable("CLUSTER_PARTITION_REPORT_TIMEOUT_SECONDS"),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out double seconds
            )
            && seconds > 0
                ? seconds
                : 3
        )
    );

    private PartitionReport GetPartitions(string endpoint)
    {
        using CancellationTokenSource timeout = new(PartitionReportTimeout);
        string json;
        try
        {
            json = _http
                .GetStringAsync(ClusterUrl(endpoint, "partitions"), timeout.Token)
                .GetAwaiter()
                .GetResult();
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TaskCanceledException(
                $"no partition report within {PartitionReportTimeout.TotalSeconds:0.#} s"
            );
        }
        return JsonSerializer.Deserialize<PartitionReport>(json)
            ?? throw new InvalidDataException("Empty partition report from " + endpoint);
    }

    private static double SphereGap(PartitionSphere a, PartitionSphere b)
    {
        double x = a.X - b.X;
        double y = a.Y - b.Y;
        double z = a.Z - b.Z;
        return Math.Sqrt(x * x + y * y + z * z) - a.Radius - b.Radius;
    }

    internal readonly record struct Move(
        PartitionInfo Moving,
        bool ToTarget,
        double Gap,
        double RawGap,
        bool HomeIsTarget,
        int ComponentSize,
        string Reason,
        string Why = "",
        ulong[]? Blocked = null,
        ulong[]? Retry = null,
        int Clients = 0
    );

    /// <summary>
    /// A target-side import refusal with its body preserved: when the Partitioning §6.10 round-trip gate
    /// aborted the import, the body carries the residual signature the registry needs to count
    /// consecutive same-signature aborts toward HandoverBlocked (Orchestration §3.3).
    /// </summary>
    internal sealed class HandoverImportException : Exception
    {
        public HandoverImportException(ulong partition, int status, string body)
            : base($"Import of partition {partition} failed with HTTP {status}: {FirstLine(body)}")
        {
            Partition = partition;
            Signature = System.Text.RegularExpressions.Regex.Match(
                body,
                "residual-signature=([0-9a-f]+)"
            )
                is { Success: true } match
                ? match.Groups[1].Value
                : null;
            Reason = FirstLine(body);
            Entities = System.Text.RegularExpressions.Regex.Match(
                body,
                "residual-entities=([0-9,]+)"
            )
                is { Success: true } entities
                ?
                [
                    .. entities
                        .Groups[1]
                        .Value.Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Select(long.Parse),
                ]
                : null;
        }

        public ulong Partition { get; }
        public string? Signature { get; }

        /// <summary>SE-1134: the top-level entities holding the residuals, from a node that names them.</summary>
        public long[]? Entities { get; }
        public string Reason { get; }

        internal static string FirstLine(string body)
        {
            string line = body.Split('\n', 2)[0].Trim();
            return line.Length <= 200 ? line : line[..200];
        }
    }

    /// <summary>
    /// How long a registry client route may outvote a node report that says the partition
    /// has no clients. Covers the switch-settling window it was written for; past it the
    /// report wins. Override with CLUSTER_ROUTE_OVER_REPORT_GRACE_SECONDS.
    /// </summary>
    private static readonly TimeSpan RouteOverReportGrace = TimeSpan.FromSeconds(
        int.TryParse(
            Environment.GetEnvironmentVariable("CLUSTER_ROUTE_OVER_REPORT_GRACE_SECONDS"),
            out int graceSeconds
        )
        && graceSeconds > 0
            ? graceSeconds
            : 120
    );

    /// <summary>
    /// When each partition's route first disagreed with every node report. Written by the
    /// automatic-handover loop and read by FencedClientlessHandover, which also runs on the
    /// control thread when the rotator drives a handover - hence concurrent.
    /// </summary>
    private readonly ConcurrentDictionary<ulong, DateTimeOffset> _routeContradictedSince = new();

    /// <summary>
    /// How long a connected session may sit on one node while the registry routes its client to a
    /// partition another node owns before the gateway forces a reconnect. A fenced handover or a
    /// respawn switch moves the session and the route within one transfer (sub-second), so the
    /// only way the two stay apart is a partition that left its node WITHOUT its clients: a
    /// lease-expiry recovery (w29 2026-09-08 04:46, T-0080: node-2 discarded 29115, node-4
    /// recovered it, Pilot-002 and Pilot-010 stayed on node-2 with no character for 8 minutes
    /// until the harness recycled them), or the 120 s route-over-report override moving a
    /// partition on the node's word. The rejoin resolves through the client route / character
    /// home to the node that has the body. Override with CLUSTER_SESSION_AWAY_GRACE_SECONDS.
    /// </summary>
    private static readonly TimeSpan SessionAwayGrace = TimeSpan.FromSeconds(
        int.TryParse(
            Environment.GetEnvironmentVariable("CLUSTER_SESSION_AWAY_GRACE_SECONDS"),
            out int awaySeconds
        )
        && awaySeconds > 0
            ? awaySeconds
            : 30
    );

    internal readonly record struct SessionPlacement(
        ulong Client,
        string? SessionNode,
        ulong Partition,
        string? OwnerNode,
        bool OwnerRecovering,
        bool Switching
    );

    /// <summary>
    /// Which connected clients have sat, for at least <paramref name="grace"/>, on a node other
    /// than the one that owns the partition the registry routes them to. A session mid-switch, a
    /// session whose backend is not a registered node, an unowned or still-recovering partition
    /// all count as "not away" - there is nothing to reconnect to yet, or the mismatch is the
    /// switch itself. Mutates <paramref name="awaySince"/> exactly like RoutedClientBearing
    /// mutates its map: dates the first disagreement, forgets clients that agree again or are gone.
    /// </summary>
    internal static List<(
        ulong Client,
        ulong Partition,
        string OwnerNode,
        string SessionNode,
        double Seconds
    )> SessionsAwayFromBody(
        IReadOnlyCollection<SessionPlacement> placements,
        IDictionary<ulong, DateTimeOffset> awaySince,
        DateTimeOffset now,
        TimeSpan grace
    )
    {
        List<(ulong, ulong, string, string, double)> due = [];
        HashSet<ulong> seen = [];
        foreach (SessionPlacement each in placements)
        {
            seen.Add(each.Client);
            bool away =
                !each.Switching
                && each.SessionNode != null
                && each.OwnerNode != null
                && !each.OwnerRecovering
                && !string.Equals(each.SessionNode, each.OwnerNode, StringComparison.Ordinal);
            if (!away)
            {
                awaySince.Remove(each.Client);
                continue;
            }
            if (!awaySince.TryGetValue(each.Client, out DateTimeOffset since))
                awaySince[each.Client] = since = now;
            if (now - since >= grace)
                due.Add(
                    (
                        each.Client,
                        each.Partition,
                        each.OwnerNode!,
                        each.SessionNode!,
                        (now - since).TotalSeconds
                    )
                );
        }
        foreach (ulong client in awaySince.Keys.Where(x => !seen.Contains(x)).ToArray())
            awaySince.Remove(client);
        return due;
    }

    /// <summary>
    /// True once a client route to this partition has been contradicted by every node
    /// report for longer than <see cref="RouteOverReportGrace"/>: the owning node has said
    /// "no client on this partition" for the whole window, so the route is stale and must
    /// stop blocking disposal. A missing entry means no scheduler pass has observed the
    /// disagreement yet - the conservative case, so the pin stands.
    /// </summary>
    /// <summary>
    /// SE-1553: whether a connected client routed to a partition still refuses its release. Not for a Closed node:
    /// it releases a partition only after its drain registered the Final and unloaded it, and the registry routes
    /// no join to a Closed node, so the routed client cannot be served there. Refusing kept the partition on the
    /// closed node for the whole <see cref="RouteOverReportGrace"/> while the client it was kept for could not join
    /// (octahedron 2026-11-14 19:11 and 20:11 CET, 117 refusals for one client). Released, recovery loads the Final
    /// on a serving node and the client's route resolves there.
    /// </summary>
    internal static bool ReleaseRoutePinApplies(bool pinStale, NodeState? releasingNode) =>
        !pinStale && releasingNode != NodeState.Closed;

    private bool RoutePinStale(ulong partition) =>
        _routeContradictedSince.TryGetValue(partition, out DateTimeOffset since)
        && DateTimeOffset.UtcNow - since >= RouteOverReportGrace;

    /// <summary>
    /// Clients with a pending §7.4 directed move (teleport/admin move): their side of a co-location
    /// encounter moves regardless of §7.5 price. Registered by the node's teleport handler, consumed
    /// when the client's switch lands, expired if no encounter ever materializes.
    /// </summary>
    private readonly Dictionary<ulong, DateTimeOffset> _teleportIntents = new();

    /// <summary>
    /// The §6.4 join hold: a client whose body sits in a mid-drain (unowned-but-recoverable)
    /// partition gets a transient refusal instead of a default-backend admission - which would
    /// spawn a fresh body seconds before the drain Final imports the real one, forking the
    /// player into a duplicate. The retry lands after the auto-claim. 30 s bounds the hold, so
    /// an unrecoverable home degrades to the old default-backend behaviour, never a lockout.
    /// </summary>
    private readonly ConcurrentDictionary<ulong, DateTimeOffset> _homeRecoveryWaits = new();

    private bool JoinHeldForHomeRecovery(ulong clientId)
    {
        if (_registry == null || !_registry.PendingHomeRecovery(clientId))
        {
            _homeRecoveryWaits.TryRemove(clientId, out _);
            return false;
        }
        DateTimeOffset first = _homeRecoveryWaits.GetOrAdd(clientId, _ => DateTimeOffset.UtcNow);
        // T-0193: a home in an offline partition is a directed load in flight (PendingHomeRecovery asked
        // for it); a big base can take longer than a drain's re-home to come up, so it gets the longer hold.
        TimeSpan hold = _registry.HomeOffline(clientId)
            ? TimeSpan.FromSeconds(120)
            : TimeSpan.FromSeconds(30);
        if (DateTimeOffset.UtcNow - first >= hold)
            return false;
        Console.WriteLine($"Join of client {clientId} deferred: its character home is recovering");
        return true;
    }

    /// <summary>SE-2199: what keeps a node rotation in flight ("node-2 closed", "node-3 settling"), or null when none
    /// is.</summary>
    private string? RotationCause() =>
        _registry?.RotationCause(TimeSpan.FromSeconds(RotationSettlingSeconds));

    /// <summary>
    /// A join the registry could not route YET, kept until it can be answered properly (T-0197).
    /// The deadline travels with the request so a retry that is still transient does not start the
    /// clock again - otherwise a partition that stays recovering holds the request forever.
    /// </summary>
    private sealed record HeldJoin(
        IJoinRequest Request,
        ulong ClientId,
        string? AssertedName,
        DateTimeOffset Deadline,
        string Reason
    );

    /// <summary>Joins held for a transient registry state. Touched only from the frontend poll
    /// thread and from OnConnectionRequest, which runs on it, so the lock guards the retry drain
    /// against nothing more than a future caller; it costs an uncontended lock per second.</summary>
    private readonly List<HeldJoin> _heldJoins = [];

    /// <summary>Next tick at which the poll thread sweeps <see cref="_heldJoins"/>; frontend poll
    /// thread only, so it needs no synchronisation.</summary>
    private long _heldJoinsNextSweep;

    /// <summary>
    /// How long a join may be held before the refusal becomes terminal after all. CLUSTER_JOIN_HOLD,
    /// seconds, default 120 (T-0298, Viktor 2026-10-01: was 20). A Steam login in the ~40 s after a restart
    /// waits for the nodes AND its offline home's load; at 20 s gateway-rs refused it, the client's login went
    /// with the expired session and the player had to join again (r34 21:29:56). 120 s matches the offline-home
    /// window of JoinHeldForHomeRecovery. The earlier reasoning for 20: measured recoveries complete in 1-16 s on this cluster (T-0197's
    /// passing runs: 6 s and 39 s, the 39 s one being a client that retried by itself), and the
    /// client's own connect attempts run out on the same order, so a longer hold would answer a
    /// request nobody is listening for any more. Zero restores the old terminal behaviour.
    /// </summary>
    private static readonly TimeSpan JoinHold = ParseJoinHold();

    private static TimeSpan ParseJoinHold()
    {
        string? raw = Environment.GetEnvironmentVariable("CLUSTER_JOIN_HOLD");
        return
            double.TryParse(
                raw,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out double seconds
            )
            && seconds >= 0
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.FromSeconds(120);
    }

    public void OnConnectionRequest(ConnectionRequest request) =>
        OnConnectionRequest(new LiteNetLibJoinRequest(request), null, null);

    /// <summary>
    /// <paramref name="decoded"/> carries the identity a HELD request already decoded, and passing it
    /// is not an optimisation - it is the difference between the hold working and the hold being a
    /// rejection with a comment on it.
    ///
    /// T-0197: ConnectionRequest.Data is a NetDataReader and TryDecodeHandshake CONSUMES it
    /// (GetString, GetULong, TryGetString each advance the position). The retry path re-enters this
    /// method with the SAME ConnectionRequest, so the second decode sees AvailableBytes == 0, returns
    /// false, and the request is refused as a bad handshake - one second after the hold was placed,
    /// by the very sweep that exists to answer it. That is what "the held join was never answered"
    /// actually was: it WAS answered, with a reject, on the first sweep. Measured 2026-09-21
    /// (bench 20260921-152113Z): "Holding join for client ..." and "Rejected 127.0.0.1:54627: bad
    /// Direct Transport handshake" in the same second, with a base rate of that line of ZERO across
    /// eleven other bench runs and the whole live-cluster gateway log.
    ///
    /// The single-flight check and the admission test ARE still the right questions on a retry. Only
    /// the decode is one the reader can answer exactly once.
    /// </summary>
    private void OnConnectionRequest(
        IJoinRequest request,
        DateTimeOffset? holdUntil,
        (ulong ClientId, string? AssertedName)? decoded
    )
    {
        ClientSession? session = null;
        try
        {
            if (JoiningClosed)
            {
                request.Reject();
                return;
            }
            ulong clientId;
            string? assertedName;
            if (decoded is { } already)
            {
                (clientId, assertedName) = already;
            }
            else if (
                request.Data == null
                || !DirectTransportCodec.TryDecodeHandshake(
                    request.Data,
                    out clientId,
                    out assertedName
                )
            )
            {
                Console.Error.WriteLine(
                    $"Rejected {request.RemoteEndPoint}: bad Direct Transport handshake"
                );
                request.Reject();
                return;
            }

            if (clientId == DirectTransportCodec.NodeLinkId)
            {
                Console.Error.WriteLine(
                    $"Rejected reserved client {clientId} from {request.RemoteEndPoint}"
                );
                request.Reject();
                return;
            }
            // Gateway.md §7.1: at most one live session AND at most one in-flight join per identity. The
            // second connect is refused - never both proceeding - because every node-side path that
            // "spawns if no character is found" races its own retries, and the Phase 3 flight's duplicate
            // characters were that race resolving twice. A session that exists but has not finished
            // attaching is still in the map, so the same check covers the in-flight case.
            if (_clients.TryGetValue(clientId, out ClientSession? existing))
            {
                // SE-2197: a player who joins through another relay has left the old one: after a long region link
                // cut the old relay's session lived on until its own peer timeout (2 min) and refused every join
                // through the main relay. It ends now and this join is accepted. A move between nodes
                // (SwitchingBackend) is left alone, and a second join through the same relay is refused as before.
                if (
                    request.Relay is { } through
                    && (existing.Relay ?? _mainRelay) is { } previous
                    && !ReferenceEquals(through, previous)
                    && !existing.SwitchingBackend
                    && existing.DisconnectReason == null
                )
                {
                    Console.WriteLine(
                        $"Ending client {clientId}'s session through relay {RelayName(previous)}: the player joins again "
                            + $"through relay {RelayName(through)} (SE-2197)"
                    );
                    ForceReconnect(existing, "rejoined-through-another-relay");
                    // Its relay may never answer for a client that left it: the session goes now, and this join
                    // goes on.
                    RemoveDeadSession(existing, "the player joined again through another relay");
                }
            }
            if (_clients.TryGetValue(clientId, out existing))
            {
                Interlocked.Increment(ref _singleFlightRefusals);
                Console.Error.WriteLine(
                    $"Refused second join for identity {clientId} from {request.RemoteEndPoint}: "
                        + $"single-flight (existing session on {existing.BackendEndpoint}, switching={existing.SwitchingBackend})"
                );
                request.Reject();
                return;
            }

            string joinRegion = request.Region ?? _options.Region;
            int players = ClusterPlayers().Count,
                held = ReservedForOthers(clientId, joinRegion);
            var refusal = _admission.Reject(
                clientId,
                clientId,
                players,
                _clients.ContainsKey(clientId),
                isProfiling: false,
                reservedForOthers: held
            );
            if (refusal == JoinResult.ServerFull)
                LogReserveRefusal(clientId, joinRegion, players, held);
            bool accessPending = refusal == JoinResult.NotInGroup;
            if (refusal != null && !accessPending)
            {
                Console.Error.WriteLine($"Rejected Direct Transport client {clientId}: {refusal}");
                request.Reject();
                return;
            }
            if (!accessPending && JoinHeldForHomeRecovery(clientId))
            {
                // T-0197, the same correction one level up: this hold was ALSO implemented as a
                // reject, on the assumption that the client comes back. The measurement says it
                // makes one attempt and stops, so a deferral delivered as a refusal is a lockout
                // with a comment on it. Hold the request and answer it when the home is claimed.
                HoldJoin(
                    request,
                    clientId,
                    assertedName,
                    "character home partition is recovering",
                    holdUntil
                );
                return;
            }
            ClientRoute? route;
            try
            {
                route = accessPending ? null : _registry?.ResolveClientRoute(clientId);
            }
            catch (RegistryBusyException busy)
            {
                // T-0197: NOT YET, rather than no. The registry now says which of the eight
                // unroutable states it found, and this one is a state the cluster is actively
                // leaving - a partition mid-recovery, a lapsed lease being re-homed, a node that
                // has registered but is not serving yet. Rejecting here is what locked a player
                // out for the rest of the run: the client makes ONE attempt about five seconds
                // after its node dies, and a reject is terminal. Hold the request instead and
                // answer it from the poll thread once the registry can route it.
                HoldJoin(request, clientId, assertedName, busy.Message, holdUntil);
                return;
            }
            IPEndPoint backend =
                route == null
                    ? UnroutedBackend()
                    : EndpointParser.Parse(route.Endpoint, DirectTransportConstants.DefaultPort);
            session = new ClientSession(clientId, backend, route)
            {
                IngressRegion = request.Region ?? _options.Region,
                // The Direct Transport frontend binds the identity from the handshake's asserted id
                // (Security.md §3.6 test-accept-all); only the ticket step is bypassed. The name is
                // asserted the same way - without it the player is named after the id, which is what
                // every headless client showed up as in chat and the player list.
                Credential = accessPending
                    ? null
                    : new ClientCredential(
                        DirectTransportService,
                        clientId,
                        clientId,
                        assertedName ?? clientId.ToString(),
                        _admission.IsAdmin(clientId)
                    ),
                AssertedName = assertedName,
                AssertedServiceName = DirectTransportService,
                RouteDeferred = accessPending ? "waiting for player access" : null,
            };
            if (!_clients.TryAdd(clientId, session))
            {
                request.Reject();
                return;
            }
            session.Client = request.Accept(session);
            if (session.Client == null)
            {
                Console.Error.WriteLine(
                    $"Dropped the join of client {clientId} from {request.RemoteEndPoint}: no new connection to bind it to; its next attempt joins afresh"
                );
                RemoveSession(session);
                return;
            }
            Console.WriteLine($"Accepted client {clientId} from {request.RemoteEndPoint}");
            if (accessPending)
            {
                BeginPlayerAccessGrace(session);
                return;
            }
            if (route != null)
                Console.WriteLine(
                    $"Resolved client {clientId} partition {route.Partition} to {route.Node} epoch {route.Epoch} at {backend}"
                );
            if (!RelayPaused && (_registry == null || _registry.WorldAuthority().Generation <= 0))
                Attach(session, GetNodeLink(session.BackendEndpoint));
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("Connection request failed: " + e);
            if (session?.Client != null)
                session.Client.Disconnect();
            else
                request.Reject();
            // #1221: also a session that threw between TryAdd and the accept, or single-flight refuses the identity for good.
            if (session != null)
                RemoveSession(session);
        }
    }

    public void OnPeerConnected(NetPeer peer)
    {
        NodeLink? link = peer.Tag as NodeLink;
        if (link == null && _nodes.TryGetValue((IPEndPoint)peer, out link))
            peer.Tag = link;
        if (link != null)
        {
            lock (link.Sync)
            {
                if (link.Peer != null && !ReferenceEquals(peer, link.Peer))
                    return;
                link.Peer = peer;
                link.ConnectedAt = link.LastActivity = DateTimeOffset.UtcNow;
                link.DisconnectedAt = null;
                link.LastDisconnectReason = null;
                link.Connected.Set();
                Console.WriteLine($"Connected node link {link.Endpoint}");
            }
            OnLinkConnected(link);
        }
    }

    /// <summary>A node link came up: re-attach its clients. Shared by the in-process and the external relay.</summary>
    private void OnLinkConnected(NodeLink link)
    {
        SendStaleTargetDetaches(link);
        foreach (ClientSession session in link.Clients.Values)
        {
            SendAttach(link, session);
            if (!session.SwitchingBackend)
                FlushClientBacklog(session);
        }
    }

    public void OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
    {
        if (peer.Tag is ClientSession session)
        {
            Console.WriteLine($"Client {session.ClientId} disconnected: {disconnectInfo.Reason}");
            RemoveSession(session);
        }
        else
        {
            NodeLink? link = peer.Tag as NodeLink;
            if (link == null && _nodes.TryGetValue((IPEndPoint)peer, out link))
                peer.Tag = link;
            if (link == null)
                return;
            lock (link.Sync)
            {
                if (!ReferenceEquals(peer, link.Peer))
                    return;
                link.Peer = null;
                link.Connected.Reset();
            }
            OnLinkDisconnected(link, disconnectInfo.Reason.ToString());
        }
    }

    /// <summary>A node link went down: release its clients' attach/detach waits and move its settled
    /// clients off it. Shared by the in-process and the external relay.</summary>
    private void OnLinkDisconnected(NodeLink link, string reason)
    {
        Console.WriteLine($"Node link {link.Endpoint} disconnected: {reason}");
        link.DisconnectedAt = DateTimeOffset.UtcNow;
        link.LastDisconnectReason = reason;
        // SE-2197: a node of a region host may come back inside its link-loss window; its clients wait for it.
        TimeSpan? hold = LinkLossHoldAt(link.Endpoint);
        foreach (ClientSession attached in link.Clients.Values)
        {
            // SE-2194: a region relay's client rides that relay's own link to the node, not this one.
            if (attached.Relay is { IsMain: false })
                continue;
            lock (attached.RelayLock)
            {
                bool attachChanged =
                    ReferenceEquals(attached.AttachedLink, link)
                    || ReferenceEquals(attached.AttachingLink, link);
                if (ReferenceEquals(attached.AttachedLink, link))
                    attached.AttachedLink = null;
                if (ReferenceEquals(attached.AttachingLink, link))
                    attached.AttachingLink = null;
                bool detachChanged = ReferenceEquals(attached.DetachingLink, link);
                if (detachChanged)
                    attached.DetachingLink = null;
                if (attachChanged)
                    attached.AttachCompleted.Set();
                if (detachChanged)
                    attached.DetachCompleted.Set();
            }
            if (ReferenceEquals(attached.Link, link) && !attached.SwitchingBackend)
            {
                if (hold is { } window)
                    HoldForLinkLoss(attached, link, window);
                else
                    ForceReconnect(attached, "node-link-lost");
            }
        }
    }

    /// <summary>Self-test hook: stands in for the Registry's link-loss hold of a node endpoint.</summary>
    internal static Func<string, TimeSpan?>? LinkLossHoldForTest;

    private TimeSpan? LinkLossHoldAt(IPEndPoint endpoint) =>
        LinkLossHoldForTest != null
            ? LinkLossHoldForTest(endpoint.ToString())
            : _registry?.LinkLossHoldAt(endpoint.ToString());

    private void HoldForLinkLoss(ClientSession session, NodeLink link, TimeSpan hold) =>
        HoldForLinkLoss(
            session,
            link,
            hold,
            "node link " + link.Endpoint,
            () => link.IsConnected,
            () => LinkLossHoldAt(link.Endpoint) != null,
            "node-link-lost"
        );

    /// <summary>
    /// SE-2197: the client of a link that crossed a cut to a region host stalls instead of reconnecting. The link's
    /// return re-attaches it (<see cref="OnLinkConnected"/>, or the region relay's link-up); the window run out (the
    /// node declared Dead, the host lost) or the hold plus two minutes gone without the link reconnects it as a lost
    /// link does.
    /// </summary>
    private void HoldForLinkLoss(
        ClientSession session,
        NodeLink link,
        TimeSpan hold,
        string what,
        Func<bool> up,
        Func<bool> held,
        string reason
    )
    {
        Console.WriteLine(
            $"Holding client {session.ClientId} for {what}: a region host link, up to its "
                + $"{hold.TotalSeconds:0} s link-loss window (SE-2197)"
        );
        DateTimeOffset deadline = DateTimeOffset.UtcNow + hold + TimeSpan.FromMinutes(2);
        // SE-2199 (real-client case 4b on package v): the hold is a deliberate one, so the client's backlog is exempt from
        // its 10 s age bound, as in a switch; the hold's own deadline bounds it. Without this the relay ended the held
        // session with client-backlog-overflow 10 s into a 60 s window.
        int holdId = Interlocked.Increment(ref session.LinkLossHoldId);
        session.LinkLossHeld = true;
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1));
                    if (session.DisconnectReason != null || !ReferenceEquals(session.Link, link))
                        return;
                    if (up())
                    {
                        Console.WriteLine(
                            $"Client {session.ClientId} kept: {what} is back (SE-2197)"
                        );
                        return;
                    }
                    if (DateTimeOffset.UtcNow > deadline || !held())
                    {
                        ForceReconnect(session, reason);
                        return;
                    }
                }
            }
            finally
            {
                if (Volatile.Read(ref session.LinkLossHoldId) == holdId)
                    session.LinkLossHeld = false;
            }
        });
    }

    public void OnNetworkReceive(
        NetPeer peer,
        NetPacketReader reader,
        byte channel,
        DeliveryMethod deliveryMethod
    )
    {
        long started = Stopwatch.GetTimestamp();
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        try
        {
            byte[] wirePayload = reader.GetRemainingBytes();

            if (
                peer.Tag is ClientSession session
                && session.Client is DirectClientChannel direct
                && ReferenceEquals(peer, direct.Peer)
            )
                OnClientPacket(
                    session,
                    DirectTransportCodec.DecodePacket(session.ClientId, wirePayload, deliveryMethod)
                );
            else if (peer.Tag is NodeLink link && ReferenceEquals(peer, link.Peer))
            {
                link.LastActivity = DateTimeOffset.UtcNow;
                Interlocked.Increment(ref _nodePackets);
                Interlocked.Add(ref _nodeBytes, wirePayload.Length);
                NodeLinkPacket envelope = DirectTransportCodec.DecodeNodeLink(
                    wirePayload,
                    deliveryMethod
                );
                if (envelope.Kind == NodeLinkMessage.Plugin)
                {
                    RoutePluginMessage(link, envelope.Payload);
                    return;
                }
                if (envelope.Kind == NodeLinkMessage.Global)
                {
                    RouteGlobalMessage(link, envelope.Payload);
                    return;
                }
                if (!_clients.TryGetValue(envelope.ClientId, out ClientSession? target))
                    return;
                if (StaleTargetAck(link, envelope.ClientId, envelope.Kind))
                    return;
                lock (target.RelayLock)
                {
                    if (!ReferenceEquals(target.Link, link))
                        return;
                    if (
                        envelope.Kind
                        is NodeLinkMessage.AttachAck
                            or NodeLinkMessage.DetachAck
                            or NodeLinkMessage.Detach
                    )
                    {
                        OnNodeControl(target, link, envelope.Kind);
                        return;
                    }
                    if (envelope.Kind != NodeLinkMessage.Relay)
                        return;
                    target.LastNodeActivity = DateTimeOffset.UtcNow;
                    GatewayPacket packet = new(
                        envelope.ClientId,
                        envelope.Channel,
                        envelope.Payload,
                        envelope.Delivery
                    );
                    if (!ShouldRelayServerPacket(target, packet))
                        return;
                    if (
                        ReferenceEquals(target.ValidationLink, link)
                        && DirectTransportCodec.TryGetGameMessageId(packet, out byte targetMessage)
                        && targetMessage == 7
                    )
                    {
                        target.TargetServerPacketSeen = true;
                        CompleteTargetReadiness(target);
                    }
                    if (target.BufferServerPackets)
                    {
                        if (!target.ServerBacklog.TryEnqueue(packet))
                            ForceReconnect(
                                target,
                                "server-backlog-overflow (" + target.ServerBacklog.Describe() + ")"
                            );
                    }
                    else
                        SendToClient(target, packet);
                }
            }
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("Receive failed: " + e);
            if (e is InvalidDataException && peer.Tag is NodeLink)
                peer.Disconnect();
        }
        finally
        {
            Interlocked.Add(ref _relayTicks, Stopwatch.GetTimestamp() - started);
            Interlocked.Add(
                ref _relayAllocations,
                GC.GetAllocatedBytesForCurrentThread() - allocated
            );
        }
    }

    /// <summary>
    /// A node's AttachAck, DetachAck or Detach about <paramref name="target"/>, which the caller has
    /// matched to <paramref name="link"/> (the session's current link) under the session's relay lock.
    /// Shared by the in-process relay and the external relay's NodeControl events.
    /// </summary>
    private void OnNodeControl(ClientSession target, NodeLink link, NodeLinkMessage kind)
    {
        if (kind == NodeLinkMessage.AttachAck)
        {
            if (ReferenceEquals(target.AttachingLink, link))
            {
                if (!RouteStillValid(target, link))
                {
                    if (target.AccessLobby == null)
                        target.Client?.Disconnect();
                    else
                        target.AttachingLink = null;
                    return;
                }
                target.AttachedLink = link;
                target.AttachedAdmissionGeneration = target.AttachingAdmissionGeneration;
                target.AttachedIdentityId = target.AttachingIdentityId;
                target.AttachedBindingRevision = target.AttachingBindingRevision;
                target.RegistryRouteValidated = true;
                if (target.AttachedBindingRevision != target.BindingRevision)
                {
                    byte[] binding = AttachBinding(target);
                    target.AttachingAdmissionGeneration =
                        target.PlayerReady?.AuthorityGeneration ?? 0;
                    target.AttachingIdentityId = target.PlayerReady?.Identity.IdentityId ?? 0;
                    target.AttachingBindingRevision = target.BindingRevision;
                    target.AttachCompleted.Reset();
                    SendNodeLink(
                        link,
                        new(
                            NodeLinkMessage.Attach,
                            target.ClientId,
                            0,
                            binding,
                            DeliveryMethod.ReliableOrdered
                        )
                    );
                    return;
                }
                target.AttachingLink = null;
                target.AttachCompleted.Set();
                if (
                    target.PlayerReady is PlayerReady ready
                    && target.AttachedBindingRevision == target.BindingRevision
                )
                {
                    target.AccessAttachFailed = false;
                    target.AdmissionState = "Ready";
                    target.AdmissionError = null;
                    Interlocked.Exchange(ref target.AdmissionStarted, 0);
                    Console.WriteLine(
                        $"Player admission ready client {target.ClientId} identity {ready.Identity.IdentityId} generation {ready.AuthorityGeneration}"
                    );
                }
                SendCredit(link, target.ClientId, NodeLinkCreditBytes);
                if (!target.SwitchingBackend)
                    FlushClientBacklog(target);
            }
            return;
        }
        if (kind == NodeLinkMessage.DetachAck)
        {
            if (ReferenceEquals(target.DetachingLink, link))
            {
                target.DetachingLink = null;
                target.DetachCompleted.Set();
            }
            return;
        }
        if (kind == NodeLinkMessage.Detach)
        {
            if (target.AccessLobby != null)
            {
                target.AccessAttachFailed = true;
                BeginPlayerAccessGrace(target);
            }
            if (
                target.SwitchingBackend
                || target.AdmissionState is "Attaching" or "Refreshing" or "Granted"
            )
            {
                target.AttachedLink = null;
                target.AttachingLink = null;
                target.AttachCompleted.Reset();
                RetryPlayerAttach(target, link);
                return;
            }
            target.Client?.Disconnect();
            return;
        }
    }

    public void OnNetworkError(IPEndPoint endPoint, SocketError socketError) =>
        Console.Error.WriteLine($"UDP socket error from {endPoint}: {socketError}");

    public void OnNetworkReceiveUnconnected(
        IPEndPoint remoteEndPoint,
        NetPacketReader reader,
        UnconnectedMessageType messageType
    ) { }

    public void OnNetworkLatencyUpdate(NetPeer peer, int latency) { }

    /// <summary>
    /// SE-2192 (MultiRegion.md §10): the round trip the gateway's cross-host waits allow for, the larger of the
    /// configured <c>regionLink.rttMs</c> and the slowest node link's measured one. Zero on a single host.
    /// </summary>
    internal TimeSpan LinkRoundTrip()
    {
        int configured = 0;
        if (
            _registry != null
            && _registry.HandoverConfig().Values.TryGetValue("regionLink.rttMs", out string? value)
        )
            int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out configured);
        int measured = 0;
        foreach (NodeLink link in _nodes.Values)
            measured = Math.Max(measured, link.Peer?.RoundTripTime ?? 0);
        return TimeSpan.FromMilliseconds(Math.Max(configured, measured));
    }

    private NodeLink GetNodeLink(IPEndPoint endpoint) =>
        _nodes.GetOrAdd(
            endpoint,
            value => new NodeLink(value, external: _relay != null)
            {
                Relay = _relay,
                RelayFor = RelayServerOfClient,
            }
        );

    private void RouteGlobalMessage(NodeLink sourceLink, byte[] payload)
    {
        if (_registry == null)
            return;
        try
        {
            using JsonDocument document = JsonDocument.Parse(payload);
            JsonElement root = document.RootElement;
            string kind = root.GetProperty("Kind").GetString() ?? string.Empty;
            long generation = root.GetProperty("Generation").GetInt64();
            string origin = root.GetProperty("Origin").GetString() ?? string.Empty;
            string? target =
                root.TryGetProperty("Target", out JsonElement targetElement)
                && targetElement.ValueKind == JsonValueKind.String
                    ? targetElement.GetString()
                    : null;
            NodeRegistration source = _registry.GetNodeByEndpoint(sourceLink.Endpoint.ToString());
            WorldAuthority authority = _registry.WorldAuthority();
            if (source.Role == NodeRole.WA)
            {
                if (
                    authority.Node != source.Node
                    || authority.Epoch != source.Epoch
                    || generation != authority.Generation
                    || kind is not ("Broadcast" or "Snapshot" or "Response")
                    || (
                        kind == "Response"
                        && (target == null || root.GetProperty("Sequence").GetInt64() <= 0)
                    )
                )
                    throw new InvalidDataException(
                        "Global broadcast is not from the live World Authority generation"
                    );
                if (kind == "Response" && target == "$gateway")
                {
                    long sequence = root.GetProperty("Sequence").GetInt64();
                    Guid operationId = root.GetProperty("OperationId").GetGuid();
                    if (
                        !root.TryGetProperty("Payload", out JsonElement responsePayloadElement)
                        || responsePayloadElement.ValueKind != JsonValueKind.String
                    )
                        throw new InvalidDataException("Global response payload is invalid");
                    string responsePayload = responsePayloadElement.GetString() ?? string.Empty;
                    if (
                        !_gatewayCommands.TryGetValue(sequence, out PendingGatewayCommand? pending)
                        || pending.Generation != generation
                        || pending.Subsystem != root.GetProperty("Subsystem").GetString()
                        || pending.OperationId != operationId
                        || !_gatewayCommands.TryRemove(sequence, out PendingGatewayCommand? removed)
                        || !ReferenceEquals(removed, pending)
                    )
                        throw new InvalidDataException(
                            "Global response has no pending Gateway command"
                        );
                    pending.Completion.TrySetResult(responsePayload);
                }
                else
                {
                    if (
                        kind is "Broadcast" or "Snapshot"
                        && root.GetProperty("Subsystem").GetString() == "identities"
                        && AcceptIdentitySnapshot(
                            generation,
                            root.GetProperty("Sequence").GetInt64()
                        )
                    )
                        UpdatePlayerBindings(
                            root.GetProperty("Payload").GetString() ?? string.Empty,
                            generation
                        );
                    byte[]? packed = null;
                    foreach (
                        NodeRegistration node in _registry
                            .Nodes()
                            .Where(node => ReceivesGlobal(node, target))
                    )
                    {
                        try
                        {
                            SendGlobal(
                                GetNodeLink(
                                    EndpointParser.Parse(
                                        node.Endpoint,
                                        DirectTransportConstants.DefaultPort
                                    )
                                ),
                                GlobalPayload(kind, payload, node.Compatibility, ref packed),
                                GlobalDelivery(kind)
                            );
                        }
                        catch (IOException error) when (target == null)
                        {
                            Interlocked.Increment(ref _rejectedGlobalMessages);
                            Console.Error.WriteLine(
                                $"Global broadcast to {node.Node} failed: {error.Message}"
                            );
                        }
                    }
                }
            }
            else
            {
                // SE-2366: only a live node talks to the World Authority. A node declared Dead (a region host cut off
                // past its hold window, whose partitions were recovered from saves) still runs until its heartbeat
                // learns of the fence, and its outbox resends the commands of the whole cut when the link returns:
                // payments and settlements of a timeline the takeover rolled back. A draining (Closed) node still asks.
                if (source.State is not (NodeState.Active or NodeState.Closed))
                    throw new InvalidDataException(
                        $"Global frame from {source.Node} epoch {source.Epoch}, which is {source.State}"
                    );
                // SE-2096: a World Authority swap holds the regular nodes' frames for it.
                if (
                    origin == source.Node
                    && HoldFrozenFrame(ref payload, ref generation, kind, authority.Generation)
                )
                {
                    Interlocked.Increment(ref _globalMessages);
                    return;
                }
                if (
                    origin != source.Node
                    || generation != authority.Generation
                    || kind is not ("Request" or "Resync" or "Command")
                    || (
                        kind == "Command"
                        && (
                            root.GetProperty("Sequence").GetInt64() <= 0
                            || root.GetProperty("OperationId").GetGuid() == Guid.Empty
                        )
                    )
                    || authority.Node == null
                )
                    throw new InvalidDataException(
                        "Global request is not valid for the live World Authority generation"
                    );
                NodeRegistration wa = _registry
                    .Nodes()
                    .Single(node => node.Node == authority.Node && node.Epoch == authority.Epoch);
                SendGlobal(
                    GetNodeLink(
                        EndpointParser.Parse(wa.Endpoint, DirectTransportConstants.DefaultPort)
                    ),
                    payload,
                    GlobalDelivery(kind)
                );
            }
            Interlocked.Increment(ref _globalMessages);
        }
        catch (Exception e)
        {
            Interlocked.Increment(ref _rejectedGlobalMessages);
            Console.Error.WriteLine("Rejected global-state frame: " + e.Message);
        }
    }

    /// <summary>
    /// Which regular nodes a World Authority frame goes to. A broadcast goes to the Active ones. A frame addressed to
    /// one node, like the answer to its command, also reaches it while it drains (Closed): the drain still asks the WA,
    /// and with only Active nodes served every answer was dropped, the command timed out and the drain ended the node
    /// unsaved (SE-1091).
    /// </summary>
    internal static bool ReceivesGlobal(NodeRegistration node, string? target) =>
        node.Role == NodeRole.Regular
        && (
            target == null
                ? node.State == NodeState.Active
                : node.Node == target && node.State is NodeState.Active or NodeState.Closed
        );

    // Local relays have the same channel limit as remote ones. Pack once per fan-out.
    internal static byte[] GlobalPayload(
        string kind,
        byte[] payload,
        string? compatibility,
        ref byte[]? packed
    ) =>
        kind is "Broadcast" or "Snapshot"
        && payload.Length >= ClusterProtocol.GlobalWire.Threshold
        && ClusterProtocol.Compatibility.ReadsCompressedGlobals(compatibility)
            ? packed ??= ClusterProtocol.GlobalWire.Pack(payload)
            : payload;

    /// <summary>
    /// T-0154: bulk global frames (publishes, snapshots, node reports) go ReliableOrdered; a command
    /// or a response goes ReliableUnordered, which is a separate LiteNetLib queue on the same link,
    /// so it never waits behind the megabytes of antenna snapshots the ordered channel carries
    /// during a rebalancing wave. Commands and responses are matched by sequence and operation id.
    /// </summary>
    private static void SendGlobal(
        NodeLink link,
        byte[] payload,
        DeliveryMethod delivery = DeliveryMethod.ReliableOrdered
    )
    {
        lock (link.Sync)
        {
            if (!link.IsConnected)
                throw new IOException(
                    "Global-state target node link is disconnected: " + link.Endpoint
                );
            var packet = new NodeLinkPacket(NodeLinkMessage.Global, 0, 0, payload, delivery);
            if (link.External)
                SendExternalNodeLink(link, packet); // T-0229: gateway-rs holds the link
            else
                link.Peer.Send(DirectTransportCodec.EncodeNodeLink(packet), 0, packet.Delivery);
        }
    }

    private static DeliveryMethod GlobalDelivery(string kind) =>
        kind is "Command" or "Response"
            ? DeliveryMethod.ReliableUnordered
            : DeliveryMethod.ReliableOrdered;

    /// <summary>
    /// Cluster-wide player list, the only one that exists (§4.2): every browser-visible count and
    /// the ServerFull cap read it. The vanilla per-node "chat bot" member is not reproduced.
    /// </summary>
    private IReadOnlyList<(ulong UserId, string Name, bool Steam)> ClusterPlayers() =>
        _clients
            .Values.Where(session => session.Credential != null)
            // A Direct Transport client is admitted on an asserted identity with no Steam auth
            // session behind it, so the browser row cannot name it - only count it. See
            // SteamFrontend.Publish.
            .Select(session =>
                (
                    session.Credential!.UserId,
                    session.Credential!.Name,
                    session.Credential!.ServiceName != DirectTransportService
                )
            )
            .ToArray();

    private void OnClientPacket(ClientSession session, GatewayPacket packet)
    {
        session.LastClientActivity = DateTimeOffset.UtcNow;
        Interlocked.Increment(ref _clientPackets);
        Interlocked.Add(ref _clientBytes, packet.Payload.Length + 1);
        if (
            DirectTransportCodec.TryGetGameMessageId(packet, out byte messageId)
            && !OnClientMessage(session, packet, messageId)
        )
            return;
        SendToBackend(session, packet);
    }

    /// <summary>
    /// The control plane's view of a client game message: CLIENT_CONNECTED starts admission,
    /// CLIENT_READY marks the world loaded. False means the packet must not be relayed. Shared by the
    /// in-process relay and the external relay's ClientMessage events.
    /// </summary>
    private bool OnClientMessage(ClientSession session, GatewayPacket packet, byte messageId)
    {
        {
            if (messageId == VanillaJoinCodec.ClientConnectedMessageId)
            {
                // T-0248: a login on a session that is still open while the cluster is shutting down. The
                // shutdown sends the player to the menu, and vanilla's reconnector retries 10 s later. A Steam
                // P2P session to the same server is still the old one then (the gateway saw it close only at
                // 23:10:42, the retry came at 23:10:42.5), so the retry arrived here as a login on it and went
                // to the node, which still listed the player and answered JOIN_RESULT AlreadyJoined: an error
                // box that ends the reconnector (2026-09-27 23:10, the CH's Steam client). A new session is
                // refused while joining is closed (OnRelaySteamJoin), and the reconnector retries through
                // that. Here, the same host-left as a session without a login makes it unload and reconnect again.
                if (JoiningClosed)
                {
                    ForceReconnect(session, "login-while-admission-closed");
                    return false;
                }
                session.ClientConnectedPacket = packet;
                NoteSteamLoginPresented(session);
                if (session.Credential != null)
                    BeginPlayerAdmission(session);
                else if (
                    session.Client?.Frontend != "dt"
                    && Volatile.Read(ref session.PlayerAccessDeadline) == 0
                    && !BeginTicketValidation(session, packet)
                )
                    return false;
            }
            // CLIENT_READY is the client's world-loaded signal: only from here on may this session's
            // backend be switched under join-message suppression - before it, the client still needs
            // the join sequence the suppression would drop (the mid-join handover starvation).
            else if (messageId == VanillaJoinCodec.ClientReadyMessageId && !session.WorldReady)
            {
                session.WorldReadyAt = DateTimeOffset.UtcNow;
                session.WorldReady = true;
                Console.WriteLine($"Client {session.ClientId} is world-ready");
            }
        }
        return true;
    }

    /// <summary>
    /// A player who rejoins within the frontend's grace period arrives inside the still-open Steam
    /// session, so no session request announces them: the first packet of the new join is what
    /// opens the session. Everything after that is the ordinary join - the ticket in this packet's
    /// CLIENT_CONNECTED still has to validate before any node sees the client.
    /// </summary>
    private void OnSteamPacket(ulong userId, GatewayPacket packet)
    {
        if (!_clients.TryGetValue(userId, out ClientSession? session))
        {
            if (!OpenSteamSession(userId) || !_clients.TryGetValue(userId, out session))
                return;
        }
        OnClientPacket(session, packet);
    }

    private bool OpenSteamSession(ulong userId)
    {
        if (_registry is { AdmissionOpen: false })
        {
            Console.Error.WriteLine(
                $"Refused Steam session with {userId}: cluster admission is closed"
            );
            return false;
        }
        if (_clients.ContainsKey(userId))
        {
            Console.Error.WriteLine(
                $"Refused Steam session with {userId}: a session is already open"
            );
            return false;
        }
        bool waitingForAccess = !_admission.PlayerAccess.Allows(userId, DateTimeOffset.UtcNow);
        if (!waitingForAccess && JoinHeldForHomeRecovery(userId))
            return false;
        ClientRoute? route = null;
        string? deferred = waitingForAccess ? "waiting for player access" : null;
        try
        {
            if (!waitingForAccess)
                route = _registry?.ResolveClientRoute(userId);
        }
        catch (RegistryBusyException busy)
        {
            deferred = busy.Message;
            Console.Error.WriteLine(
                $"Route lookup for {userId} deferred to admission: {busy.Message}"
            );
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"Route lookup for {userId} failed: {e.Message}");
        }
        IPEndPoint backend =
            route == null
                ? UnroutedBackend()
                : EndpointParser.Parse(route.Endpoint, DirectTransportConstants.DefaultPort);
        var session = new ClientSession(userId, backend, route)
        {
            IngressRegion = _options.Region,
            AdmissionState = "TicketPending",
            RouteDeferred = deferred,
        };
        if (!_clients.TryAdd(userId, session))
            return false;
        session.Client = _steam!.Channel(userId);
        Console.WriteLine($"Accepted client {userId} from steam:{userId}");
        if (route != null)
            Console.WriteLine(
                $"Resolved client {userId} partition {route.Partition} to {route.Node} epoch {route.Epoch} at {backend}"
            );
        return true;
    }

    private void CloseSteamSession(ulong userId, string reason)
    {
        if (!_clients.TryGetValue(userId, out ClientSession? session))
            return;
        Console.WriteLine($"Client {userId} disconnected: {reason}");
        SteamEndAuth(userId);
        RemoveSession(session);
    }

    /// <summary>
    /// Security.md §3.2: the token rides inside CLIENT_CONNECTED, so validation starts here and the
    /// session sits in TicketPending with no node attached. Nothing this client sent is ever
    /// flushed to a node unless the ticket and the §3.4 gate admit it.
    /// </summary>
    private bool BeginTicketValidation(ClientSession session, GatewayPacket packet)
    {
        if (!SteamEnabled)
        {
            RejectClient(session, JoinResult.TicketInvalid);
            return false;
        }
        try
        {
            ClientConnectedData data = VanillaJoinCodec.DecodeClientConnected(packet.Payload);
            if (data.Token is not { Length: > 0 } token)
            {
                Console.Error.WriteLine($"Client {session.ClientId} presented no auth ticket");
                RejectClient(session, JoinResult.TicketInvalid);
                return false;
            }
            lock (session.RelayLock)
            {
                session.AssertedName = string.IsNullOrWhiteSpace(data.Name)
                    ? session.ClientId.ToString()
                    : data.Name!;
                session.AssertedServiceName = string.IsNullOrWhiteSpace(data.ServiceName)
                    ? "Steam"
                    : data.ServiceName!;
                session.IsProfiling = data.IsProfiling;
            }
            SteamBeginAuth(session.ClientId, token);
            return true;
        }
        catch (InvalidDataException e)
        {
            Console.Error.WriteLine(
                $"Client {session.ClientId} sent an undecodable CLIENT_CONNECTED: {e.Message}"
            );
            RejectClient(session, JoinResult.TicketInvalid);
            return false;
        }
    }

    private void OnSteamTicket(
        ulong userId,
        JoinResult result,
        ulong ownerId,
        uint[]? missingDlcs = null
    )
    {
        if (!_clients.TryGetValue(userId, out ClientSession? session))
            return;
        bool admitted = session.Credential != null;
        if (!admitted)
        {
            // A verdict for a join, which is what an armed test verdict replaces. Steam also sends a
            // verdict when the *old* client cancels its ticket by quitting, and that one is a
            // revocation of an admitted session - it must not consume the armed one.
            int armed = Interlocked.Exchange(ref _armedTicketVerdict, -1);
            if (armed >= 0)
            {
                result = (JoinResult)armed;
                Console.WriteLine(
                    $"Replaced the ticket verdict for joining client {userId}"
                        + $" with {result} (test)"
                );
            }
        }
        if (result != JoinResult.OK)
        {
            // §2.6: the auth session lives for the whole client session, so a later verdict is a
            // revocation and drops exactly this client - others are untouched.
            if (admitted)
                ForceReconnect(session, "ticket-revoked-" + result);
            else
                RejectClient(session, result);
            return;
        }
        if (admitted)
            return;
        int players = ClusterPlayers().Count,
            held = ReservedForOthers(userId, session.IngressRegion);
        if (
            _admission.Reject(
                userId,
                ownerId,
                players,
                alreadyJoined: false,
                session.IsProfiling,
                reservedForOthers: held
            )
                is JoinResult refusal
            && refusal != JoinResult.NotInGroup
        )
        {
            if (refusal == JoinResult.ServerFull)
                LogReserveRefusal(userId, session.IngressRegion, players, held);
            RejectClient(session, refusal);
            return;
        }
        session.TicketOwnerId = ownerId == 0 ? userId : ownerId;
        session.MissingDlcs = missingDlcs;
        if (_admission.Settings.GroupId != 0)
        {
            session.AdmissionState = "GroupPending";
            SteamRequestGroupStatus(userId, _admission.Settings.GroupId);
            return;
        }
        lock (_relayAdmissionLock)
            AdmitValidatedClient(session);
    }

    private void OnSteamGroupStatus(ulong userId, bool member)
    {
        if (!_clients.TryGetValue(userId, out ClientSession? session) || session.Credential != null)
            return;
        if (!member)
            RejectClient(session, JoinResult.NotInGroup);
        else
            lock (_relayAdmissionLock)
                AdmitValidatedClient(session);
    }

    /// <summary>
    /// T-0237 step 3 (2026-09-27 06:07, Viktor): a Steam join whose route the registry answered
    /// "come back shortly" (his home partition was offline and its load had just been requested)
    /// was accepted on the DEFAULT backend. The Direct Transport path holds the join on the same
    /// exception; the Steam path cannot hold the session request, but it does not attach until the
    /// ticket validates a few seconds later - and the home was ONLINE by then (load 06:07:07,
    /// online 06:07:10, admitted 06:07:12). Landing on node-1 gave him a body-less spawn screen
    /// while his placement stayed on node-3, and the away-from-body guard kicked him mid-spawn.
    /// So admission resolves a deferred route again, waiting up to SteamRouteWaitSeconds, and only
    /// then falls back to the default backend as before. Viktor 2026-09-27: a player with a living
    /// body (standing, seated, in a cryopod; its partition online or offline) must be put back into
    /// it, never offered the spawn screen - so the wait is the same 120 s bound T-0193 gives an
    /// offline home's load (JoinHeldForHomeRecovery), not a short courtesy.
    /// </summary>
    private const int SteamRouteWaitSeconds = 120;

    private async Task ResolveDeferredRoute(ClientSession session)
    {
        DateTimeOffset started = DateTimeOffset.UtcNow;
        (ClientRoute? route, string? last, bool gaveUp) = await WaitForRoute(
            () =>
            {
                if (JoinHeldForHomeRecovery(session.ClientId))
                    throw new RegistryBusyException("character home partition is recovering");
                return _registry?.ResolveClientRoute(session.ClientId);
            },
            session.Client?.Frontend == "dt" ? null : session.RouteDeferred,
            TimeSpan.FromSeconds(SteamRouteWaitSeconds),
            TimeSpan.FromSeconds(1),
            () => session.DisconnectReason != null
        );
        lock (_relayAdmissionLock)
        {
            if (
                session.AccessLobby != null
                || session.Credential != null
                || session.DisconnectReason != null
            )
                return;
            double waited = (DateTimeOffset.UtcNow - started).TotalSeconds;
            if (route != null)
            {
                session.RegistryRoute = route;
                session.BackendEndpoint = EndpointParser.Parse(
                    route.Endpoint,
                    DirectTransportConstants.DefaultPort
                );
                Console.WriteLine(
                    $"Resolved client {session.ClientId} partition {route.Partition} to {route.Node} epoch {route.Epoch}"
                        + $" at {session.BackendEndpoint} after {waited:F0}s (deferred: {session.RouteDeferred})"
                );
            }
            else if (gaveUp)
                Console.Error.WriteLine(
                    $"Route of client {session.ClientId} still unavailable after {waited:F0}s ({last}); admitting on the default backend"
                );
            else if (last != null)
                Console.Error.WriteLine($"Route lookup for {session.ClientId} failed: {last}");
            session.RouteDeferred = null;
        }
    }

    /// <summary>
    /// Polls <paramref name="resolve"/> while it answers "come back shortly" (RegistryBusyException), up to
    /// <paramref name="wait"/>. Returns the route (null = the registry has none: default backend), the last
    /// reason, and whether it gave up on a still-busy answer. Any other failure ends the wait at once.
    /// </summary>
    internal static async Task<(ClientRoute? Route, string? Last, bool GaveUp)> WaitForRoute(
        Func<ClientRoute?> resolve,
        string? first,
        TimeSpan wait,
        TimeSpan step,
        Func<bool> abandoned
    )
    {
        Stopwatch elapsed = Stopwatch.StartNew();
        string? last = first;
        while (true)
        {
            try
            {
                return (resolve(), last, false);
            }
            catch (RegistryBusyException busy)
            {
                last = busy.Message;
            }
            catch (Exception e)
            {
                return (null, e.Message, false);
            }
            if (elapsed.Elapsed >= wait || abandoned())
                return (null, last, true);
            await Task.Delay(step);
        }
    }

    private void AdmitValidatedClient(ClientSession session)
    {
        if (session.DisconnectReason != null || session.Credential != null)
            return;
        if (JoiningClosed)
        {
            ForceReconnect(session, "login-while-admission-closed");
            return;
        }
        // Group/password responses can arrive after an access policy changed.
        int players = ClusterPlayers().Count,
            held = ReservedForOthers(session.ClientId, session.IngressRegion);
        var refusal = _admission.Reject(
            session.ClientId,
            session.TicketOwnerId,
            players,
            alreadyJoined: false,
            session.IsProfiling,
            lobbyGuest: session.AccessLobby != null,
            reservedForOthers: held
        );
        if (refusal == JoinResult.ServerFull)
            LogReserveRefusal(session.ClientId, session.IngressRegion, players, held);
        if (refusal == JoinResult.NotInGroup)
        {
            BeginPlayerAccessGrace(session);
            return;
        }
        if (refusal is JoinResult reason)
        {
            RejectClient(session, reason);
            return;
        }
        if (session.RouteDeferred != null && session.RegistryRoute == null && _registry != null)
        {
            // One wait per session: a second verdict (group status, a repeated ticket) arriving
            // meanwhile returns here, and the wait's own call below admits exactly once.
            if (Interlocked.Exchange(ref session.RouteWaitStarted, 1) != 0)
                return;
            _ = Task.Run(async () =>
            {
                await ResolveDeferredRoute(session);
                if (
                    _clients.TryGetValue(session.ClientId, out ClientSession? current)
                    && ReferenceEquals(current, session)
                )
                    lock (_relayAdmissionLock)
                        AdmitValidatedClient(session);
            });
            return;
        }
        lock (session.RelayLock)
            session.Credential = new ClientCredential(
                session.AssertedServiceName ?? "Steam",
                session.ClientId,
                session.TicketOwnerId == 0 ? session.ClientId : session.TicketOwnerId,
                session.AssertedName ?? session.ClientId.ToString(),
                _admission.IsAdmin(session.ClientId)
            );
        ClientCredential credential = session.Credential!;
        Console.WriteLine(
            $"Admitted {credential.ServiceName} client {credential.UserId} owner {credential.OwnerId}"
                + $" name '{credential.Name}' admin {credential.IsAdmin}"
        );
        EndSteamReconnectStreak(credential.UserId);
        SteamPublishDirty();
        if (_registry != null)
            BeginPlayerAdmission(session);
        else
            lock (_pauseLock)
            {
                if (!RelayPaused)
                    Attach(session, GetNodeLink(session.BackendEndpoint));
            }
    }

    /// <summary>
    /// A perimeter rejection: the Gateway synthesizes JOIN_RESULT itself and the node never sees
    /// the client - nothing it sent was ever flushed, because a rejected session never attaches.
    /// </summary>
    private void RejectClient(ClientSession session, JoinResult reason)
    {
        Interlocked.Increment(ref _admissionRejections);
        Console.WriteLine($"Rejected client {session.ClientId} at the Gateway: {reason}");
        ClientChannel? channel = session.Client;
        lock (session.RelayLock)
        {
            session.AdmissionState = "Rejected";
            session.AdmissionError = reason.ToString();
            session.DisconnectReason ??= "admission-" + reason;
        }
        _disconnects.Enqueue(new(session.ClientId, DateTimeOffset.UtcNow, "admission-" + reason));
        while (_disconnects.Count > 100)
            _disconnects.TryDequeue(out _);
        if (channel?.Connected == true)
            channel.Send(
                new GatewayPacket(
                    session.ClientId,
                    2,
                    VanillaJoinCodec.EncodeJoinResultFrame(reason),
                    DeliveryMethod.ReliableOrdered
                )
            );
        RemoveSession(session);
        if (channel != null)
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Thread.Sleep(250);
                channel.Disconnect();
            });
    }

    private void BeginPlayerAdmission(ClientSession session)
    {
        if (_registry == null)
            return;
        // Security.md §3.2: a session in TicketPending has no validated credential to bind an identity
        // from. The World Authority refresh sweep sees its CLIENT_CONNECTED and would otherwise race
        // the ticket callback; the ticket path starts admission itself once the credential lands.
        if (session.Credential == null)
            return;
        if (!PlayerAdmissionRequired(session))
        {
            session.AdmissionState = "Disabled";
            lock (_pauseLock)
                if (!RelayPaused)
                    Attach(session, GetNodeLink(session.BackendEndpoint));
            return;
        }
        if (Interlocked.CompareExchange(ref session.AdmissionStarted, 1, 0) != 0)
            return;
        bool refresh = session.PlayerReady != null;
        long existingIdentityId = session.PlayerReady?.Identity.IdentityId ?? 0;
        long existingGeneration = session.PlayerReady?.AuthorityGeneration ?? 0;
        session.AdmissionState = refresh ? "Refreshing" : "Binding";
        _ = Task.Run(async () =>
        {
            try
            {
                // SE-2096: a binding asked during a World Authority swap goes to the new one.
                await WaitForThaw(TimeSpan.FromSeconds(120), session.SessionCancellation.Token);
                WorldAuthority authority = _registry.WorldAuthority();
                if (authority.Node == null || authority.Generation <= 0)
                    throw new InvalidOperationException("World Authority is unavailable");
                // ExpectedIdentityId tells a replacement World Authority which identity this session was
                // granted under the previous generation, so it can restore the binding even when its
                // journaled save predates the player's admission.
                // Security.md §3.5: every field here comes from the credential the Gateway validated,
                // never from client-asserted data - the identity is bound to the platform userId.
                ClientCredential credential =
                    session.Credential
                    ?? throw new InvalidOperationException("Client has no validated credential");
                var request = new PlayerBindingRequest(
                    credential.ServiceName,
                    credential.UserId,
                    credential.OwnerId,
                    0,
                    credential.Name,
                    credential.IsAdmin,
                    existingIdentityId
                );
                string payload = await SendGatewayCommand(
                    authority,
                    "players",
                    JsonSerializer.Serialize(request),
                    session.SessionCancellation.Token
                );
                GlobalCommandResult result =
                    JsonSerializer.Deserialize<GlobalCommandResult>(payload)
                    ?? throw new InvalidDataException("Empty player binding response");
                if (!result.Success)
                    throw new InvalidOperationException(result.Error);
                PlayerReady ready =
                    JsonSerializer.Deserialize<PlayerReady>(result.Payload)
                    ?? throw new InvalidDataException("Empty player readiness response");
                WorldAuthority currentAuthority = _registry.WorldAuthority();
                if (
                    currentAuthority.Node != authority.Node
                    || currentAuthority.Epoch != authority.Epoch
                    || currentAuthority.Generation != authority.Generation
                    || ready.AuthorityGeneration != authority.Generation
                    || ready.ServiceName != request.ServiceName
                    || ready.UserId != request.UserId
                    || ready.OwnerId != request.OwnerId
                    || ready.SerialId != request.SerialId
                    || ready.IsAdmin != request.IsAdmin
                    || ready.Identity.IdentityId <= 0
                    || existingIdentityId != 0
                        && existingGeneration != authority.Generation
                        && ready.Identity.IdentityId != existingIdentityId
                    || ready.Identity.Name == null
                    || ready.Identity.Name.Length > 256
                    || ready.Identity.Model?.Length > 256
                )
                    throw new InvalidDataException(
                        "Player readiness response does not match the admission request"
                    );
                lock (session.RelayLock)
                {
                    session.PlayerReady = ready;
                    session.BindingRevision++;
                    session.AdmissionState = "Attaching";
                    session.AdmissionError = null;
                }
                Console.WriteLine(
                    $"Player binding granted client {session.ClientId} identity {ready.Identity.IdentityId} generation {ready.AuthorityGeneration}"
                );
                AttachGrantedPlayer(session);
            }
            catch (OperationCanceledException) { }
            catch (Exception exception)
            {
                session.AdmissionState = refresh ? "Stale" : "Rejected";
                session.AdmissionError = exception.Message;
                Console.Error.WriteLine(
                    $"Player admission failed for {session.ClientId}: {exception.Message}"
                );
                if (session.AccessLobby != null)
                {
                    session.AccessAttachFailed = true;
                    BeginPlayerAccessGrace(session);
                    Interlocked.Exchange(ref session.AdmissionStarted, 0);
                }
                else if (refresh)
                    Interlocked.Exchange(ref session.AdmissionStarted, 0);
                else
                    ForceReconnect(session, "player-admission-failed");
            }
        });
    }

    private void RefreshPlayerAdmissions()
    {
        WorldAuthority authority = _registry!.WorldAuthority();
        if (authority.Node == null || authority.Generation <= 0)
            return;
        foreach (ClientSession session in _clients.Values)
        {
            bool refresh;
            lock (session.RelayLock)
            {
                refresh =
                    session.ClientConnectedPacket != null
                    && session.Credential != null
                    && (
                        session.PlayerReady == null
                        || session.PlayerReady.AuthorityGeneration != authority.Generation
                    )
                    && Volatile.Read(ref session.AdmissionStarted) == 0;
                if (refresh)
                    session.AdmissionState = "Refreshing";
            }
            if (refresh)
                BeginPlayerAdmission(session);
        }
    }

    private void UpdatePlayerBindings(string payload, long generation)
    {
        IdentityAuthoritySnapshot snapshot =
            JsonSerializer.Deserialize<IdentityAuthoritySnapshot>(payload)
            ?? throw new InvalidDataException("Empty identity snapshot");
        Dictionary<long, IdentityAuthorityEntry> identities = snapshot.Identities.ToDictionary(
            identity => identity.IdentityId
        );
        // Bindings indexed the same way the identities already were. The lookup below ran per connected
        // client over the WHOLE binding table - which holds every player ever registered, not just the
        // connected ones - on every identity broadcast from the World Authority.
        Dictionary<(ulong UserId, int SerialId), PlayerBindingEntry> bindings = [];
        foreach (PlayerBindingEntry entry in snapshot.Bindings)
            bindings[(entry.UserId, entry.SerialId)] = entry;
        foreach (ClientSession session in _clients.Values)
        {
            bool attach;
            lock (session.RelayLock)
            {
                PlayerReady? ready = session.PlayerReady;
                if (ready == null || ready.AuthorityGeneration != generation)
                    continue;
                PlayerBindingEntry? binding = bindings.GetValueOrDefault(
                    (ready.UserId, ready.SerialId)
                );
                if (
                    binding == null
                    || !identities.TryGetValue(
                        binding.IdentityId,
                        out IdentityAuthorityEntry? identity
                    )
                    || ready.Identity == identity
                )
                    continue;
                session.PlayerReady = ready with { Identity = identity };
                session.BindingRevision++;
                session.AdmissionState = "Attaching";
                attach = !session.SwitchingBackend;
            }
            if (attach)
                lock (_pauseLock)
                    if (!RelayPaused)
                        Attach(session, GetNodeLink(session.BackendEndpoint));
        }
    }

    private bool AcceptIdentitySnapshot(long generation, long sequence)
    {
        lock (_identitySnapshotLock)
        {
            if (
                generation < _identitySnapshotGeneration
                || generation == _identitySnapshotGeneration
                    && sequence <= _identitySnapshotSequence
            )
                return false;
            _identitySnapshotGeneration = generation;
            _identitySnapshotSequence = sequence;
            return true;
        }
    }

    /// <summary>
    /// T-0357: what follows "Player binding granted". <see cref="RetryPlayerAttach"/> on EVERY outcome. Before, a
    /// binding granted while the relay was paused or the backend was switching only set "Granted" and started
    /// nothing: 2026-10-01 23:44:39 a Steam join was bound while the gateway was still --paused for the boot (the
    /// CLI posts /resume when the node set has settled, 23:44:50), no Attach was sent, nothing was logged, and the
    /// 10 s client backlog age force-reconnected it at 23:44:48.
    /// SE1-0102: the retry sends the first Attach too, so the backlog age is held before it goes out. An Attach
    /// sent here first left a gap until the retry started in which a backlogExpired ended the session at once.
    /// </summary>
    private void AttachGrantedPlayer(ClientSession session)
    {
        lock (_pauseLock)
            if (RelayPaused || session.SwitchingBackend)
                session.AdmissionState = "Granted";
        RetryPlayerAttach(session);
    }

    /// <summary>How long an admitted client may wait for its node's AttachAck outside a deliberate hold.</summary>
    internal static TimeSpan AttachRetryTimeout = TimeSpan.FromSeconds(90);

    /// <summary>
    /// Why an admitted session is not attached right now; null = nothing to say (attached, or the Attach
    /// was sent a moment ago). <paramref name="held"/>: a deliberate hold (the relay pause, a backend
    /// switch), which its owner ends and which does not count against <see cref="AttachRetryTimeout"/>.
    /// </summary>
    private string? AttachWaitReason(
        ClientSession session,
        NodeLink link,
        TimeSpan waited,
        bool switchHold,
        out bool held
    )
    {
        held = true;
        if (RelayPaused)
            return "held: the relay is paused";
        if (switchHold)
            return "held: its backend is being switched";
        held = false;
        if (!LinkUp(session, link))
            return "not sent: node link not connected";
        if (
            _registry != null
            && session.PlayerReady is PlayerReady ready
            && ready.AuthorityGeneration != _registry.WorldAuthorityGeneration
        )
            return "not sent: its player binding is being refreshed for a new World Authority generation";
        if (ReferenceEquals(session.AttachingLink, link))
            return waited >= TimeSpan.FromSeconds(2)
                ? "sent, the node has not acknowledged it"
                : null;
        // Whatever SendAttach named (and logged) itself.
        return session.AttachSkipped is string skipped ? "not sent: " + skipped : null;
    }

    /// <summary>
    /// T-0357: an admitted client is attached, or this keeps trying every 250 ms until the node acknowledges
    /// (a duplicate Attach is re-acknowledged by the node), the session ends, or
    /// <see cref="AttachRetryTimeout"/> of waiting outside a deliberate hold has passed. Every reason it waits is
    /// logged once per session and reason, the timeout and an unexpected failure have their own lines. While it
    /// runs the client backlog's age does not end the session (<see cref="ClientBacklogHeld"/>): the bound is this
    /// deadline, not the 10 s that used to pre-empt it.
    /// </summary>
    /// <param name="detachedBy">The link whose node sent Detach: re-attached even during a backend switch, as
    /// before (the switch waits for exactly that acknowledgement), until this retry ends. A granted binding is NOT
    /// attached during a switch, also as before: the switch attaches its own target.</param>
    private void RetryPlayerAttach(ClientSession session, NodeLink? detachedBy = null)
    {
        if (detachedBy != null)
            session.AttachRetryDetachedBy = detachedBy;
        if (Interlocked.CompareExchange(ref session.AttachRetryStarted, 1, 0) != 0)
            return;
        PushRouting(session);
        _ = Task.Run(async () =>
        {
            NodeLink? link = null;
            string? last = null;
            try
            {
                Stopwatch waited = Stopwatch.StartNew();
                DateTimeOffset deadline = DateTimeOffset.UtcNow + AttachRetryTimeout;
                while (true)
                {
                    if (
                        !_clients.TryGetValue(session.ClientId, out ClientSession? current)
                        || !ReferenceEquals(current, session)
                        || session.DisconnectReason != null
                    )
                        return;
                    link = session.Link ?? GetNodeLink(session.BackendEndpoint);
                    bool switchHold;
                    lock (_pauseLock)
                    {
                        switchHold =
                            session.SwitchingBackend
                            && !ReferenceEquals(session.AttachRetryDetachedBy, link);
                        if (!RelayPaused && !switchHold)
                            Attach(session, link);
                    }
                    lock (session.RelayLock)
                        if (
                            session.AdmissionState == "Ready"
                            || ReferenceEquals(session.AttachedLink, link)
                                && session.AttachedBindingRevision == session.BindingRevision
                        )
                        {
                            if (session.AttachWaitLogged != null)
                                Console.WriteLine(
                                    $"Attach of client {session.ClientId} to {link.Endpoint} acknowledged after {waited.Elapsed.TotalSeconds:0.0}s"
                                );
                            session.AttachWaitLogged = null;
                            return;
                        }
                    string? reason = AttachWaitReason(
                        session,
                        link,
                        waited.Elapsed,
                        switchHold,
                        out bool held
                    );
                    if (reason != null)
                    {
                        last = reason;
                        // SendAttach logs its own "not sent" reasons; the others are named here, once each.
                        if (
                            session.AttachWaitLogged != reason
                            && !(
                                session.AttachSkipped is string skipped
                                && reason == "not sent: " + skipped
                            )
                        )
                            Console.WriteLine(
                                $"Attach of client {session.ClientId} to {link.Endpoint} {reason}; retrying"
                            );
                        session.AttachWaitLogged = reason;
                    }
                    if (held)
                        deadline = DateTimeOffset.UtcNow + AttachRetryTimeout;
                    else if (DateTimeOffset.UtcNow >= deadline)
                    {
                        if (session.AccessLobby == null)
                            break;
                        session.AccessAttachFailed = true;
                        BeginPlayerAccessGrace(session);
                        deadline = DateTimeOffset.UtcNow + AttachRetryTimeout;
                    }
                    await Task.Delay(250, session.SessionCancellation.Token);
                }
                Console.WriteLine(
                    $"Attach of client {session.ClientId} to {link.Endpoint} timed out after {AttachRetryTimeout.TotalSeconds:0}s"
                        + $" outside a hold ({last ?? "no reason seen"}); ending the session"
                );
                ForceReconnect(session, "player-admission-attach-timeout");
            }
            catch (OperationCanceledException) { }
            // Attach() says so when the session ended under it: the disconnect has its own line.
            catch (IOException)
                when (!_clients.TryGetValue(session.ClientId, out ClientSession? current)
                    || !ReferenceEquals(current, session)
                ) { }
            catch (Exception exception)
            {
                // A retry that dies leaves an admitted client nobody attaches, and the backlog age no longer ends it.
                Console.Error.WriteLine(
                    $"Attach retry of client {session.ClientId} to {link?.Endpoint} failed: {exception}"
                );
                ForceReconnect(session, "player-admission-attach-failed");
            }
            finally
            {
                // #1279: the exemption belongs to this retry. Left set, every later switch let a granted binding
                // attach to that link mid-switch. Cleared before the retry is released, so a new one starts clean.
                session.AttachRetryDetachedBy = null;
                Interlocked.Exchange(ref session.AttachRetryStarted, 0);
                PushRouting(session);
            }
        });
    }

    /// <summary>
    /// T-0357: the client backlog's age is evidence of a stuck client only when nothing is deliberately holding
    /// it. Held = the relay pause or a backend switch (what the relay itself already exempts when a packet arrives
    /// in the hold) or an attach that is still being retried, which <see cref="RetryPlayerAttach"/> bounds. Says
    /// so once per session and reason. External relay only.
    /// </summary>
    private bool ClientBacklogHeld(ClientSession session)
    {
        string? reason =
            RelayPaused ? "the relay is paused"
            : session.SwitchingBackend ? "its backend is being switched"
            : Volatile.Read(ref session.PlayerAccessDeadline) != 0 ? "waiting for player access"
            : Volatile.Read(ref session.AttachRetryStarted) != 0
                ? "its attach is still being retried"
            : null;
        if (reason != null && session.BacklogHoldLogged != reason)
            Console.WriteLine($"Client {session.ClientId} backlog age not enforced: {reason}");
        session.BacklogHoldLogged = reason;
        return reason != null;
    }

    private async Task<string> SendGatewayCommand(
        WorldAuthority authority,
        string subsystem,
        string payload,
        CancellationToken cancellationToken,
        Guid? stableOperationId = null
    )
    {
        NodeRegistration wa = _registry!
            .Nodes()
            .Single(node =>
                node.Node == authority.Node
                && node.Epoch == authority.Epoch
                && node.Role == NodeRole.WA
                && node.State == NodeState.Active
            );
        NodeLink link = GetNodeLink(
            EndpointParser.Parse(wa.Endpoint, DirectTransportConstants.DefaultPort)
        );
        ConnectBackend(link);
        if (!link.Connected.Wait(TimeSpan.FromSeconds(10), cancellationToken))
            throw new TimeoutException("Timed out connecting to the World Authority");
        long sequence = Interlocked.Increment(ref _gatewayCommandSequence);
        Guid operationId = stableOperationId ?? Guid.NewGuid();
        var pending = new PendingGatewayCommand(
            authority.Generation,
            subsystem,
            operationId,
            new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)
        );
        if (!_gatewayCommands.TryAdd(sequence, pending))
            throw new InvalidOperationException("Duplicate Gateway command sequence");
        try
        {
            byte[] envelope = JsonSerializer.SerializeToUtf8Bytes(
                new GlobalEnvelope(
                    "Command",
                    authority.Generation,
                    subsystem,
                    sequence,
                    "$gateway",
                    null,
                    payload,
                    operationId
                )
            );
            SendGlobal(link, envelope, DeliveryMethod.ReliableUnordered);
            return await pending.Completion.Task.WaitAsync(
                TimeSpan.FromSeconds(10),
                cancellationToken
            );
        }
        finally
        {
            _gatewayCommands.TryRemove(sequence, out _);
        }
    }

    private void ConnectBackend(NodeLink link)
    {
        if (link.External)
        {
            if (!link.ExternalConnected)
                try
                {
                    _relay?.Send(
                        RelayIpcType.EnsureLink,
                        0,
                        new { endpoint = link.Endpoint.ToString() }
                    );
                }
                catch (IOException) { }
            EnsureRegionLinks(link);
            return;
        }
        lock (link.Sync)
        {
            if (link.Peer?.ConnectionState is ConnectionState.Connected or ConnectionState.Outgoing)
                return;
            link.Connected.Reset();
            link.Peer = _back.Connect(
                link.Endpoint.Address.ToString(),
                link.Endpoint.Port,
                DirectTransportCodec.EncodeNodeLinkHandshake(_options.JoinToken ?? string.Empty)
            );
            link.Peer.Tag = link;
        }
    }

    private void Attach(ClientSession session, NodeLink link)
    {
        lock (session.RelayLock)
        {
            EnsureCurrentClientSession(session);
            link.Clients[session.ClientId] = session;
            if (!ReferenceEquals(session.ConnectReplayedOn, link))
                session.ConnectReplayedOn = null;
            session.Link = link;
            session.BackendEndpoint = link.Endpoint;
        }
        ConnectBackend(link);
        if (LinkUp(session, link))
        {
            // SE-2199: a stale detach still owed an ack goes out again just ahead of this attach, on the same ordered
            // channel, so the node handles every detach of the old binding before the new one (a node that held the
            // client through a link loss lets it go instead of resuming it), and their acks are known to come first.
            DetachStaleBeforeAttach(link, session.ClientId);
            SendAttach(link, session);
        }
    }

    /// <summary>SE-2235: the link a client was switching away from did not ack its detach in time.</summary>
    private sealed class DetachTimeoutException(string message) : TimeoutException(message);

    private sealed class ClientSessionEndedException()
        : IOException("Client session ended during backend switch");

    private void EnsureCurrentClientSession(ClientSession session)
    {
        if (
            !_clients.TryGetValue(session.ClientId, out ClientSession? current)
            || !ReferenceEquals(current, session)
        )
            throw new ClientSessionEndedException();
    }

    private bool WaitForSwitchSignal(
        ClientSession session,
        ManualResetEventSlim signal,
        TimeSpan timeout,
        CancellationToken abandon = default
    )
    {
        bool signalled;
        try
        {
            using CancellationTokenSource? linked = abandon.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(
                    session.SessionCancellation.Token,
                    abandon
                )
                : null;
            signalled =
                timeout > TimeSpan.Zero
                && signal.Wait(timeout, linked?.Token ?? session.SessionCancellation.Token);
        }
        catch (OperationCanceledException)
        {
            EnsureCurrentClientSession(session);
            throw;
        }
        EnsureCurrentClientSession(session);
        return signalled;
    }

    /// <summary>Self-tests only: the switch's connect, detach and attach waits (10 s).</summary>
    internal static TimeSpan? SwitchTimeoutOverride;

    private void SwitchBackend(ClientSession session, IPEndPoint backend) =>
        SwitchBackend(session, backend, out _);

    private void SwitchBackend(
        ClientSession session,
        IPEndPoint backend,
        out bool routeChangeStarted,
        CancellationToken abandon = default
    )
    {
        routeChangeStarted = false;
        bool ownsSwitch = !session.SwitchingBackend;
        bool completed = false;
        TimeSpan timeout = SwitchTimeoutOverride ?? TimeSpan.FromSeconds(10);
        try
        {
            EnsureCurrentClientSession(session);
            if (
                session.AccessLobby is { } lobby
                && _registry?.CanHostAccessLobby(backend, lobby.GridId) != true
            )
                throw new InvalidOperationException(
                    "The destination node cannot enforce lobby access."
                );
            if (ownsSwitch)
            {
                EnsurePlayerAdmissionReady(session);
                session.SwitchingBackend = true;
            }
            NodeLink target = GetNodeLink(backend);
            ConnectBackend(target);
            if (!WaitForSwitchSignal(session, LinkSignal(session, target), timeout, abandon))
                throw new TimeoutException("Timed out connecting backend " + backend);
            lock (target.Sync)
            {
                if (!LinkUp(session, target))
                    throw new IOException("Backend disconnected during switch " + backend);
            }
            NodeLink? source;
            lock (session.RelayLock)
            {
                EnsureCurrentClientSession(session);
                source = session.Link;
                session.AdoptedLink = null;
            }
            routeChangeStarted = true;
            if (source != null && !ReferenceEquals(source, target))
            {
                // SE-2235: a timeout here is its own exception, so a handover rollback can tell a target cut off
                // mid-detach from other failures (FencedHandover keeps such a client on its source).
                // SE-2237: a link that only got an attach it never acknowledged, and no CLIENT_CONNECTED, never had the
                // client as a player and was never sent its packets (switching holds them). Its detach follows the
                // attach on the same reliable ordered link, so the node drops the binding in order, and a late attach
                // ack finds no attaching link and is ignored: the switch does not wait for an ack a silent node cannot
                // send. Any other link acks first, so the client is never bound to two backends.
                bool unconfirmed;
                lock (session.RelayLock)
                    unconfirmed =
                        ReferenceEquals(session.AttachingLink, source)
                        && !ReferenceEquals(session.AttachedLink, source)
                        && !ReferenceEquals(session.ConnectReplayedOn, source);
                if (unconfirmed)
                {
                    SendDetach(source, session);
                    lock (session.RelayLock)
                        if (ReferenceEquals(session.DetachingLink, source))
                            session.DetachingLink = null;
                }
                else if (
                    SendDetach(source, session)
                    && !WaitForSwitchSignal(session, session.DetachCompleted, timeout, abandon)
                )
                    throw new DetachTimeoutException(
                        "Timed out detaching source backend " + source.Endpoint
                    );
                source.Clients.TryRemove(
                    new KeyValuePair<ulong, ClientSession>(session.ClientId, session)
                );
            }
            lock (target.Sync)
            {
                if (!LinkUp(session, target))
                    throw new IOException("Backend disconnected during switch " + backend);
            }
            DateTimeOffset attachDeadline = DateTimeOffset.UtcNow + timeout;
            while (true)
            {
                Attach(session, target);
                TimeSpan remaining = attachDeadline - DateTimeOffset.UtcNow;
                if (!WaitForSwitchSignal(session, session.AttachCompleted, remaining, abandon))
                    throw new IOException(
                        "Backend failed to attach client during switch " + backend
                    );
                lock (session.RelayLock)
                {
                    EnsureCurrentClientSession(session);
                    if (
                        ReferenceEquals(session.AttachedLink, target)
                        && session.AttachedBindingRevision == session.BindingRevision
                    )
                        break;
                }
            }
            completed = true;
        }
        finally
        {
            if (ownsSwitch)
            {
                bool healthy = FinishSwitching(
                    session,
                    () =>
                    {
                        if (RouteHealthy(session))
                            FlushClientBacklog(session);
                    }
                );
                if (!healthy)
                    session.Client?.Disconnect();
                if (completed && !healthy)
                    throw new IOException(
                        "Backend disconnected while completing switch " + backend
                    );
            }
        }
    }

    private void EnsurePlayerAdmissionReady(ClientSession session)
    {
        if (_registry == null || !PlayerAdmissionRequired(session))
            return;
        if (Volatile.Read(ref session.AdmissionStarted) == 0)
            BeginPlayerAdmission(session);
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(90);
        while (DateTimeOffset.UtcNow < deadline)
        {
            WorldAuthority authority = _registry.WorldAuthority();
            if (
                authority.Node != null
                && session.PlayerReady is PlayerReady ready
                && ready.AuthorityGeneration == authority.Generation
                && session.AdmissionState == "Ready"
                && session.AttachedBindingRevision == session.BindingRevision
                && session.AttachedAdmissionGeneration == ready.AuthorityGeneration
                && session.AttachedIdentityId == ready.Identity.IdentityId
            )
                return;
            if (authority.Node != null && Volatile.Read(ref session.AdmissionStarted) == 0)
                BeginPlayerAdmission(session);
            if (session.Client?.Connected != true)
                throw new IOException(
                    "Client disconnected while waiting for current World Authority admission"
                );
            Thread.Sleep(50);
        }
        throw new TimeoutException(
            "Timed out waiting for current World Authority player admission"
        );
    }

    private bool PlayerAdmissionRequired(ClientSession session) =>
        _registry != null
        && (
            _registry.WorldAuthorityGeneration > 0
            || session.PlayerReady != null
            || session.AccessLobby != null
        );

    private bool AttachedBindingCurrent(ClientSession session)
    {
        if (!PlayerAdmissionRequired(session))
            return true;
        // Lock-free: this runs for every client-to-node packet (see WorldAuthorityGeneration).
        long generation = _registry!.WorldAuthorityGeneration;
        return session.PlayerReady is PlayerReady ready
            && ready.AuthorityGeneration == generation
            && session.AttachedBindingRevision == session.BindingRevision
            && session.AttachedAdmissionGeneration == ready.AuthorityGeneration
            && session.AttachedIdentityId == ready.Identity.IdentityId;
    }

    // A fully attached session stays routable while an authority replacement refreshes its
    // admission: the node already acknowledged this client under this identity, the admission
    // validation rejects any identity change across generations, and the backend link is
    // unchanged — so the packets go to the same node under the same identity either way.
    // Buffering them instead would overflow ClientBacklog during the outage window and turn a
    // World Authority outage into a client disconnect.
    private bool AttachedBindingRoutable(ClientSession session)
    {
        if (session.AttachedBindingRevision < Volatile.Read(ref session.AccessBindingRevision))
            return false;
        if (AttachedBindingCurrent(session))
            return true;
        return session.PlayerReady is PlayerReady ready
            && session.AttachedIdentityId != 0
            && session.AttachedIdentityId == ready.Identity.IdentityId;
    }

    private void EnsureAttachedBindingCurrent(ClientSession session)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (true)
        {
            NodeLink? link;
            lock (session.RelayLock)
            {
                if (AttachedBindingCurrent(session))
                    return;
                link = session.Link;
            }
            if (link == null)
                throw new IOException("Client has no backend for player admission");
            if (session.PlayerReady?.AuthorityGeneration != _registry!.WorldAuthority().Generation)
                EnsurePlayerAdmissionReady(session);
            else
                Attach(session, link);
            TimeSpan remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero || !session.AttachCompleted.Wait(remaining))
                throw new TimeoutException("Timed out attaching the current player binding");
        }
    }

    private bool FinishSwitching(ClientSession session, Action completion)
    {
        bool healthy = FinishSwitching(
            session.RelayLock,
            () => RouteHealthy(session),
            () => EnsureAttachedBindingCurrent(session),
            () => AttachedBindingCurrent(session),
            () => session.SwitchingBackend = false,
            completion,
            failure =>
                Console.WriteLine(
                    $"Client {session.ClientId} could not re-attach its player binding while completing a switch: "
                        + $"{failure.Message}; ending the switch as unhealthy"
                )
        );
        // SE-2199: the held-partition lines that waited for this switch, or that it overtook.
        if (healthy)
            HeldLinesAfterSwitch(session);
        return healthy;
    }

    /// <summary>
    /// The end of every backend switch: clears <c>SwitchingBackend</c> and runs <paramref name="completion"/> under
    /// the relay lock; false when the route is not healthy (the caller disconnects the client).
    /// </summary>
    internal static bool FinishSwitching(
        object relayLock,
        Func<bool> routeHealthy,
        Action ensureBindingCurrent,
        Func<bool> bindingCurrent,
        Action clearSwitching,
        Action completion,
        Action<Exception> report
    )
    {
        while (true)
        {
            bool healthy;
            lock (relayLock)
                healthy = routeHealthy();
            // T-0296 r3: the re-attach throws when the binding cannot be made current in time (the World Authority
            // replaced or away while the switch completes). The switch still has to END: the exception used to leave
            // SwitchingBackend set, so the relay kept buffering the client both ways with the backlog age bound off,
            // the rest of a crew was never un-frozen, and RespawnSwitch never released its SwitchLock.
            Exception? failure = null;
            if (healthy)
                try
                {
                    ensureBindingCurrent();
                }
                catch (Exception e)
                {
                    failure = e;
                }
            lock (relayLock)
            {
                healthy = failure == null && routeHealthy();
                if (failure != null)
                    report(failure);
                if (healthy && !bindingCurrent())
                    continue;
                clearSwitching();
                completion();
                return healthy;
            }
        }
    }

    private void StartControl()
    {
        if (_options.Control == null)
            return;

        _control = new HttpListener();
        // T-0321: a LAN --control also listens on 127.0.0.1:<port>, so every loopback tool keeps working unchanged;
        // the credential is decided per request from the prefix it arrived on (LoopbackExempt).
        string[] prefixes = ClusterProtocol.ClusterNet.ControlPrefixes(
            _options.Control.Address,
            _options.Control.Port,
            "/"
        );
        foreach (string prefix in prefixes)
            _control.Prefixes.Add(prefix);
        _control.Start();
        // T-0324: without TCP_NODELAY a 16-65 KB Content-Length response (or a chunked tail) waited ~44 ms for the
        // client's delayed ACK on a same-host kept-alive connection.
        ClusterProtocol.HttpListenerNoDelay.Apply(_control, Console.WriteLine);
        _controlThread = new Thread(ControlLoop) { Name = "Gateway-Control", IsBackground = true };
        _controlThread.Start();
        Console.WriteLine(
            $"Gateway control listening on {_options.Control}"
                + (prefixes.Length > 1 ? $" and 127.0.0.1:{_options.Control.Port} (loopback)" : "")
        );
    }

    internal CostModel CurrentCostModel => _costModel;

    /// <summary>
    /// #1278 (F35): POST /balance/cost-model runs on the thread pool, so two overrides can race. Unfenced, both read the
    /// same model and the later write drops the earlier one's field; under the lock each applies on top of the other.
    /// </summary>
    internal CostModel OverrideCostModel(IEnumerable<KeyValuePair<string, string>> overrides)
    {
        lock (_costModelSwap)
            return _costModel = CostModel.WithOverrides(_costModel, overrides);
    }

    private void ControlLoop()
    {
        while (_running && _control != null)
        {
            try
            {
                HttpListenerContext context = _control.GetContext();
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        HandleControl(context);
                    }
                    catch (Exception e)
                    {
                        Console.Error.WriteLine("Control request failed: " + e);
                    }
                });
            }
            catch (HttpListenerException)
            {
                return;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("Control failed: " + e);
            }
        }
    }

    private void HandleControl(HttpListenerContext context)
    {
        // T-0411: a request the listener already refused with 411 must not run: the caller was told it failed.
        if (
            ClusterProtocol.HttpListenerLengthRequired.AlreadyAnswered(
                context.Request.HttpMethod,
                context.Request.Headers["Content-Length"],
                context.Request.Headers["Transfer-Encoding"]
            )
        )
        {
            Console.Error.WriteLine(
                "Control request refused: "
                    + ClusterProtocol.HttpListenerLengthRequired.Describe(
                        context.Request.HttpMethod,
                        context.Request.Url?.AbsolutePath
                    )
            );
            return;
        }
        try
        {
            string path = context.Request.Url?.AbsolutePath.TrimEnd('/') ?? string.Empty;
            try
            {
                _registry?.EnsurePersistenceHealthy();
            }
            catch (IOException)
            {
                WriteAdminError(
                    context,
                    503,
                    "registry_persistence_failed",
                    "Registry requires restart and durable recovery."
                );
                return;
            }
            // T-0321 P4 fault injection: a silenced host's nodes and executor get no answer at all (a cut, not a refusal).
            if (FaultSilenced(context, path))
                return;
            if (
                path.Equals(
                    CometWorks.ClusterGateway.AdminContract.V1.ExecutorProtocol.HeartbeatRoute,
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                HandleExecutorRequest(context);
                return;
            }
            if (path == "/registry/plugins/v1")
            {
                HandlePluginOperation(context, path);
                return;
            }
            if (path.Equals(SkinCheckRoute, StringComparison.OrdinalIgnoreCase))
            {
                HandleSkinCheck(context, path);
                return;
            }
            if (IsAdminRequestPath(path))
            {
                // The admin contract has its own credential resolution: scoped tokens from the
                // token file are valid here even though the legacy routes do not know them.
                AdminActor? actor = ResolveAdminActor(context);
                string? refusal = null;
                // SE-1197: a node acting for an admin is held to the moderator rules even where loopback would let
                // it in unauthenticated; an admin token (Quasar, the CLI) never names a moderator.
                if (
                    context.Request.Headers[ClusterProtocol.ClusterNet.ModeratorHeader] != null
                    && actor is null or { Name: "loopback" }
                )
                    actor = NodeModerator(context, path, loopback: actor != null, out refusal);
                if (actor == null && refusal != null)
                {
                    WriteAdminError(context, 403, "moderator_refused", refusal);
                    return;
                }
                if (actor == null)
                {
                    context.Response.Headers["WWW-Authenticate"] = "Bearer";
                    WriteAdminError(
                        context,
                        401,
                        "bearer_token_required",
                        "A valid admin bearer token is required."
                    );
                    return;
                }
                HandleAdminRequest(context, path, actor);
                return;
            }
            if (
                (
                    _options.AdminToken is not null
                    || _adminTokens is not null
                    || _options.Control != null && !IPAddress.IsLoopback(_options.Control.Address)
                )
                && !LoopbackExempt(context)
                && !Authorized(context)
                && !NodeAuthorized(context, path)
            )
            {
                RefuseControlCredential(context, path);
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.Equals("/transport/status", StringComparison.OrdinalIgnoreCase)
            )
            {
                WriteJson(context, 200, TransportStatus());
                return;
            }
            // T-0391: read or override the balancer's cost model live, e.g. POST /balance/cost-model?ClientBoundMaxMembers=0.
            // Not persisted: a restart reads --cost-model again.
            if (
                path.Equals("/balance/cost-model", StringComparison.OrdinalIgnoreCase)
                && (context.Request.HttpMethod == "GET" || context.Request.HttpMethod == "POST")
            )
            {
                if (context.Request.HttpMethod == "POST")
                {
                    var overrides = context
                        .Request.QueryString.AllKeys.Where(key => key != null)
                        .Select(key => new KeyValuePair<string, string>(
                            key!,
                            context.Request.QueryString[key] ?? ""
                        ))
                        .ToArray();
                    if (overrides.Length == 0)
                        throw new ArgumentException(
                            "POST /balance/cost-model needs at least one Field=value"
                        );
                    CostModel after = OverrideCostModel(overrides);
                    Console.WriteLine(
                        $"Cost model overridden live ({string.Join(", ", overrides.Select(o => o.Key + "=" + o.Value))}): {JsonSerializer.Serialize(after)}"
                    );
                    WriteJson(context, 200, after);
                    return;
                }
                WriteJson(context, 200, _costModel);
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.Equals("/diag", StringComparison.OrdinalIgnoreCase)
            )
            {
                WriteJson(context, 200, DiagSnapshot(context));
                return;
            }
            // The ban and kick books are cluster-scoped and authoritative at the perimeter
            // (Security.md §3.4), so admin actions on them land here, not on a node.
            if (
                context.Request.HttpMethod == "POST"
                && path.Equals("/admission/ban", StringComparison.OrdinalIgnoreCase)
            )
            {
                ulong user = ulong.Parse(Required(context, "user"));
                bool banned = context.Request.QueryString["banned"] != "false";
                _admission.Ban(user, banned);
                if (banned && _clients.TryGetValue(user, out ClientSession? bannedSession))
                    ForceReconnect(bannedSession, "banned-by-admins");
                Console.WriteLine($"Admin {(banned ? "banned" : "unbanned")} user {user}");
                WriteJson(context, 200, new { user, banned });
                return;
            }
            if (
                context.Request.HttpMethod == "POST"
                && path.Equals("/admission/kick", StringComparison.OrdinalIgnoreCase)
            )
            {
                ulong user = ulong.Parse(Required(context, "user"));
                // An admin kick is punitive and arms the anti-flap cooldown. A §6.6 control-liveness
                // forced reconnect is the opposite: the player is being rescued, and the remedy is
                // that they come straight back through the vanilla join path. Sending it down the
                // punitive path locked the stuck player out for the whole KickTimeout - the fix
                // undoing the very promise it exists to keep.
                bool reconnect = string.Equals(
                    context.Request.QueryString["reason"],
                    "reconnect",
                    StringComparison.OrdinalIgnoreCase
                );
                // SE-1199: a node names why it gives a client up (cause=spawn-switch-restore-failed); the
                // control-liveness rescue sends none. Logged and listed in recentDisconnects only.
                string cause =
                    context.Request.QueryString["cause"] is { Length: > 0 and <= 64 } named
                    && named.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
                        ? named
                        : "control-liveness-reconnect";
                if (!reconnect)
                    _admission.Kick(user);
                if (_clients.TryGetValue(user, out ClientSession? kicked))
                    ForceReconnect(kicked, reconnect ? cause : "kicked-by-admins");
                Console.WriteLine(
                    reconnect
                        ? $"Forced reconnect for user {user} ({cause}); admission cooldown not armed"
                        : $"Admin kicked user {user}"
                );
                WriteJson(
                    context,
                    200,
                    new
                    {
                        user,
                        kicked = true,
                        cooldown = !reconnect,
                    }
                );
                return;
            }
            // Security.md §9 items 1-2: every rejection path and the mid-session revocation have to
            // be exercised, and Steam issues no VAC ban, expired licence or replayed ticket on
            // demand. With no user this arms a one-shot override of the next real verdict (the
            // rejection paths, with a real client and a real ticket); with a user it injects the
            // verdict into that live session (the revocation path). Debug frontend only - the same
            // fail-closed gate as accept-all admission (§3.6).
            if (
                context.Request.HttpMethod == "POST"
                && path.Equals("/admission/test-ticket-verdict", StringComparison.OrdinalIgnoreCase)
            )
            {
                if (!_options.DirectFrontend || !SteamEnabled)
                    throw new ArgumentException(
                        "Test ticket verdicts require --direct and a Steam frontend"
                    );
                var result = Enum.Parse<JoinResult>(Required(context, "result"), ignoreCase: true);
                string? user = context.Request.QueryString["user"];
                if (user == null)
                {
                    Volatile.Write(ref _armedTicketVerdict, (int)result);
                    WriteJson(context, 200, new { armed = result.ToString() });
                    return;
                }
                ulong userId = ulong.Parse(user);
                if (!_clients.ContainsKey(userId))
                    throw new ArgumentException($"No client session for {userId}");
                Console.WriteLine($"Injecting ticket verdict {result} for client {userId} (test)");
                OnSteamTicket(userId, result, 0);
                WriteJson(context, 200, new { user = userId, injected = result.ToString() });
                return;
            }
            // SE1-0084: a node's member entered or left the fast state; pull every report now (AutomaticHandoverLoop).
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/report-now", StringComparison.OrdinalIgnoreCase)
            )
            {
                _passNow.Set();
                FastPartitionCounters.PassRequest();
                WriteJson(context, 200, new { requested = true });
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals("/registry/status", StringComparison.OrdinalIgnoreCase)
            )
            {
                WriteJson(context, 200, _registry.Status());
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals("/registry/node-plan", StringComparison.OrdinalIgnoreCase)
            )
            {
                WriteJson(context, 200, _registry.NodePlan());
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/node-plan", StringComparison.OrdinalIgnoreCase)
            )
            {
                _registry.EnsureLegacyExecutorAllowed();
                NodeSlotRequest request = ReadJson<NodeSlotRequest>(context);
                WriteJson(
                    context,
                    200,
                    _registry.PutNodeSlot(
                        request.SlotKey,
                        request.Host,
                        request.Role,
                        request.Desired
                    )
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/executors/heartbeat", StringComparison.OrdinalIgnoreCase)
            )
            {
                ExecutorHeartbeatRequest request = ReadJson<ExecutorHeartbeatRequest>(context);
                WriteJson(
                    context,
                    200,
                    _registry.ExecutorHeartbeat(request.Executor, request.Observations)
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/shutdown/graceful", StringComparison.OrdinalIgnoreCase)
            )
            {
                double timeout = PositiveSeconds(context, "timeoutSeconds", 900);
                double forceAfter = PositiveSeconds(context, "forceAfterSeconds", 900);
                WriteJson(
                    context,
                    200,
                    ShutdownCluster(
                        false,
                        TimeSpan.FromSeconds(timeout),
                        TimeSpan.FromSeconds(forceAfter)
                    )
                );
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    Thread.Sleep(100);
                    Stop();
                });
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/shutdown/emergency", StringComparison.OrdinalIgnoreCase)
            )
            {
                double timeout = PositiveSeconds(context, "timeoutSeconds", 30);
                WriteJson(
                    context,
                    200,
                    ShutdownCluster(true, TimeSpan.FromSeconds(timeout), TimeSpan.Zero)
                );
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    Thread.Sleep(100);
                    Stop();
                });
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/checkpoint", StringComparison.OrdinalIgnoreCase)
            )
            {
                _registry.Checkpoint();
                WriteJson(context, 200, _registry.Status());
                return;
            }
            // SE-2446: the storage service's question before a node's write. 200 a member, 409 not (any more).
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals("/registry/nodes/member", StringComparison.OrdinalIgnoreCase)
            )
            {
                bool member = _registry.IsMember(
                    Required(context, "node"),
                    long.Parse(Required(context, "epoch"))
                );
                // The service lets a member's last verdict stand for less than this while the Gateway is away.
                context.Response.Headers["X-Lease-Ttl-Seconds"] =
                    _registry.LeaseTtl.TotalSeconds.ToString(
                        System.Globalization.CultureInfo.InvariantCulture
                    );
                WriteJson(context, member ? 200 : 409, new { member });
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/nodes", StringComparison.OrdinalIgnoreCase)
            )
            {
                NodeRegistration registered = _registry.RegisterNode(
                    ReadJson<NodeJoinRequest>(context)
                );
                // §2: a relaunched or rotated node starts with the current handover-config document.
                System.Text.Json.Nodes.JsonObject registration = (System.Text.Json.Nodes.JsonObject)
                    System.Text.Json.JsonSerializer.SerializeToNode(registered)!;
                registration["HandoverConfig"] = System.Text.Json.JsonSerializer.SerializeToNode(
                    _registry.HandoverConfig()
                );
                registration["MaintenanceId"] = _registry.MaintenanceId ?? string.Empty;
                WriteJson(context, 200, registration);
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/network-id-blocks", StringComparison.OrdinalIgnoreCase)
            )
            {
                WriteJson(
                    context,
                    200,
                    _registry.AllocateNetworkIdBlock(
                        Required(context, "node"),
                        long.Parse(Required(context, "epoch"))
                    )
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals("/registry/network-id-blocks", StringComparison.OrdinalIgnoreCase)
            )
            {
                WriteJson(context, 200, _registry.NetworkIdBlocks());
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/entity-id-ranges", StringComparison.OrdinalIgnoreCase)
            )
            {
                WriteJson(
                    context,
                    200,
                    _registry.AllocateEntityIdRange(
                        Required(context, "node"),
                        long.Parse(Required(context, "epoch"))
                    )
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals("/registry/entity-id-ranges", StringComparison.OrdinalIgnoreCase)
            )
            {
                WriteJson(context, 200, _registry.EntityIdRanges());
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals("/registry/client-diagnostics", StringComparison.OrdinalIgnoreCase)
            )
            {
                string node = Required(context, "node");
                long epoch = long.Parse(
                    Required(context, "epoch"),
                    System.Globalization.CultureInfo.InvariantCulture
                );
                WriteJson(context, 200, _registry.ClientDiagnostics(node, epoch));
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals("/registry/nodes", StringComparison.OrdinalIgnoreCase)
            )
            {
                WriteJson(context, 200, _registry.Nodes());
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals("/registry/world-authority", StringComparison.OrdinalIgnoreCase)
            )
            {
                WriteJson(context, 200, _registry.WorldAuthority());
                return;
            }
            if (
                _registry != null
                && path.Equals(
                    "/registry/world-authority/standby",
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                // SE-2096: the standby World Authority asks here until a swap promotes it; GET shows it.
                // SE-2155: a stopping cluster tells it to end, so it exits cleanly instead of being refused.
                if (context.Request.HttpMethod == "POST" && _registry.StandbyStops)
                    WriteJson(context, 200, new { Promote = false, Stop = true });
                else if (context.Request.HttpMethod == "POST")
                    WriteJson(
                        context,
                        200,
                        new
                        {
                            Promote = _registry.StandbyPoll(ReadJson<NodeJoinRequest>(context)),
                            Stop = false,
                        }
                    );
                else
                    WriteJson(
                        context,
                        200,
                        new { Standby = _registry.Standby(), Frozen = _globalFrozen }
                    );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/client-routes", StringComparison.OrdinalIgnoreCase)
            )
            {
                WriteJson(
                    context,
                    200,
                    _registry.RouteClient(
                        ulong.Parse(Required(context, "client")),
                        ulong.Parse(Required(context, "partition")),
                        long.TryParse(context.Request.QueryString["entity"], out long entity)
                            ? entity
                            : 0
                    )
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals("/registry/client-routes", StringComparison.OrdinalIgnoreCase)
            )
            {
                WriteJson(
                    context,
                    200,
                    _registry.ResolveClientRoute(ulong.Parse(Required(context, "client")))
                        ?? throw new ArgumentException("Client route is unavailable")
                );
                return;
            }
            if (
                _registry != null
                && path.Equals("/registry/character-homes", StringComparison.OrdinalIgnoreCase)
            )
            {
                // Where a client's character lives, so a rejoin can be answered with the node holding
                // the body instead of the default backend (Clustering §6.4). Nodes report it for the
                // players they host; the last report survives the log-off, which is the whole point.
                ulong homeClient = ulong.Parse(Required(context, "client"));
                if (context.Request.HttpMethod == "GET")
                {
                    WriteJson(
                        context,
                        200,
                        _registry.GetCharacterHome(homeClient)
                            ?? throw new ArgumentException(
                                $"No character home for client {homeClient}"
                            )
                    );
                    return;
                }
                if (IsControlVerb(context))
                {
                    try
                    {
                        long version = _registry.SetCharacterHome(
                            homeClient,
                            long.Parse(Required(context, "identity")),
                            long.Parse(Required(context, "entity")),
                            ulong.Parse(Required(context, "partition")),
                            Required(context, "node"),
                            long.Parse(Required(context, "epoch")),
                            long.Parse(Required(context, "generation")),
                            long.Parse(Required(context, "expectedVersion")),
                            long.Parse(Required(context, "expectedWriteRevision"))
                        );
                        WriteJson(
                            context,
                            200,
                            new
                            {
                                stored = true,
                                version,
                                writeRevision = _registry
                                    .GetCharacterHome(homeClient)!
                                    .WriteRevision,
                            }
                        );
                    }
                    catch (RegistryConflictException error)
                    {
                        CharacterHome? current = _registry.GetCharacterHome(homeClient);
                        WriteJson(
                            context,
                            409,
                            new
                            {
                                stored = false,
                                error = error.Message,
                                version = current?.Version ?? 0,
                                writeRevision = current?.WriteRevision ?? 0,
                            }
                        );
                    }
                    return;
                }
            }
            if (
                _registry != null
                && path.Equals("/registry/character-reaps", StringComparison.OrdinalIgnoreCase)
            )
            {
                if (context.Request.HttpMethod == "GET")
                    WriteJson(
                        context,
                        200,
                        _registry.PendingCharacterReaps(
                            Required(context, "node"),
                            long.Parse(Required(context, "epoch"))
                        )
                    );
                else if (context.Request.HttpMethod == "POST")
                    WriteJson(
                        context,
                        200,
                        _registry.AuthorizeCharacterReap(
                            ulong.Parse(Required(context, "client")),
                            long.Parse(Required(context, "identity")),
                            long.Parse(Required(context, "entity")),
                            Required(context, "node"),
                            long.Parse(Required(context, "epoch")),
                            ulong.Parse(Required(context, "partition")),
                            long.Parse(Required(context, "generation")),
                            long.Parse(Required(context, "homeVersion")),
                            long.Parse(Required(context, "writeRevision"))
                        )
                    );
                else
                    throw new ArgumentException("Character reap expects GET or POST");
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals(
                    "/registry/character-reaps/resolve",
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                using var reader = new StreamReader(context.Request.InputStream);
                var permit =
                    JsonSerializer.Deserialize<ClusterProtocol.CharacterReapPermit>(
                        reader.ReadToEnd()
                    ) ?? throw new ArgumentException("Character reap permit is required");
                _registry.ResolveCharacterReap(ulong.Parse(Required(context, "client")), permit);
                WriteJson(context, 200, new { resolved = true });
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals("/registry/lobby-landing", StringComparison.OrdinalIgnoreCase)
            )
            {
                // !lobby on a node that does not serve the lobby station: where its owner lands guests.
                if (_registry.AccessLobbyLanding() is { } lobbyLanding)
                    WriteJson(
                        context,
                        200,
                        new
                        {
                            x = lobbyLanding.X,
                            y = lobbyLanding.Y,
                            z = lobbyLanding.Z,
                        }
                    );
                else
                    WriteJson(context, 404, new { error = "The lobby is not ready." });
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/teleport-intents", StringComparison.OrdinalIgnoreCase)
            )
            {
                // Partitioning.md §7.4: the node that just teleported (or admin-moved) a character
                // registers the client here, so the co-location that resolves the resulting cross-node
                // gap moves the CHARACTER side to the destination's owner instead of §7.5-pricing the
                // encounter (which would pull a small destination partition to the player).
                ulong travellingClient = ulong.Parse(Required(context, "client"));
                lock (_teleportIntents)
                    _teleportIntents[travellingClient] = DateTimeOffset.UtcNow;
                WriteJson(context, 200, new { accepted = true, client = travellingClient });
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/pull-demands", StringComparison.OrdinalIgnoreCase)
            )
            {
                // WA-4/WA-6 on-demand partition pull: a node reports that a client it hosts demanded a grid
                // another node antenna-publishes. The gateway owns the transfer: a fenced clientless handover
                // of the grid's partition to the demanding node, after which vanilla on-demand replication
                // serves the client's next attempt. Clientless refuses partitions holding clients by design.
                ulong pullPartition = ulong.Parse(Required(context, "partition"));
                string pullSource = Required(context, "source");
                string pullTarget = Required(context, "target");
                PartitionOwnership pullOwner;
                try
                {
                    pullOwner = _registry.GetPartitionOwner(pullPartition);
                }
                catch (Exception)
                {
                    // A demand can race the owner's death and lease expiry; refuse it cleanly - the
                    // caller retries after recovery reassigns the partition.
                    WriteJson(
                        context,
                        200,
                        new { accepted = false, reason = "partition ownership is unavailable" }
                    );
                    return;
                }
                if (pullOwner.Node != pullSource)
                {
                    WriteJson(
                        context,
                        200,
                        new
                        {
                            accepted = false,
                            reason = "partition is not owned by the reported source",
                        }
                    );
                    return;
                }
                NodeRegistration? pullSourceNode = _registry
                    .Nodes()
                    .SingleOrDefault(node =>
                        node.Node == pullSource
                        && node.Role == NodeRole.Regular
                        && node.State == NodeState.Active
                    );
                NodeRegistration? pullTargetNode = _registry
                    .Nodes()
                    .SingleOrDefault(node =>
                        node.Node == pullTarget
                        && node.Role == NodeRole.Regular
                        && node.State == NodeState.Active
                    );
                if (
                    pullSourceNode?.ControlEndpoint == null
                    || pullTargetNode?.ControlEndpoint == null
                )
                {
                    WriteJson(
                        context,
                        200,
                        new
                        {
                            accepted = false,
                            reason = "source or target node is not active with a control endpoint",
                        }
                    );
                    return;
                }
                // Read the source now: a pin may be newer than the scheduler's cached report.
                if (
                    GetPartitions(StripScheme(pullSourceNode.ControlEndpoint))
                        .Partitions.Any(p =>
                            p.Id == pullPartition && p.RemoteUsers is { Length: > 0 }
                        ) || _registry.HasRemoteUse(pullPartition)
                )
                {
                    WriteJson(context, 200, new { accepted = false, reason = "remote-use" });
                    return;
                }
                lock (_pullLock)
                {
                    if (
                        _pullCooldowns.TryGetValue(pullPartition, out DateTimeOffset lastPull)
                        && DateTimeOffset.UtcNow - lastPull < TimeSpan.FromSeconds(60)
                    )
                    {
                        WriteJson(context, 200, new { accepted = false, reason = "cooldown" });
                        return;
                    }
                    _pullCooldowns[pullPartition] = DateTimeOffset.UtcNow;
                }
                // T-0296 r3: a retiring target is draining; the scale-in pass would pin the pulled partition straight out again.
                if (_registry.IsRetiring(pullTarget))
                {
                    WriteJson(
                        context,
                        200,
                        new
                        {
                            accepted = false,
                            reason = "the target node is retiring (draining for node control)",
                        }
                    );
                    return;
                }
                Console.WriteLine(
                    $"Pull demand partition {pullPartition} {pullSource} -> {pullTarget}"
                        + $" grid {context.Request.QueryString["grid"]} client {context.Request.QueryString["client"]}"
                );
                WaitRotation("pull", pullPartition, true);
                try
                {
                    if (_registry?.MaintenanceId != null)
                        throw new RegistryBusyException("Maintenance pause in progress");
                    WhenRegistryApplied(
                            pullPartition,
                            () =>
                                FencedClientlessHandover(
                                    StripScheme(pullSourceNode.ControlEndpoint),
                                    StripScheme(pullTargetNode.ControlEndpoint),
                                    EndpointParser.Parse(
                                        pullTargetNode.Endpoint,
                                        DirectTransportConstants.DefaultPort
                                    ),
                                    pullPartition
                                ),
                            roundTrip: LinkRoundTrip()
                        )
                        .GetAwaiter()
                        .GetResult();
                }
                catch (Exception exception)
                {
                    // The source can die between its last heartbeat and the fenced handover (it still
                    // reads as Active here). Nothing was transferred - refuse cleanly; the caller's
                    // retry lands after recovery reassigns the partition.
                    Console.WriteLine(
                        $"Pull demand partition {pullPartition} refused: {exception.Message}"
                    );
                    WriteJson(
                        context,
                        200,
                        new
                        {
                            accepted = false,
                            reason = exception.Message == "remote-use"
                                ? "remote-use"
                                : "the source node did not serve the handover",
                        }
                    );
                    return;
                }
                finally
                {
                    _rotation.Release();
                }
                WriteJson(
                    context,
                    200,
                    new
                    {
                        accepted = true,
                        partition = pullPartition,
                        source = pullSource,
                        target = pullTarget,
                    }
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals("/registry/pod-placement", StringComparison.OrdinalIgnoreCase)
            )
            {
                // WA-6 pod placement: a respawn-ship spawn creates its own fresh partition, so unlike a
                // medbay respawn it can execute anywhere - place it on the least-loaded node.
                PartitionOwnership[] placementPartitions = _registry.Partitions();
                NodeRegistration[] placementCandidates = _registry
                    .Nodes()
                    .Where(node =>
                        node.Role == NodeRole.Regular
                        && node.State == NodeState.Active
                        && node.Serving
                        && !node.Spare
                        && !string.IsNullOrWhiteSpace(node.ControlEndpoint)
                    )
                    .ToArray();
                if (placementCandidates.Length == 0)
                {
                    WriteJson(
                        context,
                        404,
                        new { error = "no active regular node for pod placement" }
                    );
                    return;
                }
                // Partition count is the simulation-load signal; attached clients break ties (a node
                // already streaming to players is more loaded than an idle peer with the same
                // partition count), then node id for a stable total order. Count each CONNECTED
                // client through its live route with the durable character home as fallback: the
                // live map lags respawn/backend churn (the recovery auto-pick had the same
                // blindness), and a departed client's stale route must not count either.
                ulong[] placementClients = _clients
                    .Keys.Select(client =>
                        _registry.GetClientPartition(client)?.Partition
                        ?? _registry.GetCharacterHome(client)?.Partition
                        ?? 0UL
                    )
                    .Where(partition => partition != 0)
                    .ToArray();
                Func<NodeRegistration, int> clientsOn = node =>
                    placementClients.Count(client =>
                        placementPartitions.Any(partition =>
                            partition.Partition == client
                            && partition.Node == node.Node
                            && partition.Epoch == node.Epoch
                        )
                    );
                NodeRegistration placementTarget = placementCandidates
                    .OrderBy(node =>
                        placementPartitions.Count(partition =>
                            partition.Node == node.Node && partition.Epoch == node.Epoch
                        )
                    )
                    .ThenBy(clientsOn)
                    .ThenBy(node => node.Node, StringComparer.Ordinal)
                    .First();
                int placementLoad = placementPartitions.Count(partition =>
                    partition.Node == placementTarget.Node
                    && partition.Epoch == placementTarget.Epoch
                );
                Console.WriteLine(
                    $"Pod placement -> {placementTarget.Node} ({placementLoad} partitions, {clientsOn(placementTarget)} clients)"
                );
                WriteJson(
                    context,
                    200,
                    new { node = placementTarget.Node, partitions = placementLoad }
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/respawns/switch", StringComparison.OrdinalIgnoreCase)
            )
            {
                RespawnSwitchRequest request = ReadJson<RespawnSwitchRequest>(context);
                WriteJson(
                    context,
                    200,
                    RespawnSwitch(
                            ResolveSession(request.UserId),
                            request,
                            context.Request.Headers["Authorization"] ?? string.Empty
                        )
                        .GetAwaiter()
                        .GetResult()
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/peer-rejections", StringComparison.OrdinalIgnoreCase)
            )
            {
                HandlePeerRejection(context);
                return;
            }
            if (
                _registry != null
                && path.Equals("/registry/unit-ledgers", StringComparison.OrdinalIgnoreCase)
            )
            {
                HandleUnitLedgers(context);
                return;
            }
            if (
                _registry != null
                && path.StartsWith("/registry/unit-copies", StringComparison.OrdinalIgnoreCase)
            )
            {
                HandleUnitCopies(context, path); // SE-2942
                return;
            }
            if (
                _registry != null
                && path.StartsWith("/registry/units", StringComparison.OrdinalIgnoreCase)
            )
            {
                HandleUnits(context, path);
                return;
            }
            if (
                _registry != null
                && path.StartsWith("/registry/character-units", StringComparison.OrdinalIgnoreCase)
            )
            {
                HandleCharacterUnits(context, path);
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals("/registry/handover-config", StringComparison.OrdinalIgnoreCase)
            )
            {
                WriteJson(context, 200, _registry.HandoverConfig());
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals(
                    "/registry/offline-accounting-clock",
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                WriteJson(
                    context,
                    200,
                    (object?)_registry.AccountingClock("", 0, null) ?? new { unavailable = true }
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals(
                    "/registry/offline-accounting-sun",
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                WriteJson(
                    context,
                    200,
                    _registry.AccountingSun(
                        Required(context, "epoch"),
                        long.Parse(Required(context, "from")),
                        long.Parse(Required(context, "through"))
                    )
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals(
                    "/registry/offline-accounting-clock",
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                var request = ReadJson<AccountingClockRequest>(context);
                WriteJson(
                    context,
                    200,
                    _registry.AccountingClock(request.Node, request.Epoch, request.Sample)
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/nodes/heartbeat", StringComparison.OrdinalIgnoreCase)
            )
            {
                HeartbeatRequest request = ReadJson<HeartbeatRequest>(context);
                var beat = Stopwatch.StartNew();
                NodeRegistration node = _registry.Heartbeat(
                    request.Node,
                    request.Epoch,
                    request.Ownerships,
                    request.ClientPartitions,
                    request.SimulationFrame,
                    request.SaveFailure,
                    request.RecoveryCapacity,
                    request.Quarantined,
                    request.ProjectedLoad,
                    request.LoadCapacity,
                    request.RecoveryLoadsPending,
                    request.Serving,
                    request.DeploymentRevision,
                    request.ConfigurationVerified,
                    request.ConfigurationFailure,
                    request.Liveness,
                    request.AccessLobby,
                    request.LobbySpawn,
                    request.RecoveryClaimsLoading,
                    request.MaintenanceId,
                    request.MaintenancePulse
                );
                if (request.VoxelBehind is bool voxelBehind)
                    _voxelBehind[node.Node] = voxelBehind;
                if (!request.Liveness)
                    _registry.ReportRemoteUse(
                        request.Node,
                        request.Epoch,
                        request.Ownerships,
                        request.RemoteUsers
                    );
                if (request.ServerData != null)
                    ReportServerData(request.Node, request.ServerData);
                if (request.Hitches != null)
                    foreach (HitchReport hitch in request.Hitches)
                        _handoverTelemetry.Hitch(
                            hitch.TransferId,
                            request.Node,
                            hitch.Phase,
                            hitch.Ms,
                            hitch.Utc,
                            hitch.PhaseMs
                        );
                double gatewayMilliseconds = Stopwatch.GetTimestamp() * 1000d / Stopwatch.Frequency;
                if (
                    node.Role == NodeRole.WA
                    && request.AuthorityMilliseconds is double authorityMilliseconds
                )
                {
                    lock (_authorityClockLock)
                    {
                        if (node.AuthorityGeneration >= _authorityClockGeneration)
                        {
                            if (_authorityClockGeneration > 0)
                                authorityMilliseconds = Math.Max(
                                    authorityMilliseconds,
                                    _authorityClockMilliseconds
                                        + gatewayMilliseconds
                                        - _authorityClockObservedMilliseconds
                                );
                            _authorityClockGeneration = node.AuthorityGeneration;
                            _authorityClockMilliseconds = authorityMilliseconds;
                            _authorityClockObservedMilliseconds = gatewayMilliseconds;
                        }
                    }
                }
                string? pause = _registry.MaintenanceId;
                // SE-2934: the node's region host by the relays' names, its slot's host under Quasar.
                string? regionHost = _registry.RegionHostOf(node);
                WorldAuthority authority = _registry.WorldAuthority();
                double? currentAuthorityMilliseconds = null;
                lock (_authorityClockLock)
                    if (authority.Node != null && _authorityClockGeneration == authority.Generation)
                        currentAuthorityMilliseconds =
                            _authorityClockMilliseconds
                            + gatewayMilliseconds
                            - _authorityClockObservedMilliseconds;
                UnitMessage[] units = _registry.UnitHeartbeat(node.Node, node.Epoch, request.Units);
                _registry.ReportCharacters(node.Node, node.Epoch, request.Characters);
                PartitionVersion[] accepted = _registry
                    .PartitionsOwnedBy(node.Node, node.Epoch)
                    .Select(x => new PartitionVersion(x.Partition, x.Generation))
                    .ToArray();
                WriteJson(
                    context,
                    200,
                    new HeartbeatResponse(
                        node.Node,
                        node.Epoch,
                        node.Endpoint,
                        node.Registered,
                        node.State,
                        node.LeaseExpires,
                        node.ForceDrainAt,
                        node.Role,
                        node.AuthorityGeneration,
                        authority.Generation,
                        accepted,
                        request.LocalSendMilliseconds,
                        gatewayMilliseconds,
                        currentAuthorityMilliseconds,
                        _registry.HandoverConfigRevision,
                        _registry.ShuttingDown,
                        // SE-2096: an Empty World Authority serving its Final to its successor has no clock to report.
                        AccountingClock: _registry.AccountingClock(
                            node.Node,
                            node.Epoch,
                            node.State == NodeState.Empty ? null : request.AccountingClock
                        ),
                        ServerDataWanted: _admission.ServerData == null,
                        Lobby: node.Role == NodeRole.WA ? _registry.LobbyStatus().Anchor : null,
                        LobbyPartition: _registry.LobbyPartition(),
                        GlobalFreeze: _globalFrozen,
                        MaintenanceId: pause ?? string.Empty,
                        WaSwap: node.Role == NodeRole.WA && node.Node == _swapClosing,
                        GatewayInstance: GatewayInstanceId,
                        LinkLossHoldSeconds: _registry.LinkLossHoldSecondsFor(regionHost),
                        RegionHostHoldSeconds: _registry.RegionHostHoldSecondsFor(regionHost),
                        RegionFetchShare: RegionFetchShare(
                            _registry.Nodes(),
                            _voxelBehind,
                            node.Host
                        ),
                        LeaseMilliseconds: (long)
                            _registry.LeaseGuarantee(node.Node).TotalMilliseconds,
                        Units: units.Length == 0 ? null : units
                    )
                );
                if (beat.ElapsedMilliseconds >= 1000)
                    Console.WriteLine(
                        $"Heartbeat of {node.Node} took {beat.ElapsedMilliseconds} ms in the Gateway"
                    );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/nodes/close", StringComparison.OrdinalIgnoreCase)
            )
            {
                double seconds =
                    double.TryParse(
                        context.Request.QueryString["forceAfterSeconds"],
                        out double forceAfter
                    )
                    && forceAfter >= 0
                        ? forceAfter
                        : 900;
                WriteJson(
                    context,
                    200,
                    _registry.CloseNode(
                        Required(context, "node"),
                        long.Parse(Required(context, "epoch")),
                        TimeSpan.FromSeconds(seconds)
                    )
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/nodes/empty", StringComparison.OrdinalIgnoreCase)
            )
            {
                WriteJson(
                    context,
                    200,
                    _registry.MarkEmpty(
                        Required(context, "node"),
                        long.Parse(Required(context, "epoch"))
                    )
                );
                return;
            }
            if (
                _registry != null
                && IsControlVerb(context)
                && path.Equals("/registry/scale", StringComparison.OrdinalIgnoreCase)
            )
            {
                // T-0312: GET = status (+ T-0320 per-host targets); POST ?nodes=N is kept one release as a shim for
                // "cluster nodes set <sole host> --serving N" (409 when the cluster has more than one host). force and
                // retire are gone: a decrease is never refused, and the oldest serving node goes first.
                if (context.Request.HttpMethod == "POST")
                {
                    try
                    {
                        _registry.ScaleShim(
                            int.Parse(Required(context, "nodes")),
                            "registry/scale",
                            null
                        );
                    }
                    catch (NodeControlException refused)
                    {
                        WriteJson(
                            context,
                            refused.Status,
                            new { error = refused.Code, message = refused.Message }
                        );
                        return;
                    }
                }
                WriteJson(context, 200, ScaleView());
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/nodes/spare", StringComparison.OrdinalIgnoreCase)
            )
            {
                string spareNode = Required(context, "node");
                bool spare = bool.Parse(Required(context, "spare"));
                WriteJson(
                    context,
                    200,
                    (object?)_registry.SetNodeSpare(spareNode, spare)
                        ?? new { node = spareNode, spare }
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/partitions", StringComparison.OrdinalIgnoreCase)
            )
            {
                string? expected = context.Request.QueryString["expectedGeneration"];
                WriteJson(
                    context,
                    200,
                    _registry.ClaimPartition(
                        ulong.Parse(Required(context, "partition")),
                        Required(context, "node"),
                        long.Parse(Required(context, "epoch")),
                        expected == null ? null : long.Parse(expected)
                    )
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/partition-ids", StringComparison.OrdinalIgnoreCase)
            )
            {
                WriteJson(
                    context,
                    200,
                    _registry.AllocatePartitionIds(
                        Required(context, "node"),
                        long.Parse(Required(context, "epoch")),
                        int.Parse(Required(context, "count"))
                    )
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/topology", StringComparison.OrdinalIgnoreCase)
            )
            {
                TopologyRequest request = ReadJson<TopologyRequest>(context);
                WriteJson(
                    context,
                    200,
                    _registry.ApplyLineage(
                        request.OpId,
                        request.Kind,
                        request.Node,
                        request.Epoch,
                        request.Inputs,
                        request.OutputIds,
                        request.Members,
                        request.ClusterTime,
                        request.Seated
                    )
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals(
                    "/registry/voxel-reset-occupancy",
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                WriteJson(
                    context,
                    200,
                    VoxelResetOccupancy.Build(
                        DateTime.UtcNow,
                        null,
                        _registry.OfflinePartitions(0).Partitions,
                        _registry.LivePartitions(),
                        _voxelResetMemory,
                        _registry.UnitOccupants()
                    ),
                    redact: false
                );
                return;
            }
            if (path.Equals("/registry/voxel-resets", StringComparison.OrdinalIgnoreCase))
            {
                // SE-1706: per voxel storage, the unix seconds of its newest reset, as the World Authority posts them
                // from its ledger (after each reset and every voxelReset.statusSeconds, so a restarted Gateway
                // refills). GET answers {storage: unixSeconds}; the NPC miners read it to rescan an asteroid.
                if (context.Request.HttpMethod == "POST")
                    foreach (
                        (string storage, long unix) in ReadJson<Dictionary<string, long>>(context)
                    )
                        _voxelResets.AddOrUpdate(storage, unix, (_, old) => Math.Max(old, unix));
                WriteJson(
                    context,
                    200,
                    new SortedDictionary<string, long>(_voxelResets, StringComparer.Ordinal),
                    redact: false
                );
                return;
            }
            if (
                _registry != null
                && path.StartsWith(
                    "/registry/partitions/offline",
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                HandleOfflineRoutes(context, path);
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals("/registry/partitions", StringComparison.OrdinalIgnoreCase)
            )
            {
                // ?partition=N: that one row (or []). The whole report is ~40 MB / 232k rows on w32, and a node
                // asking about one partition used to fetch all of it (T-0231).
                string? one = context.Request.QueryString["partition"];
                WriteJson(
                    context,
                    200,
                    _registry.PartitionsReport(
                        only: string.IsNullOrEmpty(one) ? null : ulong.Parse(one)
                    )
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals("/registry/quarantine", StringComparison.OrdinalIgnoreCase)
            )
            {
                WriteJson(context, 200, _registry.QuarantinedPartitions());
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/partitions/release", StringComparison.OrdinalIgnoreCase)
            )
            {
                ulong releasePartition = ulong.Parse(Required(context, "partition"));
                // Same guard as /registry/lineage below: a partition routed to a connected
                // client is not disposable, however empty its node report looks right now -
                // but the report only LAGS the registry for seconds, so the pin expires with
                // the rest of the route-over-report rule. Release is non-destructive: it
                // hands the row to recovery, which resurrects its newest save on a live
                // node, so a stale pin blocking it strands the content AND parks the node
                // (w19 partition 1780: a clean drain Final, reported nowhere, held node-3
                // past its kill deadline). Retirement below keeps the unconditional guard -
                // that one destroys reachability.
                string releaseNode = Required(context, "node");
                if (
                    ReleaseRoutePinApplies(
                        RoutePinStale(releasePartition),
                        _registry.Nodes().FirstOrDefault(x => x.Node == releaseNode)?.State
                    )
                )
                    foreach (ulong releaseClient in _clients.Keys)
                    {
                        if (_registry.RoutedPartition(releaseClient) == releasePartition)
                            throw new RegistryConflictException(
                                $"Partition {releasePartition} is routed to connected client {releaseClient}; refusing release"
                            );
                    }
                WriteJson(
                    context,
                    200,
                    _registry.ReleasePartition(
                        releasePartition,
                        releaseNode,
                        long.Parse(Required(context, "epoch")),
                        long.Parse(Required(context, "generation")),
                        memberless: context.Request.QueryString["memberless"] == "true",
                        failedRecovery: context.Request.QueryString["failed"] == "true"
                    )
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/recoveries/claim", StringComparison.OrdinalIgnoreCase)
            )
            {
                RecoveryRequest request = ReadJson<RecoveryRequest>(context);
                WriteJson(
                    context,
                    200,
                    _registry.ClaimRecoveries(
                        request.Node,
                        request.Epoch,
                        request.Partitions,
                        request.DirectedOnly
                    )
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/leases/expire", StringComparison.OrdinalIgnoreCase)
            )
            {
                WriteJson(context, 200, new { expired = _registry.ExpireLeases() });
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/handovers/begin", StringComparison.OrdinalIgnoreCase)
            )
            {
                HandoverRequest request = ReadJson<HandoverRequest>(context);
                WriteJson(
                    context,
                    200,
                    _registry.Begin(
                        request.Id,
                        request.Partition,
                        request.SourceNode,
                        request.SourceEpoch,
                        request.SourceGeneration,
                        request.TargetNode,
                        request.TargetEpoch
                    )
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/grants", StringComparison.OrdinalIgnoreCase)
            )
            {
                WriteJson(
                    context,
                    200,
                    _registry.IssueGrant(ReadJson<GrantRequest>(context)),
                    redact: false
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/grants/validate", StringComparison.OrdinalIgnoreCase)
            )
            {
                _registry.ValidateGrant(ReadJson<GrantValidation>(context));
                WriteJson(context, 200, new { valid = true });
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.StartsWith("/registry/handovers/", StringComparison.OrdinalIgnoreCase)
            )
            {
                string id = Required(context, "id");
                HandoverRecord handover = path[20..].ToLowerInvariant() switch
                {
                    "activate" => _registry.Activate(id),
                    "commit" => _registry.Commit(id),
                    "abort" => _registry.Abort(id),
                    _ => throw new ArgumentException("Unknown handover action"),
                };
                WriteJson(context, 200, handover);
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.Equals("/registry/handovers/history", StringComparison.OrdinalIgnoreCase)
            )
            {
                WriteJson(context, 200, _handoverTelemetry.Snapshot());
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals("/registry/handovers", StringComparison.OrdinalIgnoreCase)
            )
            {
                string? id = context.Request.QueryString["id"];
                if (id == null)
                    WriteJson(context, 200, _registry.Incomplete());
                else
                {
                    HandoverRecord? handover = _registry.Get(id);
                    WriteJson(
                        context,
                        handover == null ? 404 : 200,
                        handover ?? (object)new { error = "handover not found" }
                    );
                }
                return;
            }
            // TestPlan §1.4 / P3-REC-01: deterministically answer one node's registration, heartbeats,
            // claims and ID allocations with definitive 409s. Debug builds only.
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/debug/reject-node", StringComparison.OrdinalIgnoreCase)
            )
            {
                if (!_options.DirectFrontend)
                    throw new ArgumentException("reject-node requires --direct");
                string slot = Required(context, "slot");
                bool armed = (context.Request.QueryString["mode"] ?? "on") != "off";
                _registry.SetTestRejection(slot, armed);
                WriteJson(context, 200, new { slot, rejected = armed });
                return;
            }
            // Orchestration §3.3: the HandoverBlocked table and its admin clear trigger.
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals("/registry/handover-blocked", StringComparison.OrdinalIgnoreCase)
            )
            {
                WriteJson(context, 200, _registry.HandoverBlocks());
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals(
                    "/registry/handover-blocked/clear",
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                ulong blockedPartition = ulong.Parse(Required(context, "partition"));
                WriteJson(
                    context,
                    200,
                    new
                    {
                        partition = blockedPartition,
                        cleared = _registry.ClearHandoverBlock(blockedPartition),
                    }
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/saves", StringComparison.OrdinalIgnoreCase)
            )
            {
                var metadata = ClusterProtocol.ControlBody.Metadata(context);
                string? sequence = context.Request.QueryString["sequence"];
                if (sequence != null)
                {
                    WriteJson(
                        context,
                        200,
                        _registry.RegisterSave(
                            new SaveId(
                                ulong.Parse(Required(context, "partition")),
                                long.Parse(Required(context, "generation")),
                                long.Parse(sequence)
                            ),
                            Required(context, "node"),
                            long.Parse(Required(context, "epoch")),
                            Enum.Parse<SaveKind>(Required(context, "kind"), true),
                            long.Parse(Required(context, "size")),
                            Required(context, "checksum"),
                            long.Parse(Required(context, "clusterTime")),
                            ClusterProtocol.ControlBody.Required(metadata, "location"),
                            context.Request.QueryString["control"] ?? string.Empty,
                            ParseHomeStamps(metadata["homes"]),
                            int.TryParse(context.Request.QueryString["entities"], out int entities)
                            && entities >= 0
                                ? entities
                                : null
                        )
                    );
                    return;
                }
                ulong[] partitions = ClusterProtocol
                    .ControlBody.Required(metadata, "partitions")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(ulong.Parse)
                    .ToArray();
                string? created = context.Request.QueryString["created"];
                WriteJson(
                    context,
                    200,
                    _registry.RegisterSave(
                        Required(context, "id"),
                        Required(context, "node"),
                        long.Parse(Required(context, "epoch")),
                        long.Parse(Required(context, "generation")),
                        partitions,
                        ClusterProtocol.ControlBody.Required(metadata, "location"),
                        created == null ? DateTimeOffset.UtcNow : DateTimeOffset.Parse(created)
                    )
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/saves/late", StringComparison.OrdinalIgnoreCase)
            )
            {
                // T-0347 (LateSaves.cs): the Finals of a local stop, reported from the writers' journals at the next start.
                WriteJson(
                    context,
                    200,
                    _registry.RegisterLateSaves(
                        Required(context, "node"),
                        long.Parse(Required(context, "epoch")),
                        ReadJson<LateSaveRequest>(context).Saves ?? []
                    )
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/global-saves", StringComparison.OrdinalIgnoreCase)
            )
            {
                var metadata = ClusterProtocol.ControlBody.Metadata(context);
                WriteJson(
                    context,
                    200,
                    _registry.RegisterGlobalSave(
                        new GlobalSaveId(
                            long.Parse(Required(context, "generation")),
                            long.Parse(Required(context, "sequence"))
                        ),
                        Required(context, "node"),
                        long.Parse(Required(context, "epoch")),
                        Enum.Parse<SaveKind>(Required(context, "kind"), true),
                        long.Parse(Required(context, "size")),
                        Required(context, "checksum"),
                        long.Parse(Required(context, "clusterTime")),
                        ClusterProtocol.ControlBody.Required(metadata, "location"),
                        context.Request.QueryString["control"] ?? string.Empty
                    )
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/host-store/adopt", StringComparison.OrdinalIgnoreCase)
            )
            {
                // T-0340 step 7 (HostStoreMove.cs): the host agent's evidence for legacy save files it moved into its host's store.
                WriteJson(
                    context,
                    200,
                    _registry.HostStoreAdopt(ReadJson<HostStoreAdoptRequest>(context))
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals(
                    "/registry/host-store/archived-partitions",
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                WriteJson(
                    context,
                    200,
                    new { partitions = _registry.HostStoreArchivedPartitions() }
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals("/registry/global-saves", StringComparison.OrdinalIgnoreCase)
            )
            {
                WriteJson(context, 200, _registry.GlobalSaves());
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals("/registry/global-saves/newest", StringComparison.OrdinalIgnoreCase)
            )
            {
                GlobalSaveRegistration? save = _registry.NewestGlobalSave();
                WriteJson(
                    context,
                    save == null ? 404 : 200,
                    save ?? (object)new { error = "global save not found" }
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals(
                    "/registry/global-saves/recovery",
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                GlobalSaveRegistration? save = _registry.NewestGlobalSaveForRecovery(
                    context.Request.QueryString["without"]
                );
                WriteJson(
                    context,
                    save == null ? 404 : 200,
                    save ?? (object)new { error = "global save not found" }
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/global-journal", StringComparison.OrdinalIgnoreCase)
            )
            {
                // #1318 (GlobalJournal.cs): the World Authority's commands, journaled before it answers them.
                // SE-2414: an append meant for another Gateway process finds a journal without the entries before it.
                string? instance = context.Request.QueryString["instance"];
                if (!string.IsNullOrEmpty(instance) && instance != GatewayInstanceId)
                {
                    WriteJson(
                        context,
                        412,
                        new
                        {
                            instance = GatewayInstanceId,
                            error = "This Gateway process does not hold the journal of " + instance,
                        }
                    );
                    return;
                }
                WriteJson(
                    context,
                    200,
                    new
                    {
                        appended = _registry.AppendGlobalJournal(
                            Required(context, "node"),
                            long.Parse(Required(context, "epoch")),
                            long.Parse(Required(context, "generation")),
                            ReadJson<GlobalJournalAppend>(context).Entries ?? [],
                            long.Parse(context.Request.QueryString["droppedThrough"] ?? "0")
                        ),
                        instance = GatewayInstanceId,
                    }
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals("/registry/global-journal", StringComparison.OrdinalIgnoreCase)
            )
            {
                // Not redacted: the replacement replays these payloads and results as they were, like the global save holding them.
                GlobalJournalPage page = _registry.GlobalJournal(
                    long.Parse(context.Request.QueryString["after"] ?? "0")
                );
                WriteJson(
                    context,
                    200,
                    new
                    {
                        page.Entries,
                        page.DroppedThrough,
                        Instance = GatewayInstanceId,
                    },
                    redact: false
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/voxel-bases", StringComparison.OrdinalIgnoreCase)
            )
            {
                var metadata = ClusterProtocol.ControlBody.Metadata(context);
                WriteJson(
                    context,
                    200,
                    _registry.RegisterVoxelBase(
                        ClusterProtocol.ControlBody.Required(metadata, "storage"),
                        long.Parse(Required(context, "baseVersion")),
                        long.Parse(Required(context, "tailSeq")),
                        Required(context, "node"),
                        long.Parse(Required(context, "epoch")),
                        long.Parse(Required(context, "generation")),
                        long.Parse(Required(context, "size")),
                        Required(context, "checksum"),
                        ClusterProtocol.ControlBody.Required(metadata, "location")
                    )
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals("/registry/voxel-bases", StringComparison.OrdinalIgnoreCase)
            )
            {
                WriteJson(context, 200, _registry.VoxelBaseCatalog());
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/voxel-journals", StringComparison.OrdinalIgnoreCase)
            )
            {
                var metadata = ClusterProtocol.ControlBody.Metadata(context);
                WriteJson(
                    context,
                    200,
                    _registry.ReportVoxelJournal(
                        new VoxelRef(
                            ClusterProtocol.ControlBody.Required(metadata, "storage"),
                            long.Parse(Required(context, "baseVersion")),
                            long.Parse(Required(context, "tailSeq"))
                        ),
                        Required(context, "node"),
                        long.Parse(Required(context, "epoch")),
                        long.Parse(Required(context, "generation"))
                    )
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals("/registry/voxel-journals", StringComparison.OrdinalIgnoreCase)
            )
            {
                WriteJson(context, 200, _registry.VoxelJournals());
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/voxel-replicas", StringComparison.OrdinalIgnoreCase)
            )
            {
                if (context.Request.HasEntityBody)
                {
                    var recorded = _registry.ReportVoxelReplicas(
                        Required(context, "node"),
                        long.Parse(Required(context, "epoch")),
                        ReadJson<Dictionary<string, long>>(context)
                    );
                    WriteJson(context, 200, new { Count = recorded.Length });
                    return;
                }
                WriteJson(
                    context,
                    200,
                    _registry.ReportVoxelReplica(
                        Required(context, "storage"),
                        Required(context, "node"),
                        long.Parse(Required(context, "epoch")),
                        long.Parse(Required(context, "applied"))
                    )
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals("/registry/voxel-replicas", StringComparison.OrdinalIgnoreCase)
            )
            {
                WriteJson(context, 200, _registry.VoxelReplicas());
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals("/registry/replicas", StringComparison.OrdinalIgnoreCase)
            )
            {
                WriteJson(
                    context,
                    200,
                    _registry.ReplicaWork(
                        Required(context, "node"),
                        long.Parse(Required(context, "epoch"))
                    )
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/saves/holders", StringComparison.OrdinalIgnoreCase)
            )
            {
                var metadata = ClusterProtocol.ControlBody.Metadata(context);
                WriteJson(
                    context,
                    200,
                    _registry.RegisterHolder(
                        new SaveId(
                            ulong.Parse(Required(context, "partition")),
                            long.Parse(Required(context, "generation")),
                            long.Parse(Required(context, "sequence"))
                        ),
                        Required(context, "node"),
                        long.Parse(Required(context, "epoch")),
                        long.Parse(Required(context, "size")),
                        Required(context, "checksum"),
                        ClusterProtocol.ControlBody.Required(metadata, "location"),
                        Required(context, "control")
                    )
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/global-saves/holders", StringComparison.OrdinalIgnoreCase)
            )
            {
                var metadata = ClusterProtocol.ControlBody.Metadata(context);
                // T-0399: ?withdraw=1 takes the node's copy back (its scrub found it unreadable); same parameters as the register.
                if (context.Request.QueryString["withdraw"] == "1")
                {
                    WriteJson(
                        context,
                        200,
                        new
                        {
                            withdrawn = _registry.WithdrawGlobalHolder(
                                new GlobalSaveId(
                                    long.Parse(Required(context, "generation")),
                                    long.Parse(Required(context, "sequence"))
                                ),
                                Required(context, "node"),
                                long.Parse(Required(context, "epoch")),
                                ClusterProtocol.ControlBody.Required(metadata, "location")
                            ),
                        }
                    );
                    return;
                }
                WriteJson(
                    context,
                    200,
                    _registry.RegisterGlobalHolder(
                        new GlobalSaveId(
                            long.Parse(Required(context, "generation")),
                            long.Parse(Required(context, "sequence"))
                        ),
                        Required(context, "node"),
                        long.Parse(Required(context, "epoch")),
                        long.Parse(Required(context, "size")),
                        Required(context, "checksum"),
                        ClusterProtocol.ControlBody.Required(metadata, "location"),
                        Required(context, "control")
                    )
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/saves/amend", StringComparison.OrdinalIgnoreCase)
            )
            {
                var metadata = ClusterProtocol.ControlBody.Metadata(context);
                WriteJson(
                    context,
                    200,
                    _registry.AmendSave(
                        new SaveId(
                            ulong.Parse(Required(context, "partition")),
                            long.Parse(Required(context, "generation")),
                            long.Parse(Required(context, "sequence"))
                        ),
                        Required(context, "node"),
                        long.Parse(Required(context, "epoch")),
                        long.Parse(Required(context, "size")),
                        Required(context, "checksum"),
                        long.Parse(Required(context, "clusterTime")),
                        ClusterProtocol.ControlBody.Required(metadata, "location")
                    )
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/saves/corruption", StringComparison.OrdinalIgnoreCase)
            )
            {
                _registry.ReportCorruption(
                    new SaveId(
                        ulong.Parse(Required(context, "partition")),
                        long.Parse(Required(context, "generation")),
                        long.Parse(Required(context, "sequence"))
                    ),
                    Required(context, "holder"),
                    Required(context, "reporter"),
                    long.Parse(Required(context, "epoch"))
                );
                WriteJson(context, 200, new { quarantined = true });
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals("/registry/saves", StringComparison.OrdinalIgnoreCase)
            )
            {
                // ?partition=N: that partition's saves only. Nodes always asked with it but got the WHOLE catalogue
                // (6.1 MB on w32 2026-09-25) and filtered locally - and a draining node's final-replication wait asks
                // once per drained partition every 500 ms for up to 10 s.
                string? onePartition = context.Request.QueryString["partition"];
                WriteJson(
                    context,
                    200,
                    string.IsNullOrEmpty(onePartition)
                        ? _registry.Saves()
                        : _registry.SavesFor(ulong.Parse(onePartition))
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals("/registry/saves/resolve", StringComparison.OrdinalIgnoreCase)
            )
            {
                SaveCover[] cover = _registry.ResolveCover(
                    ulong.Parse(Required(context, "partition"))
                );
                WriteJson(context, cover.Length == 0 ? 404 : 200, cover);
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/rebuild", StringComparison.OrdinalIgnoreCase)
            )
            {
                WriteJson(
                    context,
                    200,
                    _registry.RebuildCatalog(ReadJson<RebuildRequest>(context))
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/lineage", StringComparison.OrdinalIgnoreCase)
            )
            {
                LineageRequest request = ReadJson<LineageRequest>(context);
                // The same invariant FencedClientlessHandover enforces for transfers, applied to
                // retirement: a partition routed to a CONNECTED client is not empty, whatever the
                // node report told the caller (the report lags the registry for seconds after a
                // switch). Retiring it out from under the client is how world 12's dissolutions
                // turned the fleet into unpartitioned zombies - refuse instead.
                //
                // ...and it expires the same way, for the same reason. This guard read the raw
                // route with no expiry while the transfer path learned to age it out, so the
                // retirement half stayed pinned forever on a route no node has confirmed since.
                // w19 2026-08-20: partition 3190 held pilot-3's character, every node reported it
                // clientless, and node-3 sat Closed 48+ minutes retrying this exact merge every
                // 5 minutes while the whole fleet's rotation halted behind it (pick_slot defers
                // every slot while a Regular is Closed). The old comment here promised "the caller
                // retries a later cycle, by which time the report and the registry agree" - which
                // is only true once something expires the route, and nothing did.
                foreach (ulong lineageClient in _clients.Keys)
                {
                    if (
                        _registry.GetClientPartition(lineageClient) is not { } lineagePlacement
                        || !request.Inputs.Any(x => x.Partition == lineagePlacement.Partition)
                    )
                        continue;
                    if (!RoutePinStale(lineagePlacement.Partition))
                        throw new RegistryConflictException(
                            $"Partition {lineagePlacement.Partition} is routed to connected client {lineageClient}; refusing lineage '{request.OpId}'"
                        );
                    Console.WriteLine(
                        $"Partition {lineagePlacement.Partition} is routed to connected client "
                            + $"{lineageClient} but its node has reported it clientless for at least "
                            + $"{RouteOverReportGrace.TotalSeconds:F0}s; retiring it on the node's report "
                            + $"(lineage '{request.OpId}')"
                    );
                }
                WriteJson(
                    context,
                    200,
                    _registry.RecordLineage(
                        request.OpId,
                        request.Kind,
                        request.Inputs,
                        request.Outputs,
                        request.Members,
                        request.ClusterTime
                    )
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals("/registry/lineage", StringComparison.OrdinalIgnoreCase)
            )
            {
                WriteJson(context, 200, _registry.Lineage());
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/snapshots", StringComparison.OrdinalIgnoreCase)
            )
            {
                SnapshotRequest request = ReadJson<SnapshotRequest>(context);
                WriteJson(
                    context,
                    200,
                    _registry.CreateSnapshot(
                        request.SnapshotId,
                        request.Kind,
                        request.ClusterTime,
                        request.PartitionRefs,
                        request.Dirty,
                        request.GlobalRef,
                        request.VoxelRefs
                    )
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/snapshots/online", StringComparison.OrdinalIgnoreCase)
            )
            {
                WriteJson(
                    context,
                    200,
                    _registry.CreateOnlineSnapshot(
                        Required(context, "id"),
                        long.TryParse(
                            context.Request.QueryString["clusterTime"],
                            out long clusterTime
                        )
                            ? clusterTime
                            : DateTimeOffset.UtcNow.UtcTicks
                    )
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/retention", StringComparison.OrdinalIgnoreCase)
            )
            {
                int keep = int.TryParse(context.Request.QueryString["keep"], out int keepValue)
                    ? keepValue
                    : 3;
                int snapshots = int.TryParse(
                    context.Request.QueryString["snapshots"],
                    out int snapshotValue
                )
                    ? snapshotValue
                    : 2;
                WriteJson(context, 200, _registry.PlanRetention(keep, snapshots));
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "POST"
                && path.Equals("/registry/deletions/ack", StringComparison.OrdinalIgnoreCase)
            )
            {
                var metadata = ClusterProtocol.ControlBody.Metadata(context);
                bool removed = _registry.AcknowledgeDelete(
                    new SaveId(
                        ulong.Parse(Required(context, "partition")),
                        long.Parse(Required(context, "generation")),
                        long.Parse(Required(context, "sequence"))
                    ),
                    ClusterProtocol.ControlBody.Required(metadata, "location")
                );
                WriteJson(context, removed ? 200 : 404, new { removed });
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals("/registry/deletions", StringComparison.OrdinalIgnoreCase)
            )
            {
                WriteJson(
                    context,
                    200,
                    _registry.PendingDeletes(
                        Required(context, "node"),
                        long.Parse(Required(context, "epoch"))
                    )
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod == "GET"
                && path.Equals("/registry/saves/newest", StringComparison.OrdinalIgnoreCase)
            )
            {
                SaveRegistration? save = _registry.NewestSave(
                    ulong.Parse(Required(context, "partition"))
                );
                WriteJson(
                    context,
                    save == null ? 404 : 200,
                    save is null ? new { error = "save not found" } : (object)save
                );
                return;
            }
            if (
                _registry != null
                && context.Request.HttpMethod is "GET" or "POST"
                && path.Equals("/registry/saves/cover", StringComparison.OrdinalIgnoreCase)
            )
            {
                ulong[] partitions = (
                    ClusterProtocol.ControlBody.Read(context, "partitions")
                    ?? throw new ArgumentException("Missing partitions")
                )
                    .Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(ulong.Parse)
                    .ToArray();
                SaveRegistration[] saves = _registry.Cover(partitions);
                WriteJson(context, saves.Length == 0 && partitions.Length != 0 ? 404 : 200, saves);
                return;
            }

            if (
                IsControlVerb(context)
                && path.Equals("/close-node", StringComparison.OrdinalIgnoreCase)
            )
            {
                double seconds =
                    double.TryParse(
                        context.Request.QueryString["forceAfterSeconds"],
                        out double forceAfter
                    )
                    && forceAfter >= 0
                        ? forceAfter
                        : 900;
                NodeRegistration closed = CloseNode(
                        TimeSpan.FromSeconds(seconds),
                        context.Request.QueryString["node"]
                    )
                    .GetAwaiter()
                    .GetResult();
                WriteJson(context, 200, closed);
                return;
            }

            if (
                IsControlVerb(context) && path.Equals("/switch", StringComparison.OrdinalIgnoreCase)
            )
            {
                ControlSwitchBackend(
                    ResolveSession(context),
                    EndpointParser.Parse(
                        Required(context, "backend"),
                        DirectTransportConstants.DefaultPort
                    )
                );
                WriteText(context, 200, "switch ok\n");
                return;
            }

            if (
                IsControlVerb(context) && path.Equals("/resume", StringComparison.OrdinalIgnoreCase)
            )
            {
                Resume();
                WriteText(context, 200, "resume ok\n");
                return;
            }
            if (IsControlVerb(context) && path.Equals("/pause", StringComparison.OrdinalIgnoreCase))
            {
                lock (_pauseLock)
                    _paused = true;
                WriteText(context, 200, "paused\n");
                return;
            }
            // Suspends only the automatic co-location initiation - relay, scripted transfers,
            // and reconciliation keep running. For maintenance and for test choreography that
            // must hold deliberately co-located cross-node partitions in place.
            if (
                IsControlVerb(context)
                && path.Equals("/automatic/pause", StringComparison.OrdinalIgnoreCase)
            )
            {
                _automaticSuspended = true;
                WriteText(context, 200, "automatic paused\n");
                return;
            }
            if (
                IsControlVerb(context)
                && path.Equals("/automatic/resume", StringComparison.OrdinalIgnoreCase)
            )
            {
                _automaticSuspended = false;
                WriteText(context, 200, "automatic resumed\n");
                return;
            }

            WriteText(context, 404, "unknown gateway control route\n");
        }
        catch (Exception e)
        {
            // LOG FIRST, WRITE SECOND. Every successful route above has already called WriteText
            // or WriteJson and closed the response, so if anything throws AFTER a response was
            // sent, the WriteText below throws InvalidOperationException from set_ContentLength64.
            // That second exception escapes to ControlLoop's catch (line ~1861), which prints IT -
            // and the original exception, the one this handler exists to report, is never logged
            // anywhere. Twice on 2026-08-22 (07:58:12 and 09:05:05, both during heavy rotation)
            // the only trace left was the reporting machinery failing; what actually went wrong is
            // unrecoverable from the log.
            //
            // A defect that silently substitutes itself for other defects corrupts every
            // investigation that reads gateway.log, which is the primary instrument here.
            // Name the ROUTE. Three of these fired today (07:58:12, 09:05:05, 09:52:06), all
            // "This operation cannot be performed after the response has been submitted" thrown from
            // WriteText - i.e. something had already answered this request. Which route did is not
            // recoverable from the message, and the stack's line numbers refer to the DEPLOYED build,
            // not to this source, so they cannot be mapped back either (see
            // cluster-regression findings, archive-build-id-names-the-wrong-repo). Without the path
            // the next occurrence is as unattributable as these three were.
            // T-0139. A RegistryConflictException/RegistryBusyException/ArgumentException is an
            // ANSWER, not a fault: the registry refusing a stale claim is the guard working. Logging
            // it with a full stack treats an expected outcome as a crash, and the volume hides the
            // one case that matters. Measured by the CM on w31: every rotation produced 5 rejected
            // claims plus 5 stack traces (a relaunching node re-posting generation-0 claims for the
            // TEMPLATE seed partitions 1-5, which is why it is always those five and never any of
            // the ~64 created in-session), on a cluster rotating a node every 10 minutes. The
            // hazard the ticket names is precise: a GENUINE generation conflict arrives looking
            // exactly like these and gets dismissed with them.
            //
            // So: expected refusals log one line with their message, unexpected faults (500) keep
            // the full exception and stack, which is the case the stack was ever useful for.
            // Except ArgumentNullException: no request can supply a null, so it is always a gateway bug
            // (w32 2026-09-25 20:53:03, POST /handover "Value cannot be null. (Parameter 'key')" was logged
            // as a one-line refusal and its throw site was unrecoverable). It gets the stack and a 500.
            bool expected =
                e is RegistryBusyException or RegistryConflictException or FormatException
                || e is ArgumentException and not ArgumentNullException;
            Console.Error.WriteLine(
                "Control request failed: verb="
                    + context.Request.HttpMethod
                    // From the request, not from `path`: that local is declared inside the try and is
                    // therefore out of scope here - and would be unset anyway if the throw beat its
                    // assignment, which is exactly the case worth logging.
                    + " path="
                    + (context.Request.Url?.AbsolutePath ?? "?")
                    + " "
                    + (expected ? e.GetType().Name + ": " + e.Message : e.ToString())
            );
            try
            {
                // Response body follows the same rule. A stack trace here is also of no use to the
                // node: its line numbers refer to the DEPLOYED gateway build, not to any source the
                // reader has (archive-build-id-names-the-wrong-repo).
                WriteText(
                    context,
                    e is RegistryBusyException ? 503
                        : e is RegistryConflictException ? 409
                        : expected ? 400
                        : 500,
                    (expected ? e.GetType().Name + ": " + e.Message : e.ToString()) + "\n"
                );
            }
            catch (Exception writeFailure)
            {
                // Expected when the response is already submitted. The caller gets nothing, which
                // it was going to get anyway; the point is that the line above survived.
                Console.Error.WriteLine(
                    "  (could not send the error response: "
                        + writeFailure.GetType().Name
                        + ": "
                        + writeFailure.Message
                        + ")"
                );
            }
        }
    }

    private ClusterLifecycle ShutdownCluster(
        bool emergency,
        TimeSpan timeout,
        TimeSpan forceDrainAfter
    )
    {
        GatewayRegistry registry = _registry!;
        if (!emergency)
            NotifyAndReturnPlayers();
        lock (_pauseLock)
            _paused = true;
        registry.BeginShutdown(emergency, forceDrainAfter);
        foreach (ClientSession client in _clients.Values)
            client.Client?.Disconnect();
        DateTimeOffset deadline = DateTimeOffset.UtcNow + timeout;
        while (!registry.ShutdownReady() && DateTimeOffset.UtcNow < deadline)
        {
            registry.ExpireLeases();
            Thread.Sleep(100);
        }
        return registry.CompleteShutdown(emergency);
    }

    /// <summary>
    /// Graceful shutdown, before the drain (Viktor 2026-09-26: a deploy stop dropped his connection
    /// with no word - gateway-rs closed the Steam session and the client sat retrying against closed
    /// admission). In order:
    ///  1. joining closes (<see cref="_joiningClosed"/>);
    ///  2. the World Authority posts a server line to global chat that the cluster shuts down now;
    ///  3. after <c>CLUSTER_SHUTDOWN_NOTICE_SECONDS</c> (10) every node sends each client attached to it
    ///     back to the main menu with vanilla's "server left" control message (Viktor 2026-09-27: no
    ///     kick box; the client shows vanilla's reconnector and rejoins by itself once the cluster is
    ///     back). This is NOT a kick: nothing is put on the node's kicked list and the admission
    ///     anti-flap cooldown is not armed;
    ///  4. up to <c>CLUSTER_SHUTDOWN_LEAVE_SECONDS</c> (15) for the clients to leave on their own;
    ///     whoever is left is disconnected at the transport as before, then the drain saves and stops.
    /// Every step is best-effort: a node or WA that does not answer never blocks the shutdown.
    /// </summary>
    private void NotifyAndReturnPlayers()
    {
        _joiningClosed = true;
        double notice = EnvSeconds("CLUSTER_SHUTDOWN_NOTICE_SECONDS", 10);
        double leave = EnvSeconds("CLUSTER_SHUTDOWN_LEAVE_SECONDS", 15);
        int clients = _clients.Count;
        Console.WriteLine($"Shutdown notice: joining closed, {clients} client(s) connected");
        if (clients == 0)
            return;
        string text = Environment.GetEnvironmentVariable("CLUSTER_SHUTDOWN_MESSAGE")
            is { Length: > 0 } custom
            ? custom
            : "The cluster is shutting down now. You can join again once it is back up.";
        bool announced = false;
        if (WorldAuthorityControl() is { } authority)
        {
            try
            {
                using HttpResponseMessage response = _http.Send(
                    new HttpRequestMessage(
                        HttpMethod.Post,
                        ClusterUrl(authority.Control, "shutdown-notice")
                    )
                    {
                        Content = new StringContent(text),
                    }
                );
                announced = response.IsSuccessStatusCode;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine(
                    $"Shutdown notice: World Authority chat failed: {e.Message}"
                );
            }
        }
        Console.WriteLine(
            $"Shutdown notice: chat {(announced ? "sent" : "NOT sent")}; returning players to the menu in {notice:0}s"
        );
        if (announced)
            Thread.Sleep(TimeSpan.FromSeconds(notice));
        // Repeated until the leave deadline: a client that attaches to a node after the first pass
        // (mid-handover, still joining) is sent on a later one. Nodes send each client once.
        var returned = new HashSet<ulong>();
        var answered = new HashSet<string>();
        DateTimeOffset deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(leave);
        do
        {
            foreach (NodeRegistration node in _registry?.Nodes() ?? [])
            {
                if (node.ControlEndpoint == null || node.State != NodeState.Active)
                    continue;
                try
                {
                    using HttpResponseMessage response = _http.Send(
                        new HttpRequestMessage(
                            HttpMethod.Post,
                            ClusterUrl(
                                node.ControlEndpoint.Replace("http://", string.Empty),
                                "return-to-menu"
                            )
                                // A Steam client knows its server as gateway-rs's GameServer, not as the node (T-0248).
                                + (
                                    Volatile.Read(ref _steamServerId) is var steamServer and not 0
                                        ? "?serverId=" + steamServer
                                        : ""
                                )
                        )
                    );
                    response.EnsureSuccessStatusCode();
                    foreach (
                        string id in response
                            .Content.ReadAsStringAsync()
                            .GetAwaiter()
                            .GetResult()
                            .Split(
                                ' ',
                                StringSplitOptions.RemoveEmptyEntries
                                    | StringSplitOptions.TrimEntries
                            )
                    )
                        if (ulong.TryParse(id, out ulong userId))
                            returned.Add(userId);
                    answered.Add(node.Node);
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine(
                        $"Shutdown notice: return-to-menu on {node.Node} failed: {e.Message}"
                    );
                }
            }
            for (
                DateTimeOffset next = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(2);
                !_clients.IsEmpty
                    && DateTimeOffset.UtcNow < next
                    && DateTimeOffset.UtcNow < deadline;

            )
                Thread.Sleep(250);
        } while (!_clients.IsEmpty && DateTimeOffset.UtcNow < deadline);
        // Still connected and never listed by a node: joining, or a dead client the transport has
        // not timed out yet (the front's DisconnectTimeout is 120 s). The drain cuts both.
        ulong[] unlisted = _clients.Keys.Where(id => !returned.Contains(id)).ToArray();
        Console.WriteLine(
            $"Shutdown notice: {returned.Count} client(s) returned to the menu by {answered.Count} node(s); "
                + $"{clients - _clients.Count} left, {_clients.Count} still connected (disconnected by the drain)"
                + (
                    unlisted.Length == 0
                        ? string.Empty
                        : $", {unlisted.Length} never listed by a node: {string.Join(",", unlisted.Take(20))}{(unlisted.Length > 20 ? ",..." : string.Empty)}"
                )
        );
    }

    private static double EnvSeconds(string name, double fallback) =>
        double.TryParse(
            Environment.GetEnvironmentVariable(name),
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out double value
        )
        && value >= 0
            ? value
            : fallback;

    private static double PositiveSeconds(
        HttpListenerContext context,
        string name,
        double fallback
    ) =>
        double.TryParse(context.Request.QueryString[name], out double value) && value >= 0
            ? value
            : fallback;

    private ClientSession ResolveSession(HttpListenerContext context)
    {
        string? value = context.Request.QueryString["client"];
        if (value != null)
        {
            if (
                !ulong.TryParse(value, out ulong clientId)
                || !_clients.TryGetValue(clientId, out ClientSession? selected)
            )
                throw new ArgumentException("Unknown client '" + value + "'");
            return selected;
        }
        if (_clients.Count == 1)
            return _clients.Values.Single();
        throw new ArgumentException(
            _clients.IsEmpty ? "No connected client" : "Missing query parameter 'client'"
        );
    }

    private ClientSession ResolveSession(ulong client) =>
        _clients.TryGetValue(client, out ClientSession? session)
            ? session
            : throw new ArgumentException("Unknown client '" + client + "'");

    /// <summary>
    /// Backend for a client the registry has no partition route for: a first join, or a client
    /// whose character is not in any partition yet.
    ///
    /// It is normally the configured backend, but it must not be that node when that node cannot
    /// take the client. <c>_options.Backend</c> names ONE node (the deployment's first), and under
    /// timed node rotation that node is retired like any other. A partition-less client sitting on
    /// it is then force-reconnected and routed straight back onto the same slot - which is Closed,
    /// or dead, or still loading its world - so it never becomes world-ready and answers 503 on
    /// /v1/character for the rest of the run. Measured 2026-08-15: eight clients looping on node-1
    /// across three rotations, fifteen of twenty-four pilots stuck in recovery.
    ///
    /// So: keep the configured backend while its node is Active with a live lease, and otherwise
    /// spread onto any other Active regular node. Falls back to the configured value when the
    /// registry can offer nothing, which is the pre-2026-08-15 behaviour.
    /// </summary>
    private IPEndPoint UnroutedBackend()
    {
        if (_registry == null)
            return _options.Backend;
        try
        {
            NodeRegistration[] live = _registry
                .Nodes()
                .Where(x =>
                    x.Role == NodeRole.Regular
                    && x.State == NodeState.Active
                    && x.Serving
                    && !x.Spare
                    && x.Endpoint != null
                    && x.LeaseExpires > DateTimeOffset.UtcNow
                )
                .ToArray();
            // SE-1448: not onto a retiring node (rotation, scale-in): it closes once it owns nothing, and a first join
            // owns nothing there until it spawns.
            if (live.Where(x => !_registry.IsRetiring(x.Node)).ToArray() is { Length: > 0 } staying)
                live = staying;
            if (live.Length == 0)
                return _options.Backend;
            string configured = _options.Backend.ToString();
            if (
                live.Any(x =>
                    EndpointParser
                        .Parse(x.Endpoint, DirectTransportConstants.DefaultPort)
                        .ToString() == configured
                )
            )
                return _options.Backend;
            NodeRegistration pick = live[
                (int)((ulong)Interlocked.Increment(ref _unroutedCursor) % (ulong)live.Length)
            ];
            IPEndPoint backend = EndpointParser.Parse(
                pick.Endpoint,
                DirectTransportConstants.DefaultPort
            );
            Console.WriteLine(
                $"Unrouted client backend: {_options.Backend} is not Active or is retiring; using "
                    + $"{pick.Node} at {backend}"
            );
            return backend;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Unrouted-backend pick failed: {error.Message}");
            return _options.Backend;
        }
    }

    /// <summary>Switches each attached client of <paramref name="sessions"/> (connected to <paramref name="source"/>) off the
    /// closing node: to the node its body is on when that is another one, else the target.</summary>
    private void SwitchClientsOff(
        NodeRegistration source,
        IReadOnlyList<ClientSession> sessions,
        string targetNode,
        IPEndPoint targetBackend
    )
    {
        GatewayRegistry registry = _registry!;
        // Riding the node into its kill was a guaranteed disconnect for these clients, and the vanilla client does not
        // always survive one (native teardown crashes on host-left are the single biggest source of pilot churn). A
        // client still in admission has no attachable binding yet and keeps the forced-reconnect path; so does one
        // whose switch fails.
        foreach (ClientSession session in sessions)
        {
            if (session.PlayerReady == null)
                continue;
            try
            {
                IPEndPoint rescueBackend = targetBackend;
                string rescueNode = targetNode;
                try
                {
                    if (
                        registry.ResolveClientRoute(session.ClientId) is { } derived
                        && derived.Node != source.Node
                    )
                    {
                        rescueBackend = EndpointParser.Parse(
                            derived.Endpoint,
                            DirectTransportConstants.DefaultPort
                        );
                        rescueNode = derived.Node;
                    }
                }
                catch (RegistryConflictException)
                {
                    // The body's node is not routable now: the target is the right parking spot.
                }
                Console.WriteLine(
                    $"Switching client {session.ClientId} off closing node {source.Node} to {rescueNode}"
                );
                ControlSwitchBackend(session, rescueBackend);
            }
            catch (Exception e)
            {
                Console.WriteLine(
                    $"Client {session.ClientId} could not be switched off {source.Node}: {e.Message}"
                );
            }
        }
    }

    private async Task<NodeRegistration> CloseNode(TimeSpan forceDrainAfter, string? nodeName)
    {
        if (_registry == null)
            throw new InvalidOperationException("Close-node requires the registry");
        await WaitRotationAsync("close", true);
        try
        {
            if (_registry.MaintenanceId != null)
                throw new RegistryBusyException("Maintenance pause in progress");
            NodeRegistration source =
                nodeName == null
                    ? _registry.GetNodeByEndpoint(_options.Backend.ToString())
                    : _registry.Nodes().FirstOrDefault(x => x.Node == nodeName)
                        ?? throw new ArgumentException($"Unknown node '{nodeName}'");
            if (source.ControlEndpoint == null)
                throw new InvalidOperationException(
                    $"Node '{source.Node}' registered no control endpoint"
                );
            string sourceControl = StripScheme(source.ControlEndpoint);
            IPEndPoint sourceBackend = EndpointParser.Parse(
                source.Endpoint,
                DirectTransportConstants.DefaultPort
            );
            // Drain target: the first ready node; fetching its report is the readiness probe.
            NodeRegistration? target = null;
            foreach (
                NodeRegistration candidate in _registry
                    .Nodes()
                    .Where(x =>
                        x.Role == NodeRole.Regular
                        && x.State == NodeState.Active
                        && x.Serving
                        && !x.Spare
                        && x.Node != source.Node
                        && x.ControlEndpoint != null
                        && x.LeaseExpires > DateTimeOffset.UtcNow
                        && !_registry.IsRetiring(x.Node)
                    )
            )
            {
                GetPartitions(StripScheme(candidate.ControlEndpoint!));
                target ??= candidate;
            }
            if (target == null)
                throw new RegistryConflictException(
                    $"No active replacement node to drain '{source.Node}' to"
                );
            IPEndPoint targetBackend = EndpointParser.Parse(
                target.Endpoint,
                DirectTransportConstants.DefaultPort
            );
            // A client riding the node into its kill is a guaranteed disconnect: each one switches to the target. Its
            // units and body follow by node control's drain.
            ClientSession[] sessions = _clients
                .Values.Where(x => x.BackendEndpoint.Equals(sourceBackend))
                .ToArray();
            if (sessions.Length > 0)
            {
                Console.WriteLine(
                    $"Node {source.Node} holds {sessions.Length} client(s) "
                        + $"({string.Join(", ", sessions.Select(x => x.ClientId))})"
                );
                SwitchClientsOff(source, sessions, target.Node, targetBackend);
            }
            NodeRegistration closed = _registry.CloseNode(
                source.Node,
                source.Epoch,
                forceDrainAfter
            );
            Console.WriteLine(
                $"Closed node {source.Node} epoch {source.Epoch}; force drain at {closed.ForceDrainAt:O}"
            );
            return closed;
        }
        finally
        {
            _rotation.Release();
        }
    }

    /// <summary>
    /// The sessions for every client a partition carries, or null when even one of them cannot be
    /// switched right now. A handover that moved only part of a partition's crew would put players
    /// who share a grid on two nodes, so "all or defer" is the only safe answer.
    /// </summary>
    /// <summary>How long after CLIENT_READY an automatic (balance/co-location) handover leaves a client alone (T-0238).</summary>
    internal static readonly TimeSpan PostReadySettle = TimeSpan.FromSeconds(10);

    /// <summary>
    /// T-0237: a connected client that has not settled (not world-ready, or ready under <see cref="PostReadySettle"/>)
    /// whose routed placement or character home is <paramref name="partition"/>, or 0. Such a client is not in the
    /// node's report of the partition yet, so only the gateway can see that moving it would strand the join.
    /// </summary>
    private ulong JoiningClientPlacedIn(ulong partition)
    {
        if (_registry == null)
            return 0;
        GatewayRegistry registry = _registry;
        // T-0237: a join the gateway is still HOLDING (its home loading or recovering) has no session yet, but the
        // partition was loaded for it: w33 2026-09-27 20:12:11 a co-location moved Pilot-038's just-loaded home
        // 111231 away one line before its held join was accepted. It counts as a client that has not settled.
        ulong[] held;
        lock (_heldJoins)
            held = [.. _heldJoins.Select(x => x.ClientId)];
        return JoiningClientPlacedIn(
            _clients
                .Values.Select(x => (x.ClientId, x.WorldReady, x.WorldReadyAt))
                .Concat(
                    held.Where(id => !_clients.ContainsKey(id))
                        .Select(id => (id, false, default(DateTimeOffset)))
                ),
            partition,
            client => registry.GetClientPartition(client)?.Partition,
            client => registry.GetCharacterHome(client)?.Partition,
            DateTimeOffset.UtcNow
        );
    }

    internal static ulong JoiningClientPlacedIn(
        IEnumerable<(ulong Client, bool WorldReady, DateTimeOffset WorldReadyAt)> sessions,
        ulong partition,
        Func<ulong, ulong?> placement,
        Func<ulong, ulong?> home,
        DateTimeOffset now
    )
    {
        foreach ((ulong client, bool ready, DateTimeOffset readyAt) in sessions)
        {
            if (ready && now - readyAt >= PostReadySettle)
                continue;
            if (placement(client) == partition || home(client) == partition)
                return client;
        }
        return 0;
    }

    /// <summary>
    /// T-0296 r3: the client that defers a client-bearing move of <paramref name="partition"/> with the crew
    /// <paramref name="crew"/>, or 0. A client that is NOT in the crew and is still joining (held, not world-ready, or
    /// inside the post-ready settle) while placed or homed in the partition would be left behind: its body leaves
    /// with the partition, its session stays on the source and gets a fresh body there (T-0237 shape). With
    /// <paramref name="settleCrew"/> a crew member inside its own post-ready settle defers the move as well (T-0238);
    /// the drains pass it because they retry every pass, an operator /handover does not.
    /// </summary>
    internal static ulong ClientBearingMoveBlocker(
        IEnumerable<(ulong Client, bool WorldReady, DateTimeOffset WorldReadyAt)> sessions,
        IReadOnlyCollection<ulong> crew,
        ulong partition,
        Func<ulong, ulong?> placement,
        Func<ulong, ulong?> home,
        DateTimeOffset now,
        bool settleCrew
    )
    {
        (ulong Client, bool WorldReady, DateTimeOffset WorldReadyAt)[] all = [.. sessions];
        if (settleCrew)
            foreach ((ulong client, bool ready, DateTimeOffset readyAt) in all)
                if (crew.Contains(client) && ready && now - readyAt < PostReadySettle)
                    return client;
        return JoiningClientPlacedIn(
            all.Where(x => !crew.Contains(x.Client)),
            partition,
            placement,
            home,
            now
        );
    }

    private ulong ClientBearingMoveBlocker(
        ulong partition,
        IReadOnlyList<ClientSession> crew,
        bool settleCrew
    )
    {
        if (_registry == null)
            return 0;
        GatewayRegistry registry = _registry;
        ulong[] held;
        lock (_heldJoins)
            held = [.. _heldJoins.Select(x => x.ClientId)];
        return ClientBearingMoveBlocker(
            _clients
                .Values.Select(x => (x.ClientId, x.WorldReady, x.WorldReadyAt))
                .Concat(
                    held.Where(id => !_clients.ContainsKey(id))
                        .Select(id => (id, false, default(DateTimeOffset)))
                ),
            [.. crew.Select(x => x.ClientId)],
            partition,
            client => registry.GetClientPartition(client)?.Partition,
            client => registry.GetCharacterHome(client)?.Partition,
            DateTimeOffset.UtcNow,
            settleCrew
        );
    }

    private async Task Handover(
        ClientSession session,
        string source,
        string target,
        IPEndPoint backend,
        ulong partition,
        bool pauseAfterCapture = false
    ) => await Handover([session], source, target, backend, partition, pauseAfterCapture);

    private async Task Handover(
        IReadOnlyList<ClientSession> sessions,
        string source,
        string target,
        IPEndPoint backend,
        ulong partition,
        bool pauseAfterCapture = false,
        TimeSpan? readinessBudget = null
    )
    {
        // Switch locks in client-id order: two handovers that overlap on a client take them the same
        // way round and one waits instead of both deadlocking half-held.
        ClientSession[] ordered = sessions.OrderBy(x => x.ClientId).ToArray();
        int taken = 0;
        try
        {
            foreach (ClientSession each in ordered)
            {
                await each.SwitchLock.WaitAsync();
                taken++;
            }
            foreach (ClientSession each in sessions)
            {
                if (
                    !_clients.TryGetValue(each.ClientId, out ClientSession? current)
                    || !ReferenceEquals(current, each)
                )
                    throw new InvalidOperationException("Client disconnected before handover");
                // A client that has not sent CLIENT_READY is still consuming the join sequence; switching
                // its backend suppresses exactly those messages, so the join starves and times out.
                if (!each.WorldReady)
                    throw new RegistryConflictException(
                        $"Client {each.ClientId} is still joining; handover refused until CLIENT_READY"
                    );
            }
            // T-0296 r3 (T-0237 shape): the crew is what the source REPORTS, and a client still joining into this
            // partition is not in that report. Moving the partition takes its body away while its session stays on
            // the source. The automatic path and the drains check before they call; this is the operator /handover
            // and the window between their check and the switch locks.
            if (
                ClientBearingMoveBlocker(partition, sessions, settleCrew: false)
                is var joining
                    and not 0
            )
                throw new RegistryConflictException(
                    $"Partition {partition} is the placement or home of client {joining}, which is still joining; handover refused until it has settled"
                );
            if (_registry == null)
            {
                if (sessions.Count != 1)
                    throw new InvalidOperationException(
                        "Multi-client handover requires the registry"
                    );
                await UnfencedHandover(sessions[0], source, target, backend, partition);
            }
            else
                await FencedHandover(
                    sessions,
                    source,
                    target,
                    backend,
                    partition,
                    pauseAfterCapture,
                    readinessBudget
                );
        }
        finally
        {
            for (int i = taken - 1; i >= 0; i--)
                ordered[i].SwitchLock.Release();
        }
    }

    private void ControlSwitchBackend(ClientSession session, IPEndPoint backend)
    {
        session.SwitchLock.Wait();
        try
        {
            if (
                !_clients.TryGetValue(session.ClientId, out ClientSession? current)
                || !ReferenceEquals(current, session)
            )
                throw new InvalidOperationException("Client disconnected before switch");
            SwitchBackend(session, backend);
        }
        catch
        {
            session.Client?.Disconnect();
            throw;
        }
        finally
        {
            session.SwitchLock.Release();
        }
    }

    private async Task<RespawnExecutionResult> RespawnSwitch(
        ClientSession session,
        RespawnSwitchRequest request,
        string authorization
    )
    {
        // A pod (respawn ship) has no medbay anchors: it creates its own fresh partition on the
        // target node, so only the target's name is validated here and ownership not at all.
        bool pod = !string.IsNullOrWhiteSpace(request.RespawnShipId);
        // SE1-0122: a spawn point preview moves the dead client to the medbay's node without respawning it.
        bool preview = request.Preview && !pod;
        if (
            request.OperationId == Guid.Empty
            || request.UserId == 0
            || request.SerialId < 0
            || request.IdentityId <= 0
            || string.IsNullOrWhiteSpace(request.Origin)
            || request.ModelName?.Length > 256
            || request.RespawnShipId?.Length > 256
            || request.ClientState?.Length > 8 * 1024 * 1024
            || !pod
                && (
                    request.RespawnEntityId <= 0
                    || request.GridEntityId <= 0
                    || request.PartitionId == 0
                    || request.Generation <= 0
                )
        )
            throw new ArgumentException("Invalid respawn switch request");
        await session.SwitchLock.WaitAsync();
        GatewayRegistry registry = _registry!;
        IPEndPoint sourceBackend = session.BackendEndpoint;
        ClientPartition? previous = registry.GetClientPartition(session.ClientId);
        bool routeChanged = false,
            switched = false,
            success = false;
        try
        {
            PlayerReady ready =
                session.PlayerReady
                ?? throw new RegistryConflictException(
                    "Client has no World Authority player binding"
                );
            if (
                ready.UserId != request.UserId
                || ready.SerialId != request.SerialId
                || ready.Identity.IdentityId != request.IdentityId
            )
                throw new RegistryConflictException(
                    "Respawn request does not match the attached player binding"
                );
            NodeRegistration targetNode;
            if (pod)
            {
                targetNode =
                    registry
                        .Nodes()
                        .SingleOrDefault(node =>
                            node.Node == request.Origin
                            && node.Role == NodeRole.Regular
                            && node.State == NodeState.Active
                        )
                    ?? throw new RegistryConflictException("Respawn target node is not active");
            }
            else
            {
                // SE-1189: the client's list names the medbay's partition as it was when the list loaded, and a trader
                // leaving the station splits that partition every few minutes. A preview follows it to the partition
                // that holds the grid now; the retired row has no node, and the switch used to fail on it.
                if (preview)
                {
                    ulong live = registry.LivePartitionOf(
                        request.PartitionId,
                        request.GridEntityId
                    );
                    if (live != request.PartitionId)
                        request = request with { PartitionId = live };
                }
                PartitionOwnership owner = registry.GetPartitionOwner(request.PartitionId);
                // The source node detached the client's view before asking, so a failed switch costs the client a
                // reconnect. A preview just follows a medbay that moved in the meantime; the target checks it holds it.
                if (
                    preview
                    && (owner.Node != request.Origin || owner.Generation != request.Generation)
                )
                    request = request with { Origin = owner.Node, Generation = owner.Generation };
                if (owner.Node != request.Origin || owner.Generation != request.Generation)
                    throw new RegistryConflictException("Respawn partition ownership changed");
                targetNode =
                    registry
                        .Nodes()
                        .SingleOrDefault(node =>
                            node.Node == owner.Node
                            && node.Epoch == owner.Epoch
                            && node.Role == NodeRole.Regular
                            && node.State == NodeState.Active
                        )
                    ?? throw new RegistryConflictException("Respawn partition has no active owner");
            }
            if (string.IsNullOrWhiteSpace(targetNode.ControlEndpoint))
                throw new RegistryConflictException("Respawn target has no control endpoint");
            IPEndPoint targetBackend = EndpointParser.Parse(
                targetNode.Endpoint,
                DirectTransportConstants.DefaultPort
            );
            lock (session.RelayLock)
            {
                session.SwitchingBackend = true;
                session.BufferServerPackets = true;
                session.SuppressJoinMessages = true;
            }
            // The pod's fresh partition does not exist until the spawn, so there is nothing to route to
            // yet: clear the route (a null registry route is always route-valid) and let the target
            // node's heartbeat re-establish it from the fresh partition's client claim - the same
            // route-follow the local pod spawn already uses. Rollback restores the previous route.
            // A previewing client has no character in any partition either, and its respawn at the
            // medbay is a local spawn on the target, so it follows the same way.
            ClientRoute? route =
                pod || preview
                    ? registry.RestoreClientRoute(session.ClientId, null)
                    : registry.RouteClient(session.ClientId, request.PartitionId);
            routeChanged = true;
            lock (session.RelayLock)
            {
                session.RegistryRoute = route;
                session.RegistryRouteValidated = false;
            }
            switched = true;
            SwitchBackend(session, targetBackend);
            AttachBackend(session);

            // Pods spawn their prefab asynchronously; the target reports not-ready until the
            // controlled entity exists, so give that path more headroom than the same-frame medbay
            // spawn - but stay under the routing node's 30s switch-call timeout.
            DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(pod ? 20 : 10);
            RespawnExecutionResult result;
            while (true)
            {
                using var targetRequest = new HttpRequestMessage(
                    HttpMethod.Post,
                    targetNode.ControlEndpoint.TrimEnd('/') + "/cluster/respawn-execute"
                )
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(request),
                        Encoding.UTF8,
                        "application/json"
                    ),
                };
                if (!string.IsNullOrWhiteSpace(authorization))
                    targetRequest.Headers.TryAddWithoutValidation("Authorization", authorization);
                using HttpResponseMessage response = await _http.SendAsync(targetRequest);
                string payload = await response.Content.ReadAsStringAsync();
                if (!response.IsSuccessStatusCode)
                    throw new InvalidOperationException(
                        $"Respawn target returned HTTP {(int)response.StatusCode}: {payload}"
                    );
                result =
                    JsonSerializer.Deserialize<RespawnExecutionResult>(
                        payload,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true }
                    ) ?? throw new InvalidDataException("Target returned an empty respawn result");
                if (result.Ready)
                    break;
                if (DateTimeOffset.UtcNow >= deadline)
                    throw new TimeoutException("Target player was not ready for respawn");
                await Task.Delay(100);
            }
            if (!result.Success || !preview && result.ControlledEntityId <= 0)
                throw new InvalidOperationException("Target rejected the respawn request");
            success = true;
            try
            {
                if (!pod && !preview)
                {
                    route = registry.RouteClient(
                        session.ClientId,
                        request.PartitionId,
                        result.ControlledEntityId
                    );
                    lock (session.RelayLock)
                        session.RegistryRoute = route;
                }
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine(
                    $"Respawn {request.OperationId:D} succeeded before controlled-entity route persistence: {exception.Message}"
                );
            }
            return result;
        }
        catch (Exception failure)
        {
            try
            {
                if (routeChanged)
                {
                    ClientRoute? restored = registry.RestoreClientRoute(session.ClientId, previous);
                    lock (session.RelayLock)
                    {
                        session.RegistryRoute = restored;
                        session.RegistryRouteValidated = false;
                    }
                }
                if (switched)
                {
                    SwitchBackend(session, sourceBackend);
                    AttachBackend(session);
                }
            }
            catch (Exception rollback)
            {
                throw new AggregateException(
                    "Respawn switch and rollback failed",
                    failure,
                    rollback
                );
            }
            throw;
        }
        finally
        {
            // T-0296 r3: the lock is released whatever the completion does. Leaked, the next handover or close-node
            // switch of this client waits on it forever while holding the rotation lock.
            bool healthy = false;
            try
            {
                healthy = FinishSwitching(
                    session,
                    () =>
                    {
                        if (RouteHealthy(session))
                            FlushClientBacklog(session);
                        if (success && RouteHealthy(session))
                            FlushServerBacklog(session);
                        else
                            DiscardServerBacklog(session);
                        session.BufferServerPackets = false;
                    }
                );
            }
            finally
            {
                session.SwitchLock.Release();
            }
            if (!healthy)
                session.Client?.Disconnect();
        }
    }

    private async Task UnfencedHandover(
        ClientSession session,
        string source,
        string target,
        IPEndPoint backend,
        ulong partition
    )
    {
        lock (session.RelayLock)
            session.SwitchingBackend = true;
        try
        {
            string query = "?partition=" + partition;
            string client = session.ClientId.ToString(CultureInfo.InvariantCulture);
            HandoverCapture handover = await CaptureFromSource(
                ClusterUrl(source, "capture") + query,
                partition,
                keep: false,
                gzip: false,
                clients: client
            );
            string state = handover.StateFor(session.ClientId);
            using (
                var request = ImportRequest(
                    ClusterUrl(target, "import") + query + "&clients=body",
                    handover.Sector,
                    PrepareBody(client + "\n" + handover.NetworkState)
                )
            )
            using (HttpResponseMessage import = await _http.SendAsync(request))
            {
                import.EnsureSuccessStatusCode();
                Console.WriteLine((await import.Content.ReadAsStringAsync()).Trim());
            }

            session.SuppressJoinMessages = true;
            lock (session.RelayLock)
            {
                session.TargetServerPacketSeen = false;
                session.TargetReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            session.BufferServerPackets = true;
            SwitchBackend(session, backend);
            lock (session.RelayLock)
                session.ValidationLink = session.Link;
            AttachBackend(session);

            using HttpResponseMessage adopt = await _http.PostAsync(
                ClusterUrl(target, "adopt") + "?client=" + session.ClientId,
                new StringContent(state)
            );
            adopt.EnsureSuccessStatusCode();
            Console.WriteLine((await adopt.Content.ReadAsStringAsync()).Trim());

            if (!HasHealthyRoute(session, backend))
                throw new IOException(
                    "Target backend disconnected before handover completion " + backend
                );

            using HttpResponseMessage remove = await _http.PostAsync(
                ClusterUrl(source, "remove") + query,
                null
            );
            remove.EnsureSuccessStatusCode();
            Console.WriteLine((await remove.Content.ReadAsStringAsync()).Trim());
        }
        finally
        {
            bool healthy = FinishSwitching(
                session,
                () =>
                {
                    if (RouteHealthy(session))
                    {
                        FlushClientBacklog(session);
                        FlushServerBacklog(session);
                    }
                    session.BufferServerPackets = false;
                }
            );
            if (!healthy)
                session.Client?.Disconnect();
        }
    }

    /// <param name="sessions">
    /// Every client whose character rides this partition. They all leave the source in ONE transfer:
    /// the partition is frozen once, all their views are captured from that single frozen state, and
    /// they are switched to the target inside the same frozen window before a single registry commit
    /// makes the move authoritative. Handing them over one at a time would put two players who share
    /// a grid on two different nodes for the duration, which is the desync this exists to prevent.
    /// </param>
    private async Task FencedHandover(
        IReadOnlyList<ClientSession> sessions,
        string source,
        string target,
        IPEndPoint backend,
        ulong partition,
        bool pauseAfterCapture,
        TimeSpan? readinessBudget = null
    )
    {
        GatewayRegistry registry = _registry!;
        (NodeRegistration sourceNode, NodeRegistration targetNode) = ResolveFencedNodes(
            registry,
            source,
            target,
            backend
        );
        if (sessions.Count == 0)
            throw new InvalidOperationException("Handover needs at least one client session");
        IPEndPoint sourceEndpoint = EndpointParser.Parse(
            sourceNode.Endpoint,
            DirectTransportConstants.DefaultPort
        );
        foreach (ClientSession each in sessions)
            if (!each.BackendEndpoint.Equals(sourceEndpoint))
                throw new RegistryConflictException(
                    $"Client {each.ClientId} is not attached to the handover source backend"
                );
        PartitionOwnership? row;
        try
        {
            row = registry.GetPartitionOwner(partition);
        }
        catch (ArgumentException) when (registry.IsAllocatedUnclaimed(partition))
        {
            // T-0354b: an id the registry handed out and nobody claimed yet is a layout the source made a moment ago; its
            // own claim is under way. Claimed here, the row would be the node's at generation 1 and the node's claim
            // (expecting generation 0) would be refused - which the node reads as the registry closing it.
            throw new RegistryApplyPendingRefusal(
                $"Partition {partition} is not claimed yet (the source's claim is under way)"
            );
        }
        catch (ArgumentException)
            when (sourceNode.State == NodeState.Closed
                && ClusterProtocol.PlaceholderPartitionIds.Contains(partition)
            )
        {
            // T-0374: a Closed source's row-less partition is a placeholder layout around a stray; ClaimPartition refuses
            // a Closed node, and the crew waited for the force drain. Claimed below, just before Begin (#1283).
            row = null;
        }
        catch (ArgumentException)
        {
            row = registry.ClaimPartition(partition, sourceNode.Node, sourceNode.Epoch, 0);
            Console.WriteLine(
                $"Claimed runtime partition {partition} for {sourceNode.Node} generation {row.Generation}"
            );
        }
        // T-0373: the registry hands out its LIVE row, and a topology change releases it IN PLACE (Node = null).
        // Live 2026-10-02 07:04:35.26: 307625 was split on node-187 between this read and Begin below, Begin got
        // owner.Node == null and its node lookup threw "Value cannot be null. (Parameter 'key')". A copy keeps what
        // was checked; Begin then refuses the stale generation as "ownership is fenced".
        row = row == null ? null : row with { };
        if (row != null && (sourceNode.Node != row.Node || sourceNode.Epoch != row.Epoch))
            // w22 2026-08-21: partitions 1 and 3 hit this 27 times in 4.5 h and never recovered, and the
            // message could not distinguish a dead epoch from a different live node from a null owner -
            // see findings/partitions-1-and-3-are-permanently-unschedulable.md. Name the actual owner.
            throw new RegistryConflictException(
                $"Partition {partition} owner does not match source endpoint '{source}'"
                    + $" (source {sourceNode.Node} epoch {sourceNode.Epoch}, registry owner {row.Node} epoch {row.Epoch})"
            );

        string transferId = Guid.NewGuid().ToString("D");
        string clientList = string.Join(",", sessions.Select(x => x.ClientId));
        IPEndPoint sourceBackend = sessions[0].BackendEndpoint;
        bool begun = false;
        bool aborted = false;
        bool captured = false;
        bool prepared = false;
        bool committed = false;
        bool safeRoute = true;
        // Restore acknowledged switches. A switch interrupted after it starts changing the route
        // cannot tell which node processed it, so that session rejoins after the rollback.
        List<ClientSession> switchedSessions = [];
        // SE-2199: the sessions whose switch to the target has not finished, and whether its route change began. A
        // crew switches in parallel, so more than one can be unfinished when the import fails. Under its own lock.
        Dictionary<ClientSession, bool> incompleteSwitches = [];
        bool IsIncomplete(ClientSession session)
        {
            lock (incompleteSwitches)
                return incompleteSwitches.ContainsKey(session);
        }
        // T-0369: the capture those sessions left the source with; an abort hands each its view back there.
        HandoverCapture? switchedWith = null;
        // T-0369: clients the TARGET adopted. Their replication view moved on there, so the captured view is stale:
        // an abort ends such a session instead of handing it back to the source.
        HashSet<ClientSession> adoptedOnTarget = [];

        // The un-freeze. `SwitchingBackend` buffers the client's traffic in BOTH directions
        // (SendToBackend queues into ClientBacklog; FlushClientBacklog refuses to drain), so the
        // player's blackout ends exactly when this runs. Idempotent by construction - on a second
        // call the flag is already clear and both backlogs are empty - which is what lets it run
        // once on the success path and again in the `finally`.
        void CompleteSwitch()
        {
            foreach (ClientSession each in sessions)
            {
                bool healthy = FinishSwitching(
                    each,
                    () =>
                    {
                        if (
                            (committed || safeRoute)
                            && !IsIncomplete(each)
                            && each.BackendEndpoint.Equals(committed ? backend : sourceBackend)
                            && RouteHealthy(each)
                        )
                        {
                            FlushClientBacklog(each);
                            if (committed)
                                FlushServerBacklog(each);
                        }
                        each.BufferServerPackets = false;
                        each.ValidationLink = null;
                    }
                );
                if ((committed || safeRoute) && !healthy)
                    each.Client?.Disconnect();
            }
        }
        HandoverPause? pause = null;

        // Size proxies for the transfer record, read before the freeze so telemetry never
        // lengthens the frozen window; a lagging report just leaves them null.
        PartitionInfo? reported = null;
        try
        {
            reported = GetPartitions(source).Partitions.SingleOrDefault(x => x.Id == partition);
        }
        catch (Exception) { }

        // HandoverDelta: stage the partition on the target before anything is frozen.
        string? presyncId = await TryPresync(source, target, partition);
        string presyncQuery = presyncId == null ? "" : "&presync=" + presyncId;

        // #1283 (T-0296 F38): no heartbeat renews a placeholder row (it is not in the node's m_owned). Claimed before the
        // partition report and the presync above (10 s client timeout each), its lease (claim + ttl) lapsed under them:
        // ExpireLeases released it unowned at generation 2, Begin refused generation 1 as fenced, and the unrecoverable
        // row paused balancing (RecoveryPending) until the 5-min unowned reap. Claimed here, Begin follows on the same
        // thread, and from Begin on the transfer exempts the row from expiry; an exit before Commit releases it.
        bool placeholderClaimed = row == null;
        PartitionOwnership owner =
            row
            ?? (
                registry.ClaimClosedNodePlaceholder(
                    partition,
                    sourceNode.Node,
                    sourceNode.Epoch
                ) with
                { }
            );
        if (placeholderClaimed)
            Console.WriteLine(
                $"Claimed placeholder partition {partition} for Closed {sourceNode.Node} generation {owner.Generation}"
            );
        uint generation = checked((uint)owner.Generation);
        string fence = $"?transferId={transferId}&partition={partition}&generation={generation}";

        foreach (ClientSession each in sessions)
            lock (each.RelayLock)
                each.SwitchingBackend = true;
        try
        {
            registry.Begin(
                transferId,
                partition,
                owner.Node,
                owner.Epoch,
                owner.Generation,
                targetNode.Node,
                targetNode.Epoch
            );
            begun = true;
            HandoverTelemetry.Transfer telemetry = _handoverTelemetry.Begin(
                transferId,
                partition,
                owner.Node,
                targetNode.Node,
                clients: sessions.Count,
                reported?.Pcu,
                reported?.MemberCount
            );
            LogTransfer(
                transferId,
                partition,
                "begun",
                (sessions.Count > 1 ? $" clients={clientList}" : "")
                    + (presyncId == null ? "" : $" presync={presyncId}")
            );

            captured = true;
            HandoverCapture handover = await CaptureFromSource(
                ClusterUrl(source, "capture") + fence + presyncQuery,
                partition,
                DirectFetch(source, target),
                CaptureAcrossRegions(sourceNode.Node),
                clientList
            );
            // Every client must have come back with a view. A missing one would only surface at its
            // own adopt, after other clients are already on the target - too late to abort cleanly.
            foreach (ClientSession each in sessions)
                handover.StateFor(each.ClientId);
            telemetry.SectorBytes = handover.SectorLength;
            telemetry.NetworkStateBytes = handover.NetworkState.Length;
            telemetry.ClientStateBytes = handover.ClientStateBytes;
            LogTransfer(
                transferId,
                partition,
                "captured",
                $" sectorBytes={handover.SectorLength} clients={sessions.Count} clientStateBytes={handover.ClientStateBytes}"
                    + ImportSizing(handover)
            );
            // SE-2192: the source's tee is asked about while the target imports; one round trip less frozen.
            // SE-2221: also for a sector the gateway carries, now that a remote source's capture does.
            Task teeDurable = EarlyDurableTee(source, transferId, partition, handover);

            if (pauseAfterCapture)
            {
                pause = new HandoverPause(transferId, partition, sessions[0]);
                if (!_handoverPauses.TryAdd(transferId, pause))
                    throw new InvalidOperationException("Duplicate handover pause " + transferId);
                LogTransfer(transferId, partition, "paused-after-capture");
                await pause.Release.Task;
                LogTransfer(transferId, partition, "pause-released");
            }

            // SE-2221: the prepare (the network state; for a crew, which clients this transfer carries, so the target can
            // refuse to commit on a partial adoption) goes in the import call, one round trip less to a remote target.
            prepared = true;
            byte[] prepareState = PrepareBody(clientList + "\n" + handover.NetworkState);
            LogTransfer(
                transferId,
                partition,
                "prepared",
                $" with=import prepareBytes={prepareState.Length}"
            );

            // SE-2237: the sessions' node-link binding moves to the target while it imports, so its round trips (the
            // source's detach ack, the target's attach ack) cross the region link inside the import's. Only the binding:
            // the replayed CLIENT_CONNECTED, which makes the client a player on the target, waits for the import (its
            // prepare sets up the network state the player needs). The partition is frozen on the source since the
            // capture, so the earlier detach changes nothing the player sees; an abort restores the source as before.
            safeRoute = false;
            // SE-2237: an import that fails stops a switch still waiting on the target (a silent target never acks the
            // attach), which the rollback then takes back to the source.
            using CancellationTokenSource abandonSwitch = new();
            // The pre-import capture: it carries every client's view (checked right after the capture), which a
            // rollback during the import hands back to the source (self-test handover-import-failure-readopts).
            switchedWith = handover;
            // SE-2199 (the 0.3.47 soak): each session's switch waits for the source's detach ack and the target's attach
            // ack, two round trips over a delayed link for a relay-ingress client. One session after another, a crew of 7
            // took 6.1 s at 220 ms; in parallel it takes about one switch. Each session keeps its own detach-before-attach
            // order inside SwitchBackend.
            Task switching = Task.WhenAll(
                sessions.Select(each =>
                    Task.Run(() =>
                    {
                        each.SuppressJoinMessages = true;
                        // Arm the target-readiness detector before the connect packet is relayed (see AttachBackend below).
                        lock (each.RelayLock)
                        {
                            each.TargetServerPacketSeen = false;
                            each.TargetReady = new(
                                TaskCreationOptions.RunContinuationsAsynchronously
                            );
                        }
                        each.BufferServerPackets = true;
                        lock (incompleteSwitches)
                            incompleteSwitches[each] = false;
                        // The out parameter is a reference: a switch that throws after its route change began still
                        // says so here.
                        bool routeChangeStarted = false;
                        bool done = false;
                        try
                        {
                            SwitchBackend(
                                each,
                                backend,
                                out routeChangeStarted,
                                abandonSwitch.Token
                            );
                            done = true;
                        }
                        finally
                        {
                            lock (incompleteSwitches)
                                if (done)
                                    incompleteSwitches.Remove(each);
                                else
                                    incompleteSwitches[each] = routeChangeStarted;
                        }
                        lock (switchedSessions)
                            switchedSessions.Add(each);
                        lock (each.RelayLock)
                            each.ValidationLink = each.Link;
                    })
                )
            );
            try
            {
                handover = await ImportWithFallback(
                    source,
                    target,
                    partition,
                    fence,
                    clientList,
                    handover,
                    transferId,
                    presyncId != null,
                    () =>
                        registry.IssueGrant(
                            new(
                                "handover",
                                transferId,
                                partition,
                                owner.Generation,
                                0,
                                sourceNode.Node,
                                sourceNode.Epoch,
                                targetNode.Node
                            )
                        ),
                    prepareState
                );
            }
            catch
            {
                // The rollback below reads which sessions switched: let the switch finish first.
                abandonSwitch.Cancel();
                try
                {
                    await switching;
                }
                catch (Exception) { }
                throw;
            }
            LogTransfer(transferId, partition, "imported");
            switchedWith = handover;
            await switching;

            // From here to the commit the partition exists frozen on the source and imported on the
            // target, so no client can observe it simulating in two places. Every session is moved
            // inside that window; the move only becomes authoritative at the single Commit below.
            foreach (ClientSession each in sessions)
                AttachBackend(each);

            // imported->adopt-ready is the largest per-transfer span in the handover (w22 baseline-0:
            // p50 148 ms, p95 3289 ms, max 4547 ms) and it is entirely inside the frozen window, so
            // it is latency the player feels directly. It holds two sequential-per-client loops - the
            // backend switch above and the adopt-ready poll below - and one stamp between them is
            // what says which of the two to attack. Split before optimising either.
            LogTransfer(transferId, partition, "sessions-attached");

            string Adoption(ClientSession each) => fence + "&client=" + each.ClientId;
            // One budget for the whole crew, because it bounds the frozen window - but it grows with
            // the crew, so a big platform partition does not spend the last client's share waiting
            // for the first. The per-client 30 s of the single-client path is the floor. An optional move
            // passes a shorter budget (BalanceReadinessBudget).
            //
            // SE-2237: one request per client, all clients at once. The target holds it until the client is ready
            // there and adopts it in the same call (waitMs, adopt=true), where the Gateway used to poll readiness every
            // 100 ms and then ask for the adoption in another round: across a region link that was about three round
            // trips. A node without it answers "ready" to the first poll and the adopt goes separately, as before.
            // T-0369: a transport failure is asked again like a "not ready" answer; readiness and the fenced adopt are
            // both idempotent per client on the node.
            List<ClientSession> notAdopted = new();
            using (
                CancellationTokenSource readinessTimeout = new(
                    readinessBudget ?? TimeSpan.FromSeconds(30 + 10 * (sessions.Count - 1))
                )
            )
            {
                // SE-2237: the last refusal per client, so a budget that runs out names who was still waiting and why.
                Dictionary<ulong, string> notReady = new();
                async Task AdoptWhenReady(ClientSession each)
                {
                    // A client that leaves meanwhile is not waited for (P3-HND-CREW: a rider's game crashed, and the
                    // Gateway asked the target to adopt it until the budget ran out).
                    using CancellationTokenSource asking =
                        CancellationTokenSource.CreateLinkedTokenSource(
                            readinessTimeout.Token,
                            each.SessionCancellation.Token
                        );
                    while (true)
                    {
                        string answer;
                        try
                        {
                            using HttpResponseMessage ready = await SendThroughTransportFailures(
                                token =>
                                    _http.PostAsync(
                                        ClusterUrl(target, "adopt-ready")
                                            + Adoption(each)
                                            + "&adopt=true&waitMs="
                                            + (long)AdoptReadyWait.TotalMilliseconds,
                                        new StringContent(handover.StateFor(each.ClientId)),
                                        token
                                    ),
                                $"adopt-ready of client {each.ClientId} on {target}",
                                asking.Token
                            );
                            if (!ready.IsSuccessStatusCode)
                            {
                                string refusal = HandoverImportException.FirstLine(
                                    await ready.Content.ReadAsStringAsync(asking.Token)
                                );
                                lock (notReady)
                                    notReady[each.ClientId] = (int)ready.StatusCode + " " + refusal;
                                await Task.Delay(100, asking.Token);
                                continue;
                            }
                            answer = await ready.Content.ReadAsStringAsync(asking.Token);
                        }
                        catch (OperationCanceledException)
                            when (each.SessionCancellation.IsCancellationRequested)
                        {
                            throw new ClientSessionEndedException();
                        }
                        catch (OperationCanceledException)
                            when (readinessTimeout.IsCancellationRequested)
                        {
                            string last;
                            lock (notReady)
                                last = notReady.TryGetValue(each.ClientId, out string refusal)
                                    ? refusal
                                    : "no answer";
                            throw new TimeoutException(
                                "Target client adoption readiness timed out: client "
                                    + each.ClientId
                                    + " last answered "
                                    + last
                            );
                        }
                        if (!answer.StartsWith("adopted", StringComparison.Ordinal))
                        {
                            using HttpResponseMessage adopt = await SendThroughTransportFailures(
                                token =>
                                    _http.PostAsync(
                                        ClusterUrl(target, "adopt") + Adoption(each),
                                        new StringContent(handover.StateFor(each.ClientId)),
                                        token
                                    ),
                                $"adopt of client {each.ClientId} on {target}"
                            );
                            adopt.EnsureSuccessStatusCode();
                        }
                        // As before: a client counts as adopted on the target once the node said so.
                        lock (adoptedOnTarget)
                            adoptedOnTarget.Add(each);
                        MarkAdopted(each);
                        return;
                    }
                }
                // SE-2237 (P3-HND-CREW): every client's call runs to its own end, and one client that is never adopted
                // costs only itself once another one was. An adopted client's view now belongs to the target, so the
                // source cannot take it back (the rollback force-reconnected it); commit with the adopted crew and
                // disconnect the rest, as the traffic window below does with a silent client. With nobody adopted the
                // handover rolls back as before, and every client goes back to the source.
                Task[] calls = sessions.Select(AdoptWhenReady).ToArray();
                try
                {
                    await Task.WhenAll(calls);
                }
                catch (Exception) when (adoptedOnTarget.Count != 0)
                {
                    for (int i = 0; i < sessions.Count; i++)
                    {
                        if (calls[i].IsCompletedSuccessfully)
                            continue;
                        ClientSession each = sessions[i];
                        Console.WriteLine(
                            $"Client {each.ClientId} was not adopted on {target} ({calls[i].Exception?.InnerException?.Message}); "
                                + $"disconnecting it and committing partition {partition} with the {adoptedOnTarget.Count} adopted "
                                + $"(transferId={transferId})"
                        );
                        each.Client?.Disconnect();
                        notAdopted.Add(each);
                    }
                }
            }
            // The two stamps the rigs read, now one round: adopt-ready > adopted is 0.
            LogTransfer(transferId, partition, "adopt-ready");
            LogTransfer(transferId, partition, "adopted");

            // The clients answer the target in parallel, so this is one shared window rather than a
            // sum - widened a little per extra client because their first packets are not simultaneous.
            //
            // The window used to be 1 s, and a single quiet client failed the WHOLE fenced handover:
            // close-node answered 500, the partition rolled back, and the rotation stalled - all
            // evening on world-7, because with constant churn some client of a 20-partition drain is
            // always mid-death. A busy target can also exceed 1 s for a healthy client, so first
            // give everyone a real window; then a client still silent is almost certainly dead, and
            // it must cost only itself: disconnect it (its reconnect resolves through the registry
            // to wherever the partition lands) and commit the move for the partition and the crew
            // that did answer.
            List<ClientSession> live = sessions.Except(notAdopted).ToList();
            // adopted -> target-traffic-ready was the largest span in the whole handover on w22
            // (p95 3.4 s of a 4.5 s transfer), and nothing said what was in it. It is not
            // game-thread cost - it is this wait for each client's first packet to reach the
            // target, so no import/capture/release knob can touch it and it cannot cause a sim
            // dip. It is still latency the player feels, so record it: the clients answer in
            // parallel while this loop awaits them in order, so an entry is an upper bound for
            // every client but the last, and the last one is the exact total.
            System.Diagnostics.Stopwatch readiness = System.Diagnostics.Stopwatch.StartNew();
            List<string> observed = new();
            using (
                CancellationTokenSource trafficTimeout = new(
                    TimeSpan.FromSeconds(10 + 0.5 * (sessions.Count - 1))
                )
            )
            {
                foreach (ClientSession each in live.ToList())
                {
                    try
                    {
                        await each.TargetReady.Task.WaitAsync(trafficTimeout.Token);
                        observed.Add($"{each.ClientId}={readiness.Elapsed.TotalMilliseconds:F0}ms");
                    }
                    catch (OperationCanceledException)
                    {
                        Console.WriteLine(
                            $"Client {each.ClientId} showed no target traffic within the readiness window; "
                                + $"disconnecting it and committing partition {partition} without it"
                        );
                        each.Client?.Disconnect();
                        live.Remove(each);
                        observed.Add($"{each.ClientId}=timeout");
                    }
                }
            }
            if (sessions.Count != 0)
                Console.WriteLine(
                    $"handover_traffic transferId={transferId} partition={partition} clients={sessions.Count} "
                        + $"totalMs={readiness.Elapsed.TotalMilliseconds:F0} observed=[{string.Join(" ", observed)}]"
                );
            LogTransfer(transferId, partition, "target-traffic-ready");
            await teeDurable;

            HandoverRecord committedHandover;
            while (true)
            {
                foreach (ClientSession each in live)
                    EnsureAttachedBindingCurrent(each);
                // One commit for all of them, under every session's relay lock at once: a client
                // whose route went unhealthy between the checks must not be committed as switched.
                // Only the sessions that survived the traffic validation take part - a client
                // disconnected there must not veto the commit it was dropped from.
                using (RelayLocks held = RelayLocks.Take(live))
                {
                    foreach (ClientSession each in live)
                        if (!backend.Equals(each.BackendEndpoint) || !RouteHealthy(each))
                            throw new IOException(
                                "Target backend disconnected before handover commit " + backend
                            );
                    if (live.Any(each => !AttachedBindingCurrent(each)))
                        continue;
                    registry.Activate(transferId);
                    committedHandover = registry.Commit(transferId);
                    committed = true;
                }
                break;
            }
            LogTransfer(transferId, partition, "active");
            LogTransfer(transferId, partition, "committed");

            // SE-2221: the source's release goes out with the target's commit. Both follow registry.Commit and neither
            // waits for the other, so across a region link they cost one round trip, not two.
            Task release = PostCommittedWithRetry(
                ClusterUrl(source, "release") + fence,
                "source release"
            );
            _ = release.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            await PostCommittedWithRetry(
                ClusterUrl(target, "commit")
                    + fence
                    + "&committedGeneration="
                    + committedHandover.CommittedGeneration,
                "target commit",
                notAdopted.Count == 0 ? null : string.Join(",", notAdopted.Select(x => x.ClientId))
            );
            LogTransfer(transferId, partition, "target-committed");

            // PLAYER-VISIBLE: the blackout ends HERE, not after the source release below.
            // registry.Commit has already run, and the commit block above throws unless every live
            // session is bound to the target - so no live session can still point at the node whose
            // grids the release is about to delete, and an early un-freeze cannot deliver a packet
            // to it. The release is the SOURCE's cleanup; the client does not depend on it.
            // Waiting for it cost 9.7% of all player blackout time: p95 562 ms, of which 541 ms is
            // the source's own game thread inside CloseEntities. It is a hump, not a flat tax -
            // ~14% of the 2.7-3.1 s band of multi-second freezes and ~4% of the extreme tail, where
            // a slow import dominates instead. See cluster-regression
            // findings/the-player-waits-for-the-source-node-to-delete-the-grids.md
            //
            // Failure semantics unchanged: `committed` is already true, so a release failure
            // rethrows past the catch's cleanup block exactly as before (at `await release`), and the
            // `finally` calls CompleteSwitch again harmlessly.
            CompleteSwitch();
            // Separate stamp: begun->released still measures the TRANSFER, begun->unfrozen measures
            // the PLAYER. Without it this change looks like no change in every existing table.
            LogTransfer(transferId, partition, "unfrozen");

            await release;
            LogTransfer(transferId, partition, "released");
            registry.FinalizeReconciliation(transferId);
        }
        catch (Exception failure)
        {
            // A pending apply refuses capture before freezing. Wait for rollback to confirm it
            // was a deferral. A placeholder also needs its ownership claim released.
            bool capturePending = failure is RegistryApplyPendingRefusal && !placeholderClaimed;
            bool sessionEnded = failure is ClientSessionEndedException;
            HandoverImportException? rejection = failure as HandoverImportException;
            bool reportAfterCleanupFailure =
                capturePending || sessionEnded || rejection?.Signature != null;
            if (!reportAfterCleanupFailure)
                ReportHandoverFailure(transferId, partition, failure);
            if (!committed)
            {
                // A switch whose route change never began left the client where it was.
                ClientSession[] unconfirmed;
                lock (incompleteSwitches)
                {
                    foreach (
                        ClientSession each in incompleteSwitches
                            .Where(x => !x.Value)
                            .Select(x => x.Key)
                            .ToArray()
                    )
                        incompleteSwitches.Remove(each);
                    unconfirmed = [.. incompleteSwitches.Keys];
                }
                List<Exception> cleanupFailures = [];
                // Every session that made it onto the target goes back to the source, which is still
                // holding the partition frozen; one that fails to come back is disconnected below.
                List<ClientSession> stranded = [];
                // SE-2235: sessions whose way back timed out on the target's detach ack (the target cut off). They go
                // back without it once the target is fenced or held below; only then may the ack be skipped.
                List<ClientSession> awaitingFence = [];
                // SE-2237: a switch still unconfirmed when the import failed or the target fell silent goes back like a
                // confirmed one, and is re-adopted on the source with its captured view: the target never got its
                // CLIENT_CONNECTED, so it cannot have adopted it. Only a session replayed to the target ends.
                foreach (
                    ClientSession unconfirmedSwitch in unconfirmed.Where(x =>
                        !ReferenceEquals(x.ConnectReplayedOn, GetNodeLink(backend))
                    )
                )
                {
                    Console.WriteLine(
                        $"Client {unconfirmedSwitch.ClientId}'s switch to {backend} was unconfirmed; taking it back to the source"
                    );
                    switchedSessions.Add(unconfirmedSwitch);
                    lock (incompleteSwitches)
                        incompleteSwitches.Remove(unconfirmedSwitch);
                }
                foreach (ClientSession each in switchedSessions)
                {
                    try
                    {
                        SwitchBackend(each, sourceBackend);
                        AttachBackend(each);
                    }
                    catch (DetachTimeoutException)
                    {
                        awaitingFence.Add(each);
                    }
                    catch (Exception e)
                    {
                        stranded.Add(each);
                        if (e is not ClientSessionEndedException)
                            cleanupFailures.Add(e);
                    }
                }
                if (switchedSessions.Count != 0 && stranded.Count == 0 && awaitingFence.Count == 0)
                    LogTransfer(transferId, partition, "source-restored");
                // SE-2235: the source thaws only once the target can no longer import this transfer: it answered the
                // discard (an unknown transfer leaves a tombstone there), or the Registry fenced its grant before the target
                // presented it. Otherwise a body still in flight, across a cut region link for one, could be imported after
                // the thaw (SE-2199: 34 s later). Then the source stays frozen and reconciliation settles the handover.
                bool targetFenced = !prepared;
                // SE-2468: after a persistence failure the Registry's memory may hold what the disk never got (a
                // Commit whose flush threw). The nodes are told nothing more; the restart reconciles from the disk.
                if (prepared && !registry.PersistenceFailed)
                {
                    try
                    {
                        bool found = await PostCleanup(ClusterUrl(target, "discard") + fence);
                        targetFenced = true;
                        LogTransfer(
                            transferId,
                            partition,
                            found ? "discarded" : "discard-not-found"
                        );
                    }
                    catch (Exception e)
                    {
                        cleanupFailures.Add(e);
                    }
                }
                if (!targetFenced)
                {
                    try
                    {
                        targetFenced = registry.FenceTarget(transferId);
                    }
                    catch (Exception e)
                    {
                        cleanupFailures.Add(e);
                    }
                    LogTransfer(
                        transferId,
                        partition,
                        targetFenced ? "target-fenced" : "source-held"
                    );
                    // SE-2199: the paused line waits for the re-adopt below (AnnounceHeld); the cap counts from here.
                    if (!targetFenced && captured)
                        NoteHeld(transferId, partition, announce: false);
                }
                // SE-2235: the one exception to waiting for the detach ack. A target the client cannot reach and that
                // the Registry fenced, or that holds a claimed import its source stays frozen for (source-held), cannot
                // commit, so it is no live backend: the sessions cut off from it go back to the source without the ack
                // that cannot cross the cut. Kept there (re-adopted below), a held source's clients wait frozen with the
                // paused line until reconciliation settles the handover, instead of having their sessions ended. The
                // target is sent their detach again until it acks (SendStaleTargetDetaches). Anywhere else, and before
                // this point, a reachable target always acks first, so a client is never on two live backends.
                List<ClientSession> withoutAck = [];
                foreach (ClientSession each in awaitingFence)
                {
                    try
                    {
                        if (!targetFenced && !captured)
                            throw new InvalidOperationException(
                                "the cut-off target is neither fenced nor held"
                            );
                        // The timed-out detach already dropped the target binding: this switch sends no second one.
                        lock (each.RelayLock)
                            each.DetachingLink = null;
                        SwitchBackend(each, sourceBackend);
                        AttachBackend(each);
                        withoutAck.Add(each);
                    }
                    catch (Exception e)
                    {
                        stranded.Add(each);
                        if (e is not ClientSessionEndedException)
                            cleanupFailures.Add(e);
                    }
                }
                if (withoutAck.Count != 0)
                {
                    var stale = _staleTargetClients.GetOrAdd(backend, _ => new());
                    foreach (ClientSession each in withoutAck)
                        stale.TryAdd(each.ClientId, new StaleDetach());
                    if (!targetFenced)
                        _cutOffClients[transferId] = (backend, withoutAck.ToArray());
                    LogTransfer(
                        transferId,
                        partition,
                        "source-restored-without-target-ack",
                        $" clients={string.Join(",", withoutAck.Select(x => x.ClientId))} target={(targetFenced ? "fenced" : "held")}"
                    );
                }
                // T-0369: the switch DETACHED each of these clients from the source, which is a disconnect there
                // (vanilla ClientLeft: the player is removed, the body stays), and the restore above attached them
                // again as fresh connections. Nothing made such a connection a player again: the source thawed,
                // reported the partition with no client, and the session stayed attached, routed and served by
                // nobody (303693 / client ...023, 2026-10-02 00:05:08 until the forced reconnect at 00:11:48).
                // The source is asked what the target would have been asked, with the view the client left with,
                // BEFORE the thaw: the thaw resumes the client's replication, and an adoption needs an empty view.
                // A client the source cannot take back is ended instead, so its reconnect is a real join.
                List<ClientSession> unadopted = [];
                if (switchedWith != null && switchedSessions.Count != stranded.Count)
                {
                    List<ClientSession> returned = [.. switchedSessions.Except(stranded)];
                    using CancellationTokenSource budget = new(
                        SourceReadoptBudget + TimeSpan.FromSeconds(returned.Count - 1)
                    );
                    foreach (ClientSession each in returned)
                    {
                        try
                        {
                            if (adoptedOnTarget.Contains(each))
                                throw new InvalidOperationException(
                                    "the target had already adopted it, its captured view is stale"
                                );
                            await ReadoptOnSource(
                                source,
                                each,
                                switchedWith.StateFor(each.ClientId),
                                budget.Token
                            );
                        }
                        catch (Exception e)
                        {
                            unadopted.Add(each);
                            Console.WriteLine(
                                $"Client {each.ClientId} could not be re-adopted on source {source} after the aborted handover "
                                    + $"of partition {partition}: {e.Message}; ending its session so it rejoins"
                            );
                        }
                    }
                    if (unadopted.Count != returned.Count)
                        LogTransfer(
                            transferId,
                            partition,
                            "source-readopted",
                            $" clients={string.Join(",", returned.Except(unadopted).Select(x => x.ClientId))}"
                        );
                }
                // SE-2199 (real-client freeze case 1): the paused line went out 41 ms before the re-adopt, to a client
                // that was no player on the source yet, and was lost. It goes out once the clients are back.
                if (!targetFenced && captured)
                    AnnounceHeld(transferId, partition, switchedSessions.Select(x => x.ClientId));
                bool sourceHadNoCapture = false;
                if (captured && targetFenced && !registry.PersistenceFailed)
                {
                    try
                    {
                        // SE-2362: a source whose row moved on (its lease expired, another node recovered the
                        // partition) is released, not thawed.
                        string cleanup = SourceCleanup(registry, transferId);
                        bool found = await PostCleanup(ClusterUrl(source, cleanup) + fence);
                        sourceHadNoCapture = !found;
                        LogTransfer(
                            transferId,
                            partition,
                            found
                                ? (cleanup == "thaw" ? "source-thawed" : "source-released-stale")
                                : "source-thaw-not-found"
                        );
                    }
                    catch (Exception e)
                    {
                        cleanupFailures.Add(e);
                    }
                }
                if (cleanupFailures.Count == 0)
                {
                    try
                    {
                        if (begun)
                        {
                            registry.Abort(transferId);
                            aborted = true;
                            LogHandoverAbort(
                                transferId,
                                partition,
                                capturePending && sourceHadNoCapture
                            );
                            RecordImportValidationAbort(registry, transferId, rejection);
                        }
                        safeRoute = true;
                    }
                    catch (Exception e)
                    {
                        cleanupFailures.Add(e);
                    }
                }
                // #1283: kept, the claimed placeholder row would lapse unowned and unrecoverable (see the claim). Released,
                // it is reaped as stillborn (no save, no lineage) and the next pass claims the placeholder afresh. Not while
                // a begun transfer is still open: that one is reconciliation's.
                if (placeholderClaimed && (!begun || aborted))
                {
                    try
                    {
                        registry.ReleasePartition(
                            partition,
                            owner.Node!,
                            owner.Epoch,
                            owner.Generation
                        );
                        LogTransfer(transferId, partition, "placeholder-released");
                    }
                    catch (Exception e)
                    {
                        Console.WriteLine(
                            $"Could not release placeholder partition {partition} after its failed handover: {e.Message}"
                        );
                    }
                }

                foreach (ClientSession each in sessions)
                    DiscardServerBacklog(each);
                ClientSession[] stillIncomplete;
                lock (incompleteSwitches)
                    stillIncomplete = [.. incompleteSwitches.Keys];
                foreach (ClientSession each in stillIncomplete)
                    if (each is { Client.Connected: true })
                    {
                        Console.WriteLine(
                            $"Ending client {each.ClientId}'s session after an unconfirmed handover switch"
                        );
                        each.Client?.Disconnect();
                    }
                foreach (ClientSession each in stranded)
                    each.Client?.Disconnect();
                foreach (ClientSession each in unadopted)
                    ForceReconnect(each, "handover-abort-source-readopt-failed");
                if (cleanupFailures.Count != 0)
                {
                    AggregateException combined = new([failure, .. cleanupFailures]);
                    if (reportAfterCleanupFailure)
                        ReportHandoverFailure(transferId, partition, combined);
                    throw combined;
                }
                if (capturePending && (!sourceHadNoCapture || !aborted))
                    ReportHandoverFailure(transferId, partition, failure);
                if (sessionEnded)
                    throw new RegistryConflictException(failure.Message);
            }
            throw;
        }
        finally
        {
            if (pause != null)
            {
                pause.Release.TrySetResult();
                _handoverPauses.TryRemove(
                    new KeyValuePair<string, HandoverPause>(transferId, pause)
                );
            }
            // Idempotent; on the success path it has already run, before the source release.
            CompleteSwitch();
        }
    }

    /// <summary>
    /// Holds the relay locks of several sessions at once, always in client-id order so two handovers
    /// that overlap on a client can never take them in opposite orders and deadlock.
    /// </summary>
    private sealed class RelayLocks : IDisposable
    {
        private readonly List<object> _held = [];

        public static RelayLocks Take(IEnumerable<ClientSession> sessions)
        {
            RelayLocks locks = new();
            try
            {
                foreach (ClientSession session in sessions.OrderBy(x => x.ClientId))
                {
                    Monitor.Enter(session.RelayLock);
                    locks._held.Add(session.RelayLock);
                }
                return locks;
            }
            catch
            {
                locks.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            for (int i = _held.Count - 1; i >= 0; i--)
                Monitor.Exit(_held[i]);
            _held.Clear();
        }
    }

    /// <summary>SE-2577: whether a source's capture answer crosses the region link: its host's region (hosts file) is
    /// not the Gateway's. Its address can't say (the one-host delay bench runs region nodes on loopback), and gzip on
    /// a local handover only adds to the freeze.</summary>
    internal bool CaptureAcrossRegions(string sourceNode) =>
        RegionOfNode(sourceNode) != _options.Region;

    private async Task<HandoverCapture> CaptureFromSource(
        string url,
        ulong partition,
        bool keep,
        bool gzip,
        string? clients = null
    )
    {
        // SE-2237: a source across the region link gzips its answer. Its network state is text, and raw the answer
        // (27-30 KB on the delayed rig) outgrew the initial TCP window: the second half waited for the first ACKs, a
        // round trip more across the link (rig: 330 ms back instead of 110). A node without it answers plain.
        if (gzip)
            url += "&encoding=gzip";
        // SE-2237: the send time, against the node's capture_request receivedAtMs (both UTC).
        long sentAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Stopwatch watch = Stopwatch.StartNew();
        try
        {
            return await Fetch();
        }
        finally
        {
            Console.WriteLine(
                $"capture_call partition={partition} sentAtMs={sentAtMs} ms={watch.ElapsedMilliseconds} url={url.Split('?')[0]}"
            );
        }

        async Task<HandoverCapture> Fetch()
        {
            try
            {
                // SE-2192 §9: with keep, the source keeps the sector for the target and answers without it.
                string captureUrl = keep ? url + "&keep=true" : url;
                using HttpResponseMessage response =
                    clients == null
                        ? await _http.GetAsync(captureUrl)
                        : await _http.PostAsync(captureUrl, new StringContent(clients));
                response.EnsureSuccessStatusCode();
                HandoverCapture capture = HandoverCapture.Parse(
                    CaptureBody(response, await response.Content.ReadAsByteArrayAsync())
                );
                if (!keep)
                    return capture;
                if (!response.Headers.TryGetValues("X-Capture-Sector-Sha256", out var hash))
                    return capture; // a source without §9 answered the full capture
                return capture with
                {
                    Kept = new KeptSector(
                        int.Parse(
                            response.Headers.GetValues("X-Capture-Sector-Bytes").First(),
                            CultureInfo.InvariantCulture
                        ),
                        long.Parse(
                            response.Headers.GetValues("X-Capture-Sector-Body-Bytes").First(),
                            CultureInfo.InvariantCulture
                        ),
                        hash.First()
                    ),
                };
            }
            // Only a registry-backed move can retry a pending partition claim.
            catch (HttpRequestException e)
                when (_registry != null && e.StatusCode == HttpStatusCode.Conflict)
            {
                throw new RegistryApplyPendingRefusal(
                    $"Partition {partition} capture refused: a registry request about it is unanswered on the source",
                    e
                );
            }
        }
    }

    /// <summary>
    /// SE-2192 (MultiRegion.md §9), <c>handover.fetch</c>: whether the target fetches the sector from the source node
    /// (direct) instead of the gateway carrying it (via-gateway). auto, the default: direct when both nodes are on the
    /// same host and it is not the gateway's, so a sector between two nodes of a remote host never crosses the region
    /// link. SE-2221: between the gateway's host and another, via-gateway crosses the link once either way, inside a call
    /// the handover makes anyway (the capture or the import); direct added the target's own fetch across it, on a new
    /// connection, which cost three round trips more.
    /// </summary>
    private bool DirectFetch(string source, string target)
    {
        string mode = "auto";
        _registry?.HandoverConfig().Values.TryGetValue("handover.fetch", out mode!);
        return mode switch
        {
            "direct" => true,
            "auto" or null => !OnGatewayHost(source) && SameHost(source, target),
            _ => false,
        };
    }

    private static readonly Lazy<HashSet<IPAddress>> GatewayAddresses = new(() =>
        System
            .Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
            .Select(address => address.Address)
            .ToHashSet()
    );

    private static bool SameHost(string a, string b) =>
        string.Equals(HostOf(a), HostOf(b), StringComparison.OrdinalIgnoreCase);

    private static string HostOf(string endpoint)
    {
        string host = endpoint;
        int colon = host.LastIndexOf(':');
        if (colon > 0 && host.IndexOf(':') == colon || host.StartsWith('['))
            host = host.Substring(0, colon);
        return host.Trim('[', ']');
    }

    private static bool OnGatewayHost(string endpoint)
    {
        string host = endpoint;
        int colon = host.LastIndexOf(':');
        if (colon > 0 && host.IndexOf(':') == colon || host.StartsWith('['))
            host = host.Substring(0, colon);
        host = host.Trim('[', ']');
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        return IPAddress.TryParse(host, out IPAddress? address)
            && (IPAddress.IsLoopback(address) || GatewayAddresses.Value.Contains(address));
    }

    /// <summary>T-0354b: the waits between attempts of <see cref="WhenRegistryApplied"/> (3.1 s in all: a claim's 3 s request timeout and a frame).</summary>
    internal static readonly TimeSpan[] RegistryApplyRetryDelays =
    [
        TimeSpan.FromMilliseconds(100),
        TimeSpan.FromMilliseconds(200),
        TimeSpan.FromMilliseconds(400),
        TimeSpan.FromMilliseconds(800),
        TimeSpan.FromMilliseconds(1600),
    ];

    /// <summary>
    /// T-0354b: a REQUESTED handover (POST /handover, a pull demand) of a partition whose source has a registry request
    /// about it unanswered. Since T-0354 the claim of a new layout's id is answered a frame or two after the layout is
    /// made, not inside the membership pass, and a move asked right after a spawn or paste (P3-HND-02) was refused with
    /// a 500. The refusal comes before anything is frozen, and the cleanup has thawed and aborted cleanly when it
    /// surfaces here, so the whole handover is asked again, at <see cref="RegistryApplyRetryDelays"/>; then it fails as
    /// <see cref="RegistryBusyException"/> (503: come back later). An automatic move is not wrapped: its backoff retries it.
    /// </summary>
    internal static async Task WhenRegistryApplied(
        ulong partition,
        Func<Task> handover,
        Func<TimeSpan, Task>? delay = null,
        TimeSpan roundTrip = default
    )
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await handover();
                if (attempt != 0)
                    Console.WriteLine(
                        $"Partition {partition} handover went through after {attempt} retr{(attempt == 1 ? "y" : "ies")} (registry request answered)"
                    );
                return;
            }
            catch (RegistryApplyPendingRefusal refusal)
            {
                if (attempt == RegistryApplyRetryDelays.Length)
                    throw new RegistryBusyException(
                        refusal.Message + $"; still refused after {attempt} retries"
                    );
                // SE-2192: each wait plus a round trip, so a remote source's claim has the same time to be answered.
                TimeSpan wait = RegistryApplyRetryDelays[attempt] + roundTrip;
                Console.WriteLine(
                    $"{refusal.Message}; handover asked again in {wait.TotalMilliseconds:F0} ms"
                );
                await (delay ?? Task.Delay)(wait);
            }
        }
    }

    private async Task FencedClientlessHandover(
        string source,
        string target,
        IPEndPoint backend,
        ulong partition,
        bool pauseAfterCapture = false,
        bool allowRemoteUse = false
    )
    {
        GatewayRegistry registry =
            _registry
            ?? throw new InvalidOperationException("Clientless handover requires the registry");
        (NodeRegistration sourceNode, NodeRegistration targetNode) = ResolveFencedNodes(
            registry,
            source,
            target,
            backend
        );
        PartitionInfo sourcePartition =
            GetPartitions(source).Partitions.SingleOrDefault(x => x.Id == partition)
            ?? throw new InvalidOperationException($"Source did not report partition {partition}");
        // A node reports a client for every ONLINE player whose body is in the partition -
        // and a disconnected player's body re-binds as such on every warm boot, which made any
        // partition holding an abandoned character permanently unmovable ("not clientless",
        // partition 74's spawn-point pulls, 2026-08-11). Only a client with a live gateway session
        // needs its session moved with the partition; a resident body without one is cargo.
        if (
            !allowRemoteUse
            && (sourcePartition.RemoteUsers is { Length: > 0 } || registry.HasRemoteUse(partition))
        )
            throw new InvalidOperationException("remote-use");
        ulong[] connectedReported = sourcePartition.Clients.Where(_clients.ContainsKey).ToArray();
        if (connectedReported.Length != 0)
            throw new InvalidOperationException(
                $"Partition {partition} is not clientless (connected: {string.Join(",", connectedReported)})"
            );
        // The node report lags the registry after a client switch; a partition routed to a
        // connected client must never move without its client, whatever the report says -
        // but only for the length of that lag. This is the same rule as the scheduler's
        // route-over-report count and it expires the same way, because expiring only one
        // half converts a quiet deferral into a thrown handover and the partition stays
        // pinned either way. Past the grace the node report wins: the owning node has said
        // "no connected client on this partition" for RouteOverReportGrace, so the route is
        // stale and the partition may move. A missing entry means the disagreement has not
        // been observed by a scheduler pass yet, which is the conservative case - throw.
        ulong[] routedConnected =
        [
            .. _clients.Keys.Where(client =>
                registry.GetClientPartition(client)?.Partition == partition
            ),
        ];
        if (routedConnected.Length != 0)
        {
            if (!RoutePinStale(partition))
                throw new InvalidOperationException(
                    $"Partition {partition} is routed to a connected client"
                );
            Console.WriteLine(
                $"Partition {partition} is routed to connected client(s) "
                    + $"{string.Join(",", routedConnected)} but its node has reported it clientless for at least "
                    + $"{RouteOverReportGrace.TotalSeconds:F0}s; moving it on the node's report"
            );
        }
        // T-0313 (race review F7): the joining-client guard ran only on the automatic client-bearing path, so a
        // pull demand, an operator/rotator /handover or a drain could move the home or placement partition of a
        // client still joining (held, not world-ready, or inside the post-ready settle) - it then attaches where
        // its body is not, gets a fresh one, and the election despawns one of the two (T-0237 shape). Every
        // clientless move comes through here, so the guard lives here; the automatic path's backoff and the
        // callers' failure handling treat the refusal like any other deferral.
        if (JoiningClientPlacedIn(partition) is var joining && joining != 0)
            throw new InvalidOperationException(
                $"Partition {partition} is the placement or home of client {joining}, which is still joining; clientless handover deferred"
            );
        PartitionOwnership owner;
        try
        {
            owner = registry.GetPartitionOwner(partition);
        }
        catch (ArgumentException) when (registry.IsAllocatedUnclaimed(partition))
        {
            // T-0354b: the source made the layout a moment ago and its claim has not reached the registry yet.
            throw new RegistryApplyPendingRefusal(
                $"Partition {partition} is not claimed yet (the source's claim is under way)"
            );
        }
        // T-0373: the registry hands out its LIVE row, and a topology change releases it IN PLACE (Node = null).
        // Live 2026-10-02 07:04:35.26: 307625 was split on node-187 between this read and Begin below, Begin got
        // owner.Node == null and its node lookup threw "Value cannot be null. (Parameter 'key')". A copy keeps what
        // was checked; Begin then refuses the stale generation as "ownership is fenced".
        owner = owner with
        { };
        if (sourceNode.Node != owner.Node || sourceNode.Epoch != owner.Epoch)
            // w22 2026-08-21: partitions 1 and 3 hit this 27 times in 4.5 h and never recovered, and the
            // message could not distinguish a dead epoch from a different live node from a null owner -
            // see findings/partitions-1-and-3-are-permanently-unschedulable.md. Name the actual owner.
            throw new RegistryConflictException(
                $"Partition {partition} owner does not match source endpoint '{source}'"
                    + $" (source {sourceNode.Node} epoch {sourceNode.Epoch}, registry owner {owner.Node} epoch {owner.Epoch})"
            );

        uint generation = checked((uint)owner.Generation);
        string transferId = Guid.NewGuid().ToString("D");
        string fence = $"?transferId={transferId}&partition={partition}&generation={generation}";
        bool begun = false;
        bool captured = false;
        bool prepared = false;
        bool committed = false;
        HandoverPause? pause = null;
        string? presyncId = await TryPresync(source, target, partition);
        string presyncQuery = presyncId == null ? "" : "&presync=" + presyncId;
        try
        {
            registry.Begin(
                transferId,
                partition,
                owner.Node,
                owner.Epoch,
                owner.Generation,
                targetNode.Node,
                targetNode.Epoch
            );
            begun = true;
            HandoverTelemetry.Transfer telemetry = _handoverTelemetry.Begin(
                transferId,
                partition,
                owner.Node,
                targetNode.Node,
                clients: 0,
                sourcePartition.Pcu,
                sourcePartition.MemberCount
            );
            LogTransfer(
                transferId,
                partition,
                "begun",
                presyncId == null ? "" : $" presync={presyncId}"
            );

            captured = true;
            HandoverCapture handover = await CaptureFromSource(
                ClusterUrl(source, "capture")
                    + fence
                    + "&clientless=true"
                    + (allowRemoteUse ? "&allowRemoteUse=true" : "")
                    + presyncQuery,
                partition,
                DirectFetch(source, target),
                CaptureAcrossRegions(sourceNode.Node)
            );
            if (handover.ClientStates.Count != 0)
                throw new InvalidDataException("Clientless capture included client state");
            telemetry.SectorBytes = handover.SectorLength;
            telemetry.NetworkStateBytes = handover.NetworkState.Length;
            LogTransfer(
                transferId,
                partition,
                "captured",
                $" sectorBytes={handover.SectorLength}" + ImportSizing(handover)
            );
            // SE-2192: the source's tee is asked about while the target imports; one round trip less frozen.
            // SE-2221: also for a sector the gateway carries, now that a remote source's capture does.
            Task teeDurable = EarlyDurableTee(source, transferId, partition, handover);

            if (pauseAfterCapture)
            {
                pause = new HandoverPause(transferId, partition, null);
                if (!_handoverPauses.TryAdd(transferId, pause))
                    throw new InvalidOperationException("Duplicate handover pause " + transferId);
                LogTransfer(transferId, partition, "paused-after-capture");
                await pause.Release.Task;
                LogTransfer(transferId, partition, "pause-released");
            }

            // SE-2221: the prepare (the network state; for a crew, which clients this transfer carries, so the target can
            // refuse to commit on a partial adoption) goes in the import call, one round trip less to a remote target.
            prepared = true;
            byte[] prepareState = PrepareBody(handover.NetworkState);
            LogTransfer(
                transferId,
                partition,
                "prepared",
                $" with=import prepareBytes={prepareState.Length}"
            );

            handover = await ImportWithFallback(
                source,
                target,
                partition,
                fence,
                null,
                handover,
                transferId,
                presyncId != null,
                () =>
                    registry.IssueGrant(
                        new(
                            "handover",
                            transferId,
                            partition,
                            owner.Generation,
                            0,
                            sourceNode.Node,
                            sourceNode.Epoch,
                            targetNode.Node
                        )
                    ),
                prepareState
            );
            LogTransfer(transferId, partition, "imported");
            await teeDurable;

            registry.Activate(transferId);
            HandoverRecord committedHandover = registry.Commit(transferId);
            committed = true;
            LogTransfer(transferId, partition, "active");
            LogTransfer(transferId, partition, "committed");

            // SE-2221: the source's release goes out with the target's commit. Both follow registry.Commit and neither
            // waits for the other, so across a region link they cost one round trip, not two.
            Task release = PostCommittedWithRetry(
                ClusterUrl(source, "release") + fence,
                "source release"
            );
            _ = release.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            await PostCommittedWithRetry(
                ClusterUrl(target, "commit")
                    + fence
                    + "&committedGeneration="
                    + committedHandover.CommittedGeneration,
                "target commit"
            );
            LogTransfer(transferId, partition, "target-committed");

            await release;
            LogTransfer(transferId, partition, "released");
            registry.FinalizeReconciliation(transferId);
        }
        catch (Exception failure)
        {
            bool capturePending = failure is RegistryApplyPendingRefusal;
            HandoverImportException? rejection = failure as HandoverImportException;
            bool reportAfterCleanupFailure = capturePending || rejection?.Signature != null;
            if (!reportAfterCleanupFailure)
                ReportHandoverFailure(transferId, partition, failure);
            if (!committed)
            {
                List<Exception> cleanupFailures = [];
                // SE-2235: the source thaws only once the target can no longer import this transfer: it answered the
                // discard (an unknown transfer leaves a tombstone there), or the Registry fenced its grant before the target
                // presented it. Otherwise a body still in flight, across a cut region link for one, could be imported after
                // the thaw (SE-2199: 34 s later). Then the source stays frozen and reconciliation settles the handover.
                bool targetFenced = !prepared;
                // SE-2468: after a persistence failure the Registry's memory may hold what the disk never got (a
                // Commit whose flush threw). The nodes are told nothing more; the restart reconciles from the disk.
                if (prepared && !registry.PersistenceFailed)
                {
                    try
                    {
                        bool found = await PostCleanup(ClusterUrl(target, "discard") + fence);
                        targetFenced = true;
                        LogTransfer(
                            transferId,
                            partition,
                            found ? "discarded" : "discard-not-found"
                        );
                    }
                    catch (Exception e)
                    {
                        cleanupFailures.Add(e);
                    }
                }
                if (!targetFenced)
                {
                    try
                    {
                        targetFenced = registry.FenceTarget(transferId);
                    }
                    catch (Exception e)
                    {
                        cleanupFailures.Add(e);
                    }
                    LogTransfer(
                        transferId,
                        partition,
                        targetFenced ? "target-fenced" : "source-held"
                    );
                    if (!targetFenced && captured)
                        NoteHeld(transferId, partition);
                }
                bool sourceHadNoCapture = false;
                if (captured && targetFenced && !registry.PersistenceFailed)
                {
                    try
                    {
                        // SE-2362: a source whose row moved on (its lease expired, another node recovered the
                        // partition) is released, not thawed.
                        string cleanup = SourceCleanup(registry, transferId);
                        bool found = await PostCleanup(ClusterUrl(source, cleanup) + fence);
                        sourceHadNoCapture = !found;
                        LogTransfer(
                            transferId,
                            partition,
                            found
                                ? (cleanup == "thaw" ? "source-thawed" : "source-released-stale")
                                : "source-thaw-not-found"
                        );
                    }
                    catch (Exception e)
                    {
                        cleanupFailures.Add(e);
                    }
                }
                if (cleanupFailures.Count == 0)
                {
                    try
                    {
                        if (begun)
                        {
                            registry.Abort(transferId);
                            LogHandoverAbort(
                                transferId,
                                partition,
                                capturePending && sourceHadNoCapture
                            );
                            RecordImportValidationAbort(registry, transferId, rejection);
                        }
                    }
                    catch (Exception e)
                    {
                        cleanupFailures.Add(e);
                    }
                }
                if (cleanupFailures.Count != 0)
                {
                    var incomplete = new AggregateException([failure, .. cleanupFailures]);
                    if (reportAfterCleanupFailure)
                        ReportHandoverFailure(transferId, partition, incomplete);
                    throw incomplete;
                }
                if (capturePending && (!sourceHadNoCapture || !begun))
                    ReportHandoverFailure(transferId, partition, failure);
            }
            throw;
        }
        finally
        {
            if (pause != null)
            {
                pause.Release.TrySetResult();
                _handoverPauses.TryRemove(
                    new KeyValuePair<string, HandoverPause>(transferId, pause)
                );
            }
        }
    }

    private bool MatchesConfiguredPair(string source, string target, IPEndPoint backend) =>
        _options.SourceControl != null
        && _options.TargetControl != null
        && _options.TargetBackend != null
        && string.Equals(
            source.TrimEnd('/'),
            _options.SourceControl.TrimEnd('/'),
            StringComparison.OrdinalIgnoreCase
        )
        && string.Equals(
            target.TrimEnd('/'),
            _options.TargetControl.TrimEnd('/'),
            StringComparison.OrdinalIgnoreCase
        )
        && backend.Equals(_options.TargetBackend);

    /// <summary>
    /// A fenced transfer is not pinned to a configured rotation direction: any pair of distinct
    /// registered regular nodes is valid as long as the endpoints match their registrations and the
    /// target is active (a closing source is legal - that is what draining is). The
    /// partition-ownership check downstream still requires the source to own the moving partition,
    /// and the client-bearing path requires the session to sit on the resolved source backend.
    /// The configured-pair shortcut keeps the registry-less debug shape working.
    /// </summary>
    private (NodeRegistration Source, NodeRegistration Target) ResolveFencedNodes(
        GatewayRegistry registry,
        string source,
        string target,
        IPEndPoint backend
    )
    {
        if (MatchesConfiguredPair(source, target, backend))
            return (
                registry.GetNodeByEndpoint(_options.Backend.ToString()),
                registry.GetNodeByEndpoint(backend.ToString())
            );
        return ResolveNodePair(registry.Nodes(), source, target, backend)
            ?? throw new ArgumentException(
                "Handover endpoints do not match the configured source and target nodes"
            );
    }

    internal static (NodeRegistration Source, NodeRegistration Target)? ResolveNodePair(
        IEnumerable<NodeRegistration> nodes,
        string source,
        string target,
        IPEndPoint backend
    )
    {
        NodeRegistration? sourceNode = nodes.SingleOrDefault(node =>
            node.Role == NodeRole.Regular
            && node.State is NodeState.Active or NodeState.Closed
            && ControlEndpointMatches(source, node.ControlEndpoint)
        );
        NodeRegistration? targetNode = nodes.SingleOrDefault(node =>
            node.Role == NodeRole.Regular
            && node.State == NodeState.Active
            && ControlEndpointMatches(target, node.ControlEndpoint)
        );
        if (
            sourceNode == null
            || targetNode == null
            || sourceNode.Node == targetNode.Node
            || !backend.Equals(
                EndpointParser.Parse(targetNode.Endpoint, DirectTransportConstants.DefaultPort)
            )
        )
            return null;
        return (sourceNode, targetNode);
    }

    // Registered control endpoints carry the http:// scheme while handover endpoints (and ClusterUrl)
    // use bare host:port - compare and pass them scheme-less.
    private static bool ControlEndpointMatches(string endpoint, string? control) =>
        control != null
        && string.Equals(
            StripScheme(endpoint).TrimEnd('/'),
            StripScheme(control).TrimEnd('/'),
            StringComparison.OrdinalIgnoreCase
        );

    private static string StripScheme(string endpoint) =>
        endpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            ? endpoint["http://".Length..]
        : endpoint.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? endpoint["https://".Length..]
        : endpoint;

    /// <summary>
    /// One reconciliation pass at a time. Two passes over the same record both probe its nodes and both send the
    /// outcome (SE-2443: a second "target discard" and "source thaw"); the automatic loop and a direct call (startup,
    /// a self-test) are otherwise free to overlap.
    /// </summary>
    private readonly SemaphoreSlim _reconcileGate = new(1, 1);

    private async Task ReconcileHandovers()
    {
        await _reconcileGate.WaitAsync();
        try
        {
            await ReconcilePendingHandovers();
        }
        finally
        {
            _reconcileGate.Release();
        }
    }

    private async Task ReconcilePendingHandovers()
    {
        GatewayRegistry registry = _registry!;
        NodeRegistration[] nodes = registry.Nodes();
        foreach (HandoverRecord handover in registry.PendingReconciliation())
        {
            // SE-2468 (StateDurability.md, "Executor acknowledgements and persistence faults"): handover advancement
            // stops at a persistence failure. No release, thaw or discard is decided on records the disk may not have.
            if (registry.PersistenceFailed)
                return;
            // T-0296 round 2: one record that cannot be settled this pass (a node answering an error, a registry
            // fence) must not end the pass. The automatic loop runs this FIRST, so a throw here used to repeat at the
            // same record every second and wedge the whole loop: balancing, scale-in drains, the catalogue GC and
            // every other record's reconciliation.
            try
            {
                await ReconcileHandover(registry, nodes, handover);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine(
                    $"Handover reconciliation of {handover.Id} (partition {handover.Partition}, {handover.State}) "
                        + $"failed this pass: {e.GetType().Name}: {SecretRedactor.Redact(e.Message)}"
                );
            }
        }
    }

    private async Task ReconcileHandover(
        GatewayRegistry registry,
        NodeRegistration[] nodes,
        HandoverRecord handover
    )
    {
        // The record names its nodes by (id, epoch). T-0296 round 2: a side whose recorded epoch is gone (the id
        // re-registered under a new epoch, or its row was released) or whose control endpoint is unknown is probed as
        // UNREACHABLE: if it is still the live recorded incarnation that means Wait, otherwise it is dead and the other
        // side decides. Skipping such a record - as this did - left it Begun forever once that epoch was gone: joins
        // to the partition refused as "moving", no new handover of it, the source's frozen copy never thawed.
        NodeRegistration? sourceNode = nodes.FirstOrDefault(x =>
            x.Node == handover.SourceNode && x.Epoch == handover.SourceEpoch
        );
        NodeRegistration? targetNode = nodes.FirstOrDefault(x =>
            x.Node == handover.TargetNode && x.Epoch == handover.TargetEpoch
        );
        string? sourceControl = sourceNode?.ControlEndpoint is { } sourceEndpoint
            ? StripScheme(sourceEndpoint)
            : null;
        string? targetControl = targetNode?.ControlEndpoint is { } targetEndpoint
            ? StripScheme(targetEndpoint)
            : null;
        uint generation = checked((uint)handover.SourceGeneration);
        string fence =
            $"?transferId={handover.Id}&partition={handover.Partition}&generation={generation}";
        Task<TransferProbe> sourceTask =
            sourceControl == null
                ? Task.FromResult(new TransferProbe(false, null))
                : ProbeTransfer(sourceControl, fence);
        Task<TransferProbe> targetTask =
            targetControl == null
                ? Task.FromResult(new TransferProbe(false, null))
                : ProbeTransfer(targetControl, fence);
        await Task.WhenAll(sourceTask, targetTask);
        TransferProbe source = await sourceTask;
        TransferProbe target = await targetTask;
        bool sourceOwnerLive = registry.HasLiveOwnership(
            handover.Partition,
            handover.SourceNode,
            handover.SourceEpoch,
            handover.SourceGeneration
        );
        bool targetOwnerLive = registry.HasLiveOwnership(
            handover.Partition,
            handover.TargetNode,
            handover.TargetEpoch,
            handover.SourceGeneration + 1
        );
        // T-0296 round 2: whether the row is still at the handover's source generation, lease or not. Once it moved on
        // (the dead source's lease expiry released it, a recovery claimed it) neither Activate/Commit nor Abort can
        // pass RequireOwner: completing is impossible, and the target's copy belongs to nobody.
        bool sourceGenerationCurrent = registry.OwnedAt(
            handover.Partition,
            handover.SourceNode,
            handover.SourceEpoch,
            handover.SourceGeneration
        );
        bool targetNodeLive = registry.HasLiveNode(handover.TargetNode, handover.TargetEpoch);
        ReconciliationAction action = DecideReconciliation(
            handover,
            source,
            target,
            sourceOwnerLive,
            targetOwnerLive,
            registry.HasLiveNode(handover.SourceNode, handover.SourceEpoch),
            targetNodeLive,
            sourceGenerationCurrent
        );
        if (action == ReconciliationAction.Wait)
        {
            if (!target.Reachable && targetNodeLive)
                CapHeldSource(registry, handover);
            return;
        }
        _heldSources.TryRemove(handover.Id, out _);
        _heldSourcesLogged.TryRemove(handover.Id, out _);
        SettleCutOffClients(handover.Id, action);
        NoteReleased(handover.Id);
        // SE-2235: a target this Gateway declared dead for being unreachable did not die of the import.
        if (
            TargetDiedMidHandover(handover, action, targetNodeLive)
            && !_declaredDeadTargets.TryRemove(handover.Id, out _)
            && !registry.DiedOfLinkLoss(handover.TargetNode, handover.TargetEpoch)
        )
            registry.RecordValidationAbort(
                handover.Partition,
                TargetDiedSignature,
                $"target {handover.TargetNode} died during the uncommitted handover {handover.Id}"
            );

        // SE-2235: a reachable target that does not know the transfer is sent the discard too. It leaves a tombstone there,
        // so an import body still in flight is refused when it arrives after the source thawed.
        if (action == ReconciliationAction.Abort)
        {
            if (target.Reachable && target.Status is null or { Discarded: false })
                await PostCleanup(ClusterUrl(targetControl!, "discard") + fence);
            // SE-2328: a reachable source that does not know the transfer is sent the thaw too. It leaves a tombstone
            // there, so a capture request still in flight is refused when it arrives after the abort.
            if (source.Reachable && source.Status is null or { Released: false, Thawed: false })
                await PostCleanup(ClusterUrl(sourceControl!, "thaw") + fence);
            registry.Abort(handover.Id);
        }
        else if (action == ReconciliationAction.Complete)
        {
            HandoverRecord committed =
                handover.State == HandoverState.Committed
                    ? handover
                    : registry.Commit(registry.Activate(handover.Id).Id);
            if (
                target.Status != null
                && target.Status.CommittedGeneration != committed.CommittedGeneration
            )
                await PostCommittedWithRetry(
                    ClusterUrl(targetControl!, "commit")
                        + fence
                        + "&committedGeneration="
                        + committed.CommittedGeneration,
                    "reconciled target commit"
                );
            if (source.Status is { Released: false })
                await PostCommittedWithRetry(
                    ClusterUrl(sourceControl!, "release") + fence,
                    "reconciled source release"
                );
            registry.FinalizeReconciliation(handover.Id);
        }
        else
        {
            if (
                target.Reachable
                && target.Status is null or { Discarded: false, CommittedGeneration: 0 }
            )
                await PostCleanup(ClusterUrl(targetControl!, "discard") + fence);
            // SE-2362, SE-2327: the source's frozen copy thaws only while the row is still its own at the handover's
            // generation and nothing was committed. Otherwise the Registry has moved past that copy (a recovery may
            // already simulate the partition, or will from the saves), and a thaw makes two live copies until the
            // source notices its fence. It is released (closed) instead. SE-2328: a source that does not know the
            // transfer gets the call too; either leaves a tombstone that refuses a capture still in flight.
            if (source.Reachable && source.Status is null or { Released: false, Thawed: false })
                await PostCleanup(
                    ClusterUrl(
                        sourceControl!,
                        handover.State != HandoverState.Committed && sourceGenerationCurrent
                            ? "thaw"
                            : "release"
                    ) + fence
                );
            registry.AbandonReconciliation(handover.Id);
        }
        LogTransfer(
            handover.Id,
            handover.Partition,
            "restart-" + action.ToString().ToLowerInvariant()
        );
    }

    /// <summary>
    /// SE-2362: what a failed handover's cleanup sends its frozen source: "thaw" while the row is still the source's at
    /// the handover's generation and nothing was committed, "release" once the Registry moved past that copy.
    /// </summary>
    private static string SourceCleanup(GatewayRegistry registry, string transferId) =>
        registry.Get(transferId) is not { } handover
        || handover.State != HandoverState.Committed
            && registry.OwnedAt(
                handover.Partition,
                handover.SourceNode,
                handover.SourceEpoch,
                handover.SourceGeneration
            )
            ? "thaw"
            : "release";

    /// <summary>SE-2235: since when reconciliation has waited on an unreachable live target, per handover id.</summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _heldSources = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _heldSourcesLogged = new();
    private readonly ConcurrentDictionary<string, byte> _declaredDeadTargets = new();

    /// <summary>
    /// SE-2235: raised with true when a failed handover leaves its source frozen because the target could not be
    /// fenced, and with false once reconciliation settles that handover. No-op by default; the region notice
    /// (SE-2196) registers here where the two stacks meet.
    /// </summary>
    internal Action<ulong, bool>? HeldPartitionChanged;
    private readonly ConcurrentDictionary<string, ulong> _heldPartitions = new();

    /// <summary>
    /// SE-2235: per failed handover, the clients that went back to the source without the cut-off target's detach ack,
    /// and that target's backend.
    /// </summary>
    private readonly ConcurrentDictionary<
        string,
        (IPEndPoint Target, ClientSession[] Clients)
    > _cutOffClients = new();

    /// <summary>
    /// SE-2235: per target backend, the clients that went back to their source without its detach ack, so it may still
    /// think it has them. Each is sent the detach again when that node link comes up and when reconciliation settles the
    /// handover, until the target acks it. SE-2199: an attach of the client there sends one more just ahead of itself;
    /// the entry stays until every detach sent is acked or the new attach is, and the acks it counts are the stale
    /// binding's, never the new one's.
    /// </summary>
    private readonly ConcurrentDictionary<
        IPEndPoint,
        ConcurrentDictionary<ulong, StaleDetach>
    > _staleTargetClients = new();

    /// <summary>
    /// SE-2199: one stale target binding. <see cref="Owed"/> counts the detaches sent and not acked yet (one sent into a
    /// link that dropped is never acked, so it can stay above 0 until the next AttachAck there); <see cref="Acked"/> is set
    /// by the first ack: the node no longer has the binding, so it is not sent again.
    /// </summary>
    private sealed class StaleDetach
    {
        public int Owed;
        public volatile bool Acked;
    }

    /// <summary>
    /// SE-2235: reconciliation settled a handover whose source was held with clients kept on it. The target's stale
    /// bindings are detached again (it may answer now). If the partition went to the target after all, those clients
    /// are on a source that no longer has their area: their sessions end and they rejoin where it is.
    /// </summary>
    private void SettleCutOffClients(string transferId, ReconciliationAction action)
    {
        if (!_cutOffClients.TryRemove(transferId, out var cutOff))
            return;
        if (action == ReconciliationAction.Complete)
            foreach (ClientSession each in cutOff.Clients)
            {
                Console.WriteLine(
                    $"Client {each.ClientId} was kept on the source of handover {transferId}, which reconciliation completed "
                        + "to the target; ending its session so it rejoins there"
                );
                each.Client?.Disconnect();
            }
        SendStaleTargetDetaches(GetNodeLink(cutOff.Target));
    }

    private void SendStaleTargetDetaches(NodeLink link)
    {
        if (!_staleTargetClients.TryGetValue(link.Endpoint, out var stale) || stale.IsEmpty)
            return;
        lock (link.Sync)
        {
            if (!link.IsConnected)
                return;
            foreach ((ulong clientId, StaleDetach entry) in stale)
            {
                if (entry.Acked)
                    continue;
                Interlocked.Increment(ref entry.Owed);
                SendNodeLink(
                    link,
                    new(NodeLinkMessage.Detach, clientId, 0, [], DeliveryMethod.ReliableOrdered)
                );
                Console.WriteLine(
                    $"Detaching client {clientId} from handover target {link.Endpoint} it was cut off from (stale binding)"
                );
            }
        }
    }

    /// <summary>SE-2199: an attach of a client the target may still have a stale binding of: detach that one first.</summary>
    private void DetachStaleBeforeAttach(NodeLink link, ulong clientId)
    {
        if (
            !_staleTargetClients.TryGetValue(link.Endpoint, out var stale)
            || !stale.TryGetValue(clientId, out StaleDetach? entry)
            || entry.Acked
        )
            return;
        Interlocked.Increment(ref entry.Owed);
        SendNodeLink(
            link,
            new(NodeLinkMessage.Detach, clientId, 0, [], DeliveryMethod.ReliableOrdered)
        );
        Console.WriteLine(
            $"Detaching client {clientId} from handover target {link.Endpoint} before attaching it there again (stale binding)"
        );
    }

    /// <summary>
    /// SE-2199: a node's ack about a client it may hold a stale binding of. A DetachAck while detaches of that binding are
    /// owed is theirs: counted and swallowed, so it never reaches the session's current binding (real-client freeze case
    /// 2: the detach sent at the target's return, and the next handover attaching the client there seconds later). An
    /// AttachAck means the node handled every detach sent ahead of that attach: the entry is done. True when the ack was
    /// the stale binding's.
    /// </summary>
    private bool StaleTargetAck(NodeLink link, ulong clientId, NodeLinkMessage kind)
    {
        if (
            kind is not (NodeLinkMessage.DetachAck or NodeLinkMessage.AttachAck)
            || !_staleTargetClients.TryGetValue(link.Endpoint, out var stale)
            || !stale.TryGetValue(clientId, out StaleDetach? entry)
        )
            return false;
        if (kind == NodeLinkMessage.AttachAck)
        {
            stale.TryRemove(new(clientId, entry));
            return false;
        }
        entry.Acked = true;
        if (Interlocked.Decrement(ref entry.Owed) <= 0)
            stale.TryRemove(new(clientId, entry));
        return true;
    }

    private void NoteHeld(string transferId, ulong partition, bool announce = true)
    {
        // The cap counts from here, not from the first reconciliation pass (about 11 s later; SE-2199).
        _heldSources.TryAdd(transferId, DateTimeOffset.UtcNow);
        if (announce)
            AnnounceHeld(transferId, partition);
    }

    /// <summary>The paused line of a held source, unless reconciliation released it meanwhile.</summary>
    private void AnnounceHeld(
        string transferId,
        ulong partition,
        IEnumerable<ulong>? clients = null
    )
    {
        lock (_heldPartitions)
            if (
                _heldSources.ContainsKey(transferId)
                && _heldPartitions.TryAdd(transferId, partition)
            )
                RaiseHeld(partition, true, clients);
    }

    private void NoteReleased(string transferId)
    {
        lock (_heldPartitions)
            if (_heldPartitions.TryRemove(transferId, out ulong partition))
                RaiseHeld(partition, false);
    }

    private void RaiseHeld(ulong partition, bool held, IEnumerable<ulong>? clients = null)
    {
        if (clients != null)
            NoteHeldClients(partition, clients);
        try
        {
            HeldPartitionChanged?.Invoke(partition, held);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"Held partition notice for {partition} failed: {e.Message}");
        }
    }

    /// <summary>
    /// SE-2235: the longest a source stays frozen for a target that claimed its import but cannot be reached while it
    /// keeps its lease: the larger of this and the lease TTL. 0 by default; a region link sets it to its hold window.
    /// </summary>
    internal static TimeSpan HeldSourceFloor = TimeSpan.FromSeconds(
        double.TryParse(
            Environment.GetEnvironmentVariable("CLUSTER_HELD_SOURCE_SECONDS"),
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out double held
        )
        && held >= 0
            ? held
            : 0
    );

    /// <summary>SE-2235 self-test: replaces the cap.</summary>
    internal static TimeSpan? HeldSourceCapOverride;

    /// <summary>
    /// SE-2235: a target that presented its import grant may still import, so its source stays frozen until the target
    /// answers (FencedHandover's source-held). A target that keeps its Registry lease but never answers would hold the
    /// source forever, and the players in that area with it. Past the cap its epoch is declared dead: its grant
    /// validation and any commit then fail, and the next pass aborts the handover and thaws the source.
    /// </summary>
    private void CapHeldSource(GatewayRegistry registry, HandoverRecord handover)
    {
        if (
            handover.State == HandoverState.Committed
            || !handover.TargetClaimed
            || handover.TargetFenced
        )
            return;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset since = _heldSources.GetOrAdd(handover.Id, now);
        TimeSpan cap =
            HeldSourceCapOverride
            ?? (HeldSourceFloor > registry.LeaseTtl ? HeldSourceFloor : registry.LeaseTtl);
        TimeSpan held = now - since;
        // SE-2365: inside the link-loss window of the target's host the window decides. Its end declares the target
        // Dead and the next pass aborts and thaws; a return inside it lets the handover finish.
        bool window =
            held >= cap && registry.LinkLossHolds(handover.TargetNode, handover.TargetEpoch);
        if (held >= cap && !window)
        {
            if (
                registry.DeclareDead(
                    handover.TargetNode,
                    handover.TargetEpoch,
                    $"unreachable for {held.TotalSeconds:F0} s while partition {handover.Partition}'s source "
                        + $"{handover.SourceNode} is frozen for its claimed import (handover {handover.Id}, cap {cap.TotalSeconds:F0} s)"
                )
            )
            {
                _declaredDeadTargets[handover.Id] = 0;
                LogTransfer(handover.Id, handover.Partition, "target-declared-dead");
            }
            return;
        }
        if (
            !_heldSourcesLogged.TryGetValue(handover.Id, out DateTimeOffset logged)
            || now - logged >= TimeSpan.FromSeconds(10)
        )
        {
            _heldSourcesLogged[handover.Id] = now;
            Console.WriteLine(
                $"Partition {handover.Partition} stays frozen on {handover.SourceNode}: the target {handover.TargetNode} epoch "
                    + $"{handover.TargetEpoch} claimed handover {handover.Id} and cannot be reached; held {held.TotalSeconds:F0} s of "
                    + (
                        window
                            ? $"{cap.TotalSeconds:F0} s, waiting for the link-loss window of the target's host (SE-2365)"
                            : $"{cap.TotalSeconds:F0} s, then the target is declared dead and the source thaws"
                    )
            );
        }
    }

    /// <summary>SE-1583: the HandoverBlocked signature of a target that died while it held the partition's uncommitted import.</summary>
    internal const string TargetDiedSignature = "target-died";

    /// <summary>
    /// SE-1583: whether an unfinished handover is being given up because its target incarnation died. An import that
    /// kills its target kills the next one too (2026-11-15: one partition stopped seven nodes in five minutes), so each
    /// such death counts toward HandoverBlocked like a same-signature validation abort: the partition stays on its source
    /// and backs off instead of being offered to the next node. A committed handover is the target's own business.
    /// </summary>
    internal static bool TargetDiedMidHandover(
        HandoverRecord handover,
        ReconciliationAction action,
        bool targetNodeLive
    ) =>
        !targetNodeLive
        && handover.State != HandoverState.Committed
        && action is ReconciliationAction.Abort or ReconciliationAction.Recover;

    internal static ReconciliationAction DecideReconciliation(
        HandoverRecord handover,
        TransferProbe source,
        TransferProbe target,
        bool sourceOwnerLive,
        bool targetOwnerLive,
        bool sourceNodeLive,
        bool targetNodeLive,
        bool sourceGenerationCurrent = true
    )
    {
        if (!source.Reachable && sourceNodeLive || !target.Reachable && targetNodeLive)
            return ReconciliationAction.Wait;
        // T-0296 round 2: an uncommitted handover whose source generation is gone can be neither completed nor aborted
        // through the registry; Recover discards the target's copy and closes the record without touching the row.
        if (handover.State != HandoverState.Committed && !sourceGenerationCurrent)
            return ReconciliationAction.Recover;
        bool targetReady =
            target.Status is { Imported: true, StateVerified: true, Discarded: false }
            && (target.Status.Clientless || target.Status.Adopted);
        if (handover.State == HandoverState.Committed)
            // T-0296 round 2: a live target that answers "unknown transfer" while it owns the committed generation has swept
            // its finished record (CLUSTER_TRANSFER_RECORD_SECONDS) - or, inside the 20 s finalization lease, never had it;
            // Recover released that live row, and the target discarded the partition it was simulating. Completing is safe
            // either way: a target that does not report the generation loses the row when the finalization lease ends.
            return targetReady || targetOwnerLive && target is { Reachable: true, Status: null }
                ? ReconciliationAction.Complete
                : ReconciliationAction.Recover;
        bool sourceViable = sourceOwnerLive || source.Status is { Captured: true, Released: false };
        return sourceViable ? ReconciliationAction.Abort
            : targetReady ? ReconciliationAction.Complete
            : ReconciliationAction.Recover;
    }

    private async Task<TransferProbe> ProbeTransfer(string endpoint, string fence)
    {
        try
        {
            using HttpResponseMessage response = await _http.GetAsync(
                ClusterUrl(endpoint, "status") + fence
            );
            if (response.StatusCode == HttpStatusCode.NotFound)
                return new(true, null);
            response.EnsureSuccessStatusCode();
            return new(
                true,
                JsonSerializer.Deserialize<TransferStatus>(
                    await response.Content.ReadAsStringAsync()
                ) ?? throw new InvalidDataException("Empty transfer status from " + endpoint)
            );
        }
        catch (HttpRequestException)
        {
            return new(false, null);
        }
        catch (TaskCanceledException)
        {
            return new(false, null);
        }
    }

    /// <summary>T-0369: how many times in a row one node control request may fail in transport before it fails the handover.</summary>
    internal const int TransportAttempts = 20;

    /// <summary>T-0369: how long an aborted handover waits for the source to take its clients back (plus 1 s per extra client).</summary>
    internal static TimeSpan SourceReadoptBudget = TimeSpan.FromSeconds(5);

    /// <summary>
    /// T-0369: one node control request that survives a transport failure - a connection that failed or broke
    /// (HttpRequestException) or the HTTP client's own per-request timeout, which is not <paramref name="budget"/>.
    /// It is asked again every 100 ms, at most <see cref="TransportAttempts"/> times in a row, so a node that is
    /// really gone still fails the caller in about two seconds instead of holding a frozen partition for the whole
    /// budget. Only for requests the node answers the same way twice (a poll, a read, a fenced adopt).
    /// </summary>
    private static async Task<HttpResponseMessage> SendThroughTransportFailures(
        Func<CancellationToken, Task<HttpResponseMessage>> send,
        string operation,
        CancellationToken budget = default
    )
    {
        for (int failures = 1; ; failures++)
        {
            try
            {
                return await send(budget);
            }
            // Without a budget the per-request timeout (100 s) is not asked again: twenty of those is no retry.
            catch (Exception e)
                when (failures < TransportAttempts
                    && !budget.IsCancellationRequested
                    && (
                        e is HttpRequestException
                        || e is OperationCanceledException && budget.CanBeCanceled
                    )
                )
            {
                Console.WriteLine(
                    $"{operation} failed in transport ({e.Message}); asking again ({failures}/{TransportAttempts - 1})"
                );
            }
            await Task.Delay(100, budget);
        }
    }

    /// <summary>
    /// T-0369: makes the client of an aborted handover a player on the SOURCE again. The node routes are the
    /// target's, unfenced: adopt-ready (polled: the node answers an error until the re-attached connection has
    /// landed, then creates the player for the body that never left) and adopt (rebuilds the replication view the
    /// client still holds and wires its controlled entity). An unfenced adopt is NOT idempotent, so it is sent once.
    /// </summary>
    private async Task ReadoptOnSource(
        string source,
        ClientSession session,
        string state,
        CancellationToken budget
    )
    {
        string query = "?client=" + session.ClientId;
        try
        {
            while (true)
            {
                using HttpResponseMessage ready = await SendThroughTransportFailures(
                    token =>
                        _http.PostAsync(
                            ClusterUrl(source, "adopt-ready") + query,
                            new StringContent(state),
                            token
                        ),
                    $"adopt-ready of client {session.ClientId} on source {source}",
                    budget
                );
                if (ready.IsSuccessStatusCode)
                    break;
                await Task.Delay(100, budget);
            }
            using HttpResponseMessage adopt = await _http.PostAsync(
                ClusterUrl(source, "adopt") + query,
                new StringContent(state),
                budget
            );
            if (!adopt.IsSuccessStatusCode)
                throw new InvalidOperationException(
                    $"source adopt answered HTTP {(int)adopt.StatusCode}: "
                        + HandoverImportException.FirstLine(await adopt.Content.ReadAsStringAsync())
                );
            MarkAdopted(session);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            throw new TimeoutException("the source did not take the client back in time");
        }
    }

    /// <summary>
    /// SE-2199: the client is a player on the node of its current link, although the handover
    /// that took it there keeps its switch open until the commit or the rollback ends. The node's answer to the adopt is
    /// the proof, not the relay's attach state (0.3.48: that lagged on every client linked to one of the nodes). A
    /// held-partition line sent there still waits in the session's server backlog while the switch is open: it shows on
    /// a re-adopt on a held source, which ends the switch, but not during the tee wait for a silent source, which keeps
    /// it open until the commit (P2-FREEZE-TEE-WAIT).
    /// </summary>
    private static void MarkAdopted(ClientSession session)
    {
        lock (session.RelayLock)
            session.AdoptedLink = session.Link;
    }

    private async Task<bool> PostCleanup(string url)
    {
        using HttpResponseMessage response = await _http.PostAsync(url, null);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return false;
        response.EnsureSuccessStatusCode();
        return true;
    }

    /// <summary>
    /// SE-2192 §9: the import of a sector the source kept. The target fetches it from the source; if it cannot (no route
    /// between the two hosts, or a 404 after a source restart) it answers 502, and the gateway carries the sector itself.
    /// The deadline adds the fetch, sized like the import (4 s per MiB) plus four round trips.
    /// </summary>
    private async Task<HttpResponseMessage> PostImportFrom(
        string source,
        string target,
        string fence,
        KeptSector kept,
        Func<TransferGrant> grant,
        byte[]? prepare = null
    )
    {
        TimeSpan timeout = ImportTimeout(kept.BodyBytes + kept.Length) + 4 * LinkRoundTrip();
        using (
            var request = new HttpRequestMessage(
                HttpMethod.Post,
                ClusterUrl(target, "import")
                    + fence
                    + "&fetchFrom="
                    + Uri.EscapeDataString(source)
                    + "&sha256="
                    + kept.Sha256
                    + (
                        prepare == null
                            ? ""
                            : "&prepareEncoding=gzip&prepareBytes=" + prepare.Length
                    )
            )
        )
        {
            // The prepare ran on the target before its fetch, so the fallback below sends the sector without it.
            request.Content = new ByteArrayContent(prepare ?? []);
            request.Headers.Authorization = new("Bearer", grant().Token);
            using CancellationTokenSource deadline = new(timeout);
            HttpResponseMessage response;
            try
            {
                response = await _importHttp.SendAsync(request, deadline.Token);
            }
            catch (OperationCanceledException error) when (deadline.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"The target did not answer the direct import within {timeout.TotalSeconds:0.#} s (bodyBytes={kept.BodyBytes})",
                    error
                );
            }
            if (response.StatusCode != HttpStatusCode.BadGateway)
                return response;
            Console.WriteLine(
                $"direct capture fetch {source} -> {target} failed, the gateway carries the sector: "
                    + HandoverImportException.FirstLine(await response.Content.ReadAsStringAsync())
            );
            response.Dispose();
        }
        string query = fence.Substring(fence.IndexOf("transferId=", StringComparison.Ordinal));
        query = query.Substring(0, query.IndexOf('&') is int end and > 0 ? end : query.Length);
        byte[] sector = await _http.GetByteArrayAsync(
            ClusterUrl(source, "capture-result") + "?" + query
        );
        if (
            !string.Equals(
                Convert.ToHexString(SHA256.HashData(sector)),
                kept.Sha256,
                StringComparison.OrdinalIgnoreCase
            )
        )
            throw new InvalidDataException(
                "Kept capture changed on the source between capture and import"
            );
        return await PostImport(ClusterUrl(target, "import") + fence, sector, grant().Token);
    }

    /// <summary>
    /// SE-1759: POST /cluster/import with a deadline sized to the sector (<see cref="ImportTimeout"/>) instead of
    /// the node client's fixed <see cref="NodeCallTimeout"/>. The target answers only after staging, activating
    /// and verifying every entity, which grows with the partition's content: a 60,000-block grid took 10.6 s and
    /// was cancelled at 10 s, and the target then discarded the import, so the partition could never move.
    /// </summary>
    /// <summary>SE-2237: the capture answer as the node wrote it, gunzipped when it says it gzipped it.</summary>
    internal static byte[] CaptureBody(HttpResponseMessage response, byte[] body)
    {
        if (
            !response.Headers.TryGetValues("X-Capture-Encoding", out var encoding)
            || encoding.FirstOrDefault() != "gzip"
        )
            return body;
        using var gzip = new GZipStream(new MemoryStream(body), CompressionMode.Decompress);
        using var plain = new MemoryStream();
        gzip.CopyTo(plain);
        return plain.ToArray();
    }

    /// <summary>
    /// SE-2221: the network state that rides in the import, gzipped (the node reads prepareEncoding=gzip). It is text;
    /// raw it took the import body past the initial TCP window, a round trip more across a region link.
    /// </summary>
    private static byte[] PrepareBody(string state)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(Encoding.UTF8.GetBytes(state));
        return buffer.ToArray();
    }

    private static HttpRequestMessage ImportRequest(string url, byte[] sector, byte[]? prepare) =>
        new HttpRequestMessage(
            HttpMethod.Post,
            prepare == null ? url : url + "&prepareEncoding=gzip&prepareBytes=" + prepare.Length
        )
        {
            Content = new ByteArrayContent(prepare == null ? sector : [.. prepare, .. sector]),
        };

    private async Task<HttpResponseMessage> PostImport(
        string url,
        byte[] sector,
        string token,
        byte[]? prepare = null
    )
    {
        TimeSpan timeout = ImportTimeout(sector);
        using var request = ImportRequest(url, sector, prepare);
        request.Headers.Authorization = new("Bearer", token);
        using CancellationTokenSource deadline = new(timeout);
        try
        {
            return await _importHttp.SendAsync(request, deadline.Token);
        }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"The target did not answer the import within {timeout.TotalSeconds:0.#} s (bodyBytes={SectorBodyBytes(sector)})",
                error
            );
        }
    }

    /// <summary>The fixed deadline of every other node call (capture, prepare, commit, status).</summary>
    internal static readonly TimeSpan NodeCallTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// SE-1759: the uncompressed entity bytes the target deserializes, activates and compares, per second of
    /// import time allowed on top of <see cref="NodeCallTimeout"/>, so 4 s per MiB. The import's cost follows the
    /// body, not the compressed sector: a 60,000-block armor grid is a 2.0 MB body in a 0.3 MB sector. Its import
    /// took 9.9 s before the gate's walk was made linear and 3.5 s after; this allows it 17.9 s.
    /// </summary>
    internal const long ImportBodyBytesPerSecond = 256 * 1024;

    /// <summary>A corrupt header must not hold a handover for hours; the import of 256 MiB fits well inside it.</summary>
    internal static readonly TimeSpan ImportTimeoutCap = TimeSpan.FromMinutes(10);

    internal static TimeSpan ImportTimeout(byte[] sector) => ImportTimeout(SectorBodyBytes(sector));

    internal static TimeSpan ImportTimeout(long bodyBytes)
    {
        double seconds =
            NodeCallTimeout.TotalSeconds + (double)bodyBytes / ImportBodyBytesPerSecond;
        return TimeSpan.FromSeconds(Math.Min(seconds, ImportTimeoutCap.TotalSeconds));
    }

    /// <summary>
    /// The entity body length a partition save file (PartitionSaveFile, "MPS1") declares in its 100-byte header,
    /// at offset 84; the sector's own length for anything else (it is never less than that).
    /// </summary>
    internal static long SectorBodyBytes(byte[] sector)
    {
        if (sector.Length < 100 || !sector.AsSpan(0, 4).SequenceEqual("MPS1"u8))
            return sector.Length;
        long body = BinaryPrimitives.ReadInt64LittleEndian(sector.AsSpan(84, 8));
        return Math.Max(sector.Length, body);
    }

    private static string ImportSizing(byte[] sector) =>
        $" bodyBytes={SectorBodyBytes(sector)} importTimeoutS={ImportTimeout(sector).TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture)}";

    private static string ImportSizing(HandoverCapture capture) =>
        capture.Kept == null
            ? ImportSizing(capture.Sector)
            : $" bodyBytes={capture.Kept.BodyBytes} importTimeoutS={ImportTimeout(capture.Kept.BodyBytes).TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture)} fetch=direct";

    internal enum ReconciliationAction
    {
        Wait,
        Abort,
        Complete,
        Recover,
    }

    internal sealed record TransferProbe(bool Reachable, TransferStatus? Status);

    internal sealed record TransferStatus(
        [property: JsonPropertyName("captured")] bool Captured,
        [property: JsonPropertyName("imported")] bool Imported,
        [property: JsonPropertyName("stateVerified")] bool StateVerified,
        [property: JsonPropertyName("adopted")] bool Adopted,
        [property: JsonPropertyName("clientless")] bool Clientless,
        [property: JsonPropertyName("committedGeneration")] long CommittedGeneration,
        [property: JsonPropertyName("released")] bool Released,
        [property: JsonPropertyName("thawed")] bool Thawed,
        [property: JsonPropertyName("discarded")] bool Discarded
    );

    /// <summary>
    /// HandoverImprovements.md §4 tee.async: with the async tee the source returns its capture before the
    /// durable copy is catalogued, so durability is checked here, before activation, instead of inside
    /// the capture frame. A source running the synchronous tee (or an older build) answers known=false
    /// and the wait is one round trip.
    /// </summary>
    /// <summary>
    /// SE-2192: <see cref="AwaitDurableTee"/> started right after the capture, its deadline extended by the import's, and
    /// observed even when the handover fails before it is awaited.
    /// </summary>
    private Task EarlyDurableTee(
        string source,
        string transferId,
        ulong partition,
        HandoverCapture handover
    )
    {
        Task tee = AwaitDurableTee(
            source,
            transferId,
            partition,
            handover.Kept == null ? handover.Sector : null,
            (
                handover.Kept is { } kept
                    ? ImportTimeout(kept.BodyBytes + kept.Length)
                    : ImportTimeout(handover.Sector)
            )
                + 4 * LinkRoundTrip(),
            handover.ClientStates.Keys
        );
        tee.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        return tee;
    }

    internal const int TeeWaitMs = 5000;

    private async Task AwaitDurableTee(
        string source,
        string transferId,
        ulong partition,
        byte[]? sector,
        TimeSpan extraDeadline = default,
        IEnumerable<ulong>? clients = null
    )
    {
        // SE-2221: waitMs = the source answers when its tee completes (or after that long), not at once; one answer
        // instead of a poll every 100 ms plus a round trip. A node without it answers at once, as before.
        string url =
            ClusterUrl(source, "tee-status") + "?transferId=" + transferId + "&waitMs=" + TeeWaitMs;
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30) + extraDeadline;
        int transportFailures = 0;
        bool heldForSource = false;
        DateTime heldSince = default;
        try
        {
            while (true)
            {
                HttpResponseMessage response;
                try
                {
                    response = await _http.GetAsync(url);
                }
                catch (HttpRequestException error)
                    when (TeeCatalogued(partition, sector) is SaveId tee)
                {
                    // T-0161: the source died after its tee was catalogued. The registry's copy is the
                    // durability the tee-status answer would have confirmed, so the target may commit
                    // without the source instead of discarding the move and waiting for lease recovery.
                    LogTransfer(
                        transferId,
                        partition,
                        "tee-durable-from-registry",
                        $" save={tee.Generation}/{tee.Sequence} sourceError={error.Message}"
                    );
                    return;
                }
                catch (Exception error)
                    when (error is HttpRequestException or TaskCanceledException
                        && (
                            (++transportFailures < TransportAttempts && DateTime.UtcNow < deadline)
                            || SourceStillLive(transferId)
                        )
                    )
                {
                    // T-0369: a read, asked again. Here every client is already adopted on the target, so letting one
                    // failed GET through aborted the handover at its most expensive point.
                    // SE-2199 (real-client freeze case 3 on package s): a source that does not answer at all (frozen; the
                    // call times out) is asked again for as long as the Registry holds it live. Rolling back sent the
                    // adopted clients to that silent source and ended their sessions; waiting keeps them on the target,
                    // frozen, until the source answers (commit) or is declared dead (rollback as before).
                    if (transportFailures < TransportAttempts && DateTime.UtcNow < deadline)
                        Console.WriteLine(
                            $"tee-status of partition {partition} on {source} failed in transport ({error.Message}); "
                                + $"asking again ({transportFailures}/{TransportAttempts - 1})"
                        );
                    else if (!heldForSource)
                    {
                        heldForSource = true;
                        heldSince = DateTime.UtcNow;
                        LogTransfer(
                            transferId,
                            partition,
                            "tee-waits-for-source",
                            $" source={source} error={error.GetType().Name}"
                        );
                        // The join review: the players frozen on the target in this wait hear the paused line.
                        // They are named: a session's registry route can name another partition (0.3.50 case 6/eu).
                        RaiseHeld(partition, true, clients);
                    }
                    else if (DateTime.UtcNow - heldSince >= SilentSourceCap())
                    {
                        // The join review: a source whose heartbeats go on while its control endpoint hangs (the
                        // hung-node shape) stays live, so the wait is capped like a held source. Its epoch is declared dead
                        // (DeclareSilentSourceDead) and the handover rolls back: no commit happens without the source's
                        // tee, the target's import is discarded, and the partition is recovered from its last catalogued
                        // save on the dead-node path, as for any node that dies before its tee.
                        TimeSpan cap = SilentSourceCap();
                        string reason =
                            $"its control endpoint did not answer tee-status for {cap.TotalSeconds:F0} s while handover "
                            + $"{transferId} of partition {partition} waited with its clients adopted on the target";
                        bool declared = DeclareSilentSourceDead(transferId, reason);
                        LogTransfer(
                            transferId,
                            partition,
                            "tee-source-capped",
                            $" source={source} capS={cap.TotalSeconds:F0} declaredDead={declared}"
                        );
                        throw new TimeoutException(
                            $"Source {source} did not answer the handover tee of partition {partition} within the cap ({cap.TotalSeconds:F0} s)"
                        );
                    }
                    await Task.Delay(100);
                    continue;
                }
                using var _ = response;
                if (response.StatusCode == HttpStatusCode.NotFound)
                    return; // pre-§4 node without the route
                response.EnsureSuccessStatusCode();
                using JsonDocument status = JsonDocument.Parse(
                    await response.Content.ReadAsStringAsync()
                );
                JsonElement root = status.RootElement;
                if (!root.GetProperty("known").GetBoolean())
                    return;
                if (root.GetProperty("completed").GetBoolean())
                {
                    if (root.GetProperty("succeeded").GetBoolean())
                    {
                        LogTransfer(transferId, partition, "tee-durable");
                        return;
                    }
                    throw new InvalidOperationException(
                        "Handover tee was not durably catalogued: "
                            + (
                                root.TryGetProperty("error", out JsonElement error)
                                    ? error.ToString()
                                    : "save failed"
                            )
                    );
                }
                if (DateTime.UtcNow >= deadline)
                    throw new TimeoutException(
                        "Handover tee of partition " + partition + " not durable within 30s"
                    );
                await Task.Delay(100);
            }
        }
        finally
        {
            if (heldForSource)
                RaiseHeld(partition, false);
        }
    }

    /// <summary>
    /// SE-2199: the longest the Gateway waits for a silent source's tee with the clients adopted on the target: SE-2235's
    /// held-source cap, the larger of the lease TTL and HeldSourceFloor (which a region link raises to its hold window).
    /// </summary>
    private TimeSpan SilentSourceCap()
    {
        TimeSpan ttl = _registry?.LeaseTtl ?? TimeSpan.FromSeconds(10);
        return HeldSourceCapOverride ?? (HeldSourceFloor > ttl ? HeldSourceFloor : ttl);
    }

    /// <summary>SE-2199: ends the silent source's epoch at the Registry, so the dead-node path recovers its partitions.</summary>
    private bool DeclareSilentSourceDead(string transferId, string reason)
    {
        Console.WriteLine($"Handover {transferId}: source {reason}");
        return _registry?.Get(transferId) is { } record
            && _registry.DeclareDead(record.SourceNode, record.SourceEpoch, reason);
    }

    /// <summary>SE-2199: the handover's source is still registered and its lease live (or held), so it may answer yet.</summary>
    private bool SourceStillLive(string transferId) =>
        _registry?.Get(transferId) is { } record
        && _registry.HasLiveNode(record.SourceNode, record.SourceEpoch);

    /// <summary>
    /// The handover tee of this capture, if the registry has catalogued it: the captured sector is the
    /// tee file itself (an MPS1 save whose header names partition, generation and sequence), so its
    /// save id is known without asking the source. Null for any other sector shape.
    /// </summary>
    private SaveId? TeeCatalogued(ulong partition, byte[]? sector)
    {
        if (
            _registry == null
            || sector == null
            || sector.Length < 24
            || sector[0] != (byte)'M'
            || sector[1] != (byte)'P'
            || sector[2] != (byte)'S'
            || sector[3] != (byte)'1'
        )
            return null;
        ulong id = BitConverter.ToUInt64(sector, 8);
        uint generation = BitConverter.ToUInt32(sector, 16);
        uint sequence = BitConverter.ToUInt32(sector, 20);
        if (id != partition)
            return null;
        SaveId tee = new(partition, generation, sequence);
        return _registry
            .Saves()
            .Any(save =>
                save.SaveId == tee && save.Kind == SaveKind.HandoverTee && !save.PendingDelete
            )
            ? tee
            : null;
    }

    private async Task PostCommittedWithRetry(string url, string operation, string? dropped = null)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
        Exception? last = null;
        while (!timeout.IsCancellationRequested)
        {
            try
            {
                using HttpResponseMessage response = await _http.PostAsync(
                    url,
                    dropped == null ? null : new StringContent(dropped),
                    timeout.Token
                );
                if (response.IsSuccessStatusCode)
                    return;
                if (
                    (int)response.StatusCode < 500
                    && response.StatusCode
                        is not HttpStatusCode.RequestTimeout
                            and not HttpStatusCode.TooManyRequests
                )
                    throw new InvalidOperationException(
                        $"{operation} returned non-retryable HTTP {(int)response.StatusCode}"
                    );
                last = new HttpRequestException(
                    $"{operation} returned HTTP {(int)response.StatusCode}"
                );
            }
            catch (OperationCanceledException e) when (!timeout.IsCancellationRequested)
            {
                last = e;
            }
            catch (OperationCanceledException e)
            {
                last = e;
                break;
            }
            catch (HttpRequestException e)
            {
                last = e;
            }
            try
            {
                await Task.Delay(250, timeout.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        throw new TimeoutException($"Timed out retrying {operation}", last);
    }

    private static bool HasHealthyRoute(ClientSession session, IPEndPoint endpoint)
    {
        lock (session.RelayLock)
            return endpoint.Equals(session.BackendEndpoint) && RouteHealthy(session);
    }

    private static bool RouteHealthy(ClientSession session) =>
        ReferenceEquals(session.AttachedLink, session.Link)
        && session.Link is { } link
        && LinkUp(session, link);

    /// <summary>
    /// Relays the client's original CLIENT_CONNECTED packet to the backend it is now linked to.
    ///
    /// This used to end in an unconditional `await Task.Delay(100)`, awaiting no acknowledgement of
    /// any kind. Sequentially, per client, inside the frozen window: at a p95 crew of 8 that was
    /// ~800 ms of a ~3900 ms player-visible freeze spent asleep, and it was the largest single
    /// measured cost on the handover path.
    ///
    /// It was also redundant. Two separate things could have needed waiting for, and BOTH are
    /// already covered before this method is reached:
    ///
    ///   1. LINK ATTACHMENT. Every one of this method's five callers invokes SwitchBackend first,
    ///      and SwitchBackend already performs the Attach/AttachAck handshake SYNCHRONOUSLY - it
    ///      loops on Attach(), waits on session.AttachCompleted against a 10 s deadline, and only
    ///      returns once AttachedLink is the target. So the node has already acknowledged the link
    ///      by the time we get here, and RouteHealthy is satisfied. That is what the rollback
    ///      callers (respawn-rollback, handover-rollback) depend on, and it is unaffected.
    ///   2. APPLICATION READINESS - the node's game server actually processing the relayed packet.
    ///      The handover paths gate on the per-client `adopt-ready` poll, which asks the target
    ///      directly and retries against a real budget. The respawn path gates on its own deadline
    ///      and RespawnExecutionResult poll. Both are authoritative where a fixed sleep is a guess.
    ///
    /// So the delay was not the gate for either concern; the gates already existed on both sides of
    /// it. Deleted rather than shortened - a smaller sleep would be a smaller guess, not a fix.
    /// Requires the arming reorder (afc8d72): with readiness armed before the relay, a fast reply
    /// can no longer land in the window this delay used to cover.
    /// </summary>
    private void AttachBackend(ClientSession session)
    {
        if (session.ClientConnectedPacket == null || session.Link == null)
            throw new InvalidOperationException(
                "Cannot attach backend without the original CLIENT_CONNECTED packet"
            );
        lock (session.RelayLock)
            session.ConnectReplayedOn = session.Link;
        if (_relay != null)
        {
            // gateway-rs captured the same packet and replays it to the session's current link.
            RelayServerOf(session)!
                .Send(
                    RelayIpcType.ReplayConnect,
                    0,
                    new { clientId = session.ClientId, session = session.RelaySession }
                );
            return;
        }
        SendToNode(session.Link, session.ClientConnectedPacket);
    }

    private void LogHandoverAbort(string transferId, ulong partition, bool captureDeferred) =>
        LogTransfer(
            transferId,
            partition,
            "aborted",
            captureDeferred ? " reason=registry-apply-pending" : "",
            publishReport: !captureDeferred
        );

    private void LogTransfer(
        string transferId,
        ulong partition,
        string state,
        string extra = "",
        bool publishReport = true
    )
    {
        long? atMs = _handoverTelemetry.Stamp(transferId, state);
        if (
            publishReport
            && (
                state.Contains("failed", StringComparison.OrdinalIgnoreCase)
                || state.Contains("abort", StringComparison.OrdinalIgnoreCase)
                || state.Contains("timeout", StringComparison.OrdinalIgnoreCase)
                || state.Contains("recover", StringComparison.OrdinalIgnoreCase)
            )
        )
            DiagnosticReports.Write(
                "handover_event",
                state + extra,
                transferId: transferId,
                partition: partition,
                phase: state
            );
        Console.WriteLine(
            $"handover transferId={transferId} partition={partition} state={state}"
                + (atMs is { } ms ? $" atMs={ms}" : "")
                + extra
        );
    }

    // ------------------------------------------------------------------ HandoverDelta.md: presync
    //
    // Before the freeze, the target pulls the partition from the source and stages dormant copies;
    // the capture then carries only a patch. Off by default (presync.enabled in the handover-config
    // document); a failure here is logged and the handover proceeds as a full one - presync is an
    // optimisation, never a gate. A partition whose delta import aborted on the gate is kept full
    // for PresyncQuarantine so a patch that cannot reproduce the state does not loop.
    private readonly ConcurrentDictionary<ulong, DateTime> _presyncQuarantine = new();
    private static readonly TimeSpan PresyncQuarantine = TimeSpan.FromMinutes(10);

    private bool PresyncEnabled()
    {
        try
        {
            return _registry != null
                && _registry
                    .HandoverConfig()
                    .Values.TryGetValue("presync.enabled", out string? value)
                && string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task<string?> TryPresync(string source, string target, ulong partition)
    {
        if (!PresyncEnabled())
            return null;
        if (_presyncQuarantine.TryGetValue(partition, out DateTime until))
        {
            if (DateTime.UtcNow < until)
                return null;
            _presyncQuarantine.TryRemove(partition, out _);
        }
        Stopwatch watch = Stopwatch.StartNew();
        try
        {
            using HttpResponseMessage response = await _http.PostAsync(
                ClusterUrl(target, "presync")
                    + $"?partition={partition}&source={Uri.EscapeDataString(source)}",
                null
            );
            string body = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
            {
                Console.WriteLine(
                    $"presync partition={partition} target={target} failed HTTP {(int)response.StatusCode}: {HandoverImportException.FirstLine(body)} ({watch.ElapsedMilliseconds} ms); full handover"
                );
                return null;
            }
            using JsonDocument document = JsonDocument.Parse(body);
            string id = document.RootElement.GetProperty("presyncId").GetString()!;
            Console.WriteLine(
                $"presync partition={partition} {source}->{target} presync={id} entities={document.RootElement.GetProperty("entities").GetInt32()}"
                    + $" staged={document.RootElement.GetProperty("staged").GetInt32()} ms={watch.ElapsedMilliseconds}"
            );
            return id;
        }
        catch (Exception e)
        {
            Console.WriteLine(
                $"presync partition={partition} target={target} failed: {e.Message} ({watch.ElapsedMilliseconds} ms); full handover"
            );
            return null;
        }
    }

    private static void ReportHandoverFailure(
        string transferId,
        ulong partition,
        Exception failure
    ) =>
        DiagnosticReports.Write(
            "handover_failure",
            "Partition handover failed",
            failure,
            transferId,
            partition,
            "handover"
        );

    /// <summary>Report a handled import refusal when the partition first enters HandoverBlocked.</summary>
    private static void RecordImportValidationAbort(
        GatewayRegistry registry,
        string transferId,
        HandoverImportException? rejection
    )
    {
        if (
            rejection?.Signature is { } signature
            && registry.RecordValidationAbort(
                rejection.Partition,
                signature,
                rejection.Reason,
                rejection.Entities
            )
        )
            DiagnosticReports.Write(
                "handover_import_blocked",
                rejection.Message,
                transferId: transferId,
                partition: rejection.Partition,
                phase: "import"
            );
    }

    /// <summary>
    /// POST /import with the captured sector; on HTTP 424 (the target lost its presync stage) the
    /// capture is re-fetched in full from the source and imported again. Returns the sector that was
    /// imported (the full one after a fallback, so telemetry and retries see what the target did).
    /// </summary>
    private async Task<HandoverCapture> ImportWithFallback(
        string source,
        string target,
        ulong partition,
        string fence,
        string? clients,
        HandoverCapture handover,
        string transferId,
        bool delta,
        Func<TransferGrant> grant,
        byte[]? prepare = null
    )
    {
        {
            // The crew is the first line of the compressed prepare. A retry finds the target prepared.
            string first =
                prepare == null
                    ? fence
                    : fence + (clients == null ? "&clientless=true" : "&clients=body");
            HttpResponseMessage import =
                handover.Kept == null
                    ? await PostImport(
                        ClusterUrl(target, "import") + first,
                        handover.Sector,
                        grant().Token,
                        prepare
                    )
                    : await PostImportFrom(source, target, first, handover.Kept, grant, prepare);
            if (import.IsSuccessStatusCode)
                return handover;
            string body = await import.Content.ReadAsStringAsync();
            if ((int)import.StatusCode == 424)
                LogTransfer(
                    transferId,
                    partition,
                    "presync-missing",
                    $" {HandoverImportException.FirstLine(body)}"
                );
            else if (delta)
            {
                // A delta import that fails for any other reason (an applier left the dormant entity
                // in a state the activate frame rejects - w22 20:42, MyInventoryAggregate) must not
                // be retried as a delta: the gateway's automatic retry would re-freeze the source
                // every 2 s for as long as the partition stays movable. Quarantine presync for this
                // partition and finish THIS transfer with a full import.
                _presyncQuarantine[partition] = DateTime.UtcNow + PresyncQuarantine;
                LogTransfer(
                    transferId,
                    partition,
                    "delta-failed",
                    $" HTTP {(int)import.StatusCode} {HandoverImportException.FirstLine(body)}; presync quarantined {PresyncQuarantine.TotalMinutes:0} min"
                );
            }
            else
            {
                HandoverImportException failure = new(partition, (int)import.StatusCode, body);
                if (failure.Signature != null)
                    _presyncQuarantine[partition] = DateTime.UtcNow + PresyncQuarantine;
                throw failure;
            }
        }
        string fullUrl = ClusterUrl(source, "capture") + fence + "&full=true";
        using HttpResponseMessage recapture =
            clients == null
                ? await _http.GetAsync(fullUrl + "&clientless=true")
                : await _http.PostAsync(fullUrl, new StringContent(clients));
        recapture.EnsureSuccessStatusCode();
        byte[] capture = await recapture.Content.ReadAsByteArrayAsync();
        HandoverCapture full = HandoverCapture.Parse(capture);
        LogTransfer(
            transferId,
            partition,
            "recaptured-full",
            $" sectorBytes={full.Sector.Length}" + ImportSizing(full.Sector)
        );
        {
            HttpResponseMessage import = await PostImport(
                ClusterUrl(target, "import") + fence,
                full.Sector,
                grant().Token
            );
            if (!import.IsSuccessStatusCode)
                throw new HandoverImportException(
                    partition,
                    (int)import.StatusCode,
                    await import.Content.ReadAsStringAsync()
                );
        }
        return full;
    }

    private static string ClusterUrl(string endpoint, string action) =>
        $"http://{endpoint.TrimEnd('/')}/cluster/{action}";

    private void Resume()
    {
        lock (_pauseLock)
        {
            _paused = false;
            foreach (ClientSession session in _clients.Values)
            {
                if (PlayerAdmissionRequired(session) && session.PlayerReady == null)
                    continue;
                NodeLink link = session.Link ?? GetNodeLink(session.BackendEndpoint);
                Attach(session, link);
                FlushClientBacklog(session);
            }
        }
    }

    private static bool IsControlVerb(HttpListenerContext context) =>
        context.Request.HttpMethod == "GET" || context.Request.HttpMethod == "POST";

    private static bool IsAdminRoute(string path) =>
        !path.StartsWith("/registry/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/registry/status", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/registry/node-plan", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/registry/scale", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/registry/executors", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/registry/shutdown", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/registry/checkpoint", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/registry/leases/expire", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/registry/snapshots", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/registry/retention", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/registry/handover-blocked/clear", StringComparison.OrdinalIgnoreCase)
        // T-0340 step 7: the host agents' file move re-keys the catalogue; the admin token only, never a node's join token.
        || path.StartsWith("/registry/host-store", StringComparison.OrdinalIgnoreCase);

    /// <summary>T-0237 save stamps, "entity:version,...". Absent = a node build without stamps (null); present but
    /// empty = a stamped save with no characters in it.</summary>
    internal static Dictionary<long, long>? ParseHomeStamps(string? value)
    {
        if (value == null)
            return null;
        var stamps = new Dictionary<long, long>();
        foreach (string pair in value.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = pair.Split(':');
            if (
                parts.Length != 2
                || !long.TryParse(parts[0], out long entity)
                || !long.TryParse(parts[1], out long version)
                || version <= 0
            )
                throw new ArgumentException($"Malformed home stamp '{pair}'");
            stamps[entity] = version;
        }
        return stamps;
    }

    /// <summary>
    /// SE-2850/SE-2851 unit ownership: GET /registry/units (the rows), POST /registry/units/create?unit=&amp;node=,
    /// POST /registry/units/grant?unit=&amp;target=, POST /registry/units/withdraw?unit=, and the auto-saves:
    /// POST /registry/units/save?unit=&amp;node=&amp;epoch=&amp;stamp=&amp;wall=&amp;grids= with the body, GET
    /// /registry/units/save?unit= (the body, its stamp in X-Unit-Stamp). SE-2880 offline units: POST
    /// /registry/units/unload?unit= and /load?unit=&amp;node=; a parked unit's save carries its offline profiles after the
    /// body (profiles= their length, X-Unit-Profiles on the GET) and its sphere (x, y, z, r). Create, grant, withdraw,
    /// unload and load are placement's and the tests'. SE-2911 respawns: POST /registry/units/summon?unit=&amp;node=
    /// (a respawn at the unit's medical room), POST /registry/units/respawns?node= (the owner's points of its units) and
    /// GET /registry/units/respawns (every unit's points, for the World Authority). SE-2939: POST
    /// /registry/units/regroup?node=&amp;epoch= (a node's new, merged, split and ended units, with their saves); a save of
    /// an ended unit is answered 410.
    /// </summary>
    private void HandleUnits(HttpListenerContext context, string path)
    {
        GatewayRegistry registry = _registry!;
        long Unit() => long.Parse(Required(context, "unit"), CultureInfo.InvariantCulture);
        string method = context.Request.HttpMethod;
        string tail = path.Substring("/registry/units".Length).Trim('/').ToLowerInvariant();
        switch (tail, method)
        {
            case ("", "GET"):
                WriteJson(context, 200, registry.Units());
                return;
            case ("create", "POST"):
                WriteJson(context, 200, registry.CreateUnit(Unit(), Required(context, "node")));
                return;
            case ("grant", "POST"):
                WriteJson(
                    context,
                    200,
                    new { grant = registry.GrantUnit(Unit(), Required(context, "target")) }
                );
                return;
            case ("withdraw", "POST"):
                WriteJson(context, 200, new { withdrawn = registry.WithdrawUnit(Unit()) });
                return;
            case ("riders", "POST"):
                // SE-2939: the owner's far riders of a unit (review finding 8).
                try
                {
                    registry.SetUnitRiders(
                        Unit(),
                        Required(context, "node"),
                        long.Parse(Required(context, "epoch"), CultureInfo.InvariantCulture),
                        ReadJson<double[][]>(context) ?? []
                    );
                }
                catch (RegistryConflictException refused)
                {
                    WriteJson(context, 409, new { error = refused.Message });
                    return;
                }
                WriteJson(context, 200, new { ok = true });
                return;
            case ("riders", "GET"):
                WriteJson(context, 200, registry.UnitRiders());
                return;
            case ("lineage", "GET"):
                // SE-2939: what the regroups did, for an import of host copies (review finding 5).
                WriteJson(
                    context,
                    200,
                    registry.UnitLineageSince(
                        long.TryParse(
                            context.Request.QueryString["since"],
                            NumberStyles.Integer,
                            CultureInfo.InvariantCulture,
                            out long since
                        )
                            ? since
                            : 0
                    )
                );
                return;
            case ("pins", "GET"):
                WriteJson(context, 200, UnitPins);
                return;
            case ("pin", "POST"):
            {
                // SE-2913: unit= or the unit nearest to x=,y=,z= (a GPS of the target); node= empty unpins.
                long unit = context.Request.QueryString["unit"] is { Length: > 0 }
                    ? Unit()
                    : NearestUnit(
                        registry,
                        double.Parse(Required(context, "x"), CultureInfo.InvariantCulture),
                        double.Parse(Required(context, "y"), CultureInfo.InvariantCulture),
                        double.Parse(Required(context, "z"), CultureInfo.InvariantCulture)
                    );
                string? node = context.Request.QueryString["node"];
                PinUnit(unit, node);
                WriteJson(
                    context,
                    200,
                    new { unit, node = string.IsNullOrEmpty(node) ? null : node }
                );
                return;
            }
            case ("unload", "POST"):
                WriteJson(context, 200, new { unload = registry.UnloadUnit(Unit()) });
                return;
            case ("summon", "POST"):
            {
                // SE-2911: a respawn at a medical room of the unit; placement brings it to node=.
                string node = Required(context, "node");
                WriteJson(
                    context,
                    200,
                    new
                    {
                        unit = Unit(),
                        node,
                        until = SummonUnit(Unit(), node),
                    }
                );
                return;
            }
            case ("respawns", "GET"):
                WriteJson(context, 200, registry.UnitRespawns());
                return;
            case ("respawns", "POST"):
            {
                // SE-2911: the owner's points of each unit it simulates, [{"unit":..,"points":"[...]"}].
                string node = Required(context, "node");
                GatewayRegistry.UnitRespawnReport[] reports =
                    ReadJson<GatewayRegistry.UnitRespawnReport[]>(context) ?? [];
                int kept = reports.Count(report =>
                    registry.ReportUnitRespawns(node, report.Unit, report.Points)
                );
                WriteJson(context, 200, new { kept });
                return;
            }
            case ("load", "POST"):
                WriteJson(context, 200, registry.LoadUnit(Unit(), Required(context, "node")));
                return;
            case ("save", "POST"):
            {
                using var memory = new System.IO.MemoryStream();
                context.Request.InputStream.CopyTo(memory);
                byte[] all = memory.ToArray();
                // SE-2943: a parked unit's grid boxes come last, JSON, their length in boxes=.
                double[][]? gridBoxes = null;
                if (
                    int.TryParse(
                        context.Request.QueryString["boxes"],
                        CultureInfo.InvariantCulture,
                        out int boxBytes
                    )
                    && boxBytes > 0
                    && boxBytes <= all.Length
                )
                {
                    gridBoxes = UnitRestPlacement.ParseGridBoxes(all[^boxBytes..]);
                    all = all[..^boxBytes];
                }
                // SE-2880: a parked unit's offline profiles follow the body, their length in profiles=.
                int profileBytes = int.TryParse(
                    context.Request.QueryString["profiles"],
                    CultureInfo.InvariantCulture,
                    out int p
                )
                    ? p
                    : 0;
                if (profileBytes < 0 || profileBytes > all.Length)
                    throw new ArgumentException("profiles= is longer than the body");
                double[]? sphere = context.Request.QueryString["r"] is { } r
                    ? new[] { "x", "y", "z" }
                        .Select(k =>
                            double.Parse(Required(context, k), CultureInfo.InvariantCulture)
                        )
                        .Append(double.Parse(r, CultureInfo.InvariantCulture))
                        .ToArray()
                    : null;
                bool kept;
                try
                {
                    kept = registry.SaveUnit(
                        Unit(),
                        Required(context, "node"),
                        long.Parse(Required(context, "epoch"), CultureInfo.InvariantCulture),
                        long.Parse(Required(context, "stamp"), CultureInfo.InvariantCulture),
                        long.Parse(Required(context, "wall"), CultureInfo.InvariantCulture),
                        int.Parse(Required(context, "grids"), CultureInfo.InvariantCulture),
                        all[..(all.Length - profileBytes)],
                        profileBytes > 0 ? all[(all.Length - profileBytes)..] : null,
                        sphere,
                        // SE-2893: a periodic save says durable=0 and is committed with the next flush.
                        context.Request.QueryString["durable"] != "0",
                        // SE-2943: a parked unit's box and rest flags.
                        context.Request.QueryString["box"]
                            is { } box
                            ? new UnitRestFacts(
                                [
                                    .. box.Split(',')
                                        .Select(v => double.Parse(v, CultureInfo.InvariantCulture)),
                                ],
                                context.Request.QueryString["rest"] == "1",
                                context.Request.QueryString["static"] == "1",
                                gridBoxes
                            )
                            : null
                    );
                }
                catch (UnitEndedException ended)
                {
                    // SE-2939: the unit was merged into another or lost its last grid: nothing to keep.
                    WriteText(context, 410, ended.Message);
                    return;
                }
                WriteJson(context, 200, new { kept });
                return;
            }
            case ("regroup", "POST"):
                // SE-2939: a node's new, changed and ended units in one request (UnitLifecycle's Regroup).
                UnitRegroupResult regrouped;
                try
                {
                    regrouped = registry.RegroupUnits(
                        Required(context, "node"),
                        long.Parse(Required(context, "epoch"), CultureInfo.InvariantCulture),
                        ReadJson<UnitRegroup>(context)
                    );
                }
                catch (RegistryConflictException refused)
                {
                    WriteJson(context, 409, new { error = refused.Message });
                    return;
                }
                WriteJson(context, 200, regrouped);
                return;
            case ("save", "GET"):
            {
                UnitSave? save = registry.UnitSaveOf(Unit());
                if (save == null)
                {
                    WriteText(context, 404, "no auto-save of unit " + Unit());
                    return;
                }
                byte[] body = Convert.FromBase64String(save.Body);
                if (save.Profiles != null)
                {
                    byte[] profiles = Convert.FromBase64String(save.Profiles);
                    context.Response.AddHeader(
                        "X-Unit-Profiles",
                        profiles.Length.ToString(CultureInfo.InvariantCulture)
                    );
                    body = [.. body, .. profiles];
                }
                context.Response.StatusCode = 200;
                context.Response.ContentType = "application/octet-stream";
                context.Response.AddHeader(
                    "X-Unit-Stamp",
                    save.Stamp.ToString(CultureInfo.InvariantCulture)
                );
                context.Response.AddHeader(
                    "X-Unit-Wall",
                    save.WallTicks.ToString(CultureInfo.InvariantCulture)
                );
                context.Response.AddHeader(
                    "X-Unit-Epoch",
                    save.Epoch.ToString(CultureInfo.InvariantCulture)
                );
                context.Response.AddHeader(
                    "X-Unit-Grids",
                    save.Grids.ToString(CultureInfo.InvariantCulture)
                );
                context.Response.AddHeader("X-Unit-Node", save.Node);
                context.Response.ContentLength64 = body.Length;
                context.Response.OutputStream.Write(body, 0, body.Length);
                context.Response.Close();
                return;
            }
        }
        WriteText(context, 404, "no unit route " + method + " " + path);
    }

    private static string Required(HttpListenerContext context, string key) =>
        context.Request.QueryString[key]
        ?? throw new ArgumentException("Missing query parameter '" + key + "'");

    private static T ReadJson<T>(HttpListenerContext context) =>
        JsonSerializer.Deserialize<T>(
            context.Request.InputStream,
            new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                Converters = { new JsonStringEnumConverter() },
            }
        ) ?? throw new ArgumentException("Request body is required");

    private static void WriteText(HttpListenerContext context, int status, string text)
    {
        byte[] body = System.Text.Encoding.UTF8.GetBytes(SecretRedactor.Redact(text));
        context.Response.StatusCode = status;
        context.Response.ContentType = "text/plain";
        context.Response.ContentLength64 = body.Length;
        context.Response.OutputStream.Write(body, 0, body.Length);
        context.Response.Close();
    }

    /// <summary>
    /// Streams the JSON straight to the response, redacting each string as it is written. It used to build the
    /// whole body as one byte[], then redact it via a UTF-16 string and back: ~6 large-object copies of every
    /// response, and the registry answers several 40-125 MB documents (/registry/partitions, /diag?depth=cluster,
    /// /registry/lineage) that the rotator polls every 2.5 s during a drain - the Registry's 4-4.6 GB peaks at
    /// every rotation (w32 2026-09-25: 20-100 MB/s allocated, LOH 0.9-1.2 GB between collections). Secrets are
    /// whole configured values inside a string or a key, so per-string redaction redacts the same text.
    /// </summary>
    internal static void WriteJson(
        HttpListenerContext context,
        int status,
        object value,
        bool redact = true
    )
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        try
        {
            // Small bodies (nearly every call) go out with a Content-Length in one write; only a body that
            // outgrows the buffer switches to chunked streaming. Chunking EVERY response (4fb59f6) made each
            // request on a kept-alive connection wait out Nagle + delayed ACK, ~45 ms: a node's game thread
            // reports each online player's character home synchronously every 5 s, so 16-18 players cost a
            // 700-900 ms hitch every 5 s on every node (w32 2026-09-25 06:07 on, sim down to 0.32x).
            using var body = new SpillToChunkedStream(context.Response);
            JsonSerializer.Serialize(
                body,
                value,
                redact ? RedactingJson : JsonSerializerOptions.Default
            );
            body.Complete();
            context.Response.Close();
        }
        catch
        {
            context.Response.Abort(); // a half-written body must not read as a complete document
            throw;
        }
    }

    /// <summary>
    /// Buffers a response body up to <see cref="BufferBytes"/> (below the 85,000-byte LOH threshold); <see cref="Complete"/>
    /// sends a buffered body with a Content-Length in a single write. Past the buffer it switches the response to
    /// chunked and streams the rest, so a 40-125 MB report never materialises whole (4fb59f6).
    /// </summary>
    internal sealed class SpillToChunkedStream(HttpListenerResponse response) : Stream
    {
        internal const int BufferBytes = 64 * 1024;
        private readonly byte[] _buffer = new byte[BufferBytes];
        private int _length;
        private bool _spilled;

        public bool Spilled => _spilled;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
            if (_spilled)
                response.OutputStream.Flush();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> data)
        {
            if (!_spilled && _length + data.Length <= BufferBytes)
            {
                data.CopyTo(_buffer.AsSpan(_length));
                _length += data.Length;
                return;
            }
            if (!_spilled)
            {
                _spilled = true;
                response.SendChunked = true;
                response.OutputStream.Write(_buffer, 0, _length);
                _length = 0;
            }
            response.OutputStream.Write(data);
        }

        /// <summary>Sends a still-buffered body with its Content-Length; a spilled one is already streaming.</summary>
        public void Complete()
        {
            if (_spilled)
                return;
            response.ContentLength64 = _length;
            response.OutputStream.Write(_buffer, 0, _length);
        }
    }

    internal static readonly JsonSerializerOptions RedactingJson = new()
    {
        Converters = { new RedactingStringConverter(), new RedactingElementConverter() },
    };

    private sealed class RedactingStringConverter
        : System.Text.Json.Serialization.JsonConverter<string>
    {
        public override string? Read(
            ref Utf8JsonReader reader,
            Type typeToConvert,
            JsonSerializerOptions options
        ) => reader.GetString();

        public override void Write(
            Utf8JsonWriter writer,
            string value,
            JsonSerializerOptions options
        ) => writer.WriteStringValue(SecretRedactor.Redact(value));

        public override void WriteAsPropertyName(
            Utf8JsonWriter writer,
            string value,
            JsonSerializerOptions options
        ) => writer.WritePropertyName(SecretRedactor.Redact(value));

        public override string ReadAsPropertyName(
            ref Utf8JsonReader reader,
            Type typeToConvert,
            JsonSerializerOptions options
        ) => reader.GetString()!;
    }

    private void SendToBackend(ClientSession session, GatewayPacket packet)
    {
        lock (session.RelayLock)
        {
            NodeLink? link = session.Link;
            if (
                !RelayPaused
                && !session.SwitchingBackend
                && AttachedBindingRoutable(session)
                && ReferenceEquals(session.AttachedLink, link)
                && link?.IsConnected == true
            )
                SendClientPacketToNode(session, link, packet);
            else
            {
                // A deliberate hold (pause or backend switch) is exempt from the age bound;
                // the byte cap still catches a wedged switch. Genuine unroutability ages.
                if (RelayPaused || session.SwitchingBackend || session.LinkLossHeld)
                    session.ClientBacklog.RefreshAge();
                if (!session.ClientBacklog.TryEnqueue(packet))
                    ForceReconnect(
                        session,
                        "client-backlog-overflow (" + session.ClientBacklog.Describe() + ")"
                    );
            }
        }
    }

    private void SendToClient(ClientSession session, GatewayPacket packet)
    {
        ClientChannel? client = session.Client;
        if (client?.Connected == true)
        {
            client.Send(packet);
            int reliableBacklog = client.ReliableBacklogPackets;
            if (reliableBacklog >= 4096)
            {
                session.ReliableBacklogStarted ??= DateTimeOffset.UtcNow;
                session.WithheldCreditBytes += packet.Payload.Length + 10;
            }
            else
            {
                if (session.ReliableBacklogStarted == null)
                {
                    int credit = session.WithheldCreditBytes + packet.Payload.Length + 10;
                    session.WithheldCreditBytes = 0;
                    if (session.Link != null)
                        SendCredit(session.Link, session.ClientId, credit);
                }
                else
                    session.WithheldCreditBytes += packet.Payload.Length + 10;
            }
        }
    }

    private void ReplenishClientCredit(ClientSession session)
    {
        lock (session.RelayLock)
        {
            ClientChannel? client = session.Client;
            if (
                session.ReliableBacklogStarted == null
                || client?.Connected != true
                || client.ReliableBacklogPackets >= 3072
            )
                return;
            session.ReliableBacklogStarted = null;
            int credit = session.WithheldCreditBytes;
            session.WithheldCreditBytes = 0;
            if (credit != 0 && session.Link != null)
                SendCredit(session.Link, session.ClientId, credit);
        }
    }

    private bool ShouldRelayServerPacket(ClientSession session, GatewayPacket packet)
    {
        if (DirectTransportCodec.TryGetGameMessageId(packet, out byte messageId))
        {
            if (
                session.SuppressJoinMessages
                && session.TypeTableSent
                && messageId is 2 or 12 or 13 or 20
            )
            {
                Console.Error.WriteLine(
                    $"Dropped duplicate join message {messageId} for client {session.ClientId}"
                );
                return false;
            }
            if (messageId == 6)
            {
                if (session.TypeTableSent)
                {
                    Console.Error.WriteLine(
                        $"Dropped duplicate SERVER_DATA for client {session.ClientId}"
                    );
                    session.DuplicateServerData++;
                    Interlocked.Increment(ref _duplicateServerData);
                    return false;
                }
                session.TypeTableSent = true;
            }
        }
        return true;
    }

    private bool Authorized(HttpListenerContext context)
    {
        string supplied = context.Request.Headers["Authorization"] ?? string.Empty;
        const string prefix = "Bearer ";
        if (
            !supplied.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || _options.AdminToken == null
        )
            return false;
        byte[] expected = SHA256.HashData(Encoding.UTF8.GetBytes(_options.AdminToken));
        byte[] actual = SHA256.HashData(Encoding.UTF8.GetBytes(supplied[prefix.Length..]));
        // T-0321: after a gateway-only restart that brought a re-minted admin token, the start's persisted token stays
        // the gateway's own (the running nodes hold it) and the new one is accepted as well (StartCredentials).
        return CryptographicOperations.FixedTimeEquals(expected, actual)
            | ClusterProtocol.ClusterNet.TokenMatches(
                supplied[prefix.Length..],
                _options.ExtraAdminTokens ?? []
            );
    }

    private bool NodeAuthorized(HttpListenerContext context, string path)
    {
        // T-0321: a node's control-liveness rescue (ControlReassertService) is the one non-registry route a node calls.
        // Only the punitive-free reconnect form: an admin kick still needs the admin token.
        if (
            path.Equals("/admission/kick", StringComparison.OrdinalIgnoreCase)
            && string.Equals(
                context.Request.QueryString["reason"],
                "reconnect",
                StringComparison.OrdinalIgnoreCase
            )
        )
            return JoinTokenPresented(context);
        if (
            !path.StartsWith("/registry/", StringComparison.OrdinalIgnoreCase)
            || IsAdminRoute(path)
            || path.Equals("/registry/nodes", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/registry/grants/validate", StringComparison.OrdinalIgnoreCase)
        )
            return path.Equals("/registry/nodes", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/registry/grants/validate", StringComparison.OrdinalIgnoreCase);
        string supplied = context.Request.Headers["Authorization"] ?? string.Empty;
        const string prefix = "Bearer ";
        return supplied.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && _options.Admission?.AcceptsToken(supplied[prefix.Length..]) == true;
    }

    /// <summary>
    /// Orchestration.md §11.1: the one front door for runtime state. Registry-owned facts come straight
    /// from the registry (transactional, class E in TestPlan §1.3); node-local facts are fanned out to the
    /// nodes' own <c>/cluster/diag</c>, each of which captures its section on the game thread at a frame
    /// boundary. Sections carry their own <c>capturedAt</c>/<c>simFrameCounter</c> so the bench can tell a
    /// real disagreement from capture skew rather than being promised a cluster-wide instant.
    /// </summary>
    /// <remarks>
    /// A node that is hung or dead is reported as stale with its heartbeat age, never fabricated - the
    /// P1-INF-01 assertion that matters most, because a silently-omitted node reads as "no partitions
    /// there" to every invariant built on this snapshot.
    /// </remarks>
    private object DiagSnapshot(HttpListenerContext context)
    {
        string depth = context.Request.QueryString["depth"] ?? "partitions";
        string? nodeFilter = context.Request.QueryString["node"];
        // registry=summary: the registry section without its history - live partition rows plus counts, and
        // the EntityId issue log as a summary - for pollers such as cluster-status (1 Hz in the harness), which
        // otherwise pulled 34.7 MB per call, 37.5 MB of it retired partition rows (w32, 2026-09-23).
        bool summary = string.Equals(
            context.Request.QueryString["registry"],
            "summary",
            StringComparison.OrdinalIgnoreCase
        );
        string query = context.Request.Url?.Query ?? string.Empty;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        NodeRegistration[] nodes = _registry?.Nodes() ?? Array.Empty<NodeRegistration>();
        var sections = new List<object>();
        foreach (NodeRegistration node in nodes)
        {
            if (
                nodeFilter != null
                && !node.Node.Equals(nodeFilter, StringComparison.OrdinalIgnoreCase)
            )
                continue;
            // The lease is refreshed by the heartbeat, so age since the last one is the TTL minus what is
            // left on the lease. Reporting (now - LeaseExpires) instead reads 0 for every healthy node,
            // which is the one value a staleness check must never see from a node that has gone quiet.
            double heartbeatAge =
                _options.LeaseTtl.TotalMilliseconds - (node.LeaseExpires - now).TotalMilliseconds;
            object? section = null;
            string? error = null;
            // T-0320: a gone node (Empty, Dead) is listed but never queried. Its id is never reused, but its port slot is:
            // the row's control endpoint may serve ANOTHER node by now, whose section would appear twice, once under the
            // stopped node's name (bench run 3). Its partitions are elsewhere or offline; "stale" says the section is absent.
            if (node.State is NodeState.Empty or NodeState.Dead && depth != "cluster")
                error =
                    $"node is {node.State}; not queried (its endpoint may serve another node now)";
            else if (node.ControlEndpoint != null && depth != "cluster")
                try
                {
                    using HttpRequestMessage request = new(
                        HttpMethod.Get,
                        ClusterUrl(
                            node.ControlEndpoint.Replace("http://", string.Empty),
                            "diag" + query
                        )
                    );
                    // Headers only: the body is read straight into RelayedJson's chunks, not buffered whole by HttpClient
                    // first (its growing buffer was another large-object allocation per node per call).
                    using HttpResponseMessage response = _http.Send(
                        request,
                        HttpCompletionOption.ResponseHeadersRead
                    );
                    response.EnsureSuccessStatusCode();
                    // Relayed as the node's bytes, not parsed into a JsonDocument (LOH), and redacted per string on
                    // the way out - see RelayedJson.
                    section = RelayedJson.Read(response.Content.ReadAsStream());
                }
                catch (Exception e)
                {
                    error = e.Message;
                }
            sections.Add(
                new
                {
                    nodeId = node.Node,
                    slot = node.Node,
                    role = node.Role.ToString(),
                    state = node.State.ToString(),
                    endpoint = node.Endpoint,
                    controlEndpoint = node.ControlEndpoint,
                    epoch = node.Epoch,
                    leaseExpires = node.LeaseExpires,
                    lastHeartbeatAgeMs = Math.Max(0, heartbeatAge),
                    quarantined = node.Quarantined,
                    // Explicitly stale rather than absent: an unreachable node's partitions are unknown, not gone.
                    stale = section == null && depth != "cluster",
                    sectionError = error,
                    section,
                }
            );
        }
        return new
        {
            schemaVersion = 1,
            capturedAt = now,
            depth,
            registry = _registry == null
                ? null
                : new
                {
                    status = _registry.Status(),
                    // PartitionsReport, not Partitions: the leaner shape omits Retired, and every
                    // consumer reading this report has to tell a live row from a retired husk that
                    // still names its old Node. bin/node-lifecycle-audit.py could not, so it billed
                    // every retired row as a stuck partition for the rest of the run (w19 23:38,
                    // partitions 2711 and 2729). HandoverBlocked comes along and is null on all but
                    // a handful of rows; IsRetired is an O(1) index lookup since 3bac425.
                    partitions = _registry.PartitionsReport(summary),
                    partitionCounts = summary ? _registry.PartitionCounts() : null,
                    units = AdminUnitCounts(),
                    handovers = _registry.Incomplete(),
                    handoverBlocked = _registry.HandoverBlocks(),
                    // T-0296: runtime invariant audit (duplicate copies, abandoned partitions), Docs/ConcurrencyReview.md 8.
                    invariants = _registry.InvariantAudit(),
                    worldAuthority = _registry.WorldAuthority(),
                    // EntityId ranges (Docs/EntityIdRanges.md): every range ever issued, with the node
                    // incarnation that took it, and the index the next request gets. cluster-status pairs
                    // these with the node sections' entityIdRange to show each node's current segment.
                    entityIdRanges = summary ? null : _registry.EntityIdRanges(),
                    entityIdRangeSummary = summary ? _registry.EntityIdRangeSummary() : null,
                    nextEntityIdRange = _registry.NextEntityIdRange(),
                    // T-0321: refused credentials and peer-rejection reports (fingerprints only), newest last.
                    credentialRejections = CredentialRejectionsDiag(),
                    // T-0321 P3: live partitions whose newest save has holders on one host only (gate: 0 before a host cut).
                    replicaHosts = _registry.ReplicaHostSpread(),
                    clientPartitions = _clients
                        .Keys.OrderBy(client => client)
                        .Select(client => new
                        {
                            client,
                            location = _registry.GetClientPartition(client),
                        })
                        .ToArray(),
                },
            clients = _clients
                .Values.OrderBy(session => session.ClientId)
                .Select(session => new
                {
                    clientId = session.ClientId,
                    transport = session.Client?.Frontend ?? "direct",
                    routedNodeId = GatewayRegistry
                        .LiveFirst(
                            nodes.Where(node => node.Endpoint == session.BackendEndpoint.ToString())
                        )
                        ?.Node,
                    backend = session.BackendEndpoint.ToString(),
                    switching = session.SwitchingBackend,
                    connectedAt = session.ConnectedAt,
                    disconnectReason = session.DisconnectReason,
                })
                .ToArray(),
            nodes = sections.ToArray(),
        };
    }

    /// <summary>
    /// Orchestration.md §11.2: run a scheduled maintenance task now. <c>balance</c> and the registry-owned
    /// tasks run here; everything else is forwarded to the node that owns the work, unchanged.
    /// </summary>
    private object RunTrigger(HttpListenerContext context, string task)
    {
        string? nodeFilter = context.Request.QueryString["node"];
        string? partition = context.Request.QueryString["partition"];
        switch (task)
        {
            case "balance":
            {
                // The balancer already runs a round a second in AutomaticHandoverLoop; a trigger releases
                // the cooldown that would otherwise make the next round a no-op and reports the round's
                // outcome. --unthrottled additionally lifts the per-partition dwell, which is refused
                // outside the --direct frontend (Security.md test-mode admission).
                bool unthrottled = context.Request.QueryString["unthrottled"] == "true";
                if (unthrottled && !_options.DirectFrontend)
                    throw new ArgumentException("--unthrottled requires --direct");
                DateTime before = _lastBalanceMove;
                _lastBalanceMove = DateTime.MinValue;
                if (unthrottled)
                    lock (_lastHandover)
                        _lastHandover.Clear();
                return new
                {
                    task,
                    released = true,
                    previousMoveAt = before == DateTime.MinValue ? (DateTime?)null : before,
                    unthrottled,
                };
            }
            case "rotation-check":
                return new
                {
                    task,
                    nodes = _registry
                        ?.Nodes()
                        .Select(node => new
                        {
                            node.Node,
                            state = node.State.ToString(),
                            node.LeaseExpires,
                        })
                        .ToArray(),
                };
            case "catalog-gc":
                return new { task, deletions = _registry?.PlanRetention() };
            default:
            {
                var results = new List<object>();
                foreach (
                    NodeRegistration node in _registry?.Nodes() ?? Array.Empty<NodeRegistration>()
                )
                {
                    // T-0341: not the rows of stopped nodes - a live node on a reused port slot was triggered once per row.
                    if (
                        node.ControlEndpoint == null
                        || node.State is NodeState.Empty or NodeState.Dead
                    )
                        continue;
                    if (
                        nodeFilter != null
                        && !node.Node.Equals(nodeFilter, StringComparison.OrdinalIgnoreCase)
                    )
                        continue;
                    string url =
                        ClusterUrl(
                            node.ControlEndpoint.Replace("http://", string.Empty),
                            "trigger/" + task
                        ) + (partition == null ? string.Empty : "?partition=" + partition);
                    try
                    {
                        using HttpResponseMessage response = _http.Send(
                            new HttpRequestMessage(HttpMethod.Post, url),
                            HttpCompletionOption.ResponseHeadersRead
                        );
                        response.EnsureSuccessStatusCode();
                        results.Add(
                            new
                            {
                                node = node.Node,
                                result = RelayedJson.Read(response.Content.ReadAsStream()),
                            }
                        );
                    }
                    catch (Exception e)
                    {
                        results.Add(new { node = node.Node, error = e.Message });
                    }
                }
                return new { task, nodes = results.ToArray() };
            }
        }
    }

    private object TransportStatus()
    {
        long ticks = Interlocked.Read(ref _relayTicks),
            packets = Interlocked.Read(ref _clientPackets) + Interlocked.Read(ref _nodePackets);
        (JsonElement? Status, string? Error) relay = ExternalRelayStatus();
        Dictionary<(ulong, ulong), DateTimeOffset> nodeActivity = ExternalNodeActivity(
            relay.Status
        );
        return new
        {
            vanillaVersion = GameVersion.Current,
            wireFingerprint = GameVersion.WireFingerprint,
            counters = new
            {
                clientPackets = Interlocked.Read(ref _clientPackets),
                clientBytes = Interlocked.Read(ref _clientBytes),
                nodePackets = Interlocked.Read(ref _nodePackets),
                nodeBytes = Interlocked.Read(ref _nodeBytes),
                relayCpuMilliseconds = ticks * 1000d / Stopwatch.Frequency,
                averageRelayMicroseconds = packets == 0
                    ? 0
                    : ticks * 1_000_000d / Stopwatch.Frequency / packets,
                relayAllocatedBytes = Interlocked.Read(ref _relayAllocations),
                duplicateServerData = Interlocked.Read(ref _duplicateServerData),
                queueOverflows = Interlocked.Read(ref _queueOverflows),
                globalMessages = Interlocked.Read(ref _globalMessages),
                rejectedGlobalMessages = Interlocked.Read(ref _rejectedGlobalMessages),
                admissionRejections = Interlocked.Read(ref _admissionRejections),
                singleFlightRefusals = Interlocked.Read(ref _singleFlightRefusals),
                steamBootsToMenu = Interlocked.Read(ref _steamBootsToMenu),
            },
            reconnectStreaks = SteamReconnectStreaks(),
            admission = new
            {
                directFrontend = _options.DirectFrontend,
                acceptAll = _options.DirectFrontend,
                memberLimit = _admission.Settings.MemberLimit,
                groupId = _admission.Settings.GroupId,
                familySharing = _admission.Settings.FamilySharing,
                clusterPlayers = ClusterPlayers().Count,
            },
            steam = _steam?.Status() ?? ExternalSteamStatus(relay),
            eos = _eos?.Status(),
            region = _options.Region,
            regionRelays = RegionRelayStatus(),
            sessions = _clients
                .Values.Select(session => new
                {
                    client = session.ClientId,
                    ingressRegion = session.IngressRegion,
                    relay = session.Relay?.Id ?? "",
                    connectedAt = session.ConnectedAt,
                    lastClientActivity = session.LastClientActivity,
                    lastNodeActivity = nodeActivity.TryGetValue(
                        (session.ClientId, session.RelaySession),
                        out DateTimeOffset nodeAt
                    )
                        ? nodeAt
                        : session.LastNodeActivity,
                    disconnectReason = session.DisconnectReason,
                    backend = session.BackendEndpoint.ToString(),
                    clientBacklogBytes = session.ClientBacklog.Bytes,
                    serverBacklogBytes = session.ServerBacklog.Bytes,
                    frontend = session.Client?.Frontend,
                    remote = session.Client?.Remote,
                    reliableBacklogPackets = session.Client?.ReliableBacklogPackets ?? 0,
                    reliableBacklogStarted = session.ReliableBacklogStarted,
                    withheldCreditBytes = session.WithheldCreditBytes,
                    joiningWindowBytes = NodeLinkCreditBytes,
                    typeTableSent = session.TypeTableSent,
                    worldReady = session.WorldReady,
                    duplicateServerData = session.DuplicateServerData,
                    admissionState = session.AdmissionState,
                    identityId = session.PlayerReady?.Identity.IdentityId,
                    serviceName = session.Credential?.ServiceName,
                    userId = session.Credential?.UserId,
                    ownerId = session.Credential?.OwnerId,
                    playerName = session.Credential?.Name,
                    isAdmin = session.Credential?.IsAdmin,
                    authorityGeneration = session.PlayerReady?.AuthorityGeneration,
                    attachedIdentityId = session.AttachedIdentityId,
                    attachedAuthorityGeneration = session.AttachedAdmissionGeneration,
                    bindingRevision = session.BindingRevision,
                    attachedBindingRevision = session.AttachedBindingRevision,
                    admissionError = session.AdmissionError,
                })
                .ToArray(),
            nodes = _nodes
                .Values.Select(link => new
                {
                    endpoint = link.Endpoint.ToString(),
                    connected = link.IsConnected,
                    connectedAt = link.ConnectedAt,
                    lastActivity = link.LastActivity,
                    disconnectedAt = link.DisconnectedAt,
                    lastDisconnectReason = link.LastDisconnectReason,
                    attachedClients = link.Clients.Count,
                    // T-0154: packets LiteNetLib still holds for this link (sent, unacknowledged, or
                    // waiting for the window). Channel 0 ordered carries the global-state publishes
                    // (antenna snapshots), channel 0 unordered the WA commands; the remaining 15
                    // channels relay client traffic. A queue that only grows is retained heap and a
                    // stalled link, whichever the process counters say.
                    reliableQueue = ReliableQueueDepths(link.Peer),
                })
                .ToArray(),
            // T-0321 P6: gateway-rs's own node links (path local/lan, traffic counters, rtt, invalid/unowned frames).
            // The packets never pass through C#, so nothing above carries them.
            relayNodes = relay.Status is { } relayStatus
            && relayStatus.TryGetProperty("nodes", out JsonElement relayNodes)
                ? relayNodes
                : (JsonElement?)null,
            // SE-2237: gateway-rs's own view of each session (link, switching, client backlog), which decides where a
            // client packet goes. P1-HND-04R reads it to show a failed handover's client packets were held, not sent on.
            relaySessions = relay.Status is { } relaySessionStatus
            && relaySessionStatus.TryGetProperty("sessions", out JsonElement relaySessions)
                ? relaySessions
                : (JsonElement?)null,
            recentDisconnects = _disconnects.ToArray(),
        };
    }

    private static object? ReliableQueueDepths(NetPeer? peer)
    {
        if (peer == null)
            return null;
        int orderedTotal = 0,
            unorderedTotal = 0;
        for (byte channel = 0; channel < NodeLinkChannels; channel++)
        {
            orderedTotal += peer.GetPacketsCountInReliableQueue(channel, true);
            unorderedTotal += peer.GetPacketsCountInReliableQueue(channel, false);
        }
        return new
        {
            globalOrdered = peer.GetPacketsCountInReliableQueue(0, true),
            globalUnordered = peer.GetPacketsCountInReliableQueue(0, false),
            orderedTotal,
            unorderedTotal,
            mtu = peer.Mtu,
            ping = peer.Ping,
        };
    }

    /// <summary>Vanilla's "the host left" control message for a client.</summary>
    private GatewayPacket HostLeftPacket(ulong clientId, ClientChannel peer)
    {
        byte[] payload = new byte[10];
        BinaryPrimitives.WriteUInt16LittleEndian(payload, 1); // MyControlMessageEnum.Disconnected
        // T-0244: the Client field must be the id the client knows its server by, or it is not
        // "the host left" to it (MyMultiplayerClient_ClientLeft) and the vanilla client ignores it.
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(2), ReconnectServerId(peer));
        return new GatewayPacket(clientId, 0, payload, DeliveryMethod.ReliableOrdered);
    }

    private static string RelayName(RelayContext relay) => relay.IsMain ? "main" : relay.Id;

    private void ForceReconnect(ClientSession session, string reason)
    {
        lock (session.RelayLock)
        {
            ClientChannel? peer = session.Client;
            if (session.DisconnectReason != null)
            {
                // #1221: a later reason (an admin kick, node-link-lost) for a session whose connection is gone.
                if (peer?.Connected != true)
                    RemoveDeadSession(session, reason);
                return;
            }
            session.DisconnectReason = reason;
            Console.WriteLine(
                $"Force reconnect client {session.ClientId}: {reason}{NoteSteamForcedEnd(session)}"
            );
            if (reason.Contains("overflow", StringComparison.Ordinal))
                Interlocked.Increment(ref _queueOverflows);
            _disconnects.Enqueue(new(session.ClientId, DateTimeOffset.UtcNow, reason));
            while (_disconnects.Count > 100)
                _disconnects.TryDequeue(out _);
            if (peer?.Connected != true)
            {
                // #1221: there is nothing to disconnect, so no disconnect event will ever remove the session.
                RemoveDeadSession(session, reason);
                return;
            }
            peer.Send(HostLeftPacket(session.ClientId, peer));
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Thread.Sleep(25);
                peer.Disconnect();
            });
        }
    }

    private void FlushClientBacklog(ClientSession session)
    {
        if (_relay != null)
        {
            // gateway-rs holds the backlog and forwards it only if the pushed state allows.
            PushRouting(session, flushClient: true);
            return;
        }
        lock (session.RelayLock)
        {
            NodeLink? link = session.Link;
            if (
                RelayPaused
                || session.SwitchingBackend
                || !AttachedBindingRoutable(session)
                || !ReferenceEquals(session.AttachedLink, link)
                || link?.IsConnected != true
            )
                return;
            while (
                AttachedBindingRoutable(session)
                && session.ClientBacklog.TryDequeue(out GatewayPacket? packet)
            )
                SendClientPacketToNode(session, link, packet!);
        }
    }

    /// <summary>Releases the node-to-client packets held while <c>BufferServerPackets</c> was set.</summary>
    private void FlushServerBacklog(ClientSession session)
    {
        if (_relay != null)
        {
            PushRouting(session, flushServer: true);
            return;
        }
        while (session.ServerBacklog.TryDequeue(out GatewayPacket? packet))
            SendToClient(session, packet!);
    }

    /// <summary>Drops the held node-to-client packets (a switch that did not commit).</summary>
    private void DiscardServerBacklog(ClientSession session)
    {
        if (_relay != null)
        {
            PushRouting(session, discardServer: true);
            return;
        }
        while (session.ServerBacklog.TryDequeue(out _)) { }
    }

    private void SendClientPacketToNode(ClientSession session, NodeLink link, GatewayPacket packet)
    {
        SendToNode(link, packet);
    }

    private static void CompleteTargetReadiness(ClientSession session)
    {
        if (session.TargetServerPacketSeen)
            session.TargetReady.TrySetResult();
    }

    private static void SendToNode(NodeLink link, GatewayPacket packet) =>
        SendNodeLink(
            link,
            new(
                NodeLinkMessage.Relay,
                packet.ClientId,
                checked((byte)packet.Channel),
                packet.Payload,
                packet.Delivery
            )
        );

    private void SendAttach(NodeLink link, ClientSession session)
    {
        lock (_pauseLock)
        {
            if (RelayPaused)
                return;
            if (
                _registry != null
                && session.PlayerReady is PlayerReady ready
                && ready.AuthorityGeneration != _registry.WorldAuthority().Generation
            )
            {
                // Single-flight: resetting the debounce here spawned a NEW admission task per
                // attach attempt (~120/s after a WA replacement), saturating the new WA with
                // players commands whose late timeouts kept overwriting an already-successful
                // admission back to Stale. The in-flight attempt's own completion re-arms the
                // retry (success attaches, failure resets AdmissionStarted); this path only
                // needs to ensure one attempt is running.
                session.AdmissionState = "Refreshing";
                if (Volatile.Read(ref session.AdmissionStarted) == 0)
                    BeginPlayerAdmission(session);
                return;
            }
            lock (link.Sync)
            {
                lock (session.RelayLock)
                {
                    long admissionGeneration = session.PlayerReady?.AuthorityGeneration ?? 0;
                    long identityId = session.PlayerReady?.Identity.IdentityId ?? 0;
                    long bindingRevision = session.BindingRevision;
                    if (
                        (
                            ReferenceEquals(session.AttachedLink, link)
                            && session.AttachedBindingRevision == bindingRevision
                        ) || ReferenceEquals(session.AttachingLink, link)
                    )
                        return;
                    // T-0357: every other reason not to send the Attach used to return silently; a Steam join
                    // during boot was admitted and bound, no Attach left the gateway, nothing was logged and the
                    // client backlog expired after 10 s. Named once per session and reason.
                    string? skipped =
                        !LinkUp(session, link) ? "node link not connected"
                        : !_clients.TryGetValue(session.ClientId, out ClientSession? current)
                        || !ReferenceEquals(current, session)
                            ? "session replaced"
                        : !ReferenceEquals(session.Link, link) ? "session routed to another link"
                        : session.Client?.Connected != true ? "client not connected"
                        : !RouteStillValid(session, link) ? "route no longer valid"
                        : PlayerAdmissionRequired(session) && session.PlayerReady == null
                            ? "player binding not ready"
                        : null;
                    if (skipped != null)
                    {
                        if (session.AttachSkipped != skipped)
                            Console.WriteLine(
                                $"Attach of client {session.ClientId} to {link.Endpoint} not sent: {skipped}"
                            );
                        session.AttachSkipped = skipped;
                        return;
                    }
                    session.AttachSkipped = null;
                    session.AttachCompleted.Reset();
                    byte[] binding = AttachBinding(session);
                    // SE-2199 (real-client Gateway restart on package s): gateway-rs outlives the Gateway with its node
                    // links, so a node can still have this client bound through this link from a session the restart
                    // ended. An Attach on that binding is acked as already done and starts no session, and the
                    // client's world request went unanswered for its 40 s. A session's first Attach on each link
                    // follows a Detach on the same ordered channel, which ends any such binding (a no-op otherwise).
                    if (session.DetachedBeforeAttach.Add(link))
                        SendNodeLink(
                            link,
                            new(
                                NodeLinkMessage.Detach,
                                session.ClientId,
                                0,
                                [],
                                DeliveryMethod.ReliableOrdered
                            )
                        );
                    SendNodeLink(
                        link,
                        new(
                            NodeLinkMessage.Attach,
                            session.ClientId,
                            0,
                            binding,
                            DeliveryMethod.ReliableOrdered
                        )
                    );
                    session.AttachingAdmissionGeneration = admissionGeneration;
                    session.AttachingIdentityId = identityId;
                    session.AttachingBindingRevision = bindingRevision;
                    session.AttachingLink = link;
                    Console.WriteLine(
                        $"Connected backend {link.Endpoint} as client {session.ClientId}"
                    );
                }
            }
        }
    }

    private static bool SendDetach(NodeLink link, ClientSession session)
    {
        lock (session.RelayLock)
        {
            if (
                !ReferenceEquals(session.AttachedLink, link)
                && !ReferenceEquals(session.AttachingLink, link)
            )
                return false;
            if (!LinkUp(session, link))
            {
                session.AttachedLink = null;
                session.AttachingLink = null;
                return false;
            }
            session.DetachCompleted.Reset();
            SendNodeLink(
                link,
                new(NodeLinkMessage.Detach, session.ClientId, 0, [], DeliveryMethod.ReliableOrdered)
            );
            session.DetachingLink = link;
            session.AttachedLink = null;
            session.AttachingLink = null;
            return true;
        }
    }

    private static void SendNodeLink(NodeLink link, NodeLinkPacket packet)
    {
        if (link.External)
        {
            SendExternalNodeLink(link, packet);
            return;
        }
        NetPeer? peer = link.Peer;
        if (peer?.ConnectionState == ConnectionState.Connected)
        {
            NetDataWriter writer = DirectTransportCodec.EncodeNodeLink(packet);
            DeliveryMethod delivery = packet.Delivery;
            if (
                delivery == DeliveryMethod.Unreliable
                && writer.Length > peer.GetMaxSinglePacketSize(delivery)
            )
                delivery = DeliveryMethod.ReliableUnordered;
            peer.Send(writer, (byte)(packet.ClientId % NodeLinkChannels), delivery);
        }
    }

    private static void SendCredit(NodeLink link, ulong clientId, int bytes) =>
        SendNodeLink(
            link,
            new(NodeLinkMessage.Credit, clientId, 0, [], DeliveryMethod.ReliableOrdered, bytes)
        );

    /// <summary>
    /// #1221: removes a session whose client connection is gone. A session normally ends with its frontend's
    /// disconnect event (OnPeerDisconnected, a relay "disconnected", the Steam close); when none is coming - a
    /// peer LiteNetLib never connected, a relay session gateway-rs no longer has - it stayed in _clients for
    /// good, and single-flight refused the identity until the gateway restarted.
    /// </summary>
    private void RemoveDeadSession(ClientSession session, string why)
    {
        if (!RemoveSession(session))
            return;
        Console.WriteLine(
            $"Removed the session of client {session.ClientId}: its client connection is gone ({why})"
        );
        // SE-2330: the relay drops the client too. One whose disconnect was lost in a region link cut was kept by the
        // relay through its hold, connected to nothing (rehearsal: a client mid-handover at the cut sat in the world
        // receiving nothing until the next reconcile). The relay ignores a session it no longer has.
        if (session.Relay is { } relay && relay.Server.Connected)
            try
            {
                relay.Server.Send(
                    RelayIpcType.Disconnect,
                    0,
                    new
                    {
                        clientId = session.ClientId,
                        session = session.RelaySession,
                        reason = "gateway: session ended",
                    }
                );
            }
            catch (IOException) { }
    }

    /// <summary>How long a session may outlive its client connection before maintenance removes it. Longer than
    /// LiteNetLib's DisconnectTimeout and the Steam rejoin grace (30 s each), so it only takes what no event will.</summary>
    internal static TimeSpan DeadClientGrace = TimeSpan.FromSeconds(45);

    /// <summary>How long a world-ready Steam client may send nothing before its session ends (Steam P2P has no
    /// disconnect detection of its own). CLUSTER_CLIENT_SILENCE_SECONDS, default 180.</summary>
    internal static TimeSpan ClientSilenceLimit = SecondsFromEnvironment(
        "CLUSTER_CLIENT_SILENCE_SECONDS",
        180
    );

    /// <summary>
    /// SE-1450: the same limit for a client that has not sent CLIENT_READY yet. A vanilla client sends nothing
    /// between its world request and CLIENT_READY: the node sends the world, then the client downloads mods
    /// and loads it, silent all along. On octahedron-test (2026-11-13) 16 of 35 Steam joins were ended at the
    /// 180 s limit while loading, and 14 of those players got in on a later attempt.
    /// CLUSTER_CLIENT_LOADING_SILENCE_SECONDS, default 600.
    /// </summary>
    internal static TimeSpan LoadingSilenceLimit = SecondsFromEnvironment(
        "CLUSTER_CLIENT_LOADING_SILENCE_SECONDS",
        600
    );

    private static TimeSpan SecondsFromEnvironment(string name, double fallback) =>
        TimeSpan.FromSeconds(
            double.TryParse(
                Environment.GetEnvironmentVariable(name),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out double seconds
            )
            && seconds > 0
                ? seconds
                : fallback
        );

    private static bool ClientSilent(ClientSession session, DateTimeOffset now) =>
        now - session.LastClientActivity
        >= (session.WorldReady ? ClientSilenceLimit : LoadingSilenceLimit);

    /// <summary>SE-2199 self-test: whether the client's session stands in a link-loss hold.</summary>
    internal bool? LinkLossHeldForSelfTest(ulong clientId) =>
        _clients.TryGetValue(clientId, out ClientSession? session) ? session.LinkLossHeld : null;

    /// <summary>SE-2330 self-test: the state a disconnect leaves when its IPC send is lost in a cut.</summary>
    internal void EndSessionForSelfTest(ulong clientId, string reason)
    {
        if (!_clients.TryGetValue(clientId, out ClientSession? session))
            return;
        session.DisconnectReason = reason;
        (session.Client as ExternalClientChannel)?.MarkDisconnected();
    }

    internal (bool WorldReady, string? DisconnectReason)? SessionForSelfTest(ulong clientId) =>
        _clients.TryGetValue(clientId, out ClientSession? session)
            ? (session.WorldReady, session.DisconnectReason)
            : null;

    private bool ReapDeadClientSession(ClientSession session, long now)
    {
        if (session.Client?.Connected == true)
        {
            session.ClientGoneSince = 0;
            return false;
        }
        // SE-2330: a region relay's clients read as not connected while the relay's link is down, but the relay keeps
        // them for its hold (regionLink.holdSeconds, 180 s). They stay until the hold ends (EndRegionHold removes them)
        // or the relay is back (its sessions snapshot ends the ones it lost). The 45 s grace used to end every one of
        // them 45 s into a cut.
        if (session.Relay is { } relay && Interlocked.Read(ref relay.LostAtTicks) != 0)
        {
            session.ClientGoneSince = 0;
            return false;
        }
        if (session.ClientGoneSince == 0)
        {
            session.ClientGoneSince = now;
            return false;
        }
        if (Stopwatch.GetElapsedTime(session.ClientGoneSince, now) < DeadClientGrace)
            return false;
        RemoveDeadSession(session, $"not connected for {DeadClientGrace.TotalSeconds:F0}s");
        return true;
    }

    private bool RemoveSession(ClientSession session)
    {
        if (!_clients.TryRemove(new KeyValuePair<ulong, ClientSession>(session.ClientId, session)))
            return false;
        RecordLeft(session);
        _registry?.CharacterSessionEnded(session.ClientId);
        // SE-2310: a leave reaches every relay's browser row as fast as a join, not at the next 5 s refresh.
        if (session.Credential != null)
            SteamPublishDirty();
        lock (session.RelayLock)
        {
            NodeLink? link = session.Link;
            if (link != null)
            {
                link.Clients.TryRemove(
                    new KeyValuePair<ulong, ClientSession>(session.ClientId, session)
                );
                SendDetach(link, session);
            }
            session.Client = null;
            session.SessionCancellation.Cancel();
        }
        return true;
    }

    private static NetManager CreateManager(INetEventListener listener) =>
        new(listener)
        {
            UnsyncedEvents = false,
            AutoRecycle = true,
            DisconnectTimeout = 30000,
            ReconnectDelay = 500,
            MaxConnectAttempts = 20,
            ChannelsCount = NodeLinkChannels,
        };

    private Thread StartPollThread(string name, NetManager manager)
    {
        var thread = new Thread(() => PollLoop(manager)) { Name = name, IsBackground = true };
        thread.Start();
        return thread;
    }

    private bool RouteStillValid(ClientSession session, NodeLink link)
    {
        if (session.AccessLobby is { } guest)
            return _registry?.CanHostAccessLobby(link.Endpoint, guest.GridId) == true;
        if (session.RegistryRoute == null || session.RegistryRouteValidated)
            return true;
        try
        {
            ClientRoute? current = _registry?.ResolveClientRoute(session.ClientId);
            bool valid =
                current == session.RegistryRoute
                && EndpointParser
                    .Parse(current.Endpoint, DirectTransportConstants.DefaultPort)
                    .Equals(link.Endpoint);
            if (!valid)
            {
                Console.WriteLine(
                    $"Route no longer valid for client {session.ClientId}:"
                        + $" resolved {current?.Node}@{current?.Endpoint} attached {link.Endpoint}"
                );
                session.Client?.Disconnect();
            }
            return valid;
        }
        catch (RegistryBusyException)
        {
            // T-0197: transient. The route is unconfirmed, not wrong - a partition being re-homed
            // resolves to the same node again more often than not, and dropping a playing client
            // over it would be a self-inflicted version of the disconnect this check exists to
            // follow. Leave the session attached and unvalidated; the next pass asks again.
            return true;
        }
        catch (RegistryConflictException)
        {
            session.Client?.Disconnect();
            return false;
        }
    }

    /// <summary>
    /// Keep a connection request the registry called transient, instead of rejecting it.
    ///
    /// The request is simply not answered: LiteNetLib leaves it pending, the client's own connect
    /// attempts keep arriving against the same pending request rather than raising new ones, and
    /// <see cref="RetryHeldJoins"/> answers it from the poll thread. Accept() and Reject() are
    /// therefore always called from the thread that polls the frontend, which is the only thread
    /// allowed to create or drop peers on that NetManager.
    /// </summary>
    private void HoldJoin(
        IJoinRequest request,
        ulong clientId,
        string? assertedName,
        string reason,
        DateTimeOffset? holdUntil
    )
    {
        if (JoinHold <= TimeSpan.Zero)
        {
            Console.Error.WriteLine($"Rejected client {clientId}: {reason} (holding disabled)");
            request.Reject();
            return;
        }
        // An external relay re-asks every second itself and enforces the hold's deadline
        // (Config.joinHoldSeconds); here the answer is only "not yet".
        if (request.Hold(reason))
        {
            // gateway-rs re-asks every second as a fresh request: log once per relay session, so the
            // hold is as visible as the in-process one (P3-PLR-02 asserts this line).
            if (
                request is ExternalJoinRequest external
                && FirstExternalHold(clientId, external.Session)
            )
                Console.WriteLine(
                    $"Holding join for client {clientId}: {reason};"
                        + $" answering when the registry can route it, or refusing at {DateTimeOffset.UtcNow + JoinHold:HH:mm:ss}Z"
                );
            return;
        }
        DateTimeOffset deadline = holdUntil ?? DateTimeOffset.UtcNow + JoinHold;
        lock (_heldJoins)
        {
            // ONE HELD REQUEST PER CLIENT. LiteNetLib gives up on a connection attempt after its
            // own handful of retries, and the client plugin then makes a NEW attempt - which
            // arrives here as a second request while the first is still pending and unanswerable
            // (T-0197's passing run retried for 39 s, so this is the normal shape, not an edge).
            // The older request is dead weight: refuse it so nothing accumulates, and let the new
            // one carry its own full hold rather than inheriting a clock that is already running.
            for (int i = _heldJoins.Count - 1; i >= 0; i--)
            {
                if (
                    _heldJoins[i].ClientId != clientId
                    || ReferenceEquals(_heldJoins[i].Request, request)
                )
                    continue;
                try
                {
                    _heldJoins[i].Request.Reject();
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine("Superseded join reject failed: " + e.Message);
                }
                _heldJoins.RemoveAt(i);
            }
            _heldJoins.Add(new HeldJoin(request, clientId, assertedName, deadline, reason));
            if (holdUntil == null)
                Console.WriteLine(
                    $"Holding join for client {clientId}: {reason};"
                        + $" answering when the registry can route it, or refusing at {deadline:HH:mm:ss}Z"
                );
        }
    }

    /// <summary>
    /// Answer every held join that can be answered now, and refuse the ones whose hold has run out.
    /// Runs on the frontend poll thread, once per poll pass. A retry re-enters
    /// <see cref="OnConnectionRequest(IJoinRequest, DateTimeOffset?, ValueTuple{ulong, string}?)"/> whole rather than
    /// jumping into the middle of it: the handshake decode, the single-flight check and the
    /// admission test are all still the right questions the second time, and carrying the original
    /// deadline back in is what keeps a still-transient answer from resetting the clock.
    /// </summary>
    private void RetryHeldJoins()
    {
        // ONCE A SECOND, NOT ONCE A POLL PASS. The poll loop spins at ~1 kHz and every retry takes
        // the registry lock that the 1 Hz lease sweep and every node heartbeat also take; the state
        // being waited for is re-homing, which moves on the lease sweep's cadence anyway.
        long now_ticks = Environment.TickCount64;
        if (now_ticks < _heldJoinsNextSweep)
            return;
        _heldJoinsNextSweep = now_ticks + 1000;
        HeldJoin[] held;
        lock (_heldJoins)
        {
            if (_heldJoins.Count == 0)
                return;
            held = _heldJoins.ToArray();
            _heldJoins.Clear();
        }
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (HeldJoin join in held)
        {
            if (now >= join.Deadline)
            {
                Console.Error.WriteLine(
                    $"Rejected client {join.ClientId} after holding {JoinHold.TotalSeconds:F0}s:"
                        + $" {join.Reason} - the state that was expected to clear did not"
                );
                try
                {
                    join.Request.Reject();
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine("Held join reject failed: " + e.Message);
                }
                continue;
            }
            try
            {
                OnConnectionRequest(
                    join.Request,
                    join.Deadline,
                    (join.ClientId, join.AssertedName)
                );
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("Held join retry failed: " + e);
            }
        }
    }

    private void PollLoop(NetManager manager)
    {
        bool frontend = ReferenceEquals(manager, _front);
        while (_running)
        {
            try
            {
                manager.PollEvents();
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("Poll failed: " + e);
            }
            // Held joins belong to the frontend's peers, and only this thread may answer them.
            if (frontend)
            {
                try
                {
                    RetryHeldJoins();
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine("Held join sweep failed: " + e);
                }
            }
            Thread.Sleep(1);
        }
    }

    /// <summary>
    /// Per-session flow control and liveness, on its own thread so it runs for every frontend -
    /// the Direct Transport poll thread may not exist at all.
    /// </summary>
    private void StartSessionMaintenance()
    {
        var thread = new Thread(() =>
        {
            while (_running)
            {
                try
                {
                    long now = Stopwatch.GetTimestamp();
                    foreach (ClientSession session in _clients.Values)
                    {
                        if (ReapDeadClientSession(session, now))
                            continue;
                        if (
                            Volatile.Read(ref session.PlayerAccessDeadline) != 0
                            || session.AccessLobby != null
                        )
                            ProcessPlayerAccessGrace(session, now);
                        ReplenishClientCredit(session);
                        // A join still waiting for its ticket verdict has nowhere to flush to
                        // (§3.2 attaches no node before admission), so the backlog's *age* is no
                        // evidence of a stuck client - only its size is, and overflow still drops
                        // it. Ageing a pending join out cost real rejoins their first attempt.
                        if (
                            session.Credential != null
                            && Volatile.Read(ref session.PlayerAccessDeadline) == 0
                            && !session.LinkLossHeld
                            && session.ClientBacklog.IsExpired(now)
                        )
                            ForceReconnect(session, "client-backlog-expired");
                        // No activity-based silence watchdog on Direct Transport: during the
                        // post-respawn re-stream flood the poll thread's own event processing lags
                        // 30s+ behind (the client's packets ARRIVE but sit unprocessed), so
                        // LastClientActivity reads as silence while the client is provably alive -
                        // and the force-reconnect zombies it. A dead DT peer is LiteNetLib's
                        // DisconnectTimeout to detect. Steam P2P has no such event, so a Steam
                        // session that goes quiet far past any re-stream flood is reaped here.
                        else if (
                            session.ReliableBacklogStarted is DateTimeOffset congested
                            && DateTimeOffset.UtcNow - congested >= TimeSpan.FromSeconds(10)
                        )
                            ForceReconnect(session, "client-ack-backlog");
                        // gateway-rs sees the traffic of its sessions and reports "silent" itself.
                        else if (
                            session.Client is { Frontend: not "dt" } and not ExternalClientChannel
                            && ClientSilent(session, DateTimeOffset.UtcNow)
                        )
                            ForceReconnect(session, "client-silent");
                        else if (SteamSessionWithoutLogin(session))
                            EndSteamSessionWithoutLogin(session);
                    }
                    PruneSteamReconnectStreaks();
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine("Session maintenance failed: " + e);
                }
                Thread.Sleep(100);
            }
        })
        {
            Name = "Gateway-Session-Maintenance",
            IsBackground = true,
        };
        thread.Start();
    }

    private sealed class ClientSession
    {
        /// <summary>SE-2199: the links this session sent its first Attach on, each after a Detach (SendAttach).</summary>
        public readonly HashSet<NodeLink> DetachedBeforeAttach = [];

        /// <summary>T-0357: why the last Attach was not sent (null = sent or nothing to say); logged on change.</summary>
        public string? AttachSkipped;

        /// <summary>T-0357: the last reason RetryPlayerAttach logged for waiting, and the last reason the
        /// backlog age was not enforced (ClientBacklogHeld); each logged on change.</summary>
        public volatile string? AttachWaitLogged;
        public volatile string? BacklogHoldLogged;

        /// <summary>T-0357: the link whose node last sent Detach for this session (see RetryPlayerAttach).</summary>
        public volatile NodeLink? AttachRetryDetachedBy;
        public readonly ulong ClientId;
        public ClientRoute? RegistryRoute;
        public readonly object RelayLock = new();
        public readonly SemaphoreSlim SwitchLock = new(1, 1);
        public readonly ManualResetEventSlim AttachCompleted = new(false);
        public readonly ManualResetEventSlim DetachCompleted = new(false);

        // 4 MB: a held client streams ~10-30 KB/s of input/position traffic, so the byte cap must
        // outlast any deliberate hold (pause, slow backend switch); the age bound is the wedge
        // detector, the byte cap only guards runaway memory.
        public readonly BoundedPacketQueue ClientBacklog = new(
            4 * 1024 * 1024,
            TimeSpan.FromSeconds(10)
        );

        // SE-1887: a node may send a client up to NodeLinkCreditBytes it has credit for, and the Gateway refills that
        // credit only as it forwards packets to the client, which it does not while a switch buffers them. So one link
        // can put a whole window into this backlog: the source's tail before it detaches, then the target's window
        // after its attach, and the source's again after a rollback re-attaches it. At 1 MiB a spawn preview switch
        // away from a station still streaming to the client overflowed it, and the forced reconnect broke the switch.
        public readonly BoundedPacketQueue ServerBacklog = new(
            ServerBacklogBytes,
            TimeSpan.MaxValue
        );
        public IPEndPoint BackendEndpoint;
        public ClientChannel? Client;

        /// <summary>#1221: Stopwatch timestamp since which <see cref="Client"/> has not been connected; 0 while it is.</summary>
        public long ClientGoneSince;

        /// <summary>
        /// T-0229: set by the external relay adapter. The routing fields below are mirrored into
        /// gateway-rs, which applies the per-packet rules; every change is pushed from here, so no
        /// write site can forget to. Null for the in-process relay.
        /// </summary>
        public Action<ClientSession>? RoutingChanged;

        /// <summary>
        /// T-0229: held while PushRouting snapshots the routing fields and sends them, so the
        /// SessionUpdates of one session reach gateway-rs in the order they were read. Without it
        /// the join thread's snapshot (not yet attached) could be sent after the attach-ack
        /// thread's (attached), and gateway-rs kept a stale "not attached" (relay bench, 300
        /// clients: 4 never forwarded and were force-reconnected when their backlog aged out).
        /// Taken only in PushRouting, around lock-free reads and the IPC send.
        /// </summary>
        public readonly object RoutingPushLock = new();

        /// <summary>gateway-rs's session number for this client (Docs/Gateway/RelayIpc.md); 0 in process.</summary>
        public ulong RelaySession;

        /// <summary>SE-2478: the region relay's IPC connection the join arrived on (<see cref="RelayContext.Connection"/>).</summary>
        public long RelayConnection;

        /// <summary>SE-2194: the relay that terminates this client (null: the main relay or the in-process one).</summary>
        public RelayContext? Relay;

        /// <summary>SE-2194: the region of the Gateway the client connected through, fixed for the session
        /// (Plan/MultiRegion.md §1). The balancer's region affinity reads it (§6.1).</summary>
        public string IngressRegion = GatewayOptions.HomeRegion;
        private NodeLink? _link,
            _attachedLink,
            _validationLink;
        private volatile bool _switchingBackend,
            _bufferServerPackets,
            _suppressJoinMessages;
        public NodeLink? Link
        {
            get => _link;
            set
            {
                if (!ReferenceEquals(_link, value))
                {
                    _link = value;
                    RoutingChanged?.Invoke(this);
                }
            }
        }
        public NodeLink? AttachedLink
        {
            get => _attachedLink;
            set
            {
                if (!ReferenceEquals(_attachedLink, value))
                {
                    _attachedLink = value;
                    RoutingChanged?.Invoke(this);
                }
            }
        }
        public NodeLink? AttachingLink;
        public NodeLink? DetachingLink;

        /// <summary>SE-2237: the link this session's CLIENT_CONNECTED was last replayed to (AttachBackend), which
        /// makes it a player there; null after an attach to another link.</summary>
        public NodeLink? ConnectReplayedOn;
        public GatewayPacket? ClientConnectedPacket;
        public (GuestHomeProbe Probe, Task<bool?> Result)? GuestHomeCheck;
        public long PlayerAccessDeadline;
        public volatile PlayerAccessLobby? AccessLobby;
        public long AccessBindingRevision;
        public volatile bool AccessAttachFailed;
        public long NextAccessCheck;

        /// <summary>T-0244: gateway-rs reported this session's CLIENT_CONNECTED (set on receipt, before
        /// the ordered worker gets to it). A Steam session without one is not a join.</summary>
        public volatile bool LoginPresented;

        /// <summary>Set once the perimeter admitted this client; null means not yet validated.</summary>
        public ClientCredential? Credential;
        public string? AssertedName;
        public string? AssertedServiceName;
        public volatile bool IsProfiling;
        public ulong TicketOwnerId;

        /// <summary>SE-1158: the DLC app ids Steam says the player has no license for; null without a Steam ticket.</summary>
        public uint[]? MissingDlcs;

        /// <summary>SE-1158: the skins the player's last inventory blob proved; null until a node asked.</summary>
        public volatile string[]? Skins;
        public readonly CancellationTokenSource SessionCancellation = new();
        public int AdmissionStarted;
        public int AttachRetryStarted;

        /// <summary>SE-2199: the latest link-loss hold of this session (HoldForLinkLoss).</summary>
        public int LinkLossHoldId;

        /// <summary>
        /// SE-2197/SE-2199: the session waits out a region host's link-loss window. A deliberate hold: the client's
        /// backlog does not age while it stands.
        /// </summary>
        public bool LinkLossHeld
        {
            get => Volatile.Read(ref _linkLossHeld);
            set
            {
                if (_linkLossHeld != value)
                {
                    Volatile.Write(ref _linkLossHeld, value);
                    RoutingChanged?.Invoke(this);
                }
            }
        }
        private bool _linkLossHeld;
        public volatile string AdmissionState = "WaitingForClient";
        public volatile string? AdmissionError;
        public PlayerReady? PlayerReady;
        public long BindingRevision;
        public long AttachingBindingRevision;
        public long AttachedBindingRevision;
        public long AttachingAdmissionGeneration;
        public long AttachingIdentityId;
        public long AttachedAdmissionGeneration;
        public long AttachedIdentityId;

        /// <summary>
        /// SE-2199: the link of the node that adopted the client while its switch is still open; cleared by the next
        /// switch. Guarded by RelayLock.
        /// </summary>
        public NodeLink? AdoptedLink;
        public bool SwitchingBackend
        {
            get => _switchingBackend;
            set
            {
                if (_switchingBackend != value)
                {
                    _switchingBackend = value;
                    RoutingChanged?.Invoke(this);
                }
            }
        }
        public bool BufferServerPackets
        {
            get => _bufferServerPackets;
            set
            {
                if (_bufferServerPackets != value)
                {
                    _bufferServerPackets = value;
                    RoutingChanged?.Invoke(this);
                }
            }
        }
        public volatile bool TypeTableSent;
        public bool SuppressJoinMessages
        {
            get => _suppressJoinMessages;
            set
            {
                if (_suppressJoinMessages != value)
                {
                    _suppressJoinMessages = value;
                    RoutingChanged?.Invoke(this);
                }
            }
        }

        /// <summary>Set on the client's CLIENT_READY: the world is loaded and the join sequence fully
        /// consumed. Client-bearing handovers are refused until then - a backend switch suppresses
        /// join messages, and a still-joining client starves on that suppression.</summary>
        public volatile bool WorldReady;

        /// <summary>When CLIENT_READY arrived (set just before <see cref="WorldReady"/>).</summary>
        public DateTimeOffset WorldReadyAt;
        public volatile bool RegistryRouteValidated;

        /// <summary>T-0237: why a Steam session was accepted without a route (the registry said "come back
        /// shortly"); admission resolves it again before attaching. See ResolveDeferredSteamRoute.</summary>
        public volatile string? RouteDeferred;
        public int RouteWaitStarted;
        public DateTimeOffset ConnectedAt = DateTimeOffset.UtcNow;
        public DateTimeOffset LastClientActivity = DateTimeOffset.UtcNow;
        public DateTimeOffset LastNodeActivity = DateTimeOffset.UtcNow;
        public string? DisconnectReason;
        public long DuplicateServerData;
        public DateTimeOffset? ReliableBacklogStarted;
        public int WithheldCreditBytes;
        public NodeLink? ValidationLink
        {
            get => _validationLink;
            set
            {
                if (!ReferenceEquals(_validationLink, value))
                {
                    _validationLink = value;
                    RoutingChanged?.Invoke(this);
                }
            }
        }
        public bool TargetServerPacketSeen;
        public TaskCompletionSource TargetReady = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public ClientSession(
            ulong clientId,
            IPEndPoint backendEndpoint,
            ClientRoute? registryRoute = null
        )
        {
            ClientId = clientId;
            BackendEndpoint = backendEndpoint;
            RegistryRoute = registryRoute;
        }
    }

    /// <summary>The credit a node gets for a client on each attach: how much it may send before the Gateway forwards any.</summary>
    internal const int NodeLinkCreditBytes = 4 * 1024 * 1024;

    /// <summary>What a switch may buffer for a client from its nodes; see ClientSession.ServerBacklog.</summary>
    internal const int ServerBacklogBytes = 3 * NodeLinkCreditBytes;

    internal sealed class BoundedPacketQueue
    {
        private readonly Queue<GatewayPacket> _packets = new();
        private readonly int _maximumBytes;
        private readonly TimeSpan _maximumAge;
        private int _bytes;
        private long _started;

        public BoundedPacketQueue(int maximumBytes, TimeSpan maximumAge)
        {
            _maximumBytes = maximumBytes;
            _maximumAge = maximumAge;
        }

        public void RefreshAge()
        {
            lock (_packets)
                _started = Stopwatch.GetTimestamp();
        }

        public string Describe()
        {
            lock (_packets)
                return $"bytes={_bytes}/{_maximumBytes} packets={_packets.Count} "
                    + $"ageMs={(_packets.Count == 0 ? 0 : (long)Stopwatch.GetElapsedTime(_started).TotalMilliseconds)}";
        }

        public bool TryEnqueue(GatewayPacket packet)
        {
            lock (_packets)
            {
                int size = packet.Payload.Length + 2;
                long now = Stopwatch.GetTimestamp();
                if (
                    _bytes + size > _maximumBytes
                    || _packets.Count != 0 && Stopwatch.GetElapsedTime(_started, now) > _maximumAge
                )
                    return false;
                if (_packets.Count == 0)
                    _started = now;
                _packets.Enqueue(packet);
                _bytes += size;
                return true;
            }
        }

        public bool TryDequeue(out GatewayPacket? packet)
        {
            lock (_packets)
            {
                if (!_packets.TryDequeue(out packet))
                    return false;
                _bytes -= packet.Payload.Length + 2;
                return true;
            }
        }

        public bool IsExpired(long now)
        {
            lock (_packets)
                return _packets.Count != 0 && Stopwatch.GetElapsedTime(_started, now) > _maximumAge;
        }

        public int Count
        {
            get
            {
                lock (_packets)
                    return _packets.Count;
            }
        }
        public int Bytes
        {
            get
            {
                lock (_packets)
                    return _bytes;
            }
        }
    }

    private sealed record HandoverPause(string TransferId, ulong Partition, ClientSession? Session)
    {
        public readonly TaskCompletionSource Release = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
    }

    private sealed record DisconnectEvent(ulong Client, DateTimeOffset Timestamp, string Reason);

    private sealed class NodeLink
    {
        public readonly IPEndPoint Endpoint;
        public readonly object Sync = new();
        public readonly ManualResetEventSlim Connected = new(false);
        public readonly ConcurrentDictionary<ulong, ClientSession> Clients = new();
        public NetPeer? Peer;

        /// <summary>T-0229: an external relay (gateway-rs) owns this link; its state arrives as LinkState events.</summary>
        public readonly bool External;
        public RelayIpcServer? Relay;

        /// <summary>SE-2194: the relay that carries a client's frames on this node (its session's relay).</summary>
        public Func<ulong, RelayIpcServer?>? RelayFor;
        public volatile bool ExternalConnected;

        /// <summary>The link can carry frames now: the LiteNetLib peer is connected, or gateway-rs says its link is.</summary>
        public bool IsConnected =>
            External ? ExternalConnected : Peer?.ConnectionState == ConnectionState.Connected;
        public DateTimeOffset ConnectedAt;
        public DateTimeOffset LastActivity;
        public DateTimeOffset? DisconnectedAt;
        public string? LastDisconnectReason;

        public NodeLink(IPEndPoint endpoint, bool external = false)
        {
            Endpoint = endpoint;
            External = external;
        }
    }

    private sealed record LineageRequest(
        string OpId,
        LineageKind Kind,
        PartitionVersion[] Inputs,
        PartitionVersion[] Outputs,
        Dictionary<ulong, long[]>? Members,
        long ClusterTime
    );

    private sealed record TopologyRequest(
        string OpId,
        LineageKind Kind,
        string Node,
        long Epoch,
        PartitionVersion[] Inputs,
        ulong[] OutputIds,
        Dictionary<ulong, long[]>? Members,
        long ClusterTime,
        Dictionary<ulong, long[]>? Seated = null
    );

    private sealed record SnapshotRequest(
        string SnapshotId,
        SnapshotKind Kind,
        long ClusterTime,
        SaveId[] PartitionRefs,
        string[] Dirty,
        GlobalSaveId? GlobalRef = null,
        VoxelRef[]? VoxelRefs = null
    );

    private sealed record HandoverRequest(
        string Id,
        ulong Partition,
        string SourceNode,
        long SourceEpoch,
        long SourceGeneration,
        string TargetNode,
        long TargetEpoch
    );

    private sealed record HeartbeatRequest(
        string Node,
        long Epoch,
        PartitionVersion[] Ownerships,
        ClientPartitionReport[]? ClientPartitions,
        double LocalSendMilliseconds,
        long? SimulationFrame,
        SaveFailureReport? SaveFailure,
        double? AuthorityMilliseconds,
        long? RecoveryCapacity = null,
        ulong[]? Quarantined = null,
        long? ProjectedLoad = null,
        long? LoadCapacity = null,
        long? RecoveryLoadsPending = null,
        HitchReport[]? Hitches = null,
        long? ConfigRevision = null,
        bool? Serving = null,
        string? DeploymentRevision = null,
        bool ConfigurationVerified = false,
        string? ConfigurationFailure = null,
        bool Liveness = false,
        Dictionary<ulong, RemoteUseReport>? RemoteUsers = null,
        AccountingClockSample? AccountingClock = null,
        string? ServerData = null,
        AccessLobbyReport? AccessLobby = null,
        LobbySpawnReport? LobbySpawn = null,
        ulong[]? RecoveryClaimsLoading = null,
        // SE-2326: the node's voxel replica is behind the World Authority (VoxelJournalService.Behind).
        bool? VoxelBehind = null,
        string? MaintenanceId = null,
        long MaintenancePulse = 0,
        // SE-2850: the units the node holds anything of (UnitOwnership.cs).
        UnitReport[]? Units = null,
        // SE-2940: the bodies the node holds, and its online players without one (CharacterUnits.cs).
        CharacterUnitReport[]? Characters = null
    );

    /// <summary>A game-thread frame over the node's hitch threshold, with the handover phase that held it (§3).</summary>
    private sealed record HitchReport(
        DateTime Utc,
        double Ms,
        string Phase,
        string? TransferId,
        ulong Partition,
        double PhaseMs
    );

    private sealed record AccountingClockRequest(
        string Node,
        long Epoch,
        AccountingClockSample Sample
    );

    private sealed record HeartbeatResponse(
        string Node,
        long Epoch,
        string Endpoint,
        DateTimeOffset Registered,
        NodeState State,
        DateTimeOffset LeaseExpires,
        DateTimeOffset? ForceDrainAt,
        NodeRole Role,
        long AuthorityGeneration,
        long WorldAuthorityGeneration,
        PartitionVersion[] Ownerships,
        double LocalSendMilliseconds,
        double GatewayMilliseconds,
        double? AuthorityMilliseconds,
        long HandoverConfigRevision = 0,
        bool ClusterDraining = false,
        bool TopologyTransfer = true,
        AccountingClockSample? AccountingClock = null,
        bool ServerDataWanted = false,
        CometWorks.ClusterGateway.AdminContract.V1.LobbyAnchor? Lobby = null,
        // SE-2413: the dedicated lobby partition (lobby mode), or 0. Its offline offer is refused, so the node's offline
        // sweep leaves it alone instead of freezing it and saving a Final every offline.retrySeconds.
        ulong LobbyPartition = 0,
        // SE-2096: a World Authority swap freezes the global commands: a node holds its pending ones. WaSwap tells
        // the World Authority a swap closed it, so it exits once its Final is registered.
        bool GlobalFreeze = false,
        bool WaSwap = false,
        // SE-2104: this Gateway process. A node that sees another one while frozen sends its unanswered commands again.
        string? GatewayInstance = null,
        // SE-2197: how long the node keeps the clients of a lost link to another host (0: not at all).
        double LinkLossHoldSeconds = 0,
        // The node's region host window, 0 on the main host: a region host's nodes cap their voxel journal fetches
        // (SE-2326), and the World Authority keeps their online players that long (SE-2310).
        double RegionHostHoldSeconds = 0,
        // SE-2326: the region host's nodes catching up their voxel journal (at least 1); they split its fetch budget.
        int RegionFetchShare = 1,
        // SE-2340: the lease the node holds from this answer on (GatewayRegistry.LeaseGuarantee); it holds its
        // simulation shortly before that runs out without another answer. A node never sees it from an older Gateway.
        long? LeaseMilliseconds = null,
        string? MaintenanceId = null,
        // SE-2850: decisions, grants and probes for the node's units; null when there are none.
        UnitMessage[]? Units = null
    );

    /// <summary>SE-2326: the last voxel replica state each node reported (VoxelBehind in its heartbeat).</summary>
    private readonly ConcurrentDictionary<string, bool> _voxelBehind = new(StringComparer.Ordinal);

    /// <summary>
    /// SE-2326: how many active nodes on <paramref name="host"/> report their voxel replica behind, at least 1. A region
    /// host's journal budget (voxel.regionFetchBytesPerSecond) is split among them, so a node that starts alone gets
    /// all of it and the link carries the budget however many start at once.
    /// </summary>
    internal static int RegionFetchShare(
        IEnumerable<NodeRegistration> nodes,
        IReadOnlyDictionary<string, bool> behind,
        string? host
    ) =>
        host == null
            ? 1
            : Math.Max(
                1,
                nodes.Count(x =>
                    x.State == NodeState.Active
                    && string.Equals(x.Host, host, StringComparison.OrdinalIgnoreCase)
                    && behind.GetValueOrDefault(x.Node)
                )
            );

    // SE-1076: ServerDataWanted asks the node for MyCachedServerItem.GetServerData() in its next heartbeat's ServerData
    // (base64), which the Steam frontend publishes as the "sc" rules of the server details. A node without the field
    // never sends it; a registry without it never asks.
    // T-0339 (design C): TopologyTransfer tells the node this registry applies a transfer (GatewayRegistry.IsTransfer); a
    // registry without the field is one that refuses it, and the node then makes the split and the merge instead.
    // SE-2412: DirectedOnly asks for the node's directed offline loads alone (its voxel replica is behind).
    private sealed record RecoveryRequest(
        string Node,
        long Epoch,
        ulong[] Partitions,
        bool DirectedOnly = false
    );

    private sealed record NodeSlotRequest(
        string SlotKey,
        string Host,
        NodeRole Role,
        NodeDesiredState Desired
    );

    private sealed record ExecutorHeartbeatRequest(
        string Executor,
        SpawnObservation[] Observations
    );

    private sealed record GlobalEnvelope(
        string Kind,
        long Generation,
        string Subsystem,
        long Sequence,
        string Origin,
        string? Target,
        string Payload,
        Guid OperationId = default
    );

    private sealed record GlobalCommandResult(bool Success, string Payload, string Error);

    private sealed record RespawnSwitchRequest(
        Guid OperationId,
        ulong UserId,
        int SerialId,
        long IdentityId,
        long RespawnEntityId,
        long GridEntityId,
        string Origin,
        ulong PartitionId,
        long Generation,
        bool JoinGame,
        string? ModelName,
        uint PackedColor,
        string? ClientState,
        string? RespawnShipId = null,
        bool NewIdentity = false,
        bool Preview = false
    );

    private sealed record RespawnExecutionResult(bool Ready, bool Success, long ControlledEntityId);

    private sealed record PendingGatewayCommand(
        long Generation,
        string Subsystem,
        Guid OperationId,
        TaskCompletionSource<string> Completion
    );

    private sealed record PlayerBindingRequest(
        string ServiceName,
        ulong UserId,
        ulong OwnerId,
        int SerialId,
        string Name,
        bool IsAdmin,
        long ExpectedIdentityId = 0
    );

    /// <summary>What the perimeter validated about a client (Security.md §3.5 identity trust chain).</summary>
    internal sealed record ClientCredential(
        string ServiceName,
        ulong UserId,
        ulong OwnerId,
        string Name,
        bool IsAdmin
    );

    /// <summary>ServiceName of a client admitted through Direct Transport, with no Steam identity.</summary>
    internal const string DirectTransportService = "DirectTransport";

    private sealed record IdentityAuthorityEntry(
        long IdentityId,
        string Name,
        string? Model,
        bool HasColor,
        float ColorX,
        float ColorY,
        float ColorZ,
        bool IsNpc
    );

    private sealed record PlayerBindingEntry(ulong UserId, int SerialId, long IdentityId);

    private sealed record IdentityAuthoritySnapshot(
        IdentityAuthorityEntry[] Identities,
        PlayerBindingEntry[] Bindings
    );

    /// <summary>The World Authority's player binding. The Gateway adds what Steam says the player owns (SE-1158) when it attaches them.</summary>
    private sealed record PlayerReady(
        long AuthorityGeneration,
        string ServiceName,
        ulong UserId,
        ulong OwnerId,
        int SerialId,
        bool IsAdmin,
        IdentityAuthorityEntry Identity,
        uint[]? MissingDlcs = null,
        string[]? Skins = null,
        PlayerAccessLobby? AccessLobby = null
    );

    private sealed record PlayerAccessLobby(
        long GridId,
        double X,
        double Y,
        double Z,
        bool AwaitExistingCharacter,
        long MoveRevision = 0
    );

    /// <summary>The attach binding a node gets: the player binding with the Steam ownership of SE-1158.</summary>
    private static byte[] AttachBinding(ClientSession session) =>
        session.PlayerReady == null
            ? []
            : JsonSerializer.SerializeToUtf8Bytes(
                session.PlayerReady with
                {
                    MissingDlcs = session.MissingDlcs,
                    Skins = session.Skins,
                    AccessLobby =
                        session.AccessLobby is { AwaitExistingCharacter: false } lobby
                        && session.SwitchingBackend
                            ? lobby with
                            {
                                AwaitExistingCharacter = true,
                            }
                            : session.AccessLobby,
                }
            );
}
