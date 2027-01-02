using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Xml.Linq;
using Sandbox;
using Sandbox.Definitions;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.World;
using VRage.Library.Utils;
using VRage.Network;
using VRage.Scripting;
using VRage.Utils;

namespace ClusterPlugin;

public static class ClusterRuntime
{
    private static readonly DiagnosticsFeed ClientDiagnostics = new DiagnosticsFeed();
    private const string ControlPortEnvironmentVariable = "CLUSTER_CONTROL_PORT";
    private const string NodeRoleEnvironmentVariable = "CLUSTER_NODE_ROLE";
    private const string ProjectileDistanceCapEnvironmentVariable =
        "CLUSTER_PROJECTILE_DISTANCE_CAP";
    private static ClusterControlServer m_control;
    private static PartitionPersistence m_persistence;
    private static NodeLoad m_load;
    private static readonly long[] NextTickError = new long[6];
    private static WorldAuthorityPersistence m_worldAuthorityPersistence;
    private static Timer m_updateTimer;
    private static bool m_storePaymentReconcileStarted;
    private static int m_updatePending;

    private static readonly ClusterClock m_clock = new ClusterClock();
    private static readonly HttpClient m_registryClient = ClusterHttp.Client(
        TimeSpan.FromSeconds(10)
    );

    /// <summary>
    /// SE-2221: the registry client the heartbeats keep warm. A call that waits on the registry inside a handover uses it, so
    /// a node across the region link pays one round trip, not a TCP handshake as well.
    /// </summary>
    internal static HttpClient RegistryClient => m_registryClient;
    internal static readonly Guid ProcessInstance = Guid.NewGuid();
    internal static long RegistryNodeEpoch;

    /// <summary>
    /// T-0340: this node keeps its saves in its host's store, <c>&lt;runRoot&gt;/saves/&lt;host&gt;/</c>. The REGISTRY decides
    /// it and says so in the registration answer; the node only offers (it has a data root, whose parent is the run
    /// root). Set once, by the registration that precedes every save path being computed.
    /// </summary>
    internal static bool HostStore { get; private set; }

    /// <summary>What the registration answer says about the host store. A registry before T-0340 does not name the
    /// field: saves stay in the node's data dir.</summary>
    internal static bool HostStoreFrom(JsonElement registration, string dataRoot) =>
        registration.TryGetProperty("HostStore", out JsonElement hostStore)
        && hostStore.ValueKind == JsonValueKind.True
        && !string.IsNullOrWhiteSpace(dataRoot);

    /// <summary>Where this node's save files are: its host's store or <c>&lt;dataRoot&gt;/cluster/saves</c> (HostSaveStore.NodeSaves).</summary>
    internal static string SaveRoot() => SaveRoot(HostStore);

    /// <summary>The saves directory in this node's own data dir: where a store-mode node still finds and serves the
    /// files that were not moved into the store (HostSaveStore.Held).</summary>
    internal static string LegacySaveRoot() => SaveRoot(false);

    private static string SaveRoot(bool store)
    {
        string data = Environment.GetEnvironmentVariable("CLUSTER_DATA_ROOT");
        return ClusterProtocol.HostSaveStore.NodeSaves(
            string.IsNullOrWhiteSpace(data) ? AppContext.BaseDirectory : data,
            ClusterHttp.NodeHost,
            store
        );
    }

    private static bool m_isWorldAuthority;
    private static int m_authorityFenced;
    private static long m_pendingAuthorityGeneration = -1;
    public static bool IsClustered { get; private set; }

    /// <summary>
    /// T-0350: the registry does not answer. Set and cleared ONLY by PartitionPersistence.NoteRegistryReachable, together
    /// with its RegistryHeld: any thread that gets no answer sets it, the first answered heartbeat clears
    /// it. While set, nothing on the game thread may make a registry request - each site takes its failure path at once.
    /// Never set on the World Authority (it runs no persistence heartbeat) nor with CLUSTER_REGISTRY_HOLD=0.
    /// </summary>
    public static volatile bool RegistryUnreachable;

    /// <summary>
    /// T-0350: a registry request failed on some thread. Sets the hold when the registry gave no answer
    /// (SaveRetryPolicy.RegistryNoAnswer). Always false, so it can stand in an exception filter:
    /// <c>catch (Exception e) when (ClusterRuntime.NoteRegistryFailure(e)) { throw; }</c>.
    /// </summary>
    internal static bool NoteRegistryFailure(Exception exception)
    {
        m_persistence?.NoteRegistryFailure(exception);
        return false;
    }

    private static T NotingRegistryFailure<T>(Func<T> request)
    {
        try
        {
            return request();
        }
        catch (Exception exception) when (NoteRegistryFailure(exception))
        {
            throw;
        }
    }

    // Orchestration.md §4.2: the node's externally visible lifecycle, served by the control server's
    // /cluster/node-state route without touching the game thread. "Failed" is terminal and precedes exit.
    private static volatile string m_nodeState = "Starting";
    private static volatile string m_nodeStateDetail = "";
    public static string NodeState => m_nodeState;

    private static readonly MaintenancePause Maintenance = new();

    /// <summary>The Registry has asked for a maintenance pause: what the pause waits for should end soon.</summary>
    internal static bool PauseRequested => Maintenance.Requested;
    internal static string MaintenanceId => Maintenance.Held;

    /// <summary>Game thread only: called while it waits out a global command freeze.</summary>
    internal static void MaintenanceWaiting() => Maintenance.WhileWaiting();

    /// <summary>Reported on every heartbeat so the gateway only targets nodes whose world is loaded (T-0059).</summary>
    public static bool IsServing => m_nodeState == "Serving";
    public static string NodeStateDetail => m_nodeStateDetail;

    /// <summary>This incarnation's replication id generator, once registered (T-0268 prefetch trigger).</summary>
    internal static NetworkIdRangeGenerator NetworkIds { get; private set; }

    // HotSpareNodes.md dormant spares: while this registered node has never owned content the
    // whole main loop runs at dormant.hz instead of 60 Hz (WaitForTargetFrameRate seam).
    // m_awakeUntilUtcTicks lets listener threads pre-wake ahead of the first import so no
    // handover phase ever waits on a throttled frame.
    private static volatile bool m_dormant;
    private static long m_awakeUntilUtcTicks;
    public static bool IsDormant => m_dormant;

    /// <summary>Restore the full frame rate now and hold it for at least this long, callable
    /// from any thread. Dormancy re-engages only after the window if the node is still empty.</summary>
    internal static void Wake(double seconds = 60.0)
    {
        long until = DateTime.UtcNow.AddSeconds(seconds).Ticks;
        long previous;
        while (
            (previous = Interlocked.Read(ref m_awakeUntilUtcTicks)) < until
            && Interlocked.CompareExchange(ref m_awakeUntilUtcTicks, until, previous) != previous
        ) { }
        if (m_dormant)
            SetDormant(false, "woken by the control plane");
    }

    private static void SetDormant(bool dormant, string reason)
    {
        if (m_dormant == dormant)
            return;
        m_dormant = dormant;
        float hz = 0f;
        if (dormant)
        {
            try
            {
                hz = Math.Max(1, ClusterConfig.GetInt("dormant.hz"));
            }
            catch
            {
                hz = 4f;
            }
        }
        WaitForTargetFrameRateSeams.ClusterTargetFrequency = hz;
        MyLog.Default?.WriteLineAndConsole(
            "[ClusterPlugin] dormant="
                + (dormant ? "true" : "false")
                + (dormant ? " hz=" + hz : "")
                + " ("
                + reason
                + ")"
        );
    }

    private static void UpdateDormancy()
    {
        if (!IsClustered || IsWorldAuthority)
            return;
        bool eligible = false;
        try
        {
            eligible =
                ClusterConfig.GetBool("dormant.enabled")
                && m_persistence != null
                && m_persistence.DormantEligible()
                && !UnitService.KeepsAwake
                && (
                    Sandbox.Game.Multiplayer.Sync.Clients == null
                    || Sandbox.Game.Multiplayer.Sync.Clients.Count <= 1
                )
                && DateTime.UtcNow.Ticks >= Interlocked.Read(ref m_awakeUntilUtcTicks);
        }
        catch { } // dormancy must never take down the update path; ineligible is the safe answer
        if (eligible != m_dormant)
            SetDormant(eligible, eligible ? "registered and empty" : "content, clients or a wake");
    }

    internal static void SetNodeState(string state, string detail = "")
    {
        m_nodeState = state;
        m_nodeStateDetail = detail;
        string line =
            "[ClusterPlugin] node_state="
            + state
            + (detail.Length == 0 ? "" : " detail=" + SecretRedactor.Redact(detail));
        // Console as well as MyLog: admission failures happen before MyLog exists, and the state
        // transition trail is exactly what P3-REC-01 reads from the captured stdout.
        Console.WriteLine(line);
        MyLog.Default?.WriteLineAndConsole(line);
    }

    private static int m_exitWatchdogArmed;

    /// <summary>Longer than any healthy gap between updates; logs the stuck game thread's stack.</summary>
    private const long GameThreadStuckMilliseconds = 15_000;

    private static long m_lastGameThreadUpdate;
    private static Thread m_gameThread;
    private static int m_gameThreadId;

    /// <summary>A line written before MyLog existed, for the game log on the first update that has one.</summary>
    private static string m_pendingGameLogLine;

    /// <summary>
    /// Every termination decision (fence, drain exit, authority fence) is delivered by setting a flag
    /// the game thread's Update drains into ExitThreadSafe. A game thread that is stuck - blocked in a
    /// recovery fetch against an unhealthy peer, or already gone - never drains it, and the node lives
    /// on as a zombie: fenced in the registry, squatting on its ports, poisoning cluster-status
    /// (node-3, 2026-08-11). The watchdog makes the decision unconditional: if the process is still
    /// alive after the grace period, it is taken down hard. Ownership was already discarded or drained
    /// by the caller, so there is nothing left worth a clean shutdown.
    /// </summary>
    internal static void ArmExitWatchdog(string reason, int graceSeconds = 60)
    {
        if (Interlocked.Exchange(ref m_exitWatchdogArmed, 1) != 0)
            return;
        MyLog.Default?.WriteLineAndConsole(
            "[ClusterPlugin] exit watchdog armed ("
                + graceSeconds
                + "s): "
                + SecretRedactor.Redact(reason)
        );
        new Thread(() =>
        {
            Thread.Sleep(TimeSpan.FromSeconds(graceSeconds));
            MyLog.Default?.WriteLineAndConsole(
                "[ClusterPlugin] exit watchdog fired; terminating process"
            );
            LogStuckGameThread();
            MyLog.Default?.Flush();
            // Environment.Exit runs the process exit handlers, and the dedicated server's shutdown
            // handler performs a FULL graceful session unload - on a fenced node that took 20
            // minutes (node-4, w14, 2026-08-18 09:33-09:53), which is 20 minutes of a dead-to-the-
            // registry node still simulating its units while their recoveries wait. The
            // watchdog exists to bound exactly that, so it has to bound its own exit path too:
            // if Exit has not killed the process shortly, bypass the handlers outright.
            new Thread(() =>
            {
                Thread.Sleep(TimeSpan.FromSeconds(30));
                MyLog.Default?.WriteLineAndConsole(
                    "[ClusterPlugin] exit watchdog: Environment.Exit is stuck in shutdown handlers; failing fast"
                );
                MyLog.Default?.Flush();
                Environment.FailFast("cluster exit watchdog escalation");
            })
            {
                IsBackground = true,
                Name = "ClusterExitWatchdogEscalation",
            }.Start();
            Environment.Exit(3);
        })
        {
            IsBackground = true,
            Name = "ClusterExitWatchdog",
        }.Start();
    }

