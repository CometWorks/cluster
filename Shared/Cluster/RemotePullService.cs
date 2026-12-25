using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.GameSystems;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.Network;

namespace ClusterPlugin;

/// <summary>Only an authenticated client's explicit replicable request can wake a radio grid.
/// Relay enumeration, HUD publication and IGC never enter this path.</summary>
public static class RemotePullService
{
    private static readonly object Sync = new();
    private static readonly Dictionary<(Endpoint, long), Demand> Pending = new();
    private static readonly Dictionary<(ulong, long), long> LastDemand = new();
    private static readonly Dictionary<ulong, Queue<long>> WakeTimes = new();

    // The dead players who left this node, and when.
    private static readonly Dictionary<ulong, long> Left = new();
    private const long LeftMs = 60000;

    // The respawns they asked for after that.
    private static readonly Dictionary<ulong, string> LateRespawns = new();

    /// <summary>SE-3104: the room each dead player here selected last on its respawn screen (<see cref="KeepRooms"/>).</summary>
    private static readonly Dictionary<ulong, Selection> Selected = new();

    /// <summary>How long a selection is answered again: a player who left the screen open doesn't hold a base for good.</summary>
    private const long SelectedMs = 300000;

    /// <summary>A player who is alive again keeps the pin that long, as its client may still be on its way to the room.</summary>
    private const long AliveMs = 10000;

    /// <summary>A client that has had its room for so long without a break is left to the game again.</summary>
    private const long HeldMs = 60000;

    private sealed class Selection
    {
        public Preview Room;
        public long At,
            AliveSince,
            HeldSince,
            MissingSince;
        public bool Reported;
    }

    private static readonly Dictionary<string, long> Counters = new();
    private static readonly HttpClient Gateway = ClusterHttp.Client(TimeSpan.FromSeconds(120));
    private static readonly string Node =
        Environment.GetEnvironmentVariable("CLUSTER_NODE_ID") ?? string.Empty;

    private sealed class Demand
    {
        public Endpoint Sender;
        public long Entity,
            Medical,
            Interacted;
        public byte Flags;
        public bool Cancelled,
            Offline;
        public long Started = Environment.TickCount64,
            LocalSince;
    }

    internal static void Install()
    {
        ClusterRuntime.AuthorizeRegistryClient(Gateway);
        ClusterReplicationDemand.Request = Request;
        ClusterReplicationDemand.Room = NoteRoom;
        ClusterReplicationDemand.Vicinity = NoteVicinity;
    }

    private static void Count(string outcome)
    {
        lock (Sync)
            Counters[outcome] = Counters.GetValueOrDefault(outcome) + 1;
    }

    internal static object Status()
    {
        lock (Sync)
            return new
            {
                pending = Pending.Count,
                outcomes = new Dictionary<string, long>(Counters),
            };
    }

    /// <summary>SE-3063: ends the preview of the medical room that dead <paramref name="user"/> selected last and gives it
    /// to the node its session goes to (<see cref="AddPreview"/>), also when this node has shown the room already: the
    /// client's screen asks once per selected room. Null for none.</summary>
    internal static string TakePreview(ulong user)
    {
        lock (Sync)
        {
            long now = Environment.TickCount64;
            foreach (
                ulong gone in Left.Where(x => now - x.Value >= LeftMs).Select(x => x.Key).ToArray()
            )
            {
                Left.Remove(gone);
                LateRespawns.Remove(gone);
            }
            Left[user] = now;
            LateRespawns.Remove(user);
            CancelRooms(user, 0);
            if (!Selected.TryGetValue(user, out Selection last) || now - last.At >= SelectedMs)
                return null;
            Count("preview-left");
            return JsonSerializer.Serialize(last.Room);
        }
    }

    private static void CancelRooms(ulong user, long but)
    {
        foreach (
            Demand old in Pending
                .Values.Where(x => x.Sender.Id.Value == user && x.Medical != 0 && x.Entity != but)
                .ToArray()
        )
        {
            old.Cancelled = true;
            Pending.Remove((old.Sender, old.Entity));
        }
    }

    /// <summary>SE-3098: also from a client that this node has let go already. The Gateway holds its packets only from
    /// then on, and the client's screen doesn't ask again (<see cref="TakeLateRoom"/>). The game may still know the
    /// client: it forgets it with the disconnect.</summary>
    private static void NoteRoom(Endpoint sender, long entity, long medical, byte flags)
    {
        lock (Sync)
        {
            Selected[sender.Id.Value] = new Selection
            {
                Room = new Preview(entity, medical, flags),
                At = Environment.TickCount64,
            };
            CancelRooms(sender.Id.Value, entity);
        }
    }

