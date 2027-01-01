using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Sandbox;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Engine.Multiplayer;
using Sandbox.Engine.Utils;
using Sandbox.Game.Entities;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using VRage.Game;
using VRage.Game.Entity;
using VRage.ModAPI;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRage.Utils;

namespace ClusterPlugin;

internal sealed partial class PartitionPersistence
{
    private const string WorldEnvironmentVariable = "CLUSTER_WORLD";
    private const string SavesEnvironmentVariable = "CLUSTER_MPS_PATHS";
    private const string DataEnvironmentVariable = "CLUSTER_DATA_ROOT";
    private const string GatewayEnvironmentVariable = "CLUSTER_GATEWAY_REGISTRY";
    private const string NodeEnvironmentVariable = "CLUSTER_NODE_ID";
    private const string EndpointEnvironmentVariable = "CLUSTER_NODE_ENDPOINT";
    private const string ControlPortEnvironmentVariable = "CLUSTER_CONTROL_PORT";

    private readonly string m_root;

    /// <summary>T-0340: where this node's save files lie - its host's shared store (&lt;runRoot&gt;/saves/&lt;host&gt;) when
    /// the registry said so at registration (ClusterRuntime.HostStore), else m_root/saves as always. With the store every file goes in without replacing another
    /// node's (ClusterProtocol.HostSaveStore) and the registry records the host, not this node, as its holder.</summary>
    private readonly string m_saveRoot;
    private readonly bool m_hostStore;
    private readonly string m_gateway;
    private readonly string m_node;
    private readonly string m_endpoint;

    private readonly string m_controlEndpoint;

    private long m_nodeEpoch;
    private volatile bool m_registryReady;

    private volatile bool m_fenced;
    private volatile bool m_closed;

    private volatile bool m_exitRequested;

    /// <summary>
    /// T-0347: a cluster stop with the registry unreachable asked this node for a LOCAL stop (RequestLocalStop). The
    /// graceful path cannot run - it is the registry that closes the nodes and hears them Empty once their units' final
    /// saves are in. In a local stop the node exits at once without a save: a unit save goes to the registry, which is
    /// not there, so the next start takes each unit from its last auto-save.
    /// </summary>
    private volatile bool m_localStop;
    private long m_localStopDeadlineTicks;

    private bool m_loaded;

    public PartitionPersistence()
    {
        string world = Environment.GetEnvironmentVariable(WorldEnvironmentVariable);
        string assigned = Environment.GetEnvironmentVariable(SavesEnvironmentVariable);
        string data = Environment.GetEnvironmentVariable(DataEnvironmentVariable);
        m_root =
            !string.IsNullOrWhiteSpace(data) ? Path.Combine(Path.GetFullPath(data), "cluster")
            : !string.IsNullOrWhiteSpace(world) ? Path.Combine(Path.GetFullPath(world), "cluster")
            : !string.IsNullOrWhiteSpace(assigned)
                ? Path.Combine(AppContext.BaseDirectory, "cluster")
            : null;
        // T-0340: the registry's registration answer (ClusterRuntime.ConfigureNetworkIds, before this is constructed)
        // said whether this node keeps its saves in its host's store.
        m_hostStore = ClusterRuntime.HostStore;
        m_saveRoot =
            m_hostStore ? ClusterRuntime.SaveRoot()
            : m_root == null ? null
            : Path.Combine(m_root, "saves");
        m_gateway = Environment.GetEnvironmentVariable(GatewayEnvironmentVariable)?.TrimEnd('/');
        m_node = Environment.GetEnvironmentVariable(NodeEnvironmentVariable);
        m_endpoint = Environment.GetEnvironmentVariable(EndpointEnvironmentVariable);
        // T-0321: the same advertised endpoint the node registers (ClusterRuntime.AdvertisedControlEndpoint).
        m_controlEndpoint = int.TryParse(
            Environment.GetEnvironmentVariable(ControlPortEnvironmentVariable),
            out int controlPort
        )
            ? ClusterProtocol.ClusterNet.AdvertisedControlEndpoint(
                Environment.GetEnvironmentVariable("CLUSTER_NODE_CONTROL_ENDPOINT"),
                Environment.GetEnvironmentVariable("CLUSTER_CONTROL_BIND"),
                controlPort
            )
            : Environment.GetEnvironmentVariable("CLUSTER_NODE_CONTROL_ENDPOINT");
    }

    public void Update()
    {
        // SE-2344: the hold sets after half the lease without an answer, however long the HTTP calls take to time out.
        if (m_leaseFence.HoldDue(Environment.TickCount64))
            NoteRegistryReachable(
                false,
                new TimeoutException("no heartbeat answered for half the lease (SE-2344)")
            );
        // Until registration completes, no entity can be legitimate cluster content: everything that appears is the
        // node's own world file streaming in, and one sweep at first Update proved too early - the entities
        // materialize over the following frames. Sweep every frame of that window.
        if (RegistryEnabled && !m_registryReady)
            DropWorldFileEntities();
        if (!m_loaded)
        {
            m_loaded = true;
            if (RegistryEnabled)
            {
                new Thread(RegisterNode) { IsBackground = true, Name = "ClusterRegistry" }.Start();
            }
        }
        if (m_exitRequested)
        {
            m_exitRequested = false;
            MyLog.Default?.WriteLineAndConsole("[ClusterPlugin] empty node termination requested");
            // ExitThreadSafe only ends the game loop; foreground threads (control listener, transport
            // pollers) have kept a "cleanly" exited process alive before. The watchdog is the backstop.
            ClusterRuntime.ArmExitWatchdog("empty node termination");
            ClusterRuntime.ExitProcess(0, "node Empty");
            return;
        }
        // T-0347: nothing can make progress without the registry.
        if (m_localStop)
            UpdateLocalStop();
    }

    /// <summary>
    /// Close a set of entities together with their hierarchy children. Closing a grid alone ejects
    /// a seated pilot (grid close -> MyCockpit.Closing -> RemovePilot) into a live top-level entity
    /// that outlives the sweep and gets adopted as a stray duplicate of the copy embedded in the
    /// partition's saves (partitions 28/30/32, 2026-08-10/11).
    /// </summary>
    internal static void CloseWithHierarchy(IEnumerable<MyEntity> entities)
    {
        MyEntity[] targets = entities.ToArray();
        HashSet<VRage.ModAPI.IMyEntity> children = new HashSet<VRage.ModAPI.IMyEntity>();
        foreach (MyEntity target in targets)
            target.Hierarchy?.GetChildrenRecursive(children);
        ClusterCloseScope.Run(() =>
        {
            foreach (MyEntity target in targets)
                MyEntities.Close(target);
            CloseAttachedChildren(children);
            MyEntities.DeleteRememberedEntities();
        });
    }

