using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Havok;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRageMath;
using VRageMath.Spatial;

namespace ClusterPlugin;

/// <summary>
/// SE-3526: a ship that came in fast and is in another grid of this node, or behind its wall. The way out of
/// <see cref="AskPush"/> needs a refused takeover, and here there is none: one node simulates both. There are two ways in:
///
/// - One of the two was a ghost when they met. Nothing stops a ship there, and it was in the wall or behind it, in a closed
///   station, when one node got both.
/// - The ship came in without Havok's continuous collision detection, which the game switches off for grids in contact when
///   physics is overloaded.
///
/// Havok doesn't part the two when a block is through something thin, like the glass of a station: it holds the block
/// from behind and the hull from the front, and full thrust doesn't free the ship. In a safe zone no block breaks that
/// would.
///
/// A ship faster than <c>ghost.putBackMps</c>, or a ghost of one, is watched until <see cref="BackWatchMs"/> after it was
/// that fast, or until it is at rest: ten times a second its place is noted (<see cref="WayBack"/>). Every second, and at
/// once when the ghost gets real, rays go from where each of its cells was at one place to where it was at the next. A
/// part that is behind a grid that way went through a wall, if that grid stood all the time (a door is none). Then the
/// ship goes in one step to the nearest clear place in front of that wall on its own way, at rest. So it gets to no place
/// it could not have stopped at.
///
/// It stays where it is when it has left the box of the other grid, while it is locked or docked to something else, when
/// it would leave a safe zone that holds it or go deeper into one, and when somebody stands where it would go.
///
/// Cost: a look at the awake bodies and the ghosts ten times a second. The rays once a second for a ship near a
/// standing grid, from <see cref="BackParts"/> of its cells at most.
/// </summary>
internal static partial class GhostGrids
{
    private sealed class BackWatch
    {
        public readonly WayBack Way = new();
        public int Phase;

        /// <summary>Simulated here since it is watched.</summary>
        public bool Real;

        /// <summary>When its way is looked at next: at once when it gets real here.</summary>
        public long LookMs;
        public long FastMs;
        public bool Failed;
    }

    private const int BackFrames = 6;
    private const int BackWatchMs = 30_000;
    private const int BackLookMs = 1000;

    /// <summary>A bigger ship is looked at with every second of its cells, every third and so on.</summary>
    private const int BackParts = 2000;

    private static readonly Dictionary<long, BackWatch> BackWatches = new();

    /// <summary>When each grid that isn't at rest, or wasn't a moment ago, moved last.</summary>
    private static readonly Dictionary<long, long> BackMovedMs = new();
    private static readonly List<MyEntity> BackNear = new();
    private static readonly List<MyPhysics.HitInfo> BackHits = new();
    private static int m_backPhase;
    private static int m_putBack;
    private static int m_putBackFailed;
    private static long m_backTicks;
    private static long m_backLongestTicks;

    private static object BackStatus(bool reset)
    {
        object status = new
        {
            watched = BackWatches.Count,
            putBack = m_putBack,
            failed = m_putBackFailed,
            us = Us(m_backTicks),
            longestFrameUs = Us(m_backLongestTicks),
        };
        if (reset)
            (m_putBack, m_putBackFailed, m_backTicks, m_backLongestTicks) = (0, 0, 0, 0);
        return status;
    }

    /// <summary>Game thread, every frame.</summary>
    private static void TickPutBack(long nowMs)
    {
        float fast = ClusterConfig.GetInt("ghost.putBackMps");
        if (fast <= 0)
        {
            BackWatches.Clear();
            BackMovedMs.Clear();
            return;
        }
        long started = Stopwatch.GetTimestamp();
        if (m_frame % BackFrames == 0)
            WatchFastShips(fast, nowMs);
        foreach ((long ship, BackWatch watch) in BackWatches.ToArray())
            // Each in a frame of its own turn, so that a fleet doesn't cost it all in one.
            if ((m_frame + watch.Phase) % BackFrames == 0)
                try
                {
                    if (!StepPutBack(ship, watch, nowMs))
                        BackWatches.Remove(ship);
                }
                catch (Exception exception)
                {
                    BackWatches.Remove(ship);
                    Failed("way back of grid", ship, exception);
                }
        long ticks = Stopwatch.GetTimestamp() - started;
        m_backTicks += ticks;
        m_backLongestTicks = Math.Max(m_backLongestTicks, ticks);
    }