    /// <summary>SE-883: a game thread that is stuck at the exit is why the node never got to leave by itself. One that ended has nothing to show.</summary>
    private static void LogStuckGameThread()
    {
        Thread gameThread = Volatile.Read(ref m_gameThread);
        long idle = Environment.TickCount64 - Interlocked.Read(ref m_lastGameThreadUpdate);
        if (
            !OperatingSystem.IsLinux()
            || gameThread is { IsAlive: false }
            || idle < GameThreadStuckMilliseconds
        )
            return;
        GameThreadStacks.Log(
            gameThread == null
                ? "the game thread never reached an update"
                : "no game thread update for " + idle / 1000 + " s",
            m_gameThreadId
        );
    }

    [DllImport("libc", EntryPoint = "_exit")]
    private static extern void LibcExit(int status);

    [DllImport("libc", EntryPoint = "gettid")]
    private static extern int LibcGetTid();

    /// <summary>SE-3353: the other plugins' stop, begun when the Registry closes this node.</summary>
    internal static readonly PluginStop PluginStop = new PluginStop(line =>
        LogNodeLine("[ClusterPlugin] " + line)
    );

    /// <summary>
    /// SE-3353: tells the plugins that this node stops, as Magnetar does on a server of its own: the subscribers of
    /// ServerControl.Terminating, before the final saves. Their Dispose is not called, as they still run until the
    /// process exits. A fenced node and a local stop (T-0347) skip this: the first may write nothing any more, the
    /// second has no Gateway to send anything to.
    /// </summary>
    internal static void StopPlugins()
    {
        long limitMs = ClusterConfig.GetInt("drain.pluginStopSeconds") * 1000L;
        if (limitMs <= 0)
            return;
        // The SDK raises the event for its host alone, one handler after the other, so read its handlers instead.
        FieldInfo terminating = typeof(PluginSdk.ServerControl).GetField(
            nameof(PluginSdk.ServerControl.Terminating),
            BindingFlags.Static | BindingFlags.NonPublic
        );
        if (terminating == null)
            LogNodeLine(
                "[ClusterPlugin] ERROR: plugin stop: this Plugin SDK has no Terminating handlers to read"
            );
        PluginStop.Begin(
            (terminating?.GetValue(null) as Action<PluginSdk.ServerTerminationKind>)
                ?.GetInvocationList()
                .Cast<Action<PluginSdk.ServerTerminationKind>>()
                .Select(handler =>
                    (
                        handler.Method.DeclaringType?.Assembly.GetName().Name ?? "?",
                        (Action)(() => handler(PluginSdk.ServerTerminationKind.Shutdown))
                    )
                )
                .ToArray()
                ?? [],
            limitMs
        );
    }

    /// <summary>
    /// Ends the process with <paramref name="code"/> once the plugin has decided to leave (drain
    /// complete, World Authority empty or fenced). T-0162: on Linux the LinuxCompat hub plugin
    /// replaces MySandboxGame.ExitThreadSafe with Process.Kill, so every such exit was a SIGKILL
    /// (exit 137) that exit-code accounting could not tell from an OOM or crash kill. Nothing after
    /// that decision needs the game's unload - the caller has already handed its content over - so
    /// flush the logs and leave with the code. Elsewhere the vanilla path still runs.
    /// </summary>
    internal static void ExitProcess(int code, string reason)
    {
        MyLog.Default?.WriteLineAndConsole(
            "[ClusterPlugin] process exit " + code + ": " + SecretRedactor.Redact(reason)
        );
        NodeProcessIdentity.Exiting(code);
        MySandboxGame.ConfigDedicated.RestartSave = false;
        if (OperatingSystem.IsLinux())
        {
            try
            {
                MyLog.Default?.Flush();
                Console.Out.Flush();
                Console.Error.Flush();
                LibcExit(code);
            }
            catch (Exception exception)
            {
                MyLog.Default?.WriteLineAndConsole(
                    "[ClusterPlugin] process exit via libc failed: " + exception.Message
                );
            }
        }
        MySandboxGame.ExitThreadSafe();
    }

    private static int m_gameThreadWatcherStarted;

    /// <summary>
    /// The exit watchdog only covers PLUGIN termination decisions. An unhandled exception that
    /// unwinds the game loop itself (node-3's duplicate laser-broadcaster key, 2026-08-11) arms
    /// nothing: the loop is gone, vanilla's foreground threads keep CoreCLR alive, and the node
    /// zombifies with its background threads still heartbeating and claiming recoveries into a dead
    /// game thread. Called from Update, so the captured thread is by definition the game thread; the
    /// watcher joins it and arms the watchdog the moment it ends for any reason. A clean shutdown
    /// exits well inside the grace, so the backstop only ever fires on a wedged process.
    /// </summary>
    private static void WatchGameThreadExit()
    {
        if (Interlocked.Exchange(ref m_gameThreadWatcherStarted, 1) != 0)
            return;
        Thread gameThread = Thread.CurrentThread;
        if (OperatingSystem.IsLinux())
            m_gameThreadId = LibcGetTid();
        Volatile.Write(ref m_gameThread, gameThread);
        new Thread(() =>
        {
            gameThread.Join();
            ArmExitWatchdog("game thread exited", graceSeconds: 30);
        })
        {
            IsBackground = true,
            Name = "ClusterGameThreadWatcher",
        }.Start();
        if (OperatingSystem.IsLinux())
            new Thread(WatchLongFrames)
            {
                IsBackground = true,
                Name = "ClusterLongFrameWatcher",
            }.Start();
        HeapWatch.Start();
    }

    /// <summary>SE-1228: one long-frame stack capture per process this often at most.</summary>
    private const long LongFrameStackIntervalMilliseconds = 30 * 60_000;

    /// <summary>
    /// SE-1606: a frame stuck this long gets its stacks even inside that interval. A node is fenced about 60 s into a
    /// hang, and the third of three fenced nodes on octahedron-test left none, because a 3 s frame ten minutes
    /// earlier had used up its capture.
    /// </summary>
    private const long StuckFrameStackMilliseconds = 20_000;

    /// <summary>
    /// SE-1228: the hitch line says how long a frame took, not what it waited on. While the game thread is stuck in one
    /// frame for hitch.stackMs, every thread's stack is logged once. The World Authority's 5-10 s stalls on octahedron-test
    /// had no stack, and reading the code did not find the wait. Not before the session is ready: loading the world takes
    /// frames that long, and one of them would use up the capture.
    /// </summary>
    private static void WatchLongFrames()
    {
        long capturedFrame = 0,
            nextCapture = 0;
        while (true)
        {
            Thread.Sleep(500);
            long frame = Interlocked.Read(ref m_lastGameThreadUpdate),
                now = Environment.TickCount64;
            int threshold = ClusterConfig.GetInt("hitch.stackMs");
            if (
                threshold <= 0
                || now - frame < threshold
                || frame == capturedFrame
                || (now < nextCapture && now - frame < StuckFrameStackMilliseconds)
                || MySession.Static?.Ready != true
            )
                continue;
            capturedFrame = frame;
            nextCapture = now + LongFrameStackIntervalMilliseconds;
            GameThreadStacks.Log(
                "game thread stuck in one frame for " + (now - frame) + " ms",
                m_gameThreadId,
                "long frame"
            );
        }
    }

    /// <summary>
    /// Orchestration.md §4.2: the registry ANSWERED, with a no. Any 4xx-class answer is a definitive
    /// rejection of this incarnation and must be treated as terminal - retry-with-backoff is reserved
    /// for unreachability (no answer at all: connection refused, timeout, 5xx). The 404 of a Gateway that is
    /// closing its listener never gets here: <see cref="ClusterHttp"/> turns it into a refused connection (SE-3452).
    /// </summary>
    internal static bool IsDefinitiveRejection(Exception exception) =>
        exception is System.Net.Http.HttpRequestException { StatusCode: { } status }
        && (int)status >= 400
        && (int)status < 500;

    /// <summary>
    /// Terminal admission failure before the game runs: report Failed through the (already listening)
    /// control server, hold the state visible long enough for a status probe to see it, then exit.
    /// An unregistered node owns nothing, so there is nothing to save.
    /// </summary>
    private static void FailNode(string reason)
    {
        SetNodeState("Failed", reason);
        MyLog.Default?.WriteLineAndConsole(
            "[ClusterPlugin] node admission failed terminally: " + SecretRedactor.Redact(reason)
        );
        Thread.Sleep(TimeSpan.FromSeconds(10));
        Environment.Exit(1);
    }

    public static bool IsWorldAuthority =>
        m_isWorldAuthority && Volatile.Read(ref m_authorityFenced) == 0;
    public static bool IsAuthorityFenced => Volatile.Read(ref m_authorityFenced) != 0;
    public static long AuthorityGeneration { get; private set; }

    public static bool HasAuthorityClock => m_clock.IsInitialized;

    /// <summary>The authority clock's last step, once - see ClusterClock.TakeStep.</summary>
    public static double? TakeClockStep() => m_clock.TakeStep();

    public static double LocalMilliseconds =>
        Stopwatch.GetTimestamp() * 1000d / Stopwatch.Frequency;

    /// <summary>
    /// Cluster time for durable records (global saves, contract grants). Before the first gateway clock sample,
    /// ClusterMilliseconds falls back to the host uptime clock - stamping that places the record days into the cluster's
    /// future, ahead of every record stamped with the real clock. A zero stamp is always in the past, which is the safe
    /// direction for every causality comparison.
    /// </summary>
    public static long CatalogClusterMilliseconds() =>
        m_clock.IsInitialized ? checked((long)ClusterMilliseconds()) : 0;

    public static double ClusterMilliseconds(double vanillaMilliseconds = double.NaN)
    {
        double local = LocalMilliseconds;
        return m_clock.Now(local, double.IsNaN(vanillaMilliseconds) ? local : vanillaMilliseconds);
    }

    /// <summary>
    /// The replication clock: game time minus the accumulated admin time-of-day offset
    /// (WorldAuthority.md §8.2). The offset travels on the ordered global-state channel instead,
    /// so this value stays smooth across admin sets and the node clocks that chase it never step
    /// (Partitioning.md §5's "slewed, never stepped").
    /// </summary>
    public static double AuthorityClockMilliseconds =>
        MySession.Static?.ElapsedGameTime.TotalMilliseconds - TimeOfDayService.OffsetMilliseconds
        ?? ClusterMilliseconds();

    public static bool AcceptClockSample(
        double sendMilliseconds,
        double receiveMilliseconds,
        double gatewayMilliseconds
    ) => m_clock.Sample(sendMilliseconds, receiveMilliseconds, gatewayMilliseconds);