    /// <summary>
    /// The hierarchy children a grid close would otherwise leave behind (a seated pilot, T-0213) go down
    /// with it. A grid's own blocks and their subparts are NOT closed one by one: the grid closes them
    /// itself. Closing a turret's subpart while its block was not yet marked for close made WeaponCore
    /// treat it as a model change (CoreComponent.SubpartClosed -> ResetParts -> CheckSubparts) and throw
    /// on the subpart's null Parent, killing the node: T-0309, node-2/3/1 2026-09-29 (drain) and node-1
    /// 2026-09-30 17:46:46 (offline of the Earth base).
    /// </summary>
    internal static void CloseAttachedChildren(IEnumerable<VRage.ModAPI.IMyEntity> children)
    {
        foreach (VRage.ModAPI.IMyEntity child in children)
            if (child is MyEntity orphan && !ClosesWithItsGrid(orphan) && !orphan.MarkedForClose)
                MyEntities.Close(orphan);
    }

    internal static bool ClosesWithItsGrid(MyEntity child) =>
        child is MyCubeBlock || child is MyEntitySubpart;

    /// <summary>
    /// A registry-driven node owns no content at boot: units arrive through grants and flips, always from
    /// catalogued saves or the owner's state. Whatever dynamic entities the node's own world
    /// file accumulated in earlier sessions are stale shadows of content whose truth is the catalog -
    /// left alive they resurface as fenced leftovers (partition 13), phantom duplicates (partitions
    /// 30/31) or stray-adopted brand-new partitions (35/36/37; all 2026-08-10), each a duplicate
    /// incarnation the handover round-trip gate then rightly refuses forever. Drop everything except
    /// the environment before the registry ever hears from this node: the voxels, and the admin safe zones
    /// (no block). SE1-0251: an admin zone is in no unit, so no save or handover carries it. Every
    /// node keeps its copy from the world file, so every node enforces it, and SE1-0252 brings the copies in
    /// line with the World Authority's set (<see cref="AdminSafeZones"/>). A block's zone goes; it lives with
    /// its block (<see cref="BlockSafeZones"/>).
    /// </summary>
    private static void DropWorldFileEntities()
    {
        MyEntity[] dynamicEntities = MyEntities
            .GetEntities()
            .Where(entity =>
                entity is not MyVoxelBase
                && entity is not MySafeZone { SafeZoneBlockId: 0 }
                && !entity.MarkedForClose
            )
            .ToArray();
        ClusterCloseScope.Run(() =>
        {
            foreach (MyEntity entity in dynamicEntities)
                MyEntities.Close(entity);
            MyEntities.DeleteRememberedEntities();
        });
        if (dynamicEntities.Length > 0)
            MyLog.Default?.WriteLineAndConsole(
                "[ClusterPlugin] dropped "
                    + dynamicEntities.Length
                    + " dynamic entities loaded from the node world file; cluster content loads from catalogued saves"
            );
    }

    private bool RegistryEnabled =>
        !string.IsNullOrWhiteSpace(m_gateway)
        && !string.IsNullOrWhiteSpace(m_node)
        && !string.IsNullOrWhiteSpace(m_endpoint)
        && m_root != null;

    private void RegisterNode()
    {
        using HttpClient client = ClusterHttp.Client(TimeSpan.FromSeconds(10));
        ClusterRuntime.AuthorizeRegistryClient(client);
        m_nodeEpoch = ClusterRuntime.RegistryNodeEpoch;
        while (m_nodeEpoch == 0)
        {
            try
            {
                using JsonDocument node = ClusterRuntime.RegisterNode(
                    client,
                    m_gateway,
                    m_node,
                    m_endpoint
                );
                m_nodeEpoch = node.RootElement.GetProperty("Epoch").GetInt64();
                ClusterRuntime.IdentifySharedStore(m_nodeEpoch);
            }
            catch (Exception exception)
            {
                // Orchestration §4.2: rejection is terminal at every step, not only at Hello.
                if (ClusterRuntime.IsDefinitiveRejection(exception))
                {
                    FenceForRejection("node registration rejected: " + exception.Message);
                    return;
                }
                MyLog.Default?.WriteLineAndConsole(
                    "[ClusterPlugin] registry unavailable, retrying: "
                        + SecretRedactor.Redact(exception.Message)
                );
                Thread.Sleep(1000);
            }
        }
        while (true)
        {
            try
            {
                Directory.CreateDirectory(m_root);
                string epochPath = Path.Combine(m_root, "node-epoch");
                using (
                    FileStream stream = new FileStream(
                        epochPath + ".tmp",
                        FileMode.Create,
                        FileAccess.Write,
                        FileShare.None
                    )
                )
                {
                    using StreamWriter writer = new StreamWriter(stream);
                    writer.Write(m_nodeEpoch.ToString(CultureInfo.InvariantCulture));
                    writer.Flush();
                    stream.Flush(true);
                }
                File.Move(epochPath + ".tmp", epochPath, true);
                break;
            }
            catch (Exception exception)
            {
                MyLog.Default?.WriteLineAndConsole(
                    "[ClusterPlugin] node epoch persistence unavailable, retrying: "
                        + SecretRedactor.Redact(exception.Message)
                );
                Thread.Sleep(1000);
            }
        }
        // The heartbeat starts BEFORE the voxel wait below, which can take up to its full timeout. It reports
        // Serving=false until SetNodeState below, so placement still waits for the node.
        Thread registry = new Thread(() => RegistryLoop(client))
        {
            IsBackground = true,
            Name = "ClusterRegistryHeartbeat",
        };
        registry.Start();
        // T-0053: do not announce Serving while the voxel replica is still replaying the journal.
        // Grids loaded onto un-edited terrain fall through it. Bounded, fails open.
        // SE-2326: the timeout counts from the last progress, so a replay that is still arriving (a region node's,
        // under voxel.regionFetchBytesPerSecond) is waited for, up to CLUSTER_VOXEL_CATCHUP_MAX_SECONDS in all.
        VoxelJournalService.Instance?.WaitForCatchUp(
            TimeSpan.FromSeconds(EnvSeconds("CLUSTER_VOXEL_CATCHUP_SECONDS", 120)),
            TimeSpan.FromSeconds(EnvSeconds("CLUSTER_VOXEL_CATCHUP_MAX_SECONDS", 1200))
        );
        // Bench seam only (SE-2411): CLUSTER_TEST_SERVING_DELAY_MS stands in for a long voxel catch-up.
        if (
            int.TryParse(
                Environment.GetEnvironmentVariable("CLUSTER_TEST_SERVING_DELAY_MS"),
                out int servingDelay
            )
            && servingDelay > 0
        )
            Thread.Sleep(servingDelay);
        MyLog.Default?.WriteLineAndConsole(
            "[ClusterPlugin] node Serving: registered and voxel catch-up done"
        );
        m_registryReady = true;
        ClusterRuntime.SetNodeState("Serving");
        new Thread(() => ReplicationLoop(client))
        {
            IsBackground = true,
            Name = "ClusterReplicationWorker",
        }.Start();
        registry.Join();
    }

    private static double EnvSeconds(string name, double fallback) =>
        double.TryParse(
            Environment.GetEnvironmentVariable(name),
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out double seconds
        )
        && seconds >= 0
            ? seconds
            : fallback;

