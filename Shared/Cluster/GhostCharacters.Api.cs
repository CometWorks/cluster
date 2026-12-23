using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Havok;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Replication.ClientStates;
using VRage.Game;
using VRage.Game.Entity;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-3032: what the other parts of the cluster plugin may use of the ghost characters (the hit relay, the
/// explosions, the pilot in a ghost's seat, turrets). Everything else in <see cref="GhostCharacters"/> is private to
/// it. Two roles, per character: the simulating node (the body is real there) and the showing nodes (each has a
/// ghost of it, an entity with an id of its own).
/// </summary>
internal static partial class GhostCharacters
{
    // ================================================================== (a) on a showing node

    /// <summary>A ghost: its entity here, the node that simulates the character, the character's entity id there
    /// (the id every node knows the body by) and its player's identity (0: none).</summary>
    internal readonly record struct GhostInfo(
        long Entity,
        string Node,
        long Character,
        long Identity
    );

    /// <summary>Any thread. True for a ghost character's entity. Costs one volatile read while no ghost exists.</summary>
    internal static bool IsGhost(MyEntity entity) =>
        Any && entity != null && ByEntity.ContainsKey(entity.EntityId);

    /// <summary>Any thread. The ghost an entity is, false for anything else.</summary>
    internal static bool TryGhost(MyEntity entity, out GhostInfo info)
    {
        info = default;
        if (!Any || entity == null || !ByEntity.TryGetValue(entity.EntityId, out Ghost ghost))
            return false;
        info = ghost.Info;
        return true;
    }

    /// <summary>Any thread. The ghost this node shows of a character of another node, by the character's id.</summary>
    internal static bool TryGhostOf(long character, out GhostInfo info)
    {
        info = Any
            ? ByEntity.Values.FirstOrDefault(g => g.Source == character)?.Info ?? default
            : default;
        return info.Entity != 0;
    }

    /// <summary>Any thread. Every ghost this node shows now.</summary>
    internal static GhostInfo[] All() =>
        Any ? ByEntity.Values.Select(ghost => ghost.Info).ToArray() : Array.Empty<GhostInfo>();

    /// <summary>Any thread. The record a ghost was last fed (times in this node's wall time).</summary>
    internal static bool TryLast(long ghostEntity, out Sample sample)
    {
        sample = default;
        if (!Any || !ByEntity.TryGetValue(ghostEntity, out Ghost ghost))
            return false;
        sample = ghost.Last;
        return true;
    }

    /// <summary>Game thread. The seat a watched character of another node sits in now, as its node last said.</summary>
    internal static bool TrySeat(long character, out Seat seat) =>
        Seats.TryGetValue(character, out seat);

    /// <summary>
    /// Worker thread (blocks on a peer call). The character's builder as XML (<c>MyObjectBuilder_Character</c>), as
    /// its node has it now, on foot or in a seat. Throws when the node has no such character. The ids in it are the
    /// source's: whoever builds an entity from it gives it an id of its own.
    /// </summary>
    internal static byte[] FetchBuilder(string node, long character) => Download(node, character);

    // ================================================================== (b) on the simulating node

    /// <summary>Any thread. The nodes that show a ghost of this character of ours now (they hold a lease on its
    /// feed). Empty for a character nobody shows.</summary>
    internal static string[] ShownOn(long character)
    {
        long now = Environment.TickCount64;
        return Subscribers
            .Values.Where(s => now <= s.ExpiresMs && Array.IndexOf(s.Characters, character) >= 0)
            .Select(s => s.Node)
            .ToArray();
    }

    /// <summary>Any thread. Every character of this node that another node shows, with those nodes.</summary>
    internal static Dictionary<long, string[]> ShownElsewhere()
    {
        long now = Environment.TickCount64;
        return Subscribers
            .Values.Where(s => now <= s.ExpiresMs)
            .SelectMany(s => s.Characters.Select(character => (character, s.Node)))
            .GroupBy(x => x.character)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Node).ToArray());
    }

    /// <summary>Where a character was at a wall time.</summary>
    internal readonly record struct Pose(
        long WallTicks,
        Vector3D Position,
        Quaternion Rotation,
        Vector3 Velocity
    );

    /// <summary>
    /// Game thread. Where a character of this node was at a wall time of this node, for a rewind (a time another
    /// node sent goes through <see cref="ToLocalTicks"/> first). The history holds the records fed to the showing
    /// nodes for the last <see cref="PoseSeconds"/> s, so it has what those nodes showed; between two records the
    /// pose is interpolated. False when nobody is fed the character, when it was dead or seated then, or when the
    /// time is outside the history: the caller then takes the pose of now or refuses.
    /// </summary>
    internal static bool TryPoseAt(long character, long wallTicks, out Pose pose)
    {
        pose = default;
        if (!Poses.TryGetValue(character, out List<Sample> poses) || poses.Count == 0)
            return false;
        if (wallTicks < poses[0].WallTicks || wallTicks > poses[^1].WallTicks)
            return false;
        int next = poses.FindIndex(sample => sample.WallTicks >= wallTicks);
        Sample b = poses[next],
            a = poses[Math.Max(0, next - 1)];
        float t =
            b.WallTicks == a.WallTicks
                ? 1
                : (float)(wallTicks - a.WallTicks) / (b.WallTicks - a.WallTicks);
        pose = new Pose(
            wallTicks,
            Vector3D.Lerp(a.Position, b.Position, t),
            Quaternion.Slerp(a.Rotation, b.Rotation, t),
            Vector3.Lerp(a.Velocity, b.Velocity, t)
        );
        return true;
    }

    internal const double PoseSeconds = 2;

    // ================================================================== clocks

    /// <summary>
    /// A wall time of <paramref name="node"/> (<c>DateTime.UtcNow.Ticks</c> there) as this node's wall time. Every
    /// time that comes from another node passes through here once, at receipt: the feed's records do, and a hit's
    /// time must before it is given to <see cref="TryPoseAt"/>. The hosts' clocks are taken as equal today; a
    /// per-link offset estimate (SE-3033's proposal for the ghost grids' feed) is added here and nowhere else.
    /// </summary>
    internal static long ToLocalTicks(string node, long ticks) => ticks;

    // ================================================================== (c) lifecycle, on a showing node

    /// <summary>Why a ghost was closed.</summary>
    internal enum CloseReason : byte
    {
        /// <summary>The Registry no longer lists the character for this node (out of
        /// <c>ghostCharacter.rangeMeters</c> for <c>ghost.leaseSeconds</c>, or its player is offline), or the
        /// operator's watch was taken back.</summary>
        LeftRange,

        /// <summary>It was shown dead and its body is gone, or is no longer listed.</summary>
        Dead,

        /// <summary>The character sat down: <see cref="Seated"/> follows in the same frame.</summary>
        Seated,

        /// <summary>The body moved to another node. Here: the real body is in the scene when this is raised, or is
        /// built right after. Elsewhere: by the source's word, best effort.</summary>
        Hopped,

        /// <summary>The source has no such body any more and it was neither dead nor leaving (a logout, a
        /// removal).</summary>
        Logout,

        /// <summary>No record for <c>ghostCharacter.lostMs</c>.</summary>
        FeedStale,

        /// <summary><c>ghostCharacter.enabled</c> went false.</summary>
        Disabled,

        /// <summary>Something else closed the ghost's entity.</summary>
        Removed,
    }

    /// <summary>A character of another node in a seat: the seat's block and grid by the entity ids of the
    /// simulating node, which a ghost grid of that grid keeps.</summary>
    internal readonly record struct Seat(
        string Node,
        long Character,
        long Identity,
        long Grid,
        long Block
    );

    // All five are raised on the game thread. A handler that throws is logged and does not stop the others.

    /// <summary>A ghost is in the scene (its first record is applied in the same frame, after this).</summary>
    internal static event Action<GhostInfo> Built;

    /// <summary>A ghost is about to close; its entity is still valid in the handler.</summary>
    internal static event Action<GhostInfo, CloseReason> Closed;

    /// <summary>The simulating node says the character died, once per ghost, before the clients are told. The ghost
    /// stays, lying, until its body goes (<see cref="Closed"/> with <see cref="CloseReason.Dead"/>).</summary>
    internal static event Action<GhostInfo> Died;

    /// <summary>
    /// A watched character sits in a seat, or was found sitting when first heard of, or changed seats. Its on-foot
    /// ghost, if there was one, was closed just before (<see cref="CloseReason.Seated"/>). This part shows nothing
    /// of a seated character: whoever shows the pilot takes it from here (<see cref="FetchBuilder"/> has its
    /// builder).
    /// </summary>
    internal static event Action<Seat> Seated;

    /// <summary>The seat of <see cref="Seated"/> ended: the character left it (an on-foot ghost follows with the
    /// next record), died, hopped, logged off, or is no longer watched here. Always raised once per
    /// <see cref="Seated"/>.</summary>
    internal static event Action<Seat> LeftSeat;

    // ================================================================== (d) the feed's record

    /// <summary>The flags of a record.</summary>
    [Flags]
    internal enum SampleFlags : byte
    {
        None = 0,

        /// <summary>No body on foot to show: closed, seated (<see cref="InSeat"/> too) or not there.</summary>
        Gone = 1,
        Dead = 2,

        /// <summary>In a seat: <see cref="Sample.SeatGrid"/> and <see cref="Sample.SeatBlock"/> are set.</summary>
        InSeat = 4,

        /// <summary>The body is being moved to another node (a hop, a send, a flip of its carrier).</summary>
        Leaving = 8,
    }

    /// <summary>
    /// One record of the feed: a character at a wall time, as its node sends it every
    /// <c>ghostCharacter.feedFrames</c> frames to each showing node (<c>POST /cluster/ghost-character-feed</c>).
    /// Each record carries the whole state, so a lost batch costs nothing but time.
    ///
    /// Wire (<see cref="GhostFeedFrames"/>): a batch is the sender's <see cref="FeedVersion"/>, then records of a kind,
    /// a length and that many bytes. This record is kind <see cref="CharacterRecord"/>, its fields in the order of
    /// <see cref="Write"/>. A later version may add to the feed without stopping the cluster, in two ways:
    /// <list type="bullet">
    /// <item>A field: append it to the record, to the end of <see cref="Write"/> and to the end of <see cref="Read"/>
    /// behind a <c>More(reader)</c> test with its default. An older reader stops before it, a newer reader takes the
    /// default from an older sender.</item>
    /// <item>A record of another kind (a shot, a tool in use): a new number beside <see cref="CharacterRecord"/>. An
    /// older reader skips it.</item>
    /// </list>
    /// Either raises <see cref="FeedVersion"/>. Never reorder, remove or change the meaning of a field or a kind. A
    /// sender that must know what the other node understands asks <see cref="FeedVersionOf"/>: each node says its
    /// version when it subscribes and at the head of every batch.
    /// </summary>
    /// <param name="Character">The character's entity id on its node.</param>
    /// <param name="WallTicks">When it was measured: the sender's UtcNow.Ticks on the wire, this node's wall time
    /// once received (<see cref="ToLocalTicks"/>).</param>
    /// <param name="Position">World position of the character's entity (its feet).</param>
    /// <param name="Rotation">World orientation of the entity.</param>
    /// <param name="Velocity">Linear velocity, m/s.</param>
    /// <param name="State">What a client animates a character from: head angles, movement state and flags,
    /// jetpack, dampeners, ladder, move indicator.</param>
    /// <param name="Held">Definition id of the weapon or tool in hand, or empty.</param>
    /// <param name="Identity">The identity of the player whose body it is, 0 for none (since version 2).</param>
    /// <param name="SeatGrid">Entity id of the grid of its seat, 0 on foot (since version 2).</param>
    /// <param name="SeatBlock">Entity id of the seat's block, 0 on foot (since version 2).</param>
    internal readonly record struct Sample(
        long Character,
        long WallTicks,
        SampleFlags Flags,
        Vector3D Position,
        Quaternion Rotation,
        Vector3 Velocity,
        MyCharacterClientState State,
        string Held,
        long Identity = 0,
        long SeatGrid = 0,
        long SeatBlock = 0
    )
    {
        internal bool Is(SampleFlags flag) => (Flags & flag) != 0;

        internal void Write(BinaryWriter writer)
        {
            writer.Write(Character);
            writer.Write(WallTicks);
            writer.Write((byte)Flags);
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
            writer.Write(Held ?? "");
            // version 2
            writer.Write(Identity);
            writer.Write(SeatGrid);
            writer.Write(SeatBlock);
        }

        internal static Sample Read(BinaryReader reader)
        {
            Sample sample = new(
                reader.ReadInt64(),
                reader.ReadInt64(),
                (SampleFlags)reader.ReadByte(),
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
            if (More(reader))
                sample = sample with
                {
                    Identity = reader.ReadInt64(),
                    SeatGrid = reader.ReadInt64(),
                    SeatBlock = reader.ReadInt64(),
                };
            return sample;
        }

        /// <summary>Whether the record on the wire has another field (an older sender's record ends earlier).</summary>
        private static bool More(BinaryReader reader) =>
            reader.BaseStream.Position < reader.BaseStream.Length;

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

    /// <summary>What this node writes and reads. 3: the first released one: records with a kind.</summary>
    internal const byte FeedVersion = 3;

    /// <summary>The kind of a <see cref="Sample"/> on the wire.</summary>
    internal const byte CharacterRecord = 1;

    /// <summary>Any thread. The <see cref="FeedVersion"/> of another node as it last said it, 0 while it has neither
    /// subscribed here nor fed this node.</summary>
    internal static byte FeedVersionOf(string node) =>
        node != null && FeedVersions.TryGetValue(node, out byte version) ? version : (byte)0;

    private static readonly ConcurrentDictionary<string, byte> FeedVersions = new();

    private static byte[] Encode(IEnumerable<Sample> samples) =>
        GhostFeedFrames.Write(FeedVersion, samples.Select(x => (CharacterRecord, Body(x))));

    private static byte[] Body(Sample sample)
    {
        using MemoryStream stream = new MemoryStream();
        using BinaryWriter writer = new BinaryWriter(stream, Encoding.UTF8);
        sample.Write(writer);
        writer.Flush();
        return stream.ToArray();
    }

    /// <summary>The characters' records of a batch. A record too short to read is left out, like an unknown kind.</summary>
    private static List<Sample> Decode(byte[] batch, out byte version)
    {
        List<Sample> samples = new List<Sample>();
        (version, List<(byte Kind, byte[] Body)> records) = GhostFeedFrames.Read(batch);
        foreach ((byte kind, byte[] body) in records)
        {
            if (kind != CharacterRecord)
                continue;
            using BinaryReader reader = new BinaryReader(new MemoryStream(body), Encoding.UTF8);
            try
            {
                samples.Add(Sample.Read(reader));
            }
            catch (EndOfStreamException) { }
        }
        return samples;
    }

    /// <summary>
    /// Node self-test "ghost-character-feed": nodes of two versions feed each other during a rolling update. This
    /// reader takes the characters out of a newer batch (a higher version, fields it does not know, a record of an
    /// unknown kind) and an older record gives the defaults for the fields it lacks.
    /// </summary>
    internal static void FeedVersionRules()
    {
        Sample sample = new Sample(
            7,
            638_000_000_000_000_000,
            SampleFlags.InSeat | SampleFlags.Gone,
            new Vector3D(1, 2, 3),
            Quaternion.CreateFromYawPitchRoll(1, 0, 0),
            new Vector3(4, 5, 6),
            new MyCharacterClientState
            {
                HeadX = 8,
                MovementSpeed = 9,
                Valid = true,
            },
            "MyObjectBuilder_AutomaticRifle/RifleGun",
            10,
            11,
            12
        );
        Sample second = sample with { Character = 13 };
        byte[] body = Body(sample);
        byte[] newer = GhostFeedFrames.Write(
            FeedVersion + 40,
            new[]
            {
                (CharacterRecord, body.Concat(new byte[] { 1, 2, 3, 4, 5 }).ToArray()),
                ((byte)200, new byte[] { 9, 9, 9 }),
                (CharacterRecord, new byte[] { 1, 2 }),
                (CharacterRecord, Body(second)),
            }
        );
        List<Sample> read = Decode(newer, out byte version);
        if (version != FeedVersion + 40 || !read.SequenceEqual(new[] { sample, second }))
            throw new InvalidOperationException(
                "ghost-character-feed: a newer batch read as version "
                    + version
                    + ": "
                    + string.Join("; ", read)
            );
        const int appended = 3 * sizeof(long); // identity, seat grid, seat block
        byte[] older = GhostFeedFrames.Write(
            1,
            new[] { (CharacterRecord, body.Take(body.Length - appended).ToArray()) }
        );
        Sample bare = sample with { Identity = 0, SeatGrid = 0, SeatBlock = 0 };
        read = Decode(older, out _);
        if (!read.SequenceEqual(new[] { bare }))
            throw new InvalidOperationException(
                "ghost-character-feed: an older record read as " + string.Join("; ", read)
            );
    }

    private static void Raise<T>(string what, T handlers, Action<T> call)
        where T : Delegate
    {
        if (handlers == null)
            return;
        foreach (T handler in handlers.GetInvocationList().Cast<T>())
            try
            {
                call(handler);
            }
            catch (Exception exception)
            {
                Log("a handler of " + what + " failed: " + exception);
            }
    }
}
