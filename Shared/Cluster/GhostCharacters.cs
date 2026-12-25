using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
using Havok;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Replication.ClientStates;
using Sandbox.Game.World;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRage.Utils;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-3032: ghost characters. A character outside a seat is simulated by one node; another node shows it to its
/// clients as a ghost: a real <see cref="MyCharacter"/> entity that no player controls and that never runs. Clients
/// have no cluster plugin, so the ghost reaches them through the game's own replication. Its node moves it from the
/// samples the simulating node sends (<c>POST /cluster/ghost-character-feed</c>): the pose, the velocity, the state a
/// client animates a character from (<see cref="MyCharacterClientState"/>), the held weapon or tool and whether it
/// is dead. The ghost keeps its body in the physics world, so the game's own ray casts, contacts and turret scans
/// find it; damage to it is taken off it (<see cref="OnDamage"/>) and never applied here.
///
/// The Registry tells a node which characters of other nodes are within <c>ghostCharacter.rangeMeters</c> of its
/// players and units (<see cref="Discover"/>, with every heartbeat answer). The node watches them, subscribes to
/// their nodes for <c>ghost.leaseSeconds</c> and builds each ghost from the character's builder
/// (<c>GET /cluster/ghost-character-snapshot</c>) at the first sample. When the body itself comes to this node (a
/// hop, a flip of its carrier), its ghost makes way first (<see cref="MakeWay"/>).
/// A ghost with no sample for <c>ghostCharacter.lostMs</c> is closed. <c>ghostCharacter.enabled=false</c> switches
/// all of it off: nothing is built, fed or accepted.
/// </summary>
internal static partial class GhostCharacters
{
    // ------------------------------------------------------------------ viewer state

    private sealed class Ghost
    {
        public long Source;
        public string Node;
        public MyCharacter Entity;
        public long Identity;
        public GhostInfo Info => new(Entity.EntityId, Node, Source, Identity);
        public Sample Last;
        public long SeenMs;

        /// <summary>The moment the ghost shows since it was last placed, in wall time of the character's node; 0
        /// before the first sample.</summary>
        public long ShownTicks;
        public string Held = "";
        public bool Dead;
    }

    /// <summary>Game thread: source character id -> its ghost here.</summary>
    private static readonly Dictionary<long, Ghost> Ghosts = new();

    /// <summary>Any thread (the patches ask): ghost entity id -> ghost.</summary>
    private static readonly ConcurrentDictionary<long, Ghost> ByEntity = new();
    private static int m_count;

    /// <summary>A character this node wants to show: its node, and whether the Registry listed it (until
    /// <see cref="ListedMs"/> plus the lease) or the operator route asked for it (until it is taken back).</summary>
    private sealed record Watching(string Source, bool Manual, long ListedMs);

    /// <summary>Source character id -> its watch.</summary>
    private static readonly ConcurrentDictionary<long, Watching> Watched = new();
    private static readonly ConcurrentDictionary<long, bool> Installing = new();
    private static readonly ConcurrentQueue<(long DueMs, string Source, Sample Sample)> Incoming =
        new();

    /// <summary>Game thread: the watched characters that sit in a seat now (<see cref="Seated"/>).</summary>
    private static readonly Dictionary<long, Seat> Seats = new();

    /// <summary>Game thread: the nodes this one subscribed to last.</summary>
    private static string[] m_sources = Array.Empty<string>();

    /// <summary>The nodes a subscription is on its way to; true when another one is due after it.</summary>
    private static readonly ConcurrentDictionary<string, bool> Renewing = new();
    private static long m_nextSubscribeMs;

    // ------------------------------------------------------------------ source state

    private sealed class Subscriber
    {
        public string Node;
        public long[] Characters = Array.Empty<long>();
        public long ExpiresMs;
        public readonly ConcurrentQueue<Sample> Out = new();
        public int Sending;
    }

    private static readonly ConcurrentDictionary<string, Subscriber> Subscribers = new();

    /// <summary>Game thread: the living samples of each fed character, oldest first (<see cref="TryPoseAt"/>).</summary>
    private static readonly Dictionary<long, List<Sample>> Poses = new();

    /// <summary>Game thread: the characters of this node last seen on their way to another node.</summary>
    private static readonly HashSet<long> Left = new();
    private static long m_frame;

    // ------------------------------------------------------------------ counters (any thread)

    private static long m_samplesIn,
        m_samplesOut,
        m_feedErrors,
        m_built,
        m_closed,
        m_damage,
        m_ticksSpent,
        m_ticksRun,
        m_ticksWorst;
    private static readonly List<object> RecentDamage = new();
    private static readonly List<object> RecentClosed = new();

    private static readonly HttpClient Http = PeerClient();

    private static HttpClient PeerClient()
    {
        HttpClient client = ClusterHttp.Client(TimeSpan.FromSeconds(10));
        ClusterRuntime.AuthorizeRegistryClient(client);
        return client;
    }

    private static string NodeId => Environment.GetEnvironmentVariable("CLUSTER_NODE_ID") ?? "node";
    private static bool Enabled => ClusterConfig.GetBool("ghostCharacter.enabled");

