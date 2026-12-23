using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
/// A viewer watches a character (<see cref="Watch"/>), subscribes to its node for <c>ghost.leaseSeconds</c> and
/// builds the ghost from the character's builder (<c>GET /cluster/ghost-character-snapshot</c>) at the first sample.
/// A ghost with no sample for <c>ghostCharacter.lostMs</c> is closed. <c>ghostCharacter.enabled=false</c> switches
/// all of it off: nothing is built, fed or accepted.
/// </summary>
internal static class GhostCharacters
{
    private const byte Gone = 1;
    private const byte Dead = 2;

    /// <summary>A character at a wall time, as its node sends it. <see cref="Held"/> is the weapon's definition id or
    /// empty; a <see cref="Gone"/> sample says the character is no longer there to show (closed or seated).</summary>
    private readonly record struct Sample(
        long Character,
        long WallTicks,
        byte Flags,
        Vector3D Position,
        Quaternion Rotation,
        Vector3 Velocity,
        MyCharacterClientState State,
        string Held
    )
    {
        internal void Write(BinaryWriter writer)
        {
            writer.Write(Character);
            writer.Write(WallTicks);
            writer.Write(Flags);
            writer.Write(Position.X);
            writer.Write(Position.Y);
            writer.Write(Position.Z);
            Put(writer, Rotation);
            Put(writer, Velocity);
            writer.Write(State.HeadX);
            writer.Write(State.HeadY);
            writer.Write((ushort)State.MovementState);
            writer.Write((ushort)State.MovementFlags);
            writer.Write(State.Jetpack);
            writer.Write(State.Dampeners);
            writer.Write(State.TargetFromCamera);
            writer.Write(State.IsOnLadder);
            Put(writer, State.MoveIndicator);
            Put(writer, State.Rotation);
            writer.Write((byte)State.CharacterState);
            Put(writer, State.SupportNormal);
            writer.Write(State.MovementSpeed);
            Put(writer, State.MovementDirection);
            writer.Write(Held);
        }

        internal static Sample Read(BinaryReader reader) =>
            new(
                reader.ReadInt64(),
                reader.ReadInt64(),
                reader.ReadByte(),
                new Vector3D(reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble()),
                Turn(reader),
                Vector(reader),
                new MyCharacterClientState
                {
                    HeadX = reader.ReadSingle(),
                    HeadY = reader.ReadSingle(),
                    MovementState = (MyCharacterMovementEnum)reader.ReadUInt16(),
                    MovementFlags = (MyCharacterMovementFlags)reader.ReadUInt16(),
                    Jetpack = reader.ReadBoolean(),
                    Dampeners = reader.ReadBoolean(),
                    TargetFromCamera = reader.ReadBoolean(),
                    IsOnLadder = reader.ReadBoolean(),
                    MoveIndicator = Vector(reader),
                    Rotation = Turn(reader),
                    CharacterState = (HkCharacterStateType)reader.ReadByte(),
                    SupportNormal = Vector(reader),
                    MovementSpeed = reader.ReadSingle(),
                    MovementDirection = Vector(reader),
                    Valid = true,
                },
                reader.ReadString()
            );

        private static void Put(BinaryWriter writer, Vector3 v)
        {
            writer.Write(v.X);
            writer.Write(v.Y);
            writer.Write(v.Z);
        }

        private static void Put(BinaryWriter writer, Quaternion q)
        {
            writer.Write(q.X);
            writer.Write(q.Y);
            writer.Write(q.Z);
            writer.Write(q.W);
        }

        private static Vector3 Vector(BinaryReader reader) =>
            new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());

