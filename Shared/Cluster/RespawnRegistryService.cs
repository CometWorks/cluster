using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Sandbox;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using SpaceEngineers.Game.Entities.Blocks;
using SpaceEngineers.Game.GUI;
using SpaceEngineers.Game.World;
using VRage.Game;
using VRage.Game.Components;
using VRage.Network;
using VRageMath;

namespace ClusterPlugin;

public static class RespawnRegistryService
{
    private const string Subsystem = "respawns";

    // SE-1869: the offline partitions' points go out on their own subsystem, only when they change. Republishing all of
    // them with every change of a live point was 94% of each 357 KB `respawns` snapshot on the live cluster.
    private const string OfflineSubsystem = "respawns-offline";
    private static readonly object Sync = new object();
    private static readonly HttpClient Gateway = ClusterHttp.Client(TimeSpan.FromSeconds(30));
    private static readonly Dictionary<string, Report> Reports = new Dictionary<string, Report>(
        StringComparer.Ordinal
    );
    private static readonly Dictionary<
        Guid,
        (ClusterRespawnExecution Request, ClusterRespawnExecutionResult Result)
    > Executions = new();
    private static readonly Queue<Guid> ExecutionOrder = new();
    private static readonly HashSet<Guid> AdoptedOperations = new();
    private static readonly HashSet<Guid> InvokedOperations = new();
    private static readonly string Node =
        Environment.GetEnvironmentVariable("CLUSTER_NODE_ID") ?? string.Empty;

    // m_points is what every reader sees: the offline points overlaid with the live ones, live winning per respawn entity.
    private static ClusterRespawnPoint[] m_points = Array.Empty<ClusterRespawnPoint>();
    private static ClusterRespawnPoint[] m_live = Array.Empty<ClusterRespawnPoint>();
    private static ClusterRespawnPoint[] m_offline = Array.Empty<ClusterRespawnPoint>();
    private static string m_snapshot = RespawnRegistryCodec.Write(
        Array.Empty<ClusterRespawnPoint>()
    );
    private static string m_offlineSnapshot = RespawnRegistryCodec.Write(
        Array.Empty<ClusterRespawnPoint>()
    );
    private static HashSet<long> m_publishedOfflineIds = new HashSet<long>();
    private static ClusterRespawnPoint[] m_testOfflinePoints = Array.Empty<ClusterRespawnPoint>();

    // SE-1865: the last published snapshot with positions and oxygen levels left out, and when a change of only those may go out.
    private static string m_publishedShape;
    private static double m_nextMotionPublish;
    private static PartitionManager m_partitions;
    private static PartitionPersistence m_persistence;
    private static double m_nextReport;
    private static int m_testDelayMilliseconds;
    private static int m_testHeldCount;
    private static readonly List<PendingRespawn> m_pendingRespawns = new();
    private static double m_nextPendingAttempt;
    private static int m_pendingAttemptInFlight;

    // Same-point re-arbitration stays free (idempotent retries); a different point for the same
    // identity inside 10s is refused - two transactions racing toward two medbays. Game thread only.
    private static readonly RespawnArbitrationWindow m_arbitrationWindow =
        new RespawnArbitrationWindow(10000);

    // SE-1150: repaired or dropped points are logged once, not on every report. m_receivedProblems under Sync.
    private static readonly RespawnProblemLog m_capturedProblems = new RespawnProblemLog();
    private static readonly RespawnProblemLog m_receivedProblems = new RespawnProblemLog();
    private static ClusterRespawnPoint[] m_testRawPoints = Array.Empty<ClusterRespawnPoint>();
    private static double m_testRawPointsUntil;
    private static bool m_testRawPointsMoving;
    private const double PendingRetryIntervalMilliseconds = 5000;
    private const double PendingDeadlineMilliseconds = 300000;

    // SE-2911: a pending respawn the World Authority keeps refusing ("Respawn point is unavailable", "not working", ...)
    // is given up after respawns.refusalGraceSeconds; one waiting for its unit to come to this node after
    // respawns.unitWaitSeconds. Either way the player is shown the respawn screen again to pick another point: the stock
    // screen never recovers from a respawn that never comes. The grace covers a room between an offline load and its
    // first report.
    private const double UnitRetryMilliseconds = 1000;
    private static readonly Dictionary<Guid, double> m_refusedSince = new();
    private static readonly Dictionary<Guid, double> m_unitWaitSince = new();

    // SE-1124: clients whose switch failed after this node emptied their view, waiting to be taken in again.
    private static readonly List<Restore> m_restores = new();
    private const double RestoreDeadlineMilliseconds = 20000;

    // A medbay respawn whose switch failed this often is answered as refused instead of retried.
    private const int MaxSwitchFailures = 3;

    public static IReadOnlyList<ClusterRespawnPoint> Points
    {
        get
        {
            lock (Sync)
                return m_points.ToArray();
        }
    }

    internal static void Install(PartitionManager partitions, PartitionPersistence persistence)
    {
        m_partitions = partitions ?? throw new ArgumentNullException(nameof(partitions));
        m_persistence = persistence ?? throw new ArgumentNullException(nameof(persistence));
        ClusterRuntime.AuthorizeRegistryClient(Gateway);
        UnitRespawns.Install();
        CharacterUnits.Install();
        MyGuiScreenMedicalsSeams.ClusterAppendRespawnPoints = AppendRemoteRespawnPoints;
        GlobalStateChannel.RegisterAuthorityHandler(Subsystem, ReceiveReport);
        GlobalStateChannel.RegisterCommandHandler(Subsystem, HandleCommand);
        GlobalStateChannel.RegisterReplicaHandler(Subsystem, ApplySnapshot);
        GlobalStateChannel.RegisterSnapshot(Subsystem, Snapshot, ApplySnapshot);
        GlobalStateChannel.RegisterReplicaHandler(OfflineSubsystem, ApplyOfflineSnapshot);
        GlobalStateChannel.RegisterSnapshot(
            OfflineSubsystem,
            OfflineSnapshot,
            ApplyOfflineSnapshot
        );
    }

    public static void AppendRemoteRespawnPoints(
        ulong userId,
        long identityId,
        List<MySpaceRespawnComponent.MyRespawnPointInfo> respawns
    )
    {
        if (!ClusterRuntime.IsClustered || ClusterRuntime.IsWorldAuthority || respawns == null)
            return;
        bool admin =
            MySession.Static.RemoteAdminSettings.TryGetValue(userId, out AdminSettingsEnum settings)
            && (settings & AdminSettingsEnum.UseTerminals) != 0;
        long lobbyGrid = AdminSafeZones.LobbyRespawnGrid;
        foreach (ClusterRespawnPoint point in Points)
        {
            if (
                point.Origin == Node
                || point.GridEntityId == lobbyGrid
                || !point.Working
                || !point.SpawnWithoutOxygen && point.OxygenLevel <= 0f
                || !admin
                    && !point.SetFactionToSpawnee
                    && !MyIDModule
                        .GetRelationPlayerBlock(
                            point.OwnerIdentityId,
                            identityId,
                            (MyOwnershipShareModeEnum)point.ShareMode
                        )
                        .IsFriendly()
                || respawns.Any(x => x.MedicalRoomId == point.RespawnEntityId)
            )
                continue;
            var position = new Vector3D(point.X, point.Y, point.Z);
            respawns.Add(
                new MySpaceRespawnComponent.MyRespawnPointInfo
                {
                    MedicalRoomId = point.RespawnEntityId,
                    MedicalRoomGridId = point.GridEntityId,
                    MedicalRoomName = point.Name,
                    OxygenLevel = point.OxygenLevel,
                    OwnerId = point.OwnerIdentityId,
                    PrefferedCameraPosition = position + new Vector3D(20),
                    MedicalRoomPosition = position,
                    MedicalRoomUp = Vector3D.Up,
                    MedicalRoomVelocity = Vector3.Zero,
                }
            );
        }
    }

    // Requests vanilla answers on this node, without arbitrating a medical room. The medical screen's planet entries
    // send the planet's entity id with no ship, and NewIdentity only once the identity has done its first spawn. A
    // planet is not a medical room, so arbitration would never find it and the request would sit pending until its
    // deadline; vanilla instead picks the planet's respawn ship and lands it there.
    internal static bool SpawnsLocally(
        MyPlayerCollection.RespawnMsg msg,
        Func<long, bool> isPlanet
    ) => msg.NewIdentity || msg.RespawnEntityId <= 0 || isPlanet(msg.RespawnEntityId);

    /// <summary>SE-2193: set while this node runs a respawn it already routed, so the request is not routed again.</summary>
    [ThreadStatic]
    private static bool m_routed;

    private static void RunRouted(Action respawn)
    {
        m_routed = true;
        try
        {
            respawn();
        }
        finally
        {
            m_routed = false;
        }
    }