    private static void WatchFastShips(float fast, long nowMs)
    {
        float rest = ClusterConfig.GetInt("unit.restSpeedCms") / 100f;
        foreach (MyClusterTree.MyCluster cluster in MyPhysics.Clusters.GetClusters())
            if (cluster.UserData is HkWorld world)
                foreach (HkRigidBody body in world.ActiveRigidBodies)
                    if (
                        body.UserObject is MyGridPhysics
                        {
                            Entity: MyCubeGrid { IsStatic: false } grid
                        }
                    )
                    {
                        float speed = body.LinearVelocity.Length();
                        // Its outer end is as fast as that when it turns.
                        float turn =
                            body.AngularVelocity.Length() * grid.PositionComp.LocalVolume.Radius;
                        if (speed + turn > rest)
                            BackMovedMs[grid.EntityId] = nowMs;
                        if (speed >= fast)
                            WatchFor(BackGroup(grid)[0].EntityId).FastMs = nowMs;
                    }
        // A ghost has no body in the Havok world.
        foreach (Ghost ghost in Ghosts.Values)
        {
            if (!ghost.Motion.Moving || ghost.Entity is not { MarkedForClose: false } entity)
                continue;
            BackMovedMs[entity.EntityId] = nowMs;
            ghost.Motion.Predict(out Vector3 velocity, out _);
            if (velocity.LengthSquared() >= fast * fast)
                WatchFor(entity.EntityId).FastMs = nowMs;
        }
        // No watched ship has a place as old as that.
        foreach ((long grid, long ms) in BackMovedMs)
            if (nowMs - ms > 2 * BackWatchMs)
                BackMovedMs.Remove(grid);
    }

    private static BackWatch WatchFor(long ship)
    {
        if (!BackWatches.TryGetValue(ship, out BackWatch watch))
            BackWatches[ship] = watch = new BackWatch { Phase = m_backPhase++ };
        return watch;
    }

    /// <summary>Everything that moves along with the grid, the biggest first: the ship is known by that one.</summary>
    private static List<MyCubeGrid> BackGroup(
        MyCubeGrid grid,
        GridLinkTypeEnum link = GridLinkTypeEnum.Physical
    )
    {
        List<MyCubeGrid> group = MyCubeGridGroups.Static.GetGroups(link).GetGroupNodes(grid);
        if (group.Count == 0)
            group.Add(grid);
        group.Sort(
            (a, b) =>
                a.BlocksCount != b.BlocksCount
                    ? b.BlocksCount.CompareTo(a.BlocksCount)
                    : a.EntityId.CompareTo(b.EntityId)
        );
        return group;
    }

