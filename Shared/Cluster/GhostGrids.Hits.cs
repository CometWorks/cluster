using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.Weapons;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRage.Utils;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-2853: weapon hits on ghosts. A ghost has no body in the Havok world, so the projectile ray test of the shooter's
/// node is extended to ghosts (<see cref="HitGhost"/>, a cell walk through the ghost's blocks). The hit is not applied to
/// the ghost: it goes to the node that simulates the grid with the shot's wall time, the line it flew and the pose the
/// shooter's node displayed. That node rewinds the grid to the wall time (<see cref="PoseAt"/>, its pose history): if the
/// displayed pose was within <c>ghost.hitToleranceCm</c> of the truth at the hit point the shot counts as the shooter saw
/// it, otherwise the true past pose decides, and a shot that misses it is rejected. The damage it applies comes back as the
/// block's integrity, which the shooter's node copies to its ghost.
/// </summary>
internal static partial class GhostGrids
{
    /// <summary>A hit found on a ghost, between the ray test and the hit interceptor of the same projectile (game thread).</summary>
    private sealed record GhostShot(
        Ghost Ghost,
        LineD Line,
        Vector3D Hit,
        MatrixD Displayed,
        long WallTicks
    );

    private static GhostShot m_shot;
    private static MyProjectiles m_interceptedOn;

    /// <summary>Game thread, source side: grid -> its poses of the last <c>ghost.hitHistoryMs</c>, oldest first.</summary>
    private static readonly Dictionary<long, List<(long WallTicks, MatrixD Pose)>> PoseHistory =
        new();
    private static long m_historyTicks;

    private static long m_rayTests;
    private static long m_rayBoxes;
    private static long m_hitsSent;

    // Benches (SE-2854): the shooter's time from sending a hit to its answer, and the target's displayed pose error.
    private static readonly List<double> RttMs = new List<double>();
    private static readonly List<double> ErrorMeters = new List<double>();

    private static void Sample(List<double> samples, double value)
    {
        lock (samples)
        {
            if (samples.Count >= 5000)
                samples.RemoveAt(0);
            samples.Add(value);
        }
    }

    private static object Spread(List<double> samples, bool reset)
    {
        lock (samples)
        {
            double[] sorted = samples.OrderBy(value => value).ToArray();
            if (reset)
                samples.Clear();
            double At(double q) =>
                sorted.Length == 0
                    ? 0
                    : sorted[(int)Math.Min(sorted.Length - 1, q * sorted.Length)];
            return new
            {
                n = sorted.Length,
                p50 = At(0.5),
                p95 = At(0.95),
                max = sorted.Length == 0 ? 0 : sorted[^1],
            };
        }
    }

    private static long m_hitsAccepted;
    private static long m_hitsRejected;
    private static long m_hitsFailed;
    private static long m_hitsApplied;
    private static long m_hitsBeyondTolerance;
    private static readonly List<object> RecentHits = new();

    // ================================================================== shooter side

    /// <summary>Game thread (MyProjectile.GetHitEntityAndPosition postfix): the nearest ghost block on the projectile's
    /// segment, when it is nearer than what the physics ray found.</summary>
    internal static void HitGhost(
        ref LineD line,
        ref IMyEntity entity,
        ref MyHitInfo hit,
        ref object customdata,
        ref bool found
    )
    {
        if (!Any)
            return;
        if (MyProjectiles.Static is { } projectiles && projectiles != m_interceptedOn)
        {
            projectiles.AddOnHitInterceptor(0, OnProjectileHit);
            m_interceptedOn = projectiles;
        }
        Interlocked.Increment(ref m_rayTests);
        double nearest = found ? Vector3D.Distance(line.From, hit.Position) : double.MaxValue;
        Ghost best = null;
        Vector3D bestHit = default;
        foreach (Ghost ghost in ByEntity.Values)
        {
            MyCubeGrid grid = ghost.Entity;
            if (grid == null || grid.MarkedForClose)
                continue;
            BoundingBoxD box = grid.PositionComp.WorldAABB;
            if (!box.Intersects(ref line, out double entry) || entry >= nearest)
                continue;
            Interlocked.Increment(ref m_rayBoxes);
            if (BlockHit(grid, line.From, line.To) is not { } point)
                continue;
            double distance = Vector3D.Distance(line.From, point);
            if (distance >= nearest)
                continue;
            nearest = distance;
            best = ghost;
            bestHit = point;
        }
        if (best == null)
            return;
        entity = best.Entity;
        hit = new MyHitInfo
        {
            Position = bestHit,
            Normal = -(Vector3)line.Direction,
            ShapeKey = 0,
        };
        customdata = null;
        found = true;
        // The entity moves every few frames: it shows the grid as it was when it was last moved, not as it is now.
        long shown = best.PlacedTicks != 0 ? best.PlacedTicks : DateTime.UtcNow.Ticks;
        m_shot = new GhostShot(best, line, bestHit, best.Entity.WorldMatrix, shown);
    }

