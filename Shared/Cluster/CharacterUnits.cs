using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Sandbox.Engine.Networking;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.Replication;
using Sandbox.Game.World;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.Network;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRage.Utils;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-2940: a player's character is a unit of its own (SE-2837): the node that holds the body reports it to the Registry
/// in its heartbeat (<see cref="Reports"/>), with the unit it sits in or stands on (its carrier), and the client is
/// routed by that. A body aboard a unit goes with the unit when it flips (SE-2861): at T the owner sends every body
/// aboard with the final state (<see cref="AtStop"/>; a pilot rides in its seat's builder) and asks the Gateway to
/// follow, which takes the client's view from here (<c>/cluster/character-release</c>), brings a standing body to the
/// target (<c>/cluster/character-arrive</c>), switches the session and lets this node drop its copy
/// (<c>/cluster/character-drop</c>). Until then this node keeps the body and the session, so vanilla doesn't take the
/// player for bodyless (the model's MarkSent). Models/CharacterUnits holds the rules.
/// </summary>
internal static partial class CharacterUnits
{
    private static readonly HttpClient Gateway = ClusterHttp.Client(TimeSpan.FromSeconds(15));
    private static readonly string GatewayRoot = Environment
        .GetEnvironmentVariable("CLUSTER_GATEWAY_REGISTRY")
        ?.TrimEnd('/');
    private static readonly string Node =
        Environment.GetEnvironmentVariable("CLUSTER_NODE_ID") ?? string.Empty;

    /// <summary>A body this node sent with a unit's final state at T, kept until the Gateway's follow drops it.</summary>
    private sealed class SentBody
    {
        public ulong Client;
        public long Identity;
        public long Character;
        public long Unit;
        public long Grant;
        public string Target;
        public bool Seated;
        public bool Online;

        // What the client controls: the seat's grid for a pilot (the replication layer's controlled entity), else the
        // body.
        public long Controlled;

        // A standing body of a player who is offline: taken at T and closed then (nobody keeps it on its feet here).
        public string Builder;

        // Where an online player's standing body was at T (AtStop), or on its ship's ghost since (HoldSent): it is held
        // there until it goes, and the release hands over the live body at this pose.
        public MatrixD? Pose;
        public Vector3 Velocity;

        // SE-3032: the same on its ship, which flies on meanwhile. Null: only the place in the world counts.
        public GridPlace Place;
        public long SentMs;

        // When this node last asked the Gateway for the follow of a body sent with a unit.
        public long AskedMs;

        /// <summary>When this node was first seen to own the unit again without its grids; 0 = not.</summary>
        public long AwaitsSinceMs;

        // The lethal hit came after a release.
        public bool DeathLate;

        // SE-2943: the Gateway took the body (character-release).
        public bool Released;

        // SE-2966: the lethal hit the body took while sent (DefersDeath).
        public MyDamageInformation? Death;
    }

    /// <summary>SE-2966, game thread: the deaths that came with a body from its source: each is applied once the
    /// player controls the body here, so that the client sees it and gets its respawn screen.</summary>
    private static readonly Dictionary<
        ulong,
        (long Character, MyDamageInformation Damage, long At)
    > Dying = new();

    /// <summary>A death that came with a body whose player does not take control within this is applied without.</summary>
    private const long DeathPatienceMs = 15_000;

    /// <summary>SE-2943: a body alone sent by the Gateway that it neither drops nor keeps within this is settled here: one
    /// never released stays, one released is dropped (the target has it).</summary>
    private const long SendPatienceMs = 120_000;

    /// <summary>A standing body waits this long for its resumed ship to be built here.</summary>
    private const long AwaitGridsMs = 90_000;

    private static readonly ConcurrentDictionary<ulong, SentBody> Sent = new();

    /// <summary>Game thread: the last save of each body the Registry acknowledged: body, online then, when, and the unit
    /// it was aboard (0: alone). A save goes with every report until a heartbeat answer acknowledges it (the Registry answers after its commit).</summary>
    private static readonly Dictionary<
        ulong,
        (long Character, bool Online, long At, long Carrier)
    > Saves = new();

    private static Dictionary<ulong, (long Unit, long Character, long Seat)> Aboard = new();

    private sealed record Sampled(
        object[] Reports,
        (ulong Client, long Character, bool Online, long At, long Carrier)[] Saves,
        bool Final,
        long AsOf
    );

    private static Sampled m_reports = new(
        Array.Empty<object>(),
        Array.Empty<(ulong, long, bool, long, long)>(),
        false,
        0
    );

    /// <summary>The Registry's clock in its last heartbeat answer. A sample taken now is not older than that.</summary>
    private static long m_registryMs;

    internal static void OnRegistryTime(long registryMs) =>
        Volatile.Write(ref m_registryMs, registryMs);

    private static Sampled m_posted;
    private static readonly ConcurrentQueue<(
        ulong Client,
        long Character,
        bool Online,
        long At,
        long Carrier
    )> Acknowledged = new();
    private static long m_sent,
        m_released,
        m_arrived,
        m_dropped,
        m_kept,
        m_saves,
        m_hops,
        m_followFailures;

    /// <summary>A body stands on a unit when it is inside a grid's box grown by this much.</summary>
    private const double StandMeters = 3;

    internal static void Install() => ClusterRuntime.AuthorizeRegistryClient(Gateway);

    /// <summary>Any thread: the last sample for the next heartbeat, which <see cref="Acknowledge"/> then counts as
    /// received.</summary>
    internal static object[] Post()
    {
        Sampled sampled = Volatile.Read(ref m_reports);
        Volatile.Write(ref m_posted, sampled);
        return sampled.Reports;
    }

    /// <summary>The Registry's time the sample of the last <see cref="Post"/> was taken after.</summary>
    internal static long PostedAsOf => Volatile.Read(ref m_posted)?.AsOf ?? 0;

    /// <summary>The heartbeat with the last <see cref="Post"/> was answered: the Registry has committed its saves.</summary>
    internal static void Acknowledge()
    {
        if (Interlocked.Exchange(ref m_posted, null) is { } posted)
        {
            foreach (var save in posted.Saves)
                Acknowledged.Enqueue(save);
            if (posted.Final)
                Volatile.Write(ref m_finalReported, true);
        }
    }

    /// <summary>The bodies a Closed node took with a unit's final state: reported aboard it from then on, whatever is
    /// left of them here.</summary>
    private static readonly ConcurrentDictionary<
        ulong,
        (long Identity, long Character, long Unit)
    > Finals = new();
    private static long m_finalAskedMs;
    private static bool m_finalReported;

    /// <summary>The longest a Closed node waits for the Registry to take its last body reports.</summary>
    private const long FinalReportPatienceMs = 15_000;

    /// <summary>Game thread, the Closed node's final pass, before the unit's grids close: the living bodies in its final
    /// state, seated in its grids or among its loose entities.</summary>
    internal static void AtFinal(
        long unit,
        List<MyCubeGrid> grids,
        MyObjectBuilder_EntityBase[] loose
    )
    {
        MyPlayerCollection players = MySession.Static.Players;
        foreach (
            MyCharacter body in grids
                .SelectMany(grid => grid.GetFatBlocks<MyCockpit>())
                .Select(seat => seat.Pilot)
                .Concat(
                    loose.Select(builder =>
                        MyEntities.GetEntityById(builder.EntityId) as MyCharacter
                    )
                )
        )
            if (
                body is { IsDead: false }
                && RealClient(players, body.GetPlayerIdentityId()) is ulong client
            )
                Finals[client] = (body.GetPlayerIdentityId(), body.EntityId, unit);
    }

    /// <summary>Any thread, the Closed node's registry loop once its final unit saves are written: true once the Registry
    /// answered a report sampled after them, which carries a new save of every body alone. A stop closes the nodes as
    /// soon as the last player left, before that player's logoff save is sent.</summary>
    internal static bool FinalReported()
    {
        if (ClusterRuntime.IsWorldAuthority || Volatile.Read(ref m_finalReported))
            return true;
        long asked = Interlocked.CompareExchange(ref m_finalAskedMs, WallMs, 0);
        if (asked == 0 || WallMs - asked < FinalReportPatienceMs)
            return false;
        Log("the last body reports were not answered; the node goes Empty without them");
        return true;
    }

    /// <summary>Game thread: the living bodies of logged-off players in the last sample, by entity id.</summary>
    private static readonly Dictionary<long, (ulong Client, long Identity)> OfflineBodies = new();

    /// <summary>SE-3100, game thread: bodies of logged-off players that a plugin, an admin or the game removed here, by
    /// client. Reported dead by entity id for <see cref="RemovedReportMs"/>, which ends the Registry's row and its save
    /// of a body alone: a node that took over later would bring the body back from it. The Registry takes the report for
    /// the body its row names only, so repeats and a new life of the player are safe.</summary>
    private static readonly Dictionary<ulong, (long Identity, long Character, long At)> Removed =
        new();

    /// <summary>Longer than a Registry restart: a heartbeat without an answer is not noticed here.</summary>
    private const long RemovedReportMs = 300_000;

