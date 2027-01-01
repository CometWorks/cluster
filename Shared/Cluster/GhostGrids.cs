using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.GameSystems;
using Sandbox.Game.Replication;
using Sandbox.Game.Replication.StateGroups;
using Sandbox.Game.World;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.ObjectBuilders.ComponentSystem;
using VRage.Network;
using VRage.ObjectBuilders;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-2849 (prototype of SE-2837): ghost grids. A ghost is a copy of a grid that another node simulates. The node that
/// shows it builds the grid from the source's builder but never simulates it: its physics stays out of the Havok world,
/// neither the grid nor its blocks get updates (<see cref="GhostGridPatches"/>), it is not saved and it is no partition
/// member. Each frame it is put where the source's last movement record predicts it (<see cref="GhostPose"/>), and the
/// game's replication shows it to this node's clients like any grid.
///
/// Source side: a node that is asked to feed a grid sends movement records to the subscribed node over its control
/// endpoint, the same peer HTTP path cross-node IGC uses. A record goes out when the receiver's prediction would be
/// <c>ghost.feedErrorCm</c> off, when the thrust or gyro input changed, or after <c>ghost.feedMaxMs</c>.
///
/// Detail: the shell of the grid (<see cref="GhostShell"/>) beyond the full range (<see cref="FullRange"/>) of every
/// player on this node, the full block list inside it. Placement supplies nearby grids in the heartbeat.
/// An operator can also request one with <c>POST /cluster/ghost-watch</c>.
/// </summary>
internal static partial class GhostGrids
{
    internal enum Detail
    {
        Shell,
        Full,
    }

    // ------------------------------------------------------------------ receiver state (game thread unless noted)

    private sealed class Ghost
    {
        public string Source;
        public long SourceGrid;
        public bool Auto;
        public bool Discovered;
        public long LastNear;

        /// <summary>SE-2849: this node's clock (ms) at the last feed record, or when the ghost was made.</summary>
        public long FedMs = Environment.TickCount64;
        public long AskedMs;

        /// <summary>SE-3252: when (ms) its source last said that it simulates the grid, or when the ghost was made.</summary>
        public long OwnedMs = Environment.TickCount64;
        public Detail Built;

        /// <summary>SE-3161: when (ms) a player of this node was last in the full range, or when the ghost was made.</summary>
        public long PlayerMs = Environment.TickCount64;

        /// <summary>SE-3161: a shell of it has nearly as many blocks.</summary>
        public bool ShellSavesLittle;
        public MyCubeGrid Entity;
        public int Blocks;
        public int SnapshotBytes;
        public GhostPose Pose;
        public bool HasPose;
        public float MaxSpeed;
        public bool Placed;
        public bool Rebuilding;

        /// <summary>SE-3336: how often in a row its source didn't give a snapshot, and when (ms) it last didn't.</summary>
        public int Refusals;
        public long RefusedMs;

        /// <summary>SE-3116: its block count is still to be compared with the owner's, until this time with a
        /// subscription every half second; 0 when that is done.</summary>
        public long CompareMs;

        /// <summary>How often it was built again as it had too many blocks, when that may happen next, and what differed:
        /// the counts of the ghost and the grid, and the ghost's revision.</summary>
        public int Refreshes;
        public long RefreshAfterMs;
        public (int Here, int There, int Revision) Differed;

        /// <summary>SE-2848: the entity was simulated here before it became a ghost.</summary>
        public bool Ran;

        /// <summary>SE-2848: the grant whose shadow it was built for. Once each: a block that changes all the time must not
        /// hold the flip.</summary>
        public long BuiltFor;

        /// <summary>It has more blocks than its grid.</summary>
        public bool TooMany;

        /// <summary>It was built without some blocks of its snapshot, whose ids something else here had.</summary>
        public bool Lacking;

        /// <summary>The unit whose stop at T left this entity here, and when (ms): its players may still be in it
        /// (<see cref="Occupied"/>). 0 for a ghost that was built as one.</summary>
        public long Left;
        public long LeftMs;
        public int Phase;
        public int Moves;

        /// <summary>The wall time of the pose the entity was last moved to: a shot at it hit the grid as it was then
        /// (SE-2853).</summary>
        public long PlacedTicks;

        /// <summary>SE-2851: the unit whose full-state shadow this ghost is, 0 for a plain ghost. A shadow keeps the
        /// source's entity ids and is never rebuilt as a shell.</summary>
        public long Unit;

        /// <summary>SE-2916: a ghost of a unit's grid. It has the source's entity ids and names, also when it is
        /// rebuilt, so a shadow and the simulated grid can take over its entity.</summary>
        public bool KeepIds;

        /// <summary>SE-2916: the builder the full ghost of a unit shows (header and blocks, as the source wrote it), or
        /// null when unknown. The first state of a shadow is applied to the ghost as a delta on it.</summary>
        public GridState State;

        /// <summary>SE-3228: the settings that the feed changed since <see cref="State"/>, by cell and number, and the node
        /// that sent them.</summary>
        public readonly Dictionary<(Vector3I Cell, byte Id), FedSetting> Settings = new();
        public string SettingsFrom;

        /// <summary>SE-3168: why this shadow shows less than the unit's state, null when it shows all of it. It shows
        /// <see cref="State"/> then, or something nobody knows.</summary>
        public string Stale;

        /// <summary>SE-3007: the cells the source's damage changed here lately, and when (ms).</summary>
        public readonly List<(long At, Vector3I Cell)> Damaged = new();

        /// <summary>SE-2916: bumped by every change to the ghost's blocks; a state encoded for an older revision is
        /// dropped.</summary>
        public int Revision;

        /// <summary>SE-2916: the bodies taken out of the Havok world for the ghost, enabled again when its entity
        /// is simulated here.</summary>
        public List<MyEntity> Disabled;

        /// <summary>Read by the replication patches on any thread: swapped whole, never changed in place.</summary>
        public volatile Motion Motion = Motion.Rest;
    }

    /// <summary>The last movement record of a ghost, for the replication patches.</summary>
    internal sealed record Motion(
        GhostPose Pose,
        float MaxSpeed,
        double MaxAge,
        bool Moving,
        bool SpeedsUp = false
    )
    {
        internal static readonly Motion Rest = new(default, 0, 0, false);

        /// <summary>The ghost's world matrix and velocities predicted for now.</summary>
        internal MatrixD Predict(out Vector3 linear, out Vector3 angular)
        {
            double seconds =
                (DateTime.UtcNow.Ticks - Pose.WallTicks) / (double)TimeSpan.TicksPerSecond;
            return Pose.Predict(Math.Min(seconds, MaxAge), MaxSpeed, out linear, out angular);
        }
    }

    private static readonly Dictionary<long, Ghost> Ghosts = new();
    private static readonly List<Vector3D> m_players = new();
    private static readonly Dictionary<long, GhostPose?> Measured = new();
    private static double m_errorMeters;
    private static double m_errorRadians;
    private static float m_accelDelta;
    private static long m_minTicks;
    private static long m_maxTicks;
    private static long m_sourceSampled;
    private static int m_shellEvery;
    private static int m_poseFrames;
    private static int m_childrenEvery;
    private static double m_maxAge;
    private static long m_sampled;
    private static double m_fullRange;

    /// <summary>Ghost entity id -> ghost; any thread (the patches read it).</summary>
    private static readonly ConcurrentDictionary<long, Ghost> ByEntity = new();

    /// <summary>ByEntity's size. ConcurrentDictionary.IsEmpty takes every lock when the dictionary is empty, and
    /// the patches ask on each entity flag change of every grid: with no ghosts that cost real grids 0.7 ms/s.</summary>
    private static int m_count;

    /// <summary>Source grid id -> source node of every watched grid; any thread (the subscription loop reads it).</summary>
    private static readonly ConcurrentDictionary<long, string> Watched = new();

    private static readonly ConcurrentQueue<(long Due, GhostPose Pose)> Incoming = new();
    private static long m_lastDue;
    private static long m_frame;
    private static readonly Random Jitter = new();

    // ------------------------------------------------------------------ source state

    private sealed class Subscriber
    {
        public string Node;
        public long[] Grids = Array.Empty<long>();
        public long ExpiresMs;
        public string Control;
        public readonly ConcurrentQueue<GhostPose> Out = new();
        public int Sending;