    /// <summary>False: nothing more to watch.</summary>
    private static bool StepPutBack(long ship, BackWatch watch, long nowMs)
    {
        if (
            nowMs - watch.FastMs > BackWatchMs
            || MyEntities.GetEntityById(ship) is not MyCubeGrid { MarkedForClose: false } grid
        )
            return false;
        watch.Way.Seen(grid.WorldMatrix.Translation, nowMs, MyGridPhysics.ShipMaxLinearVelocity());
        if (IsGhost(grid))
        {
            // Given to another node: what it did here before is old.
            if (watch.Real)
                return false;
            watch.Way.Add(grid.WorldMatrix, nowMs);
            return true;
        }
        if (grid.Physics is not { Enabled: true } physics)
            return false;
        List<MyCubeGrid> own = BackGroup(grid);
        watch.Real = true;
        float speed = physics.LinearVelocity.LengthSquared();
        float rest = ClusterConfig.GetInt("unit.restSpeedCms") / 100f;
        // Locked or docked to something that stays, or to what another node simulates: it goes back when it lets go.
        bool locked = own.Any(one =>
            one.IsStatic || IsGhost(one) || one.Physics is not { Enabled: true }
        );
        List<MyCubeGrid> parts = locked ? BackGroup(grid, GridLinkTypeEnum.Mechanical) : own;
        // A wheel that was a fast ghost of its own: the ship's biggest grid speaks for it now.
        if (parts[0] != grid)
            return false;
        if (speed > rest * rest && !locked)
            watch.Way.Add(grid.WorldMatrix, nowMs);
        if (nowMs < watch.LookMs)
            return true;
        watch.LookMs = nowMs + BackLookMs;
        if (WallPassed(parts, watch.Way) is not { } wall)
        {
            // Not all of it, as the ship may be in the middle of a wall, and nothing while it is in a ghost, which is a
            // wall once it gets real. A ship at rest adds no place, and is done once none is left.
            if (!InGhost(parts))
                watch.Way.ForgetBefore(nowMs - BackLookMs / 2);
            return watch.Way.Count > 0;
        }
        // It flew through as a ghost and is past it.
        if (!BoxOf(parts).Intersects(wall.PositionComp.WorldAABB))
            return false;
        return locked || PutBack(grid, own, wall, watch);
    }

    /// <summary>The grid that stood all the way and that a part of the ship went through on the way it came, or null.</summary>
    private static MyCubeGrid WallPassed(List<MyCubeGrid> own, WayBack way)
    {
        MatrixD now = own[0].WorldMatrix;
        MatrixD home = MatrixD.Invert(now);
        BoundingBoxD box = BoxOf(own);
        MyCubeGrid wall = null;
        bool Near(MatrixD from, MatrixD to)
        {
            BoundingBoxD leg = box.TransformFast(home * from);
            leg.Include(box.TransformFast(home * to));
            BackNear.Clear();
            MyEntities.GetTopMostEntitiesInBox(ref leg, BackNear);
            return BackNear.Any(entity => IsWall(entity, own, way.SinceMs));
        }
        bool Hits(Vector3D from, Vector3D to)
        {
            BackHits.Clear();
            MyPhysics.CastRay(from, to, BackHits, MyPhysics.CollisionLayers.NoVoxelCollisionLayer);
            foreach (MyPhysics.HitInfo hit in BackHits)
                if (
                    hit.HkHitInfo.GetHitEntity() is MyEntity entity
                    // It may have been open when the ship came by.
                    && entity is not MyDoorBase
                    && entity.Parent is not MyDoorBase
                    && entity.GetTopMostParent() is MyCubeGrid top
                    && IsWall(top, own, way.SinceMs)
                )
                {
                    wall = top;
                    return true;
                }
            return false;
        }
        List<Vector3D> parts = CellMiddles(own, home);
        int every = (parts.Count + BackParts - 1) / BackParts;
        if (every > 1)
            parts = parts.Where((_, i) => i % every == 0).ToList();
        HkShape point = new HkSphereShape(0.02f);
        try
        {
            bool Solid(Vector3D at) =>
                own.Any(one => Penetrates(point, at, Quaternion.Identity, one));
            return way.Passed(now, parts, Near, Hits, Solid) ? wall : null;
        }
        finally
        {
            point.RemoveReference();
        }
    }

    private static bool InGhost(List<MyCubeGrid> own)
    {
        BoundingBoxD box = BoxOf(own);
        BackNear.Clear();
        MyEntities.GetTopMostEntitiesInBox(ref box, BackNear);
        return BackNear.Any(entity => entity is MyCubeGrid grid && IsGhost(grid));
    }