    /// <summary>Where the segment first meets a block of <paramref name="grid"/>, or null.</summary>
    private static Vector3D? BlockHit(MyCubeGrid grid, Vector3D from, Vector3D to)
    {
        if (
            grid.RayCastBlocks(from, to) is not Vector3I cell
            || grid.GetCubeBlock(cell) is not { } block
        )
            return null;
        MatrixD inverse = grid.PositionComp.WorldMatrixNormalizedInv;
        Vector3D localFrom = Vector3D.Transform(from, ref inverse);
        Vector3D localDirection = Vector3D.Normalize(
            Vector3D.Transform(to, ref inverse) - localFrom
        );
        float size = grid.GridSize;
        BoundingBoxD local = new BoundingBoxD(
            (block.Min - Vector3.Half) * size,
            (block.Max + Vector3.Half) * size
        );
        double along = local.Intersects(new RayD(localFrom, localDirection)) ?? 0;
        return Vector3D.Transform(localFrom + localDirection * along, grid.WorldMatrix);
    }

    /// <summary>Game thread: the projectile hit interceptor. A hit on a ghost is relayed instead of applied; what the
    /// shooter's node shows (decal, particles) stays. The safe zone check has run by now: a shot it stopped has no damage.</summary>
    private static void OnProjectileHit(
        ref MyProjectileInfo projectile,
        ref MyProjectileHitInfo info
    )
    {
        GhostShot shot = m_shot;
        m_shot = null;
        if (shot == null || info.HitEntity is not MyEntity hitEntity || !IsGhost(hitEntity))
            return;
        if (info.Damage <= 0 || shot.Ghost.Entity != hitEntity.GetTopMostParent())
            return;
        float damage = info.Damage;
        info.Damage = 0;
        long attacker = MySlimBlock.GetAttackerIdentityId(
            (projectile.OwnerEntity ?? projectile.OwnerEntityAbsolute) as MyEntity
        );
        string ammo = projectile.ProjectileAmmoDefinition?.Id.SubtypeName ?? "";
        SendHit(shot, damage, ammo, attacker);
    }