    // ================================================================== patches' queries

    internal static bool Any => Volatile.Read(ref m_count) != 0;

    /// <summary>The state the simulating node last sent for a ghost, which its clients animate it from.</summary>
    internal static bool TryState(MyCharacter character, out MyCharacterClientState state)
    {
        state = default;
        if (!Any || !ByEntity.TryGetValue(character.EntityId, out Ghost ghost))
            return false;
        state = ghost.Last.State;
        return true;
    }

    /// <summary>The velocity a ghost moves with, null for anything else.</summary>
    internal static Vector3? VelocityOf(long entityId) =>
        Any && ByEntity.TryGetValue(entityId, out Ghost ghost) ? ghost.Last.Velocity : null;

    /// <summary>Game thread (MyCharacter.DoDamage prefix): damage to a ghost is not applied here.</summary>
    internal static void OnDamage(MyCharacter ghost, float damage, MyStringHash type, long attacker)
    {
        Interlocked.Increment(ref m_damage);
        lock (RecentDamage)
        {
            if (RecentDamage.Count >= 32)
                RecentDamage.RemoveAt(0);
            RecentDamage.Add(
                new
                {
                    ghost = ghost.EntityId,
                    type = type.String,
                    damage,
                    attacker,
                }
            );
        }
    }

    // ================================================================== frame

    /// <summary>Every game frame on a regular node (ClusterRuntime.Tick).</summary>
    internal static void Tick()
    {
        long started = Stopwatch.GetTimestamp();
        TickAll();
        long spent = Stopwatch.GetTimestamp() - started;
        Interlocked.Add(ref m_ticksSpent, spent);
        Interlocked.Increment(ref m_ticksRun);
        if (spent > Interlocked.Read(ref m_ticksWorst))
            Interlocked.Exchange(ref m_ticksWorst, spent);
    }

    private static void TickAll()
    {
        if (
            Ghosts.Count == 0
            && Seats.Count == 0
            && Incoming.IsEmpty
            && Watched.IsEmpty
            && Subscribers.IsEmpty
            && !GhostGrids.Feeds
        )
            return;
        m_frame++;
        long nowMs = Environment.TickCount64;
        while (Incoming.TryPeek(out var next) && next.DueMs <= nowMs)
            if (Incoming.TryDequeue(out next))
                Take(next.Source, next.Sample, nowMs);
        long wall = DateTime.UtcNow.Ticks;
        long lostMs = ClusterConfig.GetInt("ghostCharacter.lostMs");
        double maxAge = ClusterConfig.GetInt("ghostCharacter.maxExtrapolationMs") / 1000.0;
        bool enabled = Enabled;
        foreach (Ghost ghost in Ghosts.Values.ToArray())
            if (Stale(ghost, nowMs, lostMs, enabled) is CloseReason reason)
                Drop(ghost, reason);
            else
                Place(ghost, maxAge);
        if (Seats.Count > 0)
            foreach (Seat seat in Seats.Values.ToArray())
                if (
                    !Watched.TryGetValue(seat.Character, out Watching watch)
                    || watch.Source != seat.Node
                )
                    Unseat(seat.Character);
        if (!Watched.IsEmpty || m_sources.Length > 0)
            Subscribe(nowMs);
        if (GhostGrids.Feeds && enabled && m_frame % 15 == 0)
            AnnouncePilots(nowMs, wall);
        if (!Subscribers.IsEmpty)
            TickSource(nowMs, wall);
    }

    // ================================================================== viewer

    /// <summary>Why a ghost must close now, null while it stays.</summary>
    private static CloseReason? Stale(Ghost ghost, long nowMs, long lostMs, bool enabled)
    {
        if (ghost.Entity.MarkedForClose)
            return CloseReason.Removed;
        // The body itself is here now (it came with its carrier): one character, not two.
        if (MyEntities.EntityExists(ghost.Source))
            return CloseReason.Hopped;
        if (!enabled)
            return CloseReason.Disabled;
        if (!Watched.TryGetValue(ghost.Source, out Watching watch) || watch.Source != ghost.Node)
            return ghost.Dead ? CloseReason.Dead : CloseReason.LeftRange;
        if (nowMs - ghost.SeenMs > lostMs)
            return CloseReason.FeedStale;
        return null;
    }

    /// <summary>Game thread: the seat of a watched character ended.</summary>
    private static void Unseat(long character)
    {
        if (Seats.Remove(character, out Seat seat))
            Raise(nameof(LeftSeat), LeftSeat, handler => handler(seat));
    }