    /// <summary>
    /// Bulk data-plane work - the deletion sweep, global save replication and this host's unit save copies - on its
    /// own thread, so a slow peer never delays the heartbeat.
    /// </summary>
    private void ReplicationLoop(HttpClient client)
    {
        while (!m_fenced && !m_exitRequested)
        {
            try
            {
                if (!m_closed)
                {
                    // T-0163: retention is housekeeping. A directive this node cannot carry out must not skip
                    // replication below.
                    try
                    {
                        ApplyDeletes(client);
                    }
                    catch (Exception exception)
                        when (exception
                                is not HttpRequestException { StatusCode: HttpStatusCode.Conflict }
                        )
                    {
                        MyLog.Default?.WriteLineAndConsole(
                            "[ClusterPlugin] retention unavailable: "
                                + SecretRedactor.Redact(exception.Message)
                        );
                    }
                    // T-0323: no per-node pace. The registry hands out copies against one cluster-wide byte budget
                    // (ReplicaPacing.cs), so this node takes them for as long as it is handed one - but for a second
                    // at most per loop.
                    Stopwatch slice = Stopwatch.StartNew();
                    bool copied;
                    while (
                        (copied = ReplicateOne(client))
                        && !m_closed
                        && !m_exitRequested
                        && slice.ElapsedMilliseconds < 1000
                    ) { }
                    // SE-2942: this host's copies of the unit saves (UnitCopies.cs).
                    if (!m_closed && !m_exitRequested)
                        UnitCopies.Work(
                            client,
                            m_node,
                            m_nodeEpoch,
                            () => m_closed || m_exitRequested
                        );
                    // T-0399: no copy handed out - the worker is idle, so it re-reads one held global copy (PartitionPersistence.Scrub.cs).
                    if (!copied && !m_closed && !m_exitRequested)
                        ScrubGlobals(client);
                }
            }
            catch (HttpRequestException exception)
                when (exception.StatusCode == HttpStatusCode.Conflict)
            {
                // Never fence from here: a conflict on this thread is a state transition seen mid-race (the registry
                // refuses replica/deletion polls the moment the node turns Closed, before the next heartbeat tells
                // us). The heartbeat loop sees the same registry within a second and owns the epoch-fence verdict.
            }
            catch (Exception exception)
            {
                // T-0350: no NoteRegistryFailure here - this catch also sees a PEER that does not answer (a save
                // fetch). The registry requests of this loop report themselves (Get/Post/PostJson).
                MyLog.Default?.WriteLineAndConsole(
                    "[ClusterPlugin] replication worker unavailable: "
                        + SecretRedactor.Redact(exception.Message)
                );
            }
            Thread.Sleep(1000);
        }
    }

    private DateTime m_lastHitchUtc = DateTime.MinValue;
    private readonly EmptyReport m_emptyReport = new EmptyReport();

    /// <summary>The Registry writes a node's state as its name or its number (NodeState).</summary>
    private static bool IsNodeState(JsonElement state, string name, int number) =>
        state.ValueKind == JsonValueKind.String
            ? state.GetString() == name
            : state.GetInt32() == number;