        /// <summary>Game thread: the last record sent per grid and when.</summary>
        public readonly Dictionary<long, (GhostPose Pose, long Ts)> Sent = new();
    }

    private static readonly ConcurrentDictionary<string, Subscriber> Subscribers = new();

    /// <summary>Game thread: the angular velocity of each fed grid a frame ago, and the smoothed angular acceleration.</summary>
    private static readonly Dictionary<
        long,
        (Vector3 Angular, Vector3 Linear, long Ts, Vector3 Alpha, Vector3 Accel)
    > Rates = new();

    /// <summary>The peer and gateway client. SE-2891: it presents the join token, which the node-to-node ghost routes
    /// require once a cluster has control credentials (every Quasar-managed one).</summary>
    private static readonly HttpClient Http = PeerClient();

    private static HttpClient PeerClient()
    {
        HttpClient client = ClusterHttp.Client(TimeSpan.FromMilliseconds(PeerTimeoutMs));
        ClusterRuntime.AuthorizeRegistryClient(client);
        return client;
    }

    private static long m_nextSubscribeMs;

    // ------------------------------------------------------------------ counters (any thread)

    private static long m_receiverTicks;
    private static long m_sourceTicks;
    private static long m_feedBytesIn;
    private static long m_feedPostsIn;
    private static long m_feedRecordsIn;
    private static long m_feedBytesOut;
    private static long m_feedPostsOut;
    private static long m_feedRecordsOut;
    private static long m_feedErrors;
    private static long m_snapshotBytesIn;
    private static long m_snapshotBytesOut;
    private static long m_placements;
    private static long m_rebuilds;
    private static long m_stale;
    private static long m_nextStaleLog;
    private static readonly Stopwatch Since = Stopwatch.StartNew();

    // ------------------------------------------------------------------ error samples (bench)

    private static readonly List<(long WallTicks, Vector3D Origin)> GhostSamples = new();
    private static readonly List<(long WallTicks, Vector3D Origin)> TruthSamples = new();
    private const int MaxSamples = 40_000;

    private static string NodeId => Environment.GetEnvironmentVariable("CLUSTER_NODE_ID") ?? "node";

    // ================================================================== patches' queries

    internal static bool Any => Volatile.Read(ref m_count) != 0;

    internal static bool IsGhostGrid(long gridId) => ByEntity.ContainsKey(gridId);

    /// <summary>Game thread: the grid stands here as the shadow of a unit that comes to this node. The unit can be built
    /// again when it starts here, and what a client pinned goes with the shadow.</summary>
    internal static bool IsShadowGrid(long gridId) =>
        Ghosts.TryGetValue(gridId, out Ghost ghost) && ghost.Unit != 0;

    /// <summary>True for a ghost grid and anything in its hierarchy (blocks, subparts).</summary>
    internal static bool IsGhost(MyEntity entity)
    {
        if (!Any || entity == null)
            return false;
        MyEntity root = entity.GetTopMostParent() ?? entity;
        return ByEntity.ContainsKey(root.EntityId);
    }

    /// <summary>The velocities a ghost grid moves with now, for the replication snapshot; null when not a ghost.</summary>
    internal static Motion MotionOf(long entityId) =>
        ByEntity.TryGetValue(entityId, out Ghost ghost) ? ghost.Motion : null;

    // ================================================================== frame

    /// <summary>Every game frame on a regular node (ClusterRuntime.Tick).</summary>
    internal static void Tick()
    {
        PowerOnce.Tick();
        TickSeats();
        // SE-2939: hooked before the early out, which holds while the node has no unit and no new grid: the first new
        // grid is what ends it.
        HookLifecycle();
        if (
            Ghosts.Count == 0
            && Nearby.Count == 0
            && Subscribers.IsEmpty
            && Incoming.IsEmpty
            && Streams.IsEmpty
            && Pending.IsEmpty
            && SlicedBuilds.Count == 0
            && !UnitService.HasUnits
            && !GhostCharacters.HitsPending
            && Awaited.IsEmpty
        )
            return;
        long started = Stopwatch.GetTimestamp();
        long wall = DateTime.UtcNow.Ticks;
        m_frame++;
        if (Ghosts.Count > 0 || !Incoming.IsEmpty)
        {
            long now = started;
            Step("ghost poses", () => TickReceiver(now, wall));
            Step("subscriptions", Subscribe); // renews the leases every 3 s, off the game thread
            long split = Stopwatch.GetTimestamp();
            Interlocked.Add(ref m_receiverTicks, split - started);
            started = split;
        }
        if (!Subscribers.IsEmpty)
        {
            long now = started;
            Step("pose feed", () => TickSource(now, wall));
            Interlocked.Add(ref m_sourceTicks, Stopwatch.GetTimestamp() - started);
        }
        Step("units", TickShadows);
        Step("ghost builds", TickSlicedBuilds);
        long feed = Stopwatch.GetTimestamp();
        Step("damage", TickDamage);
        AddCost(ref m_feedTicks, ref m_feedMaxTicks, feed);
        Step("missiles", TickMissiles);
        Step("nearby grids", () => FetchNearby(Environment.TickCount64));
    }

    internal static bool NearZone(BoundingSphereD zone)
    {
        double range =
            zone.Radius
            + Math.Max(
                VRage.Network.MyLayers.GetSyncDistance(),
                ClusterConfig.GetInt("unit.wakeMeters")
            );
        foreach (MyPlayer player in MySession.Static.Players.GetOnlinePlayers())
            if (
                (player.Character != null || player.Controller?.ControlledEntity != null)
                && Vector3D.DistanceSquared(player.GetPosition(), zone.Center) <= range * range
            )
                return true;
        if (
            TestViewer() is Vector3D viewer
            && Vector3D.DistanceSquared(viewer, zone.Center) <= range * range
        )
            return true;
        foreach (UnitPlace place in Places.Values)
            if (
                Vector3D.DistanceSquared(new Vector3D(place.X, place.Y, place.Z), zone.Center)
                <= (range + place.Radius) * (range + place.Radius)
            )
                return true;
        return false;
    }

    private static Vector3D? TestViewer()
    {
        string[] viewer = ClusterConfig.Get("ghost.testViewerAt").Split(',');
        if (
            viewer.Length == 3
            && double.TryParse(
                viewer[0],
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out double vx
            )
            && double.TryParse(
                viewer[1],
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out double vy
            )
            && double.TryParse(
                viewer[2],
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out double vz
            )
        )
            return new Vector3D(vx, vy, vz);
        return null;
    }

