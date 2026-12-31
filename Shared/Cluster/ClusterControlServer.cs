using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Sandbox;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Engine.Multiplayer;
using Sandbox.Engine.Physics;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.GameSystems.BankingAndCurrency;
using Sandbox.Game.Gui;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.Replication;
using Sandbox.Game.Weapons;
using Sandbox.Game.World;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.Game.ObjectBuilders.ComponentSystem;
using VRage.ModAPI;
using VRage.Network;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRage.Utils;
using VRage.Voxels;
using VRageMath;

namespace ClusterPlugin;

internal sealed partial class ClusterControlServer
{
    private static NodeLoad m_load;
    private static PartitionPersistence m_persistence;
    private static WorldAuthorityPersistence m_worldAuthorityPersistence;

    private HttpListener m_listener = new HttpListener();
    private Thread m_thread;
    private static byte[] m_adminTokenHash;
    private volatile bool m_running;

    public ClusterControlServer(
        NodeLoad load,
        PartitionPersistence persistence,
        WorldAuthorityPersistence worldAuthorityPersistence
    )
    {
        m_load = load;
        m_persistence = persistence;
        m_worldAuthorityPersistence = worldAuthorityPersistence;
    }

    /// <summary>
    /// Orchestration §4.2: the listener binds before registration so a failing node stays diagnosable;
    /// the node services attach once registration succeeded and the game runtime exists. Until
    /// then every route except /cluster/node-state answers 503.
    /// </summary>
    internal static void Attach(
        NodeLoad load,
        PartitionPersistence persistence,
        WorldAuthorityPersistence worldAuthorityPersistence
    )
    {
        m_load = load;
        m_persistence = persistence;
        m_worldAuthorityPersistence = worldAuthorityPersistence;
    }

    public void Start(int port)
    {
        if (m_running)
        {
            return;
        }

        IPAddress bind = IPAddress.Parse(
            Environment.GetEnvironmentVariable("CLUSTER_CONTROL_BIND") ?? "127.0.0.1"
        );
        RequireInternalBind(bind);
        if (!IPAddress.IsLoopback(bind))
        {
            string token = Environment.GetEnvironmentVariable("CLUSTER_ADMIN_TOKEN");
            if (string.IsNullOrWhiteSpace(token))
                throw new InvalidOperationException(
                    "CLUSTER_ADMIN_TOKEN is required for non-loopback control"
                );
            m_adminTokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        }
        // T-0321: a LAN bind listens on the loopback prefix too, so local tools keep today's unauthenticated
        // access; the credential is decided per request from the prefix it arrived on (Handle).
        string[] prefixes = ClusterProtocol.ClusterNet.ControlPrefixes(bind, port, "/cluster/");
        string host = string.Join(" and ", prefixes.Select(prefix => new Uri(prefix).Authority));
        Bind(prefixes);
        m_running = true;
        m_thread = new Thread(ListenLoop) { Name = "ClusterControl", IsBackground = true };
        m_thread.Start();
        Log("Cluster control listening on " + host);
    }

    //: A control port freed moments ago is not free yet. The rotator kills a node and
    //: relaunches it, and the dying process can still hold the port when the new one binds:
    //: w26 2026-09-02 15:08:55 lost node-5 to exactly that, twice, and the cluster ran with
    //: no hot spare until a manual start_node. The harness side now waits for the port
    //: (cluster-regression 690ba97); this is the other half, because a node that cannot bind
    //: for a few hundred milliseconds should cost a few hundred milliseconds, not itself.
    private static readonly TimeSpan BindTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan BindRetryDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Bind the control listener, waiting out a port a previous incarnation has not released.
    /// </summary>
    /// <remarks>
    /// The managed HttpListener does not report a contended bind as AddressAlreadyInUse:
    /// HttpEndPointListener's constructor starts accepting before its lock object is assigned,
    /// so the contended path surfaces as ArgumentNullException out of Monitor.Enter(null),
    /// which reads like a bug anywhere but the port. That is why ArgumentNullException is
    /// caught here alongside the two exceptions a bind failure is supposed to raise.
    ///
    /// A failed Start leaves the listener in whatever state it got to, so each attempt gets a
    /// fresh one rather than reusing the object that just threw. After BindTimeout the
    /// exception is rethrown unchanged: under Magnetar an exception escaping plugin start
    /// exits the node, which is the right outcome for a port that is genuinely taken - it is
    /// only the transient case this exists to survive.
    /// </remarks>
    private void Bind(string[] prefixes)
    {
        string prefix = string.Join(" ", prefixes);
        Stopwatch waited = Stopwatch.StartNew();
        int attempts = 0;
        while (true)
        {
            attempts++;
            try
            {
                foreach (string each in prefixes)
                    m_listener.Prefixes.Add(each);
                m_listener.Start();
                // T-0324: without TCP_NODELAY a 16-65 KB response (/capture, /save-file, /partitions ...) waited ~44 ms
                // for the caller's delayed ACK on a same-host kept-alive connection.
                ClusterProtocol.HttpListenerNoDelay.Apply(m_listener, Log);
                if (attempts > 1)
                {
                    Log(
                        "Cluster control bound "
                            + prefix
                            + " on attempt "
                            + attempts
                            + " after "
                            + waited.ElapsedMilliseconds
                            + " ms of contention"
                    );
                }
                return;
            }
            catch (Exception e)
                when (e is HttpListenerException
                    || e is System.Net.Sockets.SocketException
                    || e is ArgumentNullException
                )
            {
                if (waited.Elapsed >= BindTimeout)
                {
                    Log(
                        "Cluster control could not bind "
                            + prefix
                            + " in "
                            + waited.Elapsed.TotalSeconds.ToString(
                                "0.0",
                                CultureInfo.InvariantCulture
                            )
                            + " s over "
                            + attempts
                            + " attempts: "
                            + e.GetType().Name
                            + ": "
                            + e.Message
                    );
                    throw;
                }
                m_listener = new HttpListener();
                Thread.Sleep(BindRetryDelay);
            }
        }
    }

    private static void RequireInternalBind(IPAddress bind)
    {
        if (IPAddress.IsLoopback(bind))
            return;
        string[] networks = (
            Environment.GetEnvironmentVariable("CLUSTER_INTERNAL_NETWORKS") ?? string.Empty
        ).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (networks.Any(value => InNetwork(bind, value)))
            return;
        throw new InvalidOperationException(
            "Non-loopback cluster control bind is outside CLUSTER_INTERNAL_NETWORKS"
        );
    }

    internal static bool InNetwork(IPAddress address, string value)
    {
        string[] parts = value.Split('/');
        if (
            parts.Length != 2
            || !IPAddress.TryParse(parts[0], out IPAddress network)
            || !int.TryParse(parts[1], out int prefix)
        )
            return false;
        byte[] candidate = address.GetAddressBytes(),
            bytes = network.GetAddressBytes();
        if (candidate.Length != bytes.Length || prefix < 0 || prefix > bytes.Length * 8)
            return false;
        int whole = prefix / 8,
            bits = prefix % 8;
        if (!candidate.AsSpan(0, whole).SequenceEqual(bytes.AsSpan(0, whole)))
            return false;
        return bits == 0
            || (candidate[whole] & (0xff << (8 - bits))) == (bytes[whole] & (0xff << (8 - bits)));
    }

    private static byte[] Gzip(byte[] body)
    {
        using var buffer = new MemoryStream();
        using (
            var gzip = new System.IO.Compression.GZipStream(
                buffer,
                System.IO.Compression.CompressionLevel.Fastest,
                leaveOpen: true
            )
        )
            gzip.Write(body, 0, body.Length);
        return buffer.ToArray();
    }

    [ThreadStatic]
    private static long t_receivedAtMs;

    [ThreadStatic]
    private static long t_loopIdleMs;

    private long m_lastHandled;

    private void ListenLoop()
    {
        while (m_running)
        {
            try
            {
                HttpListenerContext context = m_listener.GetContext();
                long started = Stopwatch.GetTimestamp();
                // SE-2237: when this request was taken and how long the loop had waited for it, for the capture's log.
                t_receivedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                t_loopIdleMs =
                    m_lastHandled == 0
                        ? -1
                        : (started - m_lastHandled) * 1000 / Stopwatch.Frequency;
                // SE-2192 test knob: a request from beyond the simulated region link is served a round trip later.
                if (TestLinkDelay.DeferRequest(context, () => Serve(context, started)))
                    continue;
                // SE-2848: the body's unit is still being built here.
                if (GhostGrids.DeferUntilStarted(context, () => Serve(context, started)))
                    continue;
                if (Serve(context, started))
                    m_lastHandled = Stopwatch.GetTimestamp();
            }
            catch (HttpListenerException)
            {
                return;
            }
            catch (Exception e)
            {
                Log("ERROR: Cluster control failed: " + e);
            }
        }
    }

    // Only an inline response counts toward the listener's busy time.
    private bool Serve(HttpListenerContext context, long started)
    {
        void Respond()
        {
            Handle(context);
            CountServed(context, started);
        }

        if (GhostGrids.DispatchShadow(context, Respond))
            return false;
        if (
            ClusterProtocol.ControlBody.DispatchAdoption(
                context,
                Respond,
                e => Log("ERROR: Cluster adoption failed: " + e)
            )
        )
            return false;
        Respond();
        return true;
    }

    private static Func<HttpListenerContext, string, bool>[] m_routeExtensions = Array.Empty<
        Func<HttpListenerContext, string, bool>
    >();

    /// <summary>Register a route extension: called with the request and its trimmed path after
    /// authorization; returns true when it wrote the response. Used by the test utility plugin to
    /// serve test-only routes without shipping them in the product.</summary>
    internal static void AddRouteExtension(Func<HttpListenerContext, string, bool> extension)
    {
        lock (typeof(ClusterControlServer))
        {
            m_routeExtensions = m_routeExtensions
                .Append(extension ?? throw new ArgumentNullException(nameof(extension)))
                .ToArray();
        }
    }