    /// <summary>SE-3104: the respawn screen names the grid of each room the player selects here, also when it doesn't ask
    /// for the room: the client still has the grid, or asked for it last. That grid may be about to leave the client.
    /// Game thread.</summary>
    private static void NoteVicinity(ulong user, long entity)
    {
        if (!ClusterRuntime.IsClustered || ClusterRuntime.IsWorldAuthority || Alive(user))
            return;
        lock (Sync)
            if (Selected.TryGetValue(user, out Selection same) && same.Room.Entity == entity)
            {
                same.At = Environment.TickCount64;
                return;
            }
        ClusterRespawnPoint room = RespawnRegistryService.Points.FirstOrDefault(x =>
            x.GridEntityId == entity && x.Working && MaySpawnAt(x, user)
        );
        if (room == null)
            return;
        Count("room-named");
        NoteRoom(new Endpoint(new EndpointId(user), 0), entity, room.RespawnEntityId, 0);
    }

    /// <summary>SE-3104: the player pressed Respawn for this room, which is the last selection then. The screen names a
    /// selected grid only after half a second: with the one before still noted here, its session went back there.</summary>
    /// <param name="medical">0: something else than a medical room.</param>
    internal static void NoteRespawn(ulong user, long medical)
    {
        ClusterRespawnPoint room =
            medical == 0
                ? null
                : RespawnRegistryService.Points.FirstOrDefault(x => x.RespawnEntityId == medical);
        lock (Sync)
        {
            if (room != null)
            {
                if (!Selected.TryGetValue(user, out Selection same) || same.Room.Medical != medical)
                    NoteRoom(new Endpoint(new EndpointId(user), 0), room.GridEntityId, medical, 0);
            }
            else if (Selected.Remove(user))
                CancelRooms(user, 0);
        }
    }

    private static bool Alive(ulong user) =>
        MySession.Static.Players.TryGetPlayerBySteamId(user, out MyPlayer player)
        && player.Character is { IsDead: false };

    /// <summary>
    /// SE-3104, game thread, once a second: a dead player's client gets the room it selected last until it has it, and
    /// again when it loses it. The respawn screen asks at most once per selection, and its button works only while the
    /// client has the room. The request can end with a grid that is replaced or leaves, or not come at all
    /// (<see cref="NoteVicinity"/>). A room that is gone, or that the player may not use, isn't asked for again, and a grid
    /// that isn't here is called up for no longer than one request does it.
    /// </summary>
    internal static void KeepRooms()
    {
        if (MyMultiplayer.Static?.ReplicationLayer is not MyReplicationServer server)
            return;
        List<(Endpoint Client, Preview Room)> missing = new();
        lock (Sync)
        {
            long now = Environment.TickCount64;
            long callUpMs =
                Math.Clamp(ClusterConfig.GetInt("offline.callUpSeconds"), 1, 1200) * 1000L;
            foreach ((ulong user, Selection selection) in Selected.ToArray())
            {
                if (Left.ContainsKey(user))
                {
                    if (now - selection.At >= LeftMs)
                        Selected.Remove(user);
                    continue;
                }
                var endpoint = new Endpoint(new EndpointId(user), 0);
                if (
                    now - selection.At >= SelectedMs
                    || !server.m_clientStates.TryGetValue(endpoint, out MyClient client)
                )
                {
                    Selected.Remove(user);
                    continue;
                }
                Preview room = selection.Room;
                IMyReplicable grid = GhostGrids.IsShadowGrid(room.Entity)
                    ? null
                    : server.m_callback.GetReplicableByEntityId(room.Entity);
                if (Alive(user))
                {
                    CancelRooms(user, 0);
                    if (selection.AliveSince == 0)
                        selection.AliveSince = now;
                    if (now - selection.AliveSince < AliveMs)
                        continue;
                    // The client takes back only what it asked for itself.
                    if (grid != null)
                        client.PermanentReplicables.Remove(grid);
                    Selected.Remove(user);
                    continue;
                }
                bool shown = grid != null && client.Replicables.ContainsKey(grid);
                if (shown && client.PermanentReplicables.ContainsKey(grid))
                {
                    if (selection.Reported)
                        Report(user, selection, now, "has it");
                    selection.MissingSince = 0;
                    selection.Reported = false;
                    if (selection.HeldSince == 0)
                        selection.HeldSince = now;
                    else if (now - selection.HeldSince >= HeldMs)
                        Selected.Remove(user);
                    continue;
                }
                selection.HeldSince = 0;
                if (!shown)
                {
                    if (selection.MissingSince == 0)
                        selection.MissingSince = now;
                    else if (!selection.Reported && now - selection.MissingSince >= WaitsMs)
                    {
                        selection.Reported = true;
                        Report(user, selection, now, "still waits");
                    }
                }
                if (
                    !Pending.ContainsKey((endpoint, room.Entity))
                    && (grid != null || now - selection.At < callUpMs)
                    && RespawnRegistryService.Points.Any(x =>
                        x.GridEntityId == room.Entity
                        && x.RespawnEntityId == room.Medical
                        && x.Working
                        && MaySpawnAt(x, user)
                    )
                )
                    missing.Add((endpoint, room));
            }
        }
        foreach ((Endpoint client, Preview room) in missing)
        {
            Count("room-again");
            Request(client, room.Entity, true, room.Medical, 0, room.Flags);
        }
    }

