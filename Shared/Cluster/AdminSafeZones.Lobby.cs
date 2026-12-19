using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Definitions;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.World;
using VRage;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.Network;
using VRage.ObjectBuilders;
using VRageMath;

namespace ClusterPlugin;

internal static partial class AdminSafeZones
{
    // MagnetarMod sends this server-local message after confirming the destination character.
    private const long TeleportCompleted = 0x4D47545000000001;
    private const long DeparturePolicyMessage = 0x4D47545000000002;
    private const long DeparturePolicyProbe = 0x4D47545000000003;
    private const string PadSubtype = "MagnetarMod_PlayerTeleporter";

    internal sealed record Point(double X, double Y, double Z);

    private sealed record Anchor(long GridId, Point Position, long MoveRevision = 0);

    private static readonly Anchor NoAnchor = new(0, null);
    private static volatile Anchor s_desired;
    private static Anchor s_installed;
    private static Lobby s_lobby; // World Authority, persisted with its zone set under Gate.

    internal sealed record AccessLobbyReport(
        long GridId,
        long Generation,
        Point Landing,
        long MoveRevision
    );

    internal static volatile AccessLobbyReport AccessLobby;
    private static double s_nextPadProbe;
    private static bool s_padPolicyAvailable;

    internal static bool CanAttachGuest(PlayerAccessLobby guest) =>
        AccessLobby is { } ready
        && ready.GridId == guest.GridId
        && ready.MoveRevision == guest.MoveRevision;

    // A station can be temporarily unready for arrivals and still be the registered lobby.
    internal static string LobbyCleanupBlocker(long grid)
    {
        lock (Gate)
            return LobbyCleanupBlocker(grid, s_newest, ClusterRuntime.AuthorityGeneration);
    }

    internal static string LobbyCleanupBlocker(long grid, Set snapshot, long generation)
    {
        if (snapshot == null || snapshot.Generation != generation)
            return "awaiting lobby state";
        return snapshot.Lobby?.Grid == grid ? "lobby station" : null;
    }

    internal static void ReceiveLobbyAnchor(JsonElement value)
    {
        s_desired = value.ValueKind == JsonValueKind.Null ? NoAnchor : value.Deserialize<Anchor>();
    }

    private static void ReconcileLobbyZone()
    {
        var anchor = s_desired;
        if (anchor == null || ClusterRuntime.IsAuthorityFenced)
            return;
        lock (Gate)
        {
            if (anchor == s_installed && (s_lobby == null || s_zones.ContainsKey(s_lobby.Zone)))
                return;
            if (anchor == NoAnchor)
            {
                s_installed = anchor;
                if (s_lobby == null)
                    return;
                s_zones.Remove(s_lobby.Zone);
                s_lobby = null;
            }
            else
            {
                var position = new Vector3D(
                    anchor.Position.X,
                    anchor.Position.Y,
                    anchor.Position.Z
                );
                long id = s_lobby?.Zone ?? MyEntityIdentifier.AllocateId();
                var zone = s_zones.TryGetValue(id, out var xml) ? FromXml(xml) : null;
                // Compare the binding itself so an admin-adjusted zone keeps its pose across restarts.
                if (
                    zone != null
                    && s_lobby.Grid == anchor.GridId
                    && s_lobby.MoveRevision == anchor.MoveRevision
                )
                {
                    s_installed = anchor;
                    return;
                }
                zone ??= new MyObjectBuilder_SafeZone
                {
                    EntityId = id,
                    DisplayName = "Cluster lobby",
                    PersistentFlags = MyPersistentEntityFlags2.InScene,
                    Enabled = true,
                    Shape = MySafeZoneShape.Sphere,
                    Radius = MySafeZone.MAX_RADIUS,
                    AccessTypePlayers = MySafeZoneAccess.Blacklist,
                    AccessTypeGrids = MySafeZoneAccess.Blacklist,
                    AccessTypeFactions = MySafeZoneAccess.Blacklist,
                    AccessTypeFloatingObjects = MySafeZoneAccess.Blacklist,
                };
                var pose =
                    zone.PositionAndOrientation
                    ?? new MyPositionAndOrientation(position, Vector3.Forward, Vector3.Up);
                pose.Position = position;
                zone.PositionAndOrientation = pose;
                s_zones[id] = ToXml(zone);
                s_lobby = new Lobby(anchor.GridId, id, s_lobby?.Travel ?? [], anchor.MoveRevision);
                s_installed = anchor;
            }
            s_version++;
            GlobalStateChannel.Publish(Subsystem, Snapshot());
        }
        ClusterRuntime.RequestGlobalSave();
    }