    private static void SendHit(GhostShot shot, float damage, string ammo, long attacker)
    {
        Ghost ghost = shot.Ghost;
        var message = new HitMessage
        {
            Grid = ghost.SourceGrid,
            Source = NodeId,
            From = Vec(shot.Line.From),
            To = Vec(shot.Line.To),
            Hit = Vec(shot.Hit),
            Displayed = Mat(shot.Displayed),
            WallTicks = shot.WallTicks,
            Damage = damage,
            Ammo = ammo,
            Attacker = attacker,
        };
        string body;
        try
        {
            body = JsonSerializer.Serialize(message);
        }
        catch (ArgumentException exception)
        {
            // A number JSON has no form for (NaN, infinity) costs only this hit
            Interlocked.Increment(ref m_hitsFailed);
            Log("hit on the ghost of " + ghost.SourceGrid + " left out: " + exception.Message);
            return;
        }
        Interlocked.Increment(ref m_hitsSent);
        string node = ghost.Source;
        long source = ghost.SourceGrid;
        Task.Run(async () =>
        {
            try
            {
                long sentAt = Stopwatch.GetTimestamp();
                UnitFaults.LinkDelay();
                string control = SpawnDirectorService.ResolveNodeControl(node).Control;
                using HttpResponseMessage response = await Http.PostAsync(
                    control.TrimEnd('/') + "/cluster/ghost-hit",
                    new StringContent(body, Encoding.UTF8, "application/json")
                );
                UnitFaults.LinkDelay();
                string text = await response.Content.ReadAsStringAsync();
                response.EnsureSuccessStatusCode();
                HitAnswer answer = JsonSerializer.Deserialize<HitAnswer>(text);
                Sample(RttMs, (Stopwatch.GetTimestamp() - sentAt) * 1000.0 / Stopwatch.Frequency);
                if (!answer.Accepted)
                {
                    Interlocked.Increment(ref m_hitsRejected);
                    Remember(
                        new
                        {
                            grid = source,
                            rejected = answer.Reason,
                            answer.ErrorMeters,
                        }
                    );
                    return;
                }
                Interlocked.Increment(ref m_hitsAccepted);
                Post(() => CopyDamage(source, answer));
            }
            catch (Exception exception)
            {
                Interlocked.Increment(ref m_hitsFailed);
                Log(
                    "hit on the ghost of "
                        + source
                        + " not delivered to "
                        + node
                        + ": "
                        + exception.Message
                );
            }
        });
    }

    /// <summary>Game thread: the damage the simulating node applied, copied to the ghost's block.</summary>
    private static void CopyDamage(long source, HitAnswer answer)
    {
        if (
            !Ghosts.TryGetValue(source, out Ghost ghost)
            || ghost.Entity is not { MarkedForClose: false } grid
        )
            return;
        // SE-2916: the ghost no longer shows the builder it remembers. SE-3414: with other integrity alone it still does,
        // but for those cells.
        if (answer.Changes?.Any(change => change.Destroyed) == true)
        {
            ghost.State = null;
            ghost.Revision++;
        }
        foreach (HitChange change in answer.Changes ?? Array.Empty<HitChange>())
        {
            Vector3I cell = new Vector3I(change.Block[0], change.Block[1], change.Block[2]);
            if (grid.GetCubeBlock(cell) is not { } block)
                continue;
            // Razed, not destroyed: a destroyed block would deform the ghost's neighbors a second time.
            if (change.Destroyed)
                grid.RazeBlock(block.Position);
            else
            {
                block.SetIntegrity_Server(
                    block.BuildIntegrity,
                    change.Integrity,
                    MyIntegrityChangeEnum.Damage,
                    0
                );
                ghost.Hit.Add(block.Position);
            }
        }
    }

    // ================================================================== target side

    /// <summary>Game thread (TickSource): the pose of a grid a node ghosts, kept for the rewind.</summary>
    private static void RecordPose(long grid, long wall, MatrixD pose)
    {
        if (!PoseHistory.TryGetValue(grid, out List<(long, MatrixD)> poses))
            PoseHistory[grid] = poses = new List<(long, MatrixD)>();
        poses.Add((wall, pose));
        long oldest = wall - m_historyTicks;
        int stale = 0;
        while (stale < poses.Count - 1 && poses[stale + 1].Item1 <= oldest)
            stale++;
        if (stale > 0)
            poses.RemoveRange(0, stale);
    }

    /// <summary>Game thread: drops the history of grids no node ghosts any more.</summary>
    private static void TrimPoseHistory(long wall)
    {
        m_historyTicks =
            Math.Max(1, ClusterConfig.GetInt("ghost.hitHistoryMs")) * TimeSpan.TicksPerMillisecond;
        foreach (long grid in PoseHistory.Keys.ToArray())
            if (
                PoseHistory[grid] is { Count: > 0 } poses
                && poses[^1].WallTicks < wall - m_historyTicks
            )
                PoseHistory.Remove(grid);
    }

