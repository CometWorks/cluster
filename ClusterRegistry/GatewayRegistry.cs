using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

internal sealed partial class GatewayRegistry : IDisposable
{
    // SE-2013: 45 s, was 15 s. A World Authority's startup frames reached 11 s on live and passed 15 s on a slower
    // host (journal catch-up plus a heap dump), and the Closed WA took the whole cluster down with it.
    private static readonly TimeSpan SimulationStallDrain = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan SimulationStallKill = TimeSpan.FromSeconds(90);

    // The stall budget while a node reports loads in flight (RecoveryLoadsPending, the voxel journal
    // applies since SE-2946) - a load can freeze its game thread legitimately. Kill is the hard cap that
    // still reaps a genuinely hung loader. SE-3181: also until a node has made a step since it serves (Stepped).
    private static readonly TimeSpan SimulationStallRecoveryDrain = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SimulationStallRecoveryKill = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan ExecutorSilence = TimeSpan.FromSeconds(60);

    // Five of the World Authority's one-minute periodic saves.
    private static readonly TimeSpan GlobalSaveStale = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SpawnFailureWindow = TimeSpan.FromMinutes(10);
    private const uint Magic = 0x31524743; // CGR1 - raw JSON payload (pre-2026-08-19)

    /// <summary>
    /// CGR2: the payload is DEFLATE-compressed JSON. The registry is highly repetitive JSON -
    /// w18's 16.24 MB final state compresses to 1.22 MB, 13.4x - and it was being written in
    /// full on every mutation, so compressing it is the single largest reduction available on
    /// the write path (Docs/StateDurability.md). Both magics are accepted on read, so a
    /// registry written by an older build still loads.
    /// </summary>
    private const uint MagicCompressed = 0x32524743; // CGR2
    private const int HeaderSize = 12;

    /// <summary>
    /// Serialises the state STRAIGHT INTO the compressor and returns only the compressed bytes.
    ///
    /// Streaming rather than serialise-then-compress is deliberate (Viktor, 2026-08-19): the old
    /// order built the entire 16 MB JSON document as one byte[] on the large object heap, handed
    /// it to the compressor, and produced a second buffer - two LOH allocations per flush and a
    /// 16 MB working set that no CPU cache can hold. Utf8JsonWriter instead fills a small
    /// internal buffer (16 KB, the framework default - the same order as the ~4 KB Viktor asked
    /// for, and comfortably inside L1) and flushes it into the DeflateStream as it goes, so the
    /// hot loop stays in cache and only the ~1.2 MB compressed result is ever materialised.
    ///
    /// It cannot stream all the way to the file: the record header carries the length and CRC of
    /// the stored bytes, both of which are only known once compression has finished. Buffering
    /// 1.2 MB to learn them is the cheap half of the old cost.
    ///
    /// Optimal is .NET's nearest equivalent to `gzip -6`, which is what Viktor asked for
    /// ("relatively quick but still reasonably effective, similar to gzip -5"). Measured on
    /// w18's 16.24 MB final registry: Fastest gives 1.68 MB in 38 ms, Optimal 1.22 MB in 107 ms,
    /// SmallestSize spends seconds for a few more percent. At one flush a minute the extra 70 ms
    /// is free, and the smaller file is written, fsynced and read back on every boot.
    /// </summary>
    private byte[] SerializeCompressed()
    {
        using var buffer = new MemoryStream(1 << 20);
        using (var deflate = new DeflateStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
        using (
            var writer = new Utf8JsonWriter(
                deflate,
                new JsonWriterOptions { SkipValidation = true }
            )
        )
            JsonSerializer.Serialize(writer, _state);
        return buffer.ToArray();
    }

    private static byte[] Decompress(byte[] stored)
    {
        using var input = new MemoryStream(stored);
        using var deflate = new DeflateStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream(stored.Length * 8);
        deflate.CopyTo(output);
        return output.ToArray();
    }

    // Every WAL record is a FULL state snapshot, so everything before the last record is dead
    // weight; once the log outgrows this cap the snapshot supersedes it and the WAL restarts
    // empty. Overridable from the constructor so the self-test can trigger the roll-over with
    // a tiny cap.
    private readonly long _checkpointWalBytes;
    private readonly object _lock = new();

    // Lock-occupancy sampler (w19, 2026-08-20). Handover p50 tripled while the
    // workload did not: partition size flat, node PCU flat, handover volume
    // flat, handover concurrency 0.0-0.3, node RPCs flat at 24 ms, hosts idle.
    // What DID change is that no registry call - not even a 4 KB one - could be
    // served in under ~250 ms, over 24 probes. That is a FLOOR, not a median, so
    // the lock is occupied near-continuously; but an external probe cannot say
    // by whom or for how long at a stretch.
    //
    // This measures it from inside, without touching a single lock site: a
    // background thread polls Monitor.TryEnter(0) and reports the fraction of
    // samples that found the lock already held, plus the longest unbroken run of
    // held samples (a lower bound on one hold). Costs one uncontended TryEnter
    // per interval and never blocks - TryEnter(0) returns immediately - so it
    // cannot itself become the contention it is measuring.
    //
    // Off unless CLUSTER_LOCK_SAMPLE_MS is set, so it ships dark and is armed
    // deliberately.
    private void StartLockSampler()
    {
        if (
            !int.TryParse(
                Environment.GetEnvironmentVariable("CLUSTER_LOCK_SAMPLE_MS"),
                out int periodMs
            )
            || periodMs <= 0
        )
            return;
        Thread sampler = new(() =>
        {
            int held = 0,
                total = 0,
                run = 0,
                longestRun = 0;
            DateTimeOffset nextReport = _clock().AddMinutes(1);
            while (true)
            {
                bool taken = false;
                try
                {
                    Monitor.TryEnter(_lock, 0, ref taken);
                }
                finally
                {
                    if (taken)
                        Monitor.Exit(_lock);
                }
                total++;
                if (taken)
                {
                    run = 0;
                }
                else
                {
                    held++;
                    run++;
                    if (run > longestRun)
                        longestRun = run;
                }
                if (_clock() >= nextReport)
                {
                    Console.WriteLine(
                        $"registry lock: held on {held}/{total} samples "
                            + $"({(total == 0 ? 0 : 100.0 * held / total):F1}%), longest unbroken "
                            + $"run {longestRun} samples (>= {longestRun * periodMs} ms), "
                            + $"sample period {periodMs} ms"
                    );
                    held = total = run = longestRun = 0;
                    nextReport = _clock().AddMinutes(1);
                }
                Thread.Sleep(periodMs);
            }
        })
        {
            IsBackground = true,
            Name = "registry-lock-sampler",
        };
        sampler.Start();
    }

    private readonly string _snapshotPath;
    private readonly string _walPath;
    private readonly Func<DateTimeOffset> _clock;

    /// <summary>SE-2663: when this Registry loaded its state; a region host's start grace counts from here.</summary>
    private readonly DateTimeOffset _loadedAt;
    private readonly TimeSpan _leaseTtl;

    /// <summary>The node lease time to live.</summary>
    public TimeSpan LeaseTtl => _leaseTtl;
    private readonly NodeAdmission _admission;

    // T-0227: the durable store (registry.db). registry.json / registry.wal are read only to migrate.
    private readonly RegistryStore _store;

    // Lease renewals no longer spend a WAL record each, so recovered lease timestamps are stale
    // by design. Consumers that read leases as a SAFETY signal (voxel truncation watermarks,
    // client routing) correctly see them as expired after a restart; only the FENCING sweep must
    // wait one TTL from boot so every live node gets to renew before it can be declared dead.
    private readonly DateTimeOffset _expiryHoldUntil;

    // SE-892: the global save of the clean stop this process consumed at a warm start. Not persisted on purpose.
    private GlobalSaveId? _startedFromGlobal;
    private RegistryState _state;
    private long _records;
    private bool _dirty;
    private Exception? _persistenceFailure;

    internal bool PersistenceFailed => Volatile.Read(ref _persistenceFailure) is not null;

    internal void EnsurePersistenceHealthy()
    {
        if (_persistenceFailure is not null)
            throw new IOException(
                "Registry persistence failed; restart and recover before serving requests.",
                _persistenceFailure
            );
    }

    private DateTimeOffset _flushDue = DateTimeOffset.MaxValue;

    /// <summary>
    /// How long a mutation may sit in memory before it reaches the disk
    /// (Docs/StateDurability.md, Viktor 2026-08-19). Every mutation used to serialise the
    /// WHOLE registry and fsync it, inside the global lock: 99 MB/s and ~8.5 TB/day on w18,
    /// climbing with state size, and blocking every handover behind each fsync. Losing up to
    /// this much state on an unclean stop is an accepted trade; the explicit commit points
    /// (clean shutdown, operator checkpoint) still flush immediately.
    /// </summary>
    public static readonly TimeSpan PersistInterval = TimeSpan.FromSeconds(
        double.TryParse(
            Environment.GetEnvironmentVariable("CLUSTER_PERSIST_INTERVAL_SECONDS"),
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out double seconds
        )
        && seconds >= 0
            ? seconds
            : 60
    );

    /// <summary>
    /// Optional ordered event sink (Orchestration.md §12): phase changes, node lifecycle
    /// transitions, and alarms as they commit. Set after construction by the Gateway; invoked
    /// inside the registry lock, so the sink must only append, never call back in.
    /// </summary>
    public Action<string, string?, IReadOnlyDictionary<string, string>?>? EventSink;

    private void Emit(
        string type,
        string? target = null,
        IReadOnlyDictionary<string, string>? data = null
    ) => EventSink?.Invoke(type, target, data);

    public GatewayRegistry(
        string directory,
        NodeAdmission admission,
        Func<DateTimeOffset>? clock = null,
        TimeSpan? leaseTtl = null,
        long checkpointWalBytes = 16 << 20,
        ManagedDeployment? managedDeployment = null,
        string? gatewayHost = null
    )
    {
        _admission = admission;
        // T-0340: known before the load, whose re-key maps a holder without a host to the gateway host.
        GatewayHost = gatewayHost;
        RunRoot =
            Path.GetDirectoryName(Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar))
            ?? Path.GetFullPath(directory);
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _loadedAt = _clock();
        _checkpointWalBytes = checkpointWalBytes;
        _leaseTtl = leaseTtl ?? TimeSpan.FromSeconds(10);
        if (_leaseTtl <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(leaseTtl));
        Directory.CreateDirectory(directory);
        _snapshotPath = Path.Combine(directory, "registry.json");
        _walPath = Path.Combine(directory, "registry.wal");
        CheckProvenance(directory, admission);
        _store = new RegistryStore(directory, typeof(RegistryState)) { Written = LeaveStoredTexts };
        bool migrate = false;
        try
        {
            if (_store.HasState())
            {
                _state = _store.Load<RegistryState>();
                if (_state.UnitFormat > UnitFormatKnown)
                    throw new InvalidOperationException(
                        $"The registry is in unit format {_state.UnitFormat}; this build knows up to {UnitFormatKnown}"
                    );
            }
            else
            {
                // First start on this build over an old-format registry (or a fresh one): the legacy
                // snapshot + WAL are replayed exactly as before, then written to the store in full.
                _state = File.Exists(_snapshotPath)
                    ? ReadSnapshot(_snapshotPath)
                    : new RegistryState();
                RecoverWal();
                migrate = File.Exists(_snapshotPath) || File.Exists(_walPath);
            }
            bool formatRaised = RequireUnitFormat(directory);
            NormalizeState();
            // SE-3005: from here until the start has read the clean shutdown marker, no change that makes a warm
            // stop look dirty is persisted (RequireMarkerStillWarm).
            _markerWarmAtLoad = IsWarmShutdown(_state.CleanShutdown);
            _startReadsMarker = true;
            _store.Attach(_state);
            if (migrate)
                MigrateLegacyFiles();
            else if (formatRaised)
            {
                Persist();
                FlushState();
            }
            RekeyCatalogueToHostStore();
        }
        catch
        {
            _store.Dispose();
            throw;
        }
        if (managedDeployment is not null)
        {
            try
            {
                InitializeManagedDeployment(managedDeployment, directory);
            }
            catch
            {
                _store.Dispose();
                throw;
            }
        }
        else if (_state.ManagedDeployment is not null)
        {
            _store.Dispose();
            throw new InvalidDataException(
                "A managed Registry requires its deployment manifest and start generation."
            );
        }
        else
        {
            bool consumedCleanShutdown = _state.CleanShutdown != null;
            // SE-2354: still Bootstrapping after a warm start means no node has registered since (a registration ends
            // Bootstrapping and is a commit point). A restart then repeats that start instead of turning it into a
            // Recovery start. Like a managed respawn it does not vouch for the global save (_startedFromGlobal).
            bool replay =
                !consumedCleanShutdown
                && _state.Phase == ClusterPhase.Bootstrapping
                && _state.Startup == StartupKind.Warm;
            if (!replay)
            {
                _state.Startup = IsWarmShutdown(_state.CleanShutdown)
                    ? StartupKind.Warm
                    : StartupKind.Recovery;
                // SE-2943 (ClusterPhases F4): a start that consumes no marker (after a kill, a SIGTERM or a swap) keeps
                // the one the last start consumed, as a managed respawn does: its manifest keeps the unit saves no node
                // touched since standing for the next stop.
                if (consumedCleanShutdown)
                    _state.LastShutdown = _state.CleanShutdown;
                if (_state.Startup == StartupKind.Warm)
                    _startedFromGlobal = _state.LastShutdown?.GlobalRef;
            }
            _state.CleanShutdown = null;
            _state.ShutdownStarted = null;
            _state.ShutdownNodes.Clear();
            _state.Phase = ClusterPhase.Bootstrapping;
            if (consumedCleanShutdown)
            {
                Persist();
                FlushState();
            }
        }
        _startReadsMarker = false;
        try
        {
            // SE-3005: only once the start has read the clean shutdown marker. The marker names every unit, and a
            // unit ended before the warm-start check made a clean stop look dirty: a managed generation was refused
            // on every start. A marker still standing (a restart of a Down cluster in the same generation) waits for
            // the start that consumes it.
            if (_state.CleanShutdown == null && EndEmptyOfflineUnits())
            {
                Persist();
                FlushState();
            }
            ReclaimNetworkIdBlocksAtColdStart();
        }
        catch
        {
            _store.Dispose();
            throw;
        }
        // Viktor 2026-09-23: at cluster start the replayed state is folded into the database file
        // and the log truncated, like a database checkpoint.
        _store.Checkpoint();
        // Only a boot that recovered registrations has stale timestamps to shield; a fresh
        // registry fences on the normal schedule from the first registration on.
        _expiryHoldUntil = _state.Nodes.Count != 0 ? _clock() + _leaseTtl : DateTimeOffset.MinValue;
        StartLockSampler();
    }

    public bool AdmissionOpen
    {
        get
        {
            lock (_lock)
                return _persistenceFailure is null
                    && (
                        _state.ManagedDeployment is null
                            ? _state.Phase is not (ClusterPhase.Draining or ClusterPhase.Down)
                            : (_state.Phase is ClusterPhase.Serving or ClusterPhase.Degraded)
                                && _state.Nodes.Values.Any(n =>
                                    n.Role == NodeRole.WA && n.Serving && ManagedNodeReady(n)
                                )
                                && _state.Nodes.Values.Any(n =>
                                    n.Role == NodeRole.Regular && n.Serving && ManagedNodeReady(n)
                                )
                    );
        }
    }

    internal sealed record ProvenanceStamp(
        string ClusterId,
        string WorldId,
        Guid Instance,
        Guid? PreviousInstance,
        bool PreviousShutdownClean,
        DateTimeOffset Created
    );

    /// <summary>
    /// SE-2946: no partition is ever recovered. The route stays for nodes before SE-2946, which still ask: an empty
    /// answer, not a 409 (that fences the node).
    /// </summary>
    public RecoveryClaim[] ClaimRecoveries(
        string node,
        long epoch,
        ulong[] partitions,
        bool directedOnly = false
    )
    {
        lock (_lock)
        {
            RequireRegularActiveNode(node, epoch);
            return [];
        }
    }

    /// <summary>
    /// SE-2946: this build runs units only. A registry before unit format 2 that still holds a partition row, a
    /// partition save or an offline partition is refused, with the conversion to run; one that holds none of them (a
    /// fresh registry, or one with units only) is format 2 from here on.
    /// </summary>
    private bool RequireUnitFormat(string directory)
    {
        if (_state.UnitFormat >= UnitFormatKnown)
            return false;
        if (
            _state.Partitions.Count != 0
            || _state.Saves.Count != 0
            || _state.OfflinePartitions.Count != 0
        )
            throw new InvalidOperationException(
                $"The registry in {directory} is in unit format {_state.UnitFormat} and still holds partitions "
                    + $"({_state.Partitions.Count} rows, {_state.Saves.Count} saves, {_state.OfflinePartitions.Count} offline): "
                    + "this build runs units only. Stop the cluster cleanly and convert it first: "
                    + "--convert-units plan REGISTRY_DIR PLAN_JSON, MagnetarWorld to-units, --convert-units apply REGISTRY_DIR OUTPUT_DIR"
            );
        _state.UnitFormat = UnitFormatKnown;
        return true;
    }

    private void CheckProvenance(string directory, NodeAdmission admission)
    {
        string path = Path.Combine(directory, "provenance.json");
        ProvenanceStamp? previous = null;
        if (File.Exists(path))
        {
            try
            {
                previous = JsonSerializer.Deserialize<ProvenanceStamp>(File.ReadAllBytes(path));
            }
            catch (JsonException)
            { /* an unreadable stamp cannot veto; the fresh stamp below replaces it */
            }
            if (
                previous != null
                && (
                    previous.ClusterId != admission.ClusterId
                    || previous.WorldId != admission.WorldId
                )
            )
                throw new InvalidOperationException(
                    $"Registry run root '{directory}' belongs to cluster '{previous.ClusterId}' world '{previous.WorldId}'"
                        + $" (stamped {previous.Created:u}), but this start is configured for cluster '{admission.ClusterId}'"
                        + $" world '{admission.WorldId}'. Refusing the launch before any node spawns. Either wipe the run root"
                        + " (fresh start) or start the recorded instance with its own world configuration (warm/recovery start)."
                );
        }
        bool cleanShutdown = false;
        if (RegistryStore.Exists(directory))
        {
            // Boot lineage only - the authoritative warm/recovery decision still comes from the
            // recovered state's clean-shutdown marker after the load.
            try
            {
                byte[]? marker = RegistryStore.PeekState(
                    directory,
                    nameof(RegistryState.CleanShutdown)
                );
                cleanShutdown =
                    marker != null && JsonSerializer.Deserialize<ShutdownMarker?>(marker) != null;
            }
            catch (Exception) { }
        }
        else if (File.Exists(_snapshotPath) || File.Exists(_walPath))
        {
            try
            {
                RegistryState peek = File.Exists(_snapshotPath)
                    ? ReadSnapshot(_snapshotPath)
                    : new RegistryState();
                cleanShutdown = peek.CleanShutdown != null;
            }
            catch (Exception) { }
        }
        var stamp = new ProvenanceStamp(
            admission.ClusterId,
            admission.WorldId,
            Guid.NewGuid(),
            previous?.Instance,
            cleanShutdown,
            DateTimeOffset.UtcNow
        );
        File.WriteAllBytes(
            path,
            JsonSerializer.SerializeToUtf8Bytes(
                stamp,
                new JsonSerializerOptions { WriteIndented = true }
            )
        );
    }

    // TestPlan §1.4 "Registration rejection" injector: the registry ANSWERS this node's requests with
    // definitive 409-class refusals, deterministically, so P3-REC-01 needs no stale state to reproduce
    // the fenced/rejected condition. Armed only through the --direct-gated /debug/reject-node route.
    private readonly HashSet<string> _testRejectedNodes = new();

    public void SetTestRejection(string node, bool rejected)
    {
        lock (_lock)
        {
            if (rejected)
                _testRejectedNodes.Add(node);
            else
                _testRejectedNodes.Remove(node);
        }
        Console.WriteLine($"debug reject-node {(rejected ? "armed" : "cleared")} node={node}");
    }

    private void RequireNotTestRejected(string node)
    {
        if (_testRejectedNodes.Contains(node))
            throw new RegistryConflictException(
                $"Node '{node}' registration is rejected (debug reject-node hook)"
            );
    }

    /// <summary>The checks a join request passes before it may register, also as a standby World Authority:
    /// the managed inventory, an open admission, the token, hashes and contract, and a reachable endpoint.</summary>
    private void RequireAdmissible(NodeJoinRequest request)
    {
        if (
            _state.ManagedDeployment is { } deployment
            && !deployment.Slots.Any(slot =>
                slot.Node == request.Node
                && slot.Endpoint == request.Endpoint
                && slot.Role == request.Role
            )
        )
            throw new RegistryConflictException(
                "Node is outside the managed deployment inventory."
            );
        if (_state.Phase is ClusterPhase.Draining or ClusterPhase.Down)
            throw new RegistryConflictException("Cluster admission is closed");
        // SE-2095: during a roll the candidate's nodes carry its revision as their config hash. SE-2097: not once the
        // round rolled back; and after a confirm the deployment's revision is no longer the Gateway's own.
        _admission.Validate(
            request,
            _state.ManagedRoll is { State: not Admin.RollState.RolledBack } roll
                ? roll.Candidate
                : null,
            _state.ManagedDeployment?.Revision,
            // SE-2104: after a confirmed Gateway-only swap the nodes still run the revision before it.
            _state.ManagedRoll
                is { State: Admin.RollState.Confirmed, GatewayOnly: true } gatewayOnly
                ? gatewayOnly.From
                : null
        );
        RequireReachableFromGateway(request);
    }

    /// <summary>A standby that has not asked for this long is gone (it asks every 250 ms).</summary>
    internal static readonly TimeSpan StandbyFreshness = TimeSpan.FromSeconds(5);

    // SE-2096: the warm standby World Authority, a WA process parked before its world load. Memory only: a
    // standby asks again within a second, also after a Gateway restart.
    private WorldAuthorityStandby? _standby;

    // SE-2096: set while a swap runs, which promotes the standby itself once the old World Authority's Final is safe.
    private bool _standbyHeld;

    /// <summary>SE-2096: while a swap runs, no standby takes over by itself (StandbyPoll).</summary>
    public void HoldStandby(bool held)
    {
        lock (_lock)
            _standbyHeld = held;
    }

    /// <summary>
    /// SE-2096: a World Authority process started as the standby asks here instead of registering, until it is
    /// promoted. It passes the same admission checks as a registration, so a build the Gateway would refuse is
    /// refused while it waits and not at the swap. Returns true once it may register as the World Authority:
    /// a swap promoted it, or there is no World Authority to wait for (none yet, or it died; not while one
    /// drains or a swap runs), so a standby is also the failover. One standby at a time; a second one waits
    /// (busy) until the first has registered.
    /// </summary>
    public bool StandbyPoll(NodeJoinRequest request)
    {
        lock (_lock)
        {
            EnsurePersistenceHealthy();
            if (request.Role != NodeRole.WA)
                throw new RegistryConflictException(
                    "Only a World Authority process can be the standby"
                );
            if (string.IsNullOrWhiteSpace(request.Node) || request.Instance == Guid.Empty)
                throw new ArgumentException("A standby needs a node and a process instance GUID");
            RequireAdmissible(request);
            DateTimeOffset now = _clock();
            if (_state.WorldAuthority.Node == request.Node && WorldAuthorityLive())
                throw new RegistryConflictException(
                    $"'{request.Node}' is the World Authority, not a standby"
                );
            string? newest = NewestWorldAuthoritySlot();
            if (
                _standby is { } other
                && (other.Node != request.Node || other.Instance != request.Instance)
                && now - other.Seen < StandbyFreshness
                // SE-2661: the slot that wrote the newest generation takes the place of another waiting standby, but
                // not during a swap, which promotes the standby it holds
                && !(
                    request.Node == newest
                    && other.Node != newest
                    && !other.Promote
                    && !_standbyHeld
                )
            )
                throw new RegistryBusyException(
                    $"'{other.Node}' is already the standby World Authority"
                );
            if (_standby is not { } standby || standby.Instance != request.Instance)
            {
                _standby = standby = new WorldAuthorityStandby(
                    request.Node,
                    request.Instance,
                    request.Endpoint,
                    request.Compatibility,
                    now,
                    request.DeploymentRevision,
                    JoiningHost(request),
                    request.DataRoot
                );
                Emit("wa.standby", request.Node, new Dictionary<string, string>());
            }
            standby.Seen = now;
            if (
                !standby.Promote
                && !_standbyHeld
                && !WorldAuthorityLive()
                && !WorldAuthorityDraining()
                && !WaitsForNewestWorldAuthority(request.Node, newest, now)
            )
            {
                standby.Promote = true;
                Emit(
                    "wa.standby.promote",
                    standby.Node,
                    new Dictionary<string, string> { ["reason"] = "no World Authority" }
                );
            }
            return standby.Promote;
        }
    }

    /// <summary>SE-2661: how long a standby waits at a cold start for the World Authority slot that wrote the newest
    /// generation. That slot parks before its world load, so it asks within seconds of its start; this covers the
    /// Host's restart backoff of a crashed slot (7 + 12 + 21 + 41 s). After it, the other slot takes over.</summary>
    internal static TimeSpan NewestWorldAuthorityWait = TimeSpan.FromSeconds(120);

    // SE-2661: when a standby first waited for the newest slot, since no World Authority serves. Memory only.
    private DateTimeOffset? _newestWaitSince;

    /// <summary>
    /// SE-2661: the planned World Authority slot whose row registered the newest World Authority generation, or null
    /// without a managed deployment of two World Authority slots. Each slot keeps its own voxel journal and global
    /// saves, so the other one would serve without the newest journal tail, or has to copy it first (SE-3067).
    /// </summary>
    private string? NewestWorldAuthoritySlot()
    {
        if (_state.ManagedDeployment is not { } deployment)
            return null;
        string[] slots = deployment
            .Slots.Where(slot => slot.Role == NodeRole.WA)
            .Select(slot => slot.Node)
            .ToArray();
        if (slots.Length < 2)
            return null;
        // SE-3067: a slot that registered but stopped before it had the data holds a newer generation and older data.
        if (_state.WorldAuthority.DataNode is { } data && slots.Contains(data))
            return data;
        NodeRegistration? newest = null;
        foreach (string slot in slots)
            if (
                _state.Nodes.TryGetValue(slot, out NodeRegistration? row)
                && row.AuthorityGeneration > (newest?.AuthorityGeneration ?? 0)
            )
                newest = row;
        return newest?.Node;
    }

    /// <summary>SE-2661: a standby other than the newest slot waits for it, up to <see cref="NewestWorldAuthorityWait"/>.</summary>
    private bool WaitsForNewestWorldAuthority(string node, string? newest, DateTimeOffset now)
    {
        if (newest is null || newest == node)
            return false;
        _newestWaitSince ??= now;
        if (now - _newestWaitSince.Value < NewestWorldAuthorityWait)
            return true;
        Emit(
            "wa.standby.newest-missing",
            node,
            new Dictionary<string, string> { ["newest"] = newest }
        );
        return false;
    }

    /// <summary>
    /// SE-3067: a World Authority registered. The data slot moves to it at once when it is the data slot, when none is
    /// known, or when it cannot copy (another host, or a build that names no data root): it then serves with the data it
    /// has, which a swap refuses beforehand (<see cref="StandbyDataRefusal"/>). Otherwise the data slot stays until the
    /// World Authority confirms its copy. Caller holds _lock and persists.
    /// </summary>
    private void NoteWorldAuthorityData(NodeRegistration registration, string? dataRoot)
    {
        WorldAuthority wa = _state.WorldAuthority;
        bool own =
            wa.DataNode is null
            || wa.DataNode == registration.Node
            || wa.DataRoot == dataRoot && wa.DataHost == registration.Host;
        if (!own && DataCopyRefusal(registration.Host, dataRoot) is { } refusal)
        {
            Console.Error.WriteLine(
                $"World Authority '{registration.Node}' serves with its own voxel journal and mod Storage: {refusal}"
            );
            Emit(
                "wa.data-stale",
                registration.Node,
                new Dictionary<string, string> { ["newest"] = wa.DataNode!, ["reason"] = refusal }
            );
            own = true;
        }
        if (own)
            (wa.DataNode, wa.DataRoot, wa.DataHost) = (
                registration.Node,
                dataRoot,
                registration.Host
            );
    }