    internal static bool ChangeLobbyAccess(ref Lobby lobby, Request request)
    {
        if (
            request.Op != "Travel"
            || lobby == null
            || request.Id != lobby.Grid
            || request.Player == 0
            || request.Trip is not { Generation: > 0, Milliseconds: >= 0 } trip
            || !Newer(trip, lobby.Travel.GetValueOrDefault(request.Player))
        )
            return false;

        // Never mutate a set that a snapshot or the game thread may already be reading.
        var travel = new Dictionary<ulong, Passage>(lobby.Travel) { [request.Player] = trip };
        lobby = lobby with { Travel = travel };
        return true;
    }

    private static bool Newer(Passage trip, Passage previous) =>
        previous == null
        || (trip.Generation, trip.Milliseconds).CompareTo(
            (previous.Generation, previous.Milliseconds)
        ) > 0;

    // Keep confirmed moves until the WA's durable command ledger acknowledges them.
    // Each outstanding move has one file, including the operation id used for every retry.
    private static string s_travelDirectory;

    private static void InstallLobbyTravel()
    {
        var root = Environment.GetEnvironmentVariable("CLUSTER_DATA_ROOT");
        if (!string.IsNullOrEmpty(root))
        {
            s_travelDirectory = Path.Combine(root, "cluster", "lobby-travel");
            Directory.CreateDirectory(s_travelDirectory);
            Outbox.AddRange(
                Directory
                    .EnumerateFiles(s_travelDirectory, "*.json")
                    .Select(path => JsonSerializer.Deserialize<Queued>(File.ReadAllBytes(path)))
                    .OrderBy(q => q.Request.Trip.Generation)
                    .ThenBy(q => q.Request.Trip.Milliseconds)
            );
        }
        Sandbox.ModAPI.MyAPIUtilities.Static.RegisterMessageHandler(
            TeleportCompleted,
            OnTeleportCompleted
        );
        Sandbox.ModAPI.MyAPIUtilities.Static.RegisterMessageHandler(
            DeparturePolicyMessage,
            OnDeparturePolicy
        );
        Sandbox.ModAPI.MyAPIUtilities.Static.RegisterMessageHandler(
            LobbyRespawnMessage,
            OnLobbyRespawn
        );
    }

    private static void OnDeparturePolicy(object message) =>
        ApplyDeparturePolicy(message, MyPlayerCollectionPatch.AccessGuests);

    internal static void ApplyDeparturePolicy(
        object message,
        IReadOnlyDictionary<ulong, PlayerAccessLobby> guests
    )
    {
        if (message is MyTuple<ulong, Action> request && guests.ContainsKey(request.Item1))
            request.Item2();
    }