    /// <summary>Heartbeat thread: the Registry's list of the characters of other nodes to show (the answer's
    /// <c>NearbyCharacters</c>: <c>[{Source, Characters}]</c>). A character it no longer lists stays watched for
    /// <c>ghost.leaseSeconds</c>, so a body at the edge of the range does not come and go.</summary>
    internal static void Discover(JsonElement views)
    {
        long now = Environment.TickCount64;
        bool changed = false;
        if (Enabled && views.ValueKind == JsonValueKind.Array)
            foreach (JsonElement view in views.EnumerateArray())
            {
                string source = view.GetProperty("Source").GetString();
                if (string.IsNullOrEmpty(source) || source == NodeId)
                    continue;
                foreach (JsonElement id in view.GetProperty("Characters").EnumerateArray())
                {
                    long character = id.GetInt64();
                    if (Watched.TryGetValue(character, out Watching was) && was.Manual)
                        continue;
                    changed |= was?.Source != source;
                    Watched[character] = new Watching(source, false, now);
                }
            }
        long lease = ClusterConfig.GetInt("ghost.leaseSeconds") * 1000L;
        foreach ((long character, Watching watch) in Watched)
            if (!watch.Manual && (!Enabled || now - watch.ListedMs > lease))
                changed |= Watched.TryRemove(character, out _);
        if (changed)
            Interlocked.Exchange(ref m_nextSubscribeMs, 0);
    }

    /// <summary>SE-3007: a body left for <paramref name="source"/> just now: watched there from now on, as if the
    /// Registry had listed it, which it does within its next heartbeats when somebody here is near.</summary>
    internal static void Expect(string source, long character)
    {
        if (!Enabled || !KeptView.Enabled || string.IsNullOrEmpty(source) || source == NodeId)
            return;
        Watched[character] = new Watching(source, false, Environment.TickCount64);
        Interlocked.Exchange(ref m_nextSubscribeMs, 0);
    }

    /// <summary>Game thread: the body of <paramref name="character"/> is about to be built on this node (a hop, a
    /// send). Its ghost goes first, so the body does not come up inside its own picture.</summary>
    internal static void MakeWay(long character)
    {
        Watched.TryRemove(character, out _);
        if (Ghosts.TryGetValue(character, out Ghost ghost))
            Drop(ghost, CloseReason.Hopped);
        Unseat(character);
    }

    /// <summary>Handler thread: POST /cluster/ghost-character-watch?source=&amp;character= (tests and the operator).</summary>
    internal static object Watch(string source, long character)
    {
        if (!Enabled)
            throw new InvalidOperationException("ghostCharacter.enabled is false");
        if (string.IsNullOrWhiteSpace(source) || source == NodeId)
            throw new ArgumentException("source must name another node");
        Watched[character] = new Watching(source, true, 0);
        Interlocked.Exchange(ref m_nextSubscribeMs, 0);
        return new { character, source };
    }

    /// <summary>Handler thread: DELETE /cluster/ghost-character-watch[?character=]; without an id, every watch.</summary>
    internal static object Unwatch(long? character)
    {
        long[] ids = character is long one ? new[] { one } : Watched.Keys.ToArray();
        foreach (long id in ids)
            Watched.TryRemove(id, out _);
        Interlocked.Exchange(ref m_nextSubscribeMs, 0);
        return new { unwatched = ids.Length };
    }

    /// <summary>Renews the subscriptions every 3 s, off the game thread: each source gets the ids watched on it. Each
    /// on its own, so a source that hangs or is gone costs the ghosts of the others nothing.</summary>
    private static void Subscribe(long nowMs)
    {
        if (nowMs < Interlocked.Read(ref m_nextSubscribeMs))
            return;
        Interlocked.Exchange(ref m_nextSubscribeMs, nowMs + 3000);
        Dictionary<string, long[]> bySource = Watched
            .GroupBy(pair => pair.Value.Source)
            .ToDictionary(group => group.Key, group => group.Select(p => p.Key).ToArray());
        // A source left without a watch is told so once: an empty set ends the subscription. When that is lost, the
        // lease ends it.
        string[] ended = m_sources.Where(source => !bySource.ContainsKey(source)).ToArray();
        m_sources = bySource.Keys.ToArray();
        foreach (string source in ended)
            bySource[source] = Array.Empty<long>();
        foreach ((string source, long[] ids) in bySource)
            if (Renewing.TryAdd(source, false))
                Task.Run(() => Renew(source, ids));
            else
                Renewing.TryUpdate(source, true, false);
    }

    private static void Renew(string source, long[] ids)
    {
        try
        {
            string control = SpawnDirectorService.ResolveNodeControl(source).Control;
            using HttpResponseMessage response = Http.PostAsync(
                    control.TrimEnd('/')
                        + "/cluster/ghost-character-subscribe?node="
                        + Uri.EscapeDataString(NodeId)
                        + "&feed="
                        + FeedVersion.ToString(CultureInfo.InvariantCulture),
                    new StringContent(string.Join(",", ids))
                )
                .GetAwaiter()
                .GetResult();
            if (!response.IsSuccessStatusCode)
                Log("subscribe to " + source + " answered " + (int)response.StatusCode);
        }
        catch (Exception exception)
        {
            Log("subscribe to " + source + " failed: " + exception.Message);
        }
        finally
        {
            // The set may have changed meanwhile.
            if (Renewing.TryRemove(source, out bool again) && again)
                Interlocked.Exchange(ref m_nextSubscribeMs, 0);
        }
    }