        private static Quaternion Turn(BinaryReader reader) =>
            new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
    }

    // ------------------------------------------------------------------ viewer state

    private sealed class Ghost
    {
        public long Source;
        public string Node;
        public MyCharacter Entity;
        public Sample Last;
        public long SeenMs;
        public string Held = "";
        public bool Dead;
    }

    /// <summary>Game thread: source character id -> its ghost here.</summary>
    private static readonly Dictionary<long, Ghost> Ghosts = new();

    /// <summary>Any thread (the patches ask): ghost entity id -> ghost.</summary>
    private static readonly ConcurrentDictionary<long, Ghost> ByEntity = new();
    private static int m_count;

    /// <summary>Source character id -> its node, for every character this node wants to show.</summary>
    private static readonly ConcurrentDictionary<long, string> Watched = new();
    private static readonly ConcurrentDictionary<long, bool> Installing = new();
    private static readonly ConcurrentQueue<(long DueMs, Sample Sample)> Incoming = new();
    private static string[] m_sources = Array.Empty<string>();
    private static int m_subscribing;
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
    private static long m_frame;

    // ------------------------------------------------------------------ counters (any thread)

    private static long m_samplesIn,
        m_samplesOut,
        m_feedErrors,
        m_built,
        m_closed,
        m_damage;
    private static readonly List<object> RecentDamage = new();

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

    internal static bool IsGhost(MyEntity entity) =>
        Any && entity != null && ByEntity.ContainsKey(entity.EntityId);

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
        if (Ghosts.Count == 0 && Incoming.IsEmpty && Watched.IsEmpty && Subscribers.IsEmpty)
            return;
        m_frame++;
        long nowMs = Environment.TickCount64;
        while (Incoming.TryPeek(out (long DueMs, Sample Sample) next) && next.DueMs <= nowMs)
            if (Incoming.TryDequeue(out next))
                Take(next.Sample, nowMs);
        long wall = DateTime.UtcNow.Ticks;
        long lostMs = ClusterConfig.GetInt("ghostCharacter.lostMs");
        double maxAge = ClusterConfig.GetInt("ghostCharacter.maxExtrapolationMs") / 1000.0;
        foreach (Ghost ghost in Ghosts.Values.ToArray())
            if (
                ghost.Entity.MarkedForClose
                || nowMs - ghost.SeenMs > lostMs
                || !Watched.ContainsKey(ghost.Source)
            )
                Drop(ghost);
            else
                Place(ghost, wall, maxAge);
        if (!Watched.IsEmpty || m_sources.Length > 0)
            Subscribe(nowMs);
        if (!Subscribers.IsEmpty)
            TickSource(nowMs, wall);
    }

    // ================================================================== viewer

    /// <summary>Handler thread: POST /cluster/ghost-character-watch?source=&amp;character= (tests and the operator).</summary>
    internal static object Watch(string source, long character)
    {
        if (!Enabled)
            throw new InvalidOperationException("ghostCharacter.enabled is false");
        if (string.IsNullOrWhiteSpace(source) || source == NodeId)
            throw new ArgumentException("source must name another node");
        Watched[character] = source;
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

    /// <summary>Renews the subscriptions every 3 s, off the game thread: each source gets the ids watched on it.</summary>
    private static void Subscribe(long nowMs)
    {
        if (
            nowMs < Interlocked.Read(ref m_nextSubscribeMs)
            || Interlocked.Exchange(ref m_subscribing, 1) == 1
        )
            return;
        Interlocked.Exchange(ref m_nextSubscribeMs, nowMs + 3000);
        Task.Run(() =>
        {
            try
            {
                Dictionary<string, long[]> bySource = Watched
                    .GroupBy(pair => pair.Value)
                    .ToDictionary(group => group.Key, group => group.Select(p => p.Key).ToArray());
                // A source left without a watch is told so once: an empty set ends the subscription.
                foreach (string source in m_sources)
                    bySource.TryAdd(source, Array.Empty<long>());
                foreach ((string source, long[] ids) in bySource)
                {
                    string control = SpawnDirectorService.ResolveNodeControl(source).Control;
                    using HttpResponseMessage response = Http.PostAsync(
                            control.TrimEnd('/')
                                + "/cluster/ghost-character-subscribe?node="
                                + Uri.EscapeDataString(NodeId),
                            new StringContent(string.Join(",", ids))
                        )
                        .GetAwaiter()
                        .GetResult();
                    if (!response.IsSuccessStatusCode)
                        Log("subscribe to " + source + " answered " + (int)response.StatusCode);
                }
                m_sources = bySource.Where(p => p.Value.Length > 0).Select(p => p.Key).ToArray();
            }
            catch (Exception exception)
            {
                Log("subscribe failed: " + exception.Message);
            }
            finally
            {
                Interlocked.Exchange(ref m_subscribing, 0);
            }
        });
    }

    /// <summary>Handler thread: POST /cluster/ghost-character-feed, a batch of samples from a source. Held back by
    /// <c>ghost.testDelayMs</c> when a test sets it.</summary>
    internal static int OnFeed(byte[] body)
    {
        if (!Enabled)
            return 0;
        long due = Environment.TickCount64 + ClusterConfig.GetInt("ghost.testDelayMs");
        using BinaryReader reader = new BinaryReader(new MemoryStream(body), Encoding.UTF8);
        int count = 0;
        while (reader.BaseStream.Position < reader.BaseStream.Length)
        {
            Incoming.Enqueue((due, Sample.Read(reader)));
            count++;
        }
        Interlocked.Add(ref m_samplesIn, count);
        return count;
    }

    /// <summary>Game thread: one sample. The first one of a watched character starts the build of its ghost.</summary>
    private static void Take(Sample sample, long nowMs)
    {
        if (!Watched.TryGetValue(sample.Character, out string node))
            return;
        if (!Ghosts.TryGetValue(sample.Character, out Ghost ghost))
        {
            if ((sample.Flags & Gone) == 0 && Installing.TryAdd(sample.Character, true))
                Task.Run(() => Fetch(node, sample.Character));
            return;
        }
        if ((sample.Flags & Gone) != 0)
        {
            Drop(ghost);
            return;
        }
        if (sample.WallTicks < ghost.Last.WallTicks)
            return;
        bool dead = (sample.Flags & Dead) != 0;
        // The clients keep the last living state: one that reads "Died" as plain state before the kill event skips
        // the death animation and leaves the body standing (DieInternal returns at once in that state).
        if (dead)
            sample = sample with { State = ghost.Last.State };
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
            // The clients' part of a death only: the body dies where it is simulated.
            MyMultiplayer.RaiseEvent(
                entity,
                x => x.OnKillCharacter,
                new MyDamageInformation(false, 0, MyDamageType.Unknown, 0),
                sample.Velocity
            );
        }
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

    /// <summary>Game thread: the ghost where its character is now, by its last sample and the time since.</summary>
    private static void Place(Ghost ghost, long wall, double maxAge)
    {
        Sample last = ghost.Last;
        double age = Math.Clamp(
            (wall - last.WallTicks) / (double)TimeSpan.TicksPerSecond,
            0,
            maxAge
        );
        MatrixD matrix = MatrixD.CreateFromQuaternion(last.Rotation);
        matrix.Translation = last.Position + (Vector3D)last.Velocity * age;
        ghost.Entity.PositionComp.SetWorldMatrix(ref matrix);
        if (ghost.Entity.Physics != null)
            ghost.Entity.Physics.LinearVelocity = last.Velocity;
        // The character's own update keeps this; its contact damage skips a body whose velocity jumped by 10 m/s.
        ghost.Entity.m_previousLinearVelocity = last.Velocity;
    }

    private static void Fetch(string node, long character)
    {
        try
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
            ClusterControlServer.Invoke(() => Install(node, character, body));
        }
        catch (Exception exception)
        {
            Log("no ghost of character " + character + " of " + node + ": " + exception.Message);
        }
        finally
        {
            Installing.TryRemove(character, out _);
        }
    }

    /// <summary>Game thread: builds the ghost from the character's builder. It gets an entity id of its own, so no
    /// code can take it for the body (SE-2955); it carries nothing and is never saved.</summary>
    private static bool Install(string node, long character, byte[] snapshot)
    {
        if (!Enabled || !Watched.ContainsKey(character) || Ghosts.ContainsKey(character))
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
            MyEntities.CreateFromObjectBuilder(builder, fadeIn: false) as MyCharacter
            ?? throw new InvalidOperationException("the ghost character was not created");
        entity.Save = false;
        Ghost ghost = new Ghost
        {
            Source = character,
            Node = node,
            Entity = entity,
            SeenMs = Environment.TickCount64,
            Last = new Sample(
                character,
                0,
                0,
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
        Ghosts[character] = ghost;
        Interlocked.Increment(ref m_built);
        Log("ghost " + entity.EntityId + " of character " + character + " of " + node);
        return true;
    }

    private static void Drop(Ghost ghost)
    {
        Ghosts.Remove(ghost.Source);
        if (ByEntity.TryRemove(ghost.Entity.EntityId, out _))
            Interlocked.Decrement(ref m_count);
        if (!ghost.Entity.MarkedForClose)
            ClusterCloseScope.Run(() => ghost.Entity.Close());
        Interlocked.Increment(ref m_closed);
    }

    // ================================================================== source

    /// <summary>Handler thread: GET /cluster/ghost-character-snapshot?character= -> the character's builder as XML.</summary>
    internal static byte[] Snapshot(long character) =>
        ClusterControlServer.Invoke(() =>
        {
            if (Shown(character) is not { } body)
                throw new InvalidOperationException("No character " + character + " to show here");
            using MemoryStream stream = new MemoryStream();
            if (!MyObjectBuilderSerializerKeen.SerializeXML(stream, body.GetObjectBuilder(true)))
                throw new InvalidDataException("the character did not serialize");
            return stream.ToArray();
        });

    /// <summary>The character a node may show as a ghost: simulated here and outside a seat.</summary>
    private static MyCharacter Shown(long character) =>
        MyEntities.GetEntityById(character)
            is MyCharacter { MarkedForClose: false, Parent: null } body
        && !IsGhost(body)
            ? body
            : null;

    /// <summary>Handler thread: POST /cluster/ghost-character-subscribe?node= with the character ids, comma separated:
    /// what this node feeds that node for <c>ghost.leaseSeconds</c>. An empty set ends the subscription.</summary>
    internal static object OnSubscribe(string node, string body)
    {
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
                subscriber.Out.Enqueue(Measure(character, wall));
            if (Interlocked.Exchange(ref subscriber.Sending, 1) == 0)
                Task.Run(() => Send(subscriber));
        }
    }

    private static Sample Measure(long character, long wall)
    {
        if (Shown(character) is not { } body)
            return new Sample(character, wall, Gone, default, default, default, default, "");
        body.GetNetState(out MyCharacterClientState state);
        MatrixD world = body.WorldMatrix;
        return new Sample(
            character,
            wall,
            body.IsDead ? Dead : (byte)0,
            world.Translation,
            Quaternion.CreateFromRotationMatrix(world),
            body.Physics?.LinearVelocity ?? Vector3.Zero,
            state,
            body.CurrentWeapon?.DefinitionId.ToString() ?? ""
        );
    }

    private static void Send(Subscriber subscriber)
    {
        try
        {
            using MemoryStream stream = new MemoryStream();
            int count = 0;
            using (BinaryWriter writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
                for (; subscriber.Out.TryDequeue(out Sample sample); count++)
                    sample.Write(writer);
            string control = SpawnDirectorService.ResolveNodeControl(subscriber.Node).Control;
            using HttpResponseMessage response = Http.PostAsync(
                    control.TrimEnd('/')
                        + "/cluster/ghost-character-feed?source="
                        + Uri.EscapeDataString(NodeId),
                    new ByteArrayContent(stream.ToArray())
                )
                .GetAwaiter()
                .GetResult();
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException("answered " + (int)response.StatusCode);
            Interlocked.Add(ref m_samplesOut, count);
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
                    Encoding.UTF8.GetString(ClusterProtocol.HttpListenerBodyRead.ReadAll(context))
                );
                break;
            case ("ghost-character-feed", "POST"):
                answer = new
                {
                    samples = OnFeed(ClusterProtocol.HttpListenerBodyRead.ReadAll(context)),
                };
                break;
            case ("ghost-character-snapshot", "GET"):
                Write(
                    context,
                    "application/xml",
                    Snapshot(character ?? throw new ArgumentException("character"))
                );
                return true;
            default:
                return false;
        }
        Write(context, "application/json", JsonSerializer.SerializeToUtf8Bytes(answer));
        return true;
    }

    private static void Write(HttpListenerContext context, string type, byte[] body)
    {
        context.Response.StatusCode = 200;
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
                            identity = ghost.Entity.GetPlayerIdentityId(),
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
            watched = Watched.ToDictionary(pair => pair.Key.ToString(), pair => pair.Value),
            subscribers = Subscribers.Values.ToDictionary(s => s.Node, s => s.Characters),
            samplesIn = Interlocked.Read(ref m_samplesIn),
            samplesOut = Interlocked.Read(ref m_samplesOut),
            feedErrors = Interlocked.Read(ref m_feedErrors),
            built = Interlocked.Read(ref m_built),
            closed = Interlocked.Read(ref m_closed),
            damage = Interlocked.Read(ref m_damage),
            recentDamage = damage,
        };
        if (reset)
        {
            Interlocked.Exchange(ref m_samplesIn, 0);
            Interlocked.Exchange(ref m_samplesOut, 0);
            Interlocked.Exchange(ref m_damage, 0);
        }
        return status;
    }

    private static double[] Raw(Vector3D v) => new[] { v.X, v.Y, v.Z };

    private static void Log(string message) => GhostGrids.Log("characters: " + message);
}