    private static void TickReceiver(long now, long wall)
    {
        // The knobs and the players are read once a second: parsing them per frame costs more than the ghosts at rest.
        bool evaluate = m_frame % 60 == 0 || m_poseFrames == 0;
        if (evaluate)
        {
            m_poseFrames = Math.Max(1, ClusterConfig.GetInt("ghost.poseFrames"));
            m_childrenEvery = Math.Max(1, ClusterConfig.GetInt("ghost.childrenEvery"));
            m_shellEvery = Math.Max(1, ClusterConfig.GetInt("ghost.shellPoseFrames"));
            m_maxAge = ClusterConfig.GetInt("ghost.maxExtrapolationMs") / 1000.0;
            m_sampled = ClusterConfig.GetLong("ghost.sampleGrid");
            m_fullRange = FullRange();
            m_players.Clear();
            foreach (
                MyPlayer player in MySession.Static?.Players?.GetOnlinePlayers()
                    ?? Array.Empty<MyPlayer>()
            )
                if (player?.Character != null || player?.Controller?.ControlledEntity != null)
                    m_players.Add(player.GetPosition());
            // Tests (SE-2916): a viewer at this point counts as a player on this node.
            if (TestViewer() is Vector3D viewer)
                m_players.Add(viewer);
        }
        while (Incoming.TryPeek(out (long Due, GhostPose Pose) item) && item.Due <= now)
        {
            Incoming.TryDequeue(out item);
            if (
                Ghosts.TryGetValue(item.Pose.Grid, out Ghost target)
                && (!target.HasPose || item.Pose.WallTicks > target.Pose.WallTicks)
            )
            {
                // A heartbeat of a grid at rest where it was needs no move.
                target.Placed =
                    target.Placed
                    && target.Pose.AtRest
                    && item.Pose.AtRest
                    && Vector3D.DistanceSquared(target.Pose.Com, item.Pose.Com) < 1e-4;
                target.Pose = item.Pose;
                target.HasPose = true;
                target.FedMs = Environment.TickCount64;
                SetMotion(target, !item.Pose.AtRest);
            }
        }
        long sampled = m_sampled;
        foreach (Ghost ghost in Ghosts.Values)
        {
            try
            {
                if (ghost.Entity == null || ghost.Entity.MarkedForClose)
                    continue;
                // SE-3437: the grid's own update does this, which a ghost never gets. The turrets' target scan runs on a
                // worker thread, where BigOwners can't do it either: it took the ghost for an unowned, so neutral, grid.
                if (ghost.Entity.m_ownershipManager is { NeedRecalculateOwners: true } owners)
                    owners.RecalculateOwnersThreadSafe();
                if (evaluate && ghost.Unit != 0)
                    ghost.PlayerMs = Environment.TickCount64;
                else if (evaluate && ghost.Auto && !ghost.Rebuilding)
                    Reconsider(ghost);
                if (!ghost.HasPose || ghost.Placed)
                    continue;
                bool rest = ghost.Pose.AtRest;
                // The clients see the predicted pose of every snapshot (GhostSnapshotPatch); the entity on this node only
                // has to be near it for what happens here, so it moves every few frames.
                if (
                    !rest
                    && (m_frame + ghost.Phase)
                        % (ghost.Built == Detail.Full ? m_poseFrames : m_shellEvery)
                        != 0
                )
                    continue;
                double seconds = (wall - ghost.Pose.WallTicks) / (double)TimeSpan.TicksPerSecond;
                bool stale = seconds > m_maxAge;
                MatrixD matrix = ghost.Pose.Predict(
                    Math.Min(seconds, m_maxAge),
                    ghost.MaxSpeed,
                    out _,
                    out _
                );
                // The blocks that keep their own world matrix (thrusters, lights, ...) are most of a move's cost: they follow
                // every childrenEvery-th move.
                ghost.Moves++;
                ghost.PlacedTicks = wall;
                ghost.Entity.PositionComp.SetWorldMatrix(
                    ref matrix,
                    updateChildren: rest || stale || ghost.Moves % m_childrenEvery == 0
                );
                m_placements++;
                ghost.Placed = rest || stale;
                if (stale)
                {
                    if (ghost.Motion.Moving)
                        NoteStale(ghost, seconds);
                    SetMotion(ghost, false);
                }
                if (ghost.SourceGrid == sampled)
                    Sample(GhostSamples, wall, matrix.Translation);
            }
            catch (Exception exception)
            {
                Failed("ghost pose of grid", ghost.SourceGrid, exception);
            }
        }
    }

    /// <summary>The motion the replication patches read. A grid whose body is out of the world never marks its physics
    /// state group dirty: while the ghost moves, GhostGridPatches keeps it dirty, and the starts and stops are pushed here.</summary>
    private static void SetMotion(Ghost ghost, bool moving)
    {
        bool was = ghost.Motion.Moving;
        ghost.Motion = new Motion(
            ghost.Pose,
            ghost.MaxSpeed,
            m_maxAge,
            moving,
            ghost.Pose.SpeedsUp(ghost.MaxSpeed, ghost.Motion.Pose)
        );
        if (was == moving || ghost.Entity == null)
            return;
        // A start from rest is as urgent as a new copy: the client shows the grid at rest until the snapshots come.
        if (moving)
            Boost(ghost.Entity.EntityId);
        MarkDirty(ghost.Entity);
    }

    /// <summary>SE-3033: a moving ghost whose feed stopped is held where the last record ends, so its clients see it
    /// stand still. Counted, and logged at most every ten seconds.</summary>
    private static void NoteStale(Ghost ghost, double seconds)
    {
        Interlocked.Increment(ref m_stale);
        long now = Environment.TickCount64;
        if (now < m_nextStaleLog)
            return;
        m_nextStaleLog = now + 10_000;
        Log(
            "ghost of grid "
                + ghost.SourceGrid
                + " stands still: no movement record from "
                + ghost.Source
                + " for "
                + seconds.ToString("F1", CultureInfo.InvariantCulture)
                + " s ("
                + Interlocked.Read(ref m_stale)
                + " stale since the last reset)"
        );
    }

    /// <summary>Entity id -> <see cref="Environment.TickCount64"/> until which its movement goes out at high priority;
    /// any thread (the replication patch reads it).</summary>
    private static readonly ConcurrentDictionary<long, long> Boosts = new();

    /// <summary>
    /// SE-3033: a client shows a grid's movement only from its second snapshot on (MySnapshotHistory needs two to
    /// interpolate), and the game sends a distant grid one every 1 to 128 frames. A grid that was just built under the
    /// id of one the clients had, or that starts to move, gets <c>ghost.replaceBoostFrames</c> frames of the game's high
    /// priority, a snapshot every 1 to 8 frames at any range, so the copy stands for as long as its download takes and
    /// little more. 0 turns it off.
    /// </summary>
    internal static void Boost(long entityId)
    {
        int frames = ClusterConfig.GetInt("ghost.replaceBoostFrames");
        if (frames <= 0)
            return;
        long now = Environment.TickCount64;
        foreach (KeyValuePair<long, long> boost in Boosts)
            if (boost.Value < now)
                Boosts.TryRemove(boost.Key, out _);
        Boosts[entityId] = now + frames * 1000L / 60;
    }

    /// <summary>The physics state group of this entity is sent at the game's high priority now: boosted
    /// (<see cref="Boost"/>), or a ghost that speeds up as fast as a simulated grid must to count
    /// (MyEntityPhysicsStateGroupBase.IsHighPriority reads the body's acceleration, which a ghost's body does not
    /// have).</summary>
    internal static bool HighPriority(MyEntity entity)
    {
        if (Boosts.TryGetValue(entity.EntityId, out long until) && Environment.TickCount64 < until)
            return true;
        return Any
            && MotionOf(entity.EntityId) is { Moving: true, SpeedsUp: true }
            && entity.PositionComp.LocalAABB.Size.LengthSquared() > 100f;
    }

    private static void Sample(List<(long, Vector3D)> samples, long wall, Vector3D origin)
    {
        lock (samples)
            if (samples.Count < MaxSamples)
                samples.Add((wall, origin));
    }

    private static void MarkDirty(MyCubeGrid grid)
    {
        if (MyExternalReplicable.FindByObject(grid) is not MyExternalReplicable replicable)
            return;
        List<IMyStateGroup> groups = new List<IMyStateGroup>();
        replicable.GetStateGroups(groups);
        if (MyMultiplayer.GetReplicationServer() is not MyReplicationServer server)
            return;
        foreach (IMyStateGroup group in groups)
            if (group is MyEntityPhysicsStateGroupBase)
                server.AddToDirtyGroups(group);
    }

    /// <summary>
    /// The full grid as soon as a player of this node is near, a shell only <c>ghost.shellAfterSeconds</c> after the last one
    /// was (SE-3161). A build holds up the game thread for 0.1 to 0.2 ms per block, and without that wait each ghost was
    /// built twice for nothing at a change of node: thinned when the player left, 10 s before the end of its lease, and
    /// thinned and filled again when he came, as his ship is here before him. The last build took the grid from his screen.
    /// </summary>
    private static void Reconsider(Ghost ghost)
    {
        long now = Environment.TickCount64;
        Detail wanted =
            NearestPlayer(
                ghost.Entity.PositionComp.WorldAABB,
                ghost.Entity.PositionComp.GetPosition()
            )
                is double meters
            && meters < m_fullRange * (ghost.Built == Detail.Full ? 1.1 : 0.9)
                ? Detail.Full
                : Detail.Shell;
        if (wanted == Detail.Full)
            ghost.PlayerMs = now;
        if (wanted == ghost.Built || Pauses(ghost, wanted, now) || Occupied(ghost.Entity))
            return;
        if (
            wanted == Detail.Shell
            && (
                ghost.ShellSavesLittle
                // SE-3252: it only waits for the next player, and the shell would be fetched as well.
                || ghost.Discovered && now - ghost.LastNear >= LeaseMs
                || now - ghost.PlayerMs < ClusterConfig.GetInt("ghost.shellAfterSeconds") * 1000L
            )
        )
            return;
        (ghost.Refreshes, ghost.RefreshAfterMs, ghost.Differed) = (0, 0, default);
        Rebuild(ghost, wanted);
    }