    /// <summary>Handler thread: POST /cluster/ghost-character-feed, a batch of samples from a source. Held back by
    /// <c>ghost.testDelayMs</c> when a test sets it.</summary>
    internal static int OnFeed(string source, byte[] body)
    {
        if (!Enabled)
            return 0;
        long due = Environment.TickCount64 + ClusterConfig.GetInt("ghost.testDelayMs");
        List<Sample> samples = Decode(body, out byte version);
        FeedVersions[source] = version;
        foreach (Sample sample in samples)
            Incoming.Enqueue((due, source, sample));
        Interlocked.Add(ref m_samplesIn, samples.Count);
        return samples.Count;
    }

    /// <summary>Game thread: one sample. The first one of a watched character starts the build of its ghost.</summary>
    private static void Take(string source, Sample sample, long nowMs)
    {
        // A record from a seat of a ghost grid shown here is a listing in itself (AnnouncePilots).
        if (
            sample.Is(SampleFlags.InSeat)
            && GhostGrids.ShowsGridOf(sample.SeatGrid, source)
            && !(Watched.TryGetValue(sample.Character, out Watching listed) && listed.Manual)
        )
        {
            Watched[sample.Character] = new Watching(source, false, nowMs);
            if (listed?.Source != source)
                Interlocked.Exchange(ref m_nextSubscribeMs, 0);
        }
        // Only from the node the character is watched on: after a hop its old node still says "gone" for a while.
        if (!Watched.TryGetValue(sample.Character, out Watching watch) || watch.Source != source)
            return;
        Ghosts.TryGetValue(sample.Character, out Ghost ghost);
        if (PlaysHere(sample.Identity))
        {
            if (ghost != null)
                Drop(ghost, CloseReason.LeftRange);
            Unseat(sample.Character);
            return;
        }
        if (sample.Is(SampleFlags.Gone))
        {
            if (ghost != null)
                Drop(
                    ghost,
                    sample.Is(SampleFlags.InSeat) ? CloseReason.Seated
                        : sample.Is(SampleFlags.Leaving) ? CloseReason.Hopped
                        : ghost.Dead ? CloseReason.Dead
                        : CloseReason.Logout
                );
            Sit(source, sample);
            return;
        }
        Unseat(sample.Character);
        if (ghost == null)
        {
            if (
                !MyEntities.EntityExists(sample.Character)
                && Installing.TryAdd(sample.Character, true)
            )
                Task.Run(() => Fetch(source, sample.Character));
            return;
        }
        if (sample.WallTicks < ghost.Last.WallTicks)
            return;
        bool dead = sample.Is(SampleFlags.Dead);
        // The clients keep the last living state: one that reads "Died" as plain state before the kill event skips
        // the death animation and leaves the body standing (DieInternal returns at once in that state).
        if (dead)
        {
            sample = sample with { State = ghost.Last.State };
            // The Registry lists the living only: the body lies here for as long as it does at its node.
            if (!watch.Manual)
                Watched[sample.Character] = watch with { ListedMs = nowMs };
        }
        ghost.Last = sample;
        ghost.SeenMs = nowMs;
        MyCharacter entity = ghost.Entity;
        // What the node itself reads: a turret aims lower at a crouching character and leaves a dead one alone.
        MyCharacterMovementEnum state = dead
            ? MyCharacterMovementEnum.Died
            : sample.State.MovementState;
        if (entity.GetCurrentMovementState() != state)
            entity.SetCurrentMovementState(state);
        if (sample.Held != ghost.Held)
            Hold(ghost, sample.Held);
        if (dead && !ghost.Dead)
        {
            ghost.Dead = true;
            Raise(nameof(Died), Died, handler => handler(ghost.Info));
            // The clients' part of a death only: the body dies where it is simulated.
            MyMultiplayer.RaiseEvent(
                entity,
                x => x.OnKillCharacter,
                new MyDamageInformation(false, 0, MyDamageType.Unknown, 0),
                sample.Velocity
            );
        }
    }

    /// <summary>Whether a client of this node plays that identity. Its body is on its way here, or its session on its
    /// way to the body (a hop, a reconnect): a player never sees a ghost of itself meanwhile.</summary>
    private static bool PlaysHere(long identity) =>
        identity != 0
        && MySession.Static.Players.TryGetPlayerId(identity, out MyPlayer.PlayerId id)
        && ReplicationServerPatch.IsClientReady(id.SteamId);

    /// <summary>Game thread: a "gone" record of a watched character: in a seat (new, or another one) or not.</summary>
    private static void Sit(string source, Sample sample)
    {
        Seat seat = new(
            source,
            sample.Character,
            sample.Identity,
            sample.SeatGrid,
            sample.SeatBlock
        );
        bool sits = sample.Is(SampleFlags.InSeat);
        if (Seats.TryGetValue(sample.Character, out Seat was) && sits && was == seat)
            return;
        Unseat(sample.Character);
        if (!sits)
            return;
        Seats[sample.Character] = seat;
        Raise(nameof(Seated), Seated, handler => handler(seat));
    }