    /// <summary>The grid's pose at the wall time, interpolated between the two recorded poses around it; null outside
    /// the history.</summary>
    private static MatrixD? PoseAt(long grid, long wallTicks, MatrixD now, long nowTicks)
    {
        if (
            !PoseHistory.TryGetValue(grid, out List<(long WallTicks, MatrixD Pose)> poses)
            || poses.Count == 0
        )
            return null;
        if (wallTicks <= poses[0].WallTicks)
            return wallTicks < poses[0].WallTicks - m_historyTicks ? null : poses[0].Pose;
        for (int index = 1; index < poses.Count; index++)
            if (poses[index].WallTicks >= wallTicks)
            {
                (long t0, MatrixD p0) = poses[index - 1];
                (long t1, MatrixD p1) = poses[index];
                double amount = t1 == t0 ? 1 : (wallTicks - t0) / (double)(t1 - t0);
                return MatrixD.Slerp(p0, p1, amount);
            }
        // Newer than the last recorded pose (they are recorded every few frames): between that and the grid now.
        (long last, MatrixD lastPose) = poses[^1];
        if (nowTicks <= last)
            return lastPose;
        return MatrixD.Slerp(
            lastPose,
            now,
            Math.Min(1, (wallTicks - last) / (double)(nowTicks - last))
        );
    }

    /// <summary>Hits that wait for the game thread or for the frame after theirs.</summary>
    private const int MaxHitsWaiting = 2048;
    private static int m_hitsWaiting;

    /// <summary>Listener thread: POST /cluster/ghost-hit from the node that showed the ghost. The hits are applied in
    /// the order they came, all that wait in the next frame, and the caller does not wait; null when too many do.</summary>
    internal static Task<HitAnswer> OnHit(string body)
    {
        HitMessage hit = JsonSerializer.Deserialize<HitMessage>(body);
        if (Volatile.Read(ref m_hitsWaiting) >= MaxHitsWaiting)
            return null;
        return Answered(ClusterControlServer.InvokeAsync(() => ApplyHit(hit)));

        static async Task<HitAnswer> Answered(
            Task<(HitAnswer, MyCubeGrid, Dictionary<Vector3I, float>)> applied
        )
        {
            Interlocked.Increment(ref m_hitsWaiting);
            try
            {
                (HitAnswer answer, MyCubeGrid grid, Dictionary<Vector3I, float> before) =
                    await applied;
                // A destroyed block deforms and damages its neighbors after the simulation step: read the changes a
                // frame later.
                if (before != null)
                    answer.Changes = await ClusterControlServer.InvokeAsync(() =>
                        Changes(grid, before)
                    );
                return answer;
            }
            finally
            {
                Interlocked.Decrement(ref m_hitsWaiting);
            }
        }
    }

    /// <summary>Game thread: every block around the hit, with its integrity before the damage.</summary>
    private static Dictionary<Vector3I, float> Around(MyCubeGrid grid, MySlimBlock block)
    {
        Dictionary<Vector3I, float> blocks = new Dictionary<Vector3I, float>();
        Vector3I reach = new Vector3I(2);
        Vector3I min = block.Min - reach;
        Vector3I max = block.Max + reach;
        for (int x = min.X; x <= max.X; x++)
        for (int y = min.Y; y <= max.Y; y++)
        for (int z = min.Z; z <= max.Z; z++)
            if (grid.GetCubeBlock(new Vector3I(x, y, z)) is { } near)
                blocks[near.Position] = near.Integrity;
        return blocks;
    }

    /// <summary>Game thread: the blocks around the hit whose integrity changed or that are gone.</summary>
    private static HitChange[] Changes(MyCubeGrid grid, Dictionary<Vector3I, float> before)
    {
        List<HitChange> changes = new List<HitChange>();
        foreach ((Vector3I position, float integrity) in before)
        {
            MySlimBlock block = grid.MarkedForClose ? null : grid.GetCubeBlock(position);
            if (block == null || block.Position != position || block.IsDestroyed)
                changes.Add(
                    new HitChange
                    {
                        Block = new[] { position.X, position.Y, position.Z },
                        Destroyed = true,
                    }
                );
            else if (Math.Abs(block.Integrity - integrity) > 0.001f)
                changes.Add(
                    new HitChange
                    {
                        Block = new[] { position.X, position.Y, position.Z },
                        Integrity = block.Integrity,
                    }
                );
        }
        return changes.ToArray();
    }