    public static bool RouteExactRespawn(MyPlayerCollection.RespawnMsg msg)
    {
        if (!ClusterRuntime.IsClustered || ClusterRuntime.IsWorldAuthority || m_routed)
            return true;
        // Pod respawns legitimately carry NewIdentity (vanilla sets it from FirstSpawnDone), so the
        // ship check comes first; the identity recreation runs on the executing node through the
        // same seams the local pod spawn uses.
        if (!string.IsNullOrEmpty(msg.RespawnShipId))
            return RoutePodSpawn(msg);
        ulong userId = MyEventContext.Current.Sender.Value;
        if (RejectLobbyRespawn(userId, msg.PlayerSerialId, msg.RespawnEntityId))
            return false;
        if (SpawnsLocally(msg, id => MyEntities.GetEntityById(id) is MyPlanet))
            return true;
        // SE-2911: a medical room of a unit this node simulates. It is in no partition, so vanilla answers it here.
        if (UnitRespawns.SimulatedUnitOf(msg.RespawnEntityId) != 0)
            return true;
        bool remote = false;
        Guid operationId = Guid.NewGuid();
        // SE-2193: the arbitration is a World Authority round trip. The request goes to the pending queue at once, whose
        // worker arbitrates and completes it like a respawn whose first arbitration failed; the client keeps its spinner.
        if (WaOutbox.Enabled)
        {
            if (
                MySession
                    .Static?.Players.GetPlayerById(
                        new MyPlayer.PlayerId(userId, msg.PlayerSerialId)
                    )
                    ?.Identity == null
            )
                return true;
            QueuePendingRespawn(operationId, userId, msg);
            lock (Sync)
                m_nextPendingAttempt = 0;
            return false;
        }
        try
        {
            var playerId = new MyPlayer.PlayerId(userId, msg.PlayerSerialId);
            MyPlayer player = MySession.Static?.Players.GetPlayerById(playerId);
            if (player?.Identity == null)
                return true;
            ClusterRespawnDecision decision = Arbitrate(
                new ClusterRespawnRequest(
                    userId,
                    msg.PlayerSerialId,
                    player.Identity.IdentityId,
                    msg.RespawnEntityId
                ),
                operationId
            );
            Console.WriteLine(
                $"[ClusterPlugin] respawn route operation={operationId:D} target={decision.Origin} partition={decision.PartitionId} generation={decision.Generation}"
            );
            if (decision.Origin == Node)
                return true;
            if (UnitRespawns.IsUnitOrigin(decision.Origin))
            {
                // SE-2911: the unit is elsewhere or offline. The pending retry summons it and respawns once it is here.
                QueuePendingRespawn(operationId, userId, msg);
                lock (Sync)
                    m_nextPendingAttempt = 0;
                return false;
            }
            if (OfflinePartitionService.IsOfflineOrigin(decision.Origin))
            {
                // T-0193 spawn trigger: the medical room is in an offline partition. Load it onto this node
                // and hold the request pending - the client keeps its spinner, and the retry re-arbitrates
                // once the loaded partition reports the room live, which routes it like any other respawn.
                OfflinePartitionService.RequestLoad(decision.PartitionId, Node, "spawn");
                QueuePendingRespawn(operationId, userId, msg);
                Console.WriteLine(
                    $"[ClusterPlugin] respawn operation={operationId:D} waits for offline partition {decision.PartitionId} to load"
                );
                return false;
            }
            // T-0350: the switch is a 30 s registry request on the game thread, made after the client's view is
            // detached. While the registry is unreachable fail BEFORE the dispatch: the request stays pending
            // (below) and completes once the registry answers, instead of the wait and the disconnect.
            if (ClusterRuntime.RegistryUnreachable)
                throw new InvalidOperationException(
                    "Registry unreachable: respawn switch not attempted"
                );
            remote = true;
            FinishRemoteRespawn(
                operationId,
                userId,
                msg.PlayerSerialId,
                player.Identity.IdentityId,
                decision,
                msg.JoinGame,
                msg.ModelName,
                msg.Color.PackedValue
            );
            return false;
        }
        catch (Exception exception)
        {
            // Post-dispatch failures already disconnected the client inside FinishRemoteRespawn; the message
            // stays consumed. A PRE-dispatch failure (the arbitration could not run - a World Authority outage)
            // must not fall through to the vanilla refusal: the stock medical screen never recovers from a
            // refused medbay respawn (m_respawning is never reset), so this node keeps the request pending and
            // completes it itself once arbitration works again. Nothing was spawned and nothing was detached,
            // so the retry is safe and the client just keeps waiting on its spinner until the spawn arrives.
            if (remote)
                return false;
            Console.WriteLine(
                "[ClusterPlugin] remote respawn failed: " + SecretRedactor.Redact(exception.Message)
            );
            QueuePendingRespawn(operationId, userId, msg);
            return false;
        }
    }

    private static bool RejectLobbyRespawn(ulong user, int serial, long entity)
    {
        long lobby = AdminSafeZones.LobbyRespawnGrid;
        if (lobby == 0 || entity <= 0)
            return false;
        bool targetsLobby = MyEntities.TryGetEntityById(entity, out MyCubeBlock block)
            ? block.CubeGrid?.EntityId == lobby
            : Points.Any(point => point.RespawnEntityId == entity && point.GridEntityId == lobby);
        if (!targetsLobby)
            return false;

        // A stale picker can still have the old station selected. Replace it with a fresh picker.
        var player = MySession.Static?.Players.GetPlayerById(new MyPlayer.PlayerId(user, serial));
        if (
            serial == 0
            && MyPlayerCollectionPatch.AccessLobbyFor(user) == null
            && player?.Identity != null
            && player.Character is not { IsDead: false }
            && !player.SavedCharacters.Any(saved => !saved.IsDead)
        )
        {
            MyMultiplayer.RaiseStaticEvent(
                (IMyEventOwner s) => MyVisualScriptLogicProvider.CloseRespawnScreen,
                new EndpointId(user)
            );
            AdminSafeZones.ShowRespawnPicker(user);
        }
        return true;
    }