    /// <summary>World Authority: bring the next global save forward (no-op elsewhere).</summary>
    internal static void RequestGlobalSave() => m_worldAuthorityPersistence?.SaveSoon();

    /// <summary>World Authority whose global saves are registered: a durable command waits for one (#1270).</summary>
    internal static bool GlobalSavesPersist => m_worldAuthorityPersistence?.Persists == true;

    public static bool AcceptAuthorityMessage(long generation) =>
        !IsAuthorityFenced && generation > 0 && generation == AuthorityGeneration;

    // The World Authority generation of the latest heartbeat, which the game thread applies at its next update.
    private static long m_announcedAuthorityGeneration;

    /// <summary>
    /// SE-2096: the answer to a command may come under the generation the heartbeat announced before the game thread
    /// applied it. After a World Authority swap the answers to the held commands come from the new one at once, and a
    /// game thread that waits for such an answer applies the new generation only after it: dropped, it timed out.
    /// </summary>
    internal static bool AcceptAnnouncedAuthority(long generation) =>
        !IsAuthorityFenced
        && generation > 0
        && generation == Interlocked.Read(ref m_announcedAuthorityGeneration);

    internal static void AdvanceAuthorityClock(double milliseconds)
    {
        if (
            !IsWorldAuthority
            || !double.IsFinite(milliseconds)
            || milliseconds < 0
            || MySandboxGame.Static == null
        )
            return;
        MySandboxGame.Static.Invoke(
            () =>
            {
                // The gateway relays the offset-free replication clock, so the comparison and the
                // recovered value both re-attach the sun offset.
                long offset = TimeOfDayService.OffsetMilliseconds;
                if (
                    MySession.Static != null
                    && MySession.Static.ElapsedGameTime.TotalMilliseconds - offset < milliseconds
                )
                    MySession.Static.ElapsedGameTime = TimeSpan.FromMilliseconds(
                        milliseconds + offset
                    );
            },
            "ClusterPlugin World Authority clock recovery"
        );
    }

    internal static bool PluginFenceCurrent(PluginSdk.Clustering.OwnerFence fence)
    {
        if (
            fence.Node != Environment.GetEnvironmentVariable("CLUSTER_NODE_ID")
            || fence.Incarnation != RegistryNodeEpoch
            || !IsServing
            || IsAuthorityFenced
        )
            return false;
        return fence.Target.Kind switch
        {
            PluginSdk.Clustering.PluginTargetKind.Node => true,
            PluginSdk.Clustering.PluginTargetKind.WorldAuthority => IsWorldAuthority
                && fence.Generation == AuthorityGeneration,
            // SE-2891: a unit this node simulates at the fence's generation (its epoch)
            PluginSdk.Clustering.PluginTargetKind.Partition => UnitService.StateOf(
                (long)fence.Target.Partition
            ) == (UnitNodeState.Sim, fence.Generation),
            _ => false,
        };
    }

    public static void StartFromEnvironment()
    {
        string value = Environment.GetEnvironmentVariable(ControlPortEnvironmentVariable);
        if (!int.TryParse(value, out int port) || port <= 0)
            return;

        IsClustered = !string.IsNullOrWhiteSpace(
            Environment.GetEnvironmentVariable("CLUSTER_GATEWAY_REGISTRY")
        );
        m_isWorldAuthority = ClusterNodeRole.IsWorldAuthority(
            Environment.GetEnvironmentVariable(NodeRoleEnvironmentVariable)
        );
        GlobalStateChannel.Start(
            Environment.GetEnvironmentVariable("CLUSTER_NODE_ID") ?? string.Empty
        );
        ChatAuthorityPatch.Install();
        GpsAuthorityPatch.Install();
        PositionRegistryService.Install();
        SpawnDirectorService.Install();
        PlayerEntitlements.Install();
        GridAddTrace.Install();
        AntennaGraphService.Install();
        OfflineUnitService.Install(); // SE-2941
        NpcCensusService.Install(); // #1354: the census slots for mod-mes; unset without a registry
        if (IsClustered && IsWorldAuthority)
        {
            ContractTargets.Install(); // SE-2130
            KeepLoaded.Install(); // SE-3366
        }
        RemotePullService.Install();
        OfflineRateCache.Install();
        AccountingClock.Install();
        MyGlobalEventsPatch.Install();
        MyPirateAntennasPatch.Install();
        MySessionComponentContainerDropSystemPatch.Install();
        MySessionComponentEconomyPatch.Install();
        MySessionComponentContractSystemPatch.Install();
        MyGlobalEncountersGeneratorPatch.Install();
        MyPlanetaryEncountersGeneratorPatch.Install();
        MyNeutralShipSpawnerPatch.Install();
        GridTransferService.Install();
        MySpaceFaunaComponentPatch.Install();
        MyPlayerCollectionPatch.Install();
        MyControlAssignmentTracePatch.Install();
        MyCharacterPatch.Install();
        // Imported blocks routinely name a builder identity this node has never seen; vanilla would
        // zero their BuiltBy at AddAuthorship, losing the authorship and failing the handover
        // round-trip validation (the re-export omits the now-default element: "14 != 13 child
        // elements" aborts, 2026-08-14 partition 406).
        MySlimBlockSeams.ClusterPreserveUnknownAuthorship = true;
        // The same for Owner (MyCubeBlock.Init zeroes an owner it has no identity for): a 58 s old
        // node lost a projector's owner to a 7 s replication gap, w22 2026-08-21 17:41:33.
        MyCubeBlockSeams.ClusterPreserveUnknownOwner = true;
        MyBankingSystemPatch.Install();
        MyStoreBlockPatch.Install();
        StorePaymentJournal.Install();
        WaOutbox.Install(); // SE-2236: commands a stop journaled go out again
        MyContractPatch.Install();
        MyFactionCollectionPatch.Install();
        EconomyStations.Install();
        ResearchAuthority.Install();
        ReplicationServerPatch.ClusterAuthorityGeneration = () => AuthorityGeneration;
        WorldAuthorityCheckpointPatch.Install();
        AuthorizeRegistryClient(m_registryClient);
        SecretRedactor.ConfigureFromEnvironment();
        if (
            !string.IsNullOrWhiteSpace(
                Environment.GetEnvironmentVariable("CLUSTER_GATEWAY_REGISTRY")
            )
        )
        {
            ConfigureProjectileDistanceCap();
            ProgrammableBlockMigrationPatch.Install();
            ScriptCompilerPatch.Install();
            MySession.OnUnloading += ScriptCompilerPatch.Clear;
        }
        // Coordinate-system ids are per-process in vanilla and every node loads the same base world,
        // so without this every node issues the same first id and a handover crashes the client (T-0046).
        CoordinateSystemIdPatch.IsClustered = () => IsClustered;
        // SE-2996: the mark plugins read before they store, remove, move or put to sleep a grid (Hangar, the
        // Performance plugin's forced sleep and terrain wake, Octahedron's BridgeMoves). True for a grid this node only
        // shows or holds a final state of, and for one a flip is about to take.
        AppDomain.CurrentDomain.SetData(
            "CometWorks.Cluster.IsFrozen",
            (Func<long, bool>)UnitService.Frozen
        );
        ReplicationTypeTablePatch.Enabled = true;
        MyMultiplayerServerBaseSeams.ClusterAdjustUpdateTime = vanilla =>
            MyTimeSpan.FromMilliseconds(ClusterMilliseconds(vanilla.Milliseconds));
        MyMultiplayerServerBaseSeams.ClusterBeforeWorldRequest =
            RemotePlayerMirrorService.BeforeWorldRequest;
        MySessionSeams.ClusterAdjustElapsedGameTime = session =>
        {
            if (Maintenance.Held == null)
                SessionClockPatch.Postfix(session);
        };
        MySessionSeams.ClusterHoldSimulation = () =>
        {
            bool leaseHeld = m_persistence?.SimulationHeld() == true;
            return Maintenance.BeforeFrame(MySession.Static?.Ready == true) || leaseHeld;
        };
        // The control server binds BEFORE registration (Orchestration §4.2): it must stay responsive
        // through any registration failure, so a Failed node is diagnosable from one /cluster/node-state
        // probe instead of from a wedged half-dead process. Routes needing the unit services answer
        // 503 until Attach below.
        m_control = new ClusterControlServer(null, null, null);
        m_control.Start(port);
        ConfigureNetworkIds();
        TakeOverData();
        if (IsClustered)
        {
            PluginServices.Start();
            StartSharedStore();
        }
        if (
            !string.IsNullOrWhiteSpace(
                Environment.GetEnvironmentVariable("CLUSTER_GATEWAY_REGISTRY")
            )
        )
            VoxelJournalService.Start();
        NodeLoad load = new NodeLoad();
        if (IsClustered)
            load.InstallSlots(); // SE-2483: per-grid cost for the Octahedron plugin and placement
        m_persistence = new PartitionPersistence();
        m_load = load;
        RespawnRegistryService.Install();
        IgcEndpointRegistryService.Install();
        IgcDeliveryService.Install();
        ClusterModChannelService.Install();
        PcuLedgerService.Install();
        SafeZoneLedgerService.Install();
        RespawnCooldownService.Install();
        ResumedClientRespawn.Install();
        ShipStorageService.Install();
        AdminSafeZones.Install();
        PromotionService.Install();
        PlayerForgetService.Install();
        OnlinePlayersService.Install();
        ClusterPresenceAnnouncer.Install();
        PlayerStateService.Install();
        CharacterRegistryService.Install();
        PlayerProfileService.Install();
        TimeOfDayService.Install();
        TrashSettingsService.Install();
        WeatherAuthorityService.Install();
        AsteroidSpawnService.Install();
        // The premade cluster world is the single source of the cluster-wide game rules; the per-node
        // auto-generated dedicated config must not overwrite them at load.
        MySandboxGameSeams.ClusterKeepPremadeSessionSettings = () => IsClustered;
        MySandboxGameSeams.ClusterSaveFolder = () =>
            Environment.GetEnvironmentVariable("CLUSTER_SAVE_FOLDER");
        // T-0345: nothing reads the vanilla world save back. Every role starts with -ignorelastsession from the
        // premade world; units come from the cluster saves, the World Authority from its catalogued global
        // save, voxels from the journal. The autosave still rewrote Saves/<world> every 5 min on every node
        // (46-68 MB plus a Backup copy: ~330 kB/s per serving node, the top disk writer on r85).
        // CLUSTER_VANILLA_AUTOSAVE=1 keeps it.
        if (IsClustered && Environment.GetEnvironmentVariable("CLUSTER_VANILLA_AUTOSAVE") != "1")
        {
            Sandbox.Engine.Utils.MyFakes.ENABLE_AUTOSAVE = false;
            Console.WriteLine("[ClusterPlugin] vanilla world autosave disabled (T-0345)");
        }
        // Opt-in for the test bench: the offline everyone-is-Owner short-circuit hides every
        // AdminOnly rejection, so the P3-SUN-01 lane runs with real promotion levels instead.
        bool strictPromotion =
            Environment.GetEnvironmentVariable("CLUSTER_STRICT_PROMOTION") == "1";
        MySessionSeams.ClusterStrictPromotion = () => strictPromotion && IsClustered;
        if (IsWorldAuthority)
            m_worldAuthorityPersistence = new WorldAuthorityPersistence();
        m_updateTimer = new Timer(
            _ =>
            {
                if (
                    MySandboxGame.Static != null
                    && Interlocked.Exchange(ref m_updatePending, 1) == 0
                )
                {
                    MySandboxGame.Static.Invoke(
                        () =>
                        {
                            try
                            {
                                Update();
                            }
                            finally
                            {
                                Volatile.Write(ref m_updatePending, 0);
                            }
                        },
                        "ClusterPlugin persistence update"
                    );
                }
            },
            null,
            0,
            250
        );
        ClusterControlServer.Attach(load, m_persistence, m_worldAuthorityPersistence);
        // The test utility plugin's session-init hook (null in every release deployment): the first
        // point where MySession.Static and MyAPIUtilities.Static exist, which is what a mod-side
        // harness needs and plugin Init cannot offer.
        ClusterSeams.RaiseServicesInstalled();
    }

