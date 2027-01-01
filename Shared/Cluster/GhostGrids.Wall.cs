using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Shared.Tools;
using VRage.Game.Entity;
using VRage.Groups;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-3029, off by default (<c>ghost.softWallMps</c> = 0, nothing of this runs then): a ghost is solid for a slow unit
/// simulated here. A ghost has no body in Havok, so a ship flown slowly at a
/// station of another node went into it, and no takeover could start it there: it was refused for as long as it stayed
/// inside, on two nodes. With the wall the owner of the moving unit keeps it out:
///
/// - A grid moving slower than <c>ghost.softWallMps</c> against a ghost is stopped (the ghost's velocity, no spin) in
///   the frame before its blocks would enter the ghost's cells (<see cref="UnitOverlap"/>, 5 cm of tolerance, two frames
///   ahead). It stands at the ghost's surface until the Registry brings the two onto one node (rest join, the contact
///   rule at rest), where the takeover finds it clear and Havok lets it touch.
/// - A grid found inside a ghost and slower than that, after it entered fast or was resumed from a refused takeover,
///   is put back where it last was clear of the ghost, on its own track, with the ghost's velocity. A grid that this
///   node never saw clear of the ghost (parked there before the two were split) is left where it is.
/// - A faster grid passes through, as before: that pair is the contact rule's, and the target's guard holds its
///   takeover while it is inside.
///
/// Cost: a tenth of the ghosts per frame ask the game's entity tree for the grids near them (one box query each). A
/// pair found costs a few reads per frame while its boxes are apart, and one cell test (two for a slow grid) while
/// they meet. A cell test visits the smaller grid's blocks, or the bigger grid's cells around the smaller one,
/// whichever is fewer. A grid at rest is tested once.
/// </summary>
internal static partial class GhostGrids
{
    private sealed class WallTrack
    {
        /// <summary>The grid's pose in the ghost's frame when it was last clear of the ghost.</summary>
        public MatrixD Free;
        public bool HasFree;

        /// <summary>Found inside with no clear pose known: said once.</summary>
        public bool Inside;

        /// <summary>The grid was looked at while it stood still against the ghost, and has not moved since.</summary>
        public bool Settled;
        public long SeenFrame;
    }

    /// <summary>What the cells of a grid and a ghost may share and still be clear, meters: under the guard's
    /// <c>flip.overlapToleranceCm</c>, so a unit the wall stopped passes the guard.</summary>
    private const float WallTolerance = 0.05f;
    private const int WallScanFrames = 10;
    private const float WallAheadSeconds = 2 / 60f;

    /// <summary>A pair no scan found near for this long is forgotten: longer than a refused takeover takes to come
    /// back, so the unit still has its clear pose then.</summary>
    private const int WallKeepFrames = 15 * 60;

