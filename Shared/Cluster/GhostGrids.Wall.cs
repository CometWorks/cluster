using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Entities.Cube;
using Shared.Tools;
using VRage.Game.Entity;
using VRage.Groups;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-3029: a ghost is solid for a slow unit simulated here. A ghost has no body in Havok, so a ship flown slowly at a
/// station of another node went into it, and no takeover could start it there: it was refused for as long as it stayed
/// inside, on two nodes. With the wall the owner of the moving unit keeps it out. <see cref="WallTrack"/> decides:
///
/// - A grid that comes from outside, slower than <c>ghost.softWallMps</c> against a ghost, loses the speed it brings
///   itself in the frame before its blocks would enter the ghost's cells (<see cref="UnitOverlap"/>, 5 cm of
///   tolerance, two frames ahead). It stands at the ghost's surface until the Registry brings the two onto one node
///   (rest join, the contact rule at rest), where the takeover finds it clear and Havok lets it touch.
/// - A grid that went in too fast for that and has come to rest inside a ghost at rest is put back where it last was
///   clear, on its own track, position and turn, at most once in 10 s.
/// - A faster grid passes through, as before: that pair is the contact rule's, and the target's guard holds its
///   takeover while it is inside.
///
/// Whatever is in doubt is left alone, since it can fly out: a grid that a ghost flies into, one that was near the ghost
/// before the wall knew it (parked in another node's hangar), one held by a station or by rock, one much heavier than
/// the ghost. Doors are no wall: an open hangar door keeps its cells. A grid is put back only when nothing else is
/// attached to it, stands in it or is where it goes.
///
/// Cost: a tenth of the ghosts per frame ask the game's entity tree for the grids near them (one box query each). A
/// pair found costs a few reads per frame while its boxes are apart, and one cell test (two for a slow grid) while
/// they meet. A cell test visits the smaller grid's blocks, or the bigger grid's cells around the smaller one,
/// whichever is fewer. A grid at rest is tested once.
/// </summary>
internal static partial class GhostGrids
{
    private sealed class WallPair
    {
        public readonly WallTrack Track = new();

        /// <summary>The grid was looked at while it stood still against the ghost, and neither has moved since.</summary>
        public bool Settled;
        public long SeenFrame;
    }

    /// <summary>What the cells of a grid and a ghost may share and still be clear, meters: under the guard's
    /// <c>flip.overlapToleranceCm</c>, so a unit the wall stopped passes the guard.</summary>
    private const float WallTolerance = 0.05f;
    private const int WallScanFrames = 10;

    /// <summary>A grid this many times heavier than the ghost would push it aside and not stop at it.</summary>
    private const float WallMassRatio = 2;

    /// <summary>The farthest a grid is put back, meters.</summary>
    private const double WallPutBackMeters = 200;

    /// <summary>A pair no scan found near for this long is forgotten: longer than a refused takeover takes to come
    /// back, so the unit still has its clear pose then.</summary>
    private const int WallKeepFrames = 15 * 60;

    private static readonly Dictionary<(long Grid, long Ghost), WallPair> WallTracks = new();
    private static readonly List<MyEntity> WallNear = new();
    private static readonly List<(long, long)> WallGone = new();
    private static LogGate m_wallGate = new(2000);
    private static LogGate m_putBackGate = new(2000);
    private static long m_wallStops;
    private static long m_wallEjects;
    private static long m_wallTests;
    private static long m_wallTicks;

    private static object WallStatus(bool reset)
    {
        object status = new
        {
            pairs = WallTracks.Count,
            stops = Interlocked.Read(ref m_wallStops),
            ejects = Interlocked.Read(ref m_wallEjects),
            tests = Interlocked.Read(ref m_wallTests),
            us = Us(Interlocked.Read(ref m_wallTicks)),
        };
        if (reset)
        {
            Interlocked.Exchange(ref m_wallStops, 0);
            Interlocked.Exchange(ref m_wallEjects, 0);
            Interlocked.Exchange(ref m_wallTests, 0);
            Interlocked.Exchange(ref m_wallTicks, 0);
        }
        return status;
    }