    /// <summary>SE-3336: after a refused snapshot the source is asked again after 3 s, then after twice as long each time, up
    /// to 48 s. The full grid is for a player who is near and sees only the shell: every 3 s.</summary>
    private static bool Pauses(Ghost ghost, Detail wanted, long now) =>
        ghost.Refusals != 0
        && now - ghost.RefusedMs
            < 3000L << (wanted == Detail.Full ? 0 : Math.Min(ghost.Refusals - 1, 4));

    /// <summary>Self-test <c>ghost-rebuild-pause</c>.</summary>
    internal static void RebuildPauseRules()
    {
        var ghost = new Ghost { SourceGrid = 1 };
        long Pause(Detail wanted) =>
            Enumerable.Range(0, 100).First(s => !Pauses(ghost, wanted, 1000L * s));
        void Check(string what, params long[] pauses)
        {
            long[] now = [Pause(Detail.Shell), Pause(Detail.Full)];
            if (!now.SequenceEqual(pauses))
                throw new InvalidOperationException(
                    "ghost-rebuild-pause: " + what + ": " + string.Join(", ", now)
                );
        }
        Check("no refusal", 0, 0);
        foreach (long shell in new long[] { 3, 6, 12, 24, 48, 48 })
        {
            ghost.Refusals++;
            Check("refusal " + ghost.Refusals, shell, 3);
        }
    }

    /// <summary>Game thread: the ghost is fetched and built again.</summary>
    private static void Rebuild(Ghost ghost, Detail wanted)
    {
        ghost.Rebuilding = true;
        string source = ghost.Source;
        long grid = ghost.SourceGrid;
        Task.Run(() =>
        {
            try
            {
                byte[] snapshot = FetchSnapshot(source, grid, wanted);
                MyObjectBuilder_CubeGrid builder = ReadSnapshot(grid, snapshot);
                // SE-3116: with a player in it, it is compared or looked at again.
                bool Still() =>
                    Ghosts.TryGetValue(grid, out Ghost current)
                    && current == ghost
                    && ghost.Unit == 0
                    && ghost.Source == source
                    && ghost.Auto
                    && !Occupied(ghost.Entity);
                MySandboxGameInvoke(() =>
                {
                    ghost.Refusals = 0;
                    if (!Still())
                    {
                        ghost.Rebuilding = false;
                        return;
                    }
                    if (
                        wanted == Detail.Shell
                        && ghost.Built == Detail.Full
                        && builder.CubeBlocks.Count > 0.7 * ghost.Blocks
                    )
                    {
                        ghost.Rebuilding = false;
                        ghost.ShellSavesLittle = true;
                        return;
                    }
                    BuildSliced(
                        builder,
                        wanted,
                        ghost.KeepIds,
                        sliced =>
                        {
                            ghost.Rebuilding = false;
                            if (sliced?.Item1.Abandoned == true || !Still())
                                return false;
                            Install(
                                source,
                                grid,
                                true,
                                wanted,
                                builder,
                                snapshot.Length,
                                sliced: sliced
                            );
                            Interlocked.Increment(ref m_rebuilds);
                            return true;
                        }
                    );
                });
            }
            catch (Exception exception)
            {
                Log("rebuild of ghost " + grid + " failed: " + exception.Message);
                MySandboxGameInvoke(() =>
                {
                    if (ghost.Source == source)
                    {
                        ghost.Refusals++;
                        ghost.RefusedMs = Environment.TickCount64;
                    }
                    ghost.Rebuilding = false;
                });
            }
        });
    }

    /// <summary>
    /// SE-3033: the range of a player inside which a ghost has its full block list. A detail switch replaces the entity,
    /// and a client that has the grid sees it removed and a new grid that stands still until its second movement
    /// snapshot. With <c>ghost.keepEntity</c> the range therefore reaches past what the game replicates (the sync
    /// distance, and a fifth more for the detail pass and the snapshot fetch of a closing ship), so both switches happen
    /// where no client of this node has the grid. Off, the weapon range alone decides.
    /// </summary>
    private static double FullRange()
    {
        int weapons = ClusterConfig.GetInt("ghost.weaponRangeMeters");
        return KeepEntity ? Math.Max(weapons, 1.2 * MyLayers.GetSyncDistance()) : weapons;
    }

    /// <summary>How far the nearest player is from the grid's box, along the axis where it is farthest: the game
    /// replicates what overlaps a cube of the sync distance around a client (MyClient.CalculateLayerOfReplicable), not
    /// a sphere. Never more than the straight distance. With <c>ghost.keepEntity</c> off it is the straight distance to
    /// the grid's position, as before SE-3033.</summary>
    private static double? NearestPlayer(BoundingBoxD box, Vector3D position)
    {
        double? best = null;
        bool cube = KeepEntity;
        foreach (Vector3D player in m_players)
        {
            double meters = cube
                ? Vector3D.Max(box.Min - player, player - box.Max).Max()
                : Vector3D.Distance(player, position);
            if (best == null || meters < best)
                best = meters;
        }
        return best;
    }

    // ================================================================== receiver: watch, install, feed

    /// <summary>Handler thread: POST /cluster/ghost-watch?source=&amp;grid=[&amp;detail=auto|full|shell].</summary>
    internal static object Watch(string source, long grid, string detail, bool keepIds = false)
    {
        if (string.IsNullOrWhiteSpace(source) || source == NodeId)
            throw new ArgumentException("source must name another node");
        bool auto = string.IsNullOrEmpty(detail) || detail == "auto";
        Detail first = detail == "full" ? Detail.Full : Detail.Shell;
        byte[] snapshot = FetchSnapshot(source, grid, first);
        MyObjectBuilder_CubeGrid builder = ReadSnapshot(grid, snapshot);
        object installed = MySandboxGameInvoke(() =>
            Install(source, grid, auto, first, builder, snapshot.Length, keepIds: keepIds)
        );
        Watched[grid] = source;
        Interlocked.Exchange(ref m_nextSubscribeMs, 0);
        Subscribe();
        return installed;
    }

    /// <summary>Handler thread: DELETE /cluster/ghost-watch?grid= (all=true drops every ghost).</summary>
    internal static object Unwatch(long? grid)
    {
        long[] grids = grid is long one ? new[] { one } : Watched.Keys.ToArray();
        foreach (long id in grids)
            Watched.TryRemove(id, out _);
        int closed = MySandboxGameInvoke(() =>
        {
            int count = 0;
            foreach (long id in grids)
                if (Ghosts.TryGetValue(id, out Ghost ghost))
                {
                    Ghosts.Remove(id);
                    Drop(ghost.Entity);
                    count++;
                }
            return count;
        });
        Interlocked.Exchange(ref m_nextSubscribeMs, 0);
        Subscribe();
        return new { closed };
    }

    /// <summary>The grid is a ghost with its outer blocks only.</summary>
    internal static bool IsShell(MyCubeGrid grid) =>
        ByEntity.TryGetValue(grid.EntityId, out Ghost ghost) && ghost.Built == Detail.Shell;

    /// <summary>SE-3007: null when the grid is simulated here or is its owner's full state (a shadow). For a plain ghost,
    /// which shows nothing of what changed since it was built but damage: the cells damaged within the last
    /// <see cref="DamagedKeepMs"/>.</summary>
    internal static HashSet<Vector3I> DamagedLately(MyCubeGrid grid) =>
        ByEntity.TryGetValue(grid.EntityId, out Ghost ghost) && ghost.Unit == 0
            ? ghost
                .Damaged.Where(x => Environment.TickCount64 - x.At < DamagedKeepMs)
                .Select(x => x.Cell)
                .ToHashSet()
            : null;

    private const long DamagedKeepMs = 30_000;

    /// <param name="returns">SE-3007: another ghost of the grid is about to come: the clients keep their copy.</param>
    private static void Drop(MyCubeGrid entity, bool returns = false)
    {
        if (entity == null)
            return;
        if (returns)
            KeptView.Hold(entity);
        if (ByEntity.TryRemove(entity.EntityId, out Ghost ghost))
            Interlocked.Decrement(ref m_count);
        // SE-2994: the cluster's own close, of a picture.
        ClusterCloseScope.Run(() =>
        {
            if (ghost != null)
                Vacate(entity, ghost);
            entity.Close();
        });
    }