    private string? DataCopyRefusal(string? host, string? dataRoot)
    {
        WorldAuthority wa = _state.WorldAuthority;
        if (string.IsNullOrWhiteSpace(wa.DataRoot))
            return $"the data folder of '{wa.DataNode}' is not known (its build predates SE-3067)";
        if (string.IsNullOrWhiteSpace(dataRoot))
            return "its build cannot copy them (it predates SE-3067)";
        return host == wa.DataHost
            ? null
            : $"it runs on host '{host}', and the current data is on '{wa.DataHost}'";
    }

    /// <summary>SE-3067: why a swap onto this standby would lose voxel changes and mod Storage, or null.</summary>
    public string? StandbyDataRefusal(WorldAuthorityStandby standby)
    {
        lock (_lock)
            return DataCopyRefusal(standby.Host, standby.DataRoot) is { } refusal
                ? $"The standby cannot take over the voxel journal and the mod Storage: {refusal}."
                : null;
    }

    /// <summary>SE-3067: where the registered World Authority has to copy its data from before it loads the world, or
    /// null when it has the current data.</summary>
    public WorldAuthorityDataSource? WorldAuthorityDataSource(NodeRegistration registration)
    {
        lock (_lock)
        {
            WorldAuthority wa = _state.WorldAuthority;
            return
                registration.Role == NodeRole.WA
                && wa.Node == registration.Node
                && wa.Epoch == registration.Epoch
                && wa.DataNode is { } data
                && data != registration.Node
                ? new WorldAuthorityDataSource(data, wa.DataRoot!)
                : null;
        }
    }

    /// <summary>SE-3067: the World Authority has copied the data; its slot is the data slot from here on. Durable before
    /// the answer: it accepts voxel edits next, which only its own journal holds.</summary>
    public void ConfirmWorldAuthorityData(string node, long epoch, string dataRoot)
    {
        lock (_lock)
        {
            EnsurePersistenceHealthy();
            WorldAuthority wa = _state.WorldAuthority;
            if (wa.Node != node || wa.Epoch != epoch || !WorldAuthorityLive())
                throw new RegistryConflictException($"'{node}' is not the World Authority");
            (wa.DataNode, wa.DataRoot, wa.DataHost) = (node, dataRoot, _state.Nodes[node].Host);
            Emit("wa.data", node, new Dictionary<string, string>());
            Persist();
            Flush();
        }
    }

    /// <summary>SE-2155: the cluster stops, so a waiting standby World Authority ends instead of asking again.</summary>
    public bool StandbyStops
    {
        get
        {
            lock (_lock)
                return _state.Phase is ClusterPhase.Draining or ClusterPhase.Down;
        }
    }

    /// <summary>The World Authority is closed and still writing its Final: its successor waits for it.</summary>
    private bool WorldAuthorityDraining() =>
        _state.WorldAuthority.Node is { } node
        && _state.Nodes.TryGetValue(node, out NodeRegistration? row)
        && row.Epoch == _state.WorldAuthority.Epoch
        && row.State == NodeState.Closed;

    /// <summary>The standby World Authority while it still asks, else null.</summary>
    public WorldAuthorityStandby? Standby()
    {
        lock (_lock)
            return _standby is { } standby && _clock() - standby.Seen < StandbyFreshness
                ? standby with
                { }
                : null;
    }

    /// <summary>SE-2096: lets the standby register as the World Authority at its next poll.</summary>
    public void PromoteStandby(string node, Guid instance)
    {
        lock (_lock)
        {
            if (_standby is not { } standby || standby.Node != node || standby.Instance != instance)
                throw new RegistryConflictException(
                    $"'{node}' is no longer the standby World Authority"
                );
            standby.Promote = true;
            Emit("wa.standby.promote", node, new Dictionary<string, string>());
        }
    }

    /// <summary>The host of a joining process: a managed node may report the OS machine name, but link-loss windows,
    /// spares and the World Authority's data use the slot's host.</summary>
    private string? JoiningHost(NodeJoinRequest request) =>
        _state.ManagedDeployment?.Slots.SingleOrDefault(slot => slot.Node == request.Node)?.Host
        ?? (string.IsNullOrWhiteSpace(request.Host) ? null : request.Host);

    public NodeRegistration RegisterNode(NodeJoinRequest request)
    {
        lock (_lock)
        {
            EnsurePersistenceHealthy();
            RequireNotTestRejected(request.Node);
            RequireAdmissible(request);
            if (
                MaintenanceId != null
                && !ClusterProtocol.Compatibility.CanPause(request.Compatibility)
            )
                throw new RegistryBusyException("Node cannot join during a maintenance pause");
            string node = request.Node;
            string endpoint = request.Endpoint;
            Guid instance = request.Instance;
            if (string.IsNullOrWhiteSpace(node) || string.IsNullOrWhiteSpace(endpoint))
                throw new ArgumentException("Node registration requires node and endpoint");
            if (instance == Guid.Empty)
                throw new ArgumentException("Node registration requires a process instance GUID");
            if (
                _state.Nodes.TryGetValue(node, out NodeRegistration? existing)
                && existing.Instance == instance
            )
            {
                if (existing.Endpoint != endpoint)
                    throw new RegistryConflictException(
                        $"Node '{node}' process instance is already registered at '{existing.Endpoint}'"
                    );
                if (existing.Role != request.Role)
                    throw new RegistryConflictException(
                        $"Node '{node}' process instance is already registered as {existing.Role}"
                    );
                return existing;
            }
            if (request.Role == NodeRole.WA && WorldAuthorityLive())
                throw new RegistryBusyException(
                    $"World Authority is already owned by '{_state.WorldAuthority.Node}' until its lease lapses"
                );
            NodeRecord? controlled = NodeControlOnRegister(request, existing);
            if (
                _state.ManagedDeployment is not null
                && existing
                    is { Role: NodeRole.Regular, State: NodeState.Active or NodeState.Closed }
            )
                ReplaceRestartedIncarnation(existing);
            long epoch = _state.Nodes.TryGetValue(node, out NodeRegistration? old)
                ? old.Epoch + 1
                : 1;
            DateTimeOffset now = _clock();
            long authorityGeneration = 0;
            if (request.Role == NodeRole.WA)
            {
                // SE-2096: a promoted standby is the World Authority now, and no longer the standby.
                if (_standby?.Node == node)
                    _standby = null;
                _newestWaitSince = null;
                authorityGeneration = ++_state.WorldAuthority.Generation;
                _state.WorldAuthority.Node = node;
                _state.WorldAuthority.Epoch = epoch;
                _state.WorldAuthority.LeaseExpires = now + _leaseTtl;
                _state.WorldAuthority.ControlEndpoint = request.ControlEndpoint;
            }
            var registration = new NodeRegistration(
                node,
                epoch,
                endpoint,
                now,
                NodeState.Active,
                now + _leaseTtl,
                instance,
                request.Role,
                authorityGeneration,
                request.ControlEndpoint
            )
            {
                Spare = _state.SpareNodes.Contains(node),
                Host = JoiningHost(request) ?? controlled?.Host,
                Pid = request.Pid,
                Compatibility = request.Compatibility,
                // SE-2445: an epoch that was Dead or is replaced while live keeps being known as such after the
                // restart, so the World Authority refuses the voxel entries the new process replays for it.
                DeadEpoch = old is { State: NodeState.Active or NodeState.Dead }
                    ? old.Epoch
                    : old?.DeadEpoch ?? 0,
            };
            registration.Activated = registration.Spare ? null : now;
            NoteRegisteredHere(registration);
            if (controlled != null)
            {
                controlled.StartedAt = now;
                controlled.Pid = request.Pid ?? controlled.Pid;
            }
            _state.Nodes[node] = registration;
            if (request.Role == NodeRole.WA)
                NoteWorldAuthorityData(registration, request.DataRoot);
            registration.HostStore = NodeUsesHostStore(request);
            ForgetRetiredOnRegistration(node);
            if (!string.IsNullOrWhiteSpace(request.ControlEndpoint))
            {
                // A rebuilt catalog knows which node holds each scanned save but not how to reach it:
                // the scan reads headers off disk roots, where no control endpoint exists. The holder's
                // own registration is the first moment the registry can complete those entries; without
                // it a rebuilt save can never be offered as a cross-host replica source.
                foreach (GlobalSaveRegistration save in _state.GlobalSaves.Values)
                    if (save.LocationHolders.ContainsValue(node))
                    {
                        save.HolderEndpoints[node] = request.ControlEndpoint;
                        Touch(save);
                    }
            }
            LeavePlainBootstrapping();
            Emit(
                "node.registered",
                node,
                new Dictionary<string, string>
                {
                    ["epoch"] = registration.Epoch.ToString(),
                    ["role"] = registration.Role.ToString(),
                }
            );
            // Durable before the epoch is answered: a crash that lost it would hand the same (node, epoch) out twice.
            Persist();
            Flush();
            return registration;
        }
    }

    /// <summary>
    /// A Gateway without a managed deployment serves from the first registration of a node, and after a restart from
    /// the first heartbeat of an Active one: its nodes kept running and do not register again (SE-2354). Caller holds
    /// _lock and persists. True when the phase changed.
    /// </summary>
    private bool LeavePlainBootstrapping()
    {
        if (_state.Phase != ClusterPhase.Bootstrapping || _state.ManagedDeployment is not null)
            return false;
        _state.Phase = ClusterPhase.Serving;
        Emit(
            "cluster.phase",
            data: new Dictionary<string, string> { ["phase"] = nameof(ClusterPhase.Serving) }
        );
        return true;
    }

    /// <summary>
    /// SE-2352: a unit ownership change is durable before it is answered. The node acts on the answer (loads and
    /// simulates the unit, flips it, drops its copy), and a Registry killed before the interval flush would come back
    /// without it: the same unit epoch granted to a second node, or a park and its final save forgotten. The flush
    /// writes everything pending, so a lease expiry or a release before the change that hands the unit out again is
    /// written with it.
    /// </summary>
    private void PersistOwnership()
    {
        Persist();
        Flush();
    }

    /// <summary>Where a joining or connected client goes: its character unit's node, or null for the default backend. A busy
    /// exception holds the join.</summary>
    public ClientRoute? ResolveClientRoute(ulong client, bool connected = false)
    {
        lock (_lock)
            return ResolveCharacterRoute(client, out ClientRoute? route, connected) ? route : null;
    }

    public NodeRegistration Heartbeat(
        string node,
        long epoch,
        long? simulationFrame = null,
        SaveFailureReport? saveFailure = null,
        long? projectedLoad = null,
        long? loadCapacity = null,
        long? recoveryLoadsPending = null,
        bool? serving = null,
        string? deploymentRevision = null,
        bool configurationVerified = false,
        string? configurationFailure = null,
        bool liveness = false,
        AccessLobbyReport? accessLobby = null,
        LobbySpawnReport? lobbySpawn = null,
        string? maintenanceId = null,
        long maintenancePulse = 0
    )
    {
        lock (_lock)
        {
            RequireNotTestRejected(node);
            NodeRegistration current = RequireNode(node, epoch);
            if (liveness)
            {
                current.AccessLobby = accessLobby;
                current.AccessLobbyReportedAt = _clock();
                current.LobbySpawn = lobbySpawn;
            }
            if (current.State == NodeState.Dead)
                throw new RegistryConflictException($"Node '{node}' epoch {epoch} is dead");
            RecordManagedHeartbeat(
                current,
                deploymentRevision,
                configurationVerified,
                configurationFailure
            );
            bool nowServing = (serving ?? true) && ManagedNodeReady(current);
            bool servedBefore = current.Serving;
            if (current.Serving != nowServing)
            {
                current.Serving = nowServing;
                Emit(
                    "node.serving",
                    node,
                    new Dictionary<string, string>
                    {
                        ["epoch"] = epoch.ToString(),
                        ["serving"] = nowServing ? "true" : "false",
                    }
                );
            }
            // Most heartbeats renew leases and echo telemetry without changing anything durable.
            // Those must not spend a WAL record each (a full state snapshot per second per node is
            // how an idle cluster wrote a 32 GB WAL); only material state changes persist, and the
            // volatile fields (leases, simulation progress, executor freshness) are re-established
            // by NormalizeState and the 1 Hz heartbeats after a restart.
            bool dirty = current.State == NodeState.Active && LeavePlainBootstrapping();
            DateTimeOffset now = _clock();
            if (projectedLoad.HasValue && current.ProjectedLoad != projectedLoad.Value)
            {
                current.ProjectedLoad = projectedLoad.Value;
                dirty = true;
            }
            if (loadCapacity.HasValue && current.LoadCapacity != loadCapacity.Value)
            {
                current.LoadCapacity = loadCapacity.Value;
                dirty = true;
            }
            if (saveFailure != null)
            {
                current.LastSaveFailure = saveFailure;
                current.LastSaveFailureAt = now;
                dirty = true;
                if (current.State == NodeState.Active)
                {
                    current.State = NodeState.Closed;
                    current.ForceDrainAt = now + TimeSpan.FromMinutes(15);
                }
            }
            if (recoveryLoadsPending.HasValue)
                current.RecoveryLoadsPending = recoveryLoadsPending.Value;
            // SE-2503: any heartbeat, not only the one with a frame: after a link-loss return the liveness heartbeat
            // often comes first.
            ForgiveFrozenSilence(current, now);
            current.Heard = now;
            if (liveness)
                ObservePause(current, maintenanceId, maintenancePulse, now);
            if (simulationFrame >= 0)
            {
                if (current.SimulationFrame != simulationFrame.Value)
                {
                    current.SimulationFrame = simulationFrame.Value;
                    current.SimulationProgress = now;
                    // No commit of its own: after a restart the next frame sets it again.
                    current.Stepped |= servedBefore && nowServing;
                }
                // A node loading content can hold its game thread for minutes (2026-08-11: node-3 was
                // fenced on every boot). While the node reports loads in flight it gets the long budget;
                // the hard cap still catches a loader that is truly hung.
                else if (
                    current.State == NodeState.Active
                    && now - current.SimulationProgress
                        >= (Loading(current) ? SimulationStallRecoveryDrain : SimulationStallDrain)
                )
                {
                    current.State = NodeState.Closed;
                    current.ForceDrainAt = current.SimulationProgress + SimulationStallKill;
                    dirty = true;
                }
            }
            DateTimeOffset expires = now + _leaseTtl;
            // SE-2096: an Empty World Authority holds nothing; after a swap it only serves its Final to its successor.
            if (current.Role == NodeRole.WA && current.State != NodeState.Empty)
            {
                WorldAuthority authority = RequireWorldAuthority(
                    node,
                    epoch,
                    current.AuthorityGeneration
                );
                authority.LeaseExpires = expires;
            }
            current.LeaseExpires = expires;
            LinkLossHeard(current, now);
            AdvanceManagedReadiness();
            if (dirty)
                Persist();
            return current;
        }
    }

    /// <summary>
    /// Whether one simulation step of the node may take minutes: it reports loads in flight, or it is still starting. The
    /// step that takes over the World Authority's state took 68 s and 201 s on a loaded host (SE-3181), and the node's
    /// own thread reported Serving in the middle of it. So a start ends with the first step after that report.
    /// </summary>
    private static bool Loading(NodeRegistration node) =>
        node.RecoveryLoadsPending > 0 || !node.Stepped;

    public NodeRegistration CloseNode(string node, long epoch, TimeSpan? forceDrainAfter = null)
    {
        lock (_lock)
        {
            NodeRegistration current = RequireNode(node, epoch);
            if (current.State == NodeState.Dead)
                throw new RegistryConflictException($"Node '{node}' epoch {epoch} is dead");
            if (current.State == NodeState.Empty)
                return current;
            current.State = NodeState.Closed;
            current.ForceDrainAt ??= _clock() + (forceDrainAfter ?? TimeSpan.FromMinutes(15));
            Emit(
                "node.closing",
                node,
                new Dictionary<string, string> { ["epoch"] = epoch.ToString() }
            );
            Persist();
            return current;
        }
    }

    /// <summary>
    /// Designates (or activates, spare=false) a hot spare by node id (HotSpareNodes.md). Callable
    /// before the node's process ever registers, so a slot can be marked spare with no window in
    /// which its empty node is placement-eligible; the flag rides node id across incarnations.
    /// </summary>
    public NodeRegistration? SetNodeSpare(string node, bool spare)
    {
        lock (_lock)
        {
            bool changed = spare ? _state.SpareNodes.Add(node) : _state.SpareNodes.Remove(node);
            _state.Nodes.TryGetValue(node, out NodeRegistration? current);
            if (current != null && current.Spare != spare)
            {
                current.Spare = spare;
                current.Activated = spare ? null : _clock();
                changed = true;
            }
            if (changed)
            {
                Emit(
                    "node.spare",
                    node,
                    new Dictionary<string, string> { ["spare"] = spare.ToString() }
                );
                Persist();
            }
            return current;
        }
    }

    public NodeRegistration MarkEmpty(string node, long epoch)
    {
        lock (_lock)
        {
            NodeRegistration current = RequireNode(node, epoch);
            if (current.State == NodeState.Empty)
                return current;
            if (current.State != NodeState.Closed)
                throw new RegistryConflictException($"Node '{node}' epoch {epoch} is not closed");
            // SE-2943: not yet, rather than no (503, the drain asks again; a 409 would fence the node).
            if (UnitsHoldingEmpty(node, epoch) is { } holding)
                throw new RegistryBusyException($"Node '{node}' epoch {epoch}: {holding}");
            current.State = NodeState.Empty;
            Emit(
                "node.empty",
                node,
                new Dictionary<string, string> { ["epoch"] = epoch.ToString() }
            );
            foreach (
                NodeSlotPlan slot in _state.NodePlan.Values.Where(x =>
                    x.IncumbentNode == node
                    && x.IncumbentEpoch == epoch
                    && x.IncumbentAction == NodeIncumbentAction.Draining
                )
            )
            {
                slot.IncumbentAction = NodeIncumbentAction.Kill;
                _state.NodePlanUpdated = _clock();
            }
            Persist();
            return current;
        }
    }