    /// <summary>Game thread: a body closes. Inside <see cref="ClusterCloseScope"/> the cluster closes it, and it lives on in
    /// a save or on another node.</summary>
    internal static void OnMarkedForClose(VRage.ModAPI.IMyEntity entity)
    {
        if (
            ClusterCloseScope.Active
            || MyEntities.IsClosingAll
            || !ClusterRuntime.IsServing
            || entity is not MyCharacter { IsDead: false } body
            || GhostCharacters.IsGhost(body)
            || !OfflineBodies.TryGetValue(body.EntityId, out var player)
            || Sent.ContainsKey(player.Client)
            || ReplicationServerPatch.HasClient(player.Client)
        )
            return;
        Removed[player.Client] = (player.Identity, body.EntityId, WallMs);
        Log($"body {body.EntityId} of the logged-off client {player.Client} was removed here");
    }

    private static long WallMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>SE-2946 gap 10 (T-0179): how long after a follow's release (source) or bind (target) the client's leave
    /// or join counts as that follow, so its "left"/"joined" toast is not shown. The session moves within about a
    /// second; a real login or logout later than this is announced as usual.</summary>
    private const long TraversalMs = 15_000;

    /// <summary>SE-3241: as <see cref="TraversalMs"/>, on the source. The client leaves once the Gateway has its view, and
    /// that may take 30 s.</summary>
    private const long LeavingMs = 45_000;

    private static readonly ConcurrentDictionary<ulong, long> Leaving = new();
    private static readonly ConcurrentDictionary<ulong, long> Arriving = new();

    /// <summary>Game thread: the client's body went with the unit, and the client follows it.</summary>
    internal static bool GoesWith(ulong client, long unit) =>
        Sent.TryGetValue(client, out SentBody sent) && sent.Unit == unit && sent.Online;

    /// <summary>Game thread, SE-3116: a player's body went with the unit, and the body and the client's view are still
    /// here: the Gateway hasn't moved the client yet, or hasn't had the body dropped. Not for good (<see cref="IsSent"/>):
    /// the caller has to limit it.</summary>
    internal static bool Leaves(long unit)
    {
        // A handful of entries: walked in place, no snapshot.
        foreach (KeyValuePair<ulong, SentBody> pair in Sent)
            if (pair.Value.Unit == unit)
                return true;
        return false;
    }

    /// <summary>The client's body left with a unit, or alone, and the Gateway hasn't said yet that its session followed.
    /// Not for good: a Gateway that restarted, or whose answer got lost, may never say it.</summary>
    internal static bool IsSent(ulong client) =>
        Sent.TryGetValue(client, out SentBody sent) && WallMs - sent.SentMs < SwitchLimitMs;

    /// <summary>Longer than the Gateway follows a unit before it reconnects the client: 30 s for the unit's start, 20 s for
    /// a target that isn't ready, 10 s for each node call between.</summary>
    private const long SwitchLimitMs = 90_000;

    /// <summary>Game thread: the state with this node's own network ids of the body and what the client controls. The adopt
    /// checks the client's bindings against them.</summary>
    internal static void Bind(ClientHandoverState snapshot)
    {
        if (
            KeptView.Enabled
            && MyEntities.TryGetEntityById(snapshot.CharacterEntityId, out MyCharacter body, false)
        )
            LeaveOldShip(
                snapshot,
                body.Parent is not MyCockpit seat ? body.EntityId
                    : IsSimulated(seat.CubeGrid) ? seat.CubeGrid.EntityId
                    : 0
            );
        snapshot.ControlledReplicableId = ReplicationServerPatch.NetworkIdOf(
            snapshot.ControlledEntityId
        );
        snapshot.CharacterReplicableId = ReplicationServerPatch.NetworkIdOf(
            snapshot.CharacterEntityId
        );
    }

    /// <summary>
    /// SE-3143: the client's view was taken when its ship left. When the ship broke apart since, the body came back in a
    /// piece of it, or on its feet, and the client controls that instead. Only for a body that sat in the ship the view
    /// names. The node it comes from says so: its copy of the ship may have lost the seat before the view was taken, and
    /// the body then stands in that view, or is missing.
    /// </summary>
    /// <param name="now">What the body controls here: the grid of its seat or itself. 0: not known.</param>
    internal static void LeaveOldShip(ClientHandoverState view, long now)
    {
        long ship = view.ControlledEntityId;
        if (!view.Seated || ship == 0 || now == 0 || now == ship)
            return;
        view.LeftGrid = ship;
        view.ControlledEntityId = now;
        Log(
            $"character {view.CharacterEntityId} is no longer in the ship {ship} its client has it in, but in {now}"
        );
    }

    /// <summary>The client's session leaves this node with its body (a flip's follow, a hop or a send).</summary>
    internal static bool IsLeaving(ulong client) =>
        Leaving.TryGetValue(client, out long at) && WallMs - at < LeavingMs;

    /// <summary>The client's session comes to this node with its body (a flip's follow, a hop or a send).</summary>
    internal static bool IsArriving(ulong client) =>
        Arriving.TryGetValue(client, out long at) && WallMs - at < TraversalMs;

    private static void Log(string message) =>
        VRage.Utils.MyLog.Default?.WriteLineAndConsole("[ClusterPlugin] character: " + message);

    /// <summary>Game thread, once a second (<see cref="RespawnRegistryService.Update"/>): samples the bodies here.</summary>
    internal static void Update()
    {
        if (ClusterRuntime.IsWorldAuthority || MySession.Static?.Players == null)
            return;
        long asOf = Volatile.Read(ref m_registryMs);
        KeepOrForget();
        while (Acknowledged.TryDequeue(out var acknowledged))
            if (
                !Saves.TryGetValue(acknowledged.Client, out var known)
                || known.At < acknowledged.At
            )
                Saves[acknowledged.Client] = (
                    acknowledged.Character,
                    acknowledged.Online,
                    acknowledged.At,
                    acknowledged.Carrier
                );
        var aboard = new Dictionary<ulong, (long Unit, long Character, long Seat)>();
        var pending = new List<(ulong, long, bool, long, long)>();
        long at = WallMs;
        double fastMps = ClusterConfig.GetInt("unit.fastMps");
        bool final = Interlocked.Read(ref m_finalAskedMs) != 0;
        long saveMs = final ? 0 : ClusterConfig.GetInt("unit.saveSeconds") * 1000L;
        List<(long Unit, BoundingBoxD Box)> boxes = CarrierBoxes();
        Dictionary<long, object> reports = new Dictionary<long, object>();
        HashSet<ulong> reported = new HashSet<ulong>();
        OfflineBodies.Clear();
        MyPlayerCollection players = MySession.Static.Players;

        void Add(ulong client, long identity, MyCharacter body, bool online, bool dead)
        {
            if (client == 0 || !reported.Add(client))
                return;
            if (Sent.TryGetValue(client, out SentBody sent))
            {
                reports[identity] = Report(
                    client,
                    identity,
                    sent.Character,
                    sent.Unit,
                    online,
                    false,
                    true,
                    at,
                    default,
                    0,
                    false,
                    sentAt: sent.SentMs
                );
                return;
            }
            if (Finals.TryGetValue(client, out var taken))
            {
                reports[identity] = Report(
                    client,
                    taken.Identity,
                    taken.Character,
                    taken.Unit,
                    online,
                    false,
                    false,
                    at,
                    default,
                    0,
                    false
                );
                return;
            }
            if (dead || body == null)
            {
                // The body of an offline player names itself: it may be an older life's, whose player lives elsewhere.
                if (online || body != null)
                    reports[identity] = Report(
                        client,
                        identity,
                        online ? 0 : body.EntityId,
                        0,
                        online,
                        true,
                        false,
                        at,
                        default,
                        0,
                        false
                    );
                return;
            }
            if (!online)
                OfflineBodies[body.EntityId] = (client, identity);
            long carrier = CarrierOf(body, boxes);
            MyEntity moving = body.GetTopMostParent() ?? body;
            double speed = moving.Physics?.LinearVelocity.Length() ?? 0;
            // A body alone has no unit save to live in: the Registry keeps one of its own, refreshed as often as a
            // unit's, and at once when the body steps off a unit or its player logs off or on. SE-2982: the first report
            // aboard a unit brings one too, since the unit's next save, the first with the body, comes later. The Registry
            // drops it once it has that one.
            string save = null;
            if (
                !Saves.TryGetValue(client, out var last)
                || last.Character != body.EntityId
                || last.Carrier != carrier
                || carrier == 0 && (last.Online != online || at - last.At >= saveMs)
            )
            {
                save = Serialize(body);
                pending.Add((client, body.EntityId, online, at, carrier));
                Interlocked.Increment(ref m_saves);
            }
            if (carrier != 0)
                aboard[client] = (carrier, body.EntityId, body.Parent?.EntityId ?? 0);
            reports[identity] = Report(
                client,
                identity,
                body.EntityId,
                carrier,
                online,
                false,
                false,
                at,
                body.PositionComp.GetPosition(),
                speed,
                speed >= fastMps,
                save,
                floorNode: GhostFloors.Of(body.EntityId)?.Node
            );
        }

        foreach (MyPlayer player in players.GetOnlinePlayers())
        {
            // A player whose client is attached to another node is only mirrored here: its body, if this node holds
            // it, is reported below like a logged-off one, and nothing is said of its death.
            if (
                !player.IsRealPlayer
                || player.Identity == null
                || !ReplicationServerPatch.HasClient(player.Id.SteamId)
            )
                continue;
            // SE-2982: right after a login the game has not given the player its body yet. A living one here is no death.
            MyCharacter body =
                player.Character
                ?? Bodies()
                    .FirstOrDefault(x =>
                        !x.IsDead && x.GetPlayerIdentityId() == player.Identity.IdentityId
                    );
            Add(
                player.Id.SteamId,
                player.Identity.IdentityId,
                body,
                true,
                body == null || body.IsDead
            );
        }
        // The bodies of players who are not online here: logged off, or online on another node.
        foreach (MyCharacter body in Bodies().OrderBy(body => body.IsDead))
        {
            long identity = body.GetPlayerIdentityId();
            if (identity == 0 || RealClient(players, identity) is not ulong client)
                continue;
            Add(client, identity, body, false, body.IsDead);
        }
        foreach (SentBody sent in Sent.Values)
            Add(sent.Client, sent.Identity, null, sent.Online, false);
        foreach (var (client, taken) in Finals)
            Add(client, taken.Identity, null, false, false);
        foreach (var (client, body) in Removed.ToArray())
            if (at - body.At > RemovedReportMs || !reported.Add(client))
                Removed.Remove(client);
            else
                reports[body.Identity] = Report(
                    client,
                    body.Identity,
                    body.Character,
                    0,
                    false,
                    true,
                    false,
                    at,
                    default,
                    0,
                    false
                );
        foreach (ulong gone in Saves.Keys.Where(client => !reported.Contains(client)).ToList())
            Saves.Remove(gone);
        // A pilot lives in the seat builder, a standing body in the loose entities. Both ends of a
        // move need a new save, even when the grids and their cargo haven't changed.
        foreach (var (client, previous) in Aboard)
            if (!aboard.TryGetValue(client, out var current) || current.Unit != previous.Unit)
                GhostGrids.CarrierChanged(previous.Unit);
        foreach (var (client, current) in aboard)
            if (!Aboard.TryGetValue(client, out var previous) || previous != current)
                GhostGrids.CarrierChanged(current.Unit);
        Aboard = aboard;
        Volatile.Write(
            ref m_reports,
            new Sampled(reports.Values.ToArray(), pending.ToArray(), final, asOf)
        );
    }