    /// <summary>Game thread: the ghost takes the weapon or tool in hand, as the server does for a player's request,
    /// without the inventory item: a ghost carries nothing.</summary>
    private static void Hold(Ghost ghost, string held)
    {
        ghost.Held = held;
        MyCharacter entity = ghost.Entity;
        if (held.Length == 0 || !MyDefinitionId.TryParse(held, out MyDefinitionId weapon))
        {
            MyMultiplayer.RaiseEvent(entity, x => x.UnequipWeapon);
            return;
        }
        SerializableDefinitionId? id = weapon;
        long gun = MyEntityIdentifier.AllocateId();
        entity.SwitchToWeaponSuccess(weapon, null, gun);
        MyMultiplayer.RaiseEvent(entity, x => x.OnSwitchToWeaponSuccess, id, (uint?)null, gun);
    }

    /// <summary>Game thread: the ghost where its character is now, by its last sample and the time since that was measured.
    /// This compares the clocks of two hosts: 10 ms apart are 1 m at 100 m/s.</summary>
    private static void Place(Ghost ghost, double maxAge)
    {
        Sample last = ghost.Last;
        (double age, long shownTicks) = GhostCharacterHitRules.Shown(
            last.WallTicks,
            (DateTime.UtcNow.Ticks - last.WallTicks) / (double)TimeSpan.TicksPerSecond,
            maxAge
        );
        ghost.ShownTicks = last.WallTicks == 0 ? 0 : shownTicks;
        MatrixD matrix = MatrixD.CreateFromQuaternion(last.Rotation);
        matrix.Translation = last.Position + (Vector3D)last.Velocity * age;
        ghost.Entity.PositionComp.SetWorldMatrix(ref matrix);
        if (ghost.Entity.Physics != null)
            ghost.Entity.Physics.LinearVelocity = last.Velocity;
        // The character's own update keeps this; its contact damage skips a body whose velocity jumped by 10 m/s.
        ghost.Entity.m_previousLinearVelocity = last.Velocity;
        // Bullets are tested against capsules the game keeps until the character's own update, which a ghost has none
        // of: without this they stay where the ghost was first shot at.
        ghost.Entity.m_characterBoneCapsulesReady = false;
    }

    private static void Fetch(string node, long character)
    {
        try
        {
            byte[] body = Download(node, character);
            ClusterControlServer.Invoke(() => Install(node, character, body));
        }
        catch (Exception exception)
        {
            Log("no ghost of character " + character + " of " + node + ": " + exception.Message);
            // Every record starts a build while there is no ghost: not at the feed's rate when builds fail.
            Thread.Sleep(1000);
        }
        finally
        {
            Installing.TryRemove(character, out _);
        }
    }

    private static byte[] Download(string node, long character)
    {
        string control = SpawnDirectorService.ResolveNodeControl(node).Control;
        using HttpResponseMessage response = Http.GetAsync(
                control.TrimEnd('/')
                    + "/cluster/ghost-character-snapshot?character="
                    + character.ToString(CultureInfo.InvariantCulture)
            )
            .GetAwaiter()
            .GetResult();
        byte[] body = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(Encoding.UTF8.GetString(body));
        return body;
    }

    /// <summary>Game thread: builds the ghost from the character's builder. It gets an entity id of its own, so no
    /// code can take it for the body (SE-2955); it carries nothing and is never saved.</summary>
    private static bool Install(string node, long character, byte[] snapshot)
    {
        if (
            !Enabled
            || !Watched.ContainsKey(character)
            || Ghosts.ContainsKey(character)
            || MyEntities.EntityExists(character)
        )
            return false;
        using MemoryStream stream = new MemoryStream(snapshot, writable: false);
        if (
            !MyObjectBuilderSerializerKeen.DeserializeXML(
                stream,
                out MyObjectBuilder_Character builder
            )
        )
            throw new InvalidDataException("unreadable character");
        builder.EntityId = MyEntityIdentifier.AllocateId();
        builder.Name = null;
        builder.HandWeapon = null;
        builder.Inventory = null;
        builder.IsPersistenceCharacter = false;
        MyCharacter entity =
            Create(builder)
            ?? throw new InvalidOperationException("the ghost character was not created");
        entity.Save = false;
        Ghost ghost = new Ghost
        {
            Source = character,
            Node = node,
            Entity = entity,
            Identity = entity.GetPlayerIdentityId(),
            SeenMs = Environment.TickCount64,
            Last = new Sample(
                character,
                0,
                SampleFlags.None,
                entity.PositionComp.GetPosition(),
                Quaternion.CreateFromRotationMatrix(entity.WorldMatrix),
                Vector3.Zero,
                default,
                ""
            ),
        };
        // Known as a ghost before the Add: the update orchestrator must not take it.
        ByEntity[entity.EntityId] = ghost;
        Interlocked.Increment(ref m_count);
        MyEntities.Add(entity);
        // A client shows movement from its second snapshot on: the first ones go out at the game's high priority.
        GhostGrids.Boost(entity.EntityId);
        Ghosts[character] = ghost;
        Interlocked.Increment(ref m_built);
        Log("ghost " + entity.EntityId + " of character " + character + " of " + node);
        Raise(nameof(Built), Built, handler => handler(ghost.Info));
        return true;
    }