    private static void UpdateAccessLobby()
    {
        Lobby lobby;
        lock (Gate)
            lobby =
                s_newest?.Generation == ClusterRuntime.AuthorityGeneration ? s_newest.Lobby : null;
        MySafeZone zone = null;
        bool ready = lobby != null && TryZone(lobby, out zone) && zone.Enabled;
        TrackLobbySpawn(lobby);
        ReleaseApprovedGuests();
        if (ClusterRuntime.LocalMilliseconds >= s_nextPadProbe)
        {
            s_nextPadProbe = ClusterRuntime.LocalMilliseconds + 1000;
            s_padPolicyAvailable = false;
            Sandbox.ModAPI.MyAPIUtilities.Static.SendModMessage(
                DeparturePolicyProbe,
                (Action)(() => s_padPolicyAvailable = true)
            );
            s_padPolicyAvailable |= !MyDefinitionManager.Static.TryGetCubeBlockDefinition(
                new MyDefinitionId(typeof(MyObjectBuilder_FunctionalBlock), PadSubtype),
                out _
            );
            // lobbySpawn=v1: the landing is always the chosen working respawn block. Without one there is none,
            // and guests wait as for any other lobby that is not ready.
            Point landing = null;
            if (
                ready
                && s_padPolicyAvailable
                && s_spawnGrid is { IsStatic: true } grid
                && grid.EntityId == lobby.Grid
                && LobbySpawnPose(grid.EntityId) is { } spawn
                && LandingNear(spawn.Translation, zone) is { } position
            )
                landing = new(position.X, position.Y, position.Z);
            AccessLobby =
                ready && s_padPolicyAvailable
                    ? new(
                        lobby.Grid,
                        ClusterRuntime.AuthorityGeneration,
                        landing,
                        lobby.MoveRevision
                    )
                    : null;
        }
        if (
            !ready
            || AccessLobby?.GridId != lobby.Grid
            || AccessLobby.MoveRevision != lobby.MoveRevision
        )
            AccessLobby = null;

        foreach (var binding in MyPlayerCollectionPatch.AccessGuests)
        {
            var player = MySession.Static.Players.GetPlayerById(
                new MyPlayer.PlayerId(binding.Key, 0)
            );
            if (player?.Identity == null)
                continue;
            var guest = binding.Value;
            var boundary = ready && lobby.Grid == guest.GridId ? zone : null;
            var arrival = new Vector3D(guest.X, guest.Y, guest.Z);
            bool spawnRequested = MyPlayerCollectionPatch.GuestRespawns.Ready(
                binding.Key,
                ReplicationServerPatch.IsClientReady(binding.Key)
            );
            if (
                spawnRequested
                && SpaceEngineers.Game.World.MySpaceRespawnComponent.TryFindExistingCharacter(
                    player
                )
            )
            {
                MyPlayerCollectionPatch.GuestRespawns.Clear(binding.Key);
                spawnRequested = false;
            }
            var character = player.Character;
            if (character is { IsDead: false })
            {
                var current = character.PositionComp.GetPosition();
                if (InsideAccessLobby(boundary, current, arrival))
                    continue;
                if (ClusterRuntime.IsFrozen(character.GetTopMostParent().EntityId))
                    continue;
            }
            if (boundary != null && !boundary.Contains(arrival))
                arrival = boundary.PositionComp.GetPosition();
            // The station owner checked this landing. On another node the station itself is
            // absent; the Gateway records a directed move so co-location brings the character to it.
            if (character == null || character.IsDead)
            {
                // A reconnect or handover must let the native respawn path reclaim the saved body.
                if (
                    !spawnRequested
                    || player.SavedCharacters.Any(saved => !saved.IsDead)
                    || character == null && guest.AwaitExistingCharacter
                )
                    continue;
                if (boundary == null || !CanAttachGuest(guest))
                    continue;
                var spawn = LobbySpawnPose(guest.GridId);
                // The owner always checks the block again. A guest already on another node
                // (e.g. access revoked while playing) uses the station owner's reported landing.
                if (s_spawnGrid != null && !spawn.HasValue)
                    continue;
                if (LandingNear(spawn?.Translation ?? arrival, boundary) is not { } landing)
                    continue;
                var orientation = spawn ?? boundary.WorldMatrix;
                var pose = MatrixD.CreateWorld(landing, orientation.Forward, orientation.Up);
                player.SpawnAt(pose, Vector3.Zero, null, null, findFreePlace: false);
                if (player.Character is not { IsDead: false } spawned)
                    continue;
                MyPlayerCollectionPatch.GuestRespawns.Clear(binding.Key);
                MySession.SendVicinityInformation(spawned.EntityId, new EndpointId(binding.Key));
                // Vanilla's scripted spawn does the same: dismiss a respawn screen the client may still show.
                MyMultiplayer.RaiseStaticEvent(
                    (IMyEventOwner s) => MyVisualScriptLogicProvider.CloseRespawnScreen,
                    new EndpointId(binding.Key)
                );
                continue;
            }
            if (character.Parent is MyCockpit seat)
                seat.RemovePilot();
            if (character.IsOnLadder)
                character.GetOffLadder();
            var moved = character.WorldMatrix;
            moved.Translation = LandingNear(arrival, boundary) ?? arrival;
            character.Physics?.ClearSpeed();
            character.Teleport(moved);
        }
    }