    private static (HitAnswer, MyCubeGrid, Dictionary<Vector3I, float>) ApplyHit(HitMessage hit)
    {
        if (
            MyEntities.GetEntityById(hit.Grid) is not MyCubeGrid grid
            || grid.MarkedForClose
            || IsGhost(grid)
        )
            return (Reject(hit, "not simulated here", 0), null, null);
        MatrixD now = grid.WorldMatrix;
        MatrixD displayed = Mat(hit.Displayed);
        MatrixD truth = PoseAt(hit.Grid, hit.WallTicks, now, DateTime.UtcNow.Ticks) ?? now;
        Vector3D point = Vec(hit.Hit);
        // How far the displayed pose was from the truth where the shot met it.
        Vector3D local = Vector3D.Transform(point, MatrixD.Invert(displayed));
        double error = Vector3D.Distance(Vector3D.Transform(local, truth), point);
        bool asSeen = error <= ClusterConfig.GetInt("ghost.hitToleranceCm") / 100.0;
        Sample(ErrorMeters, error);
        if (!asSeen)
            Interlocked.Increment(ref m_hitsBeyondTolerance);
        // The shot's line relative to the grid (as seen, or in the true past pose), placed on the grid as it is now.
        MatrixD toNow = MatrixD.Invert(asSeen ? displayed : truth) * now;
        Vector3D from = Vector3D.Transform(Vec(hit.From), toNow);
        Vector3D to = Vector3D.Transform(Vec(hit.To), toNow);
        if (
            grid.RayCastBlocks(from, to) is not Vector3I cell
            || grid.GetCubeBlock(cell) is not { } block
        )
            return (
                Reject(
                    hit,
                    asSeen ? "missed" : "beyond the tolerance and missed the true pose",
                    error
                ),
                null,
                null
            );
        MyHitInfo info = new MyHitInfo
        {
            Position = BlockHit(grid, from, to) ?? Vector3D.Transform(point, toNow),
            Normal = (Vector3)Vector3D.Normalize(from - to),
        };
        long owner = grid.BigOwners.Count > 0 ? grid.BigOwners[0] : block.OwnerId;
        Dictionary<Vector3I, float> before = Around(grid, block);
        block.DoDamage(
            hit.Damage,
            MyDamageType.Bullet,
            sync: true,
            info,
            attackerId: 0,
            realHitEntityId: 0,
            shouldDetonateAmmo: true,
            MyStringHash.GetOrCompute(hit.Ammo)
        );
        if (hit.Attacker != 0 && owner != 0 && hit.Attacker != owner)
            MySession.Static.Factions.DamageFactionPlayerReputation(
                hit.Attacker,
                owner,
                MyReputationDamageType.Damaging,
                hit.Damage
            );
        Interlocked.Increment(ref m_hitsApplied);
        bool destroyed = block.IsDestroyed || grid.GetCubeBlock(cell) != block;
        HitAnswer answer = new HitAnswer
        {
            Accepted = true,
            Reason = asSeen ? "as seen" : "true pose",
            ErrorMeters = error,
            Block = new[] { cell.X, cell.Y, cell.Z },
            Integrity = destroyed ? 0 : block.Integrity,
            Destroyed = destroyed,
        };
        Remember(
            new
            {
                grid = hit.Grid,
                from = hit.Source,
                answer.Reason,
                answer.ErrorMeters,
                block = answer.Block,
                answer.Integrity,
            }
        );
        return (answer, grid, before);
    }

    private static HitAnswer Reject(HitMessage hit, string reason, double error)
    {
        Remember(
            new
            {
                grid = hit.Grid,
                from = hit.Source,
                rejected = reason,
                errorMeters = error,
            }
        );
        return new HitAnswer { Reason = reason, ErrorMeters = error };
    }

    private static void Remember(object entry)
    {
        lock (RecentHits)
        {
            RecentHits.Add(entry);
            if (RecentHits.Count > 50)
                RecentHits.RemoveAt(0);
        }
    }