    /// <summary>
    /// T-0246 (Viktor 2026-09-25: "If the node is not functional, then it should be replaced with the hot spare").
    /// SE-2943: for each regular that died holding units or bodies, promote a live hot spare, so ReconcileUnits gives
    /// the dead node's units to it (it holds none) rather than to the loaded survivors. (Until T-0320 the dead slot was
    /// designated the spare in its place; ids are never reused now, and the node-control planner refills the spare with
    /// a new id. A managed deployment still does it the old way: its slots are fixed.)
    ///
    /// The oldest-registered spare on the dead node's host goes first (the warmest, as the rotator's activate_spare
    /// picks), and the dead node with the most units gets it when two die at once and spares run short. Nothing is
    /// promoted during a cluster shutdown. Caller holds _lock and persists.
    /// </summary>
    private void PromoteSparesForDeadNodes(
        IReadOnlyCollection<(string Node, long Epoch)> dead,
        DateTimeOffset now
    )
    {
        if (_state.Phase is ClusterPhase.Draining or ClusterPhase.Down)
            return;
        HashSet<UnitNode> working = WorkingNodes();
        (string Node, int Units)[] lost =
        [
            .. dead.Where(x => working.Contains(new(x.Node, x.Epoch)))
                .Select(x =>
                    (
                        x.Node,
                        _state.Units.Values.Count(row =>
                            !row.Offline && row.Owner == new UnitNode(x.Node, x.Epoch)
                        )
                    )
                )
                .OrderByDescending(x => x.Item2)
                .ThenBy(x => x.Node, StringComparer.Ordinal),
        ];
        if (lost.Length == 0)
            return;
        List<NodeRegistration> spares =
        [
            .. _state
                .Nodes.Values.Where(x =>
                    x.Role == NodeRole.Regular
                    && x.State == NodeState.Active
                    && _state.SpareNodes.Contains(x.Node)
                    && x.LeaseExpires > now
                    && !dead.Contains((x.Node, x.Epoch))
                    && _state.NodeControl.Live.GetValueOrDefault(x.Node)?.Stop == null
                )
                .OrderBy(x => x.Registered)
                .ThenBy(x => x.Node, StringComparer.Ordinal),
        ];
        foreach ((string deadNode, int units) in lost)
        {
            if (spares.Count == 0)
                break;
            // T-0312: a retiring node that dies is not replaced by a spare - the scale-in wanted it gone.
            // T-0320: nor is any node being stopped (remove/recycle/decrease).
            NodeRecord? deadRecord = _state.NodeControl.Live.GetValueOrDefault(deadNode);
            if (
                !_state.Nodes.TryGetValue(deadNode, out NodeRegistration? deadRow)
                || deadRow.Role != NodeRole.Regular
                || _state.SpareNodes.Contains(deadNode)
                || _state.Scale.Retiring.Contains(deadNode)
                || deadRecord?.Stop is { Kind: not "failed" }
            )
                continue;
            // T-0320: a spare on the dead node's host first. With per-host targets a spare from another host would
            // leave that host one serving node over its target (and the planner would drain its oldest to match).
            // In a regional deployment a remote promotion would return the spare on the
            // wrong host and leave that region unable to rotate or roll back.
            string? deadHost = HostOfNode(deadNode);
            NodeRegistration? spare =
                spares.FirstOrDefault(x =>
                    deadHost != null
                    && string.Equals(
                        HostOfNode(x.Node),
                        deadHost,
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                ?? (
                    NodeControlActive
                    || (_state.ManagedDeployment != null && RegionLinkHosts.Count > 0)
                        ? null
                        : spares[0]
                );
            if (spare == null)
                continue;
            spares.Remove(spare);
            _state.SpareNodes.Remove(spare.Node);
            spare.Spare = false;
            spare.Activated = now;
            Emit(
                "node.spare",
                spare.Node,
                new Dictionary<string, string> { ["spare"] = false.ToString() }
            );
            // A managed deployment's slot pool is fixed (#1195): the dead node's slot comes back as the spare, so its
            // next incarnation registers holding nothing and the spare count is refilled.
            if (_state.ManagedDeployment is not null)
            {
                _state.SpareNodes.Add(deadNode);
                deadRow.Spare = true;
                deadRow.Activated = null;
                Emit(
                    "node.spare",
                    deadNode,
                    new Dictionary<string, string> { ["spare"] = true.ToString() }
                );
            }
            // T-0320: the dead id is never re-designated as the spare (ids are never reused); its record says who
            // replaced it, and the planner refills the host's spare with a new id.
            if (_state.NodeControl.Live.TryGetValue(spare.Node, out NodeRecord? spareRecord))
            {
                spareRecord.Intent = NodeIntent.Serving;
                if (deadRecord != null)
                {
                    deadRecord.ReplacedBy = spare.Node;
                    spareRecord.Replaces = deadNode;
                }
            }
            Emit(
                "node.activated",
                spare.Node,
                new Dictionary<string, string>
                {
                    ["host"] = deadHost ?? "",
                    ["replaces"] = deadNode,
                }
            );
            Console.WriteLine(
                $"hot spare {spare.Node} epoch={spare.Epoch} replaces dead {deadNode}, which held {units} unit(s)"
            );
        }
    }

    /// <summary>
    /// #1195: Host relaunches a crashed managed slot at once, and its new process can register before the old incarnation's
    /// lease runs out (live: 13 s against a 15 s lease). That incarnation is dead: say so, as ExpireLeases would have.
    /// SE-2943: one that held units or bodies is replaced by a spare as ExpireLeases would have, and this slot registers
    /// as the new spare; one that held nothing restarts serving.
    /// Caller holds _lock, before the new registration replaces <paramref name="old"/>.
    /// </summary>
    private void ReplaceRestartedIncarnation(NodeRegistration old)
    {
        Emit(
            "node.dead",
            old.Node,
            new Dictionary<string, string>
            {
                ["epoch"] = old.Epoch.ToString(),
                ["endpoint"] = old.Endpoint,
                ["reason"] = "restarted",
            }
        );
        PromoteSparesForDeadNodes([(old.Node, old.Epoch)], _clock());
    }

    /// <summary>
    /// SE-214: a managed node declared Dead while its host still reports its process running has hung: nothing else stops
    /// that process (NodeControlOnDeath is unmanaged only, and the fenced-exit watchdog needs a running heartbeat thread),
    /// so the slot would stay on the zombie forever. The executor kills exactly this incarnation and reports Gone. No grace
    /// first: the stall or the live-process hold has already waited, and the node is already Dead. The kill counts
    /// as a spawn failure so a slot that hangs on every start backs off. The node id keeps each slot's failure distinct:
    /// nodes that all hang together (a saturated host) must not read as a global spawn halt, which a Ready report ends and
    /// a halted slot can never send. Caller holds _lock and persists.
    /// </summary>
    private void PlanKillOfHungNode(NodeSlotPlan slot, NodeRegistration node, DateTimeOffset now)
    {
        slot.IncumbentNode = node.Node;
        slot.IncumbentEpoch = node.Epoch;
        slot.IncumbentAction = NodeIncumbentAction.Kill;
        slot.LastFailure = "node_dead:" + node.Node;
        slot.Failures.Add(now);
        slot.RetryAt = now + SpawnBackoff(slot.Failures.Count);
        _state.NodePlanUpdated = now;
        Emit(
            "node.kill-requested",
            node.Node,
            new Dictionary<string, string>
            {
                ["epoch"] = node.Epoch.ToString(),
                ["slot"] = slot.SlotKey,
                ["reason"] = "dead",
            }
        );
    }

    /// <summary>
    /// SE-2235: node epochs declared dead although their lease still runs (<see cref="DeclareDead"/>). The next
    /// <see cref="ExpireLeases"/> ends them like an expired lease, network window or not.
    /// </summary>
    private readonly HashSet<(string Node, long Epoch)> _declaredDead = [];

    /// <summary>
    /// SE-2446: whether a node epoch is still a member, Active or draining. The storage service asks before it
    /// takes a node's write: a node declared Dead behind a cut link reaches the service again before its own
    /// heartbeat brings it the 409, and what it writes then is from a timeline already rolled back. A row with
    /// another epoch is the node's next incarnation, so the old one is no member either.
    /// </summary>
    public bool IsMember(string node, long epoch)
    {
        lock (_lock)
            return _state.Nodes.TryGetValue(node, out NodeRegistration? row)
                && row.Epoch == epoch
                && row.State != NodeState.Dead;
    }

    /// <summary>
    /// SE-2235: ends a node epoch that still holds its lease, as an expired lease would. Its production caller, the
    /// partition handover's frozen-source cap, is gone (SE-2946); the self-test fences a node with it. False when that
    /// epoch is not live.
    /// </summary>
    internal bool DeclareDead(string node, long epoch, string reason)
    {
        lock (_lock)
        {
            if (
                !_state.Nodes.TryGetValue(node, out NodeRegistration? row)
                || row.Epoch != epoch
                || row.State is not (NodeState.Active or NodeState.Closed)
            )
                return false;
            Console.WriteLine($"Declaring {node} epoch {epoch} dead: {reason}");
            _declaredDead.Add((node, epoch));
            ExpireLeases();
            return true;
        }
    }

    public int ExpireLeases()
    {
        lock (_lock)
        {
            DateTimeOffset now = _clock();
            // SE-2298 (StallShield.cs): a sweep that comes late after a long hold of the lock renews the leases first.
            ShieldLeasesAfterStall(now);
            if (now < _expiryHoldUntil && _declaredDead.Count == 0)
                return 0;
            // T-0321 P4: a remote node's lease is held inside a configured network window (LeaseHeld): not Dead, so a
            // LAN blip fences nobody. #1218: so is the lease
            // of a node whose host still reports its process running, for up to LiveProcessGrace (a frozen process).
            HashSet<(string Node, long Epoch)> dead = _state
                .Nodes.Values.Where(x =>
                    x.State is NodeState.Active or NodeState.Closed
                    && (
                        _declaredDead.Contains((x.Node, x.Epoch))
                        || now >= _expiryHoldUntil
                            && (
                                x.LeaseExpires <= now
                                // SE-2503: a stall needs heartbeats without frames. A silent node is left to its
                                // lease: the StallShield (SE-2298) renews it during a cut, and the stall branch
                                // then declared a region node Dead before its link-loss window could open.
                                || x.SimulationProgress != default
                                    && now - x.Heard < _leaseTtl / 2
                                    && now - x.SimulationProgress
                                        >= (
                                            Loading(x)
                                                ? SimulationStallRecoveryKill
                                                : SimulationStallKill
                                        )
                            )
                            && !LeaseHeld(x, now)
                    )
                )
                .Select(x => (x.Node, x.Epoch))
                .ToHashSet();
            _declaredDead.ExceptWith(dead);
            foreach (
                NodeRegistration node in _state.Nodes.Values.Where(x =>
                    dead.Contains((x.Node, x.Epoch))
                )
            )
            {
                node.State = NodeState.Dead;
                Emit(
                    "node.dead",
                    node.Node,
                    new Dictionary<string, string>
                    {
                        ["epoch"] = node.Epoch.ToString(),
                        ["endpoint"] = node.Endpoint,
                    }
                );
                foreach (
                    NodeSlotPlan slot in _state.NodePlan.Values.Where(x =>
                        x.ObservedNode == node.Node
                    )
                )
                {
                    bool processRunning =
                        slot.Observed is SpawnState.Ready or SpawnState.Spawning
                        && slot.ObservedEpoch == node.Epoch;
                    slot.Observed = SpawnState.Missing;
                    slot.ObservedAt = now;
                    if (
                        slot.IncumbentNode == node.Node
                        && slot.IncumbentEpoch == node.Epoch
                        && slot.IncumbentAction == NodeIncumbentAction.Draining
                    )
                    {
                        slot.IncumbentAction = NodeIncumbentAction.Kill;
                        _state.NodePlanUpdated = now;
                    }
                    else if (
                        _state.ManagedDeployment is not null
                        && processRunning
                        && slot.IncumbentAction != NodeIncumbentAction.Kill
                    )
                        PlanKillOfHungNode(slot, node, now);
                }
            }
            PruneLiveProcessHold();
            if (
                _state.WorldAuthority.Node != null
                && dead.Contains((_state.WorldAuthority.Node, _state.WorldAuthority.Epoch))
            )
            {
                _state.WorldAuthority.Node = null;
                _state.WorldAuthority.Epoch = 0;
                _state.WorldAuthority.LeaseExpires = DateTimeOffset.MinValue;
                _state.WorldAuthority.ControlEndpoint = null;
                _state.WorldAuthority.Generation++;
            }
            foreach ((string deadNode, long _) in dead)
                if (
                    _state.Nodes.TryGetValue(deadNode, out NodeRegistration? deadRow)
                    && deadRow.Role == NodeRole.Regular
                )
                    NodeControlOnDeath(deadNode, now);
            // SE-2943: a dead regular node that held units or bodies is replaced by a hot spare; ReconcileUnits below
            // may give its units to the promoted spare.
            PromoteSparesForDeadNodes(dead, now);
            long offlineRevision = _state.OfflineRevision;
            bool units = ReconcileUnits();
            if (units)
                PersistOwnership();
            if (dead.Count != 0 || offlineRevision != _state.OfflineRevision)
                Persist();
            return dead.Count;
        }
    }

    /// <summary>
    /// Whether a node rotation is (or was moments ago) rewriting the cluster's load distribution: a
    /// node is Closed, or a regular was activated out of spare within the settling window. A
    /// rotation drains a whole node into a freshly activated spare, so for its duration the load
    /// snapshot is transient in exactly the way that fools a balancer: the drained node reads
    /// empty right before it is killed, and the fresh spare reads empty right before it receives a
    /// whole node's content. w23 2026-08-24 18:53-18:58 (-glb4): three balance pins each fired 1-4 s
    /// after a rotation began, one sending 80,379 PCU INTO the node the rotator had started
    /// draining 4 s earlier - it bounced back 110 s later, ~28 s of migration lag for a net zero.
    /// Balance initiation waits the rotation out; co-location is unaffected. Returns the node that
    /// keeps the rotation in flight, as "node-2 closed" or "node-3 settling" (SE-2199: the pause
    /// line names it), or null when none does.
    /// </summary>
    public string? RotationCause(TimeSpan settling)
    {
        lock (_lock)
        {
            DateTimeOffset now = _clock();
            NodeRegistration? node = _state.Nodes.Values.FirstOrDefault(x =>
                x.State == NodeState.Closed
                || (
                    x.State == NodeState.Active
                    && !x.Spare
                    && x.Activated is { } activated
                    && now - activated < settling
                )
            );
            return node == null
                ? null
                : $"{node.Node} {(node.State == NodeState.Closed ? "closed" : "settling")}";
        }
    }

    public NodeRegistration GetNodeByEndpoint(string endpoint)
    {
        lock (_lock)
        {
            NodeRegistration[] matches = _state
                .Nodes.Values.Where(x =>
                    string.Equals(
                        x.Endpoint.TrimEnd('/'),
                        endpoint.TrimEnd('/'),
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                .ToArray();
            // A fresh-id node reuses the port slot of a stopped node whose row is still kept for its
            // saves (T-0323). One process binds an endpoint at a time, so it belongs to the live
            // registration: Active, else the one still draining (Closed), else the newest.
            return LiveFirst(matches)
                ?? throw new ArgumentException($"No node is registered at endpoint '{endpoint}'");
        }
    }

    /// <summary>
    /// Of the rows that share an endpoint or control endpoint, the one whose process is there: Active, else the
    /// one still draining (Closed), else the newest. Rows of stopped nodes are kept for their saves and their port
    /// slots are reused, so a first match names a stopped node (T-0335, T-0341).
    /// </summary>
    internal static NodeRegistration? LiveFirst(IEnumerable<NodeRegistration> sameEndpoint) =>
        sameEndpoint
            .OrderBy(x =>
                x.State switch
                {
                    NodeState.Active => 0,
                    NodeState.Closed => 1,
                    _ => 2,
                }
            )
            .ThenByDescending(x => x.Registered)
            .FirstOrDefault();

    /// <summary>Reconcile an unconfirmed forget under its original WA ledger GUID.</summary>
    internal bool ResumePlayerForget(string operationId)
    {
        lock (_lock)
        {
            if (
                !_state.AdminOperations.TryGetValue(operationId, out var record)
                || record.Kind != "player-forget"
                || record.State != AdminOperationPhase.Failed
                || record.ErrorCode != "forget_uncertain"
            )
                return false;
            record.State = AdminOperationPhase.Running;
            record.ErrorCode = record.ErrorMessage = null;
            record.UpdatedAt = _clock();
            Emit(
                "operation.resumed",
                operationId,
                new Dictionary<string, string> { ["kind"] = record.Kind, ["actor"] = record.Actor }
            );
            Persist();
            return true;
        }
    }

    /// <summary>SE-2094: why this Gateway build must not take over the nodes the registry holds, or null. A Gateway
    /// update by quick reconnect (SE-2104) starts a new build over running nodes that never join again, so the
    /// contracts they joined with are checked here. Only nodes whose lease is still live count: after a full stop
    /// the registrations are leftovers of processes that are gone.</summary>
    public string? AdoptionRefusal()
    {
        lock (_lock)
        {
            DateTimeOffset now = _clock();
            foreach (NodeRegistration node in _state.Nodes.Values.OrderBy(x => x.Node))
            {
                if (
                    node.State != NodeState.Active
                    || node.LeaseExpires <= now
                    || node.Compatibility is null
                )
                    continue;
                string? reason = ClusterProtocol.Compatibility.Parse(node.Compatibility)
                    is { } contract
                    ? ClusterProtocol.Compatibility.Mismatch(
                        contract,
                        ClusterProtocol.Compatibility.Surfaces,
                        "node " + node.Node,
                        "this Gateway"
                    )
                    : "node " + node.Node + " holds a malformed compatibility contract";
                if (reason != null)
                    return reason;
            }
            return null;
        }
    }

    public NodeRegistration[] Nodes()
    {
        lock (_lock)
            return _state.Nodes.Values.OrderBy(x => x.Node).ToArray();
    }

    public WorldAuthority WorldAuthority()
    {
        lock (_lock)
            return _state.WorldAuthority with { };
    }

    /// <summary>
    /// The World Authority generation, read WITHOUT the registry lock. The relay asks it on every
    /// client-to-node packet (DirectGateway.AttachedBindingCurrent); through WorldAuthority() that
    /// was one or two registry-lock acquisitions per packet, so any long lock hold stalled every
    /// client's upstream traffic. Published under the lock by every Persist() and at load; the
    /// generation only changes inside a mutation that persists.
    /// </summary>
    public long WorldAuthorityGeneration => Volatile.Read(ref _authorityGeneration);
    private long _authorityGeneration;

    public ClusterLifecycle Lifecycle()
    {
        lock (_lock)
        {
            string[] reasons = DegradedReasons();
            ClusterPhase phase =
                _state.Phase == ClusterPhase.Serving && reasons.Length != 0
                    ? ClusterPhase.Degraded
                    : _state.Phase;
            return new ClusterLifecycle(
                phase,
                _state.Startup,
                _state.ShutdownStarted,
                _state.LastShutdown,
                ExecutorSilent(),
                GlobalSpawnHalted(),
                reasons,
                NewestGlobalSaveTime() is { } newest ? (long)(_clock() - newest).TotalSeconds : null
            );
        }
    }

    /// <summary>T-0237: a cluster stop is draining its nodes (cheap: read on every node heartbeat).</summary>
    public bool ShuttingDown
    {
        get
        {
            lock (_lock)
                return _state.Phase == ClusterPhase.Draining;
        }
    }

    public ClusterLifecycle BeginShutdown(bool emergency, TimeSpan forceDrainAfter)
    {
        lock (_lock)
        {
            if (_state.Phase == ClusterPhase.Down)
                return Lifecycle();
            _state.Phase = ClusterPhase.Draining;
            if (NodeControlActive)
                _state.NodeControl.AwaitingStart = true; // T-0320: no planning until the next start's apply
            Emit(
                "cluster.phase",
                data: new Dictionary<string, string>
                {
                    ["phase"] = nameof(ClusterPhase.Draining),
                    ["emergency"] = emergency ? "true" : "false",
                }
            );
            _state.ShutdownStarted ??= _clock();
            foreach (
                NodeRegistration node in _state.Nodes.Values.Where(x =>
                    x.State is NodeState.Active or NodeState.Closed
                )
            )
            {
                _state.ShutdownNodes.Add(NodeKey(node));
                node.State = NodeState.Closed;
                DateTimeOffset deadline = _clock() + (emergency ? TimeSpan.Zero : forceDrainAfter);
                if (node.ForceDrainAt == null || node.ForceDrainAt > deadline)
                    node.ForceDrainAt = deadline;
            }
            foreach (NodeSlotPlan slot in _state.NodePlan.Values)
                slot.Desired = emergency ? NodeDesiredState.Kill : NodeDesiredState.Draining;
            Persist();
            return Lifecycle();
        }
    }

    public bool ShutdownReady()
    {
        lock (_lock)
            return _state.ShutdownNodes.All(key =>
                    _state.Nodes.Values.Any(node =>
                        NodeKey(node) == key && node.State is NodeState.Empty or NodeState.Dead
                    )
                ) && (ShutdownDirtyState(waitable: true).Length == 0 || !AnyLiveNode());
    }

    /// <summary>
    /// #1301: a node that is Active or Closed can still write a final save. Once none is left, nothing the
    /// shutdown waits for can arrive any more (a WA that died before its final global save leaves "global"
    /// waitable forever), so the shutdown completes and the marker names what is missing. Caller holds _lock.
    /// </summary>
    private bool AnyLiveNode() =>
        _state.Nodes.Values.Any(x => x.State is NodeState.Active or NodeState.Closed);

    /// <summary>
    /// #1301: completes a graceful shutdown that no caller will complete. The drain's deadline can pass while a node
    /// is still Closed, the node dies a moment later (octahedron-1191 2026-10-21 08:35: local-node-1 crashed 2 s after
    /// the 90 s deadline, its lease lapsed 14 s later), and the failed request leaves the cluster Draining for good:
    /// Quasar does not retry once no node is active, and an update despite a dirty shutdown (#1296) needs phase Down.
    /// Called every lease pass; once no node is live it completes the shutdown, dirty, exactly as a retried request
    /// would have. Returns whether it did.
    /// </summary>
    public bool CompleteStrandedShutdown()
    {
        lock (_lock)
        {
            if (_state.Phase != ClusterPhase.Draining || AnyLiveNode() || !ShutdownReady())
                return false;
            ClusterLifecycle down = CompleteShutdown(allowDirty: false);
            Console.WriteLine(
                "graceful shutdown completed after its drain: no node is Active or Closed any more; dirty: "
                    + (
                        down.LastShutdown?.Dirty is { Length: > 0 } dirty
                            ? string.Join(",", dirty.Take(12))
                                + (dirty.Length > 12 ? ",... (" + dirty.Length + ")" : "")
                            : "none"
                    )
                    + " (#1301)"
            );
            return true;
        }
    }

    public ClusterLifecycle CompleteShutdown(bool allowDirty)
    {
        lock (_lock)
        {
            if (_state.Phase == ClusterPhase.Down)
                return Lifecycle();
            string[] dirty = ShutdownDirtyState();
            string[] waitable = ShutdownDirtyState(waitable: true);
            NodeRegistration[] shutdownNodes = _state
                .Nodes.Values.Where(node => _state.ShutdownNodes.Contains(NodeKey(node)))
                .ToArray();
            // A Dead node never becomes Empty (ShutdownReady already counts it as done), so it cannot be
            // waited for: it is recorded as dirty ("node:<id>" below) and the shutdown completes. Refusing
            // here left the gateway running until the caller's grace ran out and SIGKILLed the cluster
            // (2026-09-24 03:17: a stop 12 s after boot fenced node-1 in its startup claim).
            string[] notEmpty = shutdownNodes
                .Where(x => x.State is not (NodeState.Empty or NodeState.Dead))
                .Select(x => x.Node + ":" + x.State)
                .ToArray();
            if (!allowDirty && (notEmpty.Length != 0 || waitable.Length != 0 && AnyLiveNode()))
                // Name what is being waited for. On 2026-09-07 21:19 this fired after 600 s with all
                // six nodes Empty and the bare message left the blocker to be reconstructed from
                // four other logs; the entries are the diagnosis.
                throw new RegistryConflictException(
                    "Graceful shutdown is waiting for Empty nodes and final saves"
                        + (
                            notEmpty.Length != 0
                                ? "; nodes not Empty: " + string.Join(",", notEmpty)
                                : ""
                        )
                        + (
                            waitable.Length != 0
                                ? "; dirty: "
                                    + string.Join(",", waitable.Take(12))
                                    + (waitable.Length > 12 ? ",... (" + waitable.Length + ")" : "")
                                : ""
                        )
                );
            dirty = dirty
                .Concat(
                    shutdownNodes
                        .Where(x => x.State != NodeState.Empty)
                        .Select(x => "node:" + x.Node)
                )
                .Distinct()
                .Order()
                .ToArray();
            // SE-2946: no partition saves; the manifest field stays empty (old markers are the converter's).
            SaveId[] manifest = [];
            GlobalSaveId? globalRef = ShutdownGlobalSave()?.SaveId;
            VoxelRef[] voxelRefs = VoxelCut();
            // SE-2942: every unit whose save stands for the stop; the others are in dirty.
            UnitRef[] units = UnitManifest();
            var marker = new ShutdownMarker(_clock(), manifest, dirty, globalRef, voxelRefs, units);
            _state.Snapshots.Add(
                new SnapshotRegistration(
                    "shutdown-" + marker.Timestamp.UtcTicks,
                    SnapshotKind.CleanShutdown,
                    marker.Timestamp.UtcTicks,
                    manifest,
                    dirty,
                    globalRef,
                    voxelRefs,
                    units
                )
            );
            _state.CleanShutdown = marker;
            _state.LastShutdown = marker;
            _state.Phase = ClusterPhase.Down;
            Emit(
                "cluster.phase",
                data: new Dictionary<string, string>
                {
                    ["phase"] = nameof(ClusterPhase.Down),
                    ["dirty"] = dirty.Length.ToString(),
                }
            );
            Persist();
            Checkpoint();
            return Lifecycle();
        }
    }

    public NodeSlotPlan PutNodeSlot(
        string slotKey,
        string host,
        NodeRole role,
        NodeDesiredState desired
    )
    {
        lock (_lock)
        {
            if (string.IsNullOrWhiteSpace(slotKey) || string.IsNullOrWhiteSpace(host))
                throw new ArgumentException("Node slot key and host are required");
            if (_state.NodePlan.TryGetValue(slotKey, out NodeSlotPlan? slot))
            {
                if (slot.Host == host && slot.Role == role && slot.Desired == desired)
                    return slot;
                slot.Host = host;
                slot.Role = role;
                slot.Desired = desired;
                if (desired != NodeDesiredState.Wanted)
                    slot.RetryAt = null;
            }
            else
                _state.NodePlan[slotKey] = slot = new NodeSlotPlan(slotKey, host, role, desired);
            _state.NodePlanUpdated = _clock();
            Persist();
            return slot;
        }
    }

    public NodeSlotPlan[] NodePlan()
    {
        lock (_lock)
        {
            DateTimeOffset now = _clock();
            bool halted = GlobalSpawnHalted();
            foreach (NodeSlotPlan slot in _state.NodePlan.Values)
                slot.Failures.RemoveAll(x => now - x > SpawnFailureWindow);
            return _state
                .NodePlan.Values.OrderBy(x => x.SlotKey)
                .Select(slot =>
                    slot with
                    {
                        SpawnAllowed =
                            slot.Desired == NodeDesiredState.Wanted
                            && slot.IncumbentAction == NodeIncumbentAction.None
                            && !halted
                            && (slot.RetryAt == null || slot.RetryAt <= now),
                    }
                )
                .ToArray();
        }
    }

    internal void EnsureLegacyExecutorAllowed()
    {
        lock (_lock)
            if (_state.ManagedDeployment is not null)
                throw new RegistryConflictException(
                    "Managed deployments require the fenced executor contract."
                );
    }

    public ExecutorRegistration ExecutorHeartbeat(string executor, SpawnObservation[] observations)
    {
        EnsureLegacyExecutorAllowed();
        return ApplyExecutorObservations(executor, observations);
    }

    private ExecutorRegistration ApplyExecutorObservations(
        string executor,
        SpawnObservation[] observations
    )
    {
        lock (_lock)
        {
            if (string.IsNullOrWhiteSpace(executor))
                throw new ArgumentException("Executor id is required");
            DateTimeOffset now = _clock();
            // Same WAL discipline as Heartbeat: a steady-state "everything still Ready" report each
            // second is volatile freshness (LastHeartbeat/ObservedAt), not durable state - only an
            // actual observation change earns a WAL record.
            bool dirty = false;
            foreach (SpawnObservation report in observations)
            {
                if (!_state.NodePlan.TryGetValue(report.SlotKey, out NodeSlotPlan? slot))
                {
                    // T-0320: a stopped node's slot is dropped once it is gone; a late report of it is not an error.
                    if (HistoryIds.Contains(report.SlotKey))
                        continue;
                    throw new RegistryConflictException(
                        $"Node slot '{report.SlotKey}' is not planned"
                    );
                }
                dirty |= NodeControlObservedPid(report);
                if (
                    slot.Observed != report.State
                    || slot.ObservedNode != report.Node
                    || slot.ObservedEpoch != report.Epoch
                )
                    dirty = true;
                slot.Observed = report.State;
                slot.ObservedNode = report.Node;
                slot.ObservedEpoch = report.Epoch;
                slot.ObservedAt = now;
                if (
                    report.State == SpawnState.Gone
                    && slot.IncumbentAction == NodeIncumbentAction.Kill
                )
                {
                    dirty = true;
                    slot.IncumbentAction = NodeIncumbentAction.None;
                    slot.IncumbentNode = null;
                    slot.IncumbentEpoch = 0;
                }
                if (report.State == SpawnState.Failed && slot.LastAttemptKey != report.AttemptKey)
                {
                    if (string.IsNullOrWhiteSpace(report.AttemptKey))
                        throw new ArgumentException("Failed spawn requires an attempt key");
                    slot.LastAttemptKey = report.AttemptKey;
                    slot.LastFailure = report.Failure;
                    slot.Failures.Add(now);
                    slot.Failures.RemoveAll(x => now - x > SpawnFailureWindow);
                    slot.RetryAt = now + SpawnBackoff(slot.Failures.Count);
                    dirty = true;
                }
                else if (
                    report.State == SpawnState.Ready
                    && (slot.RetryAt != null || slot.LastFailure != null)
                )
                {
                    slot.RetryAt = null;
                    slot.LastFailure = null;
                    dirty = true;
                }
            }
            var registration = new ExecutorRegistration(executor, now);
            _state.Executors[executor] = registration;
            if (_state.ManagedDeployment is null)
                dirty |= NodeControlStep(now, "registry", null, null, [], []);
            if (dirty)
                Persist();
            return registration;
        }
    }

    internal static TimeSpan SpawnBackoff(int failures) =>
        TimeSpan.FromSeconds(Math.Min(600, 5 * Math.Pow(2, Math.Max(0, failures - 1))));

    /// <summary>
    /// T-0264. Ids are never reclaimed while the cluster runs (T-0143; T-0344 frees them all at a cold start), so the
    /// 32-bit space is spent once per run, and a block is spent whole when its node epoch ends. With 2^20 blocks every epoch took exactly one: w33 used
    /// 232 of 4096 in 1.6 days (95/day, exhausted around day 43), while the highest id logged in a block
    /// had a median of 37k and at most 197k. At 2^16 an epoch takes what it mints, rounded up to 64k; the
    /// node generator already prefetches the next block at 75%.
    /// </summary>
    internal const ulong NetworkIdBlockSize = 1UL << 16;

    /// <summary>After the highest block issued, not Count x size: a world started under the old 2^20 size
    /// keeps its blocks, and a count-based start would overlap them.</summary>
    internal static ulong NextNetworkIdBlockStart(IEnumerable<NetworkIdBlock> issued) =>
        issued.Select(x => (ulong)x.End).DefaultIfEmpty(0UL).Max() + 1;

    /// <summary>
    /// T-0344: the only reclaim, and it takes every block at once. Network ids live in process memory only: a node's
    /// id map, pending imports and generator, the handover capture this process carries from a source to a target
    /// (DirectGateway), and the replication layer of a client. Saves hold none (a handover tee is the sector alone),
    /// so a unit loaded from a save mints fresh ids. They DO survive a node's life: a live handover gives the
    /// source's ids to the target (ReplicationNetworkIdPatch) and to the client's view, and a client keeps ids no
    /// node holds any more (client_view_adopt_dropped) - so the blocks of one ended epoch are never provably free
    /// while anything else runs, and nothing is freed then.
    /// At a start of this process with no node row Active or Closed, nothing that runs from here on can receive an
    /// old id: Empty and Dead are final for an incarnation (it is fenced; a new process takes the next epoch), only
    /// an Active or Closed node owns a unit and so can be a handover source, the captures the previous process
    /// carried went with it, and a client reaches a node that registers from now on only by a join (a new
    /// replication layer) or by a handover from such a node. A start that finds a node Active or Closed (a registry
    /// restart under a running cluster, or a crash before the leases ran out) frees nothing; the next clean stop does.
    /// </summary>
    private void ReclaimNetworkIdBlocksAtColdStart()
    {
        if (
            _state.NetworkIdBlocks.Count == 0
            || _state.Nodes.Values.Any(x => x.State is NodeState.Active or NodeState.Closed)
        )
            return;
        int blocks = _state.NetworkIdBlocks.Count;
        ulong next = NextNetworkIdBlockStart(_state.NetworkIdBlocks);
        _state.NetworkIdBlocks.Clear();
        _state.NetworkIdBlocksReclaimed += blocks;
        Persist();
        FlushState(); // before the first registration can draw a block: a crash here leaves the old list, never a half.
        Console.WriteLine(
            $"registry: network_id_blocks reclaimed={blocks} nextStartWas={next} nodes={_state.Nodes.Count}"
                + " (cold start: no node Active or Closed, T-0344)"
        );
    }

    /// <summary>T-0344: 64k blocks still unissued above the highest issued one - what is left until the next cold start.</summary>
    internal static long NetworkIdBlocksFree(IEnumerable<NetworkIdBlock> issued) =>
        (long)(
            (uint.MaxValue + 1UL - Math.Min(NextNetworkIdBlockStart(issued), uint.MaxValue + 1UL))
            / NetworkIdBlockSize
        );

    /// <summary>T-0344: under a tenth of the space left (~6,500 blocks, weeks at 10 blocks/h): plan a clean stop and start.</summary>
    internal const long NetworkIdBlocksLow = (long)((1UL << 32) / NetworkIdBlockSize / 10);

    /// <summary>Active OR Closed (#1302): a draining node still creates entities (antenna proxies, units it
    /// loads before the stop), and each needs a network id.
    /// Refusing a Closed node threw the 409 out of its game loop and stopped it mid-drain. The block is
    /// recorded like any other and only a cold start with no node Active or Closed frees it (T-0344).</summary>
    public NetworkIdBlock AllocateNetworkIdBlock(string node, long epoch)
    {
        lock (_lock)
        {
            RequireNotTestRejected(node);
            RequireLiveNode(node, epoch);
            ulong start = NextNetworkIdBlockStart(_state.NetworkIdBlocks);
            ulong end = start + NetworkIdBlockSize - 1;
            if (end > uint.MaxValue)
                throw new RegistryConflictException("NetworkId space is exhausted");
            var block = new NetworkIdBlock((uint)start, (uint)end, node, epoch, _clock());
            _state.NetworkIdBlocks.Add(block);
            Persist();
            Flush(); // T-0306: an issued range must never be allocated again after a Registry crash.
            return block;
        }
    }

    /// <summary>
    /// EntityId ranges (Docs/EntityIdRanges.md): the 56-bit unique number is rangeIndex(32) << 24 |
    /// offset(24). Each index is issued exactly once, never reclaimed, never zero; a node draws its
    /// ids sequentially from the range and asks for another when it runs out.
    /// </summary>
    public EntityIdRange AllocateEntityIdRange(string node, long epoch)
    {
        lock (_lock)
        {
            RequireNotTestRejected(node);
            RequireLiveNode(node, epoch); // Active OR Closed, as for network-id blocks (#1302)
            uint index = _state.NextEntityIdRange;
            if (index == 0 || index > EntityIdRange.MaxIndex)
                throw new RegistryConflictException("EntityId range space is exhausted");
            var range = new EntityIdRange(index, node, epoch, _clock());
            _state.NextEntityIdRange = index + 1;
            _state.EntityIdRanges.Add(range);
            Persist();
            Flush(); // T-0306: uniqueness counters are not soft state eligible for coalesced loss.
            return range;
        }
    }

    /// <summary>The index the next POST /registry/entity-id-ranges will issue (Docs/EntityIdRanges.md).</summary>
    public uint NextEntityIdRange()
    {
        lock (_lock)
            return _state.NextEntityIdRange;
    }

    public EntityIdRange[] EntityIdRanges()
    {
        lock (_lock)
            return _state.EntityIdRanges.OrderBy(x => x.Index).ToArray();
    }

    /// <summary>
    /// The EntityId issue log in summary form: how many ranges were issued and the index span they cover,
    /// how many each node took, and only the ranges held by the node incarnations registered now (the
    /// ones still being drawn from). The full log (591 rows on w32) is <see cref="EntityIdRanges"/>.
    /// </summary>
    public object EntityIdRangeSummary()
    {
        lock (_lock)
        {
            var current = _state.Nodes.Values.Select(node => (node.Node, node.Epoch)).ToHashSet();
            return new
            {
                issued = _state.EntityIdRanges.Count,
                firstIndex = _state.EntityIdRanges.Count == 0
                    ? (uint?)null
                    : _state.EntityIdRanges.Min(x => x.Index),
                lastIndex = _state.EntityIdRanges.Count == 0
                    ? (uint?)null
                    : _state.EntityIdRanges.Max(x => x.Index),
                byNode = _state
                    .EntityIdRanges.GroupBy(x => x.Node)
                    .OrderBy(x => x.Key, StringComparer.Ordinal)
                    .ToDictionary(x => x.Key, x => x.Count()),
                current = _state
                    .EntityIdRanges.Where(x => current.Contains((x.Node, x.Epoch)))
                    .OrderBy(x => x.Index)
                    .ToArray(),
            };
        }
    }

    public NetworkIdBlock[] NetworkIdBlocks()
    {
        lock (_lock)
            return _state.NetworkIdBlocks.OrderBy(x => x.Start).ToArray();
    }

    /// <summary>
    /// SE-819: a writer that passed its ownership or authority fence may be ahead of the catalogue, never behind it. An
    /// unclean Gateway stop loses up to a flush interval of registrations (Docs/Gateway/StateDurability.md) while the
    /// writer keeps its sequence in memory, so the slots it skips are rows this registry lost. Refusing the jump refused
    /// every later save of that writer as well, down to the Final a graceful shutdown waits for. Caller holds _lock.
    /// </summary>
    private static void RequireNewerSequence(string save, long sequence, long newest)
    {
        if (sequence <= newest)
            throw new RegistryConflictException(
                $"{save} sequence is fenced; expected {newest + 1} or later"
            );
        if (sequence > newest + 1)
            Console.WriteLine(
                $"registry: {save} skips the sequence after {newest}: this registry lost those rows in an unclean stop (SE-819)"
            );
    }

    public GlobalSaveRegistration RegisterGlobalSave(
        GlobalSaveId id,
        string node,
        long epoch,
        SaveKind kind,
        long sizeBytes,
        string checksum,
        long clusterTime,
        string location,
        string control = ""
    )
    {
        lock (_lock)
        {
            NodeRegistration current = RequireNode(node, epoch);
            if (current.State is NodeState.Dead or NodeState.Empty)
                throw new RegistryConflictException(
                    $"Node '{node}' epoch {epoch} cannot register a {kind} global save while {current.State}"
                );
            RequireWorldAuthority(node, epoch, id.Generation);
            if (
                id.Sequence < 1
                || sizeBytes < 0
                || string.IsNullOrWhiteSpace(checksum)
                || string.IsNullOrWhiteSpace(location)
            )
                throw new ArgumentException(
                    "A global save requires a positive sequence, non-negative size, checksum, and location"
                );

            string key = GlobalKey(id);
            if (_state.GlobalSaves.TryGetValue(key, out GlobalSaveRegistration? old))
            {
                if (
                    old.Kind != kind
                    || old.SizeBytes != sizeBytes
                    || old.Checksum != checksum
                    || old.ClusterTime != clusterTime
                )
                    throw new RegistryConflictException(
                        $"Global save {id} is already registered differently"
                    );
                if (old.Locations.Contains(location))
                    return Snapshot(old); // KI-15: never hand out the live registration
                old.Locations.Add(location);
                string again = RegisteringHolder(
                    node,
                    location,
                    host => HostStorePath(RunRoot, host, id)
                );
                old.LocationHolders[location] = again;
                if (again == node && !string.IsNullOrWhiteSpace(control))
                    old.HolderEndpoints[node] = control;
                Touch(old);
                Persist();
                return Snapshot(old); // KI-15: never hand out the live registration
            }

            RequireNewerSequence(
                $"Global save {id}",
                id.Sequence,
                _state
                    .GlobalSaves.Values.Where(x => x.SaveId.Generation == id.Generation)
                    .Select(x => x.SaveId.Sequence)
                    .DefaultIfEmpty(0)
                    .Max()
            );

            var save = new GlobalSaveRegistration(
                id,
                node,
                epoch,
                kind,
                sizeBytes,
                checksum,
                clusterTime,
                [location],
                _clock()
            );
            string holder = RegisteringHolder(
                node,
                location,
                host => HostStorePath(RunRoot, host, id)
            );
            save.LocationHolders[location] = holder;
            if (holder == node && !string.IsNullOrWhiteSpace(control))
                save.HolderEndpoints[node] = control;
            _state.GlobalSaves[key] = save;
            Persist();
            return Snapshot(save); // KI-15: never hand out the live registration
        }
    }

    public VoxelBaseRegistration RegisterVoxelBase(
        string storageName,
        long baseVersion,
        long tailSequence,
        string node,
        long epoch,
        long authorityGeneration,
        long sizeBytes,
        string checksum,
        string location
    )
    {
        lock (_lock)
        {
            NodeRegistration current = RequireActiveNode(node, epoch);
            RequireWorldAuthority(node, epoch, authorityGeneration);
            if (current.LeaseExpires <= _clock() || !WorldAuthorityLive())
                throw new RegistryConflictException(
                    $"World Authority generation {authorityGeneration} is fenced"
                );
            if (
                string.IsNullOrWhiteSpace(storageName)
                || baseVersion < 0
                || tailSequence < 0
                || sizeBytes < 0
                || string.IsNullOrWhiteSpace(checksum)
                || string.IsNullOrWhiteSpace(location)
            )
                throw new ArgumentException(
                    "A voxel base requires storage, non-negative versions and size, checksum, and location"
                );
            string key = VoxelBaseKey(storageName, baseVersion);
            if (_state.VoxelBases.TryGetValue(key, out VoxelBaseRegistration? old))
            {
                if (
                    old.TailSequence != tailSequence
                    || old.SizeBytes != sizeBytes
                    || !old.Checksum.Equals(checksum, StringComparison.OrdinalIgnoreCase)
                    || old.Location != location
                )
                {
                    // SE-2308: after a restore the catalog names a holder no running node is (an earlier World
                    // Authority identity), so nodes on other hosts have nowhere to fetch the base from. Only the
                    // current World Authority gets here, and it takes the base over with the same bytes from its
                    // own root.
                    bool takeover =
                        old.Node != node
                        && old.TailSequence == tailSequence
                        && old.SizeBytes == sizeBytes
                        && old.Checksum.Equals(checksum, StringComparison.OrdinalIgnoreCase);
                    if (!takeover)
                        throw new RegistryConflictException(
                            $"Voxel base {storageName}/{baseVersion} is already registered differently"
                        );
                    old = old with
                    {
                        Node = node,
                        Epoch = epoch,
                        AuthorityGeneration = authorityGeneration,
                        Location = location,
                    };
                    _state.VoxelBases[key] = old;
                    Persist();
                }
                return old;
            }
            long latest = _state
                .VoxelBases.Values.Where(x => x.StorageName == storageName)
                .Select(x => x.BaseVersion)
                .DefaultIfEmpty(-1)
                .Max();
            if (baseVersion <= latest)
                throw new RegistryConflictException(
                    $"Voxel base {storageName}/{baseVersion} is older than {latest}"
                );
            if (
                _state.VoxelJournals.TryGetValue(storageName, out VoxelJournalRegistration? journal)
                && tailSequence < journal.TailSeq
            )
                throw new RegistryConflictException(
                    $"Voxel base {storageName}/{baseVersion} cannot precede journal tail {journal.TailSeq}"
                );
            var registration = new VoxelBaseRegistration(
                storageName,
                baseVersion,
                tailSequence,
                node,
                epoch,
                authorityGeneration,
                sizeBytes,
                checksum,
                location,
                _clock()
            );
            _state.VoxelBases[key] = registration;
            Persist();
            return registration;
        }
    }

    public VoxelJournalRegistration ReportVoxelJournal(
        VoxelRef watermark,
        string node,
        long epoch,
        long authorityGeneration
    )
    {
        lock (_lock)
        {
            NodeRegistration current = RequireLiveNode(node, epoch);
            RequireWorldAuthority(node, epoch, authorityGeneration);
            if (current.LeaseExpires <= _clock() || !WorldAuthorityLive())
                throw new RegistryConflictException(
                    $"World Authority generation {authorityGeneration} is fenced"
                );
            if (
                string.IsNullOrWhiteSpace(watermark.StorageName)
                || watermark.BaseVersion < 0
                || watermark.TailSeq < 0
                || !_state.VoxelBases.TryGetValue(
                    VoxelBaseKey(watermark.StorageName, watermark.BaseVersion),
                    out VoxelBaseRegistration? basis
                )
                || watermark.TailSeq < basis.TailSequence
            )
                throw new ArgumentException(
                    "Voxel journal watermark requires a catalogued base and a valid tail"
                );
            bool known = _state.VoxelJournals.TryGetValue(
                watermark.StorageName,
                out VoxelJournalRegistration? old
            );
            if (
                known
                && (watermark.BaseVersion < old!.BaseVersion || watermark.TailSeq < old.TailSeq)
            )
            {
                // SE-2123: within one World Authority generation the watermark only moves forward. A newer
                // generation reports what its journal holds after a restart, and that is the state the cluster
                // runs on: a crash can lose the journal's last entries after the Registry catalogued them, and a
                // backup restore brings back a journal older than the Registry's row. Refusing it kept the old
                // generation's row for good, every keep-world stop then counted the storage as unsaved, and the
                // World Authority could never catch up. The new generation takes the row; its base must still be
                // catalogued and its tail at or above that base's (checked above).
                if (authorityGeneration <= old.AuthorityGeneration)
                    throw new RegistryConflictException(
                        $"Voxel journal watermark for {watermark.StorageName} cannot move backward"
                    );
                // SE-2661: from another World Authority slot the entries above the new tail are in that slot's data dir
                // only, so they are lost. Refusing would not bring them back and would stall the storage (SE-2123);
                // the warning and event make the loss visible instead.
                bool otherSlot = old.Node != node;
                Console.WriteLine(
                    (otherSlot ? "WARNING: " : "")
                        + $"Voxel journal watermark for {watermark.StorageName} moves back from {old.BaseVersion}/{old.TailSeq} (World Authority generation {old.AuthorityGeneration}"
                        + (otherSlot ? $", slot {old.Node}" : "")
                        + $") to {watermark.BaseVersion}/{watermark.TailSeq} (generation {authorityGeneration}"
                        + (
                            otherSlot
                                ? $", slot {node}; the other slot's journal tail is dropped"
                                : ""
                        )
                        + ")"
                );
                if (otherSlot)
                    Emit(
                        "voxel.journal.dropped",
                        watermark.StorageName,
                        new Dictionary<string, string>
                        {
                            ["from"] = old.Node,
                            ["to"] = node,
                            ["oldTail"] = old.TailSeq.ToString(
                                System.Globalization.CultureInfo.InvariantCulture
                            ),
                            ["newTail"] = watermark.TailSeq.ToString(
                                System.Globalization.CultureInfo.InvariantCulture
                            ),
                        }
                    );
            }
            if (
                old is { AuthorityGeneration: var generation }
                && generation == authorityGeneration
                && old.BaseVersion == watermark.BaseVersion
                && old.TailSeq == watermark.TailSeq
            )
                return old;
            var registration = new VoxelJournalRegistration(
                watermark.StorageName,
                watermark.BaseVersion,
                watermark.TailSeq,
                node,
                epoch,
                authorityGeneration,
                _clock()
            );
            _state.VoxelJournals[watermark.StorageName] = registration;
            Persist();
            return registration;
        }
    }

    public VoxelBaseRegistration[] VoxelBases()
    {
        lock (_lock)
            return _state
                .VoxelBases.Values.OrderBy(x => x.StorageName)
                .ThenBy(x => x.BaseVersion)
                .ToArray();
    }

    /// <summary>
    /// The voxel base catalog as served over HTTP: each registration is augmented with the holder
    /// node's current control endpoint so a node without the base on its own root can fetch it
    /// directly instead of trusting a foreign absolute path.
    /// </summary>
    public object[] VoxelBaseCatalog()
    {
        lock (_lock)
            return _state
                .VoxelBases.Values.OrderBy(x => x.StorageName)
                .ThenBy(x => x.BaseVersion)
                .Select(x =>
                    (object)
                        new
                        {
                            x.StorageName,
                            x.BaseVersion,
                            x.TailSequence,
                            x.Node,
                            x.Epoch,
                            x.AuthorityGeneration,
                            x.SizeBytes,
                            x.Checksum,
                            x.Location,
                            x.Created,
                            HolderEndpoint = _state.Nodes.TryGetValue(
                                x.Node,
                                out NodeRegistration? holder
                            )
                            && holder.State == NodeState.Active
                                ? holder.ControlEndpoint
                                : null,
                        }
                )
                .ToArray();
    }

    public VoxelJournalRegistration[] VoxelJournals()
    {
        lock (_lock)
            return _state.VoxelJournals.Values.OrderBy(x => x.StorageName).ToArray();
    }

    /// <summary>
    /// Records how far a regular node has applied a storage's voxel journal. The World Authority reads these to
    /// pick a truncation cut that no live replica has yet to fetch, so the report is a safety input, not bookkeeping:
    /// within one epoch it must never move backward, while a new epoch may restart lower because the node rebuilt
    /// from a catalogued base whose tail is itself a safe floor.
    /// </summary>
    public VoxelReplicaRegistration ReportVoxelReplica(
        string storageName,
        string node,
        long epoch,
        long applied
    )
    {
        return ReportVoxelReplicas(
                node,
                epoch,
                new Dictionary<string, long> { [storageName] = applied }
            )
            .Single();
    }

    public VoxelReplicaRegistration[] ReportVoxelReplicas(
        string node,
        long epoch,
        Dictionary<string, long> applied
    )
    {
        lock (_lock)
        {
            RequireRegularActiveNode(node, epoch);
            if (applied.Count == 0)
                throw new ArgumentException("Empty voxel replica report");
            var rows = new List<VoxelReplicaRegistration>(applied.Count);
            var now = _clock();
            // Validate every row before advancing any cut. A rejected batch must be safe to retry.
            foreach (var (storage, sequence) in applied)
            {
                if (string.IsNullOrWhiteSpace(storage) || sequence < 0)
                    throw new ArgumentException(
                        "Voxel replica watermark requires a storage and a non-negative applied sequence"
                    );
                if (
                    _state.VoxelReplicas.TryGetValue(storage + "|" + node, out var old)
                    && old.Epoch == epoch
                    && sequence < old.Applied
                )
                    throw new RegistryConflictException(
                        $"Voxel replica watermark for {storage} on {node} cannot move backward within epoch {epoch}"
                    );
                rows.Add(new VoxelReplicaRegistration(storage, node, epoch, sequence, now));
            }
            foreach (var row in rows)
                _state.VoxelReplicas[row.StorageName + "|" + node] = row;
            Persist();
            return rows.ToArray();
        }
    }

    /// <summary>
    /// Watermarks of currently admitted, lease-live regular nodes at their current epoch. Rows from dead nodes or
    /// stale epochs are omitted rather than returned: a returning node reloads from the newest catalogued base, so
    /// its old watermark says nothing about what it still needs from the journal.
    /// </summary>
    public VoxelReplicaRegistration[] VoxelReplicas()
    {
        lock (_lock)
            return _state
                .VoxelReplicas.Values.Where(x =>
                    _state.Nodes.TryGetValue(x.Node, out NodeRegistration? node)
                    && node.State == NodeState.Active
                    && node.Role == NodeRole.Regular
                    && node.Epoch == x.Epoch
                    && node.LeaseExpires > _clock()
                )
                .OrderBy(x => x.StorageName)
                .ThenBy(x => x.Node)
                .ToArray();
    }

    public GlobalSaveRegistration RegisterGlobalHolder(
        GlobalSaveId id,
        string node,
        long epoch,
        long sizeBytes,
        string checksum,
        string location,
        string control
    )
    {
        lock (_lock)
        {
            RequireLiveNode(node, epoch);
            if (
                !_state.GlobalSaves.TryGetValue(GlobalKey(id), out GlobalSaveRegistration? save)
                || save.SizeBytes != sizeBytes
                || save.Checksum != checksum
            )
                throw new RegistryConflictException(
                    $"Replica holder metadata does not match global save {id}"
                );
            if (string.IsNullOrWhiteSpace(location) || string.IsNullOrWhiteSpace(control))
                throw new ArgumentException("Replica location and control endpoint are required");
            save.Locations.Add(location);
            string holder = RegisteringHolder(
                node,
                location,
                host => HostStorePath(RunRoot, host, id)
            );
            save.LocationHolders[location] = holder;
            if (holder == node)
                save.HolderEndpoints[node] = control;
            Touch(save);
            _replicaReservations.Remove(GlobalReservationKey(id));
            Persist();
            return Snapshot(save);
        }
    }

    /// <summary>
    /// T-0399: a holder takes back its copy of a global save. Holders were only ever added (RegisterGlobalHolder), so a
    /// copy that tore or rotted after its verify kept counting toward the two holders and was offered as a source; the
    /// node's scrub (PartitionPersistence.ScrubGlobals) finds it and calls this. Drops exactly the location the node
    /// names, and only while it is held by that node - or by its host, when the location is its host's store path (the
    /// same mapping as the register call) - so ReplicaWork sees one usable holder fewer and hands out a fresh copy.
    /// Idempotent: an unknown global, location or holder changes nothing (false).
    /// </summary>
    public bool WithdrawGlobalHolder(GlobalSaveId id, string node, long epoch, string location)
    {
        lock (_lock)
        {
            RequireLiveNode(node, epoch);
            if (string.IsNullOrWhiteSpace(location))
                throw new ArgumentException("A withdrawn replica names its location");
            if (
                !_state.GlobalSaves.TryGetValue(GlobalKey(id), out GlobalSaveRegistration? save)
                || !save.LocationHolders.TryGetValue(location, out string? held)
                || held
                    != RegisteringHolder(node, location, host => HostStorePath(RunRoot, host, id))
            )
                return false;
            save.Locations.Remove(location);
            save.LocationHolders.Remove(location);
            if (!save.LocationHolders.ContainsValue(held))
                save.HolderEndpoints.Remove(held);
            Touch(save);
            Persist();
            Console.WriteLine(
                $"registry: global save {id.Generation}/{id.Sequence}: holder {held} withdrew {location} (reported by {node}, T-0399)"
            );
            return true;
        }
    }

    /// <summary>A save registration whose mutable collections are copies.
    ///
    /// KI-15: the query methods below materialise the OUTER sequence under the
    /// lock and then hand the registrations themselves to the HTTP layer, which
    /// serialises them AFTER the lock is gone. Their Locations / LocationHolders
    /// / HolderEndpoints / CorruptHolders are live objects, so a concurrent
    /// RegisterHolder or ReportCorruption throws "Collection was modified"
    /// inside System.Text.Json and the caller gets a 500 - which put every
    /// node's replica pump into a permanent 1/s retry loop and quietly left
    /// every save with a single holder. ToArray() on the outside is not a
    /// snapshot of the inside.</summary>
    private static SaveRegistration Snapshot(SaveRegistration save) =>
        save with
        {
            Locations = [.. save.Locations],
            LocationHolders = new Dictionary<string, string>(save.LocationHolders),
            HolderEndpoints = new Dictionary<string, string>(save.HolderEndpoints),
            CorruptHolders = [.. save.CorruptHolders],
            DeletedLocations =
                save.DeletedLocations == null
                    ? null
                    : new Dictionary<string, DateTimeOffset>(save.DeletedLocations),
            TrimmedLocations =
                save.TrimmedLocations == null
                    ? null
                    : new Dictionary<string, string>(save.TrimmedLocations),
        };

    private static GlobalSaveRegistration Snapshot(GlobalSaveRegistration save) =>
        save with
        {
            Locations = [.. save.Locations],
            LocationHolders = new Dictionary<string, string>(save.LocationHolders),
            HolderEndpoints = new Dictionary<string, string>(save.HolderEndpoints),
        };

    public ReplicaDirective[] ReplicaWork(string node, long epoch)
    {
        lock (_lock)
        {
            NodeRegistration requester = RequireLiveNode(node, epoch);
            // Only global saves are copied here (SE-2946); a draining (Closed) node still takes those.
            DateTimeOffset now = _clock();
            HashSet<GlobalSaveId>? required = GlobalReplicasRequired();
            GlobalSaveRegistration? global = _state
                .GlobalSaves.Values.Where(item =>
                    !item.PendingDelete
                    && (required == null || required.Contains(item.SaveId))
                    && !GlobalReservedByOther(item.SaveId, node, now)
                    && (
                        _hostStore && HeldByHost(item.LocationHolders)
                            ? HostNeedsGlobal(item, node)
                            : !item.LocationHolders.Values.Contains(node)
                                && item.LocationHolders.Values.Where(GlobalHolderUsable)
                                    .Distinct()
                                    .Count() < 2
                                // SE-2660: only a global this node can copy, so one without a source holds up no other
                                && GlobalSources(item, node).Length > 0
                    )
                )
                .OrderByDescending(item => item.SaveId.Generation)
                .ThenByDescending(item => item.SaveId.Sequence)
                .FirstOrDefault();
            if (global == null || !_globalBudget.Available(GlobalBytesPerSecond, now))
                return [];
            HolderSource[] globalSources =
                _hostStore && HeldByHost(global.LocationHolders)
                    ? HostGlobalSources(global)
                    : GlobalSources(global, node);
            if (globalSources.Length == 0)
                return [];
            _globalBudget.Spend(global.SizeBytes);
            _replicaReservations[GlobalReservationKey(global.SaveId)] = (
                node,
                now + ReplicaReservation
            );
            return
            [
                new ReplicaDirective(
                    new SaveId(0, global.SaveId.Generation, global.SaveId.Sequence),
                    global.SizeBytes,
                    global.Checksum,
                    globalSources,
                    Global: true
                ),
            ];
        }
    }

    /// <summary>
    /// Where <paramref name="node"/> can copy a global save from: each usable holder's endpoint. SE-2660: a parked World
    /// Authority slot (its row Empty or Dead with its lease lapsed, while a standby or between starts) has no process
    /// that serves files, and its row keeps the endpoints of its last registration. Its catalogued file is offered to
    /// a node on the same host instead, which reads it from disk; a node on another host gets no source from it.
    /// </summary>
    private HolderSource[] GlobalSources(GlobalSaveRegistration global, string node)
    {
        var sources = new List<HolderSource>();
        foreach (var (location, holder) in global.LocationHolders)
        {
            if (!GlobalHolderUsable(holder) || sources.Any(source => source.Holder == holder))
                continue;
            if (ParkedWorldAuthority(holder) is { } parked)
            {
                if (
                    _state.Nodes.TryGetValue(node, out NodeRegistration? requester)
                    && string.Equals(
                        HostKey(parked),
                        HostKey(requester),
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                    sources.Add(new HolderSource(holder, string.Empty, Location: location));
            }
            else if (global.HolderEndpoints.TryGetValue(holder, out string? endpoint))
                sources.Add(new HolderSource(holder, endpoint));
        }
        return [.. sources];
    }

    /// <summary>SE-2660: the row of a World Authority slot with no live process behind it, else null.</summary>
    private NodeRegistration? ParkedWorldAuthority(string holder) =>
        _state.Nodes.TryGetValue(holder, out NodeRegistration? row)
        && row.Role == NodeRole.WA
        && row.State is NodeState.Empty or NodeState.Dead
        && row.LeaseExpires <= _clock()
            ? row
            : null;

    private (
        int Globals,
        int Removals,
        int Snapshots,
        GlobalSaveId? Shutdown,
        int Newest,
        HashSet<GlobalSaveId>? Set
    ) _globalRequired;

    /// <summary>
    /// T-0397 (c): the global saves that must keep two usable node holders, or null = all of them
    /// (<see cref="GlobalReplicaNewest"/> = 0, today). Otherwise the newest N, every snapshot's global reference and the
    /// last clean shutdown's. Under the registry lock; rebuilt only when the catalogue or the snapshot list changed (both
    /// only grow, so their counts are the key), not on every node's poll.
    /// </summary>
    private HashSet<GlobalSaveId>? GlobalReplicasRequired()
    {
        int newest = GlobalReplicaNewest;
        if (newest <= 0)
            return null;
        // SE-1346: retention removes rows, so the count alone can repeat with other saves behind it.
        var key = (
            _state.GlobalSaves.Count,
            _globalRemovals,
            _state.Snapshots.Count,
            _state.LastShutdown?.GlobalRef,
            newest
        );
        if (
            _globalRequired.Set != null
            && (
                _globalRequired.Globals,
                _globalRequired.Removals,
                _globalRequired.Snapshots,
                _globalRequired.Shutdown,
                _globalRequired.Newest
            ) == key
        )
            return _globalRequired.Set;
        HashSet<GlobalSaveId> set = _state
            .GlobalSaves.Values.Where(item => !item.PendingDelete)
            .Select(item => item.SaveId)
            .OrderByDescending(id => id)
            .Take(newest)
            .ToHashSet();
        foreach (SnapshotRegistration snapshot in _state.Snapshots)
            if (snapshot.GlobalRef is GlobalSaveId reference)
                set.Add(reference);
        if (_state.LastShutdown?.GlobalRef is GlobalSaveId shutdown)
            set.Add(shutdown);
        _globalRequired = (key.Item1, key.Item2, key.Item3, key.Item4, key.Item5, set);
        return set;
    }

    /// <summary>T-0397: global copies share the reservation map; partition 0 is never a partition save's id.</summary>
    private static SaveId GlobalReservationKey(GlobalSaveId id) =>
        new(0, id.Generation, id.Sequence);

    private bool GlobalReservedByOther(GlobalSaveId id, string node, DateTimeOffset now) =>
        _replicaReservations.TryGetValue(
            GlobalReservationKey(id),
            out (string Node, DateTimeOffset Until) reservation
        )
        && reservation.Node != node
        && reservation.Until > now;

    /// <summary>
    /// Saves handed to a replicator and not yet registered back, so the next poller is not handed the
    /// same one. Without it every polling node got the same top-ranked save: at 11:44 on e391945 node-1
    /// and node-4 were both directed to 181545:1:1, and the registry held 34,047 saves with FIVE holders
    /// and 8,681 with four while 38,656 had one (T-0222, partition saves then; global copies now). Memory only; an expired or lost reservation
    /// just makes the save eligible again. NOTE: this makes GET /registry/replicas state-changing - a
    /// manual probe of it reserves the answer for the node it named.
    /// </summary>
    private readonly Dictionary<SaveId, (string Node, DateTimeOffset Until)> _replicaReservations =
    [];
    private static readonly TimeSpan ReplicaReservation = TimeSpan.FromSeconds(60);

    /// <summary>T-0296 r2: a lapsed lease that a network window holds (T-0321 P4, <see cref="LeaseHeld"/>) is live for every
    /// reader that would otherwise act on the node as gone - the hold must not mean "alive" to ExpireLeases and "dead" to
    /// another reader. Caller holds _lock.</summary>
    private bool NodeLeaseLive(NodeRegistration node, DateTimeOffset now) =>
        node.LeaseExpires > now || LeaseHeld(node, now);

    /// <summary>Whether the incarnation is registered, Active or Closed, and its lease live (a held lease counts).</summary>
    public bool HasLiveNode(string node, long epoch)
    {
        lock (_lock)
            return _state.Nodes.TryGetValue(node, out NodeRegistration? registration)
                && registration.Epoch == epoch
                && registration.State is NodeState.Active or NodeState.Closed
                && NodeLeaseLive(registration, _clock());
    }

    public GlobalSaveRegistration? NewestGlobalSave()
    {
        lock (_lock)
        {
            GlobalSaveRegistration? save = NewestGlobal();
            return save == null ? null : Snapshot(save);
        }
    }

    /// <summary>
    /// The global save a (replacement) World Authority restores. T-0230: the newest one whose every
    /// holder is KNOWN DEAD is skipped - a WA that died within a second of a periodic save left one
    /// only it held, and the replacement then retried the dead holder and, on another host, could not
    /// boot at all. That costs at most the saves since the last replicated one. A holder that has not
    /// registered yet (cold start, registry rebuild) is not known dead, so a cold start still restores
    /// the newest save. With no such save, the newest one with any location, as before: a readable
    /// foreign path may still serve it.
    /// </summary>
    /// <param name="without">#1270: the save a replacement would restore if this node died now - the World Authority
    /// asks it before it answers a command its newest save holds, since a save only it holds is not recovered.</param>
    public GlobalSaveRegistration? NewestGlobalSaveForRecovery(string? without = null)
    {
        lock (_lock)
        {
            GlobalSaveRegistration[] candidates = _state
                .GlobalSaves.Values.Where(x => !x.PendingDelete && x.Locations.Count != 0)
                .OrderByDescending(x => x.SaveId)
                .ToArray();
            GlobalSaveRegistration? save =
                candidates.FirstOrDefault(x =>
                    x.Locations.Any(location =>
                        !x.LocationHolders.TryGetValue(location, out string? holder)
                        || holder != without && !HolderKnownDead(holder)
                    )
                ) ?? candidates.FirstOrDefault();
            return save == null ? null : ServedGlobal(save);
        }
    }

    public GlobalSaveRegistration[] GlobalSaves()
    {
        lock (_lock)
            return _state
                .GlobalSaves.Values.OrderBy(save => save.SaveId)
                .Select(Snapshot)
                .ToArray();
    }

    public SnapshotRegistration CreateSnapshot(
        string snapshotId,
        SnapshotKind kind,
        long clusterTime,
        SaveId[] partitionRefs,
        string[] dirty,
        GlobalSaveId? globalRef = null,
        VoxelRef[]? voxelRefs = null,
        UnitRef[]? unitRefs = null
    )
    {
        lock (_lock)
        {
            if (
                string.IsNullOrWhiteSpace(snapshotId)
                // SE-2946: no partition save is catalogued.
                || partitionRefs.Length != 0
            )
                throw new ArgumentException("Snapshot requires an id and no partition references");
            if (
                globalRef.HasValue
                && (
                    !_state.GlobalSaves.TryGetValue(
                        GlobalKey(globalRef.Value),
                        out GlobalSaveRegistration? global
                    ) || global.PendingDelete
                )
            )
                throw new ArgumentException("Snapshot global reference is not catalogued");
            voxelRefs = (voxelRefs ?? [])
                .Distinct()
                .OrderBy(reference => reference.StorageName, StringComparer.Ordinal)
                .ToArray();
            if (
                voxelRefs.Any(reference =>
                    !_state.VoxelBases.TryGetValue(
                        VoxelBaseKey(reference.StorageName, reference.BaseVersion),
                        out VoxelBaseRegistration? basis
                    )
                    || reference.TailSeq < basis.TailSequence
                    || !_state.VoxelJournals.TryGetValue(
                        reference.StorageName,
                        out VoxelJournalRegistration? journal
                    )
                    || reference.TailSeq > journal.TailSeq
                )
            )
                throw new ArgumentException("Snapshot voxel reference is not catalogued");
            string[] distinctDirty = dirty.Distinct().ToArray();
            var snapshot = new SnapshotRegistration(
                snapshotId,
                kind,
                clusterTime,
                partitionRefs.Distinct().ToArray(),
                distinctDirty,
                globalRef,
                voxelRefs,
                unitRefs
            );
            SnapshotRegistration? old = _state.Snapshots.FirstOrDefault(x =>
                x.SnapshotId == snapshotId
            );
            if (old != null)
            {
                if (
                    JsonSerializer.Serialize(old with { VoxelRefs = old.VoxelRefs ?? [] })
                    == JsonSerializer.Serialize(snapshot)
                )
                    return old;
                throw new RegistryConflictException(
                    $"Snapshot '{snapshotId}' is already recorded differently"
                );
            }
            if (kind is SnapshotKind.Online or SnapshotKind.CleanShutdown)
            {
                List<string> voxelDirty = [];
                VoxelRef[] current = VoxelCut(voxelDirty);
                if (
                    !voxelRefs.SequenceEqual(current)
                    || voxelDirty.Any(item => !distinctDirty.Contains(item))
                )
                    throw new ArgumentException(
                        "Snapshot requires the exact current voxel cut or matching dirty entries"
                    );
            }
            _state.Snapshots.Add(snapshot);
            Persist();
            return snapshot;
        }
    }

    public SnapshotRegistration CreateOnlineSnapshot(string snapshotId, long clusterTime)
    {
        lock (_lock)
        {
            List<string> dirty = [];
            GlobalSaveId? globalRef = NewestGlobal()?.SaveId;
            if (RequiresGlobalSave() && !globalRef.HasValue)
                dirty.Add("global");
            VoxelRef[] voxelRefs = VoxelCut(dirty);
            UnitRef[] unitRefs = UnitSnapshotRefs(dirty); // SE-2942
            return CreateSnapshot(
                snapshotId,
                SnapshotKind.Online,
                clusterTime,
                [],
                dirty.ToArray(),
                globalRef,
                voxelRefs,
                unitRefs
            );
        }
    }

    /// <summary>A retention pass: snapshots and backup holds past their time go, and the global saves past their retention
    /// get delete directives (SE-2946: there are no partition saves to retain).</summary>
    public DeleteDirective[] PlanRetention()
    {
        lock (_lock)
        {
            // Never plan retention while no holder is usable: at cold start no node has registered yet and every lease
            // has expired, so a pass could not see a single usable copy. T-0340: with host holders the guard reads "no
            // host store is serving" - a stopped node's Empty row says nothing about a store.
            if (
                _hostStore
                    ? !Control.Hosts.Keys.Any(host => StoreState(host) == HostStoreState.Serving)
                    : !_state.Nodes.Keys.Any(HolderUsable)
            )
                return [];
            bool expired = ExpireSnapshots() != 0;
            ExpireBackupHolds();
            List<DeleteDirective> result = PlanGlobalRetention();
            if (expired || result.Count != 0)
                Persist();
            return result.ToArray();
        }
    }

    /// <summary>A node deleted a copy a delete directive named. SE-1346: partition 0 is a global save's copy
    /// (GlobalRetention.cs); there are no partition saves (SE-2946), so any other id is unknown.</summary>
    public bool AcknowledgeDelete(SaveId id, string location)
    {
        lock (_lock)
            return id.Partition == 0 && AcknowledgeGlobalDelete(id, location);
    }

    public DeleteDirective[] PendingDeletes(string node, long epoch)
    {
        lock (_lock)
        {
            RequireNode(node, epoch);
            // T-0340: the node's own copies, and its host's while this node has the host's turn (HostStore.cs).
            string? host = HostDeleteTurn(node);
            // SE-1346: the global copies retention released (GlobalRetention.cs).
            return PendingGlobalDeletes(node, host).ToArray();
        }
    }

    public object Status()
    {
        lock (_lock)
            return new
            {
                lifecycle = Lifecycle(),
                nodes = _state.Nodes.Values.OrderBy(x => x.Node),
                nodePlan = NodePlan(),
                executors = _state.Executors.Values,
                networkIdBlocks = _state.NetworkIdBlocks.Count,
                networkIdBlocksFree = NetworkIdBlocksFree(_state.NetworkIdBlocks),
                networkIdBlocksReclaimed = _state.NetworkIdBlocksReclaimed,
                entityIdRanges = _state.EntityIdRanges.Count,
                nextEntityIdRange = _state.NextEntityIdRange,
                snapshots = _state.Snapshots.Count,
                voxelBases = _state.VoxelBases.Count,
                voxelJournals = _state.VoxelJournals.Count,
                globalSaves = _state.GlobalSaves.Count,
                pendingGlobalDeletes = _state.GlobalSaves.Values.Count(x => x.PendingDelete),
                walRecords = _store.Commits,
                walBytes = _store.WalBytes,
                storeBytes = _store.DatabaseBytes,
                storeAudited = _store.AuditedRows,
                storeAuditRepairs = _store.AuditRepairs,
                hostStore = HostStoreStatus(),
                archivedSaves = _store.ArchivedRows,
            };
    }

    public Admin.ClusterStatus AdminStatus(int connectedClients, bool paused = false)
    {
        lock (_lock)
        {
            ClusterLifecycle lifecycle = Lifecycle();
            WorldAuthority authority = _state.WorldAuthority;
            string[] reasonCodes = AdminReasonCodes(lifecycle, paused);
            return new Admin.ClusterStatus(
                _admission.ClusterId,
                _admission.WorldId,
                Map(lifecycle.Phase),
                Map(lifecycle.Startup),
                lifecycle.ShutdownStarted,
                lifecycle.LastShutdown?.Timestamp,
                lifecycle.ExecutorSilent,
                lifecycle.GlobalSpawnHalted,
                lifecycle.DegradedReasons,
                new Admin.ClusterCounts(
                    connectedClients,
                    _state.Nodes.Count,
                    0, // wire: Partitions, Saves, Handovers and IncompleteHandovers, always 0 since SE-2946
                    0,
                    0,
                    0,
                    _state.Snapshots.Count,
                    _state.VoxelBases.Count,
                    _state.VoxelJournals.Count,
                    _state.GlobalSaves.Values.Count(x => x.PendingDelete),
                    _store.Commits,
                    _store.WalBytes
                ),
                new Admin.WorldAuthorityStatus(
                    authority.Node,
                    authority.Epoch,
                    authority.Generation,
                    authority.LeaseExpires
                ),
                MapNodes(),
                _state
                    .Executors.Values.OrderBy(x => x.Executor)
                    .Select(x => new Admin.ExecutorStatus(x.Executor, x.LastHeartbeat))
                    .ToArray(),
                !paused
                    && AdmissionOpen
                    && lifecycle.Phase is ClusterPhase.Serving or ClusterPhase.Degraded,
                AdminHealth(lifecycle, reasonCodes),
                reasonCodes,
                _clock(),
                _state.ManagedDeployment?.Revision,
                _state.ManagedDeployment is { } managed && ManagedSlotsServe(managed)
            );
        }
    }

    /// <summary>
    /// Stable machine-readable reason codes behind the health severity, one vocabulary for
    /// Quasar's outer state machine: the registry's own degraded reasons plus
    /// lifecycle-level codes. Quasar must never decode internal states or parse messages.
    /// </summary>
    private string[] AdminReasonCodes(ClusterLifecycle lifecycle, bool paused)
    {
        List<string> codes = [.. lifecycle.DegradedReasons];
        if (lifecycle.Phase == ClusterPhase.Bootstrapping)
            codes.Add("bootstrapping");
        if (lifecycle.Phase == ClusterPhase.Draining)
            codes.Add("draining");
        if (lifecycle.Phase == ClusterPhase.Down)
            codes.Add("clusterDown");
        if (paused)
            codes.Add("paused");
        if (_state.Nodes.Values.Any(x => x.State == NodeState.Dead))
            codes.Add("nodeDead");
        if (NetworkIdBlocksFree(_state.NetworkIdBlocks) < NetworkIdBlocksLow)
            codes.Add("networkIdSpaceLow");
        return codes.Distinct().ToArray();
    }

    private static Admin.AdminHealth AdminHealth(ClusterLifecycle lifecycle, string[] reasonCodes)
    {
        // Severe conditions: the cluster is up but cannot make progress or is losing data
        // durability. Transitional phases are warnings, not failures - an intentionally
        // stopped or starting cluster is not "unhealthy", and Quasar maps its own goal state.
        string[] severe =
        [
            "saveFailure",
            "globalSaveStale",
            "globalSpawnFailure",
            "capacityShortfall",
        ];
        if (
            lifecycle.Phase is ClusterPhase.Serving or ClusterPhase.Degraded
            && reasonCodes.Any(severe.Contains)
        )
            return Admin.AdminHealth.Unhealthy;
        return reasonCodes.Length == 0 ? Admin.AdminHealth.Healthy : Admin.AdminHealth.Warning;
    }

    private Admin.NodeStatus[] MapNodes()
    {
        DateTimeOffset now = _clock();
        Dictionary<string, DateTimeOffset> rotation = RotationSchedule(now);
        return _state
            .Nodes.Values.OrderBy(x => x.Node)
            .Select(node =>
            {
                bool spare = node.Spare || _state.SpareNodes.Contains(node.Node);
                NodeSlotPlan? slot =
                    _state.NodePlan.Values.FirstOrDefault(x => x.ObservedNode == node.Node)
                    ?? (
                        _state.NodeControl.Live.ContainsKey(node.Node)
                            ? _state.NodePlan.GetValueOrDefault(node.Node)
                            : null
                    );
                return new Admin.NodeStatus(
                    node.Node,
                    slot?.SlotKey,
                    node.Epoch,
                    Map(node.Role),
                    Map(node.State),
                    node.Endpoint,
                    node.ControlEndpoint,
                    node.Registered,
                    node.LeaseExpires,
                    node.SimulationFrame,
                    0, // wire: QuarantinedPartitions, always 0 since SE-2946
                    slot?.Host ?? node.Host,
                    node.LeaseExpires > now,
                    spare,
                    node is { Role: NodeRole.Regular, State: NodeState.Active, Serving: true }
                    && !spare
                        ? node.Activated ?? node.Registered
                        : null,
                    rotation.TryGetValue(node.Node, out DateTimeOffset due) ? due : null
                );
            })
            .ToArray();
    }

    /// <summary>Fleet view: every registered node incarnation with slot identity and lease freshness.</summary>
    public Admin.NodeStatus[] AdminNodes()
    {
        lock (_lock)
            return MapNodes();
    }

    public Admin.WorldAuthorityStatus AdminWorldAuthority()
    {
        lock (_lock)
        {
            WorldAuthority authority = _state.WorldAuthority;
            return new Admin.WorldAuthorityStatus(
                authority.Node,
                authority.Epoch,
                authority.Generation,
                authority.LeaseExpires
            );
        }
    }

    public long HandoverConfigRevision
    {
        get
        {
            lock (_lock)
                return _state.HandoverConfigRevision;
        }
    }

    /// <summary>The document a node applies: {revision, values}.</summary>
    public HandoverConfigDocument HandoverConfig()
    {
        lock (_lock)
            return Document();
    }

    // wire: nodes before SE-2946 read this; they run units only while it is false.
    internal const string PartitionsEnabledKey = "partitions.enabled";

    /// <summary>The handover config with <see cref="PartitionsEnabledKey"/> false whatever is stored: a node before
    /// SE-2946 defaults it to true. Caller holds _lock.</summary>
    private HandoverConfigDocument Document() =>
        new(
            _state.HandoverConfigRevision,
            new SortedDictionary<string, string>(_state.HandoverConfig)
            {
                [PartitionsEnabledKey] = "false",
            }
        );

    /// <summary>Merges the given keys (a null value removes the key so the node's default returns). Unchanged = no revision bump.</summary>
    public HandoverConfigDocument SetHandoverConfig(IReadOnlyDictionary<string, string?> update)
    {
        lock (_lock)
        {
            List<string> changed = [];
            foreach ((string key, string? value) in update)
            {
                if (string.IsNullOrWhiteSpace(key))
                    throw new ArgumentException("Handover config key must not be empty");
                if (key == PartitionsEnabledKey)
                    throw new ArgumentException(
                        $"{PartitionsEnabledKey} is gone (SE-2946): the cluster runs on units only"
                    );
                if (
                    value == null
                        ? _state.HandoverConfig.Remove(key)
                        : !_state.HandoverConfig.TryGetValue(key, out string? current)
                            || current != value
                )
                {
                    if (value != null)
                        _state.HandoverConfig[key] = value;
                    changed.Add(key + "=" + (value ?? "<default>"));
                }
            }
            if (changed.Count != 0)
            {
                _state.HandoverConfigRevision++;
                Emit(
                    "handover-config.updated",
                    data: new Dictionary<string, string>
                    {
                        ["revision"] = _state.HandoverConfigRevision.ToString(),
                        ["changed"] = string.Join(',', changed),
                    }
                );
                Console.WriteLine(
                    $"handover-config revision={_state.HandoverConfigRevision} changed {string.Join(' ', changed)}"
                );
                Persist();
            }
            return Document();
        }
    }

    public Admin.AdminConfig AdminConfig(TimeSpan leaseTtl)
    {
        lock (_lock)
            return new Admin.AdminConfig(
                _admission.ClusterId,
                _admission.WorldId,
                _admission.ClusterConfigHash,
                _admission.BinaryVersion,
                _admission.ReplicationTypeTableHash,
                _admission.WorldSettingsHash,
                _admission.SyncDistance,
                leaseTtl.TotalSeconds,
                _state.PolicyRevision,
                _state
                    .NodePlan.Values.OrderBy(x => x.SlotKey)
                    .Select(slot => new Admin.AdminSlotSpec(
                        slot.SlotKey,
                        slot.Host,
                        Map(slot.Role),
                        Map(slot.Desired)
                    ))
                    .ToArray()
            );
    }

    /// <summary>
    /// Compare-and-set update of the registry-owned policy: upserts the given slots and
    /// bumps the revision. A stale expected revision is refused so two admins cannot
    /// silently interleave partial policies.
    /// </summary>
    public long AdminSetSlots(long expectedRevision, Admin.AdminSlotSpec[] slots)
    {
        lock (_lock)
        {
            if (expectedRevision != _state.PolicyRevision)
                throw new RegistryConflictException(
                    $"Policy revision {expectedRevision} is stale; current revision is {_state.PolicyRevision}"
                );
            foreach (Admin.AdminSlotSpec slot in slots)
                PutNodeSlot(slot.SlotKey, slot.Host, MapRole(slot.Role), MapGoal(slot.Goal));
            _state.PolicyRevision++;
            Emit(
                "config.updated",
                data: new Dictionary<string, string>
                {
                    ["revision"] = _state.PolicyRevision.ToString(),
                    ["slots"] = string.Join(',', slots.Select(x => x.SlotKey)),
                }
            );
            Persist();
            return _state.PolicyRevision;
        }
    }

    /// <summary>
    /// Provenance-bound force removal (Orchestration §2.2): the caller must name the exact
    /// incarnation the slot currently observes; the executor kills only that process and the
    /// still-wanted slot respawns after it reports the incumbent gone.
    /// </summary>
    public NodeSlotPlan AdminKillNode(string slotKey, string node, long epoch)
    {
        lock (_lock)
        {
            if (!_state.NodePlan.TryGetValue(slotKey, out NodeSlotPlan? slot))
                throw new RegistryConflictException($"Unknown node slot '{slotKey}'");
            if (!string.Equals(slot.ObservedNode, node, StringComparison.Ordinal))
                throw new RegistryConflictException(
                    $"Slot '{slotKey}' observes '{slot.ObservedNode ?? "nothing"}', not '{node}'"
                );
            // An operator kills a node whose lease lapsed too (SE-2343): that is often why it is killed.
            NodeRegistration current = RequireIncarnation(node, epoch);
            slot.IncumbentNode = node;
            slot.IncumbentEpoch = epoch;
            slot.IncumbentAction = NodeIncumbentAction.Kill;
            _state.NodePlanUpdated = _clock();
            Emit(
                "node.kill-requested",
                node,
                new Dictionary<string, string>
                {
                    ["epoch"] = epoch.ToString(),
                    ["slot"] = slotKey,
                    ["state"] = current.State.ToString(),
                }
            );
            Persist();
            return slot;
        }
    }

    private static NodeRole MapRole(Admin.NodeRole value) =>
        value == Admin.NodeRole.WorldAuthority ? NodeRole.WA : NodeRole.Regular;

    private static NodeDesiredState MapGoal(Admin.NodeGoal value) =>
        value switch
        {
            Admin.NodeGoal.Draining => NodeDesiredState.Draining,
            Admin.NodeGoal.Kill => NodeDesiredState.Kill,
            _ => NodeDesiredState.Wanted,
        };

    public Admin.SnapshotSummary[] AdminSnapshots()
    {
        lock (_lock)
            return _state
                .Snapshots.OrderByDescending(x => x.ClusterTime)
                .Select(snapshot => new Admin.SnapshotSummary(
                    snapshot.SnapshotId,
                    snapshot.Kind switch
                    {
                        SnapshotKind.CleanShutdown => Admin.AdminSnapshotKind.CleanShutdown,
                        SnapshotKind.Conversion => Admin.AdminSnapshotKind.Conversion,
                        _ => Admin.AdminSnapshotKind.Online,
                    },
                    snapshot.ClusterTime,
                    snapshot.PartitionRefs.Length,
                    snapshot.GlobalRef != null,
                    snapshot.VoxelRefs?.Length ?? 0,
                    snapshot.Dirty
                ))
                .ToArray();
    }

    public Admin.NodePlan[] AdminNodePlan()
    {
        lock (_lock)
            return NodePlan()
                .Select(slot => new Admin.NodePlan(
                    slot.SlotKey,
                    slot.Host,
                    Map(slot.Role),
                    Map(slot.Desired),
                    Map(slot.Observed),
                    slot.ObservedNode,
                    Map(slot.IncumbentAction),
                    slot.IncumbentNode,
                    slot.IncumbentEpoch,
                    slot.ObservedAt,
                    slot.LastAttemptKey,
                    slot.LastFailure,
                    slot.RetryAt,
                    slot.FailureCount,
                    slot.FailureAlert,
                    slot.SpawnAllowed,
                    slot.Revision
                ))
                .ToArray();
    }

    /// <summary>
    /// Opens a durable admin operation, or replays the one already bound to the idempotency
    /// key. A key reused for a different kind or request fingerprint is a conflict - the
    /// caller must not silently attach a new effect to an old key. Records are WAL-backed
    /// so a retry after a Gateway restart still replays rather than repeats.
    /// </summary>
    public AdminOperationRecord BeginAdminOperation(
        string kind,
        string fingerprint,
        string actor,
        string idempotencyKey,
        string? target,
        out bool created
    )
    {
        lock (_lock)
        {
            created = false;
            AdminOperationRecord? existing = AdminOperationByKey(idempotencyKey);
            if (existing != null)
            {
                if (existing.Kind != kind || existing.Fingerprint != fingerprint)
                    throw new RegistryConflictException(
                        $"Idempotency key is already bound to a different {existing.Kind} request"
                    );
                return existing;
            }
            created = true;
            if (_state.AdminOperations.Count >= 1024)
            {
                AdminOperationRecord evicted =
                    _state
                        .AdminOperations.Values.Where(x => x.State != AdminOperationPhase.Running)
                        .OrderBy(x => x.CreatedAt)
                        .FirstOrDefault()
                    ?? _state.AdminOperations.Values.OrderBy(x => x.CreatedAt).First();
                _state.AdminOperations.Remove(evicted.OperationId);
            }
            DateTimeOffset now = _clock();
            var record = new AdminOperationRecord
            {
                OperationId = Guid.NewGuid().ToString("n"),
                Kind = kind,
                Fingerprint = fingerprint,
                Actor = actor,
                IdempotencyKey = idempotencyKey,
                Target = target,
                State = AdminOperationPhase.Running,
                CreatedAt = now,
                UpdatedAt = now,
            };
            _state.AdminOperations[record.OperationId] = record;
            Emit(
                "operation.begun",
                record.OperationId,
                new Dictionary<string, string> { ["kind"] = kind, ["actor"] = actor }
            );
            Persist();
            return record;
        }
    }

    internal AdminOperationRecord? AdminOperationByKey(string idempotencyKey)
    {
        lock (_lock)
            return _state.AdminOperations.Values.FirstOrDefault(x =>
                x.IdempotencyKey == idempotencyKey
            );
    }

    public AdminOperationRecord CompleteAdminOperation(
        string operationId,
        IReadOnlyDictionary<string, string>? result = null
    ) => FinishAdminOperation(operationId, AdminOperationPhase.Succeeded, result, null, null);

    public AdminOperationRecord FailAdminOperation(
        string operationId,
        string errorCode,
        string errorMessage
    ) =>
        FinishAdminOperation(
            operationId,
            AdminOperationPhase.Failed,
            null,
            errorCode,
            errorMessage
        );

    /// <summary>Reconcile an unconfirmed promotion under its original WA ledger GUID.</summary>
    internal bool ResumePlayerPromotion(string operationId)
    {
        lock (_lock)
        {
            if (
                !_state.AdminOperations.TryGetValue(operationId, out var record)
                || record.Kind != "player-promotion"
                || record.State != AdminOperationPhase.Failed
                || record.ErrorCode != "promotion_uncertain"
            )
                return false;
            record.State = AdminOperationPhase.Running;
            record.ErrorCode = record.ErrorMessage = null;
            record.UpdatedAt = _clock();
            Emit(
                "operation.resumed",
                operationId,
                new Dictionary<string, string> { ["kind"] = record.Kind, ["actor"] = record.Actor }
            );
            Persist();
            return true;
        }
    }

    private AdminOperationRecord FinishAdminOperation(
        string operationId,
        AdminOperationPhase state,
        IReadOnlyDictionary<string, string>? result,
        string? errorCode,
        string? errorMessage
    )
    {
        lock (_lock)
        {
            if (!_state.AdminOperations.TryGetValue(operationId, out AdminOperationRecord? record))
                throw new RegistryConflictException($"Unknown admin operation '{operationId}'");
            if (record.State != AdminOperationPhase.Running)
                return record;
            record.State = state;
            record.Result = result == null ? null : new Dictionary<string, string>(result);
            record.ErrorCode = errorCode;
            record.ErrorMessage = errorMessage;
            record.UpdatedAt = _clock();
            Emit(
                "operation.completed",
                record.OperationId,
                new Dictionary<string, string>
                {
                    ["kind"] = record.Kind,
                    ["state"] = state.ToString(),
                    ["actor"] = record.Actor,
                }
            );
            Persist();
            return record;
        }
    }

    public Admin.AdminOperation? AdminOperationView(string operationId)
    {
        lock (_lock)
            return _state.AdminOperations.TryGetValue(operationId, out AdminOperationRecord? record)
                ? Map(record)
                : null;
    }

    public Admin.AdminOperation[] AdminOperationList(int limit)
    {
        lock (_lock)
            return _state
                .AdminOperations.Values.OrderByDescending(x => x.CreatedAt)
                .Take(Math.Clamp(limit, 1, 1024))
                .Select(Map)
                .ToArray();
    }

    private static Admin.AdminOperation Map(AdminOperationRecord record) =>
        new(
            record.OperationId,
            record.Kind,
            record.State switch
            {
                AdminOperationPhase.Succeeded => Admin.AdminOperationState.Succeeded,
                AdminOperationPhase.Failed => Admin.AdminOperationState.Failed,
                _ => Admin.AdminOperationState.Running,
            },
            record.Actor,
            record.IdempotencyKey,
            record.CreatedAt,
            record.UpdatedAt,
            record.Target,
            record.Result,
            record.ErrorCode == null
                ? null
                : new Admin.AdminError(record.ErrorCode, record.ErrorMessage ?? string.Empty)
        );

    public Admin.RecoveryReadiness AdminRecoveryReadiness()
    {
        lock (_lock)
        {
            var missing = new List<Admin.MissingArtifact>();

            bool globalRequired = RequiresGlobalSave();
            GlobalSaveRegistration? global = globalRequired
                ? _state
                    .GlobalSaves.Values.Where(save =>
                        !save.PendingDelete && SaveHolders(save).Length != 0
                    )
                    .OrderByDescending(save => save.SaveId)
                    .FirstOrDefault()
                : null;
            if (globalRequired && global == null)
                missing.Add(new Admin.MissingArtifact("global", "world-authority"));

            List<string> voxelDirty = [];
            VoxelRef[] voxelCut = VoxelCut(voxelDirty);
            string[] requiredVoxels = _state
                .VoxelBases.Values.Select(item => item.StorageName)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToArray();
            foreach (
                string storage in requiredVoxels.Except(
                    voxelCut.Select(item => item.StorageName),
                    StringComparer.Ordinal
                )
            )
                missing.Add(new Admin.MissingArtifact("voxel", storage));

            SnapshotRegistration? snapshot = _state
                .Snapshots.Where(item => item.Dirty.Length == 0 && SnapshotAvailable(item))
                .OrderByDescending(item => item.ClusterTime)
                .FirstOrDefault();
            Admin.RecoveryPoint? latestPoint =
                snapshot == null
                    ? null
                    : new Admin.RecoveryPoint(
                        snapshot.SnapshotId,
                        snapshot.Kind == SnapshotKind.Online
                            ? Admin.RecoveryConsistency.CutConsistent
                            : Admin.RecoveryConsistency.Quiescent,
                        snapshot.ClusterTime
                    );

            // wire: Quasar reads the partition coverage and age; there are no partitions (SE-2946).
            Admin.ArtifactCoverage partitions = Coverage(0, 0, []);
            Admin.ArtifactCoverage globalState = Coverage(
                globalRequired ? 1 : 0,
                global == null ? 0 : 1,
                global == null ? [] : [SaveHolders(global)]
            );
            Admin.ArtifactCoverage voxels = Coverage(
                requiredVoxels.Length,
                voxelCut.Length,
                voxelCut
                    .Select(reference => new[] { LatestVoxelBase(reference.StorageName).Node })
                    .ToArray()
            );

            var risks = new List<string>();
            if (latestPoint == null)
                risks.Add("noReconstructibleSnapshot");
            UnitReadiness(missing, risks); // SE-2942
            AddReplicaRisk(risks, "globalSingleCopy", globalState);
            AddReplicaRisk(risks, "voxelSingleCopy", voxels);

            Admin.RecoveryReadinessState state =
                missing.Count != 0 ? Admin.RecoveryReadinessState.NotReconstructible
                : risks.Count != 0 ? Admin.RecoveryReadinessState.AtRisk
                : Admin.RecoveryReadinessState.Ready;
            string storePath = Path.Combine(
                Path.GetDirectoryName(_snapshotPath)!,
                RegistryStore.FileName
            );
            DateTimeOffset? checkpoint = File.Exists(storePath)
                ? new DateTimeOffset(File.GetLastWriteTimeUtc(storePath), TimeSpan.Zero)
                : null;
            return new Admin.RecoveryReadiness(
                state,
                latestPoint,
                null,
                global == null ? null : MaxAgeSeconds([global.Created]),
                MaxAgeSeconds(
                    voxelCut.Select(reference =>
                        _state.VoxelJournals[reference.StorageName].Reported
                    )
                ),
                partitions,
                globalState,
                voxels,
                new Admin.RegistryDurability(
                    checkpoint != null,
                    checkpoint,
                    _store.Commits,
                    _store.WalBytes
                ),
                missing.ToArray(),
                risks.ToArray()
            );
        }
    }

    private bool SnapshotAvailable(SnapshotRegistration snapshot) =>
        snapshot.PartitionRefs.Length == 0
        && (!RequiresGlobalSave() || snapshot.GlobalRef.HasValue)
        && (
            !snapshot.GlobalRef.HasValue
            || _state.GlobalSaves.TryGetValue(
                GlobalKey(snapshot.GlobalRef.Value),
                out GlobalSaveRegistration? global
            )
                && !global.PendingDelete
                && SaveHolders(global).Length != 0
        )
        && _state
            .VoxelBases.Values.Select(item => item.StorageName)
            .Distinct(StringComparer.Ordinal)
            .All(storage =>
                (snapshot.VoxelRefs ?? []).Any(reference => reference.StorageName == storage)
            )
        && (snapshot.VoxelRefs ?? []).All(reference =>
            _state.VoxelBases.ContainsKey(
                VoxelBaseKey(reference.StorageName, reference.BaseVersion)
            )
            && _state.VoxelJournals.TryGetValue(
                reference.StorageName,
                out VoxelJournalRegistration? journal
            )
            && journal.BaseVersion == reference.BaseVersion
            && journal.TailSeq >= reference.TailSeq
        );

    private Admin.ArtifactCoverage Coverage(int required, int covered, string[][] holders)
    {
        if (required == 0)
            return new Admin.ArtifactCoverage(0, 0, 0, 0);
        int minimumCopies = holders.Length == 0 ? 0 : holders.Min(items => items.Length);
        int minimumHosts =
            holders.Length == 0
                ? 0
                : holders.Min(items =>
                    items.Select(HostForHolder).Distinct(StringComparer.OrdinalIgnoreCase).Count()
                );
        return new Admin.ArtifactCoverage(required, covered, minimumCopies, minimumHosts);
    }

    private string HostForHolder(string holder) =>
        _state
            .NodePlan.Values.FirstOrDefault(slot =>
                string.Equals(slot.ObservedNode, holder, StringComparison.Ordinal)
            )
            ?.Host
        ?? "unknown";

    private static void AddReplicaRisk(
        List<string> risks,
        string code,
        Admin.ArtifactCoverage coverage
    )
    {
        if (
            coverage.Required != 0
            && coverage.Covered == coverage.Required
            && (coverage.MinimumCopies < 2 || coverage.MinimumDistinctHosts < 2)
        )
            risks.Add(code);
    }

    private long? MaxAgeSeconds(IEnumerable<DateTimeOffset> timestamps)
    {
        DateTimeOffset[] values = timestamps.ToArray();
        return values.Length == 0
            ? null
            : (long)Math.Max(0, values.Max(timestamp => (_clock() - timestamp).TotalSeconds));
    }

    private string[] SaveHolders(SaveRegistration save) =>
        save
            .LocationHolders.Values.Where(holder => !save.CorruptHolders.Contains(holder))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    private static string[] SaveHolders(GlobalSaveRegistration save) =>
        save.LocationHolders.Values.Distinct(StringComparer.Ordinal).ToArray();

    private VoxelBaseRegistration LatestVoxelBase(string storageName) =>
        _state
            .VoxelBases.Values.Where(item => item.StorageName == storageName)
            .OrderByDescending(item => item.BaseVersion)
            .First();

    private static Admin.ClusterPhase Map(ClusterPhase value) =>
        value switch
        {
            ClusterPhase.Bootstrapping => Admin.ClusterPhase.Bootstrapping,
            ClusterPhase.Serving => Admin.ClusterPhase.Serving,
            ClusterPhase.Degraded => Admin.ClusterPhase.Degraded,
            ClusterPhase.Draining => Admin.ClusterPhase.Draining,
            ClusterPhase.Down => Admin.ClusterPhase.Down,
            _ => throw new ArgumentOutOfRangeException(nameof(value)),
        };

    private static Admin.StartupKind Map(StartupKind value) =>
        value switch
        {
            StartupKind.Warm => Admin.StartupKind.Warm,
            StartupKind.Recovery => Admin.StartupKind.Recovery,
            _ => throw new ArgumentOutOfRangeException(nameof(value)),
        };

    private static Admin.NodeRole Map(NodeRole value) =>
        value switch
        {
            NodeRole.Regular => Admin.NodeRole.Regular,
            NodeRole.WA => Admin.NodeRole.WorldAuthority,
            _ => throw new ArgumentOutOfRangeException(nameof(value)),
        };

    private static Admin.NodeState Map(NodeState value) =>
        value switch
        {
            NodeState.Active => Admin.NodeState.Active,
            NodeState.Closed => Admin.NodeState.Closed,
            NodeState.Dead => Admin.NodeState.Dead,
            NodeState.Empty => Admin.NodeState.Empty,
            _ => throw new ArgumentOutOfRangeException(nameof(value)),
        };

    private static Admin.NodeGoal Map(NodeDesiredState value) =>
        value switch
        {
            NodeDesiredState.Wanted => Admin.NodeGoal.Wanted,
            NodeDesiredState.Draining => Admin.NodeGoal.Draining,
            NodeDesiredState.Kill => Admin.NodeGoal.Kill,
            _ => throw new ArgumentOutOfRangeException(nameof(value)),
        };

    private static Admin.NodeObservation Map(SpawnState value) =>
        value switch
        {
            SpawnState.Missing => Admin.NodeObservation.Missing,
            SpawnState.Spawning => Admin.NodeObservation.Spawning,
            SpawnState.Ready => Admin.NodeObservation.Ready,
            SpawnState.Failed => Admin.NodeObservation.Failed,
            SpawnState.Gone => Admin.NodeObservation.Gone,
            _ => throw new ArgumentOutOfRangeException(nameof(value)),
        };

    private static Admin.IncumbentAction Map(NodeIncumbentAction value) =>
        value switch
        {
            NodeIncumbentAction.None => Admin.IncumbentAction.None,
            NodeIncumbentAction.Draining => Admin.IncumbentAction.Draining,
            NodeIncumbentAction.Kill => Admin.IncumbentAction.Kill,
            _ => throw new ArgumentOutOfRangeException(nameof(value)),
        };

    /// <summary>
    /// An operator/shutdown commit point: everything pending is written, then the database's WAL is
    /// folded into the main file and truncated (T-0227; the legacy full-snapshot rewrite is gone).
    /// </summary>
    public void Checkpoint()
    {
        lock (_lock)
        {
            EnsurePersistenceHealthy();
            try
            {
                FlushState();
                _store.Checkpoint();
            }
            catch (Exception error)
            {
                _persistenceFailure = error;
                throw;
            }
        }
    }

    /// <summary>
    /// T-0227 migration: the whole replayed legacy state goes into the store in one transaction, the
    /// file is compacted, and the legacy files are renamed aside (kept, never deleted) so this build
    /// never reads them again and an operator can still inspect them.
    /// </summary>
    private void MigrateLegacyFiles()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        _store.ResetAll();
        _store.Write(_state);
        _store.Checkpoint();
        _store.Compact();
        string suffix =
            ".migrated-"
            + DateTime.UtcNow.ToString(
                "yyyyMMdd-HHmmss",
                System.Globalization.CultureInfo.InvariantCulture
            );
        foreach (string legacy in new[] { _snapshotPath, _walPath })
            if (File.Exists(legacy))
                File.Move(legacy, legacy + suffix);
        Console.WriteLine(
            $"Registry migrated to {RegistryStore.FileName} in {clock.ElapsedMilliseconds} ms: "
                + $"{_state.Partitions.Count} partitions, {_state.Saves.Count} saves, {_state.Lineage.Count} lineage records; "
                + $"legacy files renamed *{suffix}"
        );
    }

    public void Dispose()
    {
        // Docs/StateDurability.md: the interval is a ceiling on BACKGROUND flushing. A
        // deliberate close is a commit point, so the pending mutation goes down here rather
        // than being the one minute the rule says we may lose.
        try
        {
            lock (_lock)
                if (_dirty)
                    FlushState();
        }
        catch (Exception error)
        {
            Console.WriteLine("WARNING: final registry flush failed: " + error.Message);
        }
        _store.Dispose();
    }

    // An Empty node exited cleanly after registering its finals: its files are complete and
    // checksummed, so its locations stay usable (its lease has necessarily lapsed - it stopped
    // heartbeating). Excluding them made a drain Final unreachable milliseconds after release,
    // and recovery silently restored a stale Periodic instead (P1-DRAIN-01, lost character).
    // T-0348: a Dead node's registered files are complete too (registered after the rename), but nothing says its host
    // is still there, so it is usable only while it is a gone holder with a live proxy on its host (GoneHolders.cs).
    // T-0340: a host holder is usable while a node of its host can serve its files (HostStore.cs); so is a legacy
    // holder whose row was released (step 6), through a proxy on the host its files lie on.
    private bool HolderUsable(string holder) =>
        _hostStore && IsHostHolder(holder)
            ? StoreState(HostOfHolder(holder)!) == HostStoreState.Serving
        : _state.Nodes.TryGetValue(holder, out NodeRegistration? node)
            ? GlobalHolderUsable(node) || DeadHolderServed(node)
        : ReleasedHolderServed(holder);

    /// <summary>The holder test for GLOBAL saves, and <see cref="HolderUsable"/> without T-0348's Dead holders: a global
    /// save has no proxied fetch (its replica directive names the holder's own endpoint), so a Dead holder serves none.
    /// T-0340: a host holder is judged by its store.</summary>
    private bool GlobalHolderUsable(string holder) =>
        _hostStore && IsHostHolder(holder)
            ? HolderUsable(holder)
            : _state.Nodes.TryGetValue(holder, out NodeRegistration? node)
                && GlobalHolderUsable(node);

    private bool GlobalHolderUsable(NodeRegistration node) =>
        node.State == NodeState.Empty
        || (node.State is NodeState.Active or NodeState.Closed && node.LeaseExpires > _clock());

    /// <summary>Registered and gone: Dead, or Active/Closed with a lapsed lease. Unlike
    /// <see cref="HolderUsable"/>, an unregistered holder is unknown rather than unusable.</summary>
    private bool HolderKnownDead(string holder) =>
        _state.Nodes.TryGetValue(holder, out NodeRegistration? node)
        && (
            node.State == NodeState.Dead
            || (
                node.State is NodeState.Active or NodeState.Closed && !NodeLeaseLive(node, _clock())
            )
        );

    private GlobalSaveRegistration? NewestGlobal() =>
        _state
            .GlobalSaves.Values.Where(x =>
                x.SaveId.Generation == _state.WorldAuthority.Generation
                && !x.PendingDelete
                && x.Locations.Any(location =>
                    x.LocationHolders.TryGetValue(location, out string? holder)
                    && (
                        _hostStore && IsHostHolder(holder)
                            ? HolderUsable(holder)
                            : !x.HolderEndpoints.ContainsKey(holder) || GlobalHolderUsable(holder)
                    )
                )
            )
            .OrderByDescending(x => x.SaveId)
            .FirstOrDefault();

    private GlobalSaveRegistration? ShutdownGlobalSave() =>
        _state
            .GlobalSaves.Values.Where(x =>
                x.SaveId.Generation == _state.WorldAuthority.Generation
                && x.Kind == SaveKind.Final
                && !x.PendingDelete
                && x.Locations.Count != 0
                && (!_state.ShutdownStarted.HasValue || x.Created >= _state.ShutdownStarted.Value)
            )
            .OrderByDescending(x => x.SaveId)
            .FirstOrDefault()
        ?? StandingGlobalSave();

    /// <summary>
    /// SE-892: the Final save of the clean stop this process started from, while it still is the global state. Each World
    /// Authority gets a new generation when it registers, and another when it dies, so an unchanged generation says none has
    /// run since that stop and nothing global can be unsaved. Without this, an update whose nodes all died at startup stopped
    /// dirty ("global") although nothing had run. A Recovery start never qualifies, and neither does a respawned Gateway:
    /// it can have lost the row of an authority that ran, as a coalesced flush covers up to a minute.
    /// </summary>
    private GlobalSaveRegistration? StandingGlobalSave()
    {
        if (
            _startedFromGlobal is not GlobalSaveId id
            || id.Generation != _state.WorldAuthority.Generation
            || !_state.GlobalSaves.TryGetValue(GlobalKey(id), out GlobalSaveRegistration? save)
            || save.Kind != SaveKind.Final
            || save.PendingDelete
            || save.Locations.Count == 0
            || _state.GlobalSaves.Values.Any(x => x.SaveId.CompareTo(id) > 0)
        )
            return null;
        return save;
    }

    private bool RequiresGlobalSave() =>
        _state.WorldAuthority.Generation > 0 || _state.GlobalSaves.Count != 0;

    private bool IsWarmShutdown(ShutdownMarker? marker)
    {
        if (marker is not { Dirty.Length: 0 })
            return false;
        // SE-2942: every unit's save is still the one the stop named.
        if (!UnitsMatchManifest(marker))
            return false;
        List<string> voxelDirty = [];
        VoxelRef[] voxelRefs = VoxelCut(voxelDirty);
        if (
            voxelDirty.Count != 0
            || marker.VoxelRefs != null
                && !marker
                    .VoxelRefs.OrderBy(x => x.StorageName, StringComparer.Ordinal)
                    .SequenceEqual(voxelRefs)
        )
            return false;
        // A marker that names partition saves predates the conversion: there is nothing it could stand for.
        if (marker.Manifest.Length != 0)
            return false;
        if (!RequiresGlobalSave())
            return marker.GlobalRef == null;
        if (
            !marker.GlobalRef.HasValue
            || !_state.GlobalSaves.TryGetValue(
                GlobalKey(marker.GlobalRef.Value),
                out GlobalSaveRegistration? save
            )
        )
            return false;
        return save.SaveId.Generation == _state.WorldAuthority.Generation
            && save.Kind == SaveKind.Final
            && !save.PendingDelete
            && save.Locations.Count != 0;
    }

    /// <param name="waitable">Only what the shutdown can still wait for. An offline unit, or one whose owner is lost,
    /// gets no new save, so waiting for it only runs the stop to its timeout, and the gateway gets SIGKILLed (T-0223).
    /// It stays in the marker's dirty list, so the next start is a Recovery start.</param>
    private string[] ShutdownDirtyState(bool waitable = false)
    {
        List<string> dirty = [];
        if (RequiresGlobalSave() && ShutdownGlobalSave() == null)
            dirty.Add("global");
        VoxelCut(dirty);
        dirty.AddRange(UnitShutdownDirty(waitable)); // SE-2942
        return dirty.ToArray();
    }

    private VoxelRef[] VoxelCut(List<string>? dirty = null)
    {
        List<VoxelRef> result = [];
        foreach (
            VoxelBaseRegistration basis in _state
                .VoxelBases.Values.GroupBy(x => x.StorageName)
                .Select(group => group.OrderByDescending(x => x.BaseVersion).First())
                .OrderBy(x => x.StorageName, StringComparer.Ordinal)
        )
        {
            if (
                !_state.VoxelJournals.TryGetValue(
                    basis.StorageName,
                    out VoxelJournalRegistration? journal
                )
                || journal.BaseVersion != basis.BaseVersion
                || journal.TailSeq < basis.TailSequence
                || journal.AuthorityGeneration != _state.WorldAuthority.Generation
            )
                dirty?.Add("voxel:" + basis.StorageName);
            else
                result.Add(new VoxelRef(basis.StorageName, basis.BaseVersion, journal.TailSeq));
        }
        return result.ToArray();
    }

    private static string VoxelBaseKey(string storageName, long baseVersion) =>
        storageName + "\0" + baseVersion;

    private static string NodeKey(NodeRegistration node) => node.Node + ":" + node.Epoch;

    private bool ExecutorSilent()
    {
        if (
            !_state.NodePlan.Values.Any(x =>
                x.Desired == NodeDesiredState.Wanted && x.Observed != SpawnState.Ready
            )
        )
            return false;
        DateTimeOffset last = _state
            .Executors.Values.Select(x => x.LastHeartbeat)
            .DefaultIfEmpty(_state.NodePlanUpdated)
            .Max();
        return _clock() - last >= ExecutorSilence;
    }

    private bool GlobalSpawnHalted()
    {
        NodeSlotPlan[] wanted = _state
            .NodePlan.Values.Where(x => x.Desired == NodeDesiredState.Wanted)
            .ToArray();
        if (wanted.Length < 2)
            return false;
        string? cause = wanted[0].LastFailure;
        return !string.IsNullOrWhiteSpace(cause)
            && wanted.All(x =>
                x.LastFailure == cause && x.Failures.Any(f => _clock() - f <= SpawnFailureWindow)
            );
    }

    private DateTimeOffset? NewestGlobalSaveTime() =>
        _state.GlobalSaves.Values.Select(x => (DateTimeOffset?)x.Created).Max();

    /// <summary>
    /// SE-843: the catalogue stopped advancing on a cluster that otherwise looks healthy, because the World Authority
    /// cannot write or register its global saves. It retries the same save for as long as it lives and captures no
    /// other, so without this nothing showed until a stop waited for a final save that never came (SE-819). The clock
    /// starts no earlier than the authority's registration: a new one has had no chance to save yet.
    /// </summary>
    private bool GlobalSaveIsStale()
    {
        if (
            _state.Phase != ClusterPhase.Serving
            || _state.WorldAuthority.Node is not { } authority
            || !_state.Nodes.TryGetValue(authority, out NodeRegistration? node)
        )
            return false;
        DateTimeOffset newest = NewestGlobalSaveTime() ?? node.Registered;
        return _clock() - (newest > node.Registered ? newest : node.Registered) >= GlobalSaveStale;
    }

    private string[] DegradedReasons()
    {
        List<string> reasons = [];
        if (_state.Nodes.Values.Any(x => x.LastSaveFailure != null && x.State == NodeState.Closed))
            reasons.Add("saveFailure");
        if (GlobalSaveIsStale())
            reasons.Add("globalSaveStale");
        if (ExecutorSilent())
            reasons.Add("executorSilence");
        if (GlobalSpawnHalted())
            reasons.Add("globalSpawnFailure");
        // SE-2663: serving without a region host whose nodes did not come up after a start (or left since).
        if (_state.ManagedDeployment is { } managed && _state.Phase == ClusterPhase.Serving)
            foreach (string host in MissingRegionHosts(managed))
                reasons.Add("regionHostMissing:" + host);
        if (
            _state.NodePlan.Values.Any(x =>
                x.Failures.Count(f => _clock() - f <= SpawnFailureWindow) >= 3
            )
        )
            reasons.Add("spawnFailureAlert");
        return reasons.ToArray();
    }

    private NodeRegistration RequireNode(string node, long epoch)
    {
        NodeRegistration current = RequireIncarnation(node, epoch);
        if (LeaseLapsed(current, _clock()))
            throw new RegistryConflictException(
                $"Node '{node}' epoch {epoch} is dead: its lease lapsed at {current.LeaseExpires:O}"
            );
        return current;
    }

    /// <summary>The request names the current incarnation, whatever its lease.</summary>
    private NodeRegistration RequireIncarnation(string node, long epoch)
    {
        EnsurePersistenceHealthy();
        if (
            !_state.Nodes.TryGetValue(node, out NodeRegistration? current)
            || current.Epoch != epoch
        )
            throw new RegistryConflictException($"Node '{node}' epoch {epoch} is fenced");
        return current;
    }

    /// <summary>
    /// SE-2343: the node's lease lapsed and the next sweep (ExpireLeases) will declare it Dead. Every request reads it
    /// as Dead already: between a lapse and the sweep (up to a second) a node used to be given a recovery claim or a
    /// handover as a live one, and its heartbeat renewed a lease that reconciliation had already taken as gone
    /// (NodeLifecycle finding F3, "LapseIsFinal"). The sweep's own rules decide, so nothing lapses here that the sweep
    /// would keep: a lease held by a network window or the live-process hold, any lease during the start-up hold of a
    /// restarted Gateway, and every lease when the sweep is late enough to shield them first (SE-2298). The
    /// simulation stall kill stays the sweep's alone. Caller holds _lock.
    /// </summary>
    private bool LeaseLapsed(NodeRegistration node, DateTimeOffset now) =>
        node.State is NodeState.Active or NodeState.Closed
        && node.LeaseExpires <= now
        && now >= _expiryHoldUntil
        && !SweepWillShield(now)
        && !LeaseHeld(node, now);

    /// <summary>Active OR Closed: a node the registry is draining still replicates saves and reports
    /// voxel watermarks - refusing those with "is Closed" left every drain final unreplicated in a
    /// full graceful stop and fenced nodes mid-drain (T-0048, 2026-09-06 08:13).</summary>
    private NodeRegistration RequireLiveNode(string node, long epoch)
    {
        NodeRegistration current = RequireNode(node, epoch);
        if (current.State is not (NodeState.Active or NodeState.Closed))
            throw new RegistryConflictException($"Node '{node}' epoch {epoch} is {current.State}");
        return current;
    }

    private NodeRegistration RequireActiveNode(string node, long epoch)
    {
        NodeRegistration current = RequireNode(node, epoch);
        if (current.State != NodeState.Active)
            throw new RegistryConflictException($"Node '{node}' epoch {epoch} is {current.State}");
        return current;
    }

    private NodeRegistration RequireRegularActiveNode(string node, long epoch)
    {
        NodeRegistration current = RequireActiveNode(node, epoch);
        if (current.Role != NodeRole.Regular)
            throw new RegistryConflictException($"World Authority node '{node}' cannot own units");
        return current;
    }

    private bool WorldAuthorityLive()
    {
        WorldAuthority authority = _state.WorldAuthority;
        return authority.Node != null
            && authority.LeaseExpires > _clock()
            && _state.Nodes.TryGetValue(authority.Node, out NodeRegistration? node)
            && node.Epoch == authority.Epoch
            && node.State == NodeState.Active;
    }

    private WorldAuthority RequireWorldAuthority(string node, long epoch, long generation)
    {
        WorldAuthority authority = _state.WorldAuthority;
        if (
            authority.Node != node
            || authority.Epoch != epoch
            || authority.Generation != generation
        )
            throw new RegistryConflictException(
                $"World Authority generation {generation} is fenced"
            );
        return authority;
    }

    /// <summary>
    /// One-time layout migration (Docs/EntityIdRanges.md, Migration): states written before
    /// 2026-08-21 issued ranges as rangeIndex(24) &lt;&lt; 32; the layout is now rangeIndex(32) &lt;&lt; 24.
    /// Old range k covered exactly the new indices k*256 .. k*256+255, so each legacy record is
    /// renumbered to k*256 and the counter is moved past the last legacy range; the other 255
    /// sub-ranges of each legacy range are simply never issued. Idempotent: runs only while the
    /// persisted layout still says 32 offset bits. A fresh state (nothing issued) just adopts
    /// the current layout.
    /// </summary>
    private void MigrateEntityIdRangeLayout()
    {
        if (_state.EntityIdRangeOffsetBits == EntityIdRange.RangeBits)
            return;
        if (_state.EntityIdRangeOffsetBits != 32)
            throw new InvalidDataException(
                $"Registry EntityId range layout has {_state.EntityIdRangeOffsetBits} offset bits; this build understands 32 (legacy) and {EntityIdRange.RangeBits}"
            );
        if (_state.EntityIdRanges.Count > 0 || _state.NextEntityIdRange > 1)
        {
            const uint factor = 1u << (32 - EntityIdRange.RangeBits);
            uint maxLegacy = Math.Max(
                _state.NextEntityIdRange - 1,
                _state.EntityIdRanges.Select(x => x.Index).DefaultIfEmpty(0u).Max()
            );
            if (maxLegacy >= uint.MaxValue / factor)
                throw new InvalidDataException("Legacy EntityId range index too large to renumber");
            List<EntityIdRange> renumbered = _state
                .EntityIdRanges.Select(x => x with { Index = checked(x.Index * factor) })
                .ToList();
            _state.EntityIdRanges = renumbered;
            _state.NextEntityIdRange = checked((maxLegacy + 1) * factor);
            Console.WriteLine(
                $"entity-id ranges migrated from 32 to {EntityIdRange.RangeBits} offset bits: {renumbered.Count} legacy ranges renumbered (index*{factor}), next index {_state.NextEntityIdRange}"
            );
        }
        _state.EntityIdRangeOffsetBits = EntityIdRange.RangeBits;
    }

    private void NormalizeState()
    {
        _state.PluginStore.Validate();
        _state.NodeControl ??= new();
        _state.NodeHistory ??= [];
        // SE-2367: absent in older states; a loaded dictionary has the default comparer.
        _state.LinkLoss = new(_state.LinkLoss ?? [], StringComparer.OrdinalIgnoreCase);
        _state.LinkLossDead ??= [];
        _historyIds = null;
        // Readiness is a live runtime observation, never a persisted startup authorization.
        _state.ManagedProofs.Clear();
        foreach (var node in _state.Nodes.Values)
            node.Serving = false;
        // A Gateway-only restart can retain registrations from before managed hosts were authoritative.
        if (_state.ManagedDeployment is { } managed)
            foreach (var slot in managed.Slots)
                if (
                    _state.Nodes.TryGetValue(slot.Node, out var registered)
                    && registered.Endpoint == slot.Endpoint
                    && registered.Role == slot.Role
                )
                    registered.Host = slot.Host;
        MigrateEntityIdRangeLayout();
        // Range 0 is never issued (EntityId unique bits must never be all zero) and a range is
        // never re-issued: the counter is floored by the highest persisted range.
        _state.NextEntityIdRange = Math.Max(
            Math.Max(1u, _state.NextEntityIdRange),
            _state.EntityIdRanges.Select(x => x.Index + 1).DefaultIfEmpty(1u).Max()
        );
        DateTimeOffset expires = _clock() + _leaseTtl;
        foreach (NodeRegistration node in _state.Nodes.Values)
        {
            if (node.LeaseExpires == default)
                node.LeaseExpires = expires;
            // Simulation progress is volatile (heartbeats no longer spend a WAL record on it), so
            // the recovered timestamp is stale by design; re-arm the stall clocks from boot rather
            // than let hours-old progress drain a node on its first same-frame heartbeat.
            if (node.SimulationProgress != default)
                node.SimulationProgress = _clock();
            if (node.State == NodeState.Closed && node.ForceDrainAt == null)
                node.ForceDrainAt = _clock() + TimeSpan.FromMinutes(15);
        }
        if (
            _state.WorldAuthority.Node != null
            && (
                !_state.Nodes.TryGetValue(
                    _state.WorldAuthority.Node,
                    out NodeRegistration? authorityNode
                )
                || authorityNode.Role != NodeRole.WA
                || authorityNode.Epoch != _state.WorldAuthority.Epoch
                || authorityNode.AuthorityGeneration != _state.WorldAuthority.Generation
            )
        )
            throw new InvalidDataException(
                "Registry World Authority designation does not match its node registration"
            );
        foreach (GlobalSaveRegistration save in _state.GlobalSaves.Values)
        foreach (string location in save.Locations)
            save.LocationHolders.TryAdd(location, save.Node);
        _state.VoxelBases ??= [];
        _state.VoxelJournals ??= [];
        // The legacy tables the converter reads (LegacyPartitionTables.cs): absent in older states.
        _state.PartitionWeights ??= [];
        _state.OfflinePartitions ??= [];
        Volatile.Write(ref _authorityGeneration, _state.WorldAuthority.Generation);
    }

    /// <summary>
    /// Records a mutation. The bytes reach the disk on the next <see cref="FlushDue"/> tick or
    /// at the next explicit commit point, not here - see Docs/StateDurability.md.
    /// </summary>
    private bool _startReadsMarker;
    private bool _markerWarmAtLoad;

    /// <summary>
    /// SE-3005, during construction: the clean shutdown marker was warm when the state was loaded and the start has not
    /// read it yet, so nothing that makes it look dirty may be persisted. A build that ended a unit there left a
    /// registry no managed generation would start and no stopped-fleet recovery of an update could take: only a
    /// restore of a backup helped. The start fails instead, with the stored state as it was.
    /// </summary>
    private void RequireMarkerStillWarm()
    {
        if (
            _startReadsMarker
            && _markerWarmAtLoad
            && _state.CleanShutdown is { } marker
            && !IsWarmShutdown(marker)
        )
            throw new InvalidOperationException(
                "A change made at the start would make the clean shutdown look dirty; nothing was persisted."
            );
    }

    private void Persist()
    {
        RequireMarkerStillWarm();
        Volatile.Write(ref _authorityGeneration, _state.WorldAuthority.Generation);
        _state.StateSequence++;
        if (!_dirty)
        {
            _dirty = true;
            _flushDue = _clock() + PersistInterval;
        }
        if (PersistInterval > TimeSpan.Zero)
            return;
        FlushState();
    }

    /// <summary>True when a mutation is waiting and its interval has elapsed.</summary>
    public bool FlushDue
    {
        get
        {
            lock (_lock)
                return _dirty && _clock() >= _flushDue;
        }
    }

    /// <summary>
    /// A consistent copy of the registry database for an online cluster backup: pending mutations are written
    /// first, then the copy reads the committed state while the registry keeps working.
    /// </summary>
    public void CopyStore(string destination)
    {
        Flush();
        _store.CopyTo(destination);
    }

    /// <summary>Writes any pending mutation out now. Safe and cheap when nothing is pending.</summary>
    public void Flush()
    {
        lock (_lock)
        {
            EnsurePersistenceHealthy();
            if (_dirty)
                FlushState();
        }
    }

    /// <summary>
    /// SE-842: the last commit before the process exits on SIGTERM. The lock stays taken for the rest of
    /// the process, so nothing can be acknowledged after this commit: a caller blocked on it sees its
    /// connection drop and retries against the respawned Gateway. Its own thread, because the commit
    /// must not keep the process alive when a lock holder or the disk is stuck: false after <paramref name="timeout"/>.
    /// </summary>
    public bool FlushAndHold(TimeSpan timeout)
    {
        bool committed = false;
        ManualResetEventSlim finished = new();
        new Thread(() =>
        {
            Monitor.Enter(_lock);
            try
            {
                if (_dirty)
                    FlushState();
                committed = true;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("WARNING: final registry flush failed: " + error.Message);
            }
            finished.Set();
            Thread.Sleep(Timeout.Infinite);
        })
        {
            IsBackground = true,
            Name = "Registry-Final-Flush",
        }.Start();
        return finished.Wait(timeout) && committed;
    }

    private void FlushState()
    {
        EnsurePersistenceHealthy();
        long sequence = _state.StateSequence;
        try
        {
            WritePendingState();
            // SE-1967: a Down Gateway stays up until its host kills it, and it still writes (the shutdown
            // operation's result, later passes). Folded in at once, registry.db alone holds the stopped
            // state that backups and the ring reset read, whenever the kill comes.
            if (_state.Phase == ClusterPhase.Down)
                _store.Checkpoint();
        }
        catch (Exception error)
        {
            _persistenceFailure = error;
            throw;
        }
        _dirty = false;
        _flushDue = DateTimeOffset.MaxValue;
        _durableSequence = sequence;
    }

    /// <summary>The <see cref="RegistryState.StateSequence"/> the last completed write covered.</summary>
    private long _durableSequence;

    /// <summary>
    /// T-0227: one SQLite transaction with the rows changed since the last write - milliseconds, where
    /// the old full-state serialise + deflate + fsync held the registry lock for ~3 s on w32.
    /// </summary>
    internal object LockForSelfTest => _lock;
    internal long StoreCommits
    {
        get
        {
            lock (_lock)
                return _store.Commits;
        }
    }
    internal long StoreRowsWritten
    {
        get
        {
            lock (_lock)
                return _store.RowsWritten;
        }
    }

    internal static uint LegacyCrc32(byte[] bytes) => Crc32(bytes);

    internal long StoreAuditRepairs
    {
        get
        {
            lock (_lock)
                return _store.AuditRepairs;
        }
    }

    /// <summary>Self-test hook: a mutation that bypasses change tracking, as a missing Touch would.</summary>
    internal void TestUntrackedChange(long unit, long epochDelta)
    {
        lock (_lock)
        {
            _state.Units[unit].Epoch += epochDelta;
            Persist();
        }
    }

    internal void TestPersist()
    {
        lock (_lock)
            Persist();
    }

    // T-0227: a row changed IN PLACE is not seen by its tracked collection; these mark it for the next write.

    private void Touch(GlobalSaveRegistration save) =>
        _state.GlobalSaves.Touch(GlobalKey(save.SaveId));

    private void WritePendingState()
    {
        _store.Write(_state);
        if (VerifyStoreAfterWrite)
        {
            VerifyStore();
        }
        // The live safety net: a rotating slice of every table is compared with what the store holds; a row changed
        // without a Touch is repaired by the next write (and logged, so the missing Touch can be fixed).
        if (++_writesSinceAudit >= StoreAuditEvery)
        {
            _writesSinceAudit = 0;
            _store.Audit(_state, StoreAuditBudget, []);
        }
    }

    private int _writesSinceAudit;
    private static readonly int StoreAuditEvery = EnvInt("CLUSTER_STORE_AUDIT_EVERY", 1);
    private static readonly int StoreAuditBudget = EnvInt("CLUSTER_STORE_AUDIT_BUDGET", 50);

    private static int EnvInt(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out int value) && value > 0
            ? value
            : fallback;

    /// <summary>Self-test switch: after every write, reload the store and compare it with the live state.</summary>
    internal static bool VerifyStoreAfterWrite;

    /// <summary>The first divergence <see cref="VerifyStore"/> found. Sticky, because some flushes (Dispose)
    /// swallow their exceptions; the self-test runner checks it after every section.</summary>
    internal static Exception? StoreDivergence;

    /// <summary>
    /// The completeness guard for change tracking: a mutation that reached the live state without a
    /// Changed/Touch is missing from the store, and shows here as a difference. Serialises both whole
    /// states, so it is for the self-test only.
    /// </summary>
    private void VerifyStore()
    {
        RegistryState stored = _store.LoadFresh<RegistryState>();
        foreach (System.Reflection.PropertyInfo property in typeof(RegistryState).GetProperties())
        {
            if (!RegistryStore.IsPersisted(property))
                continue;
            string live = Canonical(property.GetValue(_state), property.PropertyType);
            string disk = Canonical(property.GetValue(stored), property.PropertyType);
            if (live != disk)
                throw StoreDivergence = new InvalidOperationException(
                    $"Registry store diverged from the live state in {property.Name}: "
                        + $"live {live.Length} bytes, stored {disk.Length} bytes; first difference at "
                        + $"{Enumerable.Range(0, Math.Min(live.Length, disk.Length)).FirstOrDefault(i => live[i] != disk[i], Math.Min(live.Length, disk.Length))}: "
                        + $"live ...{Excerpt(live, disk)}"
                );
        }
    }

    private static string Excerpt(string live, string disk)
    {
        int at = Enumerable
            .Range(0, Math.Min(live.Length, disk.Length))
            .FirstOrDefault(i => live[i] != disk[i], Math.Min(live.Length, disk.Length));
        int from = Math.Max(0, at - 80);
        return live.Substring(from, Math.Min(200, live.Length - from))
            + " | stored ..."
            + disk.Substring(from, Math.Min(200, disk.Length - from));
    }

    /// <summary>Order-insensitive JSON of a dictionary (rows sorted by key); other values as serialised.</summary>
    private static string Canonical(object? value, Type type)
    {
        if (value is System.Collections.IDictionary dictionary)
            return string.Join(
                "\n",
                dictionary
                    .Keys.Cast<object>()
                    .Select(key =>
                        RegistryStore.FormatKey(key)
                        + "="
                        + JsonSerializer.Serialize(dictionary[key])
                    )
                    .OrderBy(x => x, StringComparer.Ordinal)
            );
        if (
            value is System.Collections.IEnumerable sequence and not string
            && type.IsGenericType
            && type.GetGenericTypeDefinition() == typeof(TrackedSet<>)
        )
            return string.Join(
                ",",
                sequence
                    .Cast<object>()
                    .Select(RegistryStore.FormatKey)
                    .OrderBy(x => x, StringComparer.Ordinal)
            );
        return JsonSerializer.Serialize(value, type);
    }

    private void RecoverWal()
    {
        if (!File.Exists(_walPath))
            return;
        using FileStream file = new(_walPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        long valid = 0;
        long snapshotSequence = _state.StateSequence;
        Span<byte> header = stackalloc byte[HeaderSize];
        while (file.Position < file.Length)
        {
            long recordStart = file.Position;
            if (file.Length - file.Position < HeaderSize || file.Read(header) != HeaderSize)
                break;
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header);
            int length = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
            uint checksum = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
            // CGR1 records were written raw by builds before
            // 2026-08-19, CGR2 records are compressed. A WAL may legitimately contain a run of
            // each across an upgrade, plus CGR3 plugin deltas. Decide per record, not file.
            if (
                (magic != Magic && magic != MagicCompressed && magic != MagicPluginMutation)
                || length < 0
                || length > 64 * 1024 * 1024
            )
                throw new InvalidDataException($"Invalid registry WAL record at {recordStart}");
            if (file.Length - file.Position < length)
                break;
            byte[] payload = new byte[length];
            file.ReadExactly(payload);
            // The checksum covers the STORED bytes, so corruption is caught before inflating -
            // handing a truncated deflate stream to the decompressor would throw something far
            // less specific than "corrupt record at offset N".
            if (Crc32(payload) != checksum)
                throw new InvalidDataException($"Corrupt registry WAL record at {recordStart}");
            if (magic == MagicPluginMutation)
                RecoverPluginWrite(payload);
            else
            {
                var recovered = ReadState(magic == MagicCompressed ? Decompress(payload) : payload);
                // A snapshot can be published just before a crash leaves the old WAL intact.
                // Never replay covered records over that newer snapshot.
                if (
                    recovered.StateSequence > snapshotSequence
                    || recovered.StateSequence == 0 && snapshotSequence == 0
                )
                    _state = recovered;
            }
            valid = file.Position;
            _records++;
        }
        if (valid != file.Length)
        {
            file.SetLength(valid);
            file.Flush(true);
        }
    }

    /// <summary>
    /// Loads a snapshot file, accepting both the headered/compressed form and the bare JSON that
    /// builds before 2026-08-19 wrote. An upgrade therefore needs no migration step: the first
    /// flush rewrites the file in the new form.
    /// </summary>
    private static RegistryState ReadSnapshot(string path)
    {
        byte[] stored = File.ReadAllBytes(path);
        if (
            stored.Length < HeaderSize
            || BinaryPrimitives.ReadUInt32LittleEndian(stored) != MagicCompressed
        )
            return ReadState(stored); // legacy: the whole file is raw JSON
        int length = BinaryPrimitives.ReadInt32LittleEndian(stored.AsSpan(4, 4));
        uint checksum = BinaryPrimitives.ReadUInt32LittleEndian(stored.AsSpan(8, 4));
        if (length < 0 || stored.Length - HeaderSize < length)
            throw new InvalidDataException($"Registry snapshot {path} is truncated");
        byte[] payload = stored[HeaderSize..(HeaderSize + length)];
        if (Crc32(payload) != checksum)
            throw new InvalidDataException($"Registry snapshot {path} failed its checksum");
        return ReadState(Decompress(payload));
    }

    private static string Key(SaveId id) => $"{id.Partition}:{id.Generation}:{id.Sequence}";

    private static string GlobalKey(GlobalSaveId id) => $"{id.Generation}:{id.Sequence}";

    private static RegistryState ReadState(byte[] json)
    {
        RegistryState state =
            JsonSerializer.Deserialize<RegistryState>(json)
            ?? throw new InvalidDataException("Empty registry state");
        if (state.Saves.Values.All(x => x.Locations != null))
        {
            foreach (SaveRegistration save in state.Saves.Values)
            {
                save.LocationHolders ??= [];
                save.HolderEndpoints ??= [];
                save.CorruptHolders ??= [];
                foreach (string location in save.Locations)
                    save.LocationHolders.TryAdd(location, save.Node);
            }
            return state;
        }

        // Migrate the original timestamp/id catalog persisted by earlier gateway builds.
        state.Saves.Clear();
        foreach (
            JsonProperty property in JsonDocument
                .Parse(json)
                .RootElement.GetProperty("Saves")
                .EnumerateObject()
        )
        {
            JsonElement old = property.Value;
            string node = old.GetProperty("Node").GetString()!;
            long epoch = old.GetProperty("Epoch").GetInt64();
            long generation = old.GetProperty("Generation").GetInt64();
            string location = old.GetProperty("Location").GetString()!;
            DateTimeOffset created = old.GetProperty("Created").GetDateTimeOffset();
            foreach (
                ulong partition in old.GetProperty("Partitions")
                    .EnumerateArray()
                    .Select(x => x.GetUInt64())
            )
            {
                long sequence =
                    state
                        .Saves.Values.Where(x =>
                            x.SaveId.Partition == partition && x.SaveId.Generation == generation
                        )
                        .Select(x => x.SaveId.Sequence)
                        .DefaultIfEmpty(0)
                        .Max() + 1;
                var id = new SaveId(partition, generation, sequence);
                SaveRegistration save = new SaveRegistration(
                    id,
                    node,
                    epoch,
                    SaveKind.Periodic,
                    0,
                    property.Name,
                    created.UtcTicks,
                    [location],
                    created
                )
                {
                    LegacyId = property.Name,
                };
                save.LocationHolders[location] = node;
                state.Saves[Key(id)] = save;
            }
        }
        return state;
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = uint.MaxValue;
        foreach (byte value in data)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ (0xEDB88320u & (uint)-(int)(crc & 1));
        }
        return ~crc;
    }

    private sealed class RegistryState
    {
        public long LobbyRevision { get; set; }
        public CometWorks.ClusterGateway.AdminContract.V1.LobbyAnchor? LobbyAnchor { get; set; }
        public LobbyIntent? LobbyIntent { get; set; }
        public ManagedDeployment? ManagedDeployment { get; set; }
        public Dictionary<Guid, PluginLifecycleOutcome> PluginLifecycles { get; set; } = [];
        public PluginSdk.Clustering.PluginRecordStore PluginStore { get; set; } = new();
        public Guid? LastManagedRestore { get; set; }
        public Dictionary<string, ManagedProof> ManagedProofs { get; set; } = [];

        /// <summary>
        /// Monotonic mutation counter, written with the state (Docs/StateDurability.md).
        /// A recovered snapshot identifies itself by this, not by its file mtime: wall-clock
        /// has finite precision, is not monotonic across a restart, and cannot order two
        /// records written inside the same tick. Peers reconcile against this number.
        /// </summary>
        public long StateSequence { get; set; }
        public AccountingClockSample? AccountingClock { get; set; }
        public TrackedList<AccountingSunRun> AccountingSun { get; set; } = [];
        public Dictionary<string, NodeRegistration> Nodes { get; set; } = [];

        /// <summary>SE-2367: the link-loss windows per region host and the epochs they declared Dead (RegionLinkLoss.cs).</summary>
        public Dictionary<string, LinkLossWindow> LinkLoss { get; set; } =
            new(StringComparer.OrdinalIgnoreCase);
        public HashSet<LinkLossDeadNode> LinkLossDead { get; set; } = [];
        public WorldAuthority WorldAuthority { get; set; } = new(null, 0, 0);
        public TrackedDictionary<ulong, PartitionOwnership> Partitions { get; set; } = [];
        public TrackedDictionary<string, SaveRegistration> Saves { get; set; } = [];
        public TrackedDictionary<string, GlobalSaveRegistration> GlobalSaves { get; set; } = [];
        public Dictionary<string, VoxelBaseRegistration> VoxelBases { get; set; } = [];
        public TrackedDictionary<ulong, long> PartitionWeights { get; set; } = [];
        public Dictionary<string, VoxelJournalRegistration> VoxelJournals { get; set; } = [];
        public Dictionary<string, VoxelReplicaRegistration> VoxelReplicas { get; set; } = [];
        public TrackedDictionary<string, HandoverRecord> Handovers { get; set; } = [];

        /// <summary>SE-2850: the owner row of each unit, by unit id (UnitOwnership.cs).</summary>
        public TrackedDictionary<long, UnitRow> Units { get; set; } = [];

        /// <summary>SE-2851: the newest auto-save of each unit (UnitOwnership.cs).</summary>
        public TrackedDictionary<long, UnitSave> UnitSaves { get; set; } = [];

        /// <summary>SE-2939: units whose row ended (merged into another, or their last grid gone), with the next epoch
        /// the id would have had: a new row of that id starts there (UnitOwnership.cs).</summary>
        public TrackedDictionary<long, long> UnitsEnded { get; set; } = [];

        /// <summary>SE-2994: the last save of each unit that ended as closed by the game before its owner saved it at
        /// its epoch, kept for <c>unit.endedSaveKeepHours</c> so an operator can bring the unit back
        /// (UnitOwnership.cs, RestoreEndedUnit).</summary>
        public TrackedDictionary<long, UnitSaveKept> UnitSavesKept { get; set; } = [];

        /// <summary>SE-2941: the ledger facts of each unit as its owner last reported them (UnitLedgers.cs).</summary>
        public TrackedDictionary<long, UnitLedger> UnitLedgers { get; set; } = [];

        /// <summary>SE-2945: the grids of each unit's save as a node read them, for the offline units' grid lists
        /// (UnitOfflineGrids.cs).</summary>
        public TrackedDictionary<long, UnitGridRows> UnitGridRows { get; set; } = [];

        /// <summary>SE-2130: the grids the offline NPC cleanup keeps, by who asked for them (OfflineNpcCleanup.cs).</summary>
        public Dictionary<string, long[]> NpcKeptGrids { get; set; } = [];

        /// <summary>SE-3262: the word of each player who set one, by identity (UnitKept.cs).</summary>
        public TrackedDictionary<long, string> UnitKeepWords { get; set; } = [];

        /// <summary>SE-2939: what each regroup did to each unit, for an import of host copies (UnitOwnership.cs).</summary>
        public TrackedDictionary<long, UnitLineage> UnitLineage { get; set; } = [];

        /// <summary>SE-2939: the positions of each unit's far riders, bags saved with it outside its
        /// sphere (SE-3227, UnitOwnership.cs).</summary>
        public TrackedDictionary<long, double[][]> UnitRiders { get; set; } = [];
        public Dictionary<ulong, HandoverBlockRecord> HandoverBlocks { get; set; } = [];
        public TrackedList<LineageRecord> Lineage { get; set; } = [];
        public List<SnapshotRegistration> Snapshots { get; set; } = [];
        public List<NetworkIdBlock> NetworkIdBlocks { get; set; } = [];

        /// <summary>T-0344: blocks freed by cold starts so far (ReclaimNetworkIdBlocksAtColdStart); absent in older states.</summary>
        public long NetworkIdBlocksReclaimed { get; set; }
        public List<EntityIdRange> EntityIdRanges { get; set; } = [];

        /// <summary>Offset bits of the persisted range layout; absent in states written before
        /// 2026-08-21, which used 32 (see MigrateEntityIdRangeLayout).</summary>
        public int EntityIdRangeOffsetBits { get; set; } = 32;
        public ulong NextPartitionId { get; set; } = 1;
        public uint NextEntityIdRange { get; set; } = 1;
        public TrackedSet<ulong> AllocatedPartitionIds { get; set; } = [];
        public ClusterPhase Phase { get; set; } = ClusterPhase.Bootstrapping;
        public StartupKind Startup { get; set; } = StartupKind.Recovery;
        public DateTimeOffset? ShutdownStarted { get; set; }
        public ShutdownMarker? CleanShutdown { get; set; }
        public ShutdownMarker? LastShutdown { get; set; }

        /// <summary>SE-2882: the world's storage format; 1 once its grids were converted into offline units
        /// (<see cref="UnitFormatKnown"/>). A build that knows a lower format refuses to open the registry.</summary>
        public int UnitFormat { get; set; }

        /// <summary>SE-2944: when the converter applied, and when its cleanup deleted the archived partition save files
        /// (UnitConverterCleanup.cs); null on a registry no converter of this build applied.</summary>
        public UnitConversionRecord? UnitConversion { get; set; }
        public Dictionary<string, NodeSlotPlan> NodePlan { get; set; } = [];
        public Dictionary<string, AdminOperationRecord> AdminOperations { get; set; } = [];

        /// <summary>Bumped on every admin policy update; the CAS token for PUT /admin/v1/config.</summary>
        public long PolicyRevision { get; set; }
        public Admin.RotationStatus Rotation { get; set; } = new(0, null, null, false, []);

        /// <summary>HandoverImprovements.md §2: the runtime handover knobs, fanned out to every node and
        /// handed to each at registration; keys are the nodes' ClusterConfig keys. Durable so a gateway
        /// restart keeps the experiment's setting.</summary>
        public Dictionary<string, string> HandoverConfig { get; set; } = [];
        public long HandoverConfigRevision { get; set; }
        public Dictionary<string, ExecutorRegistration> Executors { get; set; } = [];
        public DateTimeOffset NodePlanUpdated { get; set; }
        public HashSet<string> ShutdownNodes { get; set; } = [];

        /// <summary>Node ids currently designated hot spares (HotSpareNodes.md). Keyed by node id,
        /// not incarnation, so a spare that crashes and re-registers is still a spare; durable so a
        /// gateway restart keeps the designation.</summary>
        public HashSet<string> SpareNodes { get; set; } = [];

        // Durable, unlike the routes above. Clustering §6.4 has the Gateway answer a join with "the node
        // owning the partition containing the client's character", and §6.3 keeps routes soft because
        // they are "re-derived per client at rejoin" - but nothing durable could say where a character
        // was, so the derivation had nothing to read and every join fell back to the default backend.
        // A player whose body was on another node then spawned a second one beside it.
        public Dictionary<ulong, CharacterHome> CharacterHomes { get; set; } = [];

        /// <summary>SE-2940: each client's character unit (CharacterUnits.cs).</summary>
        public Dictionary<ulong, CharacterUnitRow> CharacterUnits { get; set; } = [];

        /// <summary>SE-2940: the save of each client's body alone, by client (CharacterUnits.cs).</summary>
        public TrackedDictionary<ulong, CharacterSave> CharacterSaves { get; set; } = [];

        /// <summary>The last <see cref="CharacterHome.Version"/> handed out; never reused.</summary>
        public long HomeVersion { get; set; }

        /// <summary>T-0193: partitions taken offline (unowned by design, loaded only on demand); see OfflinePartitions.cs.</summary>
        public Dictionary<ulong, OfflinePartition> OfflinePartitions { get; set; } = [];

        /// <summary>Bumped on every offline row insert/delete, so pollers can ask "changed since".</summary>
        public long OfflineRevision { get; set; }

        /// <summary>T-0312: desired regular node count and the scale-in retiring/retired sets (NodeScaling.cs).</summary>
        public ScaleState Scale { get; set; } = new();

        /// <summary>T-0320: per-host targets, the id counter and the live node records (NodeControl.cs).</summary>
        public NodeControlState NodeControl { get; set; } = new();

        /// <summary>T-0320: stopped nodes, newest last, bounded (NodeControl.cs). Tracked: appended row by row.</summary>
        public TrackedList<NodeHistoryRecord> NodeHistory { get; set; } = [];

        /// <summary>T-0340: legacy node id -> the host its save files lie on, frozen when first resolved (HostStore.cs).</summary>
        public Dictionary<string, string> HostStoreAliases { get; set; } = [];

        /// <summary>T-0400: archived save locations whose file archive retention deleted (acknowledged), ever.</summary>
        public long ArchiveFilesDeleted { get; set; }

        /// <summary>SE-1168: the managed lifetime recycle in flight, if any, and when the last one started (ManagedRotation.cs).</summary>
        public ManagedRecycle? ManagedRotation { get; set; }
        public DateTimeOffset? LastManagedRotationAt { get; set; }

        /// <summary>SE-2095: the roll round onto a candidate revision, if one is recorded (ManagedRoll.cs).</summary>
        public ManagedRollState? ManagedRoll { get; set; }

        /// <summary>SE-2104: the revision whose bundle the running Gateway was swapped onto, null on the deployment's
        /// own (ManagedDeployment.cs). An optional field: a Gateway build before it ignores it.</summary>
        public string? GatewayRevision { get; set; }
    }
}

internal readonly record struct SaveId(ulong Partition, long Generation, long Sequence)
    : IComparable<SaveId>
{
    public int CompareTo(SaveId other)
    {
        int generation = Generation.CompareTo(other.Generation);
        return generation != 0 ? generation : Sequence.CompareTo(other.Sequence);
    }
}

internal readonly record struct GlobalSaveId(long Generation, long Sequence)
    : IComparable<GlobalSaveId>
{
    public int CompareTo(GlobalSaveId other)
    {
        int generation = Generation.CompareTo(other.Generation);
        return generation != 0 ? generation : Sequence.CompareTo(other.Sequence);
    }
}

internal readonly record struct VoxelRef(string StorageName, long BaseVersion, long TailSeq);

internal sealed record HandoverConfigDocument(long Revision, IDictionary<string, string> Values)
{
    // Older nodes reject the entire PUT if it contains a Registry-only roll setting.
    public HandoverConfigDocument ForNode()
    {
        return new(
            Revision,
            Values
                .Where(x => !x.Key.StartsWith("roll.", StringComparison.Ordinal))
                .ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal)
        );
    }
}

internal enum SaveKind
{
    Periodic,
    HandoverTee,
    Final,
    Sweep,
    Conversion,
    Repair,
}

internal enum HandoverState
{
    Begun,
    Active,
    Committed,
    Aborted,
}

internal enum LineageKind
{
    Split,
    Merge,
}

internal enum SnapshotKind
{
    CleanShutdown,
    Online,
    Conversion,
}

internal enum NodeState
{
    Active,
    Closed,
    Dead,
    Empty,
}

internal enum ClusterPhase
{
    Bootstrapping,
    Serving,
    Degraded,
    Draining,
    Down,
}

internal enum StartupKind
{
    Warm,
    Recovery,
}

internal enum NodeRole
{
    Regular,
    WA,
}

internal enum NodeDesiredState
{
    Wanted,
    Draining,
    Kill,
}

internal enum NodeIncumbentAction
{
    None,
    Draining,
    Kill,
}

internal enum SpawnState
{
    Missing,
    Spawning,
    Ready,
    Failed,
    Gone,
}

internal sealed record NodeRegistration(
    string Node,
    long Epoch,
    string Endpoint,
    DateTimeOffset Registered,
    NodeState State = NodeState.Active,
    DateTimeOffset LeaseExpires = default,
    Guid Instance = default,
    NodeRole Role = NodeRole.Regular,
    long AuthorityGeneration = 0,
    string? ControlEndpoint = null
)
{
    public NodeState State { get; set; } = State;
    public DateTimeOffset LeaseExpires { get; set; } = LeaseExpires;
    public DateTimeOffset? ForceDrainAt { get; set; }
    public long SimulationFrame { get; set; } = -1;
    public DateTimeOffset SimulationProgress { get; set; }

    /// <summary>
    /// SE-2503: when the Registry last accepted a heartbeat of this epoch. The stall clock counts only while heartbeats
    /// arrive: a node that is not heard is its lease's to end (and its link-loss window's). Volatile, like the leases;
    /// default until the first heartbeat after a Gateway start.
    /// </summary>
    [JsonIgnore]
    public DateTimeOffset Heard { get; set; }
    public SaveFailureReport? LastSaveFailure { get; set; }
    public DateTimeOffset? LastSaveFailureAt { get; set; }
    public long ProjectedLoad { get; set; }
    public long LoadCapacity { get; set; }
    public long RecoveryLoadsPending { get; set; }

    /// <summary>Hot spare (HotSpareNodes.md): registered and warm but excluded from every
    /// placement decision until activated. Mirrors RegistryState.SpareNodes for status readers.</summary>
    public bool Spare { get; set; }

    /// <summary>
    /// SE-2445: the newest earlier epoch of this node that was declared Dead, or was replaced by a restart while still
    /// Active. The World Authority refuses voxel journal entries of this epoch and older ones: they belong to a
    /// timeline whose units were recovered from saves. 0: none.
    /// </summary>
    public long DeadEpoch { get; set; }

    /// <summary>The node's own lifecycle has reached Serving (session loaded, voxel replica caught
    /// up, claims registered). State=Active is set at REGISTRATION, minutes before that, and every
    /// placement decision used to filter on it alone - so the balancer, pod placement and the
    /// unrouted-client pick could all hand work to a node that had not loaded its world yet
    /// (T-0053/T-0059). Reported by each heartbeat; a heartbeat that omits it counts as serving.</summary>
    public bool Serving { get; set; }

    /// <summary>SE-3181: this incarnation has made a simulation step since it reported <see cref="Serving"/>. Until then
    /// it is starting, and a long step is no stall.</summary>
    public bool Stepped { get; set; }

    [JsonIgnore]
    public AccessLobbyReport? AccessLobby { get; set; }

    [JsonIgnore]
    public DateTimeOffset AccessLobbyReportedAt { get; set; }

    /// <summary>lobbySpawn=v1: the respawn block guests land at, from the node that owns the lobby station
    /// (liveness heartbeat, reported with <see cref="AccessLobbyReportedAt"/>).</summary>
    [JsonIgnore]
    public LobbySpawnReport? LobbySpawn { get; set; }

    /// <summary>When this incarnation started SERVING - registration for a normal node, the
    /// SetNodeSpare(false) activation for a spare, null while still a spare. The rotator counts
    /// lifetime from this, not from Registered: a spare idles first, and counting the idle time
    /// rotated w23's node-5 four minutes after activation, double-moving a whole drain.</summary>
    public DateTimeOffset? Activated { get; set; }

    /// <summary>T-0320: the host the node process runs on and its pid, as the node reported them at registration.</summary>
    public string? Host { get; set; }
    public int? Pid { get; set; }

    /// <summary>SE-2094: the compatibility contract the node joined with, kept so a Gateway started on another build
    /// can check the nodes it takes over (<see cref="GatewayRegistry.AdoptionRefusal"/>).</summary>
    public string? Compatibility { get; set; }

    /// <summary>T-0340: the registry told this incarnation, in its registration answer, to keep its saves in its host's
    /// store (GatewayRegistry.NodeUsesHostStore). False: the node keeps them in its own data dir.</summary>
    public bool HostStore { get; set; }
}

/// <summary>lobbySpawn=v1: a node's selection for the lobby station it owns.</summary>
internal sealed record LobbySpawnReport(long GridId, long MoveRevision, Admin.LobbySpawn? Spawn);

internal sealed record AccessLobbyReport(
    long GridId,
    long Generation,
    Admin.LobbyPosition? Landing,
    long MoveRevision = 0
);

internal sealed record WorldAuthority(
    string? Node,
    long Epoch,
    long Generation,
    DateTimeOffset LeaseExpires = default,
    string? ControlEndpoint = null
)
{
    public string? Node { get; set; } = Node;
    public long Epoch { get; set; } = Epoch;
    public long Generation { get; set; } = Generation;
    public DateTimeOffset LeaseExpires { get; set; } = LeaseExpires;
    public string? ControlEndpoint { get; set; } = ControlEndpoint;

    /// <summary>SE-3067: the World Authority slot whose disk holds the current voxel journal and mod Storage, with its
    /// data root and host. Another slot that registers copies them first and then becomes the data slot
    /// (<see cref="GatewayRegistry.ConfirmWorldAuthorityData"/>). Null in a state from before it.</summary>
    public string? DataNode { get; set; }
    public string? DataRoot { get; set; }
    public string? DataHost { get; set; }
}

/// <summary>SE-3067: where a registering World Authority copies the voxel journal and the mod Storage from.</summary>
internal sealed record WorldAuthorityDataSource(string Node, string DataRoot);

/// <summary>SE-2096: the warm standby World Authority (GatewayRegistry.StandbyPoll).</summary>
internal sealed record WorldAuthorityStandby(
    string Node,
    Guid Instance,
    string Endpoint,
    string? Compatibility,
    DateTimeOffset Seen,
    string? Revision = null,
    string? Host = null,
    string? DataRoot = null
)
{
    public DateTimeOffset Seen { get; set; } = Seen;
    public bool Promote { get; set; }
}

internal sealed record NetworkIdBlock(
    uint Start,
    uint End,
    string Node,
    long Epoch,
    DateTimeOffset Allocated
);

internal sealed record EntityIdRange(uint Index, string Node, long Epoch, DateTimeOffset Allocated)
{
    public const int RangeBits = 24;
    public const uint MaxIndex = uint.MaxValue;
    public const long Size = 1L << RangeBits;
    public long Start => (long)Index << RangeBits;
    public long End => Start + Size - 1;
}

internal sealed record PartitionOwnership(
    ulong Partition,
    string? Node,
    long Epoch,
    long Generation,
    DateTimeOffset LeaseExpires = default
)
{
    public string? Node { get; set; } = Node;
    public long Epoch { get; set; } = Epoch;
    public long Generation { get; set; } = Generation;
    public DateTimeOffset LeaseExpires { get; set; } = LeaseExpires;
    public bool Recovering { get; set; }
}

internal sealed record HandoverRecord(
    string Id,
    ulong Partition,
    string SourceNode,
    long SourceEpoch,
    long SourceGeneration,
    string TargetNode,
    long TargetEpoch,
    HandoverState State,
    long? CommittedGeneration
)
{
    public HandoverState State { get; set; } = State;
    public long? CommittedGeneration { get; set; } = CommittedGeneration;
    public bool Reconciled { get; set; }

    /// <summary>SE-2235: the target presented its handover grant (see GatewayRegistry.FenceTarget).</summary>
    public bool TargetClaimed { get; set; }

    /// <summary>SE-2235: the target's grant validation fails from now on; the source may thaw without reaching it.</summary>
    public bool TargetFenced { get; set; }
}

/// <summary>
/// Orchestration.md §3.3 / Partitioning.md §6.10: consecutive import round-trip validation aborts of one
/// partition, keyed by their residual signature. Attempts at or above the configured threshold put the
/// partition in the HandoverBlocked state - owned and healthy where it is, excluded from handover
/// scheduling until the exponential backoff expires. Cleared by a committed handover or the admin
/// trigger. A drifting signature and a membership change each used to reset the slate, which kept a
/// doomed handover churning forever (report 2026-08-09 §4): now a new signature continues the same
/// episode's count, and a membership change only releases the backoff for one prompt retry.
/// </summary>
internal sealed record HandoverBlockRecord(ulong Partition, string Signature, string Reason)
{
    public string Signature { get; set; } = Signature;
    public string Reason { get; set; } = Reason;
    public int Attempts { get; set; }
    public DateTimeOffset FirstAbort { get; set; }
    public DateTimeOffset LastAbort { get; set; }
    public DateTimeOffset? BackoffUntil { get; set; }

    /// <summary>SE-1134: the top-level entities the residuals are in, as the importing node named them. Null from an
    /// older node or a row persisted before it: a membership change then releases the backoff as before.</summary>
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    )]
    public long[]? Entities { get; set; }
}

internal sealed record PartitionVersion(ulong Partition, long Generation, long Members = 0);

internal sealed record SaveRegistration(
    SaveId SaveId,
    string Node,
    long Epoch,
    SaveKind Kind,
    long SizeBytes,
    string Checksum,
    long ClusterTime,
    HashSet<string> Locations,
    DateTimeOffset Created
)
{
    public bool PendingDelete { get; set; }
    public string? LegacyId { get; set; }

    /// <summary>T-0237: character entity -> the home version the saving node held for that character IN THIS
    /// partition when it captured the save (standing and seated alike). Null for a save from an older build.</summary>
    public Dictionary<long, long>? HomeStamps { get; init; }

    /// <summary>How many entities the save file holds (its header's EntityCount). Null for a save from an older
    /// build or one amended in place. Zero proves the partition's content was empty at that capture.</summary>
    public int? Entities { get; init; }
    public string Id => LegacyId ?? $"{SaveId.Partition}:{SaveId.Generation}:{SaveId.Sequence}";
    public long Generation => SaveId.Generation;
    public string Location => Locations.FirstOrDefault() ?? string.Empty;
    public Dictionary<string, string> LocationHolders { get; set; } = [];
    public Dictionary<string, string> HolderEndpoints { get; set; } = [];
    public HashSet<string> CorruptHolders { get; set; } = [];

    /// <summary>SE-1347: copies retention trimmed above the copy target (CopyTrim.cs), location -> holder, handed out by
    /// /registry/deletions until the holder acks. They are no longer in <see cref="Locations"/>. Null on every other save.</summary>
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    )]
    public Dictionary<string, string>? TrimmedLocations { get; set; }

    /// <summary>T-0400: locations whose file archive retention deleted (or handed out for deletion when the partition was
    /// brought back before the ack), and when. The row is kept for its history; these are no longer in <see cref="Locations"/>.
    /// Null (not written) on every save retention never touched, so no stored row changes bytes.</summary>
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    )]
    public Dictionary<string, DateTimeOffset>? DeletedLocations { get; set; }
}