    private static byte[] FetchSnapshot(string source, long grid, Detail detail)
    {
        string control = SpawnDirectorService.ResolveNodeControl(source).Control;
        using HttpResponseMessage response = Http.GetAsync(
                control.TrimEnd('/')
                    + "/cluster/ghost-snapshot?grid="
                    + grid.ToString(CultureInfo.InvariantCulture)
                    + "&detail="
                    + (detail == Detail.Full ? "full" : "shell")
            )
            .GetAwaiter()
            .GetResult();
        byte[] body = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(
                source + " refused the snapshot of " + grid + ": " + Encoding.UTF8.GetString(body)
            );
        Interlocked.Add(ref m_snapshotBytesIn, body.Length);
        return body;
    }

    /// <summary>Off the game thread, as it takes a while for a large grid.</summary>
    private static MyObjectBuilder_CubeGrid ReadSnapshot(long grid, byte[] snapshot) =>
        PartitionSaveFile.DeserializeEntities(Unzip(snapshot), 1)[0] as MyObjectBuilder_CubeGrid
        ?? throw new InvalidDataException("The snapshot of " + grid + " holds no grid");

    /// <summary>Game thread: build the ghost from <paramref name="builder"/> and replace the one it had, if any. A
    /// <paramref name="unit"/> other than 0 builds a shadow: the source's entity ids and names stay. So do they for
    /// <paramref name="keepIds"/> and for a ghost that kept them before (SE-2916, a unit's ghost).</summary>
    private static object Install(
        string source,
        long grid,
        bool auto,
        Detail detail,
        MyObjectBuilder_CubeGrid builder,
        int snapshotBytes,
        long unit = 0,
        bool keepIds = false,
        (SlicedBuild Build, GridState State)? sliced = null
    )
    {
        long started = Stopwatch.GetTimestamp();
        if (!Ghosts.TryGetValue(grid, out Ghost ghost))
            ghost = Ghosts[grid] = new Ghost
            {
                Source = source,
                SourceGrid = grid,
                Phase = (int)(grid & 0xff),
            };
        if (MyEntities.GetEntityById(grid) is MyEntity existing && existing != ghost.Entity)
            throw new InvalidOperationException("Grid " + grid + " is simulated on this node");
        // The callers wait for it. Whoever doesn't: the player would lose the seat and the controls.
        if (unit == 0 ? Occupied(ghost.Entity) : HoldsUnits(ghost.Entity))
            throw new InvalidOperationException(
                "The ghost of grid "
                    + grid
                    + " still has a player who leaves with unit "
                    + ghost.Left
            );
        ghost.Source = source;
        ghost.Auto = auto;
        ghost.Rebuilding = false;
        MyCubeGrid old = ghost.Entity;
        bool keep = unit != 0 || keepIds || ghost.KeepIds;
        // SE-2916: a full ghost of a unit remembers what it shows, for its upgrade to a shadow in place.
        ghost.State =
            sliced != null ? sliced.Value.State
            : keep && unit == 0 && detail == Detail.Full && KeepEntity ? Encode(builder)
            : null;
        ghost.Stale = null;
        ghost.Settings.Clear();
        ghost.Revision++;
        if (sliced == null)
            Prepare(builder, keepIds: keep);
        // SE-3033: a ghost that moves is built where its feed puts it now, not where the snapshot was taken: a client's
        // new copy stands at the pose it is built with until its movement snapshots arrive.
        if (ghost.HasPose && !ghost.Pose.AtRest)
            builder.PositionAndOrientation = new MyPositionAndOrientation(
                new Motion(ghost.Pose, ghost.MaxSpeed, m_maxAge, true).Predict(out _, out _)
            );
        // A ghost with the source's ids replaces an entity that holds them: that one goes first.
        if (keep && old != null)
        {
            // Closed now, not at the end of the frame: until the close its ids are taken.
            if (ByEntity.TryRemove(old.EntityId, out _))
                Interlocked.Decrement(ref m_count);
            KeptView.Hold(old, ghost.Unit == 0 && ghost.Built == Detail.Full, ghost.TooMany);
            ghost.TooMany = false;
            ClusterCloseScope.Run(() =>
            {
                Vacate(old, ghost);
                old.Close();
                MyEntities.DeleteRememberedEntities();
            });
            ghost.Entity = null;
            old = null;
        }
        if (keep)
            FreeIds("ghost of grid " + grid, Ids(builder), [grid], unit == 0 ? Yields : MakesWay);
        long ready = Stopwatch.GetTimestamp();
        MyCubeGrid entity = sliced?.Build.Register();
        // It took a while: a ghost that moves is somewhere else by now.
        if (entity != null && ghost.HasPose && !ghost.Pose.AtRest)
            entity.WorldMatrix = builder.PositionAndOrientation.Value.GetMatrix();
        entity ??=
            MyEntities.CreateFromObjectBuilder(builder, fadeIn: false) as MyCubeGrid
            ?? throw new InvalidOperationException("Could not build the ghost of " + grid);
        long created = Stopwatch.GetTimestamp();
        // Out of the Havok world before the Add: the Add activates nothing, and nothing has to be torn down.
        List<MyEntity> bodies = new List<MyEntity> { entity };
        HashSet<VRage.ModAPI.IMyEntity> children = new HashSet<VRage.ModAPI.IMyEntity>();
        entity.Hierarchy?.GetChildrenRecursive(children);
        bodies.AddRange(children.OfType<MyEntity>().Where(child => child.Physics != null));
        List<MyEntity> disabled = new List<MyEntity>();
        for (int index = bodies.Count - 1; index >= 0; index--)
            if (bodies[index].Physics != null)
            {
                if (bodies[index].Physics.Enabled)
                    disabled.Add(bodies[index]);
                bodies[index].Physics.Enabled = false;
            }
        entity.Save = false;
        if (ByEntity.TryAdd(entity.EntityId, ghost))
            Interlocked.Increment(ref m_count);
        else
            ByEntity[entity.EntityId] = ghost;
        MyEntities.Add(entity);
        ghost.Entity = entity;
        ghost.CompareMs = Environment.TickCount64 + 5000;
        BuiltAnew[grid] = 0;
        ghost.Lacking = entity.BlocksCount < builder.CubeBlocks.Count;
        ghost.Left = 0;
        ghost.Ran = false;
        ghost.Built = detail;
        ghost.ShellSavesLittle = false;
        ghost.Unit = unit;
        ghost.KeepIds = keep;
        ghost.Disabled = disabled;
        ghost.Blocks = entity.BlocksCount;
        ghost.SnapshotBytes = snapshotBytes;
        ghost.MaxSpeed = entity.IsStatic
            ? 0
            : MyGridPhysics.GetShipMaxLinearVelocity(entity.GridSizeEnum);
        ghost.Placed = false;
        ghost.Motion = Motion.Rest;
        if (ghost.HasPose)
            SetMotion(ghost, !ghost.Pose.AtRest);
        // The clients that had the old entity build this one anew (SE-3033).
        Boost(entity.EntityId);
        long added = Stopwatch.GetTimestamp();
        Drop(old);
        // SE-3161: what holds up the game thread, and in which part.
        if (
            Stopwatch.GetElapsedTime(started).TotalMilliseconds is var ms
            && (ms >= 50 || sliced?.Build.LongestMs >= 50)
        )
            Log(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"built grid={grid} blocks={entity.BlocksCount} detail={detail} unit={unit} ms={ms:0} prepareMs={Stopwatch.GetElapsedTime(started, ready).TotalMilliseconds:0} createMs={Stopwatch.GetElapsedTime(ready, created).TotalMilliseconds:0} addMs={Stopwatch.GetElapsedTime(created, added).TotalMilliseconds:0} dropMs={Stopwatch.GetElapsedTime(added).TotalMilliseconds:0} slices={sliced?.Build.Slices} slicedMs={sliced?.Build.TotalMs:0} longestSliceMs={sliced?.Build.LongestMs:0}"
                )
            );
        return new
        {
            grid,
            ghost = entity.EntityId,
            detail = detail.ToString().ToLowerInvariant(),
            blocks = entity.BlocksCount,
            snapshotBytes,
        };
    }

    /// <summary>The ghost's builder: fresh entity ids (the real grid keeps its own), nothing that acts or can be changed.
    /// A shadow (<paramref name="keepIds"/>) keeps the source's ids and name, so its state can follow the source's.</summary>
    private static void Prepare(MyObjectBuilder_CubeGrid builder, bool keepIds = false)
    {
        if (!keepIds)
        {
            MyEntities.RemapObjectBuilder(builder);
            builder.Name = null;
        }
        builder.CreatePhysics = true;
        builder.DestructibleBlocks = false;
        builder.Editable = false;
        builder.LinearVelocity = default;
        builder.AngularVelocity = default;
        EmptySeats(builder);
    }

    /// <summary>
    /// SE-2955: a ghost's seats are empty. A seat is serialized twice, in the cockpit's <c>Pilot</c> and as a child of
    /// its hierarchy component, and <c>MyHierarchyComponentBase.Deserialize</c> creates every child that does not exist
    /// yet (T-0226). A <c>Pilot</c>-only strip built the pilot anyway: in a unit's ghost, which keeps the source's ids,
    /// with the real body's id, so a node that resumed the unit later found its pilot "already live" and emptied the
    /// seat of the player's body. Returns how many seat entries it cleared (a pilot field or a hierarchy child each).
    /// </summary>
    internal static int EmptySeats(MyObjectBuilder_CubeGrid builder)
    {
        int removed = 0;
        foreach (MyObjectBuilder_CubeBlock block in builder.CubeBlocks)
        {
            if (block is MyObjectBuilder_Cockpit { Pilot: not null } cockpit)
            {
                cockpit.Pilot = null;
                removed++;
            }
            if (block.ComponentContainer?.Components == null)
                continue;
            foreach (
                MyObjectBuilder_ComponentContainer.ComponentData data in block
                    .ComponentContainer
                    .Components
            )
                if (
                    data.Component
                        is VRage.Game.ObjectBuilders.Components.MyObjectBuilder_HierarchyComponentBase hierarchy
                    && hierarchy.Children != null
                )
                    removed += hierarchy.Children.RemoveAll(child =>
                        child is MyObjectBuilder_Character
                    );
        }
        return removed;
    }

    /// <summary>Handler thread: POST /cluster/ghost-feed, a batch of records from a source. Applied in arrival order, after
    /// <c>ghost.testDelayMs</c> (± <c>ghost.testJitterMs</c>, a normal sample) when a test sets them.</summary>
    internal static int OnFeed(byte[] body)
    {
        int count = body.Length / GhostPose.Size;
        double delayMs = ClusterConfig.GetInt("ghost.testDelayMs");
        int jitterMs = ClusterConfig.GetInt("ghost.testJitterMs");
        if (jitterMs > 0)
            lock (Jitter)
            {
                double u1 = 1 - Jitter.NextDouble(),
                    u2 = Jitter.NextDouble();
                delayMs += jitterMs * Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
            }
        long due =
            Stopwatch.GetTimestamp() + (long)(Math.Max(0, delayMs) * Stopwatch.Frequency / 1000);
        using BinaryReader reader = new BinaryReader(new MemoryStream(body));
        lock (Incoming)
        {
            // In order, as on the one TCP stream the link is: a jittered batch never overtakes the one before it.
            due = Math.Max(due, m_lastDue);
            m_lastDue = due;
            for (int i = 0; i < count; i++)
                Incoming.Enqueue((due, GhostPose.Read(reader)));
        }
        Interlocked.Add(ref m_feedBytesIn, body.Length);
        Interlocked.Increment(ref m_feedPostsIn);
        Interlocked.Add(ref m_feedRecordsIn, count);
        return count;
    }

    /// <summary>Renews the subscription of every watched grid with its source, at most every 3 s, off the game thread. Each
    /// source is asked on its own: one that doesn't answer for 10 s would cost the others their subscription.</summary>
    private static void Subscribe()
    {
        long now = Environment.TickCount64;
        if (now < Interlocked.Read(ref m_nextSubscribeMs))
            return;
        Interlocked.Exchange(ref m_nextSubscribeMs, now + 3000);
        Task.Run(() =>
        {
            Dictionary<string, long[]> bySource = Watched
                .GroupBy(pair => pair.Value)
                .ToDictionary(
                    group => group.Key,
                    group => group.Select(pair => pair.Key).ToArray()
                );
            foreach (string source in Subscribed.Keys)
                bySource.TryAdd(source, []);
            foreach ((string source, long[] grids) in bySource)
                AskInTurn(
                    source,
                    () =>
                    {
                        AskAnew(grids, anew => Ask(source, grids, anew));
                        // One without grids is told once.
                        if (grids.Length > 0)
                            Subscribed[source] = 0;
                        else
                            Subscribed.TryRemove(source, out _);
                    }
                );
        });
    }

    /// <summary>One request at a time to each source, and none waits for another's. One that comes meanwhile is made
    /// as soon as the source has answered, with what is new.</summary>
    internal static void AskInTurn(string source, Action ask)
    {
        if (!Asking.TryAdd(source, false))
        {
            Asking.TryUpdate(source, true, false);
            return;
        }
        Task.Run(() =>
        {
            try
            {
                ask();
            }
            finally
            {
                if (Asking.TryRemove(source, out bool again) && again)
                    Interlocked.Exchange(ref m_nextSubscribeMs, 0);
            }
        });
    }

    /// <summary>The sources that feed this node.</summary>
    private static readonly ConcurrentDictionary<string, byte> Subscribed = new();

    /// <summary>Those that haven't answered yet. True: there was more to ask meanwhile.</summary>
    private static readonly ConcurrentDictionary<string, bool> Asking = new();

    /// <summary>Those of the grids whose ghosts missed something (SE-3228). They are taken off before the source is asked:
    /// a ghost that misses something before the answer is asked for again. Without an answer they are put back.</summary>
    internal static void AskAnew(long[] grids, Func<long[], bool> ask)
    {
        long[] anew = grids.Where(grid => BuiltAnew.TryRemove(grid, out _)).ToArray();
        if (!ask(anew))
            foreach (long grid in anew)
                BuiltAnew[grid] = 0;
    }

    private static bool Ask(string source, long[] grids, long[] anew)
    {
        try
        {
            string control = SpawnDirectorService.ResolveNodeControl(source).Control;
            using HttpResponseMessage response = Http.PostAsync(
                    control.TrimEnd('/')
                        + "/cluster/ghost-subscribe?node="
                        + Uri.EscapeDataString(NodeId)
                        + (anew.Length == 0 ? "" : "&anew=" + string.Join(",", anew)),
                    new StringContent(string.Join(",", grids))
                )
                .GetAwaiter()
                .GetResult();
            if (!response.IsSuccessStatusCode)
            {
                Log("subscribe to " + source + " answered " + (int)response.StatusCode);
                return false;
            }
            if (ReadCounts(response) is { } counts)
                // What a new ghost missed is on its way: asked again before it is compared.
                Post(() =>
                {
                    NoteOwned(source, counts.Keys);
                    CompareCounts(source, anew.Length > 0 ? new() : counts);
                });
            return true;
        }
        catch (Exception exception)
        {
            Log("subscribe to " + source + " failed: " + exception.Message);
            return false;
        }
    }

    // ================================================================== source: snapshot, subscribe, feed

    /// <summary>Handler thread: GET /cluster/ghost-snapshot?grid=&amp;detail=full|shell -> the grid's builder, compressed.</summary>
    internal static byte[] Snapshot(long grid, bool full)
    {
        byte[] body = MySandboxGameInvoke(() =>
        {
            MyCubeGrid entity =
                MyEntities.GetEntityById(grid) as MyCubeGrid
                ?? throw new InvalidOperationException("No grid " + grid + " on this node");
            if (IsGhost(entity))
                throw new InvalidOperationException("Grid " + grid + " is a ghost here");
            Await(grid);
            entity.BeforeSave();
            MyObjectBuilder_CubeGrid builder = (MyObjectBuilder_CubeGrid)entity.GetObjectBuilder();
            if (!full)
            {
                HashSet<Vector3I> shell = ShellMins(entity);
                builder.CubeBlocks = builder
                    .CubeBlocks.Where(block => shell.Contains(block.Min))
                    .ToList();
            }
            return PartitionSaveFile.SerializeEntities(
                new MyObjectBuilder_EntityBase[] { builder }
            );
        });
        byte[] zipped = Zip(body);
        Interlocked.Add(ref m_snapshotBytesOut, zipped.Length);
        return zipped;
    }

    private static HashSet<Vector3I> ShellMins(MyCubeGrid grid)
    {
        List<MySlimBlock> blocks = grid.GetBlocks().ToList();
        List<(Vector3I, Vector3I)> cells = blocks.Select(block => (block.Min, block.Max)).ToList();
        return GhostShell.Filter(blocks, cells).Select(block => block.Min).ToHashSet();
    }

    /// <summary>Handler thread: POST /cluster/ghost-subscribe?node= with the grid ids, comma separated: the set this node
    /// feeds to that node from now on, for <c>ghost.leaseSeconds</c>. An empty set ends the subscription.</summary>
    /// <param name="anew">Those whose ghost that node built since it last asked (<see cref="NewGhosts"/>).</param>
    internal static object OnSubscribe(string node, string body, string anew = null)
    {
        static long[] Ids(string list) =>
            list.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(id => long.Parse(id.Trim(), CultureInfo.InvariantCulture))
                .ToArray();
        long[] grids = Ids(body);
        if (grids.Length == 0)
        {
            Subscribers.TryRemove(node, out _);
            return new { node, grids = 0 };
        }
        Subscriber subscriber = Subscribers.GetOrAdd(node, _ => new Subscriber { Node = node });
        subscriber.Grids = grids;
        subscriber.ExpiresMs =
            Environment.TickCount64 + ClusterConfig.GetInt("ghost.leaseSeconds") * 1000L;
        foreach (long grid in Ids(anew ?? ""))
            NewGhosts.Enqueue(grid);
        return new
        {
            node,
            grids = grids.Length,
            blocks = DamageFeed ? FedCounts(grids) : null,
        };
    }

    private static void TickSource(long now, long wall)
    {
        long nowMs = Environment.TickCount64;
        if (m_frame % 60 == 0 || m_maxTicks == 0)
        {
            m_errorMeters = ClusterConfig.GetInt("ghost.feedErrorCm") / 100.0;
            m_errorRadians = ClusterConfig.GetInt("ghost.feedErrorMilliradians") / 1000.0;
            m_accelDelta = ClusterConfig.GetInt("ghost.feedAccelDeltaCm") / 100f;
            m_minTicks = ClusterConfig.GetInt("ghost.feedMinMs") * Stopwatch.Frequency / 1000;
            m_maxTicks = Math.Max(
                1,
                ClusterConfig.GetInt("ghost.feedMaxMs") * Stopwatch.Frequency / 1000
            );
            m_sourceSampled = ClusterConfig.GetLong("ghost.sampleGrid");
            TrimPoseHistory(wall);
        }
        double errorMeters = m_errorMeters;
        double errorRadians = m_errorRadians;
        float accelDelta = m_accelDelta;
        long minTicks = m_minTicks;
        long maxTicks = m_maxTicks;
        long sampled = m_sourceSampled;
        Dictionary<long, GhostPose?> measured = Measured;
        measured.Clear();
        foreach (Subscriber subscriber in Subscribers.Values)
        {
            if (nowMs > subscriber.ExpiresMs)
            {
                Subscribers.TryRemove(subscriber.Node, out _);
                continue;
            }
            bool queued = false;
            foreach (long grid in subscriber.Grids)
            {
                try
                {
                    if (!measured.TryGetValue(grid, out GhostPose? current))
                    {
                        current = measured[grid] = PassedOn(grid, nowMs)
                            ? null
                            : Measure(grid, now, wall);
                        if (current is GhostPose measuredPose)
                            RecordPose(
                                grid,
                                wall,
                                measuredPose.Predict(0, float.MaxValue, out _, out _)
                            );
                        if (grid == sampled && current is GhostPose truth)
                            Sample(
                                TruthSamples,
                                wall,
                                truth.Predict(0, float.MaxValue, out _, out _).Translation
                            );
                    }
                    if (current is not GhostPose pose)
                        continue;
                    bool due;
                    if (!subscriber.Sent.TryGetValue(grid, out (GhostPose Pose, long Ts) sent))
                        due = true;
                    else if (now - sent.Ts >= maxTicks)
                        due = true;
                    else if (now - sent.Ts < minTicks)
                        due = false;
                    else
                    {
                        MatrixD predicted = sent.Pose.Predict(
                            (wall - sent.Pose.WallTicks) / (double)TimeSpan.TicksPerSecond,
                            float.MaxValue,
                            out _,
                            out _
                        );
                        MatrixD actual = pose.Predict(0, float.MaxValue, out _, out _);
                        (double meters, double radians) = GhostPose.Difference(predicted, actual);
                        due =
                            meters > errorMeters
                            || radians > errorRadians
                            || (pose.LinearAcceleration - sent.Pose.LinearAcceleration).Length()
                                > accelDelta
                            || (pose.AngularAcceleration - sent.Pose.AngularAcceleration).Length()
                                > accelDelta / 10
                            || pose.AtRest != sent.Pose.AtRest;
                    }
                    if (!due)
                        continue;
                    subscriber.Sent[grid] = (pose, now);
                    subscriber.Out.Enqueue(pose);
                    queued = true;
                }
                catch (Exception exception)
                {
                    Failed("pose feed of grid", grid, exception);
                }
            }
            if (queued && Interlocked.Exchange(ref subscriber.Sending, 1) == 0)
                Task.Run(() => Send(subscriber));
        }
        foreach (long gone in Rates.Keys.Where(grid => !measured.ContainsKey(grid)).ToArray())
            Rates.Remove(gone);
    }

    /// <summary>Game thread (SE-3336): the grid is another node's by now, and only a ghost here. Its last poses bridge the
    /// time until a viewer hears of the new owner. A feed for longer than that would hide from the viewer that it asks the
    /// wrong node: it would never count as silent (<see cref="AskSilent"/>).</summary>
    private static bool PassedOn(long grid, long nowMs) =>
        Ghosts.TryGetValue(grid, out Ghost ghost) && ghost.Unit == 0 && nowMs - ghost.LeftMs > 5000;

    /// <summary>SE-3004, game thread: the simulated grids <see cref="Measure"/> found out of the Havok world.</summary>
    private static readonly HashSet<long> OutOfWorld = new();

    /// <summary>Game thread: the record of a fed grid now: its state, and the acceleration of its thrust and gravity.</summary>
    private static GhostPose? Measure(long grid, long now, long wall)
    {
        if (MyEntities.GetEntityById(grid) is not MyCubeGrid entity || entity.MarkedForClose)
            return null;
        MyGridPhysics physics = entity.Physics;
        MatrixD world = entity.WorldMatrix;
        Quaternion rotation = Quaternion.CreateFromRotationMatrix(world);
        if (physics == null || entity.IsStatic)
            return GhostPose.Resting(grid, wall, world, entity.PositionComp.LocalAABB.Center);
        // Asleep in Havok, or out of its world: at rest, with no need for the group's mass or the gravity. SE-3004: the
        // place comes from the entity, as for a static grid. MyPhysicsBody.CenterOfMassWorld is the rigid body's
        // position plus the offset of its Havok cluster, and both are kept only for a body in the Havok world.
        if (physics.RigidBody is not { IsActive: true } || !physics.IsInWorld)
        {
            Rates.Remove(grid);
            // A grid this node simulates belongs in the Havok world: said once per grid, it cannot move like this.
            if (!physics.IsInWorld && !IsGhostGrid(grid) && OutOfWorld.Add(grid))
                Log(
                    "fed grid "
                        + grid
                        + " is simulated here with its body out of the Havok world (physics "
                        + (physics.Enabled ? "on" : "off")
                        + ")"
                );
            return GhostPose.Resting(
                grid,
                wall,
                world,
                physics.RigidBody?.CenterOfMassLocal ?? entity.PositionComp.LocalAABB.Center
            );
        }
        Vector3 linear = physics.LinearVelocity;
        Vector3 angular = physics.AngularVelocity;
        // The gyros' torque goes through the group's inertia and the game's own slowdown, so their effect is taken from
        // the body (a smoothed angular acceleration). The thrust is the input itself: its force over the group's mass.
        Rates.TryGetValue(grid, out var rate);
        Vector3 alpha = Vector3.Zero,
            accel = Vector3.Zero;
        if (rate.Ts != 0 && now > rate.Ts)
        {
            float dt = (float)((now - rate.Ts) / (double)Stopwatch.Frequency);
            float k = Math.Min(1f, dt / 0.1f);
            alpha = rate.Alpha + ((angular - rate.Angular) / dt - rate.Alpha) * k;
            accel = rate.Accel + ((linear - rate.Linear) / dt - rate.Accel) * k;
        }
        Rates[grid] = (angular, linear, now, alpha, accel);
        Vector3 thrust = Vector3.Zero;
        float mass = MyGridPhysicalGroupData.GetGroupSharedProperties(entity).Mass;
        if (entity.Components.TryGet(out MyEntityThrustComponent thrusters) && mass > 0)
            thrust = Vector3.TransformNormal(thrusters.FinalThrust, world) / mass;
        Vector3 acceleration =
            thrust
            + MyGravityProviderSystem.CalculateTotalGravityInPoint(physics.CenterOfMassWorld);
        // Resting on something: the thrust and gravity do not move it, and neither may the prediction.
        if (linear.LengthSquared() < 0.01f && accel.LengthSquared() < 0.04f)
            acceleration = Vector3.Zero;
        if (angular.LengthSquared() < 1e-6f)
            alpha = Vector3.Zero;
        return new GhostPose(
            grid,
            wall,
            physics.CenterOfMassWorld,
            rotation,
            physics.CenterOfMassLocal,
            linear,
            angular,
            acceleration,
            alpha
        );
    }

    private static void Send(Subscriber subscriber)
    {
        try
        {
            while (!subscriber.Out.IsEmpty)
            {
                using MemoryStream stream = new MemoryStream();
                using (
                    BinaryWriter writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true)
                )
                    while (stream.Length < 60_000 && subscriber.Out.TryDequeue(out GhostPose pose))
                        pose.Write(writer);
                byte[] body = stream.ToArray();
                subscriber.Control ??= SpawnDirectorService
                    .ResolveNodeControl(subscriber.Node)
                    .Control;
                using ByteArrayContent content = new ByteArrayContent(body);
                using HttpResponseMessage response = Http.PostAsync(
                        subscriber.Control.TrimEnd('/')
                            + "/cluster/ghost-feed?source="
                            + Uri.EscapeDataString(NodeId),
                        content
                    )
                    .GetAwaiter()
                    .GetResult();
                if (!response.IsSuccessStatusCode)
                    throw new HttpRequestException("answered " + (int)response.StatusCode);
                Interlocked.Add(ref m_feedBytesOut, body.Length);
                Interlocked.Increment(ref m_feedPostsOut);
                Interlocked.Add(ref m_feedRecordsOut, body.Length / GhostPose.Size);
            }
        }
        catch (Exception exception)
        {
            // The next record replaces what was lost: each one carries the whole state.
            if (Interlocked.Increment(ref m_feedErrors) % 100 == 1)
                Log("feed to " + subscriber.Node + " failed: " + exception.Message);
            subscriber.Control = null;
            while (subscriber.Out.TryDequeue(out _)) { }
        }
        finally
        {
            Interlocked.Exchange(ref subscriber.Sending, 0);
        }
    }

    // ================================================================== status

    /// <summary>Handler thread: GET /cluster/ghosts[?reset=true][&amp;samples=true].</summary>
    internal static object Status(bool reset, bool samples)
    {
        object ghosts = MySandboxGameInvoke(() =>
            Ghosts
                .Values.Select(ghost =>
                    (object)
                        new
                        {
                            grid = ghost.SourceGrid,
                            source = ghost.Source,
                            unit = ghost.Unit,
                            ghost = ghost.Entity?.EntityId ?? 0,
                            detail = ghost.Built.ToString().ToLowerInvariant(),
                            auto = ghost.Auto,
                            blocks = ghost.Blocks,
                            snapshotBytes = ghost.SnapshotBytes,
                            poseAgeMs = ghost.HasPose
                                ? (DateTime.UtcNow.Ticks - ghost.Pose.WallTicks)
                                    / TimeSpan.TicksPerMillisecond
                                : -1,
                            moving = ghost.Motion.Moving,
                            highPriority = ghost.Entity != null && HighPriority(ghost.Entity),
                            position = ghost.Entity == null
                                ? null
                                : Vec(ghost.Entity.PositionComp.GetPosition()),
                        }
                )
                .ToArray()
        );
        object shadow = MySandboxGameInvoke(() => ShadowStatus(reset));
        double seconds = Since.Elapsed.TotalSeconds;
        object result = new
        {
            node = NodeId,
            shadow,
            seconds = Math.Round(seconds, 3),
            // SE-2849: ghosts without a feed the Registry was asked about, since the node started.
            silentAsked = Interlocked.Read(ref m_silentAsked),
            // SE-3252: built because a player came near, since the node started, and those that wait for the next one.
            nearbyBuilt = Interlocked.Read(ref m_nearbyBuilt),
            waiting = new
            {
                ghosts = Volatile.Read(ref m_waitingGhosts),
                blocks = Volatile.Read(ref m_waitingBlocks),
            },
            ghosts,
            subscribers = Subscribers
                .Values.Select(sub => new { node = sub.Node, grids = sub.Grids.Length })
                .ToArray(),
            receiverUs = Ticks(Interlocked.Read(ref m_receiverTicks)),
            sourceUs = Ticks(Interlocked.Read(ref m_sourceTicks)),
            feedBytesIn = Interlocked.Read(ref m_feedBytesIn),
            feedPostsIn = Interlocked.Read(ref m_feedPostsIn),
            feedRecordsIn = Interlocked.Read(ref m_feedRecordsIn),
            feedBytesOut = Interlocked.Read(ref m_feedBytesOut),
            feedPostsOut = Interlocked.Read(ref m_feedPostsOut),
            feedRecordsOut = Interlocked.Read(ref m_feedRecordsOut),
            feedErrors = Interlocked.Read(ref m_feedErrors),
            snapshotBytesIn = Interlocked.Read(ref m_snapshotBytesIn),
            snapshotBytesOut = Interlocked.Read(ref m_snapshotBytesOut),
            placements = Interlocked.Read(ref m_placements),
            rebuilds = Interlocked.Read(ref m_rebuilds),
            stale = Interlocked.Read(ref m_stale),
            fullRangeMeters = FullRange(),
            syncMeters = MyLayers.GetSyncDistance(),
            kept = KeptStatus(reset),
            ghostSamples = samples ? Samples(GhostSamples) : null,
            truthSamples = samples ? Samples(TruthSamples) : null,
        };
        if (reset)
        {
            Interlocked.Exchange(ref m_receiverTicks, 0);
            Interlocked.Exchange(ref m_sourceTicks, 0);
            Interlocked.Exchange(ref m_feedBytesIn, 0);
            Interlocked.Exchange(ref m_feedPostsIn, 0);
            Interlocked.Exchange(ref m_feedRecordsIn, 0);
            Interlocked.Exchange(ref m_feedBytesOut, 0);
            Interlocked.Exchange(ref m_feedPostsOut, 0);
            Interlocked.Exchange(ref m_feedRecordsOut, 0);
            Interlocked.Exchange(ref m_feedErrors, 0);
            Interlocked.Exchange(ref m_placements, 0);
            Interlocked.Exchange(ref m_stale, 0);
            lock (GhostSamples)
                GhostSamples.Clear();
            lock (TruthSamples)
                TruthSamples.Clear();
            Since.Restart();
        }
        return result;
    }

    private static object Samples(List<(long WallTicks, Vector3D Origin)> samples)
    {
        lock (samples)
            return samples
                .Select(s => new double[] { s.WallTicks, s.Origin.X, s.Origin.Y, s.Origin.Z })
                .ToArray();
    }

    private static double[] Vec(Vector3D v) =>
        new[] { Math.Round(v.X, 3), Math.Round(v.Y, 3), Math.Round(v.Z, 3) };

    private static long Ticks(long ticks) => ticks * 1_000_000 / Stopwatch.Frequency;

    // ================================================================== helpers

    private static T MySandboxGameInvoke<T>(Func<T> action) => ClusterControlServer.Invoke(action);

    private static void MySandboxGameInvoke(Action action) =>
        ClusterControlServer.Invoke(() =>
        {
            action();
            return true;
        });

    private static byte[] Zip(byte[] data)
    {
        using MemoryStream output = new MemoryStream();
        using (GZipStream zip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
            zip.Write(data, 0, data.Length);
        return output.ToArray();
    }

    private static byte[] Unzip(byte[] data)
    {
        using GZipStream zip = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
        using MemoryStream output = new MemoryStream();
        zip.CopyTo(output);
        return output.ToArray();
    }

    internal static void Log(string message) =>
        VRage.Utils.MyLog.Default?.WriteLineAndConsole("[ClusterPlugin] ghost: " + message);
}