    /// <summary>A dead player whose room takes longer than this is logged: its Respawn button is off meanwhile.</summary>
    private const long WaitsMs = 5000;

    private static void Report(ulong user, Selection selection, long now, string what) =>
        Console.WriteLine(
            $"[ClusterPlugin] respawn-room client={user} grid={selection.Room.Entity} room={selection.Room.Medical} {what} after {(now - selection.MissingSince) / 1000.0:f1} s"
        );

    /// <summary>The room <paramref name="user"/> selected after <see cref="TakePreview"/>, null for none. The Gateway
    /// asks once the client is detached: its last packets came before that.</summary>
    internal static string TakeLateRoom(ulong user)
    {
        lock (Sync)
        {
            bool left = Left.Remove(user, out long at);
            if (!Selected.Remove(user, out Selection last) || !left || last.At < at)
                return null;
            Count("preview-late");
            return JsonSerializer.Serialize(last.Room);
        }
    }

    /// <summary>This node has let dead <paramref name="user"/> go to another one.</summary>
    internal static bool IsLeaving(ulong user)
    {
        lock (Sync)
            return Left.TryGetValue(user, out long at) && Environment.TickCount64 - at < LeftMs;
    }

    internal static void LeaveLateRespawn(ulong user, string respawn)
    {
        lock (Sync)
            LateRespawns[user] = respawn;
    }

    /// <summary>The respawn <paramref name="user"/> asked for after <see cref="TakePreview"/>, null for none. To be taken
    /// before <see cref="TakeLateRoom"/>.</summary>
    internal static string TakeLateRespawn(ulong user)
    {
        lock (Sync)
            return LateRespawns.Remove(user, out string respawn) ? respawn : null;
    }

    /// <summary><paramref name="user"/> is here again: what it selected on its last way out is void, and a respawn it asked
    /// for goes on here.</summary>
    internal static void ForgetLateRoom(ulong user)
    {
        string respawn = TakeLateRespawn(user);
        lock (Sync)
        {
            Left.Remove(user);
            Selected.Remove(user);
        }
        if (respawn != null)
            RespawnRegistryService.AddPending(respawn);
    }

    /// <summary>Goes on with a preview another node held for a client that came here.</summary>
    internal static void AddPreview(ulong user, string taken)
    {
        Preview preview = JsonSerializer.Deserialize<Preview>(taken);
        Count("preview-came");
        var client = new Endpoint(new EndpointId(user), 0);
        NoteRoom(client, preview.Entity, preview.Medical, preview.Flags);
        Request(client, preview.Entity, true, preview.Medical, 0, preview.Flags);
    }

    private sealed record Preview(long Entity, long Medical, byte Flags);

    internal static (ulong User, long Entity)[] WaitingUsers()
    {
        lock (Sync)
            return Pending
                .Values.Where(p => !p.Cancelled && p.Medical == 0 && p.Offline)
                .Select(p => (p.Sender.Id.Value, p.Entity))
                .ToArray();
    }