internal sealed record GlobalSaveRegistration(
    GlobalSaveId SaveId,
    string Node,
    long Epoch,
    SaveKind Kind,
    long SizeBytes,
    string Checksum,
    long ClusterTime,
    HashSet<string> Locations,
    DateTimeOffset Created
)
{
    public bool PendingDelete { get; set; }
    public string Id => $"GLOBAL:{SaveId.Generation}:{SaveId.Sequence}";
    public long Generation => SaveId.Generation;
    public long Sequence => SaveId.Sequence;
    public string Location => Locations.FirstOrDefault() ?? string.Empty;
    public Dictionary<string, string> LocationHolders { get; set; } = [];
    public Dictionary<string, string> HolderEndpoints { get; set; } = [];
}

internal sealed record VoxelBaseRegistration(
    string StorageName,
    long BaseVersion,
    long TailSequence,
    string Node,
    long Epoch,
    long AuthorityGeneration,
    long SizeBytes,
    string Checksum,
    string Location,
    DateTimeOffset Created
);

internal sealed record VoxelJournalRegistration(
    string StorageName,
    long BaseVersion,
    long TailSeq,
    string Node,
    long Epoch,
    long AuthorityGeneration,
    DateTimeOffset Reported
);

internal sealed record VoxelReplicaRegistration(
    string StorageName,
    string Node,
    long Epoch,
    long Applied,
    DateTimeOffset Reported
);