    internal static object HitStatus(bool reset)
    {
        object status;
        lock (RecentHits)
            status = new
            {
                rayTests = Interlocked.Read(ref m_rayTests),
                rayBoxes = Interlocked.Read(ref m_rayBoxes),
                sent = Interlocked.Read(ref m_hitsSent),
                accepted = Interlocked.Read(ref m_hitsAccepted),
                rejected = Interlocked.Read(ref m_hitsRejected),
                failed = Interlocked.Read(ref m_hitsFailed),
                applied = Interlocked.Read(ref m_hitsApplied),
                beyondTolerance = Interlocked.Read(ref m_hitsBeyondTolerance),
                rttMs = Spread(RttMs, reset),
                errorMeters = Spread(ErrorMeters, reset),
                recent = RecentHits.ToArray(),
            };
        if (reset)
        {
            Interlocked.Exchange(ref m_rayTests, 0);
            Interlocked.Exchange(ref m_rayBoxes, 0);
            Interlocked.Exchange(ref m_hitsSent, 0);
            Interlocked.Exchange(ref m_hitsAccepted, 0);
            Interlocked.Exchange(ref m_hitsRejected, 0);
            Interlocked.Exchange(ref m_hitsFailed, 0);
            Interlocked.Exchange(ref m_hitsApplied, 0);
            Interlocked.Exchange(ref m_hitsBeyondTolerance, 0);
            lock (RecentHits)
                RecentHits.Clear();
        }
        return status;
    }

    /// <summary>The ghost entity that shows <paramref name="sourceGrid"/> here, or null (tests).</summary>
    internal static MyCubeGrid GhostOf(long sourceGrid) =>
        Ghosts.TryGetValue(sourceGrid, out Ghost ghost) ? ghost.Entity : null;

    // ================================================================== turret targeting

    /// <summary>The turret targeting's physics check: a ghost's body is out of the Havok world but it is a target.</summary>
    internal static bool TargetEnabled(MyPhysicsComponentBase physics) =>
        physics.Enabled || (Any && physics.Entity is MyEntity entity && IsGhost(entity));

    /// <summary>The turret's lead on a ghost: the velocity it moves with, not its body's (none).</summary>
    internal static Vector3D? TargetVelocity(IMyEntity target)
    {
        if (!Any || target is not MyEntity entity || !IsGhost(entity))
            return null;
        MyEntity root = entity.GetTopMostParent() ?? entity;
        if (MotionOf(root.EntityId) is not { } motion)
            return null;
        motion.Predict(out Vector3 linear, out _);
        return linear;
    }

    // ================================================================== wire

    private static Vector3D Vec(double[] v) => new Vector3D(v[0], v[1], v[2]);

    private static double[] Mat(MatrixD m) =>
        new[]
        {
            m.M11,
            m.M12,
            m.M13,
            m.M21,
            m.M22,
            m.M23,
            m.M31,
            m.M32,
            m.M33,
            m.M41,
            m.M42,
            m.M43,
        };

    private static MatrixD Mat(double[] m) =>
        new MatrixD(
            m[0],
            m[1],
            m[2],
            0,
            m[3],
            m[4],
            m[5],
            0,
            m[6],
            m[7],
            m[8],
            0,
            m[9],
            m[10],
            m[11],
            1
        );

    internal sealed class HitMessage
    {
        public long Grid { get; set; }
        public string Source { get; set; }
        public double[] From { get; set; }
        public double[] To { get; set; }
        public double[] Hit { get; set; }
        public double[] Displayed { get; set; }
        public long WallTicks { get; set; }
        public float Damage { get; set; }
        public string Ammo { get; set; }
        public long Attacker { get; set; }
    }

    internal sealed class HitAnswer
    {
        public bool Accepted { get; set; }
        public string Reason { get; set; }
        public double ErrorMeters { get; set; }
        public int[] Block { get; set; }
        public float Integrity { get; set; }
        public bool Destroyed { get; set; }

        /// <summary>Every block the hit changed, the neighbors its destruction damaged included.</summary>
        public HitChange[] Changes { get; set; }
    }

    internal sealed class HitChange
    {
        public int[] Block { get; set; }
        public float Integrity { get; set; }
        public bool Destroyed { get; set; }
    }
}