    private void RegistryLoop(HttpClient client)
    {
        // T-0350: from here on a registry hold has its release (NoteRegistryReachable). Nothing in this loop reads the hold.
        m_heartbeatRunning = true;
        while (!m_fenced)
        {
            try
            {
                double clockSend = ClusterRuntime.LocalMilliseconds;
                long beatSent = Environment.TickCount64; // SE-2340: the lease this answers runs from no earlier
                // Game-thread hitches since the last heartbeat (§3).
                HitchRecorder.Hitch[] hitches = HitchRecorder.Snapshot(m_lastHitchUtc);
                if (hitches.Length != 0)
                    m_lastHitchUtc = hitches[^1].Utc;
                // Read once: a frame reported with "nothing pending" must be later than the step that ended the wait.
                long frame = MySession.Static?.GameplayFrameCounter ?? -1;
                using JsonDocument heartbeat = PostJson(
                    client,
                    "/registry/nodes/heartbeat",
                    new
                    {
                        Node = m_node,
                        Epoch = m_nodeEpoch,
                        Hitches = hitches
                            .Select(h => new
                            {
                                h.Utc,
                                h.Ms,
                                h.Phase,
                                h.PhaseMs,
                            })
                            .ToArray(),
                        ConfigRevision = ClusterConfig.Revision,
                        // wire: Registries before SE-2946 read this
                        Ownerships = Array.Empty<object>(),
                        LocalSendMilliseconds = clockSend,
                        AuthorityMilliseconds = ClusterRuntime.IsWorldAuthority
                            ? ClusterRuntime.AuthorityClockMilliseconds
                            : (double?)null,
                        SimulationFrame = frame,
                        // SE-2013: a journal catch-up holds the game thread, so the registry gives it a long stall
                        // budget while it runs. SE-3016: resumed units waiting for their build do not count: their
                        // frames go on, so a node that stops making frames with builds queued is hung.
                        // SE-3181: the World Authority's shared state counts until it is in for the first time.
                        RecoveryLoadsPending = (VoxelJournalService.Instance?.PendingApplies ?? 0)
                            + (GlobalStateChannel.FirstStatePending(frame) ? 1 : 0),
                        // T-0059: registry Active is set at registration; placement must wait for Serving.
                        Serving = ClusterRuntime.IsServing,
                        // SE-2326: the region host's journal budget is split among its nodes that are behind.
                        VoxelBehind = VoxelJournalService.Instance?.Behind ?? false,
                        DeploymentRevision = NodeProcessIdentity.Revision,
                        ConfigurationVerified = NodeProcessIdentity.Verified,
                        ConfigurationFailure = NodeProcessIdentity.Failure,
                        ServerData = ServerDetailsReport.ForHeartbeat,
                    }
                );
                double clockReceive = ClusterRuntime.LocalMilliseconds;
                // §2: the gateway's handover-config document wins; a node that missed the PUT fan-out
                // (or was relaunched) converges within one heartbeat by pulling it.
                ClusterRuntime.GatewayConfig.Offer(
                    heartbeat.RootElement,
                    () => Get(client, "/registry/handover-config"),
                    ClusterRuntime.ApplyGatewayConfig
                );
                // SE-1076: the Gateway has no server details to publish yet; the next heartbeat carries them.
                ServerDetailsReport.Wanted(
                    heartbeat.RootElement.TryGetProperty(
                        "ServerDataWanted",
                        out JsonElement serverDataWanted
                    )
                        && serverDataWanted.ValueKind == JsonValueKind.True
                );
                double echoedSend = heartbeat
                    .RootElement.GetProperty("LocalSendMilliseconds")
                    .GetDouble();
                long authorityGeneration = heartbeat
                    .RootElement.GetProperty("WorldAuthorityGeneration")
                    .GetInt64();
                ClusterRuntime.SetAuthorityGeneration(authorityGeneration);
                bool hasAuthorityClock =
                    heartbeat.RootElement.TryGetProperty(
                        "AuthorityMilliseconds",
                        out JsonElement authorityClock
                    )
                    && authorityClock.ValueKind == JsonValueKind.Number;
                if (
                    ClusterRuntime.IsWorldAuthority
                    && hasAuthorityClock
                    && ClusterRuntime.AcceptAuthorityMessage(authorityGeneration)
                )
                    ClusterRuntime.AdvanceAuthorityClock(authorityClock.GetDouble());
                else if (
                    !ClusterRuntime.IsWorldAuthority
                    && echoedSend == clockSend
                    && hasAuthorityClock
                    && ClusterRuntime.AcceptAuthorityMessage(authorityGeneration)
                    && ClusterRuntime.AcceptClockSample(
                        clockSend,
                        clockReceive,
                        authorityClock.GetDouble()
                    )
                )
                    NoteClockSample(clockReceive - clockSend);
                else if (!ClusterRuntime.IsWorldAuthority && hasAuthorityClock)
                    MyLog.Default?.WriteLineAndConsole(
                        "[ClusterPlugin] rejected malformed World Authority clock sample"
                    );
                JsonElement state = heartbeat.RootElement.GetProperty("State");
                Interlocked.Exchange(ref m_heartbeatAnsweredMilliseconds, Environment.TickCount64);
                m_leaseFence.Answered(
                    beatSent,
                    heartbeat.RootElement.TryGetProperty("LeaseMilliseconds", out JsonElement lease)
                    && lease.ValueKind == JsonValueKind.Number
                        ? lease.GetInt64()
                        : 0
                );
                NoteRegistryReachable(true, null);
                bool closed = IsNodeState(state, "Closed", 1);
                bool empty = IsNodeState(state, "Empty", 3);
                if (closed)
                {
                    if (
                        heartbeat.RootElement.TryGetProperty(
                            "ForceDrainAt",
                            out JsonElement deadline
                        )
                        && deadline.ValueKind == JsonValueKind.String
                    )
                        // SE-2236: past the force-drain deadline the WA outbox journals what it cannot send.
                        WaOutbox.StopBy(deadline.GetDateTimeOffset().UtcDateTime);
                    m_closed = true;
                    ClusterRuntime.StopPlugins();
                }
                bool accepted;
                try
                {
                    // SE-2942: Empty once every unit this node simulates is saved with its final state. Then every body:
                    // aboard one of them, or alone with a save of its own.
                    accepted = m_emptyReport.Accepted(
                        closed,
                        empty,
                        () =>
                            GhostGrids.FinalSavesWritten()
                            && CharacterUnits.FinalReported()
                            && ClusterRuntime.PluginStop.Over(waitMs: 250),
                        () =>
                            Post(
                                    client,
                                    "/registry/nodes/empty?node="
                                        + Uri.EscapeDataString(m_node)
                                        + "&epoch="
                                        + m_nodeEpoch.ToString(CultureInfo.InvariantCulture)
                                )
                                .Dispose()
                    );
                }
                catch (HttpRequestException notYet)
                    when (notYet.StatusCode == HttpStatusCode.ServiceUnavailable)
                {
                    // SE-2943: a unit given to this node is not saved here yet; the final pass takes it.
                    MyLog.Default?.WriteLineAndConsole(
                        "[ClusterPlugin] drain: Empty not yet: "
                            + SecretRedactor.Redact(notYet.Message)
                    );
                    Thread.Sleep(1000);
                    continue;
                }
                if (accepted)
                {
                    MyLog.Default?.WriteLineAndConsole(
                        "[ClusterPlugin] drain finals registered; node Empty"
                            + (empty ? " (its answer was lost, the heartbeat says so)" : "")
                    );
                    // SE-2236: what the outbox still holds is sent or journaled for the next start, within a bound.
                    WaOutbox.Flush(TimeSpan.FromSeconds(10));
                    m_exitRequested = true;
                    ClusterRuntime.ArmExitWatchdog("drain complete; node Empty");
                    return;
                }
            }
            catch (HttpRequestException exception)
                when (exception.StatusCode == HttpStatusCode.Conflict)
            {
                ClusterRuntime.SetNodeState(
                    "Failed",
                    "registry epoch fenced: " + exception.Message
                );
                m_fenced = true;
                WaOutbox.Fence("registry epoch fenced"); // SE-2366
                ClusterRuntime.FenceSharedStore("registry epoch fenced"); // SE-2446
                VoxelJournalService.Instance?.FenceOutbox("registry epoch fenced"); // SE-2445
                m_exitRequested = true;
                MyLog.Default?.WriteLineAndConsole(
                    "[ClusterPlugin] registry epoch fenced; terminating"
                );
                ClusterRuntime.ArmExitWatchdog("registry epoch fenced");
                break;
            }
            catch (Exception exception)
            {
                MyLog.Default?.WriteLineAndConsole(
                    "[ClusterPlugin] registry unavailable: "
                        + SecretRedactor.Redact(exception.Message)
                );
                if (SaveRetryPolicy.RegistryUnreachable(exception))
                    NoteRegistryReachable(false, exception);
            }
            Thread.Sleep(1000);
        }
    }

    private long m_registryHoldSinceTicks; // under m_registryHoldLock

    /// <summary>
    /// T-0350: the heartbeat is the node's view of the registry. An unanswered one sets the hold
    /// (<see cref="RegistryHeld"/>, ClusterRuntime.RegistryUnreachable), so the game thread starts nothing that it
    /// would then retry until the registry is back; the first answered one releases it. Rollback:
    /// CLUSTER_REGISTRY_HOLD=0.
    /// </summary>
    /// <remarks>
    /// Any thread may report the registry unreachable (the save worker, the replication worker, a game-thread request
    /// that got no answer) - whichever sees it first sets the hold. ONLY the heartbeat loop reports it reachable, and
    /// the hold is only ever set while that loop runs, so a set hold always has the thread that clears it. The same
    /// transitions drive ClusterRuntime.RegistryUnreachable, the flag the game-thread sites outside this class read.
    /// </remarks>
    private void NoteRegistryReachable(bool reachable, Exception exception)
    {
        if (!RegistryHoldEnabled)
            return;
        lock (m_registryHoldLock)
        {
            if (!reachable)
            {
                if (m_registryHold || !m_heartbeatRunning)
                    return;
                m_registryHoldSinceTicks = DateTime.UtcNow.Ticks;
                m_registryHold = true;
                ClusterRuntime.RegistryUnreachable = true;
                MyLog.Default?.WriteLineAndConsole(
                    "[ClusterPlugin] registry unreachable: held until it answers again: "
                        + SecretRedactor.Redact(exception?.Message ?? "")
                );
                return;
            }
            if (!m_registryHold)
                return;
            m_registryHold = false;
            ClusterRuntime.RegistryUnreachable = false;
            MyLog.Default?.WriteLineAndConsole(
                "[ClusterPlugin] registry reachable again: released after "
                    + (
                        (DateTime.UtcNow.Ticks - m_registryHoldSinceTicks)
                        / (double)TimeSpan.TicksPerSecond
                    ).ToString("F0", CultureInfo.InvariantCulture)
                    + " s"
            );
        }
    }