    private static readonly Dictionary<(long Grid, long Ghost), WallTrack> WallTracks = new();
    private static readonly List<MyEntity> WallNear = new();
    private static readonly List<(long, long)> WallGone = new();
    private static LogGate m_wallGate = new(2000);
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
                (fastest + ghost.MaxSpeed) * (WallScanFrames / 60f + WallAheadSeconds) + 2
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
                if (!WallTracks.TryGetValue(key, out WallTrack track))
                    WallTracks[key] = track = new WallTrack();
                track.SeenFrame = m_frame;
            }
        }
        WallGone.Clear();
        foreach (((long Grid, long Ghost) key, WallTrack track) in WallTracks)
            if (m_frame - track.SeenFrame > WallKeepFrames)
                WallGone.Add(key);
            else if (
                Ghosts.TryGetValue(key.Ghost, out Ghost ghost)
                && ghost.Entity is { MarkedForClose: false } entity
                && MyEntities.GetEntityById(key.Grid)
                    is MyCubeGrid { MarkedForClose: false, IsStatic: false } grid
                && grid.Physics is { Enabled: true }
                && !IsGhost(grid)
            )
                try
                {
                    WallStep(track, grid, ghost, entity, limit);
                }
                catch (Exception exception)
                {
                    Failed("soft wall of grid", key.Grid, exception);
                }
        foreach ((long, long) key in WallGone)
            WallTracks.Remove(key);
        Interlocked.Add(ref m_wallTicks, Stopwatch.GetTimestamp() - started);
    }

    private static void WallStep(
        WallTrack track,
        MyCubeGrid grid,
        Ghost ghost,
        MyCubeGrid entity,
        float limit
    )
    {
        Vector3 ghostVelocity = Vector3.Zero;
        Motion motion = ghost.Motion;
        if (motion.Moving)
            motion.Predict(out ghostVelocity, out _);
        Vector3 relative = grid.Physics.LinearVelocity - ghostVelocity;
        float speed = relative.Length();
        Vector3 spin = grid.Physics.AngularVelocity;
        bool still = speed < 0.01f && spin.LengthSquared() < 1e-6f;
        // Nothing changes for a grid at rest against the ghost once it was looked at there.
        if (still && track.Settled)
            return;
        track.Settled = still;
        MatrixD world = grid.WorldMatrix;
        MatrixD ghostWorld = entity.WorldMatrix;
        UnitOverlap.Body ghostBody = null;
        bool Clear(MatrixD at)
        {
            Interlocked.Increment(ref m_wallTests);
            return UnitOverlap
                    .Test(
                        OverlapBody(grid, at),
                        ghostBody ??= OverlapBody(entity, ghostWorld),
                        WallTolerance,
                        cubesOnly: false
                    )
                    .Cells == 0;
        }
        bool apart = !entity
            .PositionComp.WorldAABB.GetInflated(speed * WallAheadSeconds + 0.5)
            .Intersects(grid.PositionComp.WorldAABB);
        if (!apart && !Clear(world))
        {
            // A fast grid passes through: the contact rule's pair.
            if (speed >= limit)
                return;
            if (!track.HasFree)
            {
                if (!track.Inside)
                    Log(
                        "grid "
                            + grid.EntityId
                            + " is inside ghost "
                            + ghost.SourceGrid
                            + " and was never seen clear of it here: left where it is"
                    );
                track.Inside = true;
                return;
            }
            grid.Teleport(track.Free * ghostWorld);
            SetVelocity(grid, ghostVelocity);
            // Still inside there: the ghost's blocks changed, and the pose is no use.
            track.HasFree = Clear(grid.WorldMatrix);
            track.Settled = false;
            Interlocked.Increment(ref m_wallEjects);
            Log(
                "grid "
                    + grid.EntityId
                    + " was inside ghost "
                    + ghost.SourceGrid
                    + " at "
                    + speed.ToString("F1", CultureInfo.InvariantCulture)
                    + " m/s: put back where it last was clear of it, "
                    + Vector3D
                        .Distance(world.Translation, grid.WorldMatrix.Translation)
                        .ToString("F1", CultureInfo.InvariantCulture)
                    + " m away"
                    + (track.HasFree ? "" : " (not clear there either)")
            );
            return;
        }
        track.Free = world * MatrixD.Invert(ghostWorld);
        track.HasFree = true;
        track.Inside = false;
        if (apart || still || speed >= limit)
            return;
        // Where the grid will be two frames on, against the ghost.
        MatrixD ahead = world;
        if (spin.LengthSquared() > 1e-6f)
        {
            Vector3D center = grid.Physics.CenterOfMassWorld;
            ahead.Translation -= center;
            ahead *= MatrixD.CreateFromAxisAngle(
                Vector3D.Normalize(spin),
                spin.Length() * WallAheadSeconds
            );
            ahead.Translation += center;
        }
        ahead.Translation += (Vector3D)relative * WallAheadSeconds;
        if (Clear(ahead))
            return;
        SetVelocity(grid, ghostVelocity);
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
    }

    /// <summary>The grid and everything attached to it move with <paramref name="velocity"/> and do not turn.</summary>
    private static void SetVelocity(MyCubeGrid grid, Vector3 velocity)
    {
        MyGroups<MyCubeGrid, MyGridPhysicalGroupData>.Group group =
            MyCubeGridGroups.Static.Physical.GetGroup(grid);
        if (group == null)
        {
            grid.Physics.LinearVelocity = velocity;
            grid.Physics.AngularVelocity = Vector3.Zero;
            return;
        }
        foreach (MyGroups<MyCubeGrid, MyGridPhysicalGroupData>.Node node in group.Nodes)
            if (node.NodeData is { IsStatic: false, Physics: { Enabled: true } physics })
            {
                physics.LinearVelocity = velocity;
                physics.AngularVelocity = Vector3.Zero;
            }
    }
}