    private static void Handle(HttpListenerContext context)
    {
        // T-0411: a request the listener already answered with 411 runs nothing - its caller was told it failed (the gateway's
        // control listener applied a cost-model override behind such a 411, 2026-10-09 19:40:46).
        if (
            ClusterProtocol.HttpListenerLengthRequired.AlreadyAnswered(
                context.Request.HttpMethod,
                context.Request.Headers["Content-Length"],
                context.Request.Headers["Transfer-Encoding"]
            )
        )
        {
            Log(
                "Cluster control request refused: "
                    + ClusterProtocol.HttpListenerLengthRequired.Describe(
                        context.Request.HttpMethod,
                        context.Request.Url?.AbsolutePath
                    )
            );
            return;
        }
        try
        {
            string path = context.Request.Url.AbsolutePath.TrimEnd('/');
            if (!RequestAuthorized(context, path))
                return;
            TestLinkDelay.AwaitBody();
            // Extension routes (the test utility plugin, Test/ClusterTestPlugin): tried after the
            // authorization above and before the product routes, under the same error handling.
            foreach (Func<HttpListenerContext, string, bool> extension in m_routeExtensions)
            {
                if (extension(context, path))
                    return;
            }
            // Orchestration §4.2: the node's lifecycle, readable without the game thread - the probe
            // P3-REC-01 sends while registration is failing, and the last thing a Failed node reports.
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/node-state", StringComparison.OrdinalIgnoreCase)
            )
            {
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(
                        JsonSerializer.Serialize(
                            new
                            {
                                state = ClusterRuntime.NodeState,
                                detail = ClusterRuntime.NodeStateDetail,
                                pid = Environment.ProcessId,
                                attached = m_persistence != null,
                                // SE-2340: whether the session still advances (P1-SELF-FENCE reads it off-thread).
                                frame = MySession.Static?.GameplayFrameCounter ?? -1,
                                simulationHeld = ClusterRuntime.MaintenanceId != null
                                    || m_persistence?.SimulationHeldNow == true,
                                maintenanceId = ClusterRuntime.MaintenanceId,
                            }
                        )
                    )
                );
                return;
            }
            // HandoverImprovements.md §2/§3: the runtime config plane and the instrumentation reads never
            // touch the game thread, so they answer while it is loading, stalled or mid-handover.
            if (
                path.EndsWith("/config", StringComparison.OrdinalIgnoreCase)
                && context.Request.HttpMethod is "GET" or "PUT"
            )
            {
                if (context.Request.HttpMethod == "PUT")
                {
                    using StreamReader reader = new StreamReader(
                        new MemoryStream(ClusterProtocol.HttpListenerBodyRead.ReadAll(context))
                    );
                    string body = reader.ReadToEnd();
                    try
                    {
                        ClusterConfig.Apply(ClusterConfig.Parse(body));
                    }
                    catch (ArgumentException bad)
                    {
                        // A typo or a knob this build does not know is the caller's mistake, not a node
                        // fault: answer 400 with just the message so the gateway's fan-out detail stays
                        // readable (a 500 dumped a whole stack trace into every node's entry).
                        Write(context, 400, "text/plain", Encoding.UTF8.GetBytes(bad.Message));
                        return;
                    }
                }
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(ClusterConfig.Json())
                );
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/hitches", StringComparison.OrdinalIgnoreCase)
            )
            {
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(
                        JsonSerializer.Serialize(
                            new
                            {
                                thresholdMs = HitchRecorder.ThresholdMs,
                                logThresholdMs = HitchRecorder.LogThresholdMs,
                                total = HitchRecorder.Sequence,
                                hitches = HitchRecorder.Snapshot(),
                            }
                        )
                    )
                );
                return;
            }
            if (m_load == null)
            {
                Write(
                    context,
                    503,
                    "application/json",
                    Encoding.UTF8.GetBytes(
                        JsonSerializer.Serialize(
                            new
                            {
                                error = "node is not serving",
                                state = ClusterRuntime.NodeState,
                                detail = ClusterRuntime.NodeStateDetail,
                            }
                        )
                    )
                );
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/authority-state", StringComparison.OrdinalIgnoreCase)
            )
            {
                long proposed = long.TryParse(
                    context.Request.QueryString["generation"],
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out long generation
                )
                    ? generation
                    : ClusterRuntime.AuthorityGeneration;
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(
                        JsonSerializer.Serialize(
                            new
                            {
                                role = ClusterRuntime.IsWorldAuthority ? "WA" : "Regular",
                                generation = ClusterRuntime.AuthorityGeneration,
                                accepts = ClusterRuntime.AcceptAuthorityMessage(proposed),
                                clockMilliseconds = ClusterRuntime.AuthorityClockMilliseconds,
                            }
                        )
                    )
                );
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/global-state", StringComparison.OrdinalIgnoreCase)
            )
            {
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(JsonSerializer.Serialize(GlobalStateChannel.Status()))
                );
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/respawn-points", StringComparison.OrdinalIgnoreCase)
            )
            {
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(
                        JsonSerializer.Serialize(RespawnRegistryService.Status())
                    )
                );
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/respawn-cooldown", StringComparison.OrdinalIgnoreCase)
            )
            {
                ulong userId = ulong.Parse(
                    context.Request.QueryString["userId"]
                        ?? throw new ArgumentException("Missing userId query parameter"),
                    CultureInfo.InvariantCulture
                );
                int serialId = int.Parse(
                    context.Request.QueryString["serialId"] ?? "0",
                    CultureInfo.InvariantCulture
                );
                string ship = ClusterProtocol.ControlBody.Read(context, "ship");
                string result = Invoke(() =>
                    JsonSerializer.Serialize(RespawnCooldownService.Status(userId, serialId, ship))
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/self-test", StringComparison.OrdinalIgnoreCase)
            )
            {
                // Pure functions of their input - no game state, so deliberately not marshalled onto
                // the game thread: a Tier 1 check must not be able to stall the simulation.
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(
                        JsonSerializer.Serialize(
                            ClusterSelfTest.Run(context.Request.QueryString["section"])
                        )
                    )
                );
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/online-players", StringComparison.OrdinalIgnoreCase)
            )
            {
                string result = Invoke(() =>
                    JsonSerializer.Serialize(OnlinePlayersService.Status())
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            // T-0178: what this node has actually installed on each of its own clients. The F3 list
            // itself is client-side GUI and cannot be asserted on from here, so the testable claim is
            // the state behind it - which remote players each attached client has been given a member
            // and a MyPlayer for. Read it together with /online-players: that says what the cluster
            // knows, this says what got delivered.
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/player-mirror", StringComparison.OrdinalIgnoreCase)
            )
            {
                string result = Invoke(() =>
                    JsonSerializer.Serialize(RemotePlayerMirrorService.Status())
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/time-of-day", StringComparison.OrdinalIgnoreCase)
            )
            {
                string result = Invoke(() => JsonSerializer.Serialize(TimeOfDayService.Status()));
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            // The scenario-facing setter (P3-SUN-01): routes through the same node->WA path as the
            // vanilla admin slider, minus the client-side event. Off the game thread on purpose - a
            // node's forward is a blocking WA round trip.
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/time-of-day", StringComparison.OrdinalIgnoreCase)
            )
            {
                if (
                    !float.TryParse(
                        context.Request.QueryString["minutes"],
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out float minutes
                    ) || !float.IsFinite(minutes)
                )
                    throw new ArgumentException("Missing or invalid query parameter 'minutes'");
                if (!TimeOfDayService.Set(minutes))
                    throw new InvalidOperationException(
                        "Time of day is cluster state only on a clustered server"
                    );
                string result = Invoke(() => JsonSerializer.Serialize(TimeOfDayService.Status()));
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            // The replication layer's per-event validation drops are recorded only in an in-memory
            // ring (MyMultiplayerServerBase.ValidationFailed) - this is the one window into them.
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/validation-failures", StringComparison.OrdinalIgnoreCase)
            )
            {
                string result = Invoke(() =>
                    JsonSerializer.Serialize(
                        Sandbox
                            .Engine.Multiplayer.MyMultiplayerServerBase.GetFailedValidations()
                            .Select(record => new
                            {
                                record.Id,
                                record.PlayerId,
                                record.TimeAgo,
                                record.Explanation,
                            })
                    )
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/npc-census", StringComparison.OrdinalIgnoreCase)
            )
            {
                // SE-2941: this node's census snapshot, for ?grid= the unvisited seconds it reports for the grid, and for
                // ?unit= the rows and encounters the census backfill reads from the unit's save.
                long.TryParse(context.Request.QueryString["grid"], out long grid);
                long.TryParse(context.Request.QueryString["unit"], out long unit);
                var saved = unit != 0 ? GhostGrids.FetchUnitSave(unit) : default;
                string result = Invoke(() =>
                    JsonSerializer.Serialize(
                        new
                        {
                            census = NpcCensusService.Describe(),
                            backfill = OfflineUnitNpc.Describe(),
                            grid,
                            snapshot = NpcCensusService.SnapshotUnvisited(grid),
                            reported = UnvisitedNpcSweeper.UnvisitedSeconds(grid),
                            unit,
                            stamp = saved.Stamp,
                            saved = saved.Builders == null
                                ? null
                                : OfflineUnitNpc.SavedRows(saved.Builders),
                            savedEncounters = saved.Builders == null
                                ? null
                                : OfflineUnitNpc.SavedEncounters(saved.Builders),
                        }
                    )
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/antenna-graph", StringComparison.OrdinalIgnoreCase)
            )
            {
                string result = Invoke(() =>
                    JsonSerializer.Serialize(AntennaGraphService.Describe())
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/ship-antennas", StringComparison.OrdinalIgnoreCase)
            )
            {
                // What ShipAntennaService is doing, which /antenna-graph cannot answer: the graph
                // shows the antennas that are ON, so "no ship antennas" reads the same whether the
                // rule is off, inert, or working on a fleet that happens to be parked.
                string result = Invoke(() => JsonSerializer.Serialize(ShipAntennaService.Status()));
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/characters", StringComparison.OrdinalIgnoreCase)
            )
            {
                string result = Invoke(() =>
                    JsonSerializer.Serialize(PlayerStateService.Characters())
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/close-character", StringComparison.OrdinalIgnoreCase)
            )
            {
                long orphanEntityId = long.Parse(
                    context.Request.QueryString["entityId"]
                        ?? throw new ArgumentException("Missing entityId query parameter"),
                    CultureInfo.InvariantCulture
                );
                bool forceClose = string.Equals(
                    context.Request.QueryString["force"],
                    "true",
                    StringComparison.OrdinalIgnoreCase
                );
                string result = Invoke(() =>
                    JsonSerializer.Serialize(
                        PlayerStateService.CloseUnclaimedCharacter(orphanEntityId, forceClose)
                    )
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "POST"
                && path.Equals("/cluster/lobby-anchor", StringComparison.OrdinalIgnoreCase)
            )
            {
                HandleLobbyAnchor(context);
                return;
            }
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/grid-move", StringComparison.OrdinalIgnoreCase)
            )
            {
                // T-0037: relocate an unpiloted wreck off a berth. Refusals come back as moved=false with a reason.
                long moveEntityId = long.Parse(
                    context.Request.QueryString["entityId"]
                        ?? throw new ArgumentException("Missing entityId query parameter"),
                    CultureInfo.InvariantCulture
                );
                double moveX = double.Parse(
                    context.Request.QueryString["x"]
                        ?? throw new ArgumentException("Missing x query parameter"),
                    CultureInfo.InvariantCulture
                );
                double moveY = double.Parse(
                    context.Request.QueryString["y"]
                        ?? throw new ArgumentException("Missing y query parameter"),
                    CultureInfo.InvariantCulture
                );
                double moveZ = double.Parse(
                    context.Request.QueryString["z"]
                        ?? throw new ArgumentException("Missing z query parameter"),
                    CultureInfo.InvariantCulture
                );
                string result = Invoke(() =>
                    JsonSerializer.Serialize(
                        GridMoveService.Move(moveEntityId, moveX, moveY, moveZ)
                    )
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/zone-evacuate", StringComparison.OrdinalIgnoreCase)
            )
            {
                // SE-1417: move the ships and characters out of a station's admin safe zone, docked ships
                // released first. gridId or name picks the station; dryRun=1 only lists what would happen.
                ClusterProtocol.ControlBody.ZoneOptions options;
                try
                {
                    options = ClusterProtocol.ControlBody.ReadZoneOptions(context);
                }
                catch (Exception error)
                    when (error is ArgumentException or FormatException or OverflowException)
                {
                    WriteText(context, 400, error.Message);
                    return;
                }
                var (stationId, stationName, margin, dryRun, exclude) = options;
                var plan = Invoke(() => ZoneEvacuateService.Find(stationId, stationName, exclude));
                object outcome = plan.Error;
                if (outcome == null)
                {
                    List<object> released = Invoke(() => ZoneEvacuateService.Release(plan, dryRun));
                    // Undocking and unlocking settle over the next frames; the move skips what is still attached
                    if (released.Count > 0 && !dryRun)
                        Thread.Sleep(1000);
                    object moved = Invoke(() => ZoneEvacuateService.Move(plan, margin, dryRun));
                    VRageMath.Vector3D center = plan.Zone.PositionComp.GetPosition();
                    outcome = new
                    {
                        evacuated = !dryRun,
                        dryRun,
                        station = plan.Station.EntityId,
                        stationName = plan.Station.DisplayName,
                        zone = plan.Zone.EntityId,
                        zoneCenter = new[] { center.X, center.Y, center.Z },
                        zoneRadius = plan.Zone.Radius,
                        released,
                        moved,
                    };
                }
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(JsonSerializer.Serialize(outcome))
                );
                return;
            }
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/grid-stop", StringComparison.OrdinalIgnoreCase)
            )
            {
                // T-0064: park a runaway unpiloted grid where it is (overrides off, dampeners on, speed cleared).
                long stopEntityId = long.Parse(
                    context.Request.QueryString["entityId"]
                        ?? throw new ArgumentException("Missing entityId query parameter"),
                    CultureInfo.InvariantCulture
                );
                // aiOnly=1: only switch off an active AI flight block (and dampeners on), even with a seat taken.
                bool aiOnly = context.Request.QueryString["aiOnly"] is "1" or "true";
                // force=1: the full stop even with a body seated (a pilot whose inputs no longer reach the ship).
                bool force = context.Request.QueryString["force"] is "1" or "true";
                string result = Invoke(() =>
                    JsonSerializer.Serialize(GridStopService.Stop(stopEntityId, aiOnly, force))
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/bot-ships", StringComparison.OrdinalIgnoreCase)
            )
            {
                // SE-1316: this node's bot ships with their last use, and which of them the newest backup holds abandoned.
                string result = Invoke(() => JsonSerializer.Serialize(BotShipCleaner.Report()));
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/grid-delete", StringComparison.OrdinalIgnoreCase)
            )
            {
                // #1334: remove an unpiloted leftover grid on its owning node. name must equal its display name.
                long deleteEntityId = long.Parse(
                    context.Request.QueryString["entityId"]
                        ?? throw new ArgumentException("Missing entityId query parameter"),
                    CultureInfo.InvariantCulture
                );
                string deleteName =
                    ClusterProtocol.ControlBody.Read(context, "name")
                    ?? throw new ArgumentException("Missing grid name");
                string result = Invoke(() =>
                    JsonSerializer.Serialize(GridDeleteService.Delete(deleteEntityId, deleteName))
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/autopilot-route", StringComparison.OrdinalIgnoreCase)
            )
            {
                // T-0232: replace an active AI leg's route from the owning node (the pilot stands 2.5 km off,
                // out of the block's access range). Body {"positions": [[x,y,z],...], "names": [...]}.
                long routeEntityId = long.Parse(
                    context.Request.QueryString["entityId"]
                        ?? throw new ArgumentException("Missing entityId query parameter"),
                    CultureInfo.InvariantCulture
                );
                using StreamReader routeReader = new StreamReader(
                    new MemoryStream(ClusterProtocol.HttpListenerBodyRead.ReadAll(context))
                );
                using JsonDocument routeBody = JsonDocument.Parse(routeReader.ReadToEnd());
                Vector3D[] routePositions = routeBody
                    .RootElement.GetProperty("positions")
                    .EnumerateArray()
                    .Select(position => new Vector3D(
                        position[0].GetDouble(),
                        position[1].GetDouble(),
                        position[2].GetDouble()
                    ))
                    .ToArray();
                string[] routeNames = routeBody
                    .RootElement.GetProperty("names")
                    .EnumerateArray()
                    .Select(name => name.GetString() ?? "")
                    .ToArray();
                string result = Invoke(() =>
                    JsonSerializer.Serialize(
                        AutopilotRouteService.Replace(routeEntityId, routePositions, routeNames)
                    )
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/autopilot-threshold", StringComparison.OrdinalIgnoreCase)
            )
            {
                // T-0054: waypoint advance distance for a grid's AI Flight autopilot on this node.
                long thresholdGridId = long.Parse(
                    context.Request.QueryString["entityId"]
                        ?? throw new ArgumentException("Missing entityId query parameter"),
                    CultureInfo.InvariantCulture
                );
                float thresholdMeters = float.Parse(
                    context.Request.QueryString["meters"]
                        ?? throw new ArgumentException("Missing meters query parameter"),
                    CultureInfo.InvariantCulture
                );
                string result = Invoke(() =>
                    JsonSerializer.Serialize(
                        AutopilotStateService.SetThreshold(thresholdGridId, thresholdMeters)
                    )
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/autopilot-state", StringComparison.OrdinalIgnoreCase)
            )
            {
                // T-0054: the AI Flight autopilot's server-side decisions for a grid on this node.
                long autopilotGridId = long.Parse(
                    context.Request.QueryString["entityId"]
                        ?? throw new ArgumentException("Missing entityId query parameter"),
                    CultureInfo.InvariantCulture
                );
                string result = Invoke(() =>
                    JsonSerializer.Serialize(AutopilotStateService.Status(autopilotGridId))
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            // The character follow (SE-2940) switches the client's session to the node that holds its body and has
            // this node adopt the client's view, the state the source took when it let the client go: adopt-ready with
            // adopt=true. /adopt is the same adoption without the wait for the client to be ready here.
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/adopt", StringComparison.OrdinalIgnoreCase)
            )
            {
                ulong client = ulong.Parse(
                    context.Request.QueryString["client"]
                        ?? throw new ArgumentException("Missing client query parameter")
                );
                string state = ClusterProtocol.ControlBody.Read(context, "state") ?? string.Empty;
                ClientHandoverState snapshot = ClientHandoverCodec.Read(state);
                int count = Invoke(() => AdoptClient(client, snapshot));
                WriteText(context, 200, "adopted " + count + " replicables\n");
                return;
            }

            // SE-3074: the source of a change in this region gives this node the view before the Gateway asks for the adoption.
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/view-hold", StringComparison.OrdinalIgnoreCase)
            )
            {
                ulong client = ulong.Parse(
                    context.Request.QueryString["client"]
                        ?? throw new ArgumentException("Missing client query parameter")
                );
                string change =
                    context.Request.QueryString["change"]
                    ?? throw new ArgumentException("Missing change query parameter");
                ClientHandoverState view = ReadView(context);
                string fails = ClusterSeams.FailViewHold;
                if (fails == null)
                    ViewTransfers.Hold(client, change, view);
                WriteText(context, fails == "refuse" ? 503 : 200, "\n");
                return;
            }

            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/adopt-ready", StringComparison.OrdinalIgnoreCase)
            )
            {
                ulong client = ulong.Parse(
                    context.Request.QueryString["client"]
                        ?? throw new ArgumentException("Missing client query parameter")
                );
                string change = context.Request.QueryString["change"];
                if (ViewTransfers.IsAdopted(client, change))
                {
                    WriteText(context, 200, "adopted before\n");
                    return;
                }
                ClientHandoverState view;
                if (context.Request.QueryString["held"] == "true")
                    view = ViewTransfers.Take(client, change);
                else
                {
                    view = ReadView(context);
                    ViewTransfers.Drop(client);
                }
                if (view == null)
                {
                    WriteText(context, 410, "the view is no longer held\n");
                    return;
                }
                bool adopt =
                    bool.TryParse(context.Request.QueryString["adopt"], out bool adoptParsed)
                    && adoptParsed;
                int.TryParse(context.Request.QueryString["waitMs"], out int waitMs);
                if (!adopt && waitMs <= 0)
                {
                    Invoke(() =>
                    {
                        ReplicationServerPatch.PrepareAdoption(client, view);
                        return 0;
                    });
                    WriteText(context, 200, "ready\n");
                    return;
                }
                // SE-2237: held until the client is ready here (at most waitMs, then 503) and, with adopt, adopted in the
                // same call. Off the listener thread, which serves the node's other control requests meanwhile.
                string respawn = context.Request.QueryString["respawn"];
                string preview = context.Request.QueryString["preview"];
                // SE-3007: character-bind in the same call, a round trip less for the player.
                bool bind = context.Request.QueryString["bind"] == "true";
                ThreadPool.QueueUserWorkItem(_ =>
                    AdoptWhenReady(
                        context,
                        client,
                        change,
                        view,
                        bind,
                        adopt,
                        Math.Clamp(waitMs, 0, 20000),
                        respawn,
                        preview
                    )
                );
                return;
            }

            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/client-view", StringComparison.OrdinalIgnoreCase)
            )
            {
                // T-0225: what this node believes a client holds of one grid's replicable subtree. Read-only.
                ulong viewClient = ulong.Parse(
                    context.Request.QueryString["client"]
                        ?? throw new ArgumentException("Missing client query parameter"),
                    CultureInfo.InvariantCulture
                );
                long viewGridId = long.Parse(
                    context.Request.QueryString["entityId"]
                        ?? throw new ArgumentException("Missing entityId query parameter"),
                    CultureInfo.InvariantCulture
                );
                string result = Invoke(() =>
                    JsonSerializer.Serialize(ClientViewService.Status(viewClient, viewGridId))
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/player-state", StringComparison.OrdinalIgnoreCase)
            )
            {
                long stateIdentityId = long.Parse(
                    context.Request.QueryString["identityId"]
                        ?? throw new ArgumentException("Missing identityId query parameter"),
                    CultureInfo.InvariantCulture
                );
                string result = Invoke(() =>
                    JsonSerializer.Serialize(PlayerStateService.Status(stateIdentityId))
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/reassert-control", StringComparison.OrdinalIgnoreCase)
            )
            {
                ulong controlClient = ulong.Parse(
                    context.Request.QueryString["client"]
                        ?? throw new ArgumentException("Missing client query parameter"),
                    CultureInfo.InvariantCulture
                );
                string result = Invoke(() =>
                    JsonSerializer.Serialize(ControlReassertService.RepairClient(controlClient))
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/respawn-execute", StringComparison.OrdinalIgnoreCase)
            )
            {
                ClusterRespawnExecution request =
                    JsonSerializer.Deserialize<ClusterRespawnExecution>(
                        ClusterProtocol.HttpListenerBodyRead.ReadAll(context),
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true }
                    ) ?? throw new ArgumentException("Request body is required");
                string result = Invoke(() =>
                    JsonSerializer.Serialize(RespawnRegistryService.ExecuteExactRespawn(request))
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/global-state/publish", StringComparison.OrdinalIgnoreCase)
            )
            {
                string subsystem =
                    context.Request.QueryString["subsystem"]
                    ?? throw new ArgumentException("Missing subsystem query parameter");
                string payload =
                    ClusterProtocol.ControlBody.Read(context, "payload") ?? string.Empty;
                long? generation = long.TryParse(
                    context.Request.QueryString["generation"],
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out long parsed
                )
                    ? parsed
                    : null;
                bool skip =
                    bool.TryParse(context.Request.QueryString["skipSequence"], out bool parsedSkip)
                    && parsedSkip;
                GlobalStateChannel.Publish(subsystem, payload, generation, skip);
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(JsonSerializer.Serialize(GlobalStateChannel.Status()))
                );
                return;
            }
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/chat-send", StringComparison.OrdinalIgnoreCase)
            )
            {
                // Production cluster-chat entry for the Gateway admin API (Docs/Gateway/AdminAPI.md).
                // Same accept path as a player message; never a side channel.
                ulong chatSender = ulong.Parse(
                    context.Request.QueryString["sender"]
                        ?? throw new ArgumentException("Missing sender query parameter"),
                    CultureInfo.InvariantCulture
                );
                string chatText =
                    ClusterProtocol.ControlBody.Read(context, "text")
                    ?? throw new ArgumentException("Missing message body");
                bool accepted = ChatAuthorityPatch.SendFromControl(chatSender, chatText);
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { accepted }))
                );
                return;
            }
            // SE-2196 (Plan/MultiRegion.md §12.2): one server chat line to one player on this node, the Gateway's
            // cross-region notice. Unlike chat-send it is private and not in the chat history.
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/player-chat", StringComparison.OrdinalIgnoreCase)
            )
            {
                ulong steamId = ulong.Parse(
                    context.Request.QueryString["steamId"]
                        ?? throw new ArgumentException("Missing steamId query parameter"),
                    CultureInfo.InvariantCulture
                );
                string text =
                    ClusterProtocol.ControlBody.Read(context, "text")
                    ?? throw new ArgumentException("Missing message body");
                // SE-2199: the line is a broadcast the client keeps by its identity, so it reaches only a client this
                // node already serves; the answer says which part was missing (identity, member) for the Gateway's log.
                (bool delivered, long identity, bool member, bool known, bool ready) = Invoke(() =>
                {
                    long identity = MySession.Static.Players.TryGetIdentityId(steamId);
                    bool member = MyMultiplayer.Static?.Members.Contains(steamId) == true;
                    bool known = ReplicationServerPatch.HasClient(steamId);
                    bool ready = ReplicationServerPatch.IsClientReady(steamId);
                    if (identity == 0)
                        return (false, identity, member, known, ready);
                    MyVisualScriptLogicProvider.SendChatMessage(text, "Server", identity, "Blue");
                    return (true, identity, member, known, ready);
                });
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(
                        JsonSerializer.Serialize(
                            new
                            {
                                delivered,
                                identity,
                                member,
                                known,
                                ready,
                            }
                        )
                    )
                );
                return;
            }
            // #1316: the World Authority's held ship storage takes and the admin settle of a stranded one, for the
            // Gateway's /admin/v1/ship-storage routes. A refused settle is a 409 with the reason.
            if (
                path.EndsWith("/ship-storage/takes", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/ship-storage/settle", StringComparison.OrdinalIgnoreCase)
            )
            {
                if (!ClusterRuntime.IsWorldAuthority)
                    throw new InvalidOperationException(
                        "Ship storage takes are held at the World Authority"
                    );
                if (
                    context.Request.HttpMethod == "GET"
                    && path.EndsWith("/takes", StringComparison.OrdinalIgnoreCase)
                )
                {
                    Write(
                        context,
                        200,
                        "application/json",
                        Encoding.UTF8.GetBytes(
                            JsonSerializer.Serialize(ShipStorageService.HeldTakes(DateTime.UtcNow))
                        )
                    );
                    return;
                }
                if (
                    context.Request.HttpMethod == "POST"
                    && path.EndsWith("/settle", StringComparison.OrdinalIgnoreCase)
                )
                {
                    Guid ship = Guid.Parse(
                        context.Request.QueryString["id"]
                            ?? throw new ArgumentException("Missing id query parameter")
                    );
                    Guid take = Guid.Parse(
                        context.Request.QueryString["take"]
                            ?? throw new ArgumentException("Missing take query parameter")
                    );
                    string action = context.Request.QueryString["action"];
                    if (action is not ("release" or "consume"))
                        throw new ArgumentException("action is release or consume");
                    // Off the game thread, like the World Authority's command handlers.
                    try
                    {
                        ShipStorageService.Settle(ship, take, action == "consume");
                    }
                    catch (InvalidOperationException refused)
                    {
                        WriteText(context, 409, refused.Message + "\n");
                        return;
                    }
                    Write(
                        context,
                        200,
                        "application/json",
                        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { settled = action }))
                    );
                    return;
                }
            }
            // T-0347: the cluster stop's fallback when the registry is unreachable (PartitionPersistence.RequestLocalStop).
            // Only sets flags; the game thread ends the process.
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/local-stop", StringComparison.OrdinalIgnoreCase)
            )
            {
                if (m_persistence == null)
                    throw new InvalidOperationException("The node has not joined the cluster yet");
                // It would exit at once, under the nodes it serves; the stop does not ask it.
                if (ClusterRuntime.IsWorldAuthority)
                    throw new InvalidOperationException("The World Authority has no local stop");
                double stopBudget = double.TryParse(
                    context.Request.QueryString["budget"],
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out double parsedBudget
                )
                    ? parsedBudget
                    : 60;
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(
                        JsonSerializer.Serialize(m_persistence.RequestLocalStop(stopBudget))
                    )
                );
                return;
            }
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/shutdown-notice", StringComparison.OrdinalIgnoreCase)
            )
            {
                // Graceful cluster shutdown, step 2 (ClusterRegistry DirectGateway.NotifyAndReturnPlayers):
                // a server-authored global chat line, sent at the World Authority like ClusterPresenceAnnouncer.
                string noticeText =
                    ClusterProtocol.ControlBody.Read(context, "text")
                    ?? throw new ArgumentException("Missing message body");
                if (!ClusterRuntime.IsWorldAuthority)
                    throw new InvalidOperationException(
                        "shutdown-notice is sent at the World Authority"
                    );
                bool accepted = ChatAuthorityPatch.SendAnnouncement(noticeText);
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { accepted }))
                );
                return;
            }
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/return-to-menu", StringComparison.OrdinalIgnoreCase)
            )
            {
                // Graceful cluster shutdown, step 3: every client attached here goes back to the main menu.
                // Answers the ids sent by this call, space-separated (empty: nobody new).
                ulong frontServerId = ulong.TryParse(
                    context.Request.QueryString["serverId"],
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out ulong parsedFront
                )
                    ? parsedFront
                    : 0;
                List<ulong> returned = Invoke(() =>
                    ShutdownReturnToMenu.ReturnAttachedClients(frontServerId)
                );
                Write(
                    context,
                    200,
                    "text/plain",
                    Encoding.UTF8.GetBytes(
                        string.Join(
                            " ",
                            returned.Select(id => id.ToString(CultureInfo.InvariantCulture))
                        )
                    )
                );
                return;
            }
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/network-id-prefetch", StringComparison.OrdinalIgnoreCase)
            )
            {
                // T-0268 test trigger (admin token, like every route here): the network-id block prefetch NextId runs at
                // 75% of a block, now. Off the game thread: the generator has its own lock, and NextId takes it too.
                NetworkIdRangeGenerator generator =
                    ClusterRuntime.NetworkIds
                    ?? throw new InvalidOperationException("Node is not registered yet");
                NetworkIdBlock? block = generator.PrefetchNow();
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(
                        JsonSerializer.Serialize(
                            block is NetworkIdBlock drawn
                                ? new
                                {
                                    allocated = true,
                                    start = drawn.Start,
                                    end = drawn.End,
                                }
                                : new
                                {
                                    allocated = false,
                                    start = 0u,
                                    end = 0u,
                                }
                        )
                    )
                );
                return;
            }
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/test/character-item", StringComparison.OrdinalIgnoreCase)
            )
            {
                // T-0265 test trigger: add (amount=1) or remove (amount=-1) one hand-tool item in a client's OWN character
                // inventory, server-side. That inventory syncs to its owner always (MyEntityInventoryStateGroup
                // GetGroupPriority), so the change reaches the client as one inventory delta; the client applies it only
                // if its expected message id matches. Remote's POST /character/equip <subtype> searches the CLIENT's
                // inventory, so it is the client-view observable (ITEM_NOT_FOUND = delta discarded).
                ulong client = ulong.Parse(
                    context.Request.QueryString["client"]
                        ?? throw new ArgumentException("Missing client"),
                    CultureInfo.InvariantCulture
                );
                string subtype =
                    ClusterProtocol.ControlBody.Read(context, "subtype")
                    ?? throw new ArgumentException("Missing subtype");
                int amount = int.Parse(
                    context.Request.QueryString["amount"] ?? "1",
                    CultureInfo.InvariantCulture
                );
                object result = Invoke(() => TestCharacterItem(client, subtype, amount));
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(JsonSerializer.Serialize(result))
                );
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/chat-history", StringComparison.OrdinalIgnoreCase)
            )
            {
                long chatCursor = long.TryParse(
                    context.Request.QueryString["cursor"],
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out long parsedChatCursor
                )
                    ? parsedChatCursor
                    : 0;
                int chatLimit = int.TryParse(
                    context.Request.QueryString["limit"],
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out int parsedChatLimit
                )
                    ? parsedChatLimit
                    : 100;
                (IReadOnlyList<ChatAuthorityPatch.HistoryEntry> entries, long nextCursor) =
                    ChatAuthorityPatch.ReadHistory(chatCursor, chatLimit);
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(
                        JsonSerializer.Serialize(
                            new
                            {
                                messages = entries
                                    .Select(entry => new
                                    {
                                        seq = entry.Seq,
                                        at = entry.At,
                                        author = entry.Author,
                                        channel = entry.Channel,
                                        text = entry.Text,
                                    })
                                    .ToArray(),
                                nextCursor,
                            }
                        )
                    )
                );
                return;
            }
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/spawn-execute", StringComparison.OrdinalIgnoreCase)
            )
            {
                using StreamReader spawnReader = new StreamReader(
                    new MemoryStream(ClusterProtocol.HttpListenerBodyRead.ReadAll(context))
                );
                ClusterSpawnRequest spawnRequest = SpawnDirectorCodec.ReadRequest(
                    spawnReader.ReadToEnd()
                );
                string result = Invoke(() =>
                    JsonSerializer.Serialize(SpawnDirectorService.Execute(spawnRequest))
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            // SE-2940: the Gateway's follow of a body that went with its unit's flip, and the character units status.
            if (CharacterUnits.TryHandle(context, path))
                return;
            // SE-3032 ghost characters: the feed, snapshot and subscribe routes are peer routes; the rest the operator's.
            if (GhostCharacters.TryHandle(context, path))
                return;
            // SE-2849 ghost grids: ghost-feed, ghost-snapshot and ghost-subscribe are peer routes (N12); ghost-watch and
            // ghosts are the operator's.
            if (
                path.EndsWith("/ghost-feed", StringComparison.OrdinalIgnoreCase)
                && context.Request.HttpMethod == "POST"
            )
            {
                int records = GhostGrids.OnFeed(
                    ClusterProtocol.HttpListenerBodyRead.ReadAll(context)
                );
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes("{\"records\":" + records + "}")
                );
                return;
            }
            if (
                path.EndsWith("/ghost-snapshot", StringComparison.OrdinalIgnoreCase)
                && context.Request.HttpMethod == "GET"
            )
            {
                byte[] ghostSnapshot = GhostGrids.Snapshot(
                    long.Parse(context.Request.QueryString["grid"], CultureInfo.InvariantCulture),
                    context.Request.QueryString["detail"] == "full"
                );
                Write(context, 200, "application/octet-stream", ghostSnapshot);
                return;
            }
            if (
                path.EndsWith("/ghost-subscribe", StringComparison.OrdinalIgnoreCase)
                && context.Request.HttpMethod == "POST"
            )
            {
                string subscribeBody = Encoding.UTF8.GetString(
                    ClusterProtocol.HttpListenerBodyRead.ReadAll(context)
                );
                object subscribed = GhostGrids.OnSubscribe(
                    context.Request.QueryString["node"],
                    subscribeBody,
                    context.Request.QueryString["anew"]
                );
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(JsonSerializer.Serialize(subscribed))
                );
                return;
            }
            // SE-2851: ghost-shadow and ghost-shadow-sent are peer routes (N12) too; ghost-shadow-check and units are the
            // operator's.
            if (
                path.EndsWith("/ghost-shadow", StringComparison.OrdinalIgnoreCase)
                && context.Request.HttpMethod == "POST"
            )
            {
                (int shadowStatus, object shadowAnswer) = GhostGrids.OnShadow(
                    context.Request.QueryString["source"],
                    ClusterProtocol.HttpListenerBodyRead.ReadAll(context),
                    context.Request.QueryString["voxels"],
                    context.Request.QueryString["sum"]
                );
                Write(
                    context,
                    shadowStatus,
                    "application/json",
                    Encoding.UTF8.GetBytes(JsonSerializer.Serialize(shadowAnswer))
                );
                return;
            }
            // A peer route too: may the end marker of a unit go, or does this node still miss rock cut near it?
            if (
                path.EndsWith("/voxel-applied", StringComparison.OrdinalIgnoreCase)
                && context.Request.HttpMethod == "POST"
            )
            {
                string wanted = Encoding.UTF8.GetString(
                    ClusterProtocol.HttpListenerBodyRead.ReadAll(context)
                );
                long unit = long.Parse(
                    context.Request.QueryString["unit"],
                    CultureInfo.InvariantCulture
                );
                WriteText(
                    context,
                    200,
                    Invoke(() => GhostGrids.HoldsCuts(unit, wanted)) ? "true" : "false"
                );
                return;
            }
            if (
                path.EndsWith("/ghost-shadow-sent", StringComparison.OrdinalIgnoreCase)
                && context.Request.HttpMethod == "GET"
            )
            {
                (byte[] sentBody, long sentStamp, int sentGrids) = GhostGrids.ShadowSent(
                    long.Parse(context.Request.QueryString["unit"], CultureInfo.InvariantCulture)
                );
                context.Response.AddHeader(
                    "X-Shadow-Stamp",
                    sentStamp.ToString(CultureInfo.InvariantCulture)
                );
                context.Response.AddHeader(
                    "X-Shadow-Grids",
                    sentGrids.ToString(CultureInfo.InvariantCulture)
                );
                Write(context, 200, "application/octet-stream", sentBody);
                return;
            }
            if (
                path.EndsWith("/ghost-shadow-check", StringComparison.OrdinalIgnoreCase)
                && context.Request.HttpMethod == "GET"
            )
            {
                object check = GhostGrids.ShadowCheck(
                    long.Parse(context.Request.QueryString["unit"], CultureInfo.InvariantCulture)
                );
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(JsonSerializer.Serialize(check))
                );
                return;
            }
            if (
                path.EndsWith("/units", StringComparison.OrdinalIgnoreCase)
                && context.Request.HttpMethod == "GET"
            )
            {
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(JsonSerializer.Serialize(UnitService.Status()))
                );
                return;
            }
            // SE-2853: hits on ghosts. ghost-hit is a peer route (N12); ghost-hits is the operator's.
            if (
                path.EndsWith("/ghost-hit", StringComparison.OrdinalIgnoreCase)
                && context.Request.HttpMethod == "POST"
            )
            {
                string hitBody = Encoding.UTF8.GetString(
                    ClusterProtocol.HttpListenerBodyRead.ReadAll(context)
                );
                AnswerLater(context, GhostGrids.OnHit(hitBody));
                return;
            }
            if (
                path.EndsWith("/ghost-hits", StringComparison.OrdinalIgnoreCase)
                && context.Request.HttpMethod == "GET"
            )
            {
                bool resetHits = string.Equals(
                    context.Request.QueryString["reset"],
                    "true",
                    StringComparison.OrdinalIgnoreCase
                );
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(
                        JsonSerializer.Serialize(GhostGrids.HitStatus(resetHits))
                    )
                );
                return;
            }
            // SE-2860: missiles crossing nodes and explosions. ghost-weapons is a peer route (N12); ghost-missiles is
            // the operator's.
            if (
                path.EndsWith("/ghost-weapons", StringComparison.OrdinalIgnoreCase)
                && context.Request.HttpMethod == "POST"
            )
            {
                string weapons = Encoding.UTF8.GetString(
                    ClusterProtocol.HttpListenerBodyRead.ReadAll(context)
                );
                AnswerLater(context, GhostGrids.OnWeapons(weapons));
                return;
            }
            if (
                path.EndsWith("/ghost-missiles", StringComparison.OrdinalIgnoreCase)
                && context.Request.HttpMethod == "GET"
            )
            {
                bool resetMissiles = string.Equals(
                    context.Request.QueryString["reset"],
                    "true",
                    StringComparison.OrdinalIgnoreCase
                );
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(
                        JsonSerializer.Serialize(GhostGrids.MissileStatus(resetMissiles))
                    )
                );
                return;
            }
            // SE-2852: the flip. ghost-announce is a peer route (N12); unit-flip and unit-flips are the operator's.
            if (
                path.EndsWith("/ghost-announce", StringComparison.OrdinalIgnoreCase)
                && context.Request.HttpMethod == "POST"
            )
            {
                (int announceStatus, object announceAnswer) = GhostGrids.OnAnnounce(
                    long.Parse(context.Request.QueryString["unit"], CultureInfo.InvariantCulture),
                    long.Parse(context.Request.QueryString["grant"], CultureInfo.InvariantCulture),
                    int.Parse(context.Request.QueryString["attempt"], CultureInfo.InvariantCulture),
                    long.Parse(context.Request.QueryString["t"], CultureInfo.InvariantCulture),
                    context.Request.QueryString["voxels"]
                );
                Write(
                    context,
                    announceStatus,
                    "application/json",
                    Encoding.UTF8.GetBytes(JsonSerializer.Serialize(announceAnswer))
                );
                return;
            }
            if (
                path.EndsWith("/unit-flip", StringComparison.OrdinalIgnoreCase)
                && context.Request.HttpMethod == "POST"
            )
            {
                long flipUnit = long.Parse(
                    context.Request.QueryString["unit"],
                    CultureInfo.InvariantCulture
                );
                object flip = Invoke(() => GhostGrids.RequestFlip(flipUnit));
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(JsonSerializer.Serialize(flip))
                );
                return;
            }
            if (
                path.EndsWith("/unit-flips", StringComparison.OrdinalIgnoreCase)
                && context.Request.HttpMethod == "GET"
            )
            {
                bool flipReset = context.Request.QueryString["reset"] == "true";
                object flips = Invoke(() => GhostGrids.FlipStatus(flipReset));
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(JsonSerializer.Serialize(flips))
                );
                return;
            }
            if (path.EndsWith("/ghost-watch", StringComparison.OrdinalIgnoreCase))
            {
                object watched = context.Request.HttpMethod switch
                {
                    "POST" => GhostGrids.Watch(
                        context.Request.QueryString["source"],
                        long.Parse(
                            context.Request.QueryString["grid"],
                            CultureInfo.InvariantCulture
                        ),
                        context.Request.QueryString["detail"],
                        // Tests: the source's entity ids, as a unit's discovered ghost has them.
                        context.Request.QueryString["keepIds"] == "true"
                    ),
                    "DELETE" => GhostGrids.Unwatch(
                        context.Request.QueryString["grid"] is string unwatched
                            ? long.Parse(unwatched, CultureInfo.InvariantCulture)
                            : null
                    ),
                    _ => throw new ArgumentException("POST or DELETE"),
                };
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(JsonSerializer.Serialize(watched))
                );
                return;
            }
            if (
                path.EndsWith("/keep-view", StringComparison.OrdinalIgnoreCase)
                && context.Request.HttpMethod == "GET"
            )
            {
                string kept = Invoke(() => JsonSerializer.Serialize(KeptView.Status()));
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(kept));
                return;
            }
            if (
                path.EndsWith("/ghosts", StringComparison.OrdinalIgnoreCase)
                && context.Request.HttpMethod == "GET"
            )
            {
                object ghostStatus = GhostGrids.Status(
                    context.Request.QueryString["reset"] == "true",
                    context.Request.QueryString["samples"] == "true"
                );
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(JsonSerializer.Serialize(ghostStatus))
                );
                return;
            }
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/igc-deliver", StringComparison.OrdinalIgnoreCase)
            )
            {
                using StreamReader igcReader = new StreamReader(
                    new MemoryStream(ClusterProtocol.HttpListenerBodyRead.ReadAll(context))
                );
                ClusterIgcDelivery[] igcDeliveries = IgcDeliveryCodec.ReadRequest(
                    igcReader.ReadToEnd()
                );
                string result = Invoke(() =>
                    JsonSerializer.Serialize(
                        igcDeliveries.Select(IgcDeliveryService.Deliver).ToArray()
                    )
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/igc-status", StringComparison.OrdinalIgnoreCase)
            )
            {
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(JsonSerializer.Serialize(IgcDeliveryService.Status()))
                );
                return;
            }
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/mod-deliver", StringComparison.OrdinalIgnoreCase)
            )
            {
                using StreamReader modReader = new StreamReader(
                    new MemoryStream(ClusterProtocol.HttpListenerBodyRead.ReadAll(context))
                );
                ClusterModDelivery modDelivery = ClusterModChannelCodec.Read(modReader.ReadToEnd());
                string result = Invoke(() =>
                    JsonSerializer.Serialize(ClusterModChannelService.Deliver(modDelivery))
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            // #1280: one node's view of an entity for the mod channel's owner routing (owner-of, to-owner).
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/mod-locate", StringComparison.OrdinalIgnoreCase)
            )
            {
                long modEntity = long.Parse(
                    context.Request.QueryString["entity"]
                        ?? throw new ArgumentException("Missing entity query parameter"),
                    System.Globalization.CultureInfo.InvariantCulture
                );
                string located = Invoke(() =>
                    JsonSerializer.Serialize(
                        new
                        {
                            entity = modEntity,
                            residence = ClusterModChannelService.ResidenceOf(modEntity),
                        }
                    )
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(located));
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/mod-status", StringComparison.OrdinalIgnoreCase)
            )
            {
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(
                        JsonSerializer.Serialize(ClusterModChannelService.Status())
                    )
                );
                return;
            }
            // T-0242 (#260): per-mod class, placement and load record of this process, and its mod file-write counters.
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/mod-compat", StringComparison.OrdinalIgnoreCase)
            )
            {
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(JsonSerializer.Serialize(ModCompatService.Status()))
                );
                return;
            }
            // Operational A/B tooling (NodeAPI.md), not a test route: ~/ws/se/se1/cluster-regression/bin/antenna-ab
            // drives the regression cluster with it. Stays in the product on purpose - CleanupPlan.md's
            // deviation note, alongside /self-test.
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/igc-test-antenna", StringComparison.OrdinalIgnoreCase)
            )
            {
                long antennaGrid = QueryLong(context, "grid");
                bool antennaEnabled =
                    (
                        context.Request.QueryString["enabled"]
                        ?? throw new ArgumentException("Missing enabled query parameter")
                    ) == "true";
                string result;
                try
                {
                    result = Invoke(() =>
                        JsonSerializer.Serialize(
                            AntennaGraphService.SetAntennaEnabled(antennaGrid, antennaEnabled)
                        )
                    );
                }
                catch (InvalidOperationException e)
                    when (e.InnerException is KeyNotFoundException
                        || e.InnerException is InvalidOperationException inner
                            && inner.Message.EndsWith("has no antenna", StringComparison.Ordinal)
                    )
                {
                    // The two expected outcomes of a config sweep - the grid moved to another node since the
                    // sweep's snapshot, or it has no antenna - are answered, not logged: harness-up's
                    // `antenna-ab config` made ~930 of these stack traces per start (08:09:11 2026-09-26:
                    // 238 'No grid', 226 'no antenna' on one node) and they inflated fleet-sag's node_exc.
                    // antenna-ab retries a 404 and counts a body with "has no antenna" as nothing to set.
                    WriteText(
                        context,
                        e.InnerException is KeyNotFoundException ? 404 : 409,
                        e.InnerException.Message + "\n"
                    );
                    return;
                }
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/encounter-dispatch", StringComparison.OrdinalIgnoreCase)
            )
            {
                string encounterGroup = ClusterProtocol.ControlBody.Read(context, "spawnGroup");
                ulong.TryParse(
                    context.Request.QueryString["client"],
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out ulong encounterClient
                );
                // Dispatch blocks on the owning node's execution, so it must not hold the WA game thread.
                string encounterKind =
                    context.Request.QueryString["kind"] ?? ClusterEncounterKinds.Global;
                Guid encounterOperation = Guid.TryParse(
                    context.Request.QueryString["operationId"],
                    out Guid parsedEncounterOperation
                )
                    ? parsedEncounterOperation
                    : Guid.Empty;
                string result = JsonSerializer.Serialize(
                    EncounterDirectorService.DispatchNow(
                        encounterGroup,
                        encounterClient,
                        encounterKind,
                        encounterOperation
                    )
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/encounter-execute", StringComparison.OrdinalIgnoreCase)
            )
            {
                using StreamReader encounterReader = new StreamReader(
                    new MemoryStream(ClusterProtocol.HttpListenerBodyRead.ReadAll(context))
                );
                ClusterEncounterRequest encounterRequest = EncounterDirectorCodec.ReadRequest(
                    encounterReader.ReadToEnd()
                );
                string result = Invoke(() =>
                    JsonSerializer.Serialize(EncounterDirectorService.Execute(encounterRequest))
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/position-registry", StringComparison.OrdinalIgnoreCase)
            )
            {
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(
                        JsonSerializer.Serialize(PositionRegistryService.Players)
                    )
                );
                return;
            }
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/transfer-offer-execute", StringComparison.OrdinalIgnoreCase)
            )
            {
                using StreamReader offerReader = new StreamReader(
                    new MemoryStream(ClusterProtocol.HttpListenerBodyRead.ReadAll(context))
                );
                string offerPayload = offerReader.ReadToEnd();
                string result = Invoke(() =>
                    JsonSerializer.Serialize(GridTransferService.ExecuteOffer(offerPayload))
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/transfer-accept-execute", StringComparison.OrdinalIgnoreCase)
            )
            {
                using StreamReader acceptReader = new StreamReader(
                    new MemoryStream(ClusterProtocol.HttpListenerBodyRead.ReadAll(context))
                );
                string acceptPayload = acceptReader.ReadToEnd();
                string result = Invoke(() =>
                    JsonSerializer.Serialize(GridTransferService.ExecuteAccept(acceptPayload))
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/encounter-status", StringComparison.OrdinalIgnoreCase)
            )
            {
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(
                        JsonSerializer.Serialize(EncounterDirectorService.Status())
                    )
                );
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/encounter-count", StringComparison.OrdinalIgnoreCase)
            )
            {
                string result = Invoke(() =>
                    JsonSerializer.Serialize(EncounterDirectorService.Encounters())
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/weather", StringComparison.OrdinalIgnoreCase)
            )
            {
                string result = Invoke(() =>
                    JsonSerializer.Serialize(WeatherAuthorityService.Status())
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/encounter-grids", StringComparison.OrdinalIgnoreCase)
            )
            {
                string result = Invoke(() =>
                    JsonSerializer.Serialize(EncounterDirectorService.EncounterGrids())
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/drop-container-dispatch", StringComparison.OrdinalIgnoreCase)
            )
            {
                if (
                    !long.TryParse(
                        context.Request.QueryString["identity"],
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out long dropIdentity
                    )
                    || dropIdentity == 0
                )
                    throw new ArgumentException("Invalid identity query parameter");
                bool dropCompetitive = context.Request.QueryString["competitive"] == "true";
                // Dispatch blocks on the owning node's execution, so it must not hold the WA game thread.
                string result = JsonSerializer.Serialize(
                    DropContainerDirectorService.DispatchNow(dropIdentity, dropCompetitive)
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/drop-container-execute", StringComparison.OrdinalIgnoreCase)
            )
            {
                using StreamReader dropReader = new StreamReader(
                    new MemoryStream(ClusterProtocol.HttpListenerBodyRead.ReadAll(context))
                );
                ClusterDropContainerRequest dropRequest = DropContainerDirectorCodec.ReadRequest(
                    dropReader.ReadToEnd()
                );
                string result = Invoke(() =>
                    JsonSerializer.Serialize(DropContainerDirectorService.Execute(dropRequest))
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/drop-container-status", StringComparison.OrdinalIgnoreCase)
            )
            {
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(
                        JsonSerializer.Serialize(DropContainerDirectorService.Status())
                    )
                );
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/drop-container-grids", StringComparison.OrdinalIgnoreCase)
            )
            {
                string result = Invoke(() =>
                    JsonSerializer.Serialize(DropContainerDirectorService.Grids())
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/drop-container-removals", StringComparison.OrdinalIgnoreCase)
            )
            {
                string result = Invoke(() =>
                    JsonSerializer.Serialize(DropContainerRemovalService.Removals())
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/drop-container-gps", StringComparison.OrdinalIgnoreCase)
            )
            {
                string result = Invoke(() => JsonSerializer.Serialize(ContainerGpsSweep.Status()));
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/drop-container-result", StringComparison.OrdinalIgnoreCase)
            )
            {
                if (
                    !Guid.TryParse(context.Request.QueryString["operation"], out Guid dropOperation)
                )
                    throw new ArgumentException("Invalid operation query parameter");
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(
                        JsonSerializer.Serialize(DropContainerDirectorService.Result(dropOperation))
                    )
                );
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/spawn-result", StringComparison.OrdinalIgnoreCase)
            )
            {
                if (
                    !Guid.TryParse(
                        context.Request.QueryString["operation"],
                        out Guid spawnOperation
                    )
                )
                    throw new ArgumentException("Invalid operation query parameter");
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(
                        JsonSerializer.Serialize(SpawnDirectorService.Result(spawnOperation))
                    )
                );
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/spawn-grid", StringComparison.OrdinalIgnoreCase)
            )
            {
                if (
                    !long.TryParse(
                        context.Request.QueryString["grid"],
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out long spawnGridId
                    )
                    || spawnGridId == 0
                )
                    throw new ArgumentException("Invalid grid query parameter");
                // Proves a dispatched spawn produced a real grid on the node that executed it. block-integrity
                // cannot answer this: it reports exists=false both for a missing grid and for a grid with no
                // block at the probed position.
                string result = Invoke(() =>
                    JsonSerializer.Serialize(
                        MyEntities.TryGetEntityById(spawnGridId, out MyEntity spawnEntity)
                        && spawnEntity is MyCubeGrid spawnGrid
                            ? new
                            {
                                exists = true,
                                blocks = spawnGrid.BlocksCount,
                                name = spawnGrid.DisplayName,
                            }
                            : new
                            {
                                exists = false,
                                blocks = 0,
                                name = (string)null,
                            }
                    )
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/spawn-prefabs", StringComparison.OrdinalIgnoreCase)
            )
            {
                int prefabLimit = int.TryParse(
                    context.Request.QueryString["limit"],
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out int parsedLimit
                )
                    ? parsedLimit
                    : 16;
                // Read the definitions directly: they are immutable once loaded, and marshalling to a busy game
                // thread only invites the timeout this endpoint has no reason to risk.
                string result = JsonSerializer.Serialize(SpawnDirectorService.Prefabs(prefabLimit));
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/spawn-status", StringComparison.OrdinalIgnoreCase)
            )
            {
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(JsonSerializer.Serialize(SpawnDirectorService.Status()))
                );
                return;
            }
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/voxel-journal/append", StringComparison.OrdinalIgnoreCase)
            )
            {
                VoxelJournalCodec.Entry entry;
                try
                {
                    entry = VoxelJournalService.Instance.Accept(
                        ClusterProtocol.HttpListenerBodyRead.ReadAll(context),
                        context.Request.QueryString["node"],
                        long.TryParse(
                            context.Request.QueryString["epoch"],
                            NumberStyles.Integer,
                            CultureInfo.InvariantCulture,
                            out long epoch
                        )
                            ? epoch
                            : 0
                    );
                }
                catch (VoxelEpochFencedException refused)
                {
                    // SE-2445: final for this entry; the node drops it.
                    Log("voxel journal append refused: " + refused.Message);
                    WriteText(context, 409, refused.Message + "\n");
                    return;
                }
                WriteText(
                    context,
                    200,
                    entry.Sequence.ToString(CultureInfo.InvariantCulture) + "\n"
                );
                return;
            }
            if (
                context.Request.HttpMethod is "GET" or "POST"
                && path.EndsWith("/voxel-journal", StringComparison.OrdinalIgnoreCase)
            )
            {
                string storage =
                    ClusterProtocol.ControlBody.Read(context, "storage")
                    ?? throw new ArgumentException("Missing storage name");
                long after = long.Parse(
                    context.Request.QueryString["after"] ?? "0",
                    CultureInfo.InvariantCulture
                );
                // SE-1946: a node that sends max gets a batch; one from before it still gets one entry.
                string max = context.Request.QueryString["max"];
                bool compressedRanges = max != null && context.Request.QueryString["vjr"] == "3";
                byte[] body =
                    max == null
                        ? VoxelJournalService.Instance.Next(storage, after)
                        : VoxelJournalService.Instance.NextBatch(
                            storage,
                            after,
                            int.Parse(max, CultureInfo.InvariantCulture),
                            compressedRanges
                        );
                // SE-2326: a node that asks gets the batch compressed (3-13% of its size).
                if (!compressedRanges && body != null && context.Request.QueryString["z"] == "1")
                    body = VoxelJournalWire.Deflate(body);
                Write(
                    context,
                    body == null ? 204 : 200,
                    "application/octet-stream",
                    body ?? Array.Empty<byte>()
                );
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/voxel-journal-tails", StringComparison.OrdinalIgnoreCase)
            )
            {
                string tails = VoxelJournalService.Instance.Tails(
                    context.Request.QueryString["version"]
                );
                Write(
                    context,
                    tails == null ? 304 : 200,
                    "application/json",
                    tails == null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(tails)
                );
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/global-save-file", StringComparison.OrdinalIgnoreCase)
            )
            {
                uint generation = uint.Parse(
                    context.Request.QueryString["generation"]
                        ?? throw new ArgumentException("Missing generation query parameter"),
                    CultureInfo.InvariantCulture
                );
                uint sequence = uint.Parse(
                    context.Request.QueryString["sequence"]
                        ?? throw new ArgumentException("Missing sequence query parameter"),
                    CultureInfo.InvariantCulture
                );
                // T-0340: the node's saves directory is its host's store when the registry said so (ClusterRuntime.SaveRoot).
                // A global save that was not moved into the store is still in this node's data dir, and catalogued there.
                string file = ClusterProtocol.HostSaveStore.Held(
                    ClusterProtocol.HostSaveStore.GlobalSave(
                        ClusterRuntime.SaveRoot(),
                        generation,
                        sequence
                    ),
                    ClusterProtocol.HostSaveStore.GlobalSave(
                        ClusterRuntime.LegacySaveRoot(),
                        generation,
                        sequence
                    )
                );
                if (!File.Exists(file))
                    throw new InvalidOperationException(
                        "This node does not hold global save " + generation + "/" + sequence
                    );
                // T-0397: streamed (T-0340 step 5). File.ReadAllBytes put every ~290 KB
                // global on the large-object heap of the serving process, once per copy: ~1,000-2,800 copies per recycle.
                using (
                    FileStream body = new FileStream(
                        file,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read | FileShare.Delete,
                        81920
                    )
                )
                {
                    long length = body.Length;
                    context.Response.StatusCode = 200;
                    context.Response.ContentType = "application/octet-stream";
                    context.Response.ContentLength64 = length;
                    try
                    {
                        ClusterProtocol.SaveFileStream.Copy(
                            body,
                            context.Response.OutputStream,
                            length
                        );
                        context.Response.Close();
                    }
                    catch (Exception failed) when (failed is not HttpListenerException)
                    {
                        // Headers are on the wire: cut the connection so the fetcher sees a short body and takes the next holder.
                        Log(
                            "global-save-file: "
                                + generation
                                + "/"
                                + sequence
                                + " failed mid-body: "
                                + failed.Message
                        );
                        context.Response.Abort();
                    }
                }
                return;
            }
            if (
                context.Request.HttpMethod is "GET" or "POST"
                && path.EndsWith("/voxel-base-file", StringComparison.OrdinalIgnoreCase)
            )
            {
                string storage =
                    ClusterProtocol.ControlBody.Read(context, "storage")
                    ?? throw new ArgumentException("Missing storage name");
                long version = long.Parse(
                    context.Request.QueryString["version"]
                        ?? throw new ArgumentException("Missing version query parameter"),
                    CultureInfo.InvariantCulture
                );
                Write(
                    context,
                    200,
                    "application/octet-stream",
                    VoxelJournalService.Instance.ReadBaseFile(storage, version)
                );
                return;
            }
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/voxel-compact", StringComparison.OrdinalIgnoreCase)
            )
            {
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(Invoke(VoxelJournalService.Instance.Compact))
                );
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/voxel-storages", StringComparison.OrdinalIgnoreCase)
            )
            {
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(Invoke(VoxelStoragesJson))
                );
                return;
            }
            if (
                context.Request.HttpMethod is "GET" or "POST"
                && path.EndsWith("/voxel-journal-entries", StringComparison.OrdinalIgnoreCase)
            )
            {
                string entriesStorage =
                    ClusterProtocol.ControlBody.Read(context, "storage")
                    ?? throw new ArgumentException("Missing storage name");
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(VoxelJournalService.Instance.EntriesFor(entriesStorage))
                );
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/voxel-journal-status", StringComparison.OrdinalIgnoreCase)
            )
            {
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(VoxelJournalService.Instance.Status())
                );
                return;
            }
            if (
                context.Request.HttpMethod is "GET" or "POST"
                && path.EndsWith("/voxel-range-hash", StringComparison.OrdinalIgnoreCase)
            )
            {
                string storage =
                    ClusterProtocol.ControlBody.Read(context, "storage")
                    ?? throw new ArgumentException("Missing storage name");
                Vector3I min = QueryVector(context);
                int size = int.Parse(
                    context.Request.QueryString["size"] ?? "4",
                    CultureInfo.InvariantCulture
                );
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(Invoke(() => VoxelRangeHash(storage, min, size)))
                );
                return;
            }

            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/partitions", StringComparison.OrdinalIgnoreCase)
            )
            {
                string report = Invoke(m_load.ReportJson);
                Write(context, 200, "application/json", System.Text.Encoding.UTF8.GetBytes(report));
                return;
            }

            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/control-liveness", StringComparison.OrdinalIgnoreCase)
            )
            {
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(
                        JsonSerializer.Serialize(ControlReassertService.LivenessStatus())
                    )
                );
                return;
            }

            // WorldAuthority.md 5.5: the character registry as this node sees it - the live-instance map, the
            // settings of record, and the duplicate audit's verdict.
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/character-registry", StringComparison.OrdinalIgnoreCase)
            )
            {
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(
                        JsonSerializer.Serialize(CharacterRegistryService.Status())
                    )
                );
                return;
            }

            // The per-player settings of record as this node sees them: the World Authority's own record on
            // the WA, the replicated copy on a regular node, plus which players this node has reconciled.
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/player-profiles", StringComparison.OrdinalIgnoreCase)
            )
            {
                Write(
                    context,
                    200,
                    "application/json",
                    Encoding.UTF8.GetBytes(JsonSerializer.Serialize(PlayerProfileService.Status()))
                );
                return;
            }

            // Orchestration.md 11.1: this node's section of the cluster diag snapshot, captured on the game
            // thread at a frame boundary. Read-only by construction - there is no mutating verb here.
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/diag", StringComparison.OrdinalIgnoreCase)
            )
            {
                long? diagPlayer = long.TryParse(
                    context.Request.QueryString["player"],
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out long parsedPlayer
                )
                    ? parsedPlayer
                    : null;
                string result = Invoke(() =>
                    JsonSerializer.Serialize(DiagSnapshot.Capture(diagPlayer))
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }

            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/offline/admin", StringComparison.OrdinalIgnoreCase)
            )
            {
                // SE-2946: the partition view is gone with the partitions; the capability and the cache stay.
                string result = Invoke(() =>
                    JsonSerializer.Serialize(
                        new { capability = "v1", cache = OfflineRateCache.Status() }
                    )
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/profiles/cache/clear", StringComparison.OrdinalIgnoreCase)
            )
            {
                string expected = context.Request.QueryString["expectedEpoch"];
                string key = ClusterProtocol.ControlBody.Read(context, "key");
                string result =
                    expected == null
                        ? OfflineRateCache.Clear(key)
                        : OfflineRateCache.Clear(
                            key,
                            int.Parse(expected, CultureInfo.InvariantCulture),
                            Guid.Parse(
                                context.Request.QueryString["operation"]
                                    ?? throw new ArgumentException("Missing operation id")
                            )
                        );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }
            // Orchestration.md 11.2: run a scheduled maintenance task now. POST because it mutates; the
            // admin-token gate above already covers it.
            if (
                context.Request.HttpMethod == "POST"
                && path.Contains("/trigger/", StringComparison.OrdinalIgnoreCase)
            )
            {
                string task = path.Substring(path.LastIndexOf('/') + 1);
                string result = Invoke(() =>
                    JsonSerializer.Serialize(MaintenanceTriggers.Run(task))
                );
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(result));
                return;
            }

            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/teleport", StringComparison.OrdinalIgnoreCase)
            )
            {
                // WA-6 teleport ownership arbitration: the server-side move is deliberately just a
                // position change - ownership follows through the cluster's own machinery (the
                // character's unit, CharacterUnits). An unknown client or a missing character is a
                // clear refusal.
                ulong moveClient = ulong.Parse(
                    context.Request.QueryString["client"]
                        ?? throw new ArgumentException("Missing client query parameter"),
                    System.Globalization.CultureInfo.InvariantCulture
                );
                double moveX = double.Parse(
                    context.Request.QueryString["x"]
                        ?? throw new ArgumentException("Missing x query parameter"),
                    System.Globalization.CultureInfo.InvariantCulture
                );
                double moveY = double.Parse(
                    context.Request.QueryString["y"]
                        ?? throw new ArgumentException("Missing y query parameter"),
                    System.Globalization.CultureInfo.InvariantCulture
                );
                double moveZ = double.Parse(
                    context.Request.QueryString["z"]
                        ?? throw new ArgumentException("Missing z query parameter"),
                    System.Globalization.CultureInfo.InvariantCulture
                );
                string moveResult = Invoke(() =>
                {
                    MyPlayer movePlayer =
                        MySession
                            .Static.Players.GetOnlinePlayers()
                            .SingleOrDefault(candidate => candidate.Id.SteamId == moveClient)
                        ?? throw new KeyNotFoundException("Online player " + moveClient);
                    MyCharacter moveCharacter =
                        movePlayer.Character
                        ?? throw new InvalidOperationException(
                            "Player " + moveClient + " has no character to teleport"
                        );
                    long unseatedFrom = MoveCharacter(
                        moveCharacter,
                        new Vector3D(moveX, moveY, moveZ)
                    );
                    MyLog.Default?.WriteLineAndConsole(
                        "[ClusterPlugin] teleport arbitrated client "
                            + moveClient
                            + " character "
                            + moveCharacter.EntityId
                            + (unseatedFrom != 0 ? " unseated_from=" + unseatedFrom : "")
                            + " to "
                            + moveX.ToString(
                                "F1",
                                System.Globalization.CultureInfo.InvariantCulture
                            )
                            + ","
                            + moveY.ToString(
                                "F1",
                                System.Globalization.CultureInfo.InvariantCulture
                            )
                            + ","
                            + moveZ.ToString(
                                "F1",
                                System.Globalization.CultureInfo.InvariantCulture
                            )
                    );
                    return JsonSerializer.Serialize(
                        new
                        {
                            client = moveClient,
                            character = moveCharacter.EntityId,
                            unseatedFrom,
                            position = new[] { moveX, moveY, moveZ },
                        }
                    );
                });
                Write(context, 200, "application/json", Encoding.UTF8.GetBytes(moveResult));
                return;
            }
            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/partition-of", StringComparison.OrdinalIgnoreCase)
            )
            {
                long memberEntity = long.Parse(
                    context.Request.QueryString["entity"]
                        ?? throw new ArgumentException("Missing entity query parameter"),
                    System.Globalization.CultureInfo.InvariantCulture
                );
                string membership = Invoke(() =>
                {
                    // SE-2941: the remote pull summons the grid's unit.
                    // wire: Registries before SE-2946 read "partition" (0: in no partition).
                    return "{\"entity\":"
                        + memberEntity
                        + ",\"partition\":0"
                        + ",\"unit\":"
                        + UnitService.UnitOf(memberEntity)
                        + "}";
                });
                Write(
                    context,
                    200,
                    "application/json",
                    System.Text.Encoding.UTF8.GetBytes(membership)
                );
                return;
            }

            if (
                context.Request.HttpMethod == "GET"
                && path.EndsWith("/block-integrity", StringComparison.OrdinalIgnoreCase)
            )
            {
                long gridId = long.Parse(
                    context.Request.QueryString["grid"]
                        ?? throw new ArgumentException("Missing grid query parameter")
                );
                int x = int.Parse(context.Request.QueryString["x"] ?? "0"),
                    y = int.Parse(context.Request.QueryString["y"] ?? "0"),
                    z = int.Parse(context.Request.QueryString["z"] ?? "0");
                string result = Invoke(() =>
                    BlockIntegrity(gridId, new VRageMath.Vector3I(x, y, z))
                );
                Write(context, 200, "application/json", System.Text.Encoding.UTF8.GetBytes(result));
                return;
            }

            if (
                context.Request.HttpMethod == "POST"
                && path.EndsWith("/global-save-capture", StringComparison.OrdinalIgnoreCase)
            )
            {
                bool queued = Invoke(() => m_worldAuthorityPersistence?.QueueTestCapture() == true);
                WriteText(context, queued ? 200 : 409, queued ? "queued\n" : "busy\n");
                return;
            }

            WriteText(context, 404, "unknown cluster control route\n");
        }
        catch (Exception e)
        {
            Log("control request failed path=" + context.Request.Url?.AbsolutePath + " error=" + e);
            // A peer that vanishes mid-body (HttpListenerException "Unable to write
            // data to the transport connection", seen on /cluster/save-file) leaves the
            // response already submitted, so answering it here throws
            // InvalidOperationException - which escapes to the accept loop and is logged
            // as "Cluster control failed" with a full stack, burying the real cause on
            // the line above. There is also nobody left to read the answer. Every one of
            // w16's "after the response has been submitted" errors was this, 1:1 with a
            // dropped save-file transfer.
            if (e is HttpListenerException)
                return;
            try
            {
                WriteText(
                    context,
                    e is UnauthorizedAccessException ? 401
                        : IsNotFound(e) ? 404
                        : 500,
                    e + "\n"
                );
            }
            catch (Exception secondary)
            {
                // The body was already on the wire for some other reason; the request is
                // lost either way, and one line beats a stack trace.
                Log(
                    "control request could not be answered path="
                        + context.Request.Url?.AbsolutePath
                        + " secondary="
                        + secondary.Message
                );
            }
        }
    }

    private static bool IsNotFound(Exception error) =>
        error is KeyNotFoundException
        || error.InnerException != null && IsNotFound(error.InnerException);

    private static string BlockIntegrity(long gridId, VRageMath.Vector3I position)
    {
        if (
            !MyEntities.TryGetEntityById(gridId, out MyEntity entity)
            || entity is not MyCubeGrid grid
        )
            return "{\"exists\":false}";
        var block = grid.GetCubeBlock(position);
        return block == null
            ? "{\"exists\":false}"
            : string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "{{\"exists\":true,\"integrity\":{0:R},\"maxIntegrity\":{1:R}}}",
                block.Integrity,
                block.MaxIntegrity
            );
    }

    private static string VoxelStoragesJson() =>
        JsonSerializer.Serialize(
            MySession
                .Static.VoxelMaps.Instances.OfType<MyPlanet>()
                .Select(planet => new
                {
                    storage = planet.StorageName,
                    center = new[]
                    {
                        planet.PositionComp.GetPosition().X,
                        planet.PositionComp.GetPosition().Y,
                        planet.PositionComp.GetPosition().Z,
                    },
                    size = planet.Storage == null
                        ? null
                        : new[]
                        {
                            planet.Storage.Size.X,
                            planet.Storage.Size.Y,
                            planet.Storage.Size.Z,
                        },
                })
                .ToArray()
        );

    private static string VoxelTestPlacePlayer(
        ulong client,
        string storage,
        Vector3D direction,
        bool align
    )
    {
        if (!direction.IsValid() || direction.LengthSquared() == 0)
            throw new ArgumentOutOfRangeException(nameof(direction));
        direction.Normalize();
        MyPlanet planet =
            MySession.Static.VoxelMaps.TryGetVoxelMapByName(storage) as MyPlanet
            ?? throw new KeyNotFoundException(storage);
        MyPlayer player =
            MySession
                .Static.Players.GetOnlinePlayers()
                .SingleOrDefault(value => value.Id.SteamId == client)
            ?? throw new KeyNotFoundException("Online player " + client);
        MyCharacter character =
            player.Character ?? throw new InvalidOperationException("Player has no character");
        if (character.CurrentWeapon is not MyHandDrill)
            throw new InvalidOperationException("Player has no hand drill equipped");
        Vector3D surface = planet.GetClosestSurfacePointGlobal(
            planet.PositionComp.GetPosition() + direction * planet.MaximumRadius
        );
        Vector3D position = align
            ? surface
                - (
                    character.WeaponPosition.LogicalPositionWorld
                    - character.PositionComp.GetPosition()
                )
                - character.WeaponPosition.LogicalOrientationWorld * 0.5
            : surface + direction * 0.25;
        character.PositionComp.SetPosition(position);
        if (character.Physics != null)
        {
            character.Physics.LinearVelocity = Vector3.Zero;
            character.Physics.AngularVelocity = Vector3.Zero;
        }
        return JsonSerializer.Serialize(
            new
            {
                client,
                character = character.EntityId,
                storage,
                position = new[] { position.X, position.Y, position.Z },
            }
        );
    }

    private static string VoxelTestPlayerState(ulong client)
    {
        MyPlayer player =
            MySession
                .Static.Players.GetOnlinePlayers()
                .SingleOrDefault(value => value.Id.SteamId == client)
            ?? throw new KeyNotFoundException("Online player " + client);
        MyCharacter character =
            player.Character ?? throw new InvalidOperationException("Player has no character");
        var position = character.PositionComp.GetPosition();
        var forward = character.WorldMatrix.Forward;
        var headForward = character.GetHeadMatrix(false).Forward;
        var logicalPosition = character.WeaponPosition.LogicalPositionWorld;
        var logicalForward = character.WeaponPosition.LogicalOrientationWorld;
        var drillHits = new List<MyPhysics.HitInfo>();
        MyPhysics.CastRay(logicalPosition, logicalPosition + logicalForward * 2.7, drillHits, 24);
        var weapon = character.CurrentWeapon;
        object weaponState =
            weapon is MyHandDrill drill
                ? new
                {
                    type = weapon.GetType().Name,
                    weapon.IsShooting,
                    drill.IsDrillingAnObject,
                    drilledEntity = drill.DrilledEntity?.GetType().Name,
                    position = new[]
                    {
                        drill.WorldMatrix.Translation.X,
                        drill.WorldMatrix.Translation.Y,
                        drill.WorldMatrix.Translation.Z,
                    },
                    forward = new[]
                    {
                        drill.WorldMatrix.Forward.X,
                        drill.WorldMatrix.Forward.Y,
                        drill.WorldMatrix.Forward.Z,
                    },
                    drill.MaximumShotLength,
                }
            : weapon == null ? null
            : new { type = weapon.GetType().Name, weapon.IsShooting };
        return JsonSerializer.Serialize(
            new
            {
                client,
                position = new[] { position.X, position.Y, position.Z },
                forward = new[] { forward.X, forward.Y, forward.Z },
                headForward = new[] { headForward.X, headForward.Y, headForward.Z },
                logicalPosition = new[] { logicalPosition.X, logicalPosition.Y, logicalPosition.Z },
                logicalForward = new[] { logicalForward.X, logicalForward.Y, logicalForward.Z },
                drillHitCount = drillHits.Count,
                drillHitTypes = drillHits
                    .Select(hit => ((IHitInfo)hit).HitEntity?.GetTopMostParent()?.GetType().Name)
                    .ToArray(),
                drillHitPositions = drillHits
                    .Select(hit => new[] { hit.Position.X, hit.Position.Y, hit.Position.Z })
                    .ToArray(),
                shooting = character.IsShooting(MyShootActionEnum.PrimaryAction),
                weapon = weaponState,
            }
        );
    }

    private static Vector3I QueryVector(HttpListenerContext context) =>
        new Vector3I(
            int.Parse(
                context.Request.QueryString["x"]
                    ?? throw new ArgumentException("Missing x query parameter"),
                CultureInfo.InvariantCulture
            ),
            int.Parse(
                context.Request.QueryString["y"]
                    ?? throw new ArgumentException("Missing y query parameter"),
                CultureInfo.InvariantCulture
            ),
            int.Parse(
                context.Request.QueryString["z"]
                    ?? throw new ArgumentException("Missing z query parameter"),
                CultureInfo.InvariantCulture
            )
        );

    private static string VoxelTestWrite(
        string storage,
        Vector3I min,
        int size,
        byte content,
        byte material,
        int noise = 0
    )
    {
        if (size < 1 || size > 64)
            throw new ArgumentOutOfRangeException(nameof(size));
        MyVoxelBase voxel =
            MySession.Static.VoxelMaps.TryGetVoxelMapByName(storage)
            ?? throw new KeyNotFoundException(storage);
        Vector3I max = min + size - 1;
        RequireInsideStorage(voxel, min, max);
        byte[] contents = Enumerable.Repeat(content, size * size * size).ToArray();
        // SE-2326: noise != 0 writes a drilled surface instead of a uniform cube: solid below a plane, empty above it,
        // and a band of partial voxels around it, so an entry compresses about as well as a real one (8-10%).
        if (noise != 0)
        {
            Random random = new(noise);
            for (int i = 0; i < contents.Length; i++)
            {
                int y = i / size % size;
                int surface = size / 2 + (i % size + i / (size * size)) % 7 - 3;
                contents[i] =
                    Math.Abs(y - surface) <= 1 ? (byte)random.Next(256)
                    : y < surface ? (byte)255
                    : (byte)0;
            }
        }
        MyStorageData data = new(
            max - min + 1,
            contents,
            Enumerable.Repeat(material, size * size * size).Select(value => (byte)value).ToArray()
        );
        voxel.Storage.WriteRange(data, MyStorageDataTypeFlags.ContentAndMaterial, min, max);
        return VoxelRangeHash(storage, min, size);
    }

    private static bool NearlyFull(MyInventory inventory) =>
        inventory.IsConstrained
        && (
            (double)inventory.CurrentVolume >= 0.999 * (double)inventory.MaxVolume
            || (double)inventory.CurrentMass >= 0.999 * (double)inventory.MaxMass
        );

    /// <summary>A character's builder carries its inventory twice: the legacy Inventory field and the component container.</summary>
    private static void ClampCharacterInventory(
        MyCharacter character,
        MyObjectBuilder_Character builder
    )
    {
        if (character.GetInventory() is not MyInventory inventory || !NearlyFull(inventory))
            return;
        IEnumerable<List<MyObjectBuilder_InventoryItem>> copies = SavedInventories(
                builder.ComponentContainer
            )
            .Select(saved => saved.Items);
        if (builder.Inventory != null)
            copies = copies.Append(builder.Inventory.Items);
        ClampSavedStacks(inventory, copies, everyCopy: true);
    }

    private static IEnumerable<MyObjectBuilder_Character> SeatedCopies(
        MyObjectBuilder_Cockpit cockpit,
        long pilotId
    )
    {
        if (cockpit.Pilot is MyObjectBuilder_Character pilot && pilot.EntityId == pilotId)
            yield return pilot;
        foreach (
            MyObjectBuilder_ComponentContainer.ComponentData data in cockpit
                .ComponentContainer
                ?.Components
                ?? new List<MyObjectBuilder_ComponentContainer.ComponentData>()
        )
            if (
                data.Component
                    is VRage.Game.ObjectBuilders.Components.MyObjectBuilder_HierarchyComponentBase hierarchy
                && hierarchy.Children != null
            )
                foreach (MyObjectBuilder_EntityBase child in hierarchy.Children)
                    if (
                        child is MyObjectBuilder_Character seated
                        && seated.EntityId == pilotId
                        && !ReferenceEquals(seated, cockpit.Pilot)
                    )
                        yield return seated;
    }

    /// <summary>
    /// Writes the amounts InitItems restores into the saved stack lists that are this inventory: the same stacks in the
    /// same order. The first such list, or with <paramref name="everyCopy"/> each of them.
    /// </summary>
    private static void ClampSavedStacks(
        MyInventory inventory,
        IEnumerable<List<MyObjectBuilder_InventoryItem>> copies,
        bool everyCopy
    )
    {
        List<MyPhysicalInventoryItem> items = inventory.GetItems();
        MyFixedPoint[] loaded = null;
        List<(MyFixedPoint, float, float, bool)> model = null;
        foreach (List<MyObjectBuilder_InventoryItem> stacks in copies)
        {
            if (
                stacks == null
                || stacks.Count != items.Count
                || !stacks
                    .Zip(
                        items,
                        (stack, item) =>
                            stack.ItemId == item.ItemId
                            && stack.Amount == item.Amount
                            && item.Content != null
                            && stack.PhysicalContent?.GetObjectId() == item.Content.GetObjectId()
                    )
                    .All(same => same)
            )
                continue;
            if (loaded == null)
            {
                Sandbox.Game.Entities.Inventory.MyInventoryItemAdapter adapter = Sandbox
                    .Game
                    .Entities
                    .Inventory
                    .MyInventoryItemAdapter
                    .Static;
                model = new List<(MyFixedPoint, float, float, bool)>();
                foreach (MyPhysicalInventoryItem item in items)
                    model.Add(
                        adapter.TryAdapt(item.Content.GetObjectId())
                            ? (
                                item.Amount,
                                adapter.Volume,
                                adapter.Mass,
                                adapter.HasIntegralAmounts
                            )
                            : (0, 1f, 1f, false)
                    );
                loaded = ImportRoundTrip.LoadedAmounts(
                    model,
                    inventory.MaxVolume,
                    inventory.MaxMass
                );
            }
            for (int stack = 0; stack < loaded.Length; stack++)
                if (model[stack].Item1 > 0 && loaded[stack] < stacks[stack].Amount)
                    stacks[stack].Amount = loaded[stack];
            if (!everyCopy)
                return;
        }
    }

    private static IEnumerable<MyObjectBuilder_Inventory> SavedInventories(
        MyObjectBuilder_ComponentContainer container
    )
    {
        static IEnumerable<MyObjectBuilder_Inventory> Of(MyObjectBuilder_ComponentBase component) =>
            component switch
            {
                MyObjectBuilder_Inventory inventory => new[] { inventory },
                MyObjectBuilder_InventoryAggregate aggregate => (
                    aggregate.Inventories ?? new List<MyObjectBuilder_InventoryBase>()
                ).SelectMany(Of),
                _ => Enumerable.Empty<MyObjectBuilder_Inventory>(),
            };
        return (
            container?.Components ?? new List<MyObjectBuilder_ComponentContainer.ComponentData>()
        ).SelectMany(data => Of(data.Component));
    }

    private static string VoxelTestCutout(string storage, Vector3I center, float radius)
    {
        if (!float.IsFinite(radius) || radius <= 0)
            throw new ArgumentOutOfRangeException(nameof(radius));
        if (MySession.Static.Players.GetOnlinePlayerCount() != 0)
            throw new InvalidOperationException(
                "The cutout relay probe requires a client-free node"
            );
        MyVoxelBase voxel =
            MySession.Static.VoxelMaps.TryGetVoxelMapByName(storage)
            ?? throw new KeyNotFoundException(storage);
        Vector3D worldCenter = voxel.PositionLeftBottomCorner + center;
        voxel.RootVoxel.RequestVoxelCutoutSphere(
            worldCenter,
            radius,
            createDebris: false,
            damage: false
        );
        return JsonSerializer.Serialize(
            new
            {
                storage,
                center = new[] { worldCenter.X, worldCenter.Y, worldCenter.Z },
                radius,
                requested = true,
            }
        );
    }

    /// <summary>
    /// SE-1950: a test write past the storage's edge is dropped without an error and a read there answers empty
    /// voxels, so a rig that compared such cubes saw matches that meant nothing: an asteroid of
    /// /voxel-test-spawn-asteroid radius=100 is a 128^3 storage, and P2-VOX-CATCHUP wrote cubes up to 199.
    /// </summary>
    internal static void RequireInsideStorage(MyVoxelBase voxel, Vector3I min, Vector3I max)
    {
        Vector3I size = voxel.Storage.Size;
        if (
            min.X < 0
            || min.Y < 0
            || min.Z < 0
            || max.X >= size.X
            || max.Y >= size.Y
            || max.Z >= size.Z
        )
            throw new ArgumentOutOfRangeException(
                nameof(max),
                "Range " + min + ".." + max + " is outside the storage of size " + size
            );
    }

    private static string VoxelRangeHash(string storage, Vector3I min, int size)
    {
        if (size < 1 || size > 64)
            throw new ArgumentOutOfRangeException(nameof(size));
        MyVoxelBase voxel =
            MySession.Static.VoxelMaps.TryGetVoxelMapByName(storage)
            ?? throw new KeyNotFoundException(storage);
        Vector3I max = min + size - 1;
        RequireInsideStorage(voxel, min, max);
        MyStorageData data = new(MyStorageDataTypeFlags.ContentAndMaterial);
        data.Resize(min, max);
        voxel.Storage.ReadRange(data, MyStorageDataTypeFlags.ContentAndMaterial, 0, min, max);
        int count = data.Size3D.Size;
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(data[MyStorageDataTypeEnum.Content], 0, count);
        hash.AppendData(data[MyStorageDataTypeEnum.Material], 0, count);
        return JsonSerializer.Serialize(
            new
            {
                storage,
                min = new[] { min.X, min.Y, min.Z },
                size,
                hash = Convert.ToHexString(hash.GetHashAndReset()),
            }
        );
    }

    /// <summary>Removes every hierarchy child of a block builder with this id; returns how many were removed.</summary>
    internal static int RemoveHierarchyChild(MyObjectBuilder_CubeBlock entity, long childId)
    {
        int removed = 0;
        if (entity.ComponentContainer?.Components == null)
            return removed;
        foreach (
            MyObjectBuilder_ComponentContainer.ComponentData data in entity
                .ComponentContainer
                .Components
        )
            if (
                data.Component
                    is VRage.Game.ObjectBuilders.Components.MyObjectBuilder_HierarchyComponentBase hierarchy
                && hierarchy.Children != null
            )
                removed += hierarchy.Children.RemoveAll(child =>
                    child != null && child.EntityId == childId
                );
        return removed;
    }

    private static int AdoptClient(ulong client, ClientHandoverState snapshot)
    {
        RemotePullService.ForgetLateRoom(client);
        int count = ReplicationServerPatch.Adopt(client, snapshot);
        RemotePlayerMirrorService.NoteArrival(client, snapshot.MirrorHeld); // SE-1192
        if (snapshot.ControlledEntityId != 0)
        {
            if (
                !MyEntities.TryGetEntityById(snapshot.ControlledEntityId, out MyEntity controlled)
                || !MySession.Static.Players.TryGetPlayerBySteamId(client, out var player)
            )
                throw new InvalidOperationException("Transferred controlled entity is not ready");
            // The snapshot's controlled entity is REPLICATION-layer truth: a seated player's controlled
            // replicable is the whole grid, because a cockpit block has no replicable of its own. The
            // game-layer controller must point at the cockpit block instead - otherwise
            // GetControllingPlayer(cockpit) is null and RemovePilot's switch-to-character relay is never
            // sent, which strands the client without a character the moment it stands up (P3-HND-02
            // seated cell, 2026-08-01).
            if (
                controlled is MyCubeGrid
                && MyEntities.TryGetEntityById(snapshot.CharacterEntityId, out MyEntity transferred)
                && transferred is MyCharacter pilotCharacter
                && pilotCharacter.Parent is MyCockpit seat
                && seat.Pilot == pilotCharacter
            )
                controlled = seat;
            // Never vanilla SetControlledEntity here: the client carried this entity through the transfer
            // and still holds it even when the server-side controller is not wired yet, so the broadcast
            // would remove the client's own map entry and then no-op in TakeControl, leaving every input
            // packet from this client silently dropped (Defect 4 - the discriminator used to be the
            // server controller, which is the wrong half to ask).
            if (player.Controller?.ControlledEntity?.Entity?.EntityId == controlled.EntityId)
                MySession.Static.Players.ClusterEnsureControlledEntity(player.Id, controlled);
            else
                MySession.Static.Players.ClusterTakeControlNoSync(player.Id, controlled);
            // That assignment is a one-shot the client can drop: it lands mid-adopt, and the client only
            // acts on it if the entity is resolvable there at that instant. Repeat it once the transfer
            // has settled - see ControlReassertService for why nothing else picks the client back up.
            ControlReassertService.Schedule(client, controlled.EntityId);
        }
        // The adopted character starts with an empty broadcasters-in-range cache, and the far-broadcaster
        // replicables that carry the HUD signal markers are derived from it. Filling it here instead of
        // waiting for the character's next 10th-frame tick gets the markers back on the next server frame
        // rather than leaving the player looking at a beacon-less HUD after the switch.
        if (
            MyEntities.TryGetEntityById(snapshot.CharacterEntityId, out MyEntity adopted)
            && adopted is MyCharacter character
        )
        {
            character.RadioReceiver?.UpdateBroadcastersInRange();
            // NOT part of the log line. This MUTATES replication state: it sets DependenciesDirty on every
            // online player, which zeroes their OUTERMOST update layer's timer on the next server frame
            // (MyReplicationServer.cs:441-444) and forces that layer - the largest radius, the biggest
            // GetReplicablesInBox - to rebuild instead of waiting out its 960-frame period. Evaluated
            // inside the Log(...) argument it read as reporting, so making the log conditional, cheap or
            // verbose-only would have silently deleted the invalidation; the symptom would be HUD markers
            // intermittently failing to return after a handover, with no visible connection to a logging
            // change. Hoisted so the mutation is a statement and the log only reports it.
            int invalidatedClients = MyCharacterReplicableSeams.InvalidateBroadcasterDependencies();
            Log(
                "client-view adopt broadcasters client="
                    + client
                    + " inRange="
                    + (character.RadioReceiver?.BroadcastersInRange.Count ?? 0)
                    + " invalidatedClients="
                    + invalidatedClients
            );
        }
        Log(
            "client-view adopt client="
                + client
                + " replicables="
                + count
                + " controlled="
                + snapshot.ControlledEntityId
                + " character="
                + snapshot.CharacterEntityId
                + " pending="
                + snapshot.Replicables.Count(x => x.IsPending)
                + " streaming="
                + snapshot.Replicables.Count(x => x.IsStreaming)
                + " permanent="
                + snapshot.Replicables.Count(x => x.PermanentLayer.HasValue)
                + " cachedVoxels="
                + snapshot.CachedVoxelNames.Count
                + " knownPlanets="
                + snapshot.KnownSectors.Count
        );
        return count;
    }

    private static void AdoptWhenReady(
        HttpListenerContext context,
        ulong client,
        string change,
        ClientHandoverState snapshot,
        bool bind,
        bool adopt,
        int waitMs,
        string respawn,
        string preview
    )
    {
        try
        {
            Stopwatch waited = Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    if (ClusterSeams.HoldAdoptReady?.Invoke() == true)
                        throw new InvalidOperationException("held by the test seam hold-adopt");
                    Invoke(() =>
                    {
                        if (GhostGrids.StartsUnderWay)
                            throw new InvalidOperationException("a unit is still being built");
                        if (bind)
                            CharacterUnits.Bind(snapshot);
                        bind = false;
                        ReplicationServerPatch.PrepareAdoption(client, snapshot);
                        return 0;
                    });
                    break;
                }
                catch (InvalidOperationException notReady)
                {
                    if (waited.ElapsedMilliseconds >= waitMs)
                    {
                        // SE-2237: logged, because the Gateway only retries a 503 until its budget runs out and a
                        // client that never gets ready here left nothing in the log to say why (P3-HND-CREW).
                        Log(
                            "adopt-ready not ready client="
                                + client
                                + " waitedMs="
                                + waited.ElapsedMilliseconds
                                + " reason="
                                + notReady.Message
                        );
                        if (change != null)
                            ViewTransfers.Hold(client, change, snapshot);
                        WriteText(context, 503, "not ready: " + notReady.Message + "\n");
                        return;
                    }
                    Thread.Sleep(20);
                }
            }
            if (!adopt)
            {
                WriteText(context, 200, "ready\n");
                return;
            }
            long readyMs = waited.ElapsedMilliseconds;
            // The adoption takes the list apart.
            string ids = ClientHandoverCodec.IdsOf(snapshot);
            int count = 0;
            bool first = Invoke(() =>
                ViewTransfers.Once(client, change, () => count = AdoptClient(client, snapshot))
            );
            if (!first)
            {
                WriteText(context, 200, "adopted before\n");
                return;
            }
            Log(
                $"adopt-ready client={client} readyMs={readyMs} adoptedMs={waited.ElapsedMilliseconds} {ids}"
            );
            if (respawn != null)
                RespawnRegistryService.AddPending(respawn);
            if (preview != null)
                RemotePullService.AddPreview(client, preview);
            WriteText(context, 200, "adopted " + count + " replicables\n");
        }
        catch (Exception e) when (e is not HttpListenerException)
        {
            Log(
                "control request failed path=/cluster/adopt-ready client=" + client + " error=" + e
            );
            try
            {
                WriteText(context, 500, e + "\n");
            }
            catch (Exception) { }
        }
    }

    private static ClientHandoverState ReadView(HttpListenerContext context) =>
        context.Request.ContentType == "application/octet-stream"
            ? ClientHandoverCodec.Read(ClusterProtocol.HttpListenerBodyRead.ReadAll(context))
            : ClientHandoverCodec.Read(
                ClusterProtocol.ControlBody.Read(context, "state") ?? string.Empty
            );

    /// <summary>Finish the death countdown before moving the session away from the dead body.</summary>
    internal static bool FinishPendingDeath(ulong client)
    {
        if (
            !MySession.Static.Players.TryGetPlayerBySteamId(client, out MyPlayer player)
            || player.Character is not { IsDead: true } body
            || body.CurrentRespawnCounter <= 0
        )
            return false;
        float left = body.CurrentRespawnCounter;
        body.DeactivateRespawn();
        MySession.Static.Players.KillPlayer(player);
        Log(
            "client-view export finished a pending death client="
                + client
                + " body="
                + body.EntityId
                + " countdownLeft="
                + left.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)
        );
        return true;
    }

    /// <summary>
    /// Empties the client's replication view on this node and returns the encoded remainder so another node can
    /// adopt the client without a fresh join handshake. Used by a cross-node respawn, where the client keeps its
    /// loaded world but every replicable it holds belongs to the node it is leaving.
    /// </summary>
    /// <param name="carried">SE-3032: what the client keeps, its own body; it leaves the view here without a destroy.</param>
    internal static string DetachClientView(ulong client, List<IMyReplicable> carried = null)
    {
        KeptView.DropHeld(client, "cleared"); // The next node doesn't hear of it.
        // KnownSectors are deliberately left empty so the destination node re-streams its own planet sectors.
        ClientHandoverState snapshot = ReplicationServerPatch.ExportDetached(client, carried);
        snapshot.MirrorHeld = RemotePlayerMirrorService.HeldBy(client); // SE-1192
        AdminPlayerMarkers.Withdraw(client); // SE-1596
        string encoded = ClientHandoverCodec.Write(snapshot);
        int destroyed = ReplicationServerPatch.Prune(client, snapshot);
        if (carried != null)
            ReplicationServerPatch.LetGo(client, carried[0]);
        ReplicationServerPatch.Finish(client);
        Log(
            $"client-view detach client={client} destroyed={destroyed} carried={snapshot.Replicables.Count}"
        );
        return encoded;
    }

    /// <summary>SE-3007: <see cref="DetachClientView"/> for a client that keeps its grids, its body and the asteroids
    /// around it. <paramref name="standing"/>: its body when it stands here still. The caller encodes the state, not on
    /// the game thread: with the blocks of a large base that takes a while.</summary>
    internal static ClientHandoverState DetachKeeping(ulong client, MyCharacter standing)
    {
        Stopwatch watch = Stopwatch.StartNew();
        List<List<IMyReplicable>> trees;
        Dictionary<IMyReplicable, ClientReplicableState> unconfirmed;
        List<IMyReplicable> voxels;
        ClientHandoverState snapshot;
        // Nothing has left the view yet: a state that would be too big for the codec is taken again with less in it.
        for (int most = KeptView.MaxReplicables; ; most /= 2)
        {
            trees = KeptView.Leaving(client, standing, most, out unconfirmed);
            snapshot = ReplicationServerPatch.ExportKeeping(client, trees, out voxels);
            if (KeptView.Fits(client, snapshot, last: most == 0))
                break;
        }
        snapshot.MirrorHeld = RemotePlayerMirrorService.HeldBy(client); // SE-1192
        AdminPlayerMarkers.Withdraw(client); // SE-1596
        long listed = watch.ElapsedMilliseconds;
        KeptView.ReportLeaving(client, trees, unconfirmed, voxels);
        int destroyed = ReplicationServerPatch.Prune(client, snapshot, unconfirmed.Keys);
        long pruned = watch.ElapsedMilliseconds;
        KeptView.Release(client, snapshot, trees, unconfirmed);
        KeptView.WriteReady(client, snapshot);
        foreach (IMyReplicable voxel in voxels)
            ReplicationServerPatch.LetGo(client, voxel);
        ReplicationServerPatch.Finish(client);
        Log(
            $"client-view detach client={client} destroyed={destroyed} kept={snapshot.Replicables.Count} grids={snapshot.Grids.Count} unconfirmed={unconfirmed.Count} voxels={voxels.Count} listedMs={listed} prunedMs={pruned} ms={watch.ElapsedMilliseconds}"
        );
        return snapshot;
    }

    internal static int AdoptClientView(ulong client, string state, bool ownBindings = false)
    {
        ClientHandoverState snapshot = ClientHandoverCodec.Read(state);
        int count = ReplicationServerPatch.Adopt(client, snapshot, ownBindings);
        RemotePlayerMirrorService.NoteArrival(client, snapshot.MirrorHeld); // SE-1192
        Log("client-view attach client=" + client + " replicables=" + count);
        return count;
    }

    /// <summary>Havok's hkpEntity::deactivate. The wrapper's own Deactivate only asks for it.</summary>
    private static readonly Action<IntPtr> DeactivateBody = HarmonyLib.AccessTools.MethodDelegate<
        Action<IntPtr>
    >(HarmonyLib.AccessTools.Method(typeof(Havok.HkEntity), "HkRigidBody_Deactivate"));

    /// <summary>
    /// Game thread: puts the grid's body to sleep, and what is really connected to it. Havok keeps unrelated bodies in one
    /// island (MinDesiredIslandSize 2) and stops every body it puts to sleep, so a ship flying 500 m away could stand
    /// still (SE-3029). DeactivateBody splits the island first; HkWorld.DeactivateSimulationIslandRigidBodies then puts
    /// the part of its first member to sleep instead, whichever body was asked for. A body that moved and still fell
    /// asleep is woken with its speed, and the grid with it: false.
    /// </summary>
    internal static bool SleepIsland(MyCubeGrid grid)
    {
        Havok.HkRigidBody body = grid.Physics.RigidBody;
        Havok.HkSimulationIslandRef island = body.GetSimulationIsland();
        if (!island.IsValid)
        {
            body.Deactivate();
            return true;
        }
        // Asleep with an earlier grid of its heap: walking the members once more for each grid of a large one adds up.
        if (!island.IsActive())
            return true;
        List<(Havok.HkRigidBody Body, Vector3 Linear, Vector3 Angular)> moving = [];
        for (int i = island.GetEntityCount() - 1; i >= 0; i--)
            if (
                island.GetEntity(i) is { } member
                && member != body
                && !(
                    member.UserObject is VRage.Game.Components.MyPhysicsComponentBase physics
                        ? GhostGrids.OnlyFalls(physics)
                        : member.LinearVelocity.LengthSquared() < 0.01f
                )
            )
                moving.Add((member, member.LinearVelocity, member.AngularVelocity));
        DeactivateBody(body.NativeObject);
        bool slept = true;
        foreach ((Havok.HkRigidBody member, Vector3 linear, Vector3 angular) in moving)
        {
            // Zero speed too: an earlier one of the list may have woken this one again.
            if (member.IsActive && member.LinearVelocity == linear)
                continue;
            member.Activate();
            member.LinearVelocity = linear;
            member.AngularVelocity = angular;
            slept = false;
        }
        return slept;
    }

    internal static IEnumerable<MyCubeGrid> LiveGrids(List<MyCubeGrid> grids) =>
        grids.Where(grid =>
            !grid.MarkedForClose && grid.Physics?.RigidBody != null && grid.Physics.Enabled
        );

    /// <summary>SE-1272: the speeds a resting grid keeps (solver jitter), well under anything that moves on its own.</summary>
    internal static bool AtRest(MyCubeGrid grid) =>
        grid.Physics.LinearVelocity.LengthSquared() < 0.01f
        && grid.Physics.AngularVelocity.LengthSquared() < 0.0001f;

    /// <summary>Runs <paramref name="action"/> on the game thread <paramref name="frames"/> frames from now.</summary>
    internal static void AfterFrames(int frames, Action action) =>
        MySandboxGame.Static.Invoke(
            () =>
            {
                if (frames <= 1)
                    action();
                else
                    AfterFrames(frames - 1, action);
            },
            "SE-1272 keep asleep"
        );

    private static long QueryLong(HttpListenerContext context, string name)
    {
        if (
            !long.TryParse(
                context.Request.QueryString[name],
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out long value
            )
            || value == 0
        )
            throw new ArgumentException("Invalid " + name + " query parameter");
        return value;
    }

    /// <summary>The join tokens this node accepts from a peer: the same set it accepts on its node link.</summary>
    private static string[] JoinTokens() =>
        new[]
        {
            Environment.GetEnvironmentVariable("CLUSTER_JOIN_TOKEN_CURRENT"),
            Environment.GetEnvironmentVariable("CLUSTER_JOIN_TOKEN"),
            Environment.GetEnvironmentVariable("CLUSTER_JOIN_TOKEN_PREVIOUS"),
        };

    /// <summary>
    /// T-0321: the per-request credential (ClusterNet.NodeControlAccess). A request on the loopback prefix is served as
    /// before; on the LAN prefix the peer routes take the join token and the rest the admin token. A refusal is
    /// answered here as JSON carrying the code and this node's identity, so a caller can tell a stale credential
    /// (credential_rejected: the token matches nothing this node knows) from a missing one or a scope mismatch.
    /// </summary>
    private static bool RequestAuthorized(HttpListenerContext context, string path)
    {
        bool loopback =
            context.Request.LocalEndPoint == null
            || IPAddress.IsLoopback(context.Request.LocalEndPoint.Address);
        ClusterProtocol.ClusterNet.ControlAccess access =
            ClusterProtocol.ClusterNet.NodeControlAccess(
                loopback,
                m_adminTokenHash != null,
                path,
                context.Request.HttpMethod
            );
        if (access == ClusterProtocol.ClusterNet.ControlAccess.Open)
            return true;
        string token = ClusterProtocol.ClusterNet.Bearer(context.Request.Headers["Authorization"]);
        bool admin = Authorized(context);
        bool join = ClusterProtocol.ClusterNet.TokenMatches(token, JoinTokens());
        if (admin || access == ClusterProtocol.ClusterNet.ControlAccess.JoinOrAdmin && join)
            return true;
        string code =
            token == null ? ClusterProtocol.ClusterNet.CredentialRequired
            : join ? "admin_scope_required"
            : ClusterProtocol.ClusterNet.CredentialRejected;
        Log(
            "control credential refused path="
                + path
                + " code="
                + code
                + " remote="
                + context.Request.RemoteEndPoint
                + " caller="
                + (context.Request.Headers[ClusterProtocol.ClusterNet.NodeHeader] ?? "?")
                + "/"
                + (context.Request.Headers[ClusterProtocol.ClusterNet.EpochHeader] ?? "?")
                + "@"
                + (context.Request.Headers[ClusterProtocol.ClusterNet.HostHeader] ?? "?")
                + " pid="
                + (context.Request.Headers[ClusterProtocol.ClusterNet.PidHeader] ?? "?")
                + " token_fp="
                + ClusterProtocol.ClusterNet.Fingerprint(token)
        );
        context.Response.Headers["WWW-Authenticate"] = "Bearer";
        Write(
            context,
            token != null && join ? 403 : 401,
            "application/json",
            Encoding.UTF8.GetBytes(
                JsonSerializer.Serialize(
                    new
                    {
                        error = "cluster control credential refused",
                        code,
                        node = Environment.GetEnvironmentVariable("CLUSTER_NODE_ID"),
                        epoch = ClusterRuntime.RegistryNodeEpoch,
                    }
                )
            )
        );
        return false;
    }

    /// <summary>T-0321 P6: the served half of the per-channel path counters.</summary>
    private static void CountServed(HttpListenerContext context, long started)
    {
        try
        {
            bool fromNode = context.Request.Headers[ClusterProtocol.ClusterNet.NodeHeader] != null;
            long bytes =
                Math.Max(0, context.Request.ContentLength64)
                + Math.Max(0, context.Response.ContentLength64);
            ClusterProtocol.TransportCounters.Count(
                ClusterProtocol.ClusterNet.ChannelOf(
                    false,
                    fromNode,
                    context.Request.Url.AbsolutePath,
                    context.Request.HttpMethod
                ),
                incoming: true,
                ClusterProtocol.TransportCounters.PathTo(
                    context.Request.RemoteEndPoint?.Address.ToString()
                ),
                bytes,
                Stopwatch.GetElapsedTime(started)
            );
        }
        catch (Exception) { }
    }

    private static bool Authorized(HttpListenerContext context)
    {
        string value = context.Request.Headers["Authorization"] ?? string.Empty;
        const string prefix = "Bearer ";
        if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        byte[] supplied = SHA256.HashData(Encoding.UTF8.GetBytes(value.Substring(prefix.Length)));
        return CryptographicOperations.FixedTimeEquals(supplied, m_adminTokenHash);
    }

    /// <summary>
    /// SE-2860: answers a request once the game thread did its work, without a thread waiting for it. A fight sends tens
    /// of weapon requests a frame, and <see cref="Invoke"/> on the one listener thread serves one a frame while every
    /// other control request queues. The work is queued before this returns, so requests keep their order.
    /// Null work: nothing was done and nothing will be, 503.
    /// </summary>
    private static async void AnswerLater<T>(HttpListenerContext context, Task<T> work)
    {
        int status = 200;
        string contentType = "application/json";
        string text;
        try
        {
            if (work == null)
                (status, contentType, text) = (503, "text/plain", "too many requests are waiting");
            else
                text = JsonSerializer.Serialize(await work.ConfigureAwait(false));
        }
        catch (Exception e)
        {
            Log("ERROR: " + context.Request.Url?.AbsolutePath + " failed: " + e);
            (status, contentType, text) = (500, "text/plain", e.GetType().Name + ": " + e.Message);
        }
        try
        {
            Write(context, status, contentType, Encoding.UTF8.GetBytes(text));
        }
        catch (Exception)
        {
            // The caller gave up on its request.
        }
    }

    /// <summary>As <see cref="Invoke"/>, without a thread that waits and without its time limit: everything queued by
    /// the next frame runs in that frame, in the order of the calls.</summary>
    internal static Task<T> InvokeAsync<T>(Func<T> action)
    {
        if (MySandboxGame.Static == null)
            throw new InvalidOperationException("Game is not running");
        TaskCompletionSource<T> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Increment(ref WaitForTargetFrameRateSeams.PendingControlCalls);
        MySandboxGame.Static.Invoke(
            () =>
            {
                Interlocked.Decrement(ref WaitForTargetFrameRateSeams.PendingControlCalls);
                try
                {
                    done.SetResult(action());
                }
                catch (Exception e)
                {
                    done.SetException(e);
                }
            },
            "ClusterPlugin control request"
        );
        return done.Task;
    }

    internal static T Invoke<T>(Func<T> action)
    {
        if (MySandboxGame.Static == null)
        {
            throw new InvalidOperationException("Game is not running");
        }

        using ManualResetEventSlim done = new ManualResetEventSlim();
        T result = default;
        Exception error = null;
        // T-0336: a dormant spare runs 4 frames a second, so a request with several game-thread calls took
        // seconds on the one listener thread and every other request queued behind it. While a call is
        // pending the loop runs at its normal rate (WaitForTargetFrameRatePatch); dormancy itself stays.
        Interlocked.Increment(ref WaitForTargetFrameRateSeams.PendingControlCalls);
        try
        {
            MySandboxGame.Static.Invoke(
                delegate
                {
                    try
                    {
                        result = action();
                    }
                    catch (Exception e)
                    {
                        error = e;
                    }
                    finally
                    {
                        done.Set();
                    }
                },
                "ClusterPlugin control request"
            );
            if (!done.Wait(TimeSpan.FromSeconds(30)))
            {
                throw new TimeoutException("Timed out waiting for the game thread");
            }
        }
        finally
        {
            Interlocked.Decrement(ref WaitForTargetFrameRateSeams.PendingControlCalls);
        }
        if (error != null)
        {
            // Name the real failure in the FIRST line: the gateway logs DirectGateway's
            // FirstLine(body), and e.ToString() puts the inner exception on line 2, so six
            // aborted handovers on w22 2026-08-21 07:12 (partitions 486 and 513) recorded
            // nothing but "Game-thread cluster operation failed" and the node-side detail
            // was lost with the rotated stdout. The inner exception stays attached.
            throw new InvalidOperationException(
                "Game-thread cluster operation failed: "
                    + error.GetType().Name
                    + ": "
                    + error.Message,
                error
            );
        }
        return result;
    }

    private static void Log(string message)
    {
        // The control listener binds before MyLog.Default exists; those lines (e.g. T-0324's TCP_NODELAY result)
        // were dropped silently. Fall back to stdout, which the launcher captures in <node>.log.
        string line = "[ClusterPlugin] " + SecretRedactor.Redact(message);
        if (MyLog.Default != null)
            MyLog.Default.WriteLineAndConsole(line);
        else
            Console.WriteLine(line);
    }

    private static void WriteText(HttpListenerContext context, int status, string text)
    {
        Write(context, status, "text/plain", System.Text.Encoding.UTF8.GetBytes(text));
    }

    /// <summary>
    /// Moves a character by position, the way /cluster/teleport and !lobby do; game thread. Returns the seat it left, 0
    /// for none. T-0060: a seated character moved by position alone leaves the cockpit's m_pilot pointing at it. The
    /// far-away character then goes to the destination's node, while the cockpit here keeps saving it as its Pilot - one character id seated in two grids on two nodes
    /// (Pilot-029, w29), which the handover validator rejects (T-0051). Leave the seat the way the game does first.
    /// </summary>
    internal static long MoveCharacter(MyCharacter character, Vector3D position)
    {
        long unseatedFrom = 0;
        if (character.UsingEntity is MyShipController seat)
        {
            unseatedFrom = seat.EntityId;
            if (seat is MyCockpit cockpit)
                cockpit.RemovePilot();
            if (character.UsingEntity == seat)
                character.UsingEntity = null;
        }
        if (character.IsOnLadder)
            character.GetOffLadder();
        character.PositionComp.SetPosition(position);
        if (character.Physics != null)
        {
            character.Physics.LinearVelocity = Vector3.Zero;
            character.Physics.AngularVelocity = Vector3.Zero;
        }
        return unseatedFrom;
    }

    private static void Write(
        HttpListenerContext context,
        int status,
        string contentType,
        byte[] body
    )
    {
        TestLinkDelay.BeforeResponse(body.Length);
        context.Response.StatusCode = status;
        context.Response.ContentType = contentType;
        context.Response.ContentLength64 = body.Length;
        context.Response.OutputStream.Write(body, 0, body.Length);
        context.Response.Close();
    }

    /// <summary>T-0265 test trigger body (game thread): see the /test/character-item route.</summary>
    private static object TestCharacterItem(ulong client, string subtype, int amount)
    {
        MyPlayer player =
            MySession.Static.Players.GetPlayerById(new MyPlayer.PlayerId(client, 0))
            ?? throw new InvalidOperationException("No player " + client + " on this node");
        MyCharacter character =
            player.Character
            ?? throw new InvalidOperationException("Player " + client + " has no character here");
        MyInventory inventory =
            character.GetInventory()
            ?? throw new InvalidOperationException("Character has no inventory");
        var id = new MyDefinitionId(typeof(MyObjectBuilder_PhysicalGunObject), subtype);
        if (amount > 0)
        {
            var item = (MyObjectBuilder_PhysicalGunObject)
                MyObjectBuilderSerializerKeen.CreateNewObject(id);
            if (!inventory.CanItemsBeAdded(1, id))
                throw new InvalidOperationException("Inventory cannot take " + subtype);
            inventory.AddItems(1, item);
        }
        else
        {
            var held = inventory.GetItems().FirstOrDefault(x => x.Content.GetId() == id);
            if (held.Content == null)
                throw new InvalidOperationException("No " + subtype + " in the inventory");
            inventory.RemoveItems(held.ItemId, 1);
        }
        string[] items = inventory
            .GetItems()
            .Select(x => x.Content.GetId().SubtypeName + "x" + x.Amount)
            .ToArray();
        Console.WriteLine(
            $"[ClusterPlugin] test character_item client={client} subtype={subtype} amount={amount} items=[{string.Join(",", items)}]"
        );
        return new
        {
            client,
            subtype,
            amount,
            character = character.EntityId,
            items,
        };
    }
}