internal sealed record LineageRecord(
    string OpId,
    LineageKind Kind,
    PartitionVersion[] Inputs,
    PartitionVersion[] Outputs,
    Dictionary<ulong, long[]> Members,
    long ClusterTime,
    bool Collapsed
);

internal sealed record SaveCover(SaveRegistration Save, long[]? EntityIds);

internal sealed record RecoveryClaim(
    PartitionOwnership Ownership,
    SaveCover[] ResolveCover,
    SaveCover[] Fallbacks,
    long[]? CharactersHomedElsewhere = null,
    HomeElsewhere[]? HomesElsewhere = null,
    Dictionary<long, long>? SaveHomeStamps = null,
    bool SaveStamped = false,
    DateTimeOffset? SaveCreated = null,
    long SaveCaptured = 0
);

/// <summary>T-0237: a player's home in ANOTHER partition that really holds the body - so the node can drop ANY
/// older body of that identity from recovered content, not only a copy with the home's own entity id.
/// <see cref="Captured"/> is the cluster-clock capture time of the home partition's newest save that stamps the
/// body (0 = none): a stamped recovered save WITHOUT a stamp for the home's own body is stale when every covered
/// save was captured before it (<see cref="RecoveryClaim.SaveCaptured"/>).</summary>
internal sealed record HomeElsewhere(
    long Identity,
    long Entity,
    ulong Partition,
    long Version,
    DateTimeOffset Updated,
    long Captured = 0
);