    private static object Report(
        ulong client,
        long identity,
        long character,
        long carrier,
        bool online,
        bool dead,
        bool transit,
        long at,
        Vector3D position,
        double speed,
        bool fast,
        string body = null,
        long sentAt = 0,
        string floorNode = null
    ) =>
        new
        {
            Client = client,
            Identity = identity,
            Character = character,
            Carrier = carrier,
            Online = online,
            Dead = dead,
            Transit = transit,
            At = at,
            X = position.X,
            Y = position.Y,
            Z = position.Z,
            Speed = speed,
            Fast = fast,
            Body = body,
            SentAt = sentAt,
            FloorNode = floorNode,
        };

    /// <summary>The Steam id of a real player's identity (its first serial), else null.</summary>
    private static ulong? RealClient(MyPlayerCollection players, long identity)
    {
        if (!players.TryGetPlayerId(identity, out MyPlayer.PlayerId id))
            return null;
        return id.SteamId != 0 && id.SerialId == 0 ? id.SteamId : null;
    }

    /// <summary>Every character on this node, dead ones too: standing ones (top-level entities) and pilots of seats.</summary>
    private static IEnumerable<MyCharacter> Bodies()
    {
        foreach (MyEntity entity in MyEntities.GetEntities())
        {
            if (entity is MyCharacter standing)
            {
                // SE-3032: a ghost character is another node's body. A ghost that closes is off the ghost list at once and
                // in the world until the frame ends: reported as a body of this node, it took its player's row away from
                // the node that has the body.
                if (!standing.MarkedForClose && !GhostCharacters.IsGhost(standing))
                    yield return standing;
            }
            else if (entity is MyCubeGrid grid && !GhostGrids.IsGhost(grid))
                // MyRemoteControl.Pilot can be operating the grid from a different unit.
                foreach (MyCockpit seat in grid.GetFatBlocks<MyCockpit>())
                    if (seat.Pilot is MyCharacter pilot)
                        yield return pilot;
        }
    }

    /// <summary>The heartbeat sets Parked before the game thread saves and closes the grids. Until that close,
    /// reporting a body as alone would let a join restore it separately from the ship that still holds it.</summary>
    private static List<(long Unit, BoundingBoxD Box)> CarrierBoxes()
    {
        List<(long, BoundingBoxD)> boxes = new List<(long, BoundingBoxD)>();
        foreach ((long unit, long _) in UnitService.Owned(includeParking: true))
        foreach (MyCubeGrid grid in GhostGrids.UnitGrids(unit))
            boxes.Add((unit, grid.PositionComp.WorldAABB.GetInflated(StandMeters)));
        return boxes;
    }

    /// <summary>
    /// The unit a body is aboard, or 0, among the live unit grids here: seated in one of its seats, else standing on one
    /// of its grids, else inside one of its grids' boxes grown by <see cref="StandMeters"/>. The one rule for "aboard":
    /// the flip takes these bodies along at T, the row names the unit as the carrier, and a unit that parks or unloads
    /// may keep only these in its save. Any other body is a body alone, with a Registry save of its own (game thread).
    /// </summary>
    internal static long CarrierOf(MyCharacter body) => CarrierOf(body, CarrierBoxes());

    private static long CarrierOf(MyCharacter body, List<(long Unit, BoundingBoxD Box)> boxes)
    {
        if (body.GetTopMostParent() is MyCubeGrid seatGrid && seatGrid != (MyEntity)body)
        {
            long unit = UnitService.UnitOf(seatGrid.EntityId);
            return unit != 0 && boxes.Exists(box => box.Unit == unit) ? unit : 0;
        }
        if (FloorOf(body, boxes) is var floor and not 0)
            return floor;
        // SE-3071: next to its own ship on another node's station, it stands on the station.
        if (GhostFloors.Of(body.EntityId) != null)
            return 0;
        Vector3D position = body.PositionComp.GetPosition();
        foreach ((long unit, BoundingBoxD box) in boxes)
            if (box.Contains(position) == ContainmentType.Contains)
                return unit;
        return 0;
    }

    /// <summary>The live unit here whose grid is under the body's feet, or 0: a ghost, the ground or nothing. A crate,
    /// rover or shuttle inside another unit's box doesn't count either: its own floor leaves with that unit.</summary>
    private static long FloorOf(MyCharacter body, List<(long Unit, BoundingBoxD Box)> boxes)
    {
        foreach (MyCubeGrid floor in GridPlace.Floors(body).OfType<MyCubeGrid>())
        {
            long unit = GhostGrids.IsGhost(floor) ? 0 : UnitService.UnitOf(floor.EntityId);
            if (
                unit != 0
                && boxes.Exists(box => box.Unit == unit)
                && (
                    floor.IsStatic
                    || !boxes.Exists(box =>
                        box.Unit != unit
                        && box.Box.Contains(floor.PositionComp.WorldAABB)
                            == ContainmentType.Contains
                    )
                )
            )
                return unit;
        }
        return 0;
    }

    /// <summary>A living body and the client it belongs to.</summary>
    internal readonly record struct Rider(
        MyCharacter Body,
        long Identity,
        ulong Client,
        bool Online
    );

    private static Rider? RiderOf(MyCharacter body)
    {
        long identity = body.GetPlayerIdentityId();
        if (
            MySession.Static?.Players is not { } players
            || Dies(body)
            || identity == 0
            || RealClient(players, identity) is not ulong client
        )
            return null;
        bool online =
            players.GetPlayerById(new MyPlayer.PlayerId(client, 0)) is MyPlayer player
            && player.Character == body;
        return new Rider(body, identity, client, online);
    }

    /// <summary>Game thread, before the unit stops (SE-3372). A pilot's body is in the final state already, so a pilot
    /// <see cref="AtStop"/> doesn't know would be stranded here: when this fails, the unit must not stop.</summary>
    internal static List<Rider> Pilots(List<MyCubeGrid> grids) =>
        grids
            .SelectMany(grid => grid.GetFatBlocks<MyCockpit>())
            .Select(seat => seat.Pilot is MyCharacter pilot ? RiderOf(pilot) : null)
            .OfType<Rider>()
            .ToList();