    private readonly object m_registryHoldLock = new object();
    private volatile bool m_registryHold;

    /// <summary>T-0350: the heartbeat loop (RegistryLoop) is running - the only thing that clears the registry hold.</summary>
    private volatile bool m_heartbeatRunning;

    /// <summary>
    /// T-0350: a registry request got no answer on this thread; sets the hold without waiting for the next heartbeat to
    /// fail. Always false, so it can stand in an exception filter (the exception still reaches its handler).
    /// </summary>
    /// <remarks>
    /// Not while the heartbeat is being answered: a request that times out on one slow route, or one that was started
    /// inside an outage and times out after it, says nothing about a registry that answered the heartbeat a second ago,
    /// and would hold the topology (and refuse handovers) until the next heartbeat for nothing.
    /// </remarks>
    internal bool NoteRegistryFailure(Exception exception)
    {
        if (
            SaveRetryPolicy.RegistryNoAnswer(exception)
            && !RegistryHoldPolicy.HeartbeatAnswering(
                Environment.TickCount64,
                Interlocked.Read(ref m_heartbeatAnsweredMilliseconds)
            )
        )
            NoteRegistryReachable(false, exception);
        return false;
    }

    /// <summary>Environment.TickCount64 of the last answered heartbeat.</summary>
    private long m_heartbeatAnsweredMilliseconds;

    /// <summary>SE-2340: the answered ownership heartbeats and the leases they named.</summary>
    private readonly LeaseSelfFence m_leaseFence = new LeaseSelfFence();

    private volatile bool m_simulationHeld; // written by the game thread

    /// <summary>SE-2340: the game thread skipped its last session update (for /node-state).</summary>
    internal bool SimulationHeldNow => m_simulationHeld;

    private static readonly bool SelfFenceEnabled =
        Environment.GetEnvironmentVariable("CLUSTER_SELF_FENCE") != "0";

    /// <summary>
    /// SE-2340: whether the game thread must skip this frame's session update, asked once per frame before it
    /// (MySessionPatch). A regular node holds its simulation once its ownership heartbeat has gone unanswered for
    /// nearly the lease the Registry last named, after a long game-thread stall until a heartbeat sent after it is
    /// answered (LeaseSelfFence), and from a 409 until it exits: after that the Registry may have given its
    /// units to another node, which loads their newest save. A skipped session update is what the dedicated
    /// server's own pause when empty does; the plugins and the heartbeat threads run on. The World Authority owns no
    /// units and never holds. Rollback: CLUSTER_SELF_FENCE=0.
    /// </summary>
    internal bool SimulationHeld()
    {
        if (!SelfFenceEnabled || ClusterRuntime.IsWorldAuthority)
            return false;
        long now = Environment.TickCount64;
        m_leaseFence.Frame(now);
        string reason = m_fenced ? "the Registry fenced this node" : m_leaseFence.Held(now);
        bool held = reason != null;
        if (held != m_simulationHeld)
        {
            m_simulationHeld = held;
            MyLog.Default?.WriteLineAndConsole(
                held
                    ? "[ClusterPlugin] simulation held (SE-2340): " + reason
                    : "[ClusterPlugin] simulation runs again: the Registry answered (SE-2340)"
            );
        }
        return held;
    }

    private static readonly bool RegistryHoldEnabled =
        Environment.GetEnvironmentVariable("CLUSTER_REGISTRY_HOLD") != "0";

    /// <summary>
    /// Orchestration §4.2/§4.5 step 3: a definitive registry rejection means this incarnation is never
    /// admitted again - discard local ownership WITHOUT saving and terminate, exactly like the
    /// heartbeat-fence branch of RegistryLoop. Callable from any thread; the game thread's Update
    /// drains the flags and exits. Idempotent.
    /// </summary>
    internal void FenceForRejection(string reason)
    {
        if (m_fenced)
            return;
        ClusterRuntime.SetNodeState("Failed", reason);
        m_fenced = true;
        WaOutbox.Fence(reason); // SE-2366
        ClusterRuntime.FenceSharedStore(reason); // SE-2446
        VoxelJournalService.Instance?.FenceOutbox(reason); // SE-2445
        m_exitRequested = true;
        MyLog.Default?.WriteLineAndConsole(
            "[ClusterPlugin] registry rejection is terminal; terminating: "
                + SecretRedactor.Redact(reason)
        );
        ClusterRuntime.ArmExitWatchdog("terminal registry rejection");
    }

    /// <summary>
    /// HotSpareNodes.md dormant spares: true while this node is registered, serving and not closed, so it may run
    /// its main loop at the dormant rate (ClusterRuntime adds the client and wake conditions). Called at the plugin
    /// update cadence, never per frame.
    /// </summary>
    internal bool DormantEligible() => !m_closed && !m_fenced && m_registryReady && RegistryEnabled;

    // T-0350: every registry request of this class goes through the three helpers below (peer requests do not), so a
    // request that gets no answer sets the registry hold from whichever thread made it - the save worker, the
    // replication worker, a retry loop - without waiting for the next heartbeat. The filter never handles anything.
    private JsonDocument Post(HttpClient client, string path)
    {
        try
        {
            using HttpResponseMessage response = ClusterProtocol
                .ControlBody.PostMetadataAsync(client, m_gateway + path)
                .GetAwaiter()
                .GetResult();
            return ClusterRuntime.ReadRegistryResponse(response);
        }
        catch (Exception exception) when (NoteRegistryFailure(exception))
        {
            throw;
        }
    }

    private JsonDocument Get(HttpClient client, string path)
    {
        try
        {
            using HttpResponseMessage response = client
                .GetAsync(m_gateway + path)
                .GetAwaiter()
                .GetResult();
            return ClusterRuntime.ReadRegistryResponse(response);
        }
        catch (Exception exception) when (NoteRegistryFailure(exception))
        {
            throw;
        }
    }

    private JsonDocument PostJson(HttpClient client, string path, object body)
    {
        try
        {
            using StringContent content = new StringContent(
                JsonSerializer.Serialize(body),
                System.Text.Encoding.UTF8,
                "application/json"
            );
            using HttpResponseMessage response = client
                .PostAsync(m_gateway + path, content)
                .GetAwaiter()
                .GetResult();
            return ClusterRuntime.ReadRegistryResponse(response);
        }
        catch (Exception exception) when (NoteRegistryFailure(exception))
        {
            throw;
        }
    }

    private readonly HashSet<string> m_foreignDeleteDirectives = new(StringComparer.Ordinal);

    private bool m_emptyFoldersSwept;