internal sealed record SnapshotRegistration(
    string SnapshotId,
    SnapshotKind Kind,
    long ClusterTime,
    SaveId[] PartitionRefs,
    string[] Dirty,
    GlobalSaveId? GlobalRef = null,
    VoxelRef[]? VoxelRefs = null,
    UnitRef[]? UnitRefs = null
);

/// <summary>SE-1346: <see cref="Global"/> names a global save copy; its SaveId then has partition 0.</summary>
internal sealed record DeleteDirective(
    SaveId SaveId,
    string Node,
    string Location,
    bool Global = false
);

/// <summary>A replica source. <see cref="Proxy"/> set: the holder is gone and <see cref="Endpoint"/> is the proxy's, which serves
/// exactly <see cref="Location"/> under a grant naming the proxy and that location (T-0323). <see cref="Location"/> without
/// a proxy, for a global save only: the holder is a parked World Authority slot on the asking node's host, which reads
/// that file from disk; <see cref="Endpoint"/> is empty (SE-2660).</summary>
internal sealed record HolderSource(
    string Holder,
    string Endpoint,
    string? Proxy = null,
    string? Location = null
);

internal sealed record ReplicaDirective(
    SaveId SaveId,
    long SizeBytes,
    string Checksum,
    HolderSource[] Sources,
    bool Global = false,
    long Unit = 0,
    bool Index = false
);