    /// <summary>A grid simulated here that has been standing since. What moved was elsewhere when the ship came by: a ship
    /// in the hold of a carrier that brakes went through none of its walls.</summary>
    private static bool IsWall(MyEntity entity, List<MyCubeGrid> own, long sinceMs)
    {
        return entity
                is MyCubeGrid
                {
                    MarkedForClose: false,
                    IsPreview: false,
                    Physics: { Enabled: true }
                } grid
            && !(BackMovedMs.TryGetValue(grid.EntityId, out long movedMs) && movedMs >= sinceMs)
            && !own.Contains(grid)
            && !IsGhost(grid);
    }

    /// <summary>In the frame of the ship's biggest grid.</summary>
    private static List<Vector3D> CellMiddles(List<MyCubeGrid> own, MatrixD home)
    {
        List<Vector3D> middles = new();
        foreach (MyCubeGrid grid in own)
        {
            MatrixD frame = grid.WorldMatrix * home;
            foreach (MySlimBlock block in grid.GetBlocks())
                for (int x = block.Min.X; x <= block.Max.X; x++)
                for (int y = block.Min.Y; y <= block.Max.Y; y++)
                for (int z = block.Min.Z; z <= block.Max.Z; z++)
                    middles.Add(Vector3D.Transform(new Vector3D(x, y, z) * grid.GridSize, frame));
        }
        return middles;
    }

    /// <summary>The ship's blocks are in no cell of another grid after it is moved by <paramref name="by"/>.</summary>
    private static bool IsClearAt(List<MyCubeGrid> own, Vector3D by)
    {
        foreach (MyCubeGrid grid in own)
        {
            MatrixD world = grid.WorldMatrix;
            world.Translation += by;
            BoundingBoxD box = grid.PositionComp.WorldAABB.Translate(by);
            BackNear.Clear();
            MyEntities.GetTopMostEntitiesInBox(ref box, BackNear);
            foreach (MyEntity entity in BackNear)
                if (
                    entity is MyCubeGrid { MarkedForClose: false, IsPreview: false } other
                    && !own.Contains(other)
                    && UnitOverlap
                        .Test(
                            OverlapBody(grid, world),
                            OverlapBody(other, other.WorldMatrix),
                            WallTolerance,
                            cubesOnly: false
                        )
                        .Cells > 0
                )
                    return false;
        }
        return true;
    }

    private static bool PutBack(
        MyCubeGrid grid,
        List<MyCubeGrid> own,
        MyCubeGrid other,
        BackWatch watch
    )
    {
        long started = Stopwatch.GetTimestamp();
        string what = $"grid {grid.EntityId} went through a wall of grid {other.EntityId}";
        Vector3D stuck = grid.PositionComp.GetPosition();
        if (watch.Way.Find(stuck, by => IsClearAt(own, by)) is not { } by)
        {
            // It may fit the next time, as it turns.
            if (!watch.Failed)
            {
                watch.Failed = true;
                m_putBackFailed++;
                Log(
                    $"{what} and stays there for now: it does not fit at any of the {watch.Way.Count} places where it was"
                );
            }
            return true;
        }
        BoundingBoxD swept = BoxOf(own).Include(BoxOf(own).Translate(by));
        if (BodyNear(swept.GetInflated(0.5)))
            return true;
        PushSearch limits = new(
            own.Select(one => new PushSearch.Obstacle(
                CellsOf(one),
                one.PositionComp.WorldAABB,
                false
            )),
            [],
            [],
            [],
            WallTolerance
        );
        limits.Run();
        if (limits.ZoneInTheWay(ZonesNear(swept), by, 0))
        {
            m_putBackFailed++;
            Log($"{what} and stays there: a safe zone is in the way");
            return false;
        }
        MatrixD world = grid.WorldMatrix;
        world.Translation += by;
        SetVelocity(grid, Vector3.Zero);
        grid.Teleport(world);
        SetVelocity(grid, Vector3.Zero);
        m_putBack++;
        Log(
            $"{what}: put back {by.Length():F1} m on its way, where it is clear ({Us(Stopwatch.GetTimestamp() - started) / 1000:F1} ms)"
        );
        return false;
    }
}