    private void ApplyDeletes(HttpClient client)
    {
        // SE-2226: once per start, the empty partition folders earlier builds left behind (they never removed one).
        if (!m_emptyFoldersSwept && m_root != null)
        {
            m_emptyFoldersSwept = true;
            System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
            int removed = PartitionSaveFile.RemoveEmptyFolders(Path.Combine(m_root, "saves"));
            MyLog.Default?.WriteLineAndConsole(
                "[ClusterPlugin] retention removed "
                    + removed
                    + " empty partition folder(s) at start in "
                    + watch.ElapsedMilliseconds
                    + " ms"
            );
        }
        // T-0340: with the host store the save root is the host's store root - the registry hands this node its host's
        // deletes - and the node's own data dir stays a root: an unmoved save is still catalogued there, held by this node.
        ApplyRetentionDeletes(
            path => Get(client, path),
            path => Post(client, path).Dispose(),
            m_node,
            m_nodeEpoch,
            m_saveRoot,
            m_root,
            m_foreignDeleteDirectives
        );
    }

    /// <summary>
    /// The node side of retention: GET /registry/deletions for <paramref name="node"/>, delete each named file under
    /// <paramref name="saveRootPath"/> or <paramref name="root"/>/saves, ack it. SE-1346: the World Authority runs it too
    /// (WorldAuthorityPersistence), for its own copies of global saves, as it has no persistence loop of its own.
    /// </summary>
    internal static void ApplyRetentionDeletes(
        Func<string, JsonDocument> get,
        Action<string> post,
        string node,
        long epoch,
        string saveRootPath,
        string root,
        HashSet<string> foreignDirectives
    )
    {
        using JsonDocument document = get(
            "/registry/deletions?node="
                + Uri.EscapeDataString(node)
                + "&epoch="
                + epoch.ToString(CultureInfo.InvariantCulture)
        );
        string saveRoot = Path.GetFullPath(saveRootPath) + Path.DirectorySeparatorChar;
        string legacyRoot =
            Path.GetFullPath(Path.Combine(root, "saves")) + Path.DirectorySeparatorChar;
        // One line per sweep, not per file: a line per deleted save was the node logs' largest line
        // kind (18,775 of 91,079 lines in two hours of w32, 2026-09-23) and nothing reads it. The
        // manifest.jsonl tombstone below is the per-file record.
        int deleted = 0;
        string last = null;
        foreach (JsonElement directive in document.RootElement.EnumerateArray())
        {
            JsonElement id = directive.GetProperty("SaveId");
            string location = Path.GetFullPath(directive.GetProperty("Location").GetString());
            if (
                !location.StartsWith(saveRoot, StringComparison.Ordinal)
                && !location.StartsWith(legacyRoot, StringComparison.Ordinal)
            )
            {
                // T-0163: a copy the registry still attributes to this node name but outside this
                // incarnation's save root (a warm restart onto a fresh data root). It is not ours to
                // delete, and acknowledging it would claim a deletion that did not happen: skip it
                // and keep going with the rest.
                if (foreignDirectives.Add(location))
                    MyLog.Default?.WriteLineAndConsole(
                        "[ClusterPlugin] retention skipped a copy outside the node save root: "
                            + location
                    );
                continue;
            }
            File.Delete(location);
            // SE-2226: the partition's folder goes with its last save; the host store's folders stay (other processes).
            if (location.StartsWith(legacyRoot, StringComparison.Ordinal))
                PartitionSaveFile.RemoveIfEmpty(Path.GetDirectoryName(location));
            string tombstone =
                JsonSerializer.Serialize(
                    new
                    {
                        op = "delete",
                        key = id.GetProperty("Partition").GetUInt64(),
                        gen = id.GetProperty("Generation").GetInt64(),
                        seq = id.GetProperty("Sequence").GetInt64(),
                        location,
                        wallTime = DateTimeOffset.UtcNow,
                    }
                ) + Environment.NewLine;
            SaveManifest.Append(root, tombstone);
            post(
                "/registry/deletions/ack?partition="
                    + id.GetProperty("Partition").GetUInt64().ToString(CultureInfo.InvariantCulture)
                    + "&generation="
                    + id.GetProperty("Generation").GetInt64().ToString(CultureInfo.InvariantCulture)
                    + "&sequence="
                    + id.GetProperty("Sequence").GetInt64().ToString(CultureInfo.InvariantCulture)
                    + "&location="
                    + Uri.EscapeDataString(location)
            );
            deleted++;
            last = location;
        }
        if (deleted > 0)
            MyLog.Default?.WriteLineAndConsole(
                "[ClusterPlugin] retention deleted " + deleted + " save file(s); last " + last
            );
    }

    private DateTime m_clockLineUtc = DateTime.MinValue;
    private int m_clockSamples;
    private double m_clockMaxRtt;

    /// <summary>
    /// One clock line a minute, not one per 1 Hz heartbeat: 15,545 of 91,079 node log lines in two hours of
    /// w32 (2026-09-23), and no tool reads them. The line keeps its "clock sample rtt=" prefix and adds how
    /// many samples it stands for and the worst round trip among them.
    /// </summary>
    private void NoteClockSample(double rtt)
    {
        m_clockSamples++;
        m_clockMaxRtt = Math.Max(m_clockMaxRtt, rtt);
        DateTime now = DateTime.UtcNow;
        if (now - m_clockLineUtc < TimeSpan.FromMinutes(1))
            return;
        MyLog.Default?.WriteLineAndConsole(
            string.Format(
                CultureInfo.InvariantCulture,
                "[ClusterPlugin] clock sample rtt={0:F3}ms cluster={1:F3}ms ({2} sample(s) since the last line, max rtt {3:F3}ms)",
                rtt,
                ClusterRuntime.ClusterMilliseconds(),
                m_clockSamples,
                m_clockMaxRtt
            )
        );
        m_clockLineUtc = now;
        m_clockSamples = 0;
        m_clockMaxRtt = 0;
    }