    /// <summary>
    /// The guest landing when this node serves the lobby station, for !lobby; null on any other node or when the
    /// station has no working respawn block or free space near it. Game thread.
    /// </summary>
    internal static Vector3D? LocalLobbyLanding()
    {
        Lobby lobby;
        lock (Gate)
            lobby =
                s_newest?.Generation == ClusterRuntime.AuthorityGeneration ? s_newest.Lobby : null;
        return
            lobby != null
            && TryZone(lobby, out var zone)
            && s_spawnGrid is { IsStatic: true } grid
            && grid.EntityId == lobby.Grid
            && LobbySpawnPose(grid.EntityId) is { } spawn
            ? LandingNear(spawn.Translation, zone)
            : null;
    }

    internal static bool InsideAccessLobby(MySafeZone zone, Vector3D current, Vector3D arrival) =>
        zone?.Contains(current) ?? Vector3D.DistanceSquared(current, arrival) < 4;

    private static Vector3D? LandingNear(Vector3D position, MySafeZone zone)
    {
        var free = MyEntities.FindFreePlace(position, 1, 32, 8, 1, allowSafezones: true);
        return free.HasValue && (zone == null || zone.Contains(free.Value)) ? free : null;
    }

    private static void AcknowledgeTravel(Queued queued, string response)
    {
        if (queued.Request.Op == "Travel" && s_travelDirectory != null)
            File.Delete(Path.Combine(s_travelDirectory, queued.OperationId + ".json"));
        if (LobbyExits.TryGetValue(queued.Request.Player, out var exit) && exit.Travel == queued)
            Sandbox.MySandboxGame.Static?.Invoke(
                () => CompleteLobbyExit(exit, !string.IsNullOrEmpty(response)),
                "Cluster lobby respawn departure"
            );
    }

    private static void OnTeleportCompleted(object message)
    {
        if (
            !Active
            || message is not MyTuple<ulong, long, long, long> trip
            || trip.Item1 == 0
            || trip.Item2 == 0
            || MySession.Static?.Players.TryGetIdentityId(trip.Item1) != trip.Item2
            || !TryPad(trip.Item3, out var source)
            || !TryPad(trip.Item4, out var destination)
        )
            return;

        lock (Gate)
        {
            if (s_newest?.Lobby is not { } lobby || !TryZone(lobby, out var zone))
                return;
            bool fromLobby = zone.Contains(source.PositionComp.GetPosition());
            bool toLobby = zone.Contains(destination.PositionComp.GetPosition());
            if (fromLobby == toLobby)
                return;
            QueueLobbyTravel(lobby, trip.Item1, departed: !toLobby);
        }
    }