/// <summary>Where a client's character was last seen, durable across restarts and log-offs.</summary>
/// <summary>A client's durable character home. <see cref="Version"/> orders home changes (T-0237): it comes from one
/// registry-wide counter, bumps on every change and never on a repeated report, and a node writes the version it was
/// answered beside each character of a save (<see cref="SaveRegistration.HomeStamps"/>), so "is this copy older than
/// the home" is a comparison of two versions, not of two wall-clock stamps taken at different moments.
/// <see cref="Updated"/> is kept for diagnostics (correlating logs) and orders nothing for a stamped save.</summary>
internal sealed record CharacterHome(
    long Identity,
    long Entity,
    ulong Partition,
    string Node,
    DateTimeOffset Updated,
    long Version = 0,
    long WriteRevision = 0,
    ClusterProtocol.CharacterReapPermit? PendingReap = null,
    ulong PendingReapPartition = 0
);

internal sealed record ClientRoute(ulong Client, string Node, long Epoch, string Endpoint);

internal sealed record SaveFailureReport(ulong Partition, string Error, int Attempts);

internal sealed record ShutdownMarker(
    DateTimeOffset Timestamp,
    SaveId[] Manifest,
    string[] Dirty,
    GlobalSaveId? GlobalRef = null,
    VoxelRef[]? VoxelRefs = null,
    UnitRef[]? Units = null
);