    /// <summary>Takes one replica directive; true when a save was copied (the caller may take another).</summary>
    private bool ReplicateOne(HttpClient client)
    {
        using JsonDocument work = Get(
            client,
            "/registry/replicas?node="
                + Uri.EscapeDataString(m_node)
                + "&epoch="
                + m_nodeEpoch.ToString(CultureInfo.InvariantCulture)
        );
        JsonElement directive = work.RootElement.EnumerateArray().FirstOrDefault();
        if (directive.ValueKind == JsonValueKind.Undefined)
            return false;
        JsonElement id = directive.GetProperty("SaveId");
        uint generation = checked((uint)id.GetProperty("Generation").GetInt64()),
            sequence = checked((uint)id.GetProperty("Sequence").GetInt64());
        long size = directive.GetProperty("SizeBytes").GetInt64();
        string checksum = directive.GetProperty("Checksum").GetString();
        // Global saves are the only copies handed out here; a unit's copies go through UnitCopies.
        if (
            !directive.TryGetProperty("Global", out JsonElement globalFlag)
            || !globalFlag.GetBoolean()
        )
            return false;
        foreach (JsonElement source in directive.GetProperty("Sources").EnumerateArray())
        {
            string holder = source.GetProperty("Holder").GetString();
            try
            {
                // SE-2660: a parked World Authority slot on this host serves nothing; the Registry names its
                // catalogued file instead, which this node reads from disk.
                string path = DownloadGlobal(
                    source.GetProperty("Endpoint").GetString(),
                    generation,
                    sequence,
                    size,
                    checksum,
                    source.TryGetProperty("Location", out JsonElement local)
                    && local.ValueKind == JsonValueKind.String
                        ? local.GetString()
                        : null
                );
                // Bench seam only: CLUSTER_TEST_GLOBAL_REPLICA_DELAY_MS stands in for a slow global save copy.
                if (
                    int.TryParse(
                        Environment.GetEnvironmentVariable("CLUSTER_TEST_GLOBAL_REPLICA_DELAY_MS"),
                        out int replicaDelay
                    )
                    && replicaDelay > 0
                )
                    Thread.Sleep(replicaDelay);
                // T-0377: the node closed during the download; the registry refuses a holder on an Empty node.
                if (m_closed || m_exitRequested)
                    return false;
                Post(
                        client,
                        "/registry/global-saves/holders?generation="
                            + generation.ToString(CultureInfo.InvariantCulture)
                            + "&sequence="
                            + sequence.ToString(CultureInfo.InvariantCulture)
                            + "&node="
                            + Uri.EscapeDataString(m_node)
                            + "&epoch="
                            + m_nodeEpoch.ToString(CultureInfo.InvariantCulture)
                            + "&size="
                            + size.ToString(CultureInfo.InvariantCulture)
                            + "&checksum="
                            + Uri.EscapeDataString(checksum)
                            + "&location="
                            + Uri.EscapeDataString(path)
                            + "&control="
                            + Uri.EscapeDataString(m_controlEndpoint)
                    )
                    .Dispose();
                MyLog.Default?.WriteLineAndConsole(
                    "[ClusterPlugin] replicated global save "
                        + generation
                        + "/"
                        + sequence
                        + " from "
                        + holder
                );
                return true;
            }
            catch (Exception exception)
            {
                MyLog.Default?.WriteLineAndConsole(
                    "[ClusterPlugin] global replica source "
                        + holder
                        + " failed: "
                        + SecretRedactor.Redact(exception.Message)
                );
            }
        }
        return false;
    }

    /// <summary>
    /// Pulls a global save replica from a holder's control endpoint into this node's own GLOBAL
    /// store, verified against the catalog size and body checksum. Whole-file (global saves are
    /// small); authorization rides the registry client credentials like the voxel base fetch.
    /// </summary>
    private string DownloadGlobal(
        string endpoint,
        uint generation,
        uint sequence,
        long size,
        string checksum,
        string location = null
    )
    {
        string final = ClusterProtocol.HostSaveStore.GlobalSave(m_saveRoot, generation, sequence);
        if (File.Exists(final))
        {
            try
            {
                byte[] existing = File.ReadAllBytes(final);
                if (
                    existing.LongLength == size
                    && PartitionSaveFile
                        .ReadHeader(existing)
                        .BodyChecksum.ToString("X16", CultureInfo.InvariantCulture)
                        .Equals(checksum, StringComparison.OrdinalIgnoreCase)
                )
                    return final;
            }
            catch (InvalidDataException) { }
            if (!m_hostStore)
                File.Delete(final);
        }
        byte[] bytes = location != null ? ReadLocalGlobal(location, size) : null;
        if (bytes == null)
        {
            using HttpClient direct = ClusterHttp.Client(TimeSpan.FromSeconds(30));
            ClusterRuntime.AuthorizeRegistryClient(direct);
            bytes = FetchExact(
                direct,
                endpoint.TrimEnd('/')
                    + "/cluster/global-save-file?generation="
                    + generation.ToString(CultureInfo.InvariantCulture)
                    + "&sequence="
                    + sequence.ToString(CultureInfo.InvariantCulture),
                size
            );
        }
        // T-0397: replica.globalFsync=false leaves the write to the kernel's writeback instead of an fsync per copy. A copy
        // torn by a power loss fails the header/body checksum wherever it is read (StoredIs, ReadHeader) and the reader
        // takes the next holder; every global has at least two.
        WriteVerifiedGlobalSave(
            bytes,
            size,
            checksum,
            final,
            m_hostStore ? m_node : null,
            ClusterConfig.GetBool("replica.globalFsync")
        );
        return final;
    }

    /// <summary>SE-2660: a global save file on this host, read whole; the caller verifies it as a download.</summary>
    private static byte[] ReadLocalGlobal(string location, long size)
    {
        if (size <= 0 || size > int.MaxValue)
            throw new InvalidDataException("Global save size " + size + " is out of range");
        byte[] bytes = File.ReadAllBytes(location);
        if (bytes.LongLength != size)
            throw new InvalidDataException(
                "Global save "
                    + location
                    + " is "
                    + bytes.LongLength
                    + " bytes, the catalog says "
                    + size
            );
        return bytes;
    }