    /// <summary>
    /// WA-6 pod placement: a respawn-ship spawn creates its own fresh partition, so the WA-arbitrated
    /// choice is WHERE it executes - the gateway names the least-loaded node. Same node (or any
    /// pre-dispatch failure): fall back to the vanilla local spawn, which a pod always supports.
    /// </summary>
    private static bool RoutePodSpawn(MyPlayerCollection.RespawnMsg msg)
    {
        bool remote = false;
        ulong userId = MyEventContext.Current.Sender.Value;
        Guid operationId = Guid.NewGuid();
        if (WaOutbox.Enabled)
            return RoutePodSpawnAsync(msg, userId, operationId);
        try
        {
            var playerId = new MyPlayer.PlayerId(userId, msg.PlayerSerialId);
            MyPlayer player = MySession.Static?.Players.GetPlayerById(playerId);
            if (player?.Identity == null)
                return true;
            // T-0350: no placement request (30 s, game thread) while the registry is unreachable: the pod spawns locally.
            if (ClusterRuntime.RegistryUnreachable)
                throw new InvalidOperationException(
                    "Registry unreachable: pod placement not asked"
                );
            string payload = Gateway
                .GetStringAsync(
                    Environment.GetEnvironmentVariable("CLUSTER_GATEWAY_REGISTRY")?.TrimEnd('/')
                        + "/registry/pod-placement"
                )
                .GetAwaiter()
                .GetResult();
            PodPlacement placement = JsonSerializer.Deserialize<PodPlacement>(
                payload,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true }
            );
            if (string.IsNullOrEmpty(placement?.Node) || placement.Node == Node)
                return true;
            // Lost while the placement was in flight: the switch would wait on it next.
            if (ClusterRuntime.RegistryUnreachable)
                throw new InvalidOperationException(
                    "Registry unreachable: respawn switch not attempted"
                );
            Console.WriteLine(
                $"[ClusterPlugin] pod route operation={operationId:D} target={placement.Node} ship={msg.RespawnShipId}"
            );
            remote = true;
            FinishRemoteRespawn(
                operationId,
                userId,
                msg.PlayerSerialId,
                player.Identity.IdentityId,
                new ClusterRespawnDecision(0, 0, placement.Node, 0, 0),
                msg.JoinGame,
                msg.ModelName,
                msg.Color.PackedValue,
                msg.RespawnShipId,
                msg.NewIdentity
            );
            return false;
        }
        catch (Exception exception)
        {
            // Post-dispatch failures already disconnected the client inside FinishRemoteRespawn; the
            // message stays consumed. Pre-dispatch failures spawn the pod locally like vanilla would.
            if (remote)
                return false;
            ClusterRuntime.NoteRegistryFailure(exception); // T-0350: the placement request got no answer
            Console.WriteLine(
                "[ClusterPlugin] pod route failed, spawning locally: "
                    + SecretRedactor.Redact(exception.Message)
            );
            return true;
        }
    }

    /// <summary>
    /// SE-2193: the pod placement asked on a worker. The answer comes back to the game thread, which spawns the pod here
    /// (the same node, or no answer) or switches the client to the named node.
    /// </summary>
    private static bool RoutePodSpawnAsync(
        MyPlayerCollection.RespawnMsg msg,
        ulong userId,
        Guid operationId
    )
    {
        MyPlayer player = MySession.Static?.Players.GetPlayerById(
            new MyPlayer.PlayerId(userId, msg.PlayerSerialId)
        );
        if (player?.Identity == null || ClusterRuntime.RegistryUnreachable)
            return true;
        long identityId = player.Identity.IdentityId;
        string registry = Environment
            .GetEnvironmentVariable("CLUSTER_GATEWAY_REGISTRY")
            ?.TrimEnd('/');
        Task.Run(async () =>
        {
            string target = null;
            try
            {
                PodPlacement placement = JsonSerializer.Deserialize<PodPlacement>(
                    await Gateway
                        .GetStringAsync(registry + "/registry/pod-placement")
                        .ConfigureAwait(false),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true }
                );
                target = placement?.Node;
            }
            catch (Exception exception)
            {
                ClusterRuntime.NoteRegistryFailure(exception);
                Console.WriteLine(
                    "[ClusterPlugin] pod route failed, spawning locally: "
                        + SecretRedactor.Redact(exception.Message)
                );
            }
            MySandboxGame.Static?.Invoke(
                () =>
                {
                    try
                    {
                        if (
                            string.IsNullOrEmpty(target)
                            || target == Node
                            || ClusterRuntime.RegistryUnreachable
                        )
                        {
                            using (
                                MyEventContext.Set(
                                    new EndpointId(userId),
                                    null,
                                    isInvokedLocally: false
                                )
                            )
                                RunRouted(() =>
                                    MyPlayerCollection.OnRespawnRequest(
                                        msg.JoinGame,
                                        msg.NewIdentity,
                                        msg.RespawnEntityId,
                                        msg.RespawnShipId,
                                        null,
                                        null,
                                        null,
                                        null,
                                        realPlayer: true,
                                        msg.PlayerSerialId,
                                        msg.ModelName,
                                        msg.Color
                                    )
                                );
                            return;
                        }
                        Console.WriteLine(
                            $"[ClusterPlugin] pod route operation={operationId:D} target={target} ship={msg.RespawnShipId}"
                        );
                        FinishRemoteRespawn(
                            operationId,
                            userId,
                            msg.PlayerSerialId,
                            identityId,
                            new ClusterRespawnDecision(0, 0, target, 0, 0),
                            msg.JoinGame,
                            msg.ModelName,
                            msg.Color.PackedValue,
                            msg.RespawnShipId,
                            msg.NewIdentity
                        );
                    }
                    catch (Exception exception)
                    {
                        Console.WriteLine(
                            "[ClusterPlugin] pod route completion failed: "
                                + SecretRedactor.Redact(exception.Message)
                        );
                    }
                },
                "ClusterPlugin pod route"
            );
        });
        return false;
    }

    private sealed record PodPlacement(string Node);

    private static void FinishRemoteRespawn(
        Guid operationId,
        ulong userId,
        int serialId,
        long identityId,
        ClusterRespawnDecision decision,
        bool joinGame,
        string modelName,
        uint packedColor,
        string respawnShipId = null,
        bool newIdentity = false,
        int failures = 0
    )
    {
        string clientState = null;
        try
        {
            // The client keeps its loaded world across the backend switch, so the destination node has to adopt its
            // replication view instead of replaying a join. Everything this node streamed belongs to this node, so the
            // view is emptied here and the destination re-streams its own copy plus the newly respawned character.
            clientState = ClusterControlServer.DetachClientView(userId);
            var request = new ClusterRespawnExecution(
                operationId,
                userId,
                serialId,
                identityId,
                decision.RespawnEntityId,
                decision.GridEntityId,
                decision.Origin,
                decision.PartitionId,
                decision.Generation,
                joinGame,
                modelName,
                packedColor,
                clientState,
                respawnShipId,
                newIdentity
            );
            if (WaOutbox.Enabled)
            {
                // SE-2193: the detach above ran on the game thread; the Gateway switch runs on a worker.
                string detached = clientState;
                Task.Run(() =>
                {
                    try
                    {
                        Switch(request, operationId);
                    }
                    catch (Exception exception)
                    {
                        SwitchFailed(
                            exception,
                            operationId,
                            userId,
                            serialId,
                            identityId,
                            decision,
                            joinGame,
                            modelName,
                            packedColor,
                            respawnShipId,
                            failures,
                            detached
                        );
                    }
                });
                return;
            }
            Switch(request, operationId);
        }
        catch (Exception exception)
        {
            SwitchFailed(
                exception,
                operationId,
                userId,
                serialId,
                identityId,
                decision,
                joinGame,
                modelName,
                packedColor,
                respawnShipId,
                failures,
                clientState
            );
            throw;
        }
    }

    private static void Switch(ClusterRespawnExecution request, Guid operationId)
    {
        ClusterRespawnExecutionResult result = PostSwitch(request);
        Console.WriteLine(
            $"[ClusterPlugin] respawn route operation={operationId:D} success={result.Success} ready={result.Ready} controlled={result.ControlledEntityId}"
        );
    }

    private static void SwitchFailed(
        Exception exception,
        Guid operationId,
        ulong userId,
        int serialId,
        long identityId,
        ClusterRespawnDecision decision,
        bool joinGame,
        string modelName,
        uint packedColor,
        string respawnShipId,
        int failures,
        string clientState
    )
    {
        {
            Console.WriteLine(
                "[ClusterPlugin] remote respawn failed: " + SecretRedactor.Redact(exception.Message)
            );
            // The client's view was already emptied here. It comes back here (the Gateway rolls the switch back), so
            // this node takes it in again; a medbay respawn is then retried from the pending queue.
            if (clientState != null)
                RestoreClient(
                    new Restore(
                        operationId,
                        userId,
                        serialId,
                        identityId,
                        clientState,
                        ClusterRuntime.LocalMilliseconds + RestoreDeadlineMilliseconds,
                        string.IsNullOrEmpty(respawnShipId)
                            ? new PendingRespawn(
                                operationId,
                                userId,
                                serialId,
                                decision.RespawnEntityId,
                                joinGame,
                                modelName,
                                packedColor,
                                ClusterRuntime.LocalMilliseconds + PendingDeadlineMilliseconds,
                                failures + 1
                            )
                            : null,
                        !string.IsNullOrEmpty(respawnShipId)
                    )
                );
        }
    }

    /// <summary>
    /// SE1-0122: moves a dead client to the node holding the spawn point it previews, so that node streams it the
    /// grid (see RemotePullService.Preview). The same Gateway switch as a cross-node respawn, minus the respawn: the
    /// client keeps its loaded world, this node hands its emptied view over, and the medbay's node adopts it,
    /// creates the player and replays the preview request. The client's later respawn at that medbay is then a
    /// local one. Never blocks the game thread: the checks and the detach run there, the switch on a worker.
    /// </summary>
    internal static void SwitchForPreview(
        ulong userId,
        long medicalRoomId,
        ClusterRespawnPoint point
    )
    {
        MySandboxGame.Static?.Invoke(
            () =>
            {
                Guid operationId = Guid.NewGuid();
                string clientState = null;
                long identityId = 0;
                ClusterRespawnExecution request;
                try
                {
                    MyPlayer player = MySession.Static?.Players.GetPlayerById(
                        new MyPlayer.PlayerId(userId, 0)
                    );
                    // #1287: "client-detached" - a cross-node respawn already detached the view and is switching the client
                    // away; it stays connected here until the Gateway moves it, so HasClient alone still says yes.
                    string refusal =
                        player?.Identity == null ? "no-player"
                        : player.Character is { IsDead: false } ? "alive"
                        : !ReplicationServerPatch.HasClient(userId) ? "client-absent"
                        : !ReplicationServerPatch.IsClientReady(userId) ? "client-detached"
                        : MyEntities.EntityExists(point.GridEntityId) ? "grid-local"
                        : HasPendingRespawn(userId) ? "respawn-pending"
                        : ClusterRuntime.RegistryUnreachable ? "registry-unreachable"
                        : ClusterSeams.HoldPreviewSwitch?.Invoke(userId) == true ? "bench"
                        : null;
                    if (refusal != null)
                    {
                        Console.WriteLine(
                            $"[ClusterPlugin] spawn preview switch operation={operationId:D} user={userId} skipped={refusal}"
                        );
                        return;
                    }
                    identityId = player.Identity.IdentityId;
                    clientState = ClusterControlServer.DetachClientView(userId);
                    request = new ClusterRespawnExecution(
                        operationId,
                        userId,
                        0,
                        identityId,
                        medicalRoomId,
                        point.GridEntityId,
                        point.Origin,
                        point.PartitionId,
                        point.Generation,
                        false,
                        null,
                        0,
                        clientState,
                        Preview: true
                    );
                }
                catch (Exception exception)
                {
                    // #1287: an exception out of a game-thread Invoke ends the game loop, and the node quit with every client on it.
                    Console.WriteLine(
                        $"[ClusterPlugin] spawn preview switch operation={operationId:D} user={userId} failed before the switch: "
                            + SecretRedactor.Redact(exception.Message)
                    );
                    if (clientState != null)
                        RestoreClient(PreviewRestore(operationId, userId, identityId, clientState));
                    return;
                }
                Console.WriteLine(
                    $"[ClusterPlugin] spawn preview switch operation={operationId:D} user={userId} target={point.Origin} partition={point.PartitionId}"
                );
                Task.Run(() =>
                {
                    try
                    {
                        ClusterSeams.BeforeSwitchPost?.Invoke(request);
                        ClusterRespawnExecutionResult result = PostSwitch(request);
                        Console.WriteLine(
                            $"[ClusterPlugin] spawn preview switch operation={operationId:D} success={result.Success}"
                        );
                    }
                    catch (Exception exception)
                    {
                        // SE-1124: the Gateway rolled the client back here. It is still in its world on the medical screen, so
                        // this node takes it in again; disconnecting it stranded a Steam client "Paused".
                        Console.WriteLine(
                            $"[ClusterPlugin] spawn preview switch operation={operationId:D} failed: "
                                + SecretRedactor.Redact(exception.Message)
                        );
                        RestoreClient(PreviewRestore(operationId, userId, identityId, clientState));
                    }
                });
            },
            "ClusterPlugin spawn preview switch"
        );
    }

    private static Restore PreviewRestore(
        Guid operationId,
        ulong userId,
        long identityId,
        string clientState
    ) =>
        new Restore(
            operationId,
            userId,
            0,
            identityId,
            clientState,
            ClusterRuntime.LocalMilliseconds + RestoreDeadlineMilliseconds,
            null,
            false
        );

    private static void RestoreClient(Restore restore)
    {
        lock (Sync)
            m_restores.Add(restore);
        Console.WriteLine(
            $"[ClusterPlugin] spawn switch restore queued operation={restore.OperationId:D} user={restore.UserId}"
        );
    }

    /// <summary>
    /// SE-1124: takes a client back whose switch failed after this node emptied its view. The client never left its world
    /// and sends no join, so the DisconnectClient this replaced stranded a Steam client: the Gateway re-opened its session
    /// to this node, which then waited for a join forever, and the client paused itself after 5 s without server time
    /// (octahedron-test 2026-11-05). The client comes back on the link it never left (a refusal before the Gateway switched
    /// the backend) or on the Gateway's rollback attach; either way its view here is empty and not ready, and it gets the
    /// same adoption a switch target gives it. Game thread.
    /// </summary>
    private static void RestoreClients()
    {
        Restore[] due;
        lock (Sync)
        {
            if (m_restores.Count == 0)
                return;
            due = m_restores.ToArray();
        }
        foreach (Restore restore in due)
        {
            string notReady;
            try
            {
                if (ClusterSeams.RestoreFault?.Invoke(restore.OperationId) is { } fault)
                    throw new InvalidOperationException(fault);
                bool ready = ReplicationServerPatch.IsClientReady(restore.UserId);
                // The planet sectors went with the view; adoption needs an empty sector set.
                if (!ready)
                    ReplicationServerPatch.StateFor(restore.UserId)?.KnownSectors.Clear();
                notReady = AdoptSwitchedClient(
                    restore.OperationId,
                    restore.UserId,
                    restore.SerialId,
                    restore.IdentityId,
                    ready ? null : restore.ClientState,
                    out _,
                    ownBindings: true
                );
            }
            catch (Exception exception)
            {
                notReady = "failed: " + SecretRedactor.Redact(exception.Message);
            }
            if (
                notReady != null
                && !notReady.StartsWith("failed", StringComparison.Ordinal)
                && ClusterRuntime.LocalMilliseconds < restore.Deadline
            )
                continue;
            lock (Sync)
                m_restores.Remove(restore);
            // SE-1199: either way the client asks for the preview again, back here or after its rejoin, and the 10 s demand
            // cooldown of the failed request silently dropped the rejoined client's first one, which its screen never repeats.
            RemotePullService.ForgetDemands(restore.UserId);
            if (notReady != null)
            {
                // Last resort: a client this node cannot take in rejoins.
                Console.WriteLine(
                    $"[ClusterPlugin] spawn switch restore abandoned operation={restore.OperationId:D} user={restore.UserId} reason={notReady}"
                );
                if (ReplicationServerPatch.HasClient(restore.UserId))
                    ReconnectThroughGateway(restore.UserId, "spawn-switch-restore-failed");
                continue;
            }
            Console.WriteLine(
                $"[ClusterPlugin] spawn switch restored operation={restore.OperationId:D} user={restore.UserId}"
                    + (
                        restore.Retry != null ? $" failures={restore.Retry.Failures}"
                        : restore.Pod ? " pod"
                        : " preview"
                    )
            );
            if (restore.Retry != null && restore.Retry.Failures < MaxSwitchFailures)
            {
                lock (Sync)
                {
                    m_pendingRespawns.RemoveAll(x =>
                        x.UserId == restore.UserId && x.SerialId == restore.SerialId
                    );
                    m_pendingRespawns.Add(restore.Retry);
                }
                Console.WriteLine(
                    $"[ClusterPlugin] respawn pending queued operation={restore.OperationId:D} user={restore.UserId}"
                        + $" respawn={restore.Retry.RespawnEntityId} after failed switch"
                );
            }
            else if (restore.Retry != null || restore.Pod)
                MyMultiplayer.RaiseStaticEvent(
                    (IMyEventOwner s) => MyPlayerCollection.OnRespawnRequestFailure,
                    restore.SerialId,
                    new EndpointId(restore.UserId)
                );
        }
    }

    /// <summary>
    /// SE-1199: sends a client this node has to give up back to the main menu through the Gateway, with vanilla's "server
    /// left" message, and the client's reconnector joins again. A plain DisconnectClient only detaches the client at the
    /// Gateway: a Steam client never learns its session ended, its next packet re-opens one to this node, which waits for a
    /// join that never comes, and the player sits "Game paused" with an empty spawn list until the rejoin grace closes it
    /// (octahedron-test 2026-11-06 19:07:21-19:09:57Z, SE-1189). The same non-punitive reconnect the control-liveness rescue
    /// uses (ControlReassertService); DisconnectClient stays the fallback while the Gateway does not answer.
    /// </summary>
    internal static void ReconnectThroughGateway(ulong userId, string cause)
    {
        Task.Run(() =>
        {
            try
            {
                using HttpResponseMessage response = Gateway
                    .PostAsync(
                        Environment.GetEnvironmentVariable("CLUSTER_GATEWAY_REGISTRY")?.TrimEnd('/')
                            + $"/admission/kick?reason=reconnect&cause={cause}&user={userId}",
                        null
                    )
                    .GetAwaiter()
                    .GetResult();
                response.EnsureSuccessStatusCode();
                Console.WriteLine(
                    $"[ClusterPlugin] client {userId} sent back to the menu through the Gateway: {cause}"
                );
            }
            catch (Exception exception)
            {
                Console.WriteLine(
                    $"[ClusterPlugin] Gateway reconnect of client {userId} failed, disconnecting it here: "
                        + SecretRedactor.Redact(exception.Message)
                );
                MySandboxGame.Static?.Invoke(
                    () => MyMultiplayer.Static?.DisconnectClient(userId),
                    "ClusterPlugin restore disconnect"
                );
            }
        });
    }

    private static bool HasPendingRespawn(ulong userId)
    {
        lock (Sync)
            return m_pendingRespawns.Any(x => x.UserId == userId);
    }

    private static ClusterRespawnExecutionResult PostSwitch(ClusterRespawnExecution request)
    {
        using StringContent content = new StringContent(
            JsonSerializer.Serialize(request),
            Encoding.UTF8,
            "application/json"
        );
        using HttpResponseMessage response = Gateway
            .PostAsync(
                Environment.GetEnvironmentVariable("CLUSTER_GATEWAY_REGISTRY")?.TrimEnd('/')
                    + "/registry/respawns/switch",
                content
            )
            .GetAwaiter()
            .GetResult();
        string payload = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException("Gateway respawn switch failed: " + payload);
        return JsonSerializer.Deserialize<ClusterRespawnExecutionResult>(payload)
            ?? throw new InvalidOperationException("Gateway returned an empty respawn result");
    }

    private static void QueuePendingRespawn(
        Guid operationId,
        ulong userId,
        MyPlayerCollection.RespawnMsg msg
    )
    {
        var pending = new PendingRespawn(
            operationId,
            userId,
            msg.PlayerSerialId,
            msg.RespawnEntityId,
            msg.JoinGame,
            msg.ModelName,
            msg.Color.PackedValue,
            ClusterRuntime.LocalMilliseconds + PendingDeadlineMilliseconds
        );
        lock (Sync)
        {
            m_pendingRespawns.RemoveAll(candidate =>
                candidate.UserId == userId && candidate.SerialId == msg.PlayerSerialId
            );
            m_pendingRespawns.Add(pending);
        }
        Console.WriteLine(
            $"[ClusterPlugin] respawn pending queued operation={operationId:D} user={userId} respawn={msg.RespawnEntityId}"
        );
    }

    /// <summary>
    /// Completes respawns whose arbitration failed transiently (a World Authority outage). The blocking
    /// arbitration runs on a worker thread - during an outage every attempt waits out the full command
    /// timeout, and doing that on the game thread starves the node enough to drop its clients. Only the
    /// completion (the same flow the original request used) hops back to the game thread. The pending entry
    /// is dropped when the player leaves, spawns some other way, or the deadline passes.
    /// </summary>
    private static void RetryPendingRespawns()
    {
        PendingRespawn pending;
        lock (Sync)
        {
            if (m_pendingRespawns.Count == 0 && m_refusedSince.Count + m_unitWaitSince.Count != 0)
            {
                m_refusedSince.Clear();
                m_unitWaitSince.Clear();
            }
            if (
                m_pendingRespawns.Count == 0
                || ClusterRuntime.LocalMilliseconds < m_nextPendingAttempt
                || Volatile.Read(ref m_pendingAttemptInFlight) != 0
            )
                return;
            m_nextPendingAttempt =
                ClusterRuntime.LocalMilliseconds + PendingRetryIntervalMilliseconds;
            // SE-2911: round robin, so one respawn waiting for its room doesn't hold up the others.
            pending = m_pendingRespawns[0];
            m_pendingRespawns.RemoveAt(0);
            m_pendingRespawns.Add(pending);
        }
        var playerId = new MyPlayer.PlayerId(pending.UserId, pending.SerialId);
        MyPlayer player = MySession.Static?.Players.GetPlayerById(playerId);
        if (RejectLobbyRespawn(pending.UserId, pending.SerialId, pending.RespawnEntityId))
        {
            lock (Sync)
                Forget(pending);
            return;
        }
        if (
            player?.Character is not { IsDead: false }
            && RefusalReason(pending, ClusterRuntime.LocalMilliseconds) is { } refusal
        )
        {
            RefusePending(pending, player, refusal);
            return;
        }
        if (
            pending.Deadline < ClusterRuntime.LocalMilliseconds
            || player?.Character is { IsDead: false }
        )
        {
            lock (Sync)
                Forget(pending);
            Console.WriteLine(
                $"[ClusterPlugin] respawn pending abandoned operation={pending.OperationId:D} user={pending.UserId}"
                    + (
                        player?.Character is { IsDead: false }
                            ? " reason=character-alive"
                            : " reason=deadline"
                    )
            );
            return;
        }
        // A null player here is TRANSIENT during an authority replacement (the binding refresh detaches and
        // re-attaches the local player); keep the entry pending instead of abandoning a recoverable respawn.
        if (player?.Identity == null)
            return;
        long identityId = player.Identity.IdentityId;
        Interlocked.Exchange(ref m_pendingAttemptInFlight, 1);
        Task.Run(() =>
        {
            try
            {
                // Arbitration is a pure decision, so every retry asks under a FRESH operation id: the command
                // ledger records failed outcomes too, and a transient failure (identity not yet re-bound after
                // an authority replacement) would poison a reused id forever. Only the execution below keeps
                // pending.OperationId — that is the side-effectful step the target node must dedup.
                ClusterRespawnDecision decision = Arbitrate(
                    new ClusterRespawnRequest(
                        pending.UserId,
                        pending.SerialId,
                        identityId,
                        pending.RespawnEntityId
                    ),
                    Guid.NewGuid()
                );
                Console.WriteLine(
                    $"[ClusterPlugin] respawn pending arbitrated operation={pending.OperationId:D} target={decision.Origin} partition={decision.PartitionId} generation={decision.Generation}"
                );
                lock (Sync)
                    m_refusedSince.Remove(pending.OperationId);
                if (UnitRespawns.UnitOfOrigin(decision.Origin) is var unit and not 0)
                {
                    MySandboxGame.Static?.Invoke(
                        () => CompleteUnitRespawn(pending, unit),
                        "ClusterPlugin unit respawn"
                    );
                    return;
                }
                if (OfflinePartitionService.IsOfflineOrigin(decision.Origin))
                {
                    // Still offline (or loading): re-assert the demand and stay pending until the deadline.
                    OfflinePartitionService.RequestLoad(decision.PartitionId, Node, "spawn");
                    return;
                }
                // T-0350: a remote completion ends in the registry switch on the game thread; stay pending while it cannot answer.
                if (decision.Origin != Node && ClusterRuntime.RegistryUnreachable)
                    throw new InvalidOperationException(
                        "Registry unreachable: respawn switch not attempted"
                    );
                lock (Sync)
                    Forget(pending);
                MySandboxGame.Static?.Invoke(
                    () =>
                    {
                        try
                        {
                            if (
                                RejectLobbyRespawn(
                                    pending.UserId,
                                    pending.SerialId,
                                    pending.RespawnEntityId
                                )
                            )
                                return;
                            if (decision.Origin == Node)
                                RespawnHere(pending, "local");
                            else
                            {
                                FinishRemoteRespawn(
                                    pending.OperationId,
                                    pending.UserId,
                                    pending.SerialId,
                                    identityId,
                                    decision,
                                    pending.JoinGame,
                                    pending.ModelName,
                                    pending.PackedColor,
                                    failures: pending.Failures
                                );
                                Console.WriteLine(
                                    $"[ClusterPlugin] respawn pending completed operation={pending.OperationId:D} target={decision.Origin}"
                                );
                            }
                        }
                        catch (Exception exception)
                        {
                            Console.WriteLine(
                                "[ClusterPlugin] respawn pending completion failed: "
                                    + SecretRedactor.Redact(exception.Message)
                            );
                        }
                    },
                    "ClusterPlugin pending respawn completion"
                );
            }
            catch (Exception exception)
            {
                // Pre-dispatch failure: the entry stays pending for the next interval. SE-2911: the arbiter's own
                // refusals start the refusal grace; an outage (timeouts, the World Authority unavailable) doesn't.
                if (exception.Message.Contains("Respawn point ", StringComparison.Ordinal))
                    lock (Sync)
                        m_refusedSince.TryAdd(
                            pending.OperationId,
                            ClusterRuntime.LocalMilliseconds
                        );
                Console.WriteLine(
                    "[ClusterPlugin] respawn pending retry failed: "
                        + SecretRedactor.Redact(exception.Message)
                );
            }
            finally
            {
                Interlocked.Exchange(ref m_pendingAttemptInFlight, 0);
            }
        });
    }

    /// <summary>Drops <paramref name="pending"/> and its refusal and unit wait clocks. Under <see cref="Sync"/>.</summary>
    private static bool Forget(PendingRespawn pending)
    {
        m_refusedSince.Remove(pending.OperationId);
        m_unitWaitSince.Remove(pending.OperationId);
        return m_pendingRespawns.Remove(pending);
    }

    /// <summary>SE-2911: why <paramref name="pending"/> is given up at <paramref name="now"/>, or null to keep it.</summary>
    private static string RefusalReason(PendingRespawn pending, double now)
    {
        lock (Sync)
            return RefusalReason(
                pending.Deadline,
                m_refusedSince.TryGetValue(pending.OperationId, out double refused)
                    ? refused
                    : null,
                m_unitWaitSince.TryGetValue(pending.OperationId, out double waited) ? waited : null,
                now,
                ClusterConfig.GetInt("respawns.refusalGraceSeconds") * 1000.0,
                ClusterConfig.GetInt("respawns.unitWaitSeconds") * 1000.0
            );
    }

    internal static string RefusalReason(
        double deadline,
        double? refusedSince,
        double? unitWaitSince,
        double now,
        double refusalGrace,
        double unitWait
    ) =>
        now - refusedSince >= refusalGrace ? "point-refused"
        : now - unitWaitSince >= unitWait ? "unit-not-here"
        : deadline < now ? "deadline"
        : null;

    /// <summary>
    /// SE-2911: gives up <paramref name="pending"/> and shows the player the respawn screen again, so they can pick
    /// another point. Game thread.
    /// </summary>
    private static void RefusePending(PendingRespawn pending, MyPlayer player, string reason)
    {
        lock (Sync)
            Forget(pending);
        Console.WriteLine(
            $"[ClusterPlugin] respawn pending refused operation={pending.OperationId:D} user={pending.UserId} respawn={pending.RespawnEntityId} reason={reason}"
        );
        if (player?.Identity == null || MyMultiplayer.Static == null)
            return;
        try
        {
            MyMultiplayer.RaiseStaticEvent(
                (IMyEventOwner s) => MyVisualScriptLogicProvider.CloseRespawnScreen,
                new EndpointId(pending.UserId)
            );
            AdminSafeZones.ShowRespawnPicker(pending.UserId);
        }
        catch (Exception exception)
        {
            // A client that left meanwhile: nothing to show.
            Console.WriteLine(
                "[ClusterPlugin] respawn refusal not shown: "
                    + SecretRedactor.Redact(exception.Message)
            );
            return;
        }
        MyVisualScriptLogicProvider.SendChatMessage(
            reason == "unit-not-here"
                ? "That medical room could not be brought to your server in time. Pick another respawn point or try again."
                : "That respawn point is not available. Pick another one.",
            "Server",
            player.Identity.IdentityId,
            "Red"
        );
    }

    /// <summary>
    /// SE-2911: the World Authority placed the respawn in <paramref name="unit"/>. Once this node simulates the unit,
    /// vanilla respawns the player there; until then the node summons the unit and asks again every second. Game
    /// thread.
    /// </summary>
    private static void CompleteUnitRespawn(PendingRespawn pending, long unit)
    {
        if (UnitRespawns.SimulatedUnitOf(pending.RespawnEntityId) == unit)
        {
            lock (Sync)
                if (!Forget(pending))
                    return;
            RespawnHere(pending, "unit:" + unit);
            return;
        }
        UnitRespawns.Summon(unit);
        lock (Sync)
        {
            if (!m_pendingRespawns.Contains(pending))
                return;
            if (m_unitWaitSince.TryAdd(pending.OperationId, ClusterRuntime.LocalMilliseconds))
                Console.WriteLine(
                    $"[ClusterPlugin] respawn operation={pending.OperationId:D} waits for unit {unit} to come to {Node}"
                );
            m_nextPendingAttempt = Math.Min(
                m_nextPendingAttempt,
                ClusterRuntime.LocalMilliseconds + UnitRetryMilliseconds
            );
        }
    }

    /// <summary>Runs the pending respawn through vanilla on this node. Game thread.</summary>
    private static void RespawnHere(PendingRespawn pending, string target)
    {
        using (MyEventContext.Set(new EndpointId(pending.UserId), null, isInvokedLocally: false))
            RunRouted(() =>
                MyPlayerCollection.OnRespawnRequest(
                    pending.JoinGame,
                    newIdentity: false,
                    pending.RespawnEntityId,
                    null,
                    null,
                    null,
                    null,
                    null,
                    realPlayer: true,
                    pending.SerialId,
                    pending.ModelName,
                    new Color(pending.PackedColor)
                )
            );
        Console.WriteLine(
            $"[ClusterPlugin] respawn pending completed operation={pending.OperationId:D} target={target}"
        );
    }

    public static ClusterRespawnExecutionResult ExecuteExactRespawn(ClusterRespawnExecution request)
    {
        bool pod = !string.IsNullOrEmpty(request?.RespawnShipId);
        if (
            request == null
            || request.OperationId == Guid.Empty
            || request.UserId == 0
            || request.SerialId < 0
            || request.IdentityId <= 0
            || request.Origin != Node
            || request.ModelName?.Length > 256
            || request.RespawnShipId?.Length > 256
            || !pod
                && (
                    request.RespawnEntityId <= 0
                    || request.GridEntityId <= 0
                    || request.PartitionId == 0
                    || request.Generation == 0
                )
        )
            throw new InvalidOperationException("Invalid remote respawn execution");
        if (Executions.TryGetValue(request.OperationId, out var executed))
        {
            if (executed.Request != request)
                throw new InvalidOperationException("Respawn operation payload changed");
            return executed.Result;
        }
        // A pod has no medbay anchor: it creates its own fresh partition here, claimed by the ordinary
        // ownership protocol after the spawn - there is no pre-existing ownership to validate.
        if (!pod)
        {
            string refusal = MedbayRefusal(request);
            if (refusal == "partition-moving")
            {
                Console.WriteLine(
                    $"[ClusterPlugin] respawn execute operation={request.OperationId:D} ready=false reason={refusal}"
                );
                return new ClusterRespawnExecutionResult(false, false, 0);
            }
            if (refusal != null)
                throw new InvalidOperationException("Respawn point unavailable: " + refusal);
        }
        var playerId = new MyPlayer.PlayerId(request.UserId, request.SerialId);
        string notReady = AdoptSwitchedClient(
            request.OperationId,
            request.UserId,
            request.SerialId,
            request.IdentityId,
            request.ClientState,
            out MyPlayer player
        );
        if (notReady != null)
        {
            Console.WriteLine(
                $"[ClusterPlugin] respawn execute operation={request.OperationId:D} ready=false reason={notReady}"
            );
            return new ClusterRespawnExecutionResult(false, false, 0);
        }
        if (request.Preview)
        {
            // SE1-0122: the client is here to watch the medbay, not to respawn yet. Replay the preview request its
            // screen sent to the node it came from; its respawn click comes here and spawns locally.
            bool granted =
                (
                    MyMultiplayer.Static?.ReplicationLayer as MyReplicationServer
                )?.RequestSpawnPreviewForClient(
                    request.GridEntityId,
                    request.RespawnEntityId,
                    new Endpoint(new EndpointId(request.UserId), 0)
                ) == true;
            Console.WriteLine(
                $"[ClusterPlugin] respawn execute operation={request.OperationId:D} preview granted={granted}"
            );
            var previewed = new ClusterRespawnExecutionResult(true, true, 0);
            Remember(request, previewed);
            return previewed;
        }
        if (!InvokedOperations.Contains(request.OperationId))
        {
            Console.WriteLine(
                $"[ClusterPlugin] respawn execute operation={request.OperationId:D}"
                    + (
                        pod
                            ? $" invoking-ship={request.RespawnShipId}"
                            : $" invoking={request.RespawnEntityId}"
                    )
            );
            using (
                MyEventContext.Set(new EndpointId(request.UserId), null, isInvokedLocally: false)
            )
                MyPlayerCollection.OnRespawnRequest(
                    request.JoinGame,
                    pod && request.NewIdentity,
                    pod ? 0 : request.RespawnEntityId,
                    pod ? request.RespawnShipId : null,
                    null,
                    null,
                    null,
                    null,
                    realPlayer: true,
                    request.SerialId,
                    request.ModelName,
                    new Color(request.PackedColor)
                );
            InvokedOperations.Add(request.OperationId);
        }
        player = MySession.Static.Players.GetPlayerById(playerId);
        long controlledEntity =
            player?.Controller?.ControlledEntity?.Entity?.EntityId
            ?? player?.Character?.EntityId
            ?? 0;
        Console.WriteLine(
            $"[ClusterPlugin] respawn execute operation={request.OperationId:D} invoked=true controlled={controlledEntity}"
        );
        if (pod && controlledEntity == 0)
        {
            // The pod prefab spawns asynchronously over later frames - unlike a medbay respawn there is
            // no character to report yet. Not ready rather than failed: the Gateway keeps polling and the
            // invoke guard above makes those polls pure controlled-entity checks, never a second pod.
            Console.WriteLine(
                $"[ClusterPlugin] respawn execute operation={request.OperationId:D} ready=false reason=pod-spawn-pending"
            );
            return new ClusterRespawnExecutionResult(false, false, 0);
        }
        var result = new ClusterRespawnExecutionResult(
            true,
            player?.Identity?.IsDead == false && controlledEntity > 0,
            controlledEntity
        );
        Remember(request, result);
        return result;
    }

    /// <summary>
    /// SE-1124: why this node will not execute at the medbay's grid, or null when it holds the grid. The Gateway resolved
    /// the request's partition a moment ago, but a split or merge on this node renumbers that partition without moving the
    /// grid: a ship leaving the station splits it off (4448 into 4475/4476, octahedron-test 2026-11-05). Any partition
    /// this node owns will do. "partition-moving" while the grid is here but its new partition is not owned yet, so the
    /// Gateway's ready loop asks again instead of failing the switch.
    /// </summary>
    private static string MedbayRefusal(ClusterRespawnExecution request)
    {
        if (request.GridEntityId == AdminSafeZones.LobbyRespawnGrid)
            return "lobby-grid";
        if (
            m_partitions.EntityPartitions().TryGetValue(request.GridEntityId, out ulong partition)
            && m_persistence.OwnedGeneration(partition) != 0
        )
        {
            if (partition != request.PartitionId)
                Console.WriteLine(
                    $"[ClusterPlugin] respawn execute operation={request.OperationId:D} grid={request.GridEntityId}"
                        + $" partition-moved from={request.PartitionId} to={partition}"
                );
            return null;
        }
        return MyEntities.EntityExists(request.GridEntityId) ? "partition-moving" : "grid-absent";
    }

    /// <summary>
    /// Gives a client that the Gateway switched to this node without a join handshake its replication view and its
    /// player here. Null when both are in place, else why not yet. Game thread. Used by the node a switch goes to,
    /// and since SE-1124 by the node a failed switch comes back to.
    /// </summary>
    /// <param name="ownBindings">SE-1189: the node a failed switch comes back to adopts the client with the bindings it has
    /// here. A switch that failed before the Gateway moved the backend leaves the player in place, its body still its
    /// character, and the detached state's empty bindings refused the restore: the client was disconnected and a Steam
    /// client sat "Paused" (octahedron-test 2026-11-06 19:07Z).</param>
    private static string AdoptSwitchedClient(
        Guid operationId,
        ulong userId,
        int serialId,
        long identityId,
        string clientState,
        out MyPlayer player,
        bool ownBindings = false
    )
    {
        var playerId = new MyPlayer.PlayerId(userId, serialId);
        player = MySession.Static?.Players.GetPlayerById(playerId);
        if (!MyPlayerCollectionPatch.IsCanonicalBinding(userId, serialId, identityId))
            throw new InvalidOperationException("Respawn player binding changed");
        // Adopted before the character exists; otherwise nothing is ever streamed to the client.
        if (!string.IsNullOrEmpty(clientState) && !AdoptedOperations.Contains(operationId))
        {
            if (!ReplicationServerPatch.HasClient(userId))
                return "client-view-absent";
            int adopted = ClusterControlServer.AdoptClientView(userId, clientState, ownBindings);
            AdoptedOperations.Add(operationId);
            Console.WriteLine(
                $"[ClusterPlugin] respawn execute operation={operationId:D} adopted={adopted}"
            );
        }
        if (player == null)
        {
            MyIdentity identity = MySession.Static?.Players.TryGetIdentity(identityId);
            if (identity == null)
                return "identity-missing";
            player = MySession.Static.Players.CreateNewPlayer(
                identity,
                playerId,
                identity.DisplayPlatformName,
                realPlayer: true,
                initialPlayer: false,
                newIdentity: false
            );
            Console.WriteLine(
                $"[ClusterPlugin] respawn execute operation={operationId:D} player-created={player != null}"
            );
        }
        if (player.Identity?.IdentityId != identityId)
            throw new InvalidOperationException("Respawn player binding changed");
        return null;
    }

    private static void Remember(
        ClusterRespawnExecution request,
        ClusterRespawnExecutionResult result
    )
    {
        Executions.Add(request.OperationId, (request, result));
        ExecutionOrder.Enqueue(request.OperationId);
        if (ExecutionOrder.Count > 1024)
            Executions.Remove(ExecutionOrder.Dequeue());
        if (AdoptedOperations.Count > 1024)
            AdoptedOperations.Clear();
        if (InvokedOperations.Count > 1024)
            InvokedOperations.Clear();
    }

    public static void Update()
    {
        if (!ClusterRuntime.IsClustered || MySession.Static?.Ready != true)
            return;
        if (!ClusterRuntime.IsWorldAuthority)
        {
            RestoreClients();
            RetryPendingRespawns();
        }
        if (ClusterRuntime.LocalMilliseconds < m_nextReport)
            return;
        m_nextReport = ClusterRuntime.LocalMilliseconds + 1000;
        UnitRespawns.Update();
        CharacterUnits.Update();
        ClusterRespawnPoint[] local = CaptureLocal();
        if (ClusterRuntime.IsWorldAuthority)
        {
            lock (Sync)
                Reports[Node] = new Report(ClusterRuntime.LocalMilliseconds, local);
            PublishMerged();
        }
        else
        {
            if (ClusterRuntime.LocalMilliseconds < m_testRawPointsUntil)
            {
                IEnumerable<ClusterRespawnPoint> raw = Volatile.Read(ref m_testRawPoints);
                if (m_testRawPointsMoving)
                {
                    double shift = ClusterRuntime.LocalMilliseconds / 1000;
                    raw = raw.Select(x => x with { X = x.X + shift });
                }
                local = local.Concat(raw).ToArray();
            }
            GlobalStateChannel.SendRequest(Subsystem, RespawnRegistryCodec.Write(local));
        }
    }

    public static void AuthorityChanged(long generation)
    {
        lock (Sync)
        {
            Reports.Clear();
            m_points = Array.Empty<ClusterRespawnPoint>();
            m_live = m_points;
            m_offline = m_points;
            m_snapshot = RespawnRegistryCodec.Write(m_points);
            m_offlineSnapshot = m_snapshot;
            m_publishedOfflineIds = new HashSet<long>();
            m_publishedShape = null;
        }
    }

    public static object Status()
    {
        lock (Sync)
            return new
            {
                count = m_points.Length,
                live = m_live.Length,
                offline = m_offline.Length,
                points = m_points.ToArray(),
                pending = m_pendingRespawns.Count,
                units = UnitRespawns.Status(),
            };
    }

    /// <summary>
    /// Chaos-test knob mirroring the banking DelayMilliseconds one: the authority sleeps this long on its
    /// game thread inside every arbitration command, serializing later commands behind it, so a lane can
    /// kill the WA with a respawn arbitration deterministically in flight. Dies with the process.
    /// </summary>
    public static object ConfigureTestDelay(int milliseconds)
    {
        if (!ClusterRuntime.IsWorldAuthority)
            throw new InvalidOperationException(
                "The respawn arbitration delay is a World Authority chaos knob"
            );
        if (milliseconds is < 0 or > 10000)
            throw new ArgumentOutOfRangeException(nameof(milliseconds));
        Interlocked.Exchange(ref m_testDelayMilliseconds, milliseconds);
        return TestDelayStatus();
    }

    /// <summary>
    /// SE-1150 test knob: for <paramref name="seconds"/>, every report this node sends to the World Authority also carries
    /// <paramref name="points"/> as they are, past the capture's checks: what a node sent when one of its medbays
    /// misreported. Dies with the process.
    /// </summary>
    /// <param name="copies">SE-1865: each point this many times, with consecutive respawn entity ids.</param>
    /// <param name="moving">SE-1865: the points drift 1 m/s along X, like medbays on a flying ship.</param>
    public static object ConfigureTestRawPoints(
        ClusterRespawnPoint[] points,
        double seconds,
        int copies = 1,
        bool moving = false
    )
    {
        if (!ClusterRuntime.IsClustered || ClusterRuntime.IsWorldAuthority)
            throw new InvalidOperationException(
                "Only a regular cluster node reports respawn points to the World Authority"
            );
        if (copies is < 1 or > 10000)
            throw new ArgumentOutOfRangeException(nameof(copies));
        ClusterRespawnPoint[] raw = (points ?? Array.Empty<ClusterRespawnPoint>())
            .SelectMany(x =>
                Enumerable
                    .Range(0, copies)
                    .Select(i => x with { RespawnEntityId = x.RespawnEntityId + i })
            )
            .ToArray();
        m_testRawPointsMoving = moving;
        Volatile.Write(ref m_testRawPoints, raw);
        m_testRawPointsUntil = ClusterRuntime.LocalMilliseconds + seconds * 1000;
        return new
        {
            count = m_testRawPoints.Length,
            seconds,
            moving,
        };
    }

    /// <summary>
    /// SE-1869 test knob, World Authority: <paramref name="points"/> join the offline partitions' respawn points, each
    /// <paramref name="copies"/> times with consecutive respawn entity ids, until the next call; an empty array clears
    /// them. A bench has few offline partitions, the live cluster about 935 offline points. Dies with the process.
    /// </summary>
    public static object ConfigureTestOfflinePoints(ClusterRespawnPoint[] points, int copies = 1)
    {
        if (!ClusterRuntime.IsClustered || !ClusterRuntime.IsWorldAuthority)
            throw new InvalidOperationException(
                "Only the World Authority keeps the offline partitions' respawn points"
            );
        if (copies is < 1 or > 4096)
            throw new ArgumentOutOfRangeException(nameof(copies));
        ClusterRespawnPoint[] offline = (points ?? Array.Empty<ClusterRespawnPoint>())
            .SelectMany(x =>
                Enumerable
                    .Range(0, copies)
                    .Select(i =>
                        x with
                        {
                            RespawnEntityId = x.RespawnEntityId + i,
                            Origin = "offline:test",
                        }
                    )
            )
            .ToArray();
        Volatile.Write(ref m_testOfflinePoints, offline);
        return new { count = offline.Length };
    }

    public static object TestDelayStatus() =>
        new
        {
            delayMs = Volatile.Read(ref m_testDelayMilliseconds),
            held = Volatile.Read(ref m_testHeldCount),
        };

    public static ClusterRespawnDecision Arbitrate(ClusterRespawnRequest request, Guid operationId)
    {
        if (!ClusterRuntime.IsClustered || ClusterRuntime.IsWorldAuthority)
            throw new InvalidOperationException(
                "Respawn arbitration must originate at a regular cluster node"
            );
        return RespawnRegistryCodec.ReadDecision(
            GlobalStateChannel.SendCommand(
                Subsystem,
                RespawnRegistryCodec.WriteRequest(request),
                operationId
            )
        );
    }

    private static ClusterRespawnPoint[] CaptureLocal()
    {
        IReadOnlyDictionary<long, ulong> partitions = m_partitions.EntityPartitions();
        var points = new List<ClusterRespawnPoint>();
        var problems = new List<RespawnPointProblem>();
        foreach (MyRespawnComponent respawn in MyRespawnComponent.GetAllRespawns())
        {
            var entity = respawn.Entity;
            if (
                entity == null
                || entity.Closed
                || entity.CubeGrid == null
                || !partitions.TryGetValue(entity.CubeGrid.EntityId, out ulong partition)
            )
                continue;
            uint generation = m_persistence.OwnedGeneration(partition);
            if (generation == 0)
                continue;
            // SE-1150: one misreporting block must not cost the node its whole list at the World Authority.
            ClusterRespawnPoint point = RespawnRegistryCodec.Sanitize(
                PointOf(respawn, Node, partition, generation),
                out RespawnPointProblem? problem
            );
            if (problem.HasValue)
                problems.Add(problem.Value);
            if (point != null)
                points.Add(point);
        }
        lock (m_capturedProblems)
            foreach (RespawnPointProblem problem in m_capturedProblems.Fresh("capture", problems))
                Console.WriteLine(RespawnProblemLog.Line("capture", Node, problem));
        return points
            .GroupBy(x => x.RespawnEntityId)
            .Select(x => x.First())
            .OrderBy(x => x.RespawnEntityId)
            .ToArray();
    }

    /// <summary>A respawn block as a point of <paramref name="origin"/>, its power and working state brought up to date.
    /// Game thread.</summary>
    internal static ClusterRespawnPoint PointOf(
        MyRespawnComponent respawn,
        string origin,
        ulong partition,
        uint generation
    )
    {
        var entity = respawn.Entity;
        entity.CubeGrid.GridSystems?.UpdatePower();
        entity.UpdateIsWorking();
        var position = entity.WorldMatrix.Translation;
        return new ClusterRespawnPoint(
            origin,
            entity.EntityId,
            entity.CubeGrid.EntityId,
            partition,
            generation,
            entity.CustomName?.ToString() ?? entity.Name ?? entity.ToString(),
            entity.IDModule?.Owner ?? 0,
            (int)(entity.IDModule?.ShareMode ?? VRage.Game.MyOwnershipShareModeEnum.None),
            entity.IsWorking,
            respawn.SpawnWithoutOxygen,
            entity is MyMedicalRoom { SetFactionToSpawnee: not false },
            respawn.GetOxygenLevel(),
            position.X,
            position.Y,
            position.Z
        );
    }

    /// <summary>T-0193: the respawn points of one partition as this node reports them now - what an offline
    /// partition keeps on every respawn screen while no node hosts it.</summary>
    internal static ClusterRespawnPoint[] CaptureFor(ulong partition) =>
        CaptureLocal().Where(x => x.PartitionId == partition).ToArray();

    private static void ReceiveReport(string origin, string payload)
    {
        var problems = new List<RespawnPointProblem>();
        ClusterRespawnSnapshot snapshot = RespawnRegistryCodec.Read(payload, problems);
        ClusterRespawnPoint[] points = snapshot
            .Points.Select(x => x with { Origin = origin })
            .ToArray();
        lock (Sync)
        {
            Reports[origin] = new Report(ClusterRuntime.LocalMilliseconds, points);
            foreach (RespawnPointProblem problem in m_receivedProblems.Fresh(origin, problems))
                Console.WriteLine(RespawnProblemLog.Line("authority", origin, problem));
        }
        PublishMerged();
    }

    private static string HandleCommand(string origin, string payload)
    {
        ClusterRespawnRequest request = RespawnRegistryCodec.ReadRequest(payload);
        var completion = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        MySandboxGame game =
            MySandboxGame.Static
            ?? throw new InvalidOperationException("The World Authority game is unavailable");
        Action arbitrate = () =>
        {
            try
            {
                int delay = Volatile.Read(ref m_testDelayMilliseconds);
                if (delay > 0)
                {
                    Interlocked.Increment(ref m_testHeldCount);
                    Thread.Sleep(delay);
                }
                if (
                    !MyPlayerCollectionPatch.IsCanonicalBinding(
                        request.UserId,
                        request.SerialId,
                        request.IdentityId
                    )
                )
                    throw new InvalidOperationException(
                        "Player identity is not bound at the World Authority"
                    );
                m_arbitrationWindow.Admit(
                    request.IdentityId,
                    request.RespawnEntityId,
                    ClusterRuntime.LocalMilliseconds
                );
                ClusterRespawnPoint[] points;
                lock (Sync)
                    points = m_points.ToArray();
                bool admin =
                    MySession.Static.RemoteAdminSettings.TryGetValue(
                        request.UserId,
                        out AdminSettingsEnum settings
                    )
                    && (settings & AdminSettingsEnum.UseTerminals) != 0;
                long lobbyGrid = AdminSafeZones.LobbyRespawnGrid;
                ClusterRespawnDecision decision = RespawnArbiter.Select(
                    points,
                    request,
                    point =>
                        point.GridEntityId != lobbyGrid
                        && (
                            admin
                            || point.SetFactionToSpawnee
                            || MyIDModule
                                .GetRelationPlayerBlock(
                                    point.OwnerIdentityId,
                                    request.IdentityId,
                                    (VRage.Game.MyOwnershipShareModeEnum)point.ShareMode
                                )
                                .IsFriendly()
                        )
                );
                m_arbitrationWindow.Record(
                    request.IdentityId,
                    request.RespawnEntityId,
                    ClusterRuntime.LocalMilliseconds
                );
                completion.SetResult(RespawnRegistryCodec.WriteDecision(decision));
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
        };
        if (Thread.CurrentThread == game.UpdateThread)
            arbitrate();
        else
            game.Invoke(arbitrate, "ClusterPlugin respawn arbitration");
        return completion.Task.GetAwaiter().GetResult();
    }

    private static void PublishMerged()
    {
        string snapshot = null;
        string offlineSnapshot = null;
        bool offlineFirst = false;
        lock (Sync)
        {
            double cutoff = ClusterRuntime.LocalMilliseconds - 5000;
            foreach (
                string origin in Reports
                    .Where(x => x.Value.Received < cutoff)
                    .Select(x => x.Key)
                    .ToArray()
            )
                Reports.Remove(origin);
            // SE-2911: a unit's points before the offline partitions', which may still list a room a converted
            // registry moved into the unit.
            m_offline = UnitRespawns
                .Points.Concat(OfflinePartitionService.RespawnPoints())
                .Concat(Volatile.Read(ref m_testOfflinePoints))
                .GroupBy(x => x.RespawnEntityId)
                .Select(x => x.First())
                .OrderBy(x => x.RespawnEntityId)
                .ToArray();
            m_live = Reports
                .OrderBy(x => x.Value.Received)
                .ThenBy(x => x.Key, StringComparer.Ordinal)
                .SelectMany(x => x.Value.Points)
                .GroupBy(x => x.RespawnEntityId)
                .Select(x => x.Last())
                .OrderBy(x => x.RespawnEntityId)
                .ToArray();
            m_points = Merge(m_offline, m_live);

            string offlineNow = RespawnRegistryCodec.Write(m_offline);
            if (offlineNow != m_offlineSnapshot)
            {
                // A point that moves from a live report into an offline partition (the partition was put to sleep) must
                // reach the replicas in its new list before it leaves the old one, and the other way round when a
                // partition loads. The global queue is ordered, so publish the list that gains points first.
                offlineFirst = m_offline.Any(x =>
                    !m_publishedOfflineIds.Contains(x.RespawnEntityId)
                );
                m_publishedOfflineIds = new HashSet<long>(m_offline.Select(x => x.RespawnEntityId));
                m_offlineSnapshot = offlineSnapshot = offlineNow;
            }

            string liveNow = RespawnRegistryCodec.Write(m_live);
            if (liveNow != m_snapshot)
            {
                // SE-1865: every report from a node with a medbay on a moving ship, or whose oxygen level drifts, changed
                // the snapshot, and each change sent all points to every node. On the live cluster that was ~360 KB
                // about four times a second, which backed the ordered global queue up for tens of seconds and delayed
                // chat behind it. A change of only positions and oxygen levels now waits for
                // respawns.motionPublishSeconds; any other change (a point added, removed, switched off, or given
                // another owner or share mode) goes out at once.
                string shape = RespawnRegistryCodec.Write(
                    m_live.Select(x => x with { OxygenLevel = 0, X = 0, Y = 0, Z = 0 }).ToArray()
                );
                double now = ClusterRuntime.LocalMilliseconds;
                if (shape != m_publishedShape || now >= m_nextMotionPublish)
                {
                    m_publishedShape = shape;
                    m_nextMotionPublish =
                        now + ClusterConfig.GetInt("respawns.motionPublishSeconds") * 1000.0;
                    m_snapshot = snapshot = liveNow;
                }
            }
        }
        if (offlineFirst)
            Publish(OfflineSubsystem, offlineSnapshot);
        Publish(Subsystem, snapshot);
        if (!offlineFirst)
            Publish(OfflineSubsystem, offlineSnapshot);
    }

    private static void Publish(string subsystem, string snapshot)
    {
        if (snapshot == null)
            return;
        try
        {
            GlobalStateChannel.Publish(subsystem, snapshot);
        }
        catch (Exception exception)
        {
            Console.WriteLine(
                "[ClusterPlugin] global_state unavailable=true subsystem="
                    + subsystem
                    + " error="
                    + SecretRedactor.Redact(exception.Message)
            );
        }
    }

    /// <summary>T-0193: the offline partitions' points under the live ones, so a live report of the same medbay (its
    /// partition loaded) wins.</summary>
    private static ClusterRespawnPoint[] Merge(
        ClusterRespawnPoint[] offline,
        ClusterRespawnPoint[] live
    ) =>
        offline
            .Concat(live)
            .GroupBy(x => x.RespawnEntityId)
            .Select(x => x.Last())
            .OrderBy(x => x.RespawnEntityId)
            .ToArray();

    private static void ApplySnapshot(string payload)
    {
        var problems = new List<RespawnPointProblem>();
        ClusterRespawnSnapshot snapshot = RespawnRegistryCodec.Read(payload, problems);
        lock (Sync)
        {
            foreach (RespawnPointProblem problem in m_receivedProblems.Fresh("snapshot", problems))
                Console.WriteLine(RespawnProblemLog.Line("replica", "world-authority", problem));
            m_live = snapshot.Points;
            m_snapshot = payload;
            m_points = Merge(m_offline, m_live);
        }
    }

    private static void ApplyOfflineSnapshot(string payload)
    {
        // A World Authority from before SE-1869 answers a resync of this subsystem with an empty payload; it still
        // sends the offline points in `respawns`.
        var problems = new List<RespawnPointProblem>();
        ClusterRespawnPoint[] points = string.IsNullOrEmpty(payload)
            ? Array.Empty<ClusterRespawnPoint>()
            : RespawnRegistryCodec.Read(payload, problems).Points;
        lock (Sync)
        {
            foreach (RespawnPointProblem problem in m_receivedProblems.Fresh("offline", problems))
                Console.WriteLine(RespawnProblemLog.Line("replica", "world-authority", problem));
            m_offline = points;
            m_offlineSnapshot = payload;
            m_points = Merge(m_offline, m_live);
        }
    }

    private static string OfflineSnapshot()
    {
        lock (Sync)
            return m_offlineSnapshot;
    }

    private static string Snapshot()
    {
        lock (Sync)
            return m_snapshot;
    }

    private sealed record Report(double Received, ClusterRespawnPoint[] Points);

    private sealed record PendingRespawn(
        Guid OperationId,
        ulong UserId,
        int SerialId,
        long RespawnEntityId,
        bool JoinGame,
        string ModelName,
        uint PackedColor,
        double Deadline,
        int Failures = 0
    );

    /// <summary>A client to take in again after a failed switch: <see cref="Retry"/> requeues a medbay respawn, a pod's
    /// failure is answered as a refused respawn, and a preview needs nothing more.</summary>
    private sealed record Restore(
        Guid OperationId,
        ulong UserId,
        int SerialId,
        long IdentityId,
        string ClientState,
        double Deadline,
        PendingRespawn Retry,
        bool Pod
    );
}