internal sealed record ClusterLifecycle(
    ClusterPhase Phase,
    StartupKind Startup,
    DateTimeOffset? ShutdownStarted,
    ShutdownMarker? LastShutdown,
    bool ExecutorSilent,
    bool GlobalSpawnHalted,
    string[] DegradedReasons,
    long? GlobalSaveAgeSeconds = null
);

internal sealed record ExecutorRegistration(string Executor, DateTimeOffset LastHeartbeat);

internal sealed record SpawnObservation(
    string SlotKey,
    string AttemptKey,
    SpawnState State,
    string? Node,
    string? Failure,
    int? Pid = null,
    long Epoch = 0
);

internal sealed record NodeSlotPlan(
    string SlotKey,
    string Host,
    NodeRole Role,
    NodeDesiredState Desired
)
{
    public string Host { get; set; } = Host;
    public NodeRole Role { get; set; } = Role;
    public NodeDesiredState Desired { get; set; } = Desired;
    public SpawnState Observed { get; set; }
    public string? ObservedNode { get; set; }

    /// <summary>The incarnation the executor last named: the one it knows it runs, and so the one it can be told to kill.</summary>
    public long ObservedEpoch { get; set; }
    public NodeIncumbentAction IncumbentAction { get; set; }
    public string? IncumbentNode { get; set; }
    public long IncumbentEpoch { get; set; }
    public DateTimeOffset? ObservedAt { get; set; }
    public string? LastAttemptKey { get; set; }
    public string? LastFailure { get; set; }
    public List<DateTimeOffset> Failures { get; set; } = [];
    public DateTimeOffset? RetryAt { get; set; }
    public int FailureCount => Failures.Count;
    public bool FailureAlert => Failures.Count >= 3;

    /// <summary>SE-2095: the deployment revision the slot spawns from during a roll; null is the deployment's own.</summary>
    public string? Revision { get; set; }

    // Serialized for the executor's plan reads; NodePlan() recomputes it on every request, so a
    // stale persisted value is never observable.
    public bool SpawnAllowed { get; init; }
}

internal enum AdminOperationPhase
{
    Running,
    Succeeded,
    Failed,
}

/// <summary>Durable record behind one admin-contract mutation; see BeginAdminOperation.</summary>
internal sealed class AdminOperationRecord
{
    public string OperationId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;

    /// <summary>Hash of the request body/parameters, binding the idempotency key to one exact request.</summary>
    public string Fingerprint { get; set; } = string.Empty;
    public string Actor { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? Target { get; set; }
    public AdminOperationPhase State { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public Dictionary<string, string>? Result { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
}

internal class RegistryConflictException(string message) : InvalidOperationException(message);

/// <summary>A conflict that resolves by itself with time (a live lease that will lapse) — answered
/// as 503 so the registrant's retry loop rides it out, where a 409 is a definitive rejection the
/// node treats as terminal (Orchestration §4.2). Born from P3-SUN-01's warm restart: the new wa-1
/// registered before the killed wa-1's lease expired and fail-fasted on the 409.</summary>
internal sealed class RegistryBusyException(string message) : InvalidOperationException(message);

internal sealed record NodeJoinRequest(
    string Node,
    string Endpoint,
    Guid Instance,
    string Token,
    string ClusterId,
    string WorldId,
    string ClusterConfigHash,
    string BinaryVersion,
    string ReplicationTypeTableHash,
    string WorldSettingsHash,
    double SyncDistance,
    NodeRole Role = NodeRole.Regular,
    string? ControlEndpoint = null,
    string? Host = null,
    int? Pid = null,
    bool HostStore = false,
    // SE-2094: the build's compatibility contract (ClusterProtocol.Compatibility.Own).
    string? Compatibility = null,
    // SE-2502: the managed deployment revision the process runs (CLUSTER_DEPLOYMENT_REVISION). Null from a node that
    // predates it, or outside a managed deployment.
    string? DeploymentRevision = null,
    // SE-3067: a World Authority's CLUSTER_DATA_ROOT, on Host. Null from a build that cannot take over another slot's data.
    string? DataRoot = null
);

internal sealed class NodeAdmission
{
    private readonly byte[] _currentTokenHash;
    private readonly byte[] _previousTokenHash;
    private readonly bool _hasPrevious;
    private readonly string _clusterId;
    private readonly string _worldId;
    private readonly string _clusterConfigHash;
    private readonly string _binaryVersion;
    private readonly string _replicationTypeTableHash;
    private readonly string _worldSettingsHash;
    private readonly double _syncDistance;

    public NodeAdmission(
        string currentToken,
        string? previousToken,
        string clusterId,
        string worldId,
        string clusterConfigHash,
        string binaryVersion,
        string replicationTypeTableHash,
        string worldSettingsHash,
        double syncDistance
    )
    {
        ValidateToken(currentToken, "CLUSTER_JOIN_TOKEN_CURRENT");
        if (previousToken != null)
            ValidateToken(previousToken, "CLUSTER_JOIN_TOKEN_PREVIOUS");
        _currentTokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(currentToken));
        _previousTokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(previousToken ?? string.Empty));
        _hasPrevious = previousToken != null;
        _clusterId = clusterId;
        _worldId = worldId;
        _clusterConfigHash = clusterConfigHash;
        ClusterId = clusterId;
        WorldId = worldId;
        _binaryVersion = binaryVersion;
        _replicationTypeTableHash = replicationTypeTableHash;
        _worldSettingsHash = worldSettingsHash;
        _syncDistance =
            double.IsFinite(syncDistance) && syncDistance > 0
                ? syncDistance
                : throw new ArgumentException("CLUSTER_SYNC_DISTANCE must be positive");
    }

    /// <summary>The identities the run root's provenance stamp is checked against (Orchestration §5.1).</summary>
    public string ClusterId { get; }
    public string WorldId { get; }

    /// <summary>Deployment identity for the admin config view; hashes, not secrets.</summary>
    public string ClusterConfigHash => _clusterConfigHash;
    public string BinaryVersion => _binaryVersion;
    public string ReplicationTypeTableHash => _replicationTypeTableHash;
    public string WorldSettingsHash => _worldSettingsHash;
    public double SyncDistance => _syncDistance;

    /// <summary>SE-2094: a join request without a compatibility contract is refused. On for a real Gateway;
    /// the self tests build admissions directly and send no contract.</summary>
    public bool RequireCompatibility { get; init; }

    public static NodeAdmission FromEnvironment()
    {
        static string Required(string name) =>
            Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
                ? value
                : throw new ArgumentException($"{name} is required with --registry");
        string? previous = Environment.GetEnvironmentVariable("CLUSTER_JOIN_TOKEN_PREVIOUS");
        if (string.IsNullOrEmpty(previous))
            previous = null;
        if (
            !double.TryParse(
                Required("CLUSTER_SYNC_DISTANCE"),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out double syncDistance
            )
        )
            throw new ArgumentException("CLUSTER_SYNC_DISTANCE must be a number");
        return new NodeAdmission(
            Required("CLUSTER_JOIN_TOKEN_CURRENT"),
            previous,
            Required("CLUSTER_ID"),
            Required("CLUSTER_WORLD_ID"),
            Required("CLUSTER_CONFIG_HASH"),
            Required("CLUSTER_BINARY_VERSION"),
            Required("CLUSTER_REPLICATION_TABLE_HASH"),
            // SE-796: the world as activation left it, the same file the nodes on this host read.
            ClusterProtocol.WorldSettingsHash.Of(
                Path.Combine(Required("CLUSTER_WORLD"), "Sandbox.sbc")
            ),
            syncDistance
        )
        {
            RequireCompatibility = true,
        };
    }

    public void Validate(NodeJoinRequest request, params string?[] alsoAdmittedConfigHashes)
    {
        if (!AcceptsToken(request.Token ?? string.Empty))
            Reject("join token");
        if (!string.Equals(request.ClusterId, _clusterId, StringComparison.Ordinal))
            Reject("cluster identity");
        if (!string.Equals(request.WorldId, _worldId, StringComparison.Ordinal))
            Reject("world identity");
        if (
            !string.Equals(request.ClusterConfigHash, _clusterConfigHash, StringComparison.Ordinal)
            && !alsoAdmittedConfigHashes.Any(hash =>
                hash != null
                && string.Equals(request.ClusterConfigHash, hash, StringComparison.Ordinal)
            )
        )
            Reject("cluster config hash");
        if (!string.Equals(request.BinaryVersion, _binaryVersion, StringComparison.Ordinal))
            Reject("binary version");
        if (
            !string.Equals(
                request.ReplicationTypeTableHash,
                _replicationTypeTableHash,
                StringComparison.Ordinal
            )
        )
            Reject("replication type table hash");
        if (!string.Equals(request.WorldSettingsHash, _worldSettingsHash, StringComparison.Ordinal))
            Reject("world settings hash");
        if (!double.IsFinite(request.SyncDistance) || request.SyncDistance != _syncDistance)
            Reject("sync distance");
        // SE-2094: a build that cannot read what this one writes, or the reverse, must not join.
        if (
            (RequireCompatibility || request.Compatibility is not null)
            && ClusterProtocol.Compatibility.Refusal(request.Compatibility) is { } refusal
        )
            Reject("compatibility: " + refusal);
    }

    public bool AcceptsToken(string token)
    {
        byte[] supplied = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        bool extra = false;
        foreach (byte[] hash in _extraTokenHashes)
            extra |= CryptographicOperations.FixedTimeEquals(supplied, hash);
        return CryptographicOperations.FixedTimeEquals(supplied, _currentTokenHash)
            | (_hasPrevious & CryptographicOperations.FixedTimeEquals(supplied, _previousTokenHash))
            | extra;
    }

    private byte[][] _extraTokenHashes = [];

    /// <summary>T-0321: a copy that also accepts <paramref name="tokens"/> - the persisted join tokens of the running
    /// start after a gateway-only restart (StartCredentials). Same identity checks, same current token.</summary>
    public NodeAdmission Accepting(params string?[] tokens)
    {
        var copy = (NodeAdmission)MemberwiseClone();
        copy._extraTokenHashes = _extraTokenHashes
            .Concat(
                tokens
                    .Where(token => !string.IsNullOrEmpty(token))
                    .Select(token => SHA256.HashData(Encoding.UTF8.GetBytes(token!)))
            )
            .ToArray();
        return copy;
    }

    private static void ValidateToken(string token, string name)
    {
        try
        {
            if (Convert.FromBase64String(token).Length >= 32)
                return;
        }
        catch (FormatException) { }
        throw new ArgumentException($"{name} must be base64 encoding of at least 32 bytes");
    }

    private static void Reject(string reason) =>
        throw new RegistryConflictException("Node admission rejected: " + reason);
}