    /// <summary>This thread is initializing a ghost's entity. <see cref="MyCharacterPatch.CharacterLoaded"/> puts
    /// every other body into its owner's saved set. A ghost there would be the body the game gives its player on a
    /// join: they would sit in the cockpit of the ghost ship, which the control check answers with a reconnect.</summary>
    [field: ThreadStatic]
    internal static bool Creating { get; private set; }

    private static MyCharacter Create(MyObjectBuilder_Character builder)
    {
        Creating = true;
        try
        {
            return MyEntities.CreateFromObjectBuilder(builder, fadeIn: false) as MyCharacter;
        }
        finally
        {
            Creating = false;
        }
    }

    private static void Drop(Ghost ghost, CloseReason reason)
    {
        Raise(nameof(Closed), Closed, handler => handler(ghost.Info, reason));
        lock (RecentClosed)
        {
            if (RecentClosed.Count >= 16)
                RecentClosed.RemoveAt(0);
            RecentClosed.Add(new { character = ghost.Source, reason = reason.ToString() });
        }
        Ghosts.Remove(ghost.Source);
        if (ByEntity.TryRemove(ghost.Entity.EntityId, out _))
            Interlocked.Decrement(ref m_count);
        if (reason == CloseReason.Hopped)
            KeptView.HoldBody(ghost.Entity);
        if (!ghost.Entity.MarkedForClose)
            ClusterCloseScope.Run(() => ghost.Entity.Close());
        Interlocked.Increment(ref m_closed);
    }

    // ================================================================== source

    /// <summary>Handler thread: GET /cluster/ghost-character-snapshot?character= -> the character's builder as XML.</summary>
    internal static byte[] Snapshot(long character) =>
        ClusterControlServer.Invoke(() =>
        {
            if (
                MyEntities.GetEntityById(character)
                    is not MyCharacter { MarkedForClose: false } body
                || IsGhost(body)
            )
                throw new InvalidOperationException("No character " + character + " to show here");
            using MemoryStream stream = new MemoryStream();
            if (!MyObjectBuilderSerializerKeen.SerializeXML(stream, body.GetObjectBuilder(true)))
                throw new InvalidDataException("the character did not serialize");
            return stream.ToArray();
        });

    /// <summary>Handler thread: POST /cluster/ghost-character-subscribe?node=&amp;feed= with the character ids, comma separated:
    /// what this node feeds that node for <c>ghost.leaseSeconds</c>. An empty set ends the subscription.</summary>
    internal static object OnSubscribe(string node, string body, byte version = 0)
    {
        FeedVersions[node] = version;
        long[] ids = body.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(id => long.Parse(id.Trim(), CultureInfo.InvariantCulture))
            .ToArray();
        if (ids.Length == 0 || !Enabled)
        {
            Subscribers.TryRemove(node, out _);
            return new { node, characters = 0 };
        }
        Subscriber subscriber = Subscribers.GetOrAdd(node, _ => new Subscriber { Node = node });
        subscriber.Characters = ids;
        subscriber.ExpiresMs =
            Environment.TickCount64 + ClusterConfig.GetInt("ghost.leaseSeconds") * 1000L;
        return new { node, characters = ids.Length };
    }

    /// <summary>Game thread: every <c>ghostCharacter.feedFrames</c> frames each subscriber gets a sample of every
    /// character it asked for.</summary>
    private static void TickSource(long nowMs, long wall)
    {
        if (m_frame % Math.Max(1, ClusterConfig.GetInt("ghostCharacter.feedFrames")) != 0)
            return;
        foreach (Subscriber subscriber in Subscribers.Values)
        {
            if (nowMs > subscriber.ExpiresMs)
            {
                Subscribers.TryRemove(subscriber.Node, out _);
                continue;
            }
            foreach (long character in subscriber.Characters)
                subscriber.Out.Enqueue(Remember(Measure(character, wall)));
            if (Interlocked.Exchange(ref subscriber.Sending, 1) == 0)
                Task.Run(() => Send(subscriber));
        }
    }

    /// <summary>
    /// Game thread: a pilot is told to every node that is fed the grid of its seat, whether the Registry lists it for
    /// that node or not: the Registry knows only players, by the place of their body, and a pilot can also be an NPC,
    /// or sit far from the hull that is near the viewer. The first record makes the node watch the character
    /// (<see cref="Take"/>), and from then on it is fed like any other.
    /// </summary>
    private static void AnnouncePilots(long nowMs, long wall)
    {
        foreach ((string node, long[] pilots) in GhostGrids.PilotsByViewer())
        {
            Subscriber subscriber = Subscribers.GetOrAdd(node, _ => new Subscriber { Node = node });
            long[] fed =
                nowMs <= subscriber.ExpiresMs ? subscriber.Characters : Array.Empty<long>();
            foreach (long character in pilots)
                if (Array.IndexOf(fed, character) < 0)
                    subscriber.Out.Enqueue(Measure(character, wall));
            if (!subscriber.Out.IsEmpty && Interlocked.Exchange(ref subscriber.Sending, 1) == 0)
                Task.Run(() => Send(subscriber));
        }
    }