    private static void Request(
        Endpoint sender,
        long entity,
        bool add,
        long medical,
        long interacted,
        byte flags
    )
    {
        if (!ClusterRuntime.IsClustered || ClusterRuntime.IsWorldAuthority || entity == 0)
            return;
        lock (Sync)
        {
            var key = (sender, entity);
            if (!add)
            {
                if (
                    Selected.TryGetValue(sender.Id.Value, out Selection left)
                    && left.Room.Entity == entity
                )
                    Selected.Remove(sender.Id.Value);
                if (Pending.Remove(key, out Demand cancelled))
                    cancelled.Cancelled = true;
                return;
            }
            if (
                Pending.TryGetValue(key, out Demand same)
                && (medical == 0 || same.Medical == medical)
            )
                return;
            // The respawn screen asks once for the room a dead player selects and keeps its button disabled until the
            // client has it. So a room is never refused: it replaces what the player waited for before, however soon.
            if (medical != 0)
                foreach (
                    Demand old in Pending
                        .Values.Where(x => x.Sender.Id.Value == sender.Id.Value)
                        .ToArray()
                )
                {
                    old.Cancelled = true;
                    Pending.Remove((old.Sender, old.Entity));
                }
            else if (Pending.Values.Any(x => x.Sender.Id.Value == sender.Id.Value))
            {
                Count("refused-rate");
                return;
            }
            long now = Environment.TickCount64;
            var cooldownKey = (sender.Id.Value, entity);
            if (
                medical == 0
                && LastDemand.TryGetValue(cooldownKey, out long last)
                && now - last < 10000
            )
                return;
            foreach (
                var old in LastDemand
                    .Where(x => now - x.Value >= 60000)
                    .Select(x => x.Key)
                    .ToArray()
            )
                LastDemand.Remove(old);
            LastDemand[cooldownKey] = now;
            Demand demand = new()
            {
                Sender = sender,
                Entity = entity,
                Medical = medical,
                Interacted = interacted,
                Flags = flags,
            };
            Pending[key] = demand;
            _ = Run(demand);
        }
    }