    /// <summary>Game thread, every frame.</summary>
    private static void TickWall()
    {
        float limit = ClusterConfig.GetInt("ghost.softWallMps");
        if (limit <= 0 || Ghosts.Count == 0)
        {
            WallTracks.Clear();
            return;
        }
        long started = Stopwatch.GetTimestamp();
        float fastest = MyGridPhysics.ShipMaxLinearVelocity();
        foreach (Ghost ghost in Ghosts.Values)
        {
            if (
                (m_frame + ghost.Phase) % WallScanFrames != 0
                || ghost.Entity is not { MarkedForClose: false } entity
            )
                continue;
            // Far enough for a grid at full speed to be found before it arrives.
            BoundingBoxD reach = entity.PositionComp.WorldAABB.GetInflated(
                (fastest + ghost.MaxSpeed) * (WallScanFrames / 60f + WallTrack.AheadSeconds) + 2
            );
            WallNear.Clear();
            MyEntities.GetTopMostEntitiesInBox(ref reach, WallNear);
            foreach (MyEntity near in WallNear)
            {
                if (
                    near is not MyCubeGrid grid
                    || grid.IsStatic
                    || grid.MarkedForClose
                    || grid.Physics is not { Enabled: true }
                    || IsGhost(grid)
                )
                    continue;
                (long, long) key = (grid.EntityId, ghost.SourceGrid);
                if (!WallTracks.TryGetValue(key, out WallPair pair))
                    WallTracks[key] = pair = new WallPair();
                pair.SeenFrame = m_frame;
            }
        }
        WallGone.Clear();
        foreach (((long Grid, long Ghost) key, WallPair pair) in WallTracks)
            if (m_frame - pair.SeenFrame > WallKeepFrames)
                WallGone.Add(key);
            else if (
                Ghosts.TryGetValue(key.Ghost, out Ghost ghost)
                && ghost.Entity is { MarkedForClose: false } entity
                && MyEntities.GetEntityById(key.Grid)
                    is MyCubeGrid { MarkedForClose: false, IsStatic: false } grid
                && grid.Physics is { Enabled: true }
                && !IsGhost(grid)
            )
                WallStep(pair, grid, ghost, entity, limit);
        foreach ((long, long) key in WallGone)
            WallTracks.Remove(key);
        Interlocked.Add(ref m_wallTicks, Stopwatch.GetTimestamp() - started);
    }

    private static void WallStep(
        WallPair pair,
        MyCubeGrid grid,
        Ghost ghost,
        MyCubeGrid entity,
        float limit
    )
    {
        WallTrack track = pair.Track;
        MatrixD ghostWorld = entity.WorldMatrix;
        Vector3 ghostLinear = Vector3.Zero;
        Vector3 ghostAngular = Vector3.Zero;
        Motion motion = ghost.Motion;
        if (motion.Moving)
            motion.Predict(out ghostLinear, out ghostAngular);
        // The body of a ghost is out of the Havok world and its position there is not kept: the record has the center.
        WallTrack.Body ghostBody = new(
            ghostWorld,
            Vector3D.Transform((Vector3D)motion.Pose.ComLocal, ghostWorld),
            ghostLinear,
            ghostAngular
        );
        MyGridPhysics physics = grid.Physics;
        WallTrack.Body body = new(
            grid.WorldMatrix,
            physics.CenterOfMassWorld,
            physics.LinearVelocity,
            physics.AngularVelocity
        );
        // Nothing changes for a grid at rest against the ghost once it was looked at there.
        bool still =
            (body.Linear - ghostLinear).LengthSquared() < 1e-4f
            && body.Angular.LengthSquared() < 1e-6f
            && ghostAngular.LengthSquared() < 1e-6f;
        if (still && (track.WentIn ? m_frame < track.NextLook : pair.Settled))
            return;
        pair.Settled = still;

        UnitOverlap.Body ghostCells = null;
        bool Clear(MatrixD at, MatrixD ghostAt)
        {
            Interlocked.Increment(ref m_wallTests);
            ghostCells ??= WallBody(entity);
            ghostCells.World = ghostAt;
            return UnitOverlap
                    .Test(OverlapBody(grid, at), ghostCells, WallTolerance, cubesOnly: false)
                    .Cells == 0;
        }

        BoundingBoxD box = grid.PositionComp.WorldAABB;
        BoundingBoxD ghostBox = entity.PositionComp.WorldAABB;
        // The middle of what the boxes share, or of the gap between them.
        Vector3D point =
            (Vector3D.Max(box.Min, ghostBox.Min) + Vector3D.Min(box.Max, ghostBox.Max)) / 2;
        float speed = (body.VelocityAt(point) - ghostBody.VelocityAt(point)).Length();
        bool apart = !ghostBox.GetInflated(speed * WallTrack.AheadSeconds + 0.5).Intersects(box);
        switch (track.Look(m_frame, apart, body, ghostBody, point, limit, Clear))
        {
            case WallTrack.Act.Stop when WallCanStop(grid, entity):
                SetVelocity(grid, track.Linear, track.Angular);
                Interlocked.Increment(ref m_wallStops);
                if (m_wallGate.Pass(Environment.TickCount64, out int unlogged))
                    Log(
                        "grid "
                            + grid.EntityId
                            + " stopped at ghost "
                            + ghost.SourceGrid
                            + ", it came at "
                            + speed.ToString("F1", CultureInfo.InvariantCulture)
                            + " m/s"
                            + (unlogged > 0 ? " (" + unlogged + " lines like this not logged)" : "")
                    );
                break;
            case WallTrack.Act.Stop:
                track.NotStopped(body);
                break;
            case WallTrack.Act.PutBack:
                double meters = Vector3D.Distance(body.World.Translation, track.Free.Translation);
                string refused = WallCanStop(grid, entity)
                    ? WallPutBackRefusal(grid, entity, track.Free, meters)
                    : "held or too heavy";
                if (refused == null && !Clear(track.Free, ghostWorld))
                    refused = "not clear of the ghost there any more";
                if (refused == null)
                {
                    // Teleport moves the grid and wakes it, and keeps its turn.
                    grid.Teleport(track.Free);
                    MatrixD free = track.Free;
                    grid.PositionComp.SetWorldMatrix(ref free);
                    SetVelocity(grid, Vector3.Zero, Vector3.Zero);
                    track.PutBackDone(m_frame);
                    Interlocked.Increment(ref m_wallEjects);
                }
                else
                    track.PutBackRefused(m_frame);
                if (m_putBackGate.Pass(Environment.TickCount64, out int skipped))
                    Log(
                        "grid "
                            + grid.EntityId
                            + " rests inside ghost "
                            + ghost.SourceGrid
                            + ": "
                            + (
                                refused == null
                                    ? "put back where it last was clear of it, "
                                    : "left there (" + refused + "), it last was clear of it "
                            )
                            + meters.ToString("F1", CultureInfo.InvariantCulture)
                            + " m away"
                            + (skipped > 0 ? " (" + skipped + " lines like this not logged)" : "")
                    );
                break;
        }
    }