    /// <summary>Keeps a sample in the character's pose history. A character nobody is fed any more loses its
    /// history when its last sample is older than the history is long.</summary>
    private static Sample Remember(Sample sample)
    {
        long oldest = sample.WallTicks - (long)(PoseSeconds * TimeSpan.TicksPerSecond);
        if (m_frame % 600 == 0)
            foreach (
                long stale in Poses
                    .Where(p => p.Value[^1].WallTicks < oldest)
                    .Select(p => p.Key)
                    .ToArray()
            )
                Poses.Remove(stale);
        if ((sample.Flags & ~SampleFlags.Leaving) != 0)
        {
            Poses.Remove(sample.Character);
            return sample;
        }
        if (!Poses.TryGetValue(sample.Character, out List<Sample> poses))
            Poses[sample.Character] = poses = new List<Sample>();
        // Two showing nodes get the same sample in one frame.
        if (poses.Count > 0 && poses[^1].WallTicks == sample.WallTicks)
            return sample;
        poses.Add(sample);
        poses.RemoveAll(pose => pose.WallTicks < oldest);
        return sample;
    }

    /// <summary>Game thread: the record of a character of this node now.</summary>
    private static Sample Measure(long character, long wall)
    {
        if (
            MyEntities.GetEntityById(character) is not MyCharacter { MarkedForClose: false } body
            || IsGhost(body)
        )
            return new Sample(
                character,
                wall,
                SampleFlags.Gone | (Left.Contains(character) ? SampleFlags.Leaving : 0),
                default,
                default,
                default,
                default,
                ""
            );
        SampleFlags flags = body.IsDead ? SampleFlags.Dead : 0;
        if (CharacterUnits.InTransit(character))
        {
            Left.Add(character);
            flags |= SampleFlags.Leaving;
        }
        else
            Left.Remove(character);
        MyCubeBlock seat = body.Parent as MyCubeBlock;
        if (body.Parent != null)
            flags |= SampleFlags.Gone | (seat != null ? SampleFlags.InSeat : 0);
        body.GetNetState(out MyCharacterClientState state);
        MatrixD world = body.WorldMatrix;
        return new Sample(
            character,
            wall,
            flags,
            world.Translation,
            Quaternion.CreateFromRotationMatrix(world),
            body.Physics?.LinearVelocity ?? Vector3.Zero,
            state,
            body.CurrentWeapon?.DefinitionId.ToString() ?? "",
            body.GetPlayerIdentityId(),
            seat?.CubeGrid.EntityId ?? 0,
            seat?.EntityId ?? 0
        );
    }

    private static void Send(Subscriber subscriber)
    {
        try
        {
            List<Sample> batch = new List<Sample>();
            while (subscriber.Out.TryDequeue(out Sample sample))
                batch.Add(sample);
            string control = SpawnDirectorService.ResolveNodeControl(subscriber.Node).Control;
            using HttpResponseMessage response = Http.PostAsync(
                    control.TrimEnd('/')
                        + "/cluster/ghost-character-feed?source="
                        + Uri.EscapeDataString(NodeId),
                    new ByteArrayContent(Encode(batch))
                )
                .GetAwaiter()
                .GetResult();
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException("answered " + (int)response.StatusCode);
            Interlocked.Add(ref m_samplesOut, batch.Count);
        }
        catch (Exception exception)
        {
            // The next sample replaces what was lost: each one carries the whole state.
            if (Interlocked.Increment(ref m_feedErrors) % 100 == 1)
                Log("feed to " + subscriber.Node + " failed: " + exception.Message);
            while (subscriber.Out.TryDequeue(out _)) { }
        }
        finally
        {
            Interlocked.Exchange(ref subscriber.Sending, 0);
        }
    }

    // ================================================================== routes and status

    /// <summary>The control routes of ghost characters. True when <paramref name="path"/> was one of them.</summary>
    internal static bool TryHandle(HttpListenerContext context, string path)
    {
        string route = path.TrimEnd('/');
        route = route.Substring(route.LastIndexOf('/') + 1).ToLowerInvariant();
        string method = context.Request.HttpMethod;
        var query = context.Request.QueryString;
        long? character = query["character"] is string id
            ? long.Parse(id, CultureInfo.InvariantCulture)
            : null;
        object answer;
        switch (route, method)
        {
            case ("ghost-characters", "GET"):
                answer = Status(query["reset"] == "true");
                break;
            case ("ghost-character-hits", "GET"):
                answer = HitStatus(query["reset"] == "true");
                break;
            case ("ghost-character-watch", "POST"):
                answer = Watch(
                    query["source"],
                    character ?? throw new ArgumentException("character")
                );
                break;
            case ("ghost-character-watch", "DELETE"):
                answer = Unwatch(character);
                break;
            case ("ghost-character-subscribe", "POST"):
                answer = OnSubscribe(
                    query["node"] ?? throw new ArgumentException("node"),
                    Encoding.UTF8.GetString(ClusterProtocol.HttpListenerBodyRead.ReadAll(context)),
                    byte.TryParse(query["feed"], out byte version) ? version : (byte)0
                );
                break;
            case ("ghost-character-feed", "POST"):
                answer = new
                {
                    samples = OnFeed(
                        query["source"] ?? throw new ArgumentException("source"),
                        ClusterProtocol.HttpListenerBodyRead.ReadAll(context)
                    ),
                };
                break;
            case ("ghost-character-snapshot", "GET"):
                long shown = character ?? throw new ArgumentException("character");
                Task.Run(() => AnswerSnapshot(context, shown));
                return true;
            default:
                return false;
        }
        Write(context, "application/json", JsonSerializer.SerializeToUtf8Bytes(answer));
        return true;
    }