    // Every read of the engine and the final cancellation check/replay run together on the game thread.
    private static async Task<T> OnGame<T>(Demand demand, Func<T> action)
    {
        var completion = new TaskCompletionSource<T>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        Sandbox.MySandboxGame.Static.Invoke(
            () =>
            {
                try
                {
                    lock (Sync)
                    {
                        if (
                            demand.Cancelled
                            || !Pending.TryGetValue((demand.Sender, demand.Entity), out var current)
                            || current != demand
                            || MyMultiplayer.Static?.ReplicationLayer
                                is not MyReplicationServer server
                            || !server.m_clientStates.ContainsKey(demand.Sender)
                        )
                            throw new OperationCanceledException();
                        completion.TrySetResult(action());
                    }
                }
                catch (Exception e)
                {
                    completion.TrySetException(e);
                }
            },
            "RemotePullService"
        );
        return await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static async Task Run(Demand demand)
    {
        try
        {
            int seconds = Math.Clamp(ClusterConfig.GetInt("offline.callUpSeconds"), 1, 1200);
            long nextLoad = 0,
                nextNotice =
                    demand.Started + ClusterConfig.GetInt("offline.callUpNoticeSeconds") * 1000L;
            bool pulling = false;
            while (Environment.TickCount64 - demand.Started < seconds * 1000L)
            {
                int replay = await OnGame(
                    demand,
                    () =>
                    {
                        var server = (MyReplicationServer)MyMultiplayer.Static.ReplicationLayer;
                        if (
                            // SE-3098: a room's preview may be a ghost, but a shadow is about to be replaced. If its
                            // unit doesn't come after all, it is a ghost again.
                            (
                                demand.Medical == 0
                                    ? GhostGrids.IsGhostGrid(demand.Entity)
                                    : GhostGrids.IsShadowGrid(demand.Entity)
                            )
                            || server.m_callback.GetReplicableByEntityId(demand.Entity) == null
                        )
                            return 0;
                        return server.ReplayRequest(
                            demand.Entity,
                            demand.Medical,
                            demand.Interacted,
                            demand.Flags,
                            demand.Sender
                        )
                            ? 1
                            : 2;
                    }
                );
                if (replay == 1)
                {
                    Count("accepted");
                    return;
                }
                if (replay == 2)
                {
                    if (demand.LocalSince == 0)
                        demand.LocalSince = Environment.TickCount64;
                    // A newly registered grid's antenna receivers can lag its replicable by Update100.
                    if (demand.Medical == 0 && Environment.TickCount64 - demand.LocalSince >= 3000)
                    {
                        Count("refused-rights");
                        await Notice(demand, true);
                        return;
                    }
                }
                AntennaGraphEntry entry = AntennaGraphService
                    .Entries()
                    .FirstOrDefault(x => x.GridEntityId == demand.Entity && x.Origin != Node);
                if (demand.Medical != 0)
                {
                    ClusterRespawnPoint point = await OnGame(
                        demand,
                        () =>
                            RespawnRegistryService.Points.FirstOrDefault(x =>
                                x.RespawnEntityId == demand.Medical
                                && x.GridEntityId == demand.Entity
                                && x.Working
                                && MaySpawnAt(x, demand.Sender.Id.Value)
                            )
                    );
                    // SE-2936: a unit's room is previewed where the client is. Summon the unit here, like a respawn
                    // there does, and replay the demand once it is simulated here. SE-3063: the client goes to a unit
                    // that stays where it is, and takes the demand along (TakePreview): its respawn button works only
                    // once it has the room.
                    if (
                        point != null
                        && UnitRespawns.UnitOfOrigin(point.Origin) is var unit and not 0
                    )
                        UnitRespawns.Summon(unit, demand.Sender.Id.Value);
                }
                else if (entry != null && OfflineUnitService.IsOffline(entry.Origin))
                {
                    if (!demand.Offline)
                    {
                        string refusal = await OnGame(demand, () => Admit(demand, entry));
                        if (refusal != null)
                        {
                            Count(refusal);
                            await Notice(demand, true);
                            return;
                        }
                    }
                    if (Environment.TickCount64 >= nextLoad)
                    {
                        // Revalidate reach/access on every renewed demand: a stale click is not an authorization lease.
                        bool reachable = await OnGame(
                            demand,
                            () => CanReach(demand.Sender.Id.Value, entry)
                        );
                        if (!reachable)
                        {
                            Count("refused-reach");
                            await Notice(demand, true);
                            return;
                        }
                        await OnGame(
                            demand,
                            () =>
                            {
                                // SE-2941: an offline unit's antenna loads the unit here.
                                OfflineUnitService.RequestLoad(entry.Origin, Node, "remote");
                                return true;
                            }
                        );
                        nextLoad = Environment.TickCount64 + 15000;
                    }
                }
                else if (demand.Medical == 0 && entry != null && !pulling)
                {
                    pulling = true;
                    string refusal = await Pull(demand, entry.Origin);
                    if (refusal != null)
                    {
                        Count(refusal);
                        await Notice(demand, true, refusal == StaysHome);
                        return;
                    }
                }
                if (demand.Medical == 0 && Environment.TickCount64 >= nextNotice)
                {
                    await Notice(demand, false);
                    nextNotice = Environment.TickCount64 + 10000;
                }
                await Task.Delay(1000);
            }
            Count("timeout");
            if (demand.Medical == 0)
                await Notice(demand, true);
        }
        catch (OperationCanceledException)
        {
            Count("cancelled");
        }
        catch (Exception e)
        {
            Count("failed");
            Console.WriteLine(
                "[ClusterPlugin] remote request failed: " + SecretRedactor.Redact(e.Message)
            );
            try
            {
                if (demand.Medical == 0)
                    await Notice(demand, true);
            }
            catch (Exception)
            { /* client left or game thread unavailable */
            }
        }
        finally
        {
            lock (Sync)
            {
                demand.Cancelled = true;
                if (
                    Pending.TryGetValue((demand.Sender, demand.Entity), out var current)
                    && current == demand
                )
                    Pending.Remove((demand.Sender, demand.Entity));
            }
        }
    }

    private static string Admit(Demand demand, AntennaGraphEntry entry)
    {
        if (!ClusterConfig.GetBool("offline.callUp"))
            return "disabled";
        if (!CanReach(demand.Sender.Id.Value, entry))
            return "refused-reach";
        lock (Sync)
        {
            ulong user = demand.Sender.Id.Value;
            if (Pending.Values.Any(x => x != demand && x.Sender.Id.Value == user && x.Offline))
                return "refused-rate";
            if (!WakeTimes.TryGetValue(user, out var times))
                WakeTimes[user] = times = new();
            long now = Environment.TickCount64;
            while (times.Count > 0 && now - times.Peek() >= 60000)
                times.Dequeue();
            if (times.Count >= ClusterConfig.GetInt("offline.callUpPerMinute"))
                return "refused-rate";
            times.Enqueue(now);
            demand.Offline = true;
            foreach (
                ulong old in WakeTimes
                    .Where(x => x.Value.Count == 0 || now - x.Value.Last() >= 60000)
                    .Select(x => x.Key)
                    .ToArray()
            )
                WakeTimes.Remove(old);
            return null;
        }
    }

    internal static bool CanReach(ulong user, AntennaGraphEntry entry)
    {
        if (PromotionService.IsModerator(user))
            return true;
        MySession.Static.Players.TryGetPlayerBySteamId(user, out MyPlayer player);
        if (player?.Identity == null)
            return false;
        var origins = new List<MyEntity>();
        if (player.Character != null)
            origins.Add(player.Character);
        if (player.Controller?.ControlledEntity?.Entity is MyEntity controlled)
            origins.Add(controlled);
        foreach (
            var broadcaster in MyAntennaSystem.Static.GetAllRelayedBroadcasters(
                origins,
                player.Identity.IdentityId,
                mutual: true
            )
        )
        {
            if (!broadcaster.CanBeUsedByPlayer(player.Identity.IdentityId))
                continue;
            var reachable = AntennaGraphService
                .Entries()
                .FirstOrDefault(e =>
                    e.GridEntityId == entry.GridEntityId
                    && e.Origin == entry.Origin
                    && e.AntennaEntityId == broadcaster.AntennaEntityId
                );
            if (reachable == null)
                continue;
            var proxy = AntennaGraphCodec.ReadBuilderShared(reachable);
            if (
                MyIDModule
                    .GetRelationPlayerBlock(proxy.Owner, player.Identity.IdentityId, proxy.Share)
                    .IsFriendly()
                || proxy.HasRemote
                    && MyIDModule
                        .GetRelationPlayerBlock(
                            proxy.MainRemoteOwner ?? 0,
                            player.Identity.IdentityId,
                            proxy.MainRemoteSharing
                        )
                        .IsFriendly()
            )
                return true;
        }
        return false;
    }

    private const string StaysHome = "stays-home";

    private static Task<bool> Notice(Demand demand, bool failed, bool staysHome = false) =>
        OnGame(
            demand,
            () =>
            {
                long identity = MySession.Static.Players.TryGetIdentityId(demand.Sender.Id.Value);
                if (identity != 0)
                    MyVisualScriptLogicProvider.ShowNotification(
                        staysHome ? "This station runs on another server. Come closer to use it."
                            : failed ? "Remote connection failed"
                            : "Establishing remote connection...",
                        5000,
                        failed ? "Red" : "White",
                        identity
                    );
                return true;
            }
        );

    private static async Task<string> Pull(Demand demand, string origin)
    {
        (_, string control) = SpawnDirectorService.ResolveNodeControl(origin);
        string payload = await Gateway.GetStringAsync(
            control.TrimEnd('/') + "/cluster/partition-of?entity=" + demand.Entity
        );
        GridUnit of = JsonSerializer.Deserialize<GridUnit>(payload);
        // SE-2941: a unit grid comes by its unit: placement grants the unit to this node and flips it, and the demand's
        // replay succeeds once it is simulated here. The demand waits for that like for an offline load.
        long unit = of?.unit ?? 0;
        if (unit <= 0)
            return "unit-unknown";
        await OnGame(demand, () => true);
        string to = await OfflineUnitService.Summon(unit, Node, "remote");
        Console.WriteLine(
            $"[ClusterPlugin] remote pull grid={demand.Entity} origin={origin} via=antenna unit={unit} client={demand.Sender.Id.Value} summoned to={to}"
        );
        return to == null || to == Node ? null : StaysHome;
    }

    private static bool MaySpawnAt(ClusterRespawnPoint point, ulong user)
    {
        if (point.SetFactionToSpawnee || PromotionService.IsModerator(user))
            return true;
        if (
            MySession.Static.RemoteAdminSettings.TryGetValue(user, out AdminSettingsEnum settings)
            && (settings & AdminSettingsEnum.UseTerminals) != 0
        )
            return true;
        long identity = MySession.Static.Players.TryGetIdentityId(user);
        return identity > 0
            && MyIDModule
                .GetRelationPlayerBlock(
                    point.OwnerIdentityId,
                    identity,
                    (MyOwnershipShareModeEnum)point.ShareMode
                )
                .IsFriendly();
    }

    private sealed record GridUnit(long unit = 0);
}