    /// <summary>Console as well as MyLog: the registration document is applied before MyLog exists.</summary>
    private static void LogNodeLine(string line)
    {
        Console.WriteLine(line);
        MyLog.Default?.WriteLineAndConsole(line);
    }

    /// <summary>The handover-config revision this node last pulled; both heartbeats offer their answer to it.</summary>
    internal static readonly GatewayConfigPull GatewayConfig = new GatewayConfigPull();

    /// <summary>
    /// Applies the gateway's handover-config document to this node. Keys this build does not know
    /// are skipped and named, not fatal: a gateway may run ahead of a node. Returns false if the
    /// document could not be read or was rejected, so the caller does not latch a revision it never
    /// applied — latching it regardless turned one unreadable document into a permanent, silent
    /// divergence (w22, 2026-08-21).
    /// </summary>
    internal static bool ApplyGatewayConfig(JsonElement document)
    {
        if (
            !ClusterConfig.TryParseDocument(
                document,
                out Dictionary<string, string> update,
                out List<string> unknown,
                out string error
            )
        )
        {
            LogNodeLine("[ClusterPlugin] ERROR: gateway config " + error);
            return false;
        }
        if (unknown.Count != 0)
            LogNodeLine(
                "[ClusterPlugin] gateway config carries unknown keys, skipped: "
                    + string.Join(", ", unknown)
            );
        try
        {
            ClusterConfig.Apply(update);
            return true;
        }
        catch (ArgumentException exception)
        {
            LogNodeLine("[ClusterPlugin] ERROR: gateway config rejected: " + exception.Message);
            return false;
        }
    }

    /// <summary>
    /// SE-2282: where the launcher announces a storage service (CLUSTER_STORAGE), plugins' SharedStore
    /// calls go to it through <see cref="StorageClient"/>, from every host. Without the variable the
    /// SDK keeps its file backend on CLUSTER_SHARED_ROOT.
    /// </summary>
    private static void StartSharedStore()
    {
        string endpoint = Environment.GetEnvironmentVariable(
            PluginSdk.Storage.PluginStorage.StorageServiceVariable
        );
        if (string.IsNullOrWhiteSpace(endpoint))
            return;
        string token = Environment.GetEnvironmentVariable("CLUSTER_STORAGE_TOKEN");
        StorageClient client = StorageClient.Parse(
            endpoint,
            string.IsNullOrWhiteSpace(token) ? RegistryToken : token,
            Environment.GetEnvironmentVariable("CLUSTER_NODE_ID") ?? "node",
            line => LogNodeLine("[ClusterPlugin] " + line)
        );
        if (client == null || !PluginSdk.Storage.PluginStorage.RegisterStoreProvider(client))
        {
            client?.Dispose();
            LogNodeLine(
                "[ClusterPlugin] ERROR: shared store not started (CLUSTER_STORAGE=\""
                    + endpoint
                    + "\"); plugins' storage calls answer Unavailable"
            );
            return;
        }
        s_sharedStore = client;
        if (RegistryNodeEpoch != 0)
            IdentifySharedStore(RegistryNodeEpoch);
        LogNodeLine("[ClusterPlugin] shared store: storage service at " + endpoint);
    }

    private static StorageClient s_sharedStore;

    /// <summary>SE-2446: the storage service checks the writes of this node epoch against the Registry.</summary>
    internal static void IdentifySharedStore(long epoch) =>
        s_sharedStore?.IdentifyAs(
            Environment.GetEnvironmentVariable("CLUSTER_NODE_ID") ?? "node",
            epoch
        );

    /// <summary>SE-2446: a fenced node stores nothing more; its plugins' calls answer Unavailable.</summary>
    internal static void FenceSharedStore(string reason) => s_sharedStore?.Fence(reason);

    /// <summary>The join token this node presents to the registry.</summary>
    internal static string RegistryToken =>
        Environment.GetEnvironmentVariable("CLUSTER_JOIN_TOKEN_CURRENT")
        ?? Environment.GetEnvironmentVariable("CLUSTER_JOIN_TOKEN");

    internal static void AuthorizeRegistryClient(HttpClient client)
    {
        string token = RegistryToken;
        if (!string.IsNullOrWhiteSpace(token))
            client.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
    }