    /// <summary>Game thread, before the client leaves this node (SE-3187): a player who flies another grid by remote
    /// control gets its own controls back. The next node starts it in its own seat or body, and only this release tells
    /// its client so: without it the client goes on showing the other grid's controls, and steering does nothing.</summary>
    private static void ReleaseRemote(ulong client)
    {
        if (
            MySession.Static.Players.GetPlayerById(new MyPlayer.PlayerId(client, 0)) is
            { Controller.ControlledEntity: MyRemoteControl remote }
        )
            remote.ForceReleaseControl();
    }

    /// <summary>
    /// Game thread, at T, before the unit's grids turn into ghosts (<see cref="GhostGrids"/> StopUnitNow): every body
    /// aboard goes with the final state. A pilot is in its seat's builder; a standing body of an online player stays here
    /// until the Gateway takes it over, one of an offline player is taken now and closed.
    /// </summary>
    internal static void AtStop(
        long unit,
        string target,
        long grant,
        List<MyCubeGrid> grids,
        List<Rider> pilots
    )
    {
        if (grids.Count == 0 || MySession.Static?.Players == null)
            return;
        List<SentBody> sent = new List<SentBody>();

        void Take(Rider rider, bool seated)
        {
            (MyCharacter body, long identity, ulong client, bool online) = rider;
            if (
                // The entry of a body alone (a hop or a send) the Gateway has not released gives way: the body sat
                // down and rides the flip (the release then fails).
                Sent.TryGetValue(client, out SentBody prior) && (prior.Unit != 0 || prior.Released)
            )
                return;
            SentBody entry = new SentBody
            {
                Client = client,
                Identity = identity,
                Character = body.EntityId,
                Unit = unit,
                Grant = grant,
                Target = target,
                Seated = seated,
                Online = online,
                Controlled = seated ? body.GetTopMostParent().EntityId : body.EntityId,
                SentMs = WallMs,
            };
            // Without its place on the ship it still goes along, at its place in the world.
            if (!seated)
                Try("place", body, () => entry.Place = GridPlace.Of(body, grids, StandMeters));
            if (!seated && !online)
            {
                entry.Builder = Serialize(body, entry);
                ClusterCloseScope.Run(body.Close);
            }
            // SE-2947: an online player's standing body stays live here until the release, but its unit turns into a
            // ghost right after, and nothing holds the body on the ghost's floor. Only its place and motion are taken
            // at T: its player goes on using its inventory, helmet and gas, which go as they are at the release.
            else if (!seated)
            {
                entry.Pose = body.WorldMatrix;
                entry.Velocity = body.Physics?.LinearVelocity ?? Vector3.Zero;
            }
            if (Dying.Remove(client, out var due))
                entry.Death = due.Damage;
            Sent[client] = entry;
            sent.Add(entry);
        }

        // SE-3372: the unit is stopped by now. An exception that left this method kept it standing for 7 s, until it
        // resumed here, and the next attempt did the same.
        void Try(string part, MyEntity entity, Action action)
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                Log(
                    $"unit {unit} stops for {target} (grant {grant}) without the {part} of {entity.EntityId}: {exception}"
                );
            }
        }

        // A retained ghost never runs MyRemoteControl.Closing to return control to the operator.
        foreach (MyCubeGrid grid in grids)
        foreach (MyRemoteControl remote in grid.GetFatBlocks<MyRemoteControl>())
            if (remote.ControllerInfo.Controller != null)
                Try("control release", remote, remote.ForceReleaseControl);

        foreach (Rider pilot in pilots)
        {
            Try("remote control release", pilot.Body, () => ReleaseRemote(pilot.Client));
            Take(pilot, seated: true);
        }
        List<BoundingBoxD> boxes = grids
            .Select(grid => grid.PositionComp.WorldAABB.GetInflated(StandMeters))
            .ToList();
        // The unit isn't this node's any more: without its own boxes, a crate in its hold would count as a floor to stay on.
        List<(long Unit, BoundingBoxD Box)> live = CarrierBoxes();
        live.AddRange(boxes.Select(box => (unit, box)));
        foreach (MyCharacter standing in MyEntities.GetEntities().OfType<MyCharacter>().ToArray())
            Try(
                "body",
                standing,
                () =>
                {
                    if (
                        !standing.MarkedForClose
                        // SE-3032: a ghost character is another node's body.
                        && !GhostCharacters.IsGhost(standing)
                        // SE-3189: it stands on another node's ship and is about to hop there.
                        && GhostFloors.Of(standing.EntityId) == null
                        && boxes.Any(box =>
                            box.Contains(standing.PositionComp.GetPosition())
                            == ContainmentType.Contains
                        )
                        // SE-3032: on the deck of a unit that stays here. It would arrive where that deck is a ghost, and fall.
                        && (FloorOf(standing, live) is var floor && (floor == 0 || floor == unit))
                        && RiderOf(standing) is Rider rider
                    )
                    {
                        Try("remote control release", standing, () => ReleaseRemote(rider.Client));
                        Take(rider, seated: false);
                    }
                }
            );
        foreach (SentBody body in sent)
        {
            Interlocked.Increment(ref m_sent);
            Log(
                "character of client "
                    + body.Client
                    + (body.Seated ? " seated in" : " standing on")
                    + " unit "
                    + unit
                    + " sent to "
                    + target
                    + " at T (grant "
                    + grant
                    + (body.Online ? ")" : ", player offline)")
            );
            PostFollow(body);
        }
    }

    /// <summary>Game thread, every frame: holds the standing bodies sent with a unit where they were at T, on the ship's
    /// ghost as it flies on (SE-3032) or in the world, so none falls through the ghost's floor and is hurt by the
    /// landing. One that sat down meanwhile is left alone.</summary>
    internal static void HoldSent()
    {
        if (Sent.IsEmpty)
            return;
        ForgetReturned(IsSimulated, id => MyEntities.GetEntityById(id));
        foreach (SentBody sent in Sent.Values)
        {
            if (
                sent.Pose is not MatrixD pose
                || MyEntities.GetEntityById(sent.Character)
                    is not MyCharacter { IsDead: false, Parent: null, MarkedForClose: false } body
            )
                continue;
            Vector3 velocity = Vector3.Zero;
            if (sent.Place != null && sent.Place.TryNow(out MatrixD aboard, out Vector3 along))
            {
                // Kept, so that a body whose ghost goes away stays where the ship was last.
                sent.Pose = pose = aboard;
                // A ghost's own physics is at rest, and the client gets the difference. A unit that resumed here moves.
                if (!GhostGrids.IsGhostGrid(sent.Place.Grid))
                    velocity = along;
            }
            body.PositionComp.SetWorldMatrix(ref pose);
            if (body.Physics != null)
                body.Physics.LinearVelocity = velocity;
        }
    }

    /// <summary>
    /// Game thread, every frame, SE-3143: a pilot whose seat is simulated here again, in whatever unit, is this node's own,
    /// and its entry goes in that frame. The Gateway's drop of the first departure can come many seconds later, and then
    /// the pilot may have left the seat, or lost it. Nothing would tell the body from the old copy any more: both have the
    /// same entity id.
    /// </summary>
    private static void ForgetReturned(Func<MyCubeGrid, bool> simulated, Func<long, MyEntity> find)
    {
        if (ClusterSeams.HoldSentCheck?.Invoke() == true)
            return;
        foreach (SentBody sent in Sent.Values)
        {
            if (
                !sent.Seated
                || find(sent.Character)
                    is not MyCharacter { MarkedForClose: false, Parent: MyCockpit seat } pilot
                || seat.Pilot != pilot
                || !simulated(seat.CubeGrid)
                || !Sent.TryRemove(sent.Client, out _)
            )
                continue;
            Stays(sent);
            Log(
                $"character of client {sent.Client} stays: its seat is simulated here again, unit {UnitService.UnitOf(seat.CubeGrid.EntityId)}, was {sent.Unit}"
            );
        }
    }

    private static bool IsSimulated(MyCubeGrid grid) =>
        !GhostGrids.IsGhostGrid(grid.EntityId)
        && !GhostGrids.IsShadowGrid(grid.EntityId)
        && UnitService.StateOf(UnitService.UnitOf(grid.EntityId)).Role == UnitNodeState.Sim;

    /// <summary>
    /// Game thread, SE-2966: true when the body must not die here because it went with a unit at T or was released: the
    /// target has a living copy, so a death here would leave its backpack here and the body alive there. The first
    /// lethal hit is kept and goes with the release, or is applied here when the body stays (<see cref="Stays"/>). One
    /// after the release is refused: it is lost with this copy, unless the follow failed and releases the body again. A body alone not released yet dies here, and its
    /// release is refused.
    /// </summary>
    internal static bool DefersDeath(MyCharacter body, MyDamageInformation? damage = null)
    {
        if (Sent.IsEmpty)
            return false;
        foreach (SentBody sent in Sent.Values)
        {
            if (sent.Character != body.EntityId || sent.Unit == 0 && !sent.Released)
                continue;
            if (damage == null)
                return sent.Death != null;
            if (sent.Death == null)
            {
                sent.Death = damage;
                // A pilot who came back since is hit for real.
                sent.DeathLate = sent.Released && !CameBack(sent, SimulatedGrids());
                Log(
                    $"character of client {sent.Client} took a lethal hit ({damage.Value.Type.String}) "
                        + (
                            sent.DeathLate
                                ? "after its release: ignored"
                                : "after T: it dies where it ends"
                        )
                );
            }
            return true;
        }
        return false;
    }

    /// <summary>Dead, or killed in this frame and dead at its end.</summary>
    private static bool Dies(MyCharacter body) => body.IsDead || body.m_dieAfterSimulation;

    /// <summary>Game thread: a body whose entry is gone stays here, and dies here if it was hit while sent: at once, or
    /// (<see cref="ApplyDeaths"/>) when the resumed unit has its pilot back. A pilot who was released and came back does
    /// not die of a hit that its old copy took here meanwhile, but its seat has that copy, without health.</summary>
    private static void Stays(SentBody sent)
    {
        Interlocked.Increment(ref m_kept);
        if (sent.Death is not MyDamageInformation death)
            return;
        if (sent.Seated && sent.DeathLate)
        {
            if (
                MyEntities.GetEntityById(sent.Character)
                    is MyCharacter { MarkedForClose: false } hit
                && hit.StatComp?.Health is { Value: < 1 } health
            )
                health.Value = 1;
            return;
        }
        if (MyEntities.GetEntityById(sent.Character) is MyCharacter { MarkedForClose: false } body)
            body.Kill(true, death);
        else
            Dying[sent.Client] = (sent.Character, death, WallMs);
    }

    /// <summary>Game thread: a player's transfer from or to this body is refused. The target has a pilot as its seat's
    /// builder of T holds it, also when it left the ghost seat since, and any body as it was at the release.</summary>
    internal static bool InventoryFrozen(MyEntity owner) =>
        !Sent.IsEmpty
        && owner is MyCharacter
        && Sent.Values.Any(sent =>
            sent.Character == owner.EntityId && (sent.Seated || sent.Released)
        );

    /// <summary>Game thread, SE-2995: the body is on its way to another node: it went with a unit at T, or the Gateway
    /// released it. The target has or gets a living copy, so nothing here may change this one (the rule of
    /// <see cref="DefersDeath"/>). A body alone marked for a hop or send and not released yet is still this node's.</summary>
    internal static bool InTransit(long character)
    {
        if (Sent.IsEmpty)
            return false;
        // Sent is keyed by client and holds a handful of entries: walked in place, no snapshot.
        foreach (KeyValuePair<ulong, SentBody> pair in Sent)
            if (pair.Value.Character == character)
                return pair.Value.Unit != 0 || pair.Value.Released;
        return false;
    }

    /// <summary>Game thread, every frame: applies the deaths that came with a body.</summary>
    internal static void ApplyDeaths()
    {
        if (Dying.Count == 0)
            return;
        foreach (var (client, due) in Dying.ToArray())
        {
            MyCharacter body = MyEntities.GetEntityById(due.Character) as MyCharacter;
            bool controlled =
                body != null
                && ReplicationServerPatch.HasClient(client)
                && MySession.Static.Players.GetPlayerById(new MyPlayer.PlayerId(client, 0))
                    is MyPlayer player
                && player.Character == body;
            if (!controlled && WallMs - due.At < DeathPatienceMs)
                continue;
            Dying.Remove(client);
            if (body == null || body.MarkedForClose)
                continue;
            Log($"character of client {client} dies of the hit it took on its way here");
            body.Kill(true, due.Damage);
        }
    }

    /// <summary>Asks the Gateway to follow the body. <paramref name="again"/>: long after T, so it finds out first where
    /// the body belongs by now (DirectGateway.RetryFollow).</summary>
    private static void PostFollow(SentBody body, bool again = false)
    {
        body.AskedMs = WallMs;
        if (string.IsNullOrEmpty(GatewayRoot))
            return;
        Task.Run(() =>
        {
            for (int attempt = 0; attempt < 5; attempt++)
                try
                {
                    using HttpResponseMessage response = Gateway
                        .PostAsync(
                            GatewayRoot
                                + "/registry/character-units/follow?client="
                                + body.Client
                                + "&source="
                                + Uri.EscapeDataString(Node)
                                + "&target="
                                + Uri.EscapeDataString(body.Target)
                                + "&unit="
                                + body.Unit
                                + "&grant="
                                + body.Grant
                                + (
                                    again
                                        ? "&sent="
                                            + body.SentMs
                                            + "&seated="
                                            + (body.Seated ? "true" : "false")
                                        : ""
                                ),
                            new StringContent(string.Empty)
                        )
                        .GetAwaiter()
                        .GetResult();
                    if (response.IsSuccessStatusCode)
                        return;
                    Log(
                        "character follow of client "
                            + body.Client
                            + " not posted: "
                            + (int)response.StatusCode
                    );
                    Thread.Sleep(500);
                }
                catch (Exception exception)
                {
                    Log(
                        "character follow of client "
                            + body.Client
                            + " not posted: "
                            + SecretRedactor.Redact(exception.Message)
                    );
                    Thread.Sleep(500);
                }
            Interlocked.Increment(ref m_followFailures);
        });
    }

    /// <summary>
    /// Game thread: a body sent with a unit that this node simulates again stays here: the target never started and
    /// this node resumed the unit (the model's Resume). A standing body of an offline player taken at T comes back.
    /// </summary>
    private static void KeepOrForget()
    {
        if (ClusterSeams.HoldSentCheck?.Invoke() == true)
            return;
        foreach (SentBody sent in Sent.Values)
        {
            if (sent.Unit == 0)
            {
                if (WallMs - sent.SentMs < SendPatienceMs)
                    continue;
                if (sent.Released)
                    Drop(sent.Client);
                else
                    Keep(sent.Client, "the Gateway did not take it");
                continue;
            }
            if (UnitService.StateOf(sent.Unit).Role != UnitNodeState.Sim)
            {
                // The follow failed, or never reached the Gateway. Held at its place of T and spared every hit, the body
                // would stay so for good.
                if (
                    WallMs - sent.AskedMs
                    >= ClusterConfig.GetInt("character.followRetrySeconds") * 1000L
                )
                    PostFollow(sent, again: true);
                continue;
            }
            // The unit is ours again some frames, or a wait for voxel edits, before its grids are. Let go in between, a
            // standing body falls off its ship. Not for good: held, it can't be hurt, and its player can't join again.
            if (GhostGrids.AwaitsGrids(sent.Unit))
            {
                if (sent.AwaitsSinceMs == 0)
                    sent.AwaitsSinceMs = WallMs;
                if (WallMs - sent.AwaitsSinceMs < AwaitGridsMs)
                    continue;
            }
            if (!Sent.TryRemove(sent.Client, out _))
                continue;
            if (sent.Builder != null)
                Arrive(sent.Builder);
            Stays(sent);
            Log(
                "character of client " + sent.Client + " stays: unit " + sent.Unit + " resumed here"
            );
        }
    }

    private static string Serialize(
        MyCharacter body,
        SentBody at = null,
        List<IMyReplicable> carried = null
    )
    {
        MyObjectBuilder_EntityBase builder = body.GetObjectBuilder(true);
        if (at?.Pose is MatrixD pose && builder is MyObjectBuilder_Character character)
        {
            character.PositionAndOrientation = new MyPositionAndOrientation(pose);
            character.LinearVelocity = at.Velocity;
        }
        using MemoryStream stream = new MemoryStream();
        if (!MyObjectBuilderSerializerKeen.SerializeXML(stream, builder))
            throw new InvalidDataException("the character did not serialize");
        if (at?.Place != null)
            stream.Write(Encoding.UTF8.GetBytes(at.Place.Comment()));
        if (carried != null)
            stream.Write(Encoding.UTF8.GetBytes(CarriedBody.IdComment(carried)));
        return Convert.ToBase64String(stream.ToArray());
    }

    /// <summary>Game thread. <paramref name="savedTicks"/>: the UTC ticks of the Registry's save the body comes from, 0
    /// for one that comes from another node as it is.</summary>
    private static long Arrive(string encoded, long savedTicks = 0)
    {
        using MemoryStream stream = new MemoryStream(
            Convert.FromBase64String(encoded),
            writable: false
        );
        if (
            !MyObjectBuilderSerializerKeen.DeserializeXML(
                stream,
                out MyObjectBuilder_Character builder
            )
        )
            throw new InvalidDataException("unreadable character");
        if (
            MyEntities.GetEntityById(builder.EntityId) is MyEntity existing
            && !existing.MarkedForClose
        )
        {
            // SE-2947: a unit's save holds the online bodies aboard, so the unit may have built an older copy of the
            // arriving body here. Nobody controls that copy: the arriving body replaces it. A controlled one is this
            // body arrived before (a retried call).
            if (
                existing is not MyCharacter copy
                || MySession.Static.Players.GetControllingPlayer(copy) != null
            )
                return existing.EntityId;
            GhostGrids.CloseNow([copy]);
        }
        // SE-2982: saved in a seat, and its ship was built without it: it stands next to the seat.
        if (
            builder.MovementState == MyCharacterMovementEnum.Sitting
            && builder.PositionAndOrientation is MyPositionAndOrientation seat
        )
        {
            builder.MovementState = MyCharacterMovementEnum.Standing;
            if (MyEntities.FindFreePlace((Vector3D)seat.Position, 1) is Vector3D free)
            {
                seat.Position = free;
                builder.PositionAndOrientation = seat;
            }
        }
        // SE-3032: on its ship as it is now. No search for a free place: it stood right there, and a search can end behind
        // a wall.
        string xml = Encoding.UTF8.GetString(stream.ToArray());
        if (
            GridPlace.Read(xml) is GridPlace place
            && place.TryNow(out MatrixD pose, out Vector3 velocity)
        )
        {
            double moved = builder.PositionAndOrientation is MyPositionAndOrientation before
                ? Vector3D.Distance((Vector3D)before.Position, pose.Translation)
                : 0;
            builder.PositionAndOrientation = new MyPositionAndOrientation(pose);
            builder.LinearVelocity = velocity;
            Log(
                $"character body {builder.EntityId} put on grid {place.Grid} as it is now: {moved:F1} m from where the old node had it, {velocity.Length():F1} m/s"
            );
        }
        // SE-1976 on units: the body keeps the helmet it had on the source, not the Registry's record, which may be a
        // report or more behind (an open helmet of record in vacuum killed the player).
        CharacterRegistryService.NoteHandedOver([builder]);
        GhostCharacters.MakeWay(builder.EntityId);
        MyEntity created =
            MyEntities.CreateFromObjectBuilderAndAdd(builder, fadeIn: false)
            ?? throw new InvalidOperationException("the character was not created");
        ContractLedger.CharacterBuilt(builder, savedTicks);
        // SE-3032: now, before a client here gets the body.
        if (created is MyCharacter body)
            CarriedBody.TakeIds(body, xml);
        return created.EntityId;
    }

    /// <summary>
    /// Waits until the network thread has handed over every packet queued before this call; false after a second. The
    /// Gateway takes the client off this node as soon as it has the answer, and packets still queued then are lost
    /// ("P2P packet not sent"). A client that missed its view's removals keeps the old grids. When the next node streams
    /// one of them again, with the same id, the client links the arriving blocks to the old copy, then replaces that
    /// copy: the ship is there, but nothing on it can be used until the next login. Never on the game thread.
    /// </summary>
    internal static bool WaitQueuedPacketsSent()
    {
        // The round under way may have counted its packets before ours were queued, the one after it can't have.
        CountdownEvent rounds = new(2);
        void Tick()
        {
            if (!rounds.IsSet)
                rounds.Signal();
        }
        MyNetworkMonitor.OnTick += Tick;
        try
        {
            return rounds.Wait(1000);
        }
        finally
        {
            MyNetworkMonitor.OnTick -= Tick;
        }
    }

    /// <summary>Control routes the Gateway's follow calls. True when <paramref name="path"/> was one of them.</summary>
    internal static bool TryHandle(HttpListenerContext context, string path)
    {
        string route = path.TrimEnd('/');
        route = route.Substring(route.LastIndexOf('/') + 1).ToLowerInvariant();
        if (route == "character-units" && context.Request.HttpMethod == "GET")
        {
            Write(context, 200, JsonSerializer.Serialize(Status()));
            return true;
        }
        if (
            context.Request.HttpMethod != "POST"
            || route
                is not (
                    "character-wake"
                    or "character-hop"
                    or "character-bodyless"
                    or "character-late-room"
                    or "character-release"
                    or "character-view"
                    or "character-arrive"
                    or "character-bind"
                    or "character-die"
                    or "character-drop"
                    or "character-send"
                    or "character-keep"
                    or "character-close"
                )
        )
            return false;
        ulong client = ulong.Parse(
            context.Request.QueryString["client"]
                ?? throw new ArgumentException("Missing client query parameter"),
            CultureInfo.InvariantCulture
        );
        string answer;
        int status = 200;
        switch (route)
        {
            case "character-wake":
            {
                // SE-3032: an online body is about to come. A dormant node ran at dormant.hz until the session arrived,
                // and the player waited for the body that long. The answer comes from the first frame at the full rate.
                ClusterRuntime.Wake(10);
                ClusterControlServer.Invoke(() => true);
                answer = "{}";
                break;
            }
            case "character-hop":
            {
                // The Gateway moves an online body alone to another node (its client's session goes with it): from
                // now on this node keeps the session as sent, like a body that left with a unit at T.
                string target = context.Request.QueryString["target"] ?? "";
                if (context.Request.QueryString["cancel"] == "true")
                {
                    // The hop failed before the target got the body: it stays here (the model's HopFail).
                    bool kept = ClusterControlServer.Invoke(() =>
                        Sent.TryGetValue(client, out SentBody hop)
                        && hop.Unit == 0
                        && Sent.TryRemove(client, out _)
                    );
                    if (kept)
                        Interlocked.Increment(ref m_kept);
                    answer = "{\"kept\":" + (kept ? "true" : "false") + "}";
                    break;
                }
                bool marked = ClusterControlServer.Invoke(() =>
                {
                    if (
                        Sent.ContainsKey(client)
                        || !ReplicationServerPatch.HasClient(client)
                        || MySession.Static.Players.GetPlayerById(new MyPlayer.PlayerId(client, 0))
                            is not MyPlayer player
                        || player.Character is not MyCharacter body
                        || Dies(body)
                        || body.Parent != null
                    )
                        return false;
                    ReleaseRemote(client);
                    // SE-3189: on the floor of another node's ship it stays there, as a body does that leaves with its unit.
                    GridPlace floor = GhostFloors.Of(body.EntityId)?.Place;
                    Sent[client] = new SentBody
                    {
                        Client = client,
                        Identity = player.Identity.IdentityId,
                        Character = body.EntityId,
                        Target = target,
                        Pose = floor == null ? null : body.WorldMatrix,
                        Place = floor,
                        Online = true,
                        Controlled = body.EntityId,
                        SentMs = WallMs,
                    };
                    Interlocked.Increment(ref m_hops);
                    Log("character of client " + client + " hops to " + target);
                    return true;
                });
                if (!marked)
                    status = 409;
                answer = "{\"hop\":" + (marked ? "true" : "false") + "}";
                break;
            }
            case "character-bodyless":
            {
                string state = null,
                    respawn = null,
                    preview = null;
                bool bodyless = ClusterControlServer.Invoke(() =>
                {
                    // The client may have respawned since the Gateway read its dead row.
                    if (
                        MySession.Static.Players.TryGetPlayerBySteamId(client, out MyPlayer player)
                        && player.Character is { IsDead: false }
                    )
                        return false;
                    ClusterControlServer.FinishPendingDeath(client);
                    preview = RemotePullService.TakePreview(client);
                    // SE-3098: nothing is kept. The respawn screen doesn't ask for a room whose grid the client has, and
                    // the target would take a kept one away that it doesn't have itself.
                    state = ClusterControlServer.DetachClientView(client);
                    respawn = RespawnRegistryService.TakePending(client);
                    return true;
                });
                if (!bodyless)
                {
                    status = 409;
                    answer = "{\"error\":\"the player has a living character\"}";
                    break;
                }
                answer = JsonSerializer.Serialize(
                    new
                    {
                        state,
                        respawn,
                        preview,
                    }
                );
                if (!WaitQueuedPacketsSent())
                    Log("bodyless client " + client + " leaves before its view's removals are out");
                break;
            }
            case "character-late-room":
            {
                (string late, string lateRespawn) = ClusterControlServer.Invoke(() =>
                {
                    string pressed = RemotePullService.TakeLateRespawn(client);
                    return (RemotePullService.TakeLateRoom(client), pressed);
                });
                if (late != null)
                    Log("bodyless client " + client + " selected another room while it left");
                answer = JsonSerializer.Serialize(new { preview = late, respawn = lateRespawn });
                break;
            }
            case "character-view":
            {
                // SE-3074: the Gateway needs the view that this node sent to the target itself.
                ClientHandoverState copy = ViewTransfers.Take(
                    client,
                    context.Request.QueryString["change"]
                );
                if (copy != null)
                {
                    WriteView(context, "{}", ClientHandoverCodec.WriteSmall(copy));
                    return true;
                }
                status = 410;
                answer = "{\"error\":\"the view is no longer held\"}";
                break;
            }
            case "character-release":
            {
                bool online = context.Request.QueryString["online"] == "true";
                ClientHandoverState kept = null;
                byte[] small = null;
                string state = null,
                    body = null,
                    death = null;
                bool released = ClusterControlServer.Invoke(() =>
                {
                    if (!Sent.TryGetValue(client, out SentBody sent))
                        return false;
                    // A body alone (a hop or a send) that rides a flip now: the flip's follow moves it.
                    if (context.Request.QueryString["alone"] == "true" && sent.Unit != 0)
                        return false;
                    // A standing body, still live here, that died meanwhile stays here: the next report says so. So
                    // does a body alone that sat down (the model's HopFail). A logged-off body was taken already
                    // (Builder).
                    MyCharacter standing =
                        sent.Seated || sent.Builder != null
                            ? null
                            : MyEntities.GetEntityById(sent.Character) as MyCharacter;
                    if (
                        !sent.Seated
                        && sent.Builder == null
                        && (
                            standing == null
                            || Dies(standing)
                            || sent.Unit == 0 && standing.Parent != null
                        )
                    )
                    {
                        Sent.TryRemove(client, out _);
                        Interlocked.Increment(ref m_kept);
                        return false;
                    }
                    if (standing != null && sent.Death != null)
                        // At no health the target would let it die unseen as soon as its player takes control.
                        standing.StatComp.Health.Value = 1;
                    sent.Released = true;
                    bool switches = online && ReplicationServerPatch.HasClient(client);
                    // SE-3007: the Gateway asks for it when the target takes a kept view.
                    bool keep = KeptView.Enabled && context.Request.QueryString["keep"] == "true";
                    List<IMyReplicable> carried =
                        switches && !keep ? CarriedBody.Of(client, standing) : null;
                    if (switches && keep)
                    {
                        kept = ClusterControlServer.DetachKeeping(client, standing);
                        kept.CharacterEntityId = sent.Character;
                        kept.ControlledEntityId = sent.Controlled;
                        kept.Seated = sent.Seated;
                    }
                    else if (switches)
                        state = WithBody(
                            ClusterControlServer.DetachClientView(client, carried),
                            sent
                        );
                    body = standing == null ? sent.Builder : Serialize(standing, sent, carried);
                    Interlocked.Increment(ref m_released);
                    // The Gateway passes it on to character-die as it is. A copy of a body that arrived elsewhere
                    // (settle) took the late hit alone.
                    death =
                        sent.Death is MyDamageInformation hit
                        && !(sent.DeathLate && context.Request.QueryString["settle"] == "true")
                            ? $"character={sent.Character}&cause={Uri.EscapeDataString(hit.Type.String)}&attacker={hit.AttackerId}"
                            : null;
                    return true;
                });
                if (!released)
                {
                    status = 409;
                    answer = "{\"error\":\"no body of this client was sent from here\"}";
                    break;
                }
                if (kept != null)
                {
                    Stopwatch watch = Stopwatch.StartNew();
                    // SE-3241: asked for when the target reads it.
                    if (context.Request.QueryString["small"] == "true")
                        small = ClientHandoverCodec.WriteSmall(kept);
                    else
                        state = ClientHandoverCodec.Write(kept);
                    Log(
                        $"client {client} takes a state of {small?.Length ?? state.Length} bytes along, encoded in {watch.ElapsedMilliseconds} ms, {ClientHandoverCodec.IdsOf(kept)}"
                    );
                }
                // SE-3074: named by the Gateway when the target is in this node's region, and the Gateway isn't.
                string to = context.Request.QueryString["to"],
                    change = context.Request.QueryString["change"];
                Task<string> sending = null;
                if (small != null && to != null && ClusterConfig.GetBool("flip.directView"))
                {
                    ViewTransfers.Hold(client, change, kept);
                    sending = ViewTransfers.Send(to, client, change, small);
                }
                if (online)
                {
                    Leaving[client] = WallMs;
                    if (!WaitQueuedPacketsSent())
                        Log("client " + client + " leaves before its view's removals are out");
                }
                int sent = 0;
                if (sending != null)
                    if (sending.GetAwaiter().GetResult() is { } why)
                        Log($"client {client}: its view goes through the Gateway, {to}: {why}");
                    else
                    {
                        sent = small.Length;
                        small = null;
                    }
                answer = JsonSerializer.Serialize(
                    new
                    {
                        state,
                        body,
                        death,
                        sent, // bytes of the view the target has already
                    }
                );
                if (small != null)
                {
                    WriteView(context, answer, small);
                    return true;
                }
                break;
            }
            case "character-send":
            {
                string target =
                    context.Request.QueryString["target"]
                    ?? throw new ArgumentException("Missing target query parameter");
                answer = ClusterControlServer.Invoke(() => SendAlone(client, target));
                if (answer.StartsWith("{\"error\"", StringComparison.Ordinal))
                    status = 409;
                break;
            }
            case "character-keep":
            {
                // alone=true (SE-2943): the Gateway's send of a body alone ended "kept"; a flip that took the body
                // meanwhile keeps it.
                bool aloneOnly = context.Request.QueryString["alone"] == "true";
                bool kept = ClusterControlServer.Invoke(() =>
                    aloneOnly && Sent.TryGetValue(client, out SentBody riding) && riding.Unit != 0
                        ? false
                        : Keep(client, "the Gateway gave up its send")
                );
                answer = "{\"kept\":" + (kept ? "true" : "false") + "}";
                break;
            }
            case "character-close":
            {
                long character = long.Parse(
                    context.Request.QueryString["character"]
                        ?? throw new ArgumentException("Missing character query parameter"),
                    CultureInfo.InvariantCulture
                );
                // The body the Registry keeps: another one than this, when the player respawned meanwhile.
                long kept = long.Parse(
                    context.Request.QueryString["kept"] ?? "0",
                    CultureInfo.InvariantCulture
                );
                answer = ClusterControlServer.Invoke(() => CloseCopy(client, character, kept));
                if (answer.StartsWith("{\"error\"", StringComparison.Ordinal))
                    status = 409;
                break;
            }
            case "character-arrive":
            {
                if (ClusterSeams.HoldArrive?.Invoke() == true)
                    throw new InvalidOperationException("held by the test seam hold-arrive");
                string encoded = new StreamReader(context.Request.InputStream).ReadToEnd();
                // Only for a body from the Registry's save.
                long savedTicks = long.TryParse(context.Request.QueryString["saved"], out long at)
                    ? DateTimeOffset.FromUnixTimeMilliseconds(at).UtcTicks
                    : 0;
                long entity = ClusterControlServer.Invoke(() => Arrive(encoded, savedTicks));
                Interlocked.Increment(ref m_arrived);
                Log("character of client " + client + " arrived: entity " + entity);
                answer = "{\"entity\":" + entity + "}";
                break;
            }
            case "character-die":
            {
                NameValueCollection query = context.Request.QueryString;
                long character = long.Parse(query["character"] ?? "", CultureInfo.InvariantCulture);
                MyDamageInformation damage = new MyDamageInformation(
                    false,
                    0f,
                    MyStringHash.GetOrCompute(query["cause"] ?? ""),
                    long.Parse(query["attacker"] ?? "0", CultureInfo.InvariantCulture)
                );
                ClusterControlServer.Invoke(() =>
                {
                    Dying[client] = (character, damage, WallMs);
                    return true;
                });
                answer = "{\"dies\":true}";
                break;
            }
            case "character-bind":
            {
                // First: with an empty state the Gateway doesn't wait for the answer, and the client comes right behind.
                Arriving[client] = WallMs;
                string state = new StreamReader(context.Request.InputStream).ReadToEnd();
                answer = "{}";
                if (state != "")
                {
                    ClientHandoverState snapshot = ClientHandoverCodec.Read(state);
                    ClusterControlServer.Invoke(() =>
                    {
                        Bind(snapshot);
                        return true;
                    });
                    answer = JsonSerializer.Serialize(
                        new { state = ClientHandoverCodec.Write(snapshot) }
                    );
                }
                break;
            }
            default:
            {
                bool dropped = ClusterControlServer.Invoke(() => Drop(client));
                answer = "{\"dropped\":" + (dropped ? "true" : "false") + "}";
                break;
            }
        }
        Write(context, status, answer);
        return true;
    }

    /// <summary>
    /// Game thread: the Registry found a second living copy of the client's body and this node holds the one that goes
    /// (GatewayRegistry.DuplicateIgnored). It closes without a save; a seated copy leaves its seat as it closes. The body
    /// the client's session controls here never goes this way. When the Registry keeps another body than this one, the
    /// items stay in a bag (<see cref="AbandonedBody"/>).
    /// </summary>
    private static string CloseCopy(ulong client, long character, long kept)
    {
        if (MyEntities.GetEntityById(character) is not MyCharacter copy || copy.MarkedForClose)
            return "{\"closed\":false,\"gone\":true}";
        if (
            ReplicationServerPatch.HasClient(client)
            && MySession.Static.Players.GetPlayerById(new MyPlayer.PlayerId(client, 0))
                is MyPlayer { Character: MyCharacter controlled }
            && controlled == copy
        )
            return "{\"error\":\"the client's session is on this body\"}";
        bool seated = copy.Parent != null;
        bool bag = kept != 0 && kept != character && AbandonedBody.LeaveItems(copy);
        Sent.TryRemove(client, out _);
        Saves.Remove(client);
        ClusterCloseScope.Run(() => copy.Close());
        Log(
            "WARNING: closed the second copy of client "
                + client
                + "'s body, entity "
                + character
                + (seated ? " (seated)" : "")
                + (bag ? ", its items are in a bag" : "")
                + ": the Registry keeps the body on another node"
        );
        return "{\"closed\":true}";
    }

    /// <summary>Game thread: the Gateway's follow is done; this node lets go of the body it kept. SE-2849: not of a pilot
    /// whose unit is simulated here again. The unit came back before the follow ended, with this pilot in its seat under
    /// the same entity id, so the entry is outdated, as in <see cref="KeepOrForget"/>, which may not have run since.</summary>
    private static bool Drop(ulong client) => Drop(client, SimulatedGrids());

    private static IEnumerable<MyCubeGrid> SimulatedGrids() =>
        UnitService
            .Owned(includeParking: true)
            .SelectMany(owned => GhostGrids.UnitGrids(owned.Unit));

    /// <summary>A pilot who went with a unit at T is simulated here again. When the unit broke apart on the other node,
    /// its seat came back in a unit with another number, and only the seat tells. The unit is ours some frames before its
    /// grids are, and until then only the unit tells.</summary>
    private static bool CameBack(SentBody sent, IEnumerable<MyCubeGrid> simulated) =>
        sent.Seated
        && (
            UnitService.StateOf(sent.Unit).Role == UnitNodeState.Sim
            || simulated
                .SelectMany(grid => grid.GetFatBlocks<MyCockpit>())
                .Any(seat => seat.Pilot?.EntityId == sent.Character)
        );

    /// <param name="simulated">The grids this node simulates.</param>
    private static bool Drop(ulong client, IEnumerable<MyCubeGrid> simulated)
    {
        if (!Sent.TryRemove(client, out SentBody sent))
            return false;
        bool back = CameBack(sent, simulated);
        bool closed = false;
        if (back)
            Stays(sent);
        else
        {
            if (
                MyEntities.GetEntityById(sent.Character) is MyCharacter left
                && !left.MarkedForClose
            )
            {
                KeptView.HoldBody(left);
                // Its puppet is built at once: the Registry's next list names it.
                GhostCharacters.Expect(sent.Target, sent.Character);
                ClusterCloseScope.Run(left.Close);
                closed = true;
            }
            Interlocked.Increment(ref m_dropped);
        }
        Log(
            $"character of client {client} dropped: body {sent.Character}, {(sent.Seated ? "seated" : "standing")}, unit {sent.Unit}, sent to {sent.Target} (grant {sent.Grant}): "
                + (
                    back
                        ? UnitService.StateOf(sent.Unit).Role == UnitNodeState.Sim
                            ? "kept, the unit is simulated here again"
                            : "kept, its seat is in another unit simulated here"
                        : closed
                            ? "closed"
                            : "no body here"
                )
        );
        return !back;
    }

    /// <summary>
    /// Game thread, SE-2943: the Gateway sends a body alone (no carrier) to <paramref name="target"/>, for a drain or a
    /// region move. Like a standing body at a flip's T (<see cref="AtStop"/>) without the unit: the body is marked sent,
    /// an online player's stays live here until the Gateway releases it, a logged-off one's is taken now and closed. A
    /// body aboard a unit goes with its unit's flip instead. Answers JSON; an error object when there is nothing to send.
    /// </summary>
    private static string SendAlone(ulong client, string target)
    {
        if (Sent.ContainsKey(client))
            return "{\"sent\":true,\"already\":true}";
        MyPlayerCollection players = MySession.Static?.Players;
        if (players == null)
            return "{\"error\":\"no session\"}";
        MyCharacter body =
            players.GetPlayerById(new MyPlayer.PlayerId(client, 0)) is MyPlayer player
            && player.Character is MyCharacter own
            && !own.IsDead
                ? own
                : Bodies()
                    .FirstOrDefault(x =>
                        !x.IsDead && RealClient(players, x.GetPlayerIdentityId()) == client
                    );
        if (body == null || body.MarkedForClose)
            return "{\"error\":\"no living body of this client here\"}";
        if (body.GetTopMostParent() != body || CarrierOf(body, CarrierBoxes()) != 0)
            return "{\"error\":\"the body is aboard a unit; it goes with the unit\"}";
        long identity = body.GetPlayerIdentityId();
        bool online =
            players.GetPlayerById(new MyPlayer.PlayerId(client, 0)) is MyPlayer owner
            && owner.Character == body;
        if (online)
            ReleaseRemote(client);
        SentBody entry = new SentBody
        {
            Client = client,
            Identity = identity,
            Character = body.EntityId,
            Unit = 0,
            Grant = 0,
            Target = target,
            Seated = false,
            Online = online,
            Controlled = body.EntityId,
            SentMs = WallMs,
        };
        if (!online)
        {
            entry.Builder = Serialize(body);
            ClusterCloseScope.Run(body.Close);
        }
        Sent[client] = entry;
        Interlocked.Increment(ref m_sent);
        Log(
            "character of client "
                + client
                + " sent alone to "
                + target
                + (online ? "" : " (player offline)")
        );
        return "{\"sent\":true}";
    }

    /// <summary>Game thread, SE-2943: a send of a body alone that did not happen: the body stays here.</summary>
    private static bool Keep(ulong client, string why)
    {
        if (!Sent.TryRemove(client, out SentBody sent))
            return false;
        if (sent.Builder != null)
            Arrive(sent.Builder);
        Stays(sent);
        Log("character of client " + client + " stays: " + why);
        return true;
    }

    /// <summary>The JSON, a line end and the view. Between regions that takes seconds, and the thread it is called on
    /// serves every other request.</summary>
    private static void WriteView(HttpListenerContext context, string json, byte[] view)
    {
        byte[] head = Encoding.UTF8.GetBytes(json + "\n");
        context.Response.ContentType = "application/octet-stream";
        context.Response.ContentLength64 = head.Length + view.Length;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                context.Response.OutputStream.Write([.. head, .. view]);
                context.Response.Close();
            }
            catch (Exception e)
            {
                Log("the Gateway didn't take the whole view: " + e.Message);
            }
        });
    }

    /// <summary>The client's view as the target adopts it. The body was closed here at T, so the view taken now names
    /// no character and no controlled entity: the target would leave the player without its body.</summary>
    private static string WithBody(string state, SentBody sent)
    {
        ClientHandoverState snapshot = ClientHandoverCodec.Read(state);
        snapshot.CharacterEntityId = sent.Character;
        snapshot.ControlledEntityId = sent.Controlled;
        snapshot.Seated = sent.Seated;
        return ClientHandoverCodec.Write(snapshot);
    }

    private static void Write(HttpListenerContext context, int status, string json)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        context.Response.ContentLength64 = bytes.Length;
        context.Response.OutputStream.Write(bytes, 0, bytes.Length);
        context.Response.Close();
    }

    /// <summary>Game thread: each character entity on this node, standing or seated, in a ghost or not.</summary>
    private static object[] AllBodies()
    {
        List<object> all = new List<object>();
        HashSet<VRage.ModAPI.IMyEntity> children = new HashSet<VRage.ModAPI.IMyEntity>();
        foreach (MyEntity entity in MyEntities.GetEntities())
        {
            if (entity is MyCharacter standing)
            {
                all.Add(BodyInfo(standing, GhostCharacters.IsGhost(standing)));
                continue;
            }
            // A seated body is a child of its seat; so is one a seat's hierarchy built without seating it (T-0226).
            children.Clear();
            entity.Hierarchy?.GetChildrenRecursive(children);
            bool ghost = entity is MyCubeGrid grid && GhostGrids.IsGhost(grid);
            foreach (MyCharacter child in children.OfType<MyCharacter>())
                all.Add(BodyInfo(child, ghost));
        }
        return all.ToArray();
    }

    private static object BodyInfo(MyCharacter body, bool ghost) =>
        new
        {
            entity = body.EntityId,
            identity = body.GetPlayerIdentityId(),
            seated = body.Parent is MyCockpit { Pilot: not null } seat && seat.Pilot == body,
            ghost,
            // SE-3032: a picture of another node's body, on foot or in a ghost's seat.
            puppet = GhostCharacters.IsGhost(body),
            dead = body.IsDead,
            closing = body.MarkedForClose,
        };

    /// <summary>For <c>GET /cluster/ghosts</c>-style status: the bodies sent and the counters.</summary>
    internal static object Status() =>
        new
        {
            sent = Sent.Values.Select(x => new
            {
                x.Client,
                x.Character,
                x.Unit,
                x.Grant,
                x.Target,
                x.Seated,
                x.Online,
                x.SentMs,
            }),
            reports = Volatile.Read(ref m_reports).Reports,
            // Every character entity here, the pilots of ghost seats included, so a test sees a body left behind
            // (SE-2955).
            bodies = ClusterControlServer.Invoke(AllBodies),
            counters = new
            {
                sent = Interlocked.Read(ref m_sent),
                released = Interlocked.Read(ref m_released),
                arrived = Interlocked.Read(ref m_arrived),
                dropped = Interlocked.Read(ref m_dropped),
                kept = Interlocked.Read(ref m_kept),
                saves = Interlocked.Read(ref m_saves),
                hops = Interlocked.Read(ref m_hops),
                followFailures = Interlocked.Read(ref m_followFailures),
            },
        };
}