    // Caller holds Gate. A completed pad trip and a respawn departure use the same durable travel ledger.
    private static Queued QueueLobbyTravel(Lobby lobby, ulong player, bool departed)
    {
        var passage = new Passage(
            ClusterRuntime.AuthorityGeneration,
            ClusterRuntime.CatalogClusterMilliseconds(),
            departed
        );
        var queued = new Queued(
            new Request("Travel", lobby.Grid, Player: player, Trip: passage),
            Guid.NewGuid()
        );
        if (s_travelDirectory != null)
        {
            string path = Path.Combine(s_travelDirectory, queued.OperationId + ".json");
            File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(queued));
            File.Move(path + ".tmp", path);
        }
        Outbox.Add(queued);
        return queued;
    }

    private static bool TryPad(long id, out MyCubeBlock block) =>
        MyEntities.TryGetEntityById(id, out block)
        && !block.MarkedForClose
        && block.BlockDefinition.Id.SubtypeName == PadSubtype;

    private static bool TryZone(Lobby lobby, out MySafeZone zone) =>
        MyEntities.TryGetEntityById(lobby.Zone, out zone)
        && !zone.MarkedForClose
        && zone.SafeZoneBlockId == 0;

    // Regular node, game thread. The native zone applies its normal outward force to these bodies.
    private static long s_entryZone;
    private static int s_lastEntryFrame;

    private sealed record EntryFilter(long Zone, HashSet<long> Bodies);

    private static volatile EntryFilter s_filter = new(0, []);
    private static readonly HashSet<ulong> InsideLastSample = [];
    private static readonly HashSet<ulong> InsideThisSample = [];

    internal static bool DeniesEntry(long zone, long body)
    {
        var filter = s_filter;
        return zone == filter.Zone && filter.Bodies.Contains(body);
    }

    private static void UpdateLobbyEntry()
    {
        int frame = MySession.Static.GameplayFrameCounter;
        if (unchecked((uint)(frame - s_lastEntryFrame)) < 8)
            return;
        s_lastEntryFrame = frame;
        lock (Gate)
        {
            var lobby = s_newest?.Lobby;
            if (s_entryZone != (lobby?.Zone ?? 0))
                InsideLastSample.Clear();
            s_entryZone = lobby?.Zone ?? 0;
            if (lobby == null || !TryZone(lobby, out var zone) || !zone.Enabled)
            {
                InsideLastSample.Clear();
                if (s_filter.Zone != 0)
                    s_filter = new(0, []);
                return;
            }
            var bodies = new HashSet<long>();
            InsideThisSample.Clear();
            foreach (var player in MySession.Static.Players.GetOnlinePlayers())
            {
                ulong user = player.Id.SteamId;
                if (
                    player.Character is not { IsDead: false } character
                    || MyPlayerCollectionPatch.AccessLobbyFor(user) != null
                    || PromotionService.HasLevel(user, MyPromoteLevel.Admin)
                )
                    continue;
                var passage = lobby.Travel.GetValueOrDefault(user);
                // Apply local completions immediately while waiting for the durable answer.
                foreach (var queued in Outbox)
                    if (
                        queued.Request.Id == lobby.Grid
                        && queued.Request.Player == user
                        && queued.Request.Trip is { } local
                        && queued != LobbyExits.GetValueOrDefault(user)?.Travel
                        && Newer(local, passage)
                    )
                        passage = local;
                if (
                    passage?.Departed != true
                    || !zone.Contains(character.PositionComp.GetPosition())
                )
                    continue;
                InsideThisSample.Add(user);
                // MagnetarMod confirms arrival three frames after moving the character.
                if (!InsideLastSample.Contains(user))
                    continue;
                var body = character.GetTopMostParent();
                if (ClusterRuntime.IsFrozen(body.EntityId))
                    continue;
                // A seat attached to a station cannot be pushed. Release only the denied rider.
                if (
                    body is MyCubeGrid seatedGrid
                    && character.Parent is MyCockpit seat
                    && MyCubeGridGroups
                        .Static.Physical.GetGroupNodes(seatedGrid)
                        .Any(g => g.IsStatic)
                )
                {
                    seat.RemovePilot();
                    bodies.Add(character.EntityId);
                    continue;
                }
                bodies.Add(body.EntityId);
                if (
                    body is MyCubeGrid grid
                    && MyCubeGridGroups.Static?.Mechanical.GetGroup(grid) is { } group
                )
                    foreach (var node in group.Nodes)
                        bodies.Add(node.NodeData.EntityId);
            }
            InsideLastSample.Clear();
            InsideLastSample.UnionWith(InsideThisSample);
            if (s_filter.Zone != lobby.Zone || !s_filter.Bodies.SetEquals(bodies))
                s_filter = new(lobby.Zone, bodies);
        }
    }
}