    private static void ConfigureProjectileDistanceCap()
    {
        string value = Environment.GetEnvironmentVariable(ProjectileDistanceCapEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(value))
        {
            if (
                !string.IsNullOrWhiteSpace(
                    Environment.GetEnvironmentVariable("CLUSTER_GATEWAY_REGISTRY")
                )
            )
                throw new ArgumentException(
                    ProjectileDistanceCapEnvironmentVariable + " is required for a clustered node"
                );
            return;
        }
        if (
            !float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float cap)
            || !float.IsFinite(cap)
            || cap <= 0f
        )
            throw new ArgumentException(
                ProjectileDistanceCapEnvironmentVariable + " must be a positive number"
            );
        ProjectileRangePatch.Configure(cap);
    }

    private static void ConfigureNetworkIds()
    {
        string gateway = Environment
            .GetEnvironmentVariable("CLUSTER_GATEWAY_REGISTRY")
            ?.TrimEnd('/');
        string node = Environment.GetEnvironmentVariable("CLUSTER_NODE_ID");
        string endpoint = Environment.GetEnvironmentVariable("CLUSTER_NODE_ENDPOINT");
        if (
            string.IsNullOrWhiteSpace(gateway)
            || string.IsNullOrWhiteSpace(node)
            || string.IsNullOrWhiteSpace(endpoint)
        )
        {
            if (m_isWorldAuthority)
                throw new InvalidOperationException(
                    "World Authority registry admission environment is incomplete"
                );
            return;
        }
        if (m_isWorldAuthority && Environment.GetEnvironmentVariable("CLUSTER_WA_STANDBY") == "1")
            WaitAsStandby(gateway, node, endpoint);
        // Orchestration §4.2: retry-with-backoff is for UNREACHABILITY only, bounded by nodeReadyTimeout;
        // a definitive rejection is terminal on the first answer.
        TimeSpan readyTimeout = NodeReadyTimeout();
        DateTime registrationDeadline = DateTime.UtcNow + readyTimeout;
        SetNodeState("Registering");
        while (true)
        {
            try
            {
                using JsonDocument registration = RegisterNode(
                    m_registryClient,
                    gateway,
                    node,
                    endpoint
                );
                RegistryNodeEpoch = registration.RootElement.GetProperty("Epoch").GetInt64();
                if (registration.RootElement.TryGetProperty("MaintenanceId", out var initialPause))
                    Maintenance.Request(initialPause.GetString());
                IdentifySharedStore(RegistryNodeEpoch);
                m_dataSource = registration.RootElement.TryGetProperty(
                    "DataSource",
                    out JsonElement source
                )
                    ? (
                        source.GetProperty("Node").GetString(),
                        source.GetProperty("DataRoot").GetString()
                    )
                    : null;
                HostStore = HostStoreFrom(
                    registration.RootElement,
                    Environment.GetEnvironmentVariable("CLUSTER_DATA_ROOT")
                );
                string storeLine = HostStore
                    ? "[ClusterPlugin] host save store ON (the registry said so): saves go to "
                        + SaveRoot()
                    : "[ClusterPlugin] host save store OFF (the registry did not grant it, or this node has no data root): saves stay in the node data dir "
                        + SaveRoot();
                // Registration runs before MyLog exists, so MyLog alone dropped the line (T-0340 switch-on bench 2026-10-04:
                // 0 ON/OFF lines on every node and wa-1). Console now, the game log on the first update that has one.
                Console.WriteLine(storeLine);
                if (MyLog.Default != null)
                    MyLog.Default.WriteLine(storeLine);
                else
                    m_pendingGameLogLine = storeLine;
                int role =
                    registration.RootElement.GetProperty("Role").ValueKind == JsonValueKind.String
                        ? (registration.RootElement.GetProperty("Role").GetString() == "WA" ? 1 : 0)
                        : registration.RootElement.GetProperty("Role").GetInt32();
                if ((role == 1) != IsWorldAuthority)
                    throw new InvalidOperationException("Registry returned a different node role");
                AuthorityGeneration = registration
                    .RootElement.GetProperty("AuthorityGeneration")
                    .GetInt64();
                if (
                    registration.RootElement.TryGetProperty(
                        "HandoverConfig",
                        out JsonElement handoverConfig
                    )
                )
                    ApplyGatewayConfig(handoverConfig);
                if (IsWorldAuthority && AuthorityGeneration <= 0)
                    throw new InvalidOperationException(
                        "Registry did not issue a World Authority generation"
                    );
                if (!m_isWorldAuthority)
                    GlobalStateChannel.AuthorityChanged(AuthorityGeneration);
                // EntityIds: the first range is drawn synchronously before any entity can be created;
                // later ranges are fetched by the allocator itself (Docs/Gateway/EntityIdRanges.md).
                (long rangeStart, long rangeEnd) = AllocateEntityIdRange(
                    m_registryClient,
                    gateway,
                    node,
                    RegistryNodeEpoch,
                    true
                );
                EntityIdAllocator.Configure(
                    rangeStart,
                    rangeEnd,
                    () =>
                        NotingRegistryFailure(() =>
                            AllocateEntityIdRange(
                                m_registryClient,
                                gateway,
                                node,
                                RegistryNodeEpoch,
                                false
                            )
                        )
                );
                NetworkIdBlock initial = AllocateNetworkIdBlock(
                    m_registryClient,
                    gateway,
                    node,
                    RegistryNodeEpoch,
                    true
                );
                NetworkIdRangeGenerator generator = new NetworkIdRangeGenerator(
                    initial,
                    () =>
                        NotingRegistryFailure(() =>
                            AllocateNetworkIdBlock(
                                m_registryClient,
                                gateway,
                                node,
                                RegistryNodeEpoch,
                                false
                            )
                        ),
                    () => RegistryUnreachable,
                    backgroundPrefetch: true // SE-2193
                );
                ReplicationNetworkIdGeneratorPatch.Factory = () => generator;
                NetworkIds = generator;
                new Thread(() => RegistrationHeartbeat(gateway, node, RegistryNodeEpoch))
                {
                    IsBackground = true,
                    Name = "ClusterRegistrationHeartbeat",
                }.Start();
                SetNodeState("Registered");
                NodeProcessIdentity.Registered();
                return;
            }
            catch (Exception exception)
            {
                // Log the rejection verbatim (the Post helpers embed the registry's answer body), then
                // stop: a rejected incarnation is never admitted, and blind 409 retries are how the
                // Phase 3 stale-registry wedge presented (Orchestration §4.2).
                if (IsDefinitiveRejection(exception))
                    FailNode("registry rejected this node's registration: " + exception.Message);
                // A local admission contract violation (role mismatch, missing WA generation) is just as
                // terminal: no amount of retrying changes this process's configuration.
                if (exception is InvalidOperationException)
                    FailNode("cluster admission failed: " + exception.Message);
                if (DateTime.UtcNow >= registrationDeadline)
                    FailNode(
                        "registry unreachable past nodeReadyTimeout ("
                            + readyTimeout.TotalSeconds
                            + "s): "
                            + exception.Message
                    );
                MyLog.Default?.WriteLineAndConsole(
                    "[ClusterPlugin] network_id_registry unavailable retry=true error="
                        + SecretRedactor.Redact(exception.Message)
                );
                Thread.Sleep(1000);
            }
        }
    }

    private static readonly AutoResetEvent HeartbeatWake = new(false);
    private static long m_hastenUntilMs;

    /// <summary>
    /// Any thread: a unit stands still until the Registry has asked its target who runs it. That takes a heartbeat of the
    /// source, two of the target and another of the source, up to 4 s at the usual pace. Both nodes send theirs every
    /// 150 ms for the next 3 s.
    /// </summary>
    internal static void HastenHeartbeats()
    {
        Volatile.Write(ref m_hastenUntilMs, Environment.TickCount64 + 3000);
        WakeHeartbeat();
    }

    /// <summary>Any thread: this node has something to report that a player waits for. One heartbeat goes out now, or right
    /// after the one under way.</summary>
    internal static void WakeHeartbeat() => HeartbeatWake.Set();

    private static void RegistrationHeartbeat(string gateway, string node, long epoch)
    {
        while (true)
        {
            var beat = Stopwatch.StartNew();
            long posted = 0;
            // SE-2943: read before the unit and body reports below are sampled (MaintenancePause.Acknowledgment).
            long hold = Maintenance.Frozen;
            try
            {
                double clockSend = LocalMilliseconds;
                using StringContent content = new StringContent(
                    JsonSerializer.Serialize(
                        new
                        {
                            // Liveness: this heartbeat is no ownership report (the persistence heartbeat is); the audit keeps the last one.
                            Node = node,
                            Epoch = epoch,
                            Ownerships = Array.Empty<object>(),
                            Liveness = true,
                            MaintenanceId = Maintenance.Acknowledgment(
                                IsWorldAuthority || GhostGrids.RegistryWritesSettled
                            ),
                            MaintenancePulse = Maintenance.Pulse,
                            // SE-2509: the frame too, so the Registry's stall clock reads the game thread from any
                            // heartbeat that gets through. Only the persistence heartbeat carried it, and that one
                            // can sit in a request timeout through a link-loss return or miss the one heartbeat
                            // that leaks through a cut; the stall branch then took a live region node for stalled.
                            // Only once the session is Ready: during the world load the counter sits at 0, and a
                            // load over the 90 s stall kill got every node of the live world declared Dead.
                            SimulationFrame = MySession.Static is { Ready: true } session
                                ? session.GameplayFrameCounter
                                : -1,
                            LocalSendMilliseconds = clockSend,
                            Serving = IsServing,
                            AccessLobby = AdminSafeZones.AccessLobby,
                            LobbySpawn = AdminSafeZones.LobbySpawn,
                            DeploymentRevision = NodeProcessIdentity.Revision,
                            ConfigurationVerified = NodeProcessIdentity.Verified,
                            ConfigurationFailure = NodeProcessIdentity.Failure,
                            // The offset-free replication clock, NEVER raw ElapsedGameTime: the response
                            // handler re-attaches the sun offset (AdvanceAuthorityClock), so sending it
                            // here too compounds the offset by one heartbeat period per second - a runaway
                            // the whole cluster then slews after (WorldAuthority.md §8.2).
                            AccountingClock = AccountingClock.Proposal(),
                            AuthorityMilliseconds = IsWorldAuthority
                            && MySession.Static?.Ready == true
                                ? AuthorityClockMilliseconds
                                : (double?)null,
                            // SE-2851: the node's unit states (the Registry's UnitReport); its answer's Units below.
                            Units = IsWorldAuthority ? null : UnitService.Reports(),
                            // SE-2940: the bodies here (CharacterUnits).
                            Characters = IsWorldAuthority ? null : CharacterUnits.Post(),
                            CharactersAsOf = IsWorldAuthority
                                ? (long?)null
                                : CharacterUnits.PostedAsOf,
                            SilentGrids = GhostGrids.TakeSilent(),
                            Lacked = GhostGrids.Lacked,
                        }
                    ),
                    System.Text.Encoding.UTF8,
                    "application/json"
                );
                using HttpResponseMessage response = m_registryClient
                    .PostAsync(gateway + "/registry/nodes/heartbeat", content)
                    .GetAwaiter()
                    .GetResult();
                response.EnsureSuccessStatusCode();
                Maintenance.Answered(hold);
                // SE-2940: the Registry answers after committing the body saves of this heartbeat.
                if (!IsWorldAuthority)
                    CharacterUnits.Acknowledge();
                posted = beat.ElapsedMilliseconds;
                double clockReceive = LocalMilliseconds;
                using JsonDocument heartbeat = JsonDocument.Parse(response.Content.ReadAsStream());
                if (heartbeat.RootElement.TryGetProperty("RegistryMilliseconds", out var registry))
                    CharacterUnits.OnRegistryTime(registry.GetInt64());
                if (!IsWorldAuthority)
                    UnitService.OnMessages(
                        heartbeat.RootElement.TryGetProperty("Units", out JsonElement unitMessages)
                            ? unitMessages
                            : default
                    );
                if (
                    !IsWorldAuthority
                    && heartbeat.RootElement.TryGetProperty("NearbyGrids", out JsonElement nearby)
                )
                    GhostGrids.Discover(
                        nearby,
                        heartbeat.RootElement.TryGetProperty("NearbyAsOf", out JsonElement asOf)
                            ? asOf.GetInt64()
                            : 0
                    );
                if (!IsWorldAuthority)
                    GhostCharacters.Discover(
                        heartbeat.RootElement.TryGetProperty(
                            "NearbyCharacters",
                            out JsonElement near
                        )
                            ? near
                            : default
                    );
                if (
                    !IsWorldAuthority
                    && heartbeat.RootElement.TryGetProperty("GridsGone", out JsonElement gone)
                )
                    GhostGrids.DropGone(gone);
                if (
                    !IsWorldAuthority
                    && heartbeat.RootElement.TryGetProperty("GridSources", out JsonElement sources)
                )
                    GhostGrids.TakeSources(sources);
                long worldGeneration = heartbeat
                    .RootElement.GetProperty("WorldAuthorityGeneration")
                    .GetInt64();
                SetAuthorityGeneration(worldGeneration);
                if (
                    m_isWorldAuthority
                    && heartbeat.RootElement.GetProperty("AuthorityGeneration").GetInt64()
                        != AuthorityGeneration
                )
                {
                    FenceWorldAuthority();
                    return;
                }
                if (
                    m_isWorldAuthority
                    && heartbeat.RootElement.TryGetProperty("Lobby", out var lobby)
                )
                    AdminSafeZones.ReceiveLobbyAnchor(lobby);
                // SE-2036: the World Authority has no persistence heartbeat, so it pulls a handover-config revision it
                // has not applied here. A fetch that fails is retried on the next heartbeat and never fences the node.
                try
                {
                    GatewayConfig.Offer(
                        heartbeat.RootElement,
                        () => Get(m_registryClient, gateway + "/registry/handover-config"),
                        ApplyGatewayConfig
                    );
                }
                catch (Exception exception)
                {
                    LogNodeLine(
                        "[ClusterPlugin] gateway config pull failed, retrying: "
                            + SecretRedactor.Redact(exception.Message)
                    );
                }
                if (
                    heartbeat.RootElement.TryGetProperty(
                        "AccountingClock",
                        out JsonElement accountingClock
                    )
                )
                    AccountingClock.Receive(
                        accountingClock.Deserialize<AccountingClock.Sample>(),
                        worldGeneration
                    );
                JsonElement state = heartbeat.RootElement.GetProperty("State");
                bool closed =
                    state.ValueKind == JsonValueKind.String
                        ? state.GetString() == "Closed"
                        : state.GetInt32() == 1;
                // SE-2096: a swap closed it; it leaves when the swap ends, not when the peers have drained.
                if (IsWorldAuthority)
                    m_worldAuthorityPersistence?.Swapping(
                        heartbeat.RootElement.TryGetProperty("WaSwap", out JsonElement swap)
                            && swap.ValueKind == JsonValueKind.True
                    );
                if (IsWorldAuthority && closed)
                    m_worldAuthorityPersistence?.RequestShutdown();
                if (!m_isWorldAuthority)
                {
                    GlobalStateChannel.SetFrozen(
                        heartbeat.RootElement.TryGetProperty("GlobalFreeze", out JsonElement frozen)
                            && frozen.ValueKind == JsonValueKind.True
                    );
                    if (
                        heartbeat.RootElement.TryGetProperty(
                            "GatewayInstance",
                            out JsonElement instance
                        )
                        && instance.ValueKind == JsonValueKind.String
                    )
                        GlobalStateChannel.GatewayInstanceSeen(instance.GetString());
                }
                // SE-2414: a new Gateway process holds none of the WA's journal; it gets the entries since the save again.
                else if (
                    heartbeat.RootElement.TryGetProperty(
                        "GatewayInstance",
                        out JsonElement waGateway
                    )
                    && waGateway.ValueKind == JsonValueKind.String
                )
                    GlobalCommandJournal.GatewaySeen(waGateway.GetString());
                if (heartbeat.RootElement.TryGetProperty("MaintenanceId", out JsonElement pause))
                    Maintenance.Request(pause.GetString());
                // SE-2197: the Registry's link-loss window for this node; its node links hold clients that long.
                DirectTransportNodeLinkPatch.LinkLossHoldSeconds =
                    heartbeat.RootElement.TryGetProperty(
                        "LinkLossHoldSeconds",
                        out JsonElement linkLoss
                    )
                    && linkLoss.ValueKind == JsonValueKind.Number
                        ? linkLoss.GetDouble()
                        : 0;
                // SE-2326: the region host's nodes catching up their voxel journal share its fetch budget.
                VoxelJournalService.RegionFetchShare =
                    heartbeat.RootElement.TryGetProperty("RegionFetchShare", out JsonElement share)
                    && share.ValueKind == JsonValueKind.Number
                        ? Math.Max(1, share.GetInt32())
                        : 1;
                // A region host's window (0 on the main host), parsed once: its nodes cap their voxel journal fetches
                // (SE-2326), and the World Authority keeps their online players that long (SE-2310).
                OnlinePlayersService.RegionHoldSeconds = VoxelJournalService.RegionHostHoldSeconds =
                    heartbeat.RootElement.TryGetProperty(
                        "RegionHostHoldSeconds",
                        out JsonElement regionHold
                    )
                    && regionHold.ValueKind == JsonValueKind.Number
                        ? regionHold.GetDouble()
                        : 0;
                if (
                    heartbeat.RootElement.TryGetProperty(
                        "AuthorityMilliseconds",
                        out JsonElement authorityClock
                    )
                    && authorityClock.ValueKind == JsonValueKind.Number
                    && AcceptAuthorityMessage(worldGeneration)
                )
                {
                    if (IsWorldAuthority)
                    {
                        if (Maintenance.Held == null)
                            AdvanceAuthorityClock(authorityClock.GetDouble());
                    }
                    else
                        AcceptClockSample(clockSend, clockReceive, authorityClock.GetDouble());
                }
            }
            catch (Exception exception)
            {
                // Orchestration §4.2/§4.5: a heartbeat ANSWERED with a definitive refusal means this
                // incarnation is fenced. A running node discards its ownership without saving and exits
                // (the persistence half owns that path); before the game runs there is nothing to
                // discard and the node fails fast.
                if (IsDefinitiveRejection(exception))
                {
                    Console.WriteLine(
                        "[ClusterPlugin] registration heartbeat rejected terminally: "
                            + SecretRedactor.Redact(exception.Message)
                    );
                    if (m_persistence != null)
                        m_persistence.FenceForRejection(
                            "registration heartbeat rejected: " + exception.Message
                        );
                    else
                        FailNode("registration heartbeat rejected: " + exception.Message);
                    return;
                }
                Console.WriteLine(
                    "[ClusterPlugin] network_id_registration heartbeat_failed=true error="
                        + SecretRedactor.Redact(exception.Message)
                );
            }
            // SE-2096: a late heartbeat is a late lease renewal and, during a swap, a node that does not hold its commands.
            // SE-2192: a remote node's heartbeat takes a round trip more.
            if (beat.ElapsedMilliseconds >= 2000 + LinkRtt.Milliseconds)
                Console.WriteLine(
                    "[ClusterPlugin] heartbeat_slow ms="
                        + beat.ElapsedMilliseconds
                        + " postMs="
                        + posted
                );
            HeartbeatWake.WaitOne(
                Environment.TickCount64 < Volatile.Read(ref m_hastenUntilMs) ? 150 : 1000
            );
        }
    }

    private static NetworkIdBlock AllocateNetworkIdBlock(
        HttpClient client,
        string gateway,
        string node,
        long epoch,
        bool initial
    )
    {
        using JsonDocument block = Post(
            client,
            gateway
                + "/registry/network-id-blocks?node="
                + Uri.EscapeDataString(node)
                + "&epoch="
                + epoch.ToString(CultureInfo.InvariantCulture)
        );
        NetworkIdBlock result = new NetworkIdBlock(
            block.RootElement.GetProperty("Start").GetUInt32(),
            block.RootElement.GetProperty("End").GetUInt32()
        );
        Console.WriteLine(
            string.Format(
                CultureInfo.InvariantCulture,
                "[ClusterPlugin] network_id_block allocated node={0} epoch={1} start={2} end={3} initial={4}",
                node,
                epoch,
                result.Start,
                result.End,
                initial.ToString().ToLowerInvariant()
            )
        );
        return result;
    }

    private static (long Start, long End) AllocateEntityIdRange(
        HttpClient client,
        string gateway,
        string node,
        long epoch,
        bool initial
    )
    {
        using JsonDocument range = Post(
            client,
            gateway
                + "/registry/entity-id-ranges?node="
                + Uri.EscapeDataString(node)
                + "&epoch="
                + epoch.ToString(CultureInfo.InvariantCulture)
        );
        uint index = range.RootElement.GetProperty("Index").GetUInt32();
        long start = range.RootElement.GetProperty("Start").GetInt64();
        long end = range.RootElement.GetProperty("End").GetInt64();
        Console.WriteLine(
            string.Format(
                CultureInfo.InvariantCulture,
                "[ClusterPlugin] entity_id_range allocated node={0} epoch={1} index={2} start={3} end={4} initial={5}",
                node,
                epoch,
                index,
                start,
                end,
                initial.ToString().ToLowerInvariant()
            )
        );
        return (start, end);
    }

    private static JsonDocument Post(HttpClient client, string url)
    {
        using HttpResponseMessage response = client.PostAsync(url, null).GetAwaiter().GetResult();
        return ReadRegistryResponse(response);
    }

    /// <summary>
    /// Success parses; failure throws with the registry's answer body embedded, so a terminal
    /// rejection is logged VERBATIM (Orchestration §4.2) instead of as a bare status line. The
    /// status code is preserved for the Conflict filters and the definitive-rejection test.
    /// </summary>
    internal static JsonDocument ReadRegistryResponse(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
        {
            string body;
            try
            {
                body = new StreamReader(response.Content.ReadAsStream()).ReadToEnd();
            }
            catch
            {
                body = "";
            }
            if (body.Length > 500)
                body = body.Substring(0, 500);
            throw new HttpRequestException(
                "registry answered "
                    + (int)response.StatusCode
                    + " "
                    + response.StatusCode
                    + ": "
                    + body.Trim(),
                null,
                response.StatusCode
            );
        }
        return JsonDocument.Parse(response.Content.ReadAsStream());
    }

    /// <summary>
    /// SE-2096: a World Authority started as the warm standby (CLUSTER_WA_STANDBY=1) waits here, before it
    /// registers and so before its world load: Magnetar, the plugins and the DS are up, and a swap costs only
    /// the world load, the restore and the journal tail. It asks the Gateway with its join request every
    /// 250 ms, so a build the Gateway would refuse is refused now and not at the swap, and returns once a swap
    /// promotes it (Docs/Gateway/WorldAuthoritySwap.md). A refusal ends the process, like a refused join.
    /// </summary>
    private static void WaitAsStandby(string gateway, string node, string endpoint)
    {
        SetNodeState("Standby");
        NodeProcessIdentity.Standby();
        var parked = Stopwatch.StartNew();
        TimeSpan giveUp = NodeReadyTimeout();
        StandbyWait.Outcome outcome = StandbyWait.Run(
            () =>
            {
                try
                {
                    using JsonDocument answer = RegisterNode(
                        m_registryClient,
                        gateway,
                        node,
                        endpoint,
                        "/registry/world-authority/standby"
                    );
                    return (
                        answer.RootElement.TryGetProperty("Stop", out JsonElement stop)
                            && stop.GetBoolean(),
                        answer.RootElement.GetProperty("Promote").GetBoolean()
                    );
                }
                catch (Exception exception) when (IsDefinitiveRejection(exception))
                {
                    FailNode("registry refused this standby World Authority: " + exception.Message);
                    throw;
                }
                catch (InvalidOperationException exception)
                {
                    FailNode("cluster admission failed: " + exception.Message);
                    throw;
                }
            },
            giveUp,
            TimeSpan.FromMilliseconds(250),
            (exception, failures) =>
            {
                if (failures % 40 == 0)
                    Console.WriteLine(
                        "[ClusterPlugin] wa_standby poll failed retry=true error="
                            + SecretRedactor.Redact(exception.Message)
                    );
            }
        );
        if (outcome == StandbyWait.Outcome.Promoted)
        {
            Console.WriteLine(
                "[ClusterPlugin] wa_standby promoted=true parkedSeconds="
                    + parked.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)
            );
            return;
        }
        // SE-2155: the cluster stops. SE-2422: or no Gateway answered within the registration deadline. A standby
        // holds nothing, so it ends cleanly either way (an older Gateway refuses it).
        string why =
            outcome == StandbyWait.Outcome.Stop
                ? "the cluster stops"
                : $"no Gateway answered for {giveUp.TotalSeconds:F0} s";
        Console.WriteLine("[ClusterPlugin] wa_standby ended reason=\"" + why + "\"");
        SetNodeState("Stopped", why);
        NodeProcessIdentity.Exiting(0);
        Environment.Exit(0);
    }

    // SE-3067: the slot and data root the registration names when another slot has the World Authority's data.
    private static (string Node, string Root)? m_dataSource;

    private static string OwnDataRoot =>
        Environment.GetEnvironmentVariable("CLUSTER_DATA_ROOT") is { } data
        && !string.IsNullOrWhiteSpace(data)
            ? Path.GetFullPath(data)
            : null;

    /// <summary>
    /// SE-3067: a World Authority promoted in the other slot copies the voxel journal and the mod Storage of the slot
    /// that has them, and tells the Registry. After the registration, so its heartbeats keep the lease meanwhile, and
    /// before the journal and the world load. A failure ends the process; the next one copies again.
    /// </summary>
    private static void TakeOverData()
    {
        if (m_dataSource is not { } source)
            return;
        var clock = Stopwatch.StartNew();
        try
        {
            int files = 0;
            // Nothing is left to take over then. A cluster without a World Authority would not bring it back.
            if (Directory.Exists(source.Root))
                files = WorldAuthorityData.Copy(
                    source.Root,
                    OwnDataRoot,
                    Environment.GetEnvironmentVariable("CLUSTER_WORLD_ID")
                );
            else
                Console.Error.WriteLine(
                    "[ClusterPlugin] ERROR: the data folder "
                        + source.Root
                        + " of "
                        + source.Node
                        + " is gone; serving with this slot's own voxel journal and mod Storage"
                );
            using JsonDocument _ = Post(
                m_registryClient,
                Environment.GetEnvironmentVariable("CLUSTER_GATEWAY_REGISTRY").TrimEnd('/')
                    + "/registry/world-authority/data?node="
                    + Uri.EscapeDataString(Environment.GetEnvironmentVariable("CLUSTER_NODE_ID"))
                    + "&epoch="
                    + RegistryNodeEpoch.ToString(CultureInfo.InvariantCulture)
                    + "&root="
                    + Uri.EscapeDataString(OwnDataRoot)
            );
            Console.WriteLine(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "[ClusterPlugin] wa_data taken over from={0} voxelFiles={1} ms={2}",
                    source.Node,
                    files,
                    clock.ElapsedMilliseconds
                )
            );
        }
        catch (Exception exception)
        {
            FailNode(
                "taking over the World Authority data of "
                    + source.Node
                    + " failed: "
                    + exception.Message
            );
        }
    }

    /// <summary>Orchestration §4.2: how long a node keeps asking an unreachable Gateway (CLUSTER_NODE_READY_TIMEOUT,
    /// seconds, 300 by default).</summary>
    private static TimeSpan NodeReadyTimeout() =>
        TimeSpan.FromSeconds(
            double.TryParse(
                Environment.GetEnvironmentVariable("CLUSTER_NODE_READY_TIMEOUT"),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out double readySeconds
            )
            && readySeconds > 0
                ? readySeconds
                : 300
        );

    internal static JsonDocument RegisterNode(
        HttpClient client,
        string gateway,
        string node,
        string endpoint,
        string route = "/registry/nodes"
    )
    {
        string world = Environment.GetEnvironmentVariable("CLUSTER_WORLD");
        string token = Environment.GetEnvironmentVariable("CLUSTER_JOIN_TOKEN");
        string clusterId = Environment.GetEnvironmentVariable("CLUSTER_ID");
        string worldId = Environment.GetEnvironmentVariable("CLUSTER_WORLD_ID");
        string configHash = Environment.GetEnvironmentVariable("CLUSTER_CONFIG_HASH");
        if (new[] { world, token, clusterId, worldId, configHash }.Any(string.IsNullOrWhiteSpace))
            throw new InvalidOperationException("Cluster admission environment is incomplete");
        string settings = Path.Combine(Path.GetFullPath(world), "Sandbox.sbc");
        double syncDistance = double.Parse(
            XDocument
                .Load(settings)
                .Descendants()
                .Single(x => x.Name.LocalName == "SyncDistance")
                .Value,
            CultureInfo.InvariantCulture
        );
        if (ProjectileRangePatch.Cap > syncDistance)
            throw new InvalidOperationException(
                ProjectileDistanceCapEnvironmentVariable + " cannot exceed the world SyncDistance"
            );
        var request = new
        {
            Node = node,
            Endpoint = endpoint,
            Instance = ProcessInstance,
            Token = token,
            ClusterId = clusterId,
            WorldId = worldId,
            ClusterConfigHash = configHash,
            BinaryVersion = MySandboxGame.BuildVersion.ToString(),
            ReplicationTypeTableHash = ClusterPluginHost.ReplicationTableHash(),
            WorldSettingsHash = ClusterProtocol.WorldSettingsHash.Of(settings),
            SyncDistance = syncDistance,
            Role = IsWorldAuthority ? 1 : 0,
            // T-0320: node control lists every node as "node-9 @host pid 12345"; the launcher sets CLUSTER_NODE_HOST to
            // the host name of its hosts file, the machine name is the fallback.
            Host = string.IsNullOrWhiteSpace(
                Environment.GetEnvironmentVariable("CLUSTER_NODE_HOST")
            )
                ? Environment.MachineName
                : Environment.GetEnvironmentVariable("CLUSTER_NODE_HOST"),
            Pid = System.Diagnostics.Process.GetCurrentProcess().Id,
            // T-0340: the node can keep its saves in its host's store (it has a data root); the registry answers whether it does.
            HostStore = !string.IsNullOrWhiteSpace(
                Environment.GetEnvironmentVariable("CLUSTER_DATA_ROOT")
            ),
            // T-0321: the ADVERTISED endpoint (CLUSTER_NODE_CONTROL_ENDPOINT), the one peers on other hosts can dial;
            // without it the bind, as before.
            ControlEndpoint = AdvertisedControlEndpoint(),
            // SE-2094: the Gateway refuses a build it cannot run next to.
            Compatibility = ClusterProtocol.Compatibility.Own,
            // SE-2502: the bundle this process runs, so a WA swap is not made onto a standby that Host is about to
            // restart onto another one.
            DeploymentRevision = NodeProcessIdentity.Revision,
            // SE-3067: the other World Authority slot of this host copies this one's voxel journal and mod Storage.
            DataRoot = IsWorldAuthority ? OwnDataRoot : null,
        };
        using StringContent content = new StringContent(
            JsonSerializer.Serialize(request),
            System.Text.Encoding.UTF8,
            "application/json"
        );
        using HttpResponseMessage response = client
            .PostAsync(gateway + route, content)
            .GetAwaiter()
            .GetResult();
        return ReadRegistryResponse(response);
    }

    /// <summary>T-0321: the control endpoint this node registers and hands out as a save holder.</summary>
    internal static string AdvertisedControlEndpoint() =>
        ClusterProtocol.ClusterNet.AdvertisedControlEndpoint(
            Environment.GetEnvironmentVariable("CLUSTER_NODE_CONTROL_ENDPOINT"),
            Environment.GetEnvironmentVariable("CLUSTER_CONTROL_BIND"),
            int.Parse(
                Environment.GetEnvironmentVariable(ControlPortEnvironmentVariable),
                CultureInfo.InvariantCulture
            )
        );

    private static int m_credentialFenced;

    /// <summary>
    /// T-0321 stale-node rule: the REGISTRY answered this node with an explicit credential rejection (credential_rejected,
    /// node_id_retired, stale_incarnation - see ClusterNet.RejectionCode), so this process is not part of the cluster
    /// the registry runs: a leftover of another start, or a retired incarnation. Log the incident once and leave through
    /// the epoch-fence path - ownership discarded, nothing saved or released, exit watchdog armed. Timeouts, connection
    /// errors and 5xx never get here.
    /// </summary>
    internal static void RegistryCredentialRejected(Uri uri, string code, string token)
    {
        if (Interlocked.Exchange(ref m_credentialFenced, 1) != 0)
            return;
        string endpoint;
        try
        {
            endpoint = AdvertisedControlEndpoint();
        }
        catch (Exception)
        {
            endpoint = "?";
        }
        string line = string.Format(
            CultureInfo.InvariantCulture,
            "[ClusterPlugin] credential_rejected by registry: node={0} epoch={1} host={2} pid={3} endpoint={4} route={5} code={6} token_fp={7}; exiting without saving",
            Environment.GetEnvironmentVariable("CLUSTER_NODE_ID"),
            Interlocked.Read(ref RegistryNodeEpoch),
            ClusterHttp.NodeHost,
            Environment.ProcessId,
            endpoint,
            uri.AbsolutePath,
            code,
            ClusterProtocol.ClusterNet.Fingerprint(token)
        );
        Console.WriteLine(line);
        MyLog.Default?.WriteLineAndConsole(line);
        string reason = "registry credential rejection (" + code + " on " + uri.AbsolutePath + ")";
        if (Interlocked.Read(ref RegistryNodeEpoch) <= 0)
        {
            // Still registering: the registration loop treats the same 4xx as definitive and fails the node.
            return;
        }
        if (m_isWorldAuthority)
        {
            Interlocked.Exchange(ref m_authorityFenced, 1);
            ArmExitWatchdog(reason);
            ExitProcess(3, reason);
        }
        else if (m_persistence != null)
            m_persistence.FenceForRejection(reason);
        else
            new Thread(() => FailNode(reason))
            {
                IsBackground = true,
                Name = "ClusterCredentialFence",
            }.Start();
    }

    private static readonly ConcurrentDictionary<string, long> m_peerRejectionReported =
        new ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// T-0321: a PEER rejected this node's credential. The caller does not exit - the peer may be the stale one. The
    /// registry is told (at most once per peer endpoint per 10 s) and fences whichever incarnation is stale; if that is
    /// this node, its answer is itself a registry rejection and <see cref="RegistryCredentialRejected"/> takes over.
    /// </summary>
    internal static void PeerCredentialRejected(Uri uri, string code, string body, string token)
    {
        string authority = uri.GetLeftPart(UriPartial.Authority);
        long now = Environment.TickCount64;
        if (m_peerRejectionReported.TryGetValue(authority, out long last) && now - last < 10_000)
            return;
        m_peerRejectionReported[authority] = now;
        (string peer, long peerEpoch) = ClusterProtocol.ClusterNet.RejectingPeer(body);
        string fingerprint = ClusterProtocol.ClusterNet.Fingerprint(token);
        string line = string.Format(
            CultureInfo.InvariantCulture,
            "[ClusterPlugin] credential_rejected by peer: peer={0} peer_epoch={1} endpoint={2} route={3} code={4} token_fp={5}; reporting it, not exiting",
            peer ?? "?",
            peerEpoch,
            authority,
            uri.AbsolutePath,
            code,
            fingerprint
        );
        Console.WriteLine(line);
        MyLog.Default?.WriteLineAndConsole(line);
        string gateway = Environment
            .GetEnvironmentVariable("CLUSTER_GATEWAY_REGISTRY")
            ?.TrimEnd('/');
        if (string.IsNullOrWhiteSpace(gateway))
            return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                using StringContent content = new StringContent(
                    JsonSerializer.Serialize(
                        new
                        {
                            Reporter = Environment.GetEnvironmentVariable("CLUSTER_NODE_ID"),
                            ReporterEpoch = Interlocked.Read(ref RegistryNodeEpoch),
                            PeerEndpoint = authority,
                            Route = uri.AbsolutePath,
                            Code = code,
                            Peer = peer,
                            PeerEpoch = peerEpoch,
                            TokenFingerprint = fingerprint,
                        }
                    ),
                    System.Text.Encoding.UTF8,
                    "application/json"
                );
                using HttpResponseMessage response = m_registryClient
                    .PostAsync(gateway + "/registry/peer-rejections", content)
                    .GetAwaiter()
                    .GetResult();
                MyLog.Default?.WriteLineAndConsole(
                    "[ClusterPlugin] peer credential rejection reported: "
                        + (int)response.StatusCode
                        + " "
                        + SecretRedactor.Redact(
                            response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                        )
                );
            }
            catch (Exception exception)
            {
                MyLog.Default?.WriteLineAndConsole(
                    "[ClusterPlugin] peer credential rejection report failed: "
                        + SecretRedactor.Redact(exception.Message)
                );
            }
        });
    }

    internal static bool WorldAuthorityReadyToServe(
        string state,
        bool sessionReady,
        bool checkpointRestored,
        bool fenced
    ) => state == "Registered" && sessionReady && checkpointRestored && !fenced;

    /// <summary>
    /// SE-2849: every game frame (the plugin's Update), on a regular node with a loaded session: the ghost grids' tick.
    /// Never throws: an exception from the plugin's Update stops it for good.
    /// </summary>
    public static void Tick()
    {
        if (
            m_load == null
            || m_isWorldAuthority
            || Maintenance.Held != null
            || IsAuthorityFenced
            || MySession.Static?.Ready != true
        )
            return;
        TickStep(0, "ghost grids", GhostGrids.Tick);
        TickStep(1, "ghost characters", GhostCharacters.Tick);
        TickStep(2, "seated ghost characters", GhostCharacters.TickPilots);
        TickStep(3, "sent bodies", CharacterUnits.HoldSent);
        TickStep(4, "deaths", CharacterUnits.ApplyDeaths);
        TickStep(5, "ghost floors", GhostFloors.Tick);
    }

    /// <summary>One part of <see cref="Tick"/>: when it fails, the parts after it still run.</summary>
    private static void TickStep(int index, string name, Action step)
    {
        try
        {
            step();
        }
        catch (Exception exception)
        {
            long now = Environment.TickCount64;
            if (now < NextTickError[index])
                return;
            NextTickError[index] = now + 60_000;
            MyLog.Default?.WriteLineAndConsole(
                "[ClusterPlugin] fast tick failed at "
                    + name
                    + " (logged once a minute): "
                    + exception
            );
        }
    }

    private static readonly Dictionary<string, long> NextUpdateError = new();

    /// <summary>
    /// One service of <see cref="Update"/> that reports to the World Authority or applies its answers. An exception out
    /// of Update stops the server, so a failure here costs this call only: the service runs again on its next turn, and
    /// nothing after it relies on it. The ledgers (money, contracts, factions, identities, storage), the unit saves and
    /// <see cref="CharacterUnits"/> stay unguarded: going on after one of those stopped halfway could lose or
    /// duplicate what they keep.
    /// </summary>
    internal static void Guarded(string name, Action update)
    {
        try
        {
            update();
        }
        catch (Exception exception)
        {
            long now = Environment.TickCount64;
            if (NextUpdateError.TryGetValue(name, out long next) && now < next)
                return;
            NextUpdateError[name] = now + 60_000;
            MyLog.Default?.WriteLineAndConsole(
                "[ClusterPlugin] update failed at "
                    + name
                    + " (logged once a minute): "
                    + SecretRedactor.Redact(exception.ToString())
            );
        }
    }

    public static void Update()
    {
        Interlocked.Exchange(ref m_lastGameThreadUpdate, Environment.TickCount64);
        AccountingClock.Update();
        if (IsClustered)
            Guarded("ClientDiagnostics", ClientDiagnostics.Update);
        Guarded("GridListCommand", GridListCommand.Update);
        Guarded("LobbyCommand", LobbyCommand.Update);
        Guarded("AdminMenuService", AdminMenuService.Update);
        Guarded("JumpObstacleService", JumpObstacleService.Update);
        WatchGameThreadExit();
        UpdateDormancy();
        ApplyPendingAuthorityGeneration();
        PluginServices.Instance?.Update();
        if (IsAuthorityFenced)
            return;
        if (MySession.Static?.Ready == true)
        {
            // WA has no unit loader to announce Serving. Its checkpoint/ledger restore
            // completes before vanilla session readiness; registration alone is insufficient.
            // #1318: and not before the commands journaled since its restored save are replayed (GlobalStateChannel.Update).
            if (
                IsWorldAuthority
                && m_worldAuthorityPersistence != null
                && !GlobalCommandJournal.ReplayPending
                && WorldAuthorityReadyToServe(
                    NodeState,
                    MySession.Static.Ready,
                    WorldAuthorityCheckpointPatch.Restored,
                    IsAuthorityFenced
                )
            )
                SetNodeState("Serving");
            if (IsServing)
                NodeProcessIdentity.Ready();
            GlobalStateChannel.Update();
        }
        if (Maintenance.Held != null && IsServing)
        {
            // Keep final captures, recovery, save replication and fencing alive during the hold.
            if (IsWorldAuthority)
                m_worldAuthorityPersistence?.Update();
            else
                m_persistence?.Update();
            return;
        }
        Guarded("GpsAuthorityPatch", GpsAuthorityPatch.Update);
        MyPlayerCollectionPatch.Update();
        MyBankingSystemPatch.Update();
        StorePaymentHolds.Update(); // SE-1525
        ContractLedger.Update();
        ContractOffers.Update(); // SE-2941: a unit's contract offers follow the node that simulates it
        StationContractOffers.Update();
        MyFactionCollectionPatch.Update();
        EconomyStations.Update();
        ResearchAuthority.Update();
        Guarded("PositionRegistryService", PositionRegistryService.Update);
        OfflineUnitService.Update(); // SE-2941: offline units' ledgers, reported by their owners, read by the World Authority
        OfflineUnitGrids.Update(); // SE-2945: the offline units' grid rows a park didn't report, read from their saves
        if (IsWorldAuthority)
        {
            ContractTargets.Update(); // SE-2130: the grids contracts point at, for the offline NPC cleanup
            KeepLoaded.Update(); // SE-3366: the grids a plugin keeps loaded
        }
        NpcCensusService.Update(); // #1354: the cluster-wide NPC census, polled every 5 s
        OfflineUnitNpc.Update(); // SE-2941: census rows of offline units nobody reported, read from their saves
        UnknownOwnerGuard.Update(); // #1365: grids owned by an identity this node does not know, one walk a minute
        // Measurement only, throttled to one walk per 3600 frames. See PhysicsBodyCensus.
        PhysicsBodyCensus.Update();
        if (m_pendingGameLogLine != null && MyLog.Default != null)
        {
            MyLog.Default.WriteLine(m_pendingGameLogLine);
            m_pendingGameLogLine = null;
        }
        if (IsClustered && IsServing && !IsWorldAuthority)
        {
            UnvisitedNpcSweeper.Update(); // #1354: unvisited/gap NPC removal; npc.sweepSeconds (default 60, 0 = off)
            WreckageCleaner.Update(); // #1390: small cheap wreckage; cleanup.wreckSeconds (default 0 = off)
            BotShipCleaner.Update(); // SE-1316: ships bots left, after each backup; cleanup.botShips (default off)
            DropContainerRemovalService.Update(); // #1391: drops with no removal deadline get vanilla's
        }
        GroupPoolScrubber.Update(); // T-0147, drops pooled grid groups that pin closed grids; CLUSTER_GROUP_SCRUB_SECONDS (default 60)
        ClientChildRepair.Update(); // T-0225, re-sends block child replicables a client lacks; CLUSTER_CHILD_REPAIR_SECONDS (default 5)
        VoxelRegionService.Update(); // SE-2534, edited planet regions for clients with OctahedronMod
        ClientLayerRefresh.Update(); // T-0300, early update-layer refresh on motion (CLUSTER_LAYER_REFRESH_METERS, default 500)
        Guarded("AntennaGraphService", AntennaGraphService.Update);
        RemoteTakes.Update(); // SE-3034
        LaserCallUpService.Update();
        OfflineRateCache.Update();
        OfflineCompensation.UpdateObservations();
        ShipAntennaService.Update(); // T-0186, no-op unless CLUSTER_SHIP_ANTENNA_RULE is set (default off)
        RespawnRegistryService.Update();
        Guarded("IgcEndpointRegistryService", IgcEndpointRegistryService.Update);
        Guarded("IgcDeliveryService", IgcDeliveryService.Update);
        Guarded("PcuLedgerService", PcuLedgerService.Update);
        Guarded("SafeZoneLedgerService", SafeZoneLedgerService.Update);
        Guarded("RespawnCooldownService", RespawnCooldownService.Update);
        ShipStorageService.Update();
        Guarded("AdminSafeZones", AdminSafeZones.Update);
        Guarded("PromotionService", PromotionService.Update);
        Guarded("OnlinePlayersService", OnlinePlayersService.Update);
        Guarded("RemotePlayerMirrorService", RemotePlayerMirrorService.Update);
        Guarded("AdminPlayerMarkers", AdminPlayerMarkers.Update); // SE-1596: Alt-F10 Show players for players on other nodes; CLUSTER_ADMIN_SHOW_PLAYERS=0 turns it off
        Guarded("PlayerStateService", PlayerStateService.Update);
        Guarded("CharacterRegistryService", CharacterRegistryService.Update);
        Guarded("PlayerProfileService", PlayerProfileService.Update);
        BroadcasterLatchProbe.Update();
        ControlReassertService.Update();
        JetpackResyncService.Update();
        Guarded("TimeOfDayService", TimeOfDayService.Update);
        Guarded("TrashSettingsService", TrashSettingsService.Update);
        Guarded("WeatherAuthorityService", WeatherAuthorityService.Update);
        AsteroidSpawnService.Update();
        AsteroidStorageWarmup.Update(); // once per node process: procedural asteroid storages cached off the game thread
        SpawnDirectorService.Update();
        DropContainerDirectorService.Update();
        ContainerGpsSweep.Update(); // SE-1146: the WA deletes drop markers past vanilla's drop lifetime or over drops.maxActive
        GpsNameCapSweep.Update(); // SE-2000: the WA keeps at most gps.maxPerName entries per name of gps.cappedNames per player
        EncounterDirectorService.Update();
        VoxelJournalService.Instance?.Update();
        KeptView.Tick(); // SE-3007
        ReplicationClientViewPatch.UpdateWaitingVoxels(); // T-0368: carried asteroids a target adopts once it has generated and caught them up
        HavokBodyAudit.Update(); // T-0266: 1 Hz scan for live bodies whose native object is already gone
        Shared.Patches.VoxelClipmapWaitSetPatch.Update(); // T-0274: voxel clipmap wait-set count, 5 min
        HavokOrphanBodyFix.Update(); // T-0274: bodies vanilla Deactivate orphaned, disposed; 5 min count line
        if (!IsWorldAuthority && MySession.Static?.Ready == true)
        {
            m_persistence?.Update();
            if (!m_storePaymentReconcileStarted && IsClustered && AuthorityGeneration > 0)
            {
                m_storePaymentReconcileStarted = true;
                // Reconciliation blocks on World Authority round trips - never on the update path.
                new System.Threading.Thread(() =>
                    StorePaymentJournal.Reconcile(
                        MyBankingSystemPatch.ChangeBalanceWithOperation,
                        MyBankingSystemPatch.Command
                    )
                )
                {
                    IsBackground = true,
                    Name = "ClusterStorePaymentReconcile",
                }.Start();
            }
        }
        else if (IsWorldAuthority && MySession.Static?.Ready == true)
        {
            m_worldAuthorityPersistence?.Update();
        }
    }

    internal static JsonDocument Get(HttpClient client, string url)
    {
        using HttpResponseMessage response = client.GetAsync(url).GetAwaiter().GetResult();
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(response.Content.ReadAsStream());
    }

    internal static void SetAuthorityGeneration(long generation)
    {
        if (generation < 0)
            throw new ArgumentOutOfRangeException(nameof(generation));
        if (m_isWorldAuthority)
            return;
        Interlocked.Exchange(ref m_announcedAuthorityGeneration, generation);
        if (MySession.Static?.Ready == true)
            Interlocked.Exchange(ref m_pendingAuthorityGeneration, generation);
        else if (AuthorityGeneration != generation)
            ApplyAuthorityGeneration(generation);
    }

    private static void ApplyPendingAuthorityGeneration()
    {
        long generation = Interlocked.Exchange(ref m_pendingAuthorityGeneration, -1);
        if (generation >= 0)
            ApplyAuthorityGeneration(generation);
    }

    private static void ApplyAuthorityGeneration(long generation)
    {
        if (AuthorityGeneration == generation)
            return;
        AuthorityGeneration = generation;
        MyPlayerCollectionPatch.AuthorityChanged(generation);
        AntennaGraphService.AuthorityChanged(generation);
        RespawnRegistryService.AuthorityChanged(generation);
        IgcEndpointRegistryService.AuthorityChanged(generation);
        IgcDeliveryService.AuthorityChanged(generation);
        GlobalStateChannel.AuthorityChanged(generation);
    }

    private static void FenceWorldAuthority()
    {
        if (Interlocked.Exchange(ref m_authorityFenced, 1) != 0)
            return;
        MyLog.Default?.WriteLineAndConsole(
            "[ClusterPlugin] World Authority generation fenced; exiting"
        );
        ArmExitWatchdog("World Authority generation fenced");
        ExitProcess(3, "World Authority generation fenced");
    }
}