    /// <summary>
    /// T-0397: the body read straight into one array of the catalogued size. GetByteArrayAsync grew a buffer in steps
    /// and copied it out at the end: several large-object-heap arrays per ~290 KB global, ~1,000-2,800 copies per
    /// recycle. A body of another length is refused (the verify would refuse it anyway).
    /// </summary>
    private static byte[] FetchExact(HttpClient client, string url, long size)
    {
        if (size <= 0 || size > int.MaxValue)
            throw new InvalidDataException("Global save size " + size + " is out of range");
        using HttpResponseMessage response = client
            .GetAsync(url, HttpCompletionOption.ResponseHeadersRead)
            .GetAwaiter()
            .GetResult();
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long announced && announced != size)
            throw new InvalidDataException(
                "Fetched global save is " + announced + " bytes, the catalog says " + size
            );
        using Stream stream = response.Content.ReadAsStream();
        byte[] bytes = GC.AllocateUninitializedArray<byte>((int)size);
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1)
            throw new InvalidDataException(
                "Fetched global save is longer than the catalog size " + size
            );
        return bytes;
    }

    /// <summary>
    /// Verifies fetched global-save bytes against the catalog size and body checksum, then writes them
    /// atomically (tmp + fsync + rename). Shared with the replacement-WA restore path in
    /// WorldAuthorityCheckpointPatch so the verification rule cannot drift between the two fetchers.
    /// </summary>
    /// <param name="storeOwner">T-0340: the fetching node's id when <paramref name="final"/> is in the per-host save store
    /// (installed without replacing a good copy another node put there); null for the node's own directory.</param>
    /// <param name="durable">fsync before the rename (default). False (T-0397, replica.globalFsync): kernel writeback.</param>
    internal static void WriteVerifiedGlobalSave(
        byte[] bytes,
        long size,
        string checksum,
        string final,
        string storeOwner = null,
        bool durable = true
    )
    {
        if (
            bytes.LongLength != size
            || !PartitionSaveFile
                .ReadHeader(bytes)
                .BodyChecksum.ToString("X16", CultureInfo.InvariantCulture)
                .Equals(checksum, StringComparison.OrdinalIgnoreCase)
        )
            throw new InvalidDataException("Fetched global save does not match the catalog");
        Directory.CreateDirectory(Path.GetDirectoryName(final));
        string temporary =
            storeOwner != null
                ? ClusterProtocol.HostSaveStore.Temporary(final, storeOwner)
                : final + ".tmp";
        using (
            FileStream stream = new FileStream(
                temporary,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None
            )
        )
        {
            stream.Write(bytes);
            stream.Flush(durable);
        }
        if (storeOwner != null)
            ClusterProtocol.HostSaveStore.Install(
                temporary,
                final,
                existing => StoredIs(existing, checksum),
                replaceOther: true
            );
        else
            File.Move(temporary, final, true);
    }

    /// <summary>T-0340: a save of the catalogued checksum that is already at <paramref name="path"/> in the host store.</summary>
    private static bool? StoredIs(string path, string checksum) =>
        ulong.TryParse(
            checksum,
            NumberStyles.HexNumber,
            CultureInfo.InvariantCulture,
            out ulong wanted
        )
            ? PartitionSaveFile.StoredIs(path, wanted)
            : false;

    /// <summary>T-0347: any thread (the control server). Idempotent: a second request keeps the first deadline.</summary>
    public object RequestLocalStop(double budgetSeconds)
    {
        if (m_root == null)
            throw new InvalidOperationException("This node has no save store");
        budgetSeconds = Math.Max(5, Math.Min(3600, budgetSeconds));
        bool already = m_localStop;
        if (!already)
        {
            Interlocked.Exchange(
                ref m_localStopDeadlineTicks,
                DateTime.UtcNow.AddSeconds(budgetSeconds).Ticks
            );
            m_localStop = true;
            MyLog.Default?.WriteLineAndConsole(
                "[ClusterPlugin] local stop requested within "
                    + budgetSeconds.ToString("F0", CultureInfo.InvariantCulture)
                    + " s, exits without a save (registry "
                    + (RegistryHeld ? "unreachable" : "not held unreachable")
                    + ", T-0347)"
            );
            ClusterRuntime.ArmExitWatchdog("local stop", (int)budgetSeconds + 20);
        }
        return new
        {
            accepted = true,
            already,
            registryHeld = RegistryHeld,
            budgetSeconds,
        };
    }

    /// <summary>
    /// T-0347, game thread: the node holds no content of its own to save - units keep their saves through the
    /// registry and their host copies - so the stop exits at once.
    /// </summary>
    private void UpdateLocalStop()
    {
        MyLog.Default?.WriteLineAndConsole("[ClusterPlugin] local stop complete");
        ClusterRuntime.ExitProcess(0, "local stop");
    }

    /// <summary>Empties every cockpit in <paramref name="entities"/> whose pilot <paramref name="strip"/> selects, from the Pilot
    /// field and the hierarchy component both (T-0226); returns the number of pilots removed.</summary>
    internal static int StripPilots(
        ulong partitionId,
        IEnumerable<MyObjectBuilder_EntityBase> entities,
        Func<long, bool> strip,
        string reason
    )
    {
        int stripped = 0;
        foreach (MyObjectBuilder_EntityBase entity in entities)
        {
            if (entity is not MyObjectBuilder_CubeGrid grid || grid.CubeBlocks == null)
                continue;
            foreach (MyObjectBuilder_CubeBlock block in grid.CubeBlocks)
            {
                if (
                    block is not MyObjectBuilder_Cockpit cockpit
                    || cockpit.Pilot == null
                    || !strip(cockpit.Pilot.EntityId)
                )
                    continue;
                long pilotId = cockpit.Pilot.EntityId;
                cockpit.Pilot = null;
                // The seat is serialised twice (see ClusterControlServer's ghost-seat strip): the cockpit's
                // hierarchy component carries the same character, and MyHierarchyComponentBase.Deserialize
                // creates every child that does not exist yet. A Pilot-only strip re-created Pilot-020 in the
                // emptied cockpit of P177785 on node-1 (2026-09-23 08:41:14), so the standalone copy's
                // handover to node-1 still aborted, builders differ (T-0226).
                int children = ClusterControlServer.RemoveHierarchyChild(cockpit, pilotId);
                MyLog.Default?.WriteLineAndConsole(
                    "[ClusterPlugin] recovery emptied cockpit "
                        + cockpit.EntityId
                        + " on grid "
                        + grid.EntityId
                        + " in partition "
                        + partitionId
                        + ": its pilot "
                        + pilotId
                        + " "
                        + reason
                        + " hierarchyChildrenRemoved="
                        + children
                );
                stripped++;
            }
        }
        return stripped;
    }

    /// <summary>
    /// T-0226: a character in a cockpit's hierarchy component that is not the cockpit's Pilot. The game only
    /// serialises a seated pilot there, so such a child is an artefact, and MyHierarchyComponentBase.Deserialize
    /// would create it as an unseated body inside the ship: a second incarnation of a character that lives on
    /// elsewhere. The Pilot-only strip of 98fa035/2cfaad5 left exactly this in Pilot-020's cockpit
    /// (72057600832749171) and the grid persisted it, so the duplicate came back on the next start
    /// (P178012/P178159, 2026-09-23 09:06). Returns the number of characters removed.
    /// </summary>
    internal static int StripOrphanSeatCharacters(
        ulong partitionId,
        IEnumerable<MyObjectBuilder_EntityBase> entities
    )
    {
        int removed = 0;
        foreach (MyObjectBuilder_EntityBase entity in entities)
        {
            if (entity is not MyObjectBuilder_CubeGrid grid || grid.CubeBlocks == null)
                continue;
            foreach (MyObjectBuilder_CubeBlock block in grid.CubeBlocks)
            {
                if (
                    block is not MyObjectBuilder_Cockpit cockpit
                    || cockpit.ComponentContainer?.Components == null
                )
                    continue;
                long pilotId = cockpit.Pilot?.EntityId ?? 0;
                foreach (
                    VRage.Game.ObjectBuilders.ComponentSystem.MyObjectBuilder_ComponentContainer.ComponentData data in cockpit
                        .ComponentContainer
                        .Components
                )
                {
                    if (
                        data.Component
                            is not VRage.Game.ObjectBuilders.Components.MyObjectBuilder_HierarchyComponentBase hierarchy
                        || hierarchy.Children == null
                    )
                        continue;
                    foreach (MyObjectBuilder_EntityBase child in hierarchy.Children.ToArray())
                    {
                        if (child is not MyObjectBuilder_Character || child.EntityId == pilotId)
                            continue;
                        hierarchy.Children.Remove(child);
                        removed++;
                        MyLog.Default?.WriteLineAndConsole(
                            "[ClusterPlugin] removed orphan seat character "
                                + child.EntityId
                                + " from cockpit "
                                + cockpit.EntityId
                                + " on grid "
                                + grid.EntityId
                                + " in partition "
                                + partitionId
                                + " (not the cockpit's pilot "
                                + pilotId
                                + ", T-0226)"
                        );
                    }
                }
            }
        }
        return removed;
    }

    /// <summary>T-0350: the heartbeat loop found the registry unreachable; nothing that needs it may start on the game thread.</summary>
    public bool RegistryHeld => m_registryHold;
}