    /// <summary>How many snapshots may wait for the game thread at a time: it serializes all that wait in one frame.</summary>
    private static readonly SemaphoreSlim SnapshotGate = new(4);

    /// <summary>Off the listener thread, which serves the node's other control requests meanwhile: a crowd that comes
    /// into range asks for a snapshot of each body at once.</summary>
    private static async Task AnswerSnapshot(HttpListenerContext context, long character)
    {
        await SnapshotGate.WaitAsync();
        try
        {
            Write(context, "application/xml", Snapshot(character));
        }
        catch (Exception exception)
        {
            Log("snapshot of character " + character + " failed: " + exception.Message);
            try
            {
                Write(context, "text/plain", Encoding.UTF8.GetBytes(exception.Message), 500);
            }
            catch (Exception) { } // The node that asked is gone.
        }
        finally
        {
            SnapshotGate.Release();
        }
    }

    private static void Write(
        HttpListenerContext context,
        string type,
        byte[] body,
        int status = 200
    )
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = type;
        context.Response.ContentLength64 = body.Length;
        context.Response.OutputStream.Write(body, 0, body.Length);
        context.Response.Close();
    }

    /// <summary>Handler thread: GET /cluster/ghost-characters[?reset=true].</summary>
    private static object Status(bool reset)
    {
        object[] ghosts = ClusterControlServer.Invoke(() =>
            Ghosts
                .Values.Select(ghost =>
                    (object)
                        new
                        {
                            character = ghost.Source,
                            source = ghost.Node,
                            entity = ghost.Entity.EntityId,
                            identity = ghost.Identity,
                            position = Raw(ghost.Entity.PositionComp.GetPosition()),
                            fed = Raw(ghost.Last.Position),
                            speed = ghost.Last.Velocity.Length(),
                            state = ghost.Last.State.MovementState.ToString(),
                            jetpack = ghost.Last.State.Jetpack,
                            held = ghost.Held,
                            weapon = ghost.Entity.CurrentWeapon?.DefinitionId.ToString() ?? "",
                            dead = ghost.Dead,
                            physics = ghost.Entity.Physics?.Enabled ?? false,
                            ageMs = Environment.TickCount64 - ghost.SeenMs,
                        }
                )
                .ToArray()
        );
        object[] damage;
        lock (RecentDamage)
        {
            damage = RecentDamage.ToArray();
            if (reset)
                RecentDamage.Clear();
        }
        var status = new
        {
            enabled = Enabled,
            ghosts,
            watched = Watched.ToDictionary(
                pair => pair.Key.ToString(),
                pair => new { source = pair.Value.Source, manual = pair.Value.Manual }
            ),
            subscribers = Subscribers.Values.ToDictionary(s => s.Node, s => s.Characters),
            samplesIn = Interlocked.Read(ref m_samplesIn),
            samplesOut = Interlocked.Read(ref m_samplesOut),
            feedErrors = Interlocked.Read(ref m_feedErrors),
            built = Interlocked.Read(ref m_built),
            closed = Interlocked.Read(ref m_closed),
            damage = Interlocked.Read(ref m_damage),
            recentDamage = damage,
            // This part's own work on the game thread per frame since the last reset, both roles.
            frames = Interlocked.Read(ref m_ticksRun),
            usPerFrame = Microseconds(Interlocked.Read(ref m_ticksSpent))
                / Math.Max(1, Interlocked.Read(ref m_ticksRun)),
            usWorstFrame = Microseconds(Interlocked.Read(ref m_ticksWorst)),
            feedVersions = FeedVersions.ToDictionary(p => p.Key, p => p.Value),
            seats = ClusterControlServer.Invoke(() => Seats.Values.ToArray()),
            pilots = ClusterControlServer.Invoke(PilotStatus),
            recentClosed = Copy(RecentClosed),
        };
        if (reset)
        {
            Interlocked.Exchange(ref m_samplesIn, 0);
            Interlocked.Exchange(ref m_samplesOut, 0);
            Interlocked.Exchange(ref m_damage, 0);
            Interlocked.Exchange(ref m_ticksSpent, 0);
            Interlocked.Exchange(ref m_ticksRun, 0);
            Interlocked.Exchange(ref m_ticksWorst, 0);
        }
        return status;
    }

    private static double Microseconds(long ticks) =>
        Math.Round(ticks * 1e6 / Stopwatch.Frequency, 2);

    private static object[] Copy(List<object> list)
    {
        lock (list)
            return list.ToArray();
    }

    private static double[] Raw(Vector3D v) => new[] { v.X, v.Y, v.Z };

    private static void Log(string message) => GhostGrids.Log("characters: " + message);
}