    /// <summary>The ghost's cells without its doors: an open hangar door keeps its cells, and a ship may be on its way
    /// through.</summary>
    private static UnitOverlap.Body WallBody(MyCubeGrid ghost) =>
        new()
        {
            CellSize = ghost.GridSize,
            Min = ghost.Min,
            Max = ghost.Max,
            Count = ghost.BlocksCount,
            Blocks = ghost
                .GetBlocks()
                .Where(block => block.FatBlock is not MyDoorBase)
                .Select(block => (block.Min, block.Max, false)),
            At = cell =>
                ghost.GetCubeBlock(cell) is { FatBlock: not MyDoorBase }
                    ? UnitOverlap.Block
                    : UnitOverlap.Empty,
        };

    /// <summary>Not for a grid held by a station or by rock (the game's own rule for a jump), whose joints would take
    /// the force, nor for one much heavier than the ghost.</summary>
    private static bool WallCanStop(MyCubeGrid grid, MyCubeGrid ghost)
    {
        if (!grid.CanBeTeleported(null, out _))
            return false;
        if (ghost.IsStatic)
            return true;
        float mass = 0;
        foreach (
            MyGroups<MyCubeGrid, MyGridPhysicalGroupData>.Node node in MyCubeGridGroups
                .Static.Physical.GetGroup(grid)
                .Nodes
        )
            mass += node.NodeData.Physics?.Mass ?? 0;
        return mass <= WallMassRatio * (ghost.Physics?.Mass ?? 0);
    }

    /// <summary>Why a grid is not put back to <paramref name="free"/>, or null. A put-back moves one grid and what is
    /// attached to it: nothing may be left behind in the air, or be in the way.</summary>
    private static string WallPutBackRefusal(
        MyCubeGrid grid,
        MyCubeGrid ghost,
        MatrixD free,
        double meters
    )
    {
        if (MyCubeGridGroups.Static.Physical.GetGroup(grid).Nodes.Count > 1)
            return "other grids are attached to it";
        if (meters > WallPutBackMeters)
            return "too far";
        foreach (
            BoundingBoxD box in new[]
            {
                grid.PositionComp.WorldAABB,
                ((BoundingBoxD)grid.PositionComp.LocalAABB).TransformFast(free),
            }
        )
        {
            BoundingBoxD searched = box;
            WallNear.Clear();
            MyEntities.GetTopMostEntitiesInBox(ref searched, WallNear);
            foreach (MyEntity near in WallNear)
                if (
                    near != grid
                    && near != ghost
                    && near is MyCubeGrid or MyCharacter or MyFloatingObject or MyInventoryBagEntity
                )
                    return near.GetType().Name + " " + near.EntityId + " is in its way or in it";
        }
        return null;
    }

    /// <summary>The grid and everything attached to it move with <paramref name="linear"/> and turn with
    /// <paramref name="angular"/>.</summary>
    private static void SetVelocity(MyCubeGrid grid, Vector3 linear, Vector3 angular)
    {
        foreach (
            MyGroups<MyCubeGrid, MyGridPhysicalGroupData>.Node node in MyCubeGridGroups
                .Static.Physical.GetGroup(grid)
                .Nodes
        )
            if (node.NodeData is { IsStatic: false, Physics: { Enabled: true } physics })
            {
                physics.LinearVelocity = linear;
                physics.AngularVelocity = angular;
            }
    }
}
