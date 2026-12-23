using System;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-3029: what the soft wall of a ghost (GhostGrids.Wall.cs) does with one grid simulated here, frame by frame.
/// The rule is to do no harm: it acts only on a grid that comes from outside by its own motion, and leaves every other
/// one alone.
///
/// - Outside: the wall knows a grid once it saw the two boxes apart. A ship parked in another node's hangar when the
///   two were split, and a ship that passed through the hull into a room, are not held in there.
/// - Own motion: of the closing speed only the part the grid itself brings is taken away, so a grid at rest that a ghost
///   flies into is never moved. The grid loses speed and is never given the ghost's.
/// - Put back: only a grid that went in from outside by its own motion, and has come to rest in a ghost at rest. While
///   it moves it can leave by itself.
///
/// No game types, so Test/GhostGrids checks it without the game.
/// </summary>
internal sealed class WallTrack
{
    internal enum Act
    {
        None,

        /// <summary>Give the grid <see cref="Linear"/> and <see cref="Angular"/>.</summary>
        Stop,

        /// <summary>Put the grid back to <see cref="Free"/>, at rest, if its surroundings allow it.</summary>
        PutBack,
    }

    /// <summary>One grid's motion: its pose, and the velocities about its center of mass.</summary>
    internal readonly record struct Body(
        MatrixD World,
        Vector3D Center,
        Vector3 Linear,
        Vector3 Angular
    )
    {
        internal Vector3 VelocityAt(Vector3D point) =>
            Linear + Vector3.Cross(Angular, (Vector3)(point - Center));

        internal MatrixD Ahead(double seconds)
        {
            MatrixD ahead = World;
            double rate = Angular.Length();
            if (rate > 1e-3)
            {
                ahead.Translation -= Center;
                ahead *= MatrixD.CreateFromAxisAngle((Vector3D)Angular / rate, rate * seconds);
                ahead.Translation += Center;
            }
            ahead.Translation += (Vector3D)Linear * seconds;
            return ahead;
        }

        internal bool AtRest =>
            Linear.LengthSquared() < RestSpeed * RestSpeed
            && Angular.LengthSquared() < RestSpin * RestSpin;
    }

    internal const float AheadSeconds = 2 / 60f;
    private const float RestSpeed = 0.5f;
    private const float RestSpin = 0.05f;

    /// <summary>A grid is put back after it rested inside for this long, so a pilot who turns around in there is left
    /// alone.</summary>
    internal const int RestFrames = 60;

    /// <summary>At most one put-back per grid and ghost in this time.</summary>
    internal const int PutBackFrames = 10 * 60;

    /// <summary>The most a grid can gain in a frame and still be taken for thrust or gravity, m/s and rad/s.</summary>
    private const float MostGain = 2;

    /// <summary>Where the grid stood when it was last clear of the ghost, coming from outside.</summary>
    internal MatrixD Free { get; private set; }

    internal Vector3 Linear { get; private set; }
    internal Vector3 Angular { get; private set; }

    /// <summary>The next frame to look at a grid that rests inside; it is not tested before.</summary>
    internal long NextLook { get; private set; }

    /// <summary>The grid is inside, went in from outside by its own motion, and is not put back yet.</summary>
    internal bool WentIn { get; private set; }

    private bool m_outside;
    private long m_lastFrame = long.MinValue;
    private long m_restsSince;
    private long m_putBackFrame = long.MinValue / 2;

    /// <summary>
    /// <paramref name="apart"/>: the boxes of the two do not meet. <paramref name="point"/>: a point between them or
    /// where they overlap, for what their turning does there. <paramref name="clear"/>: whether the grid at the first
    /// pose is clear of the ghost at the second. <paramref name="limit"/>: a pair faster than this passes, m/s.
    /// </summary>
    internal Act Look(
        long frame,
        bool apart,
        in Body grid,
        in Body ghost,
        Vector3D point,
        float limit,
        Func<MatrixD, MatrixD, bool> clear
    )
    {
        // What thrust, gyros and gravity add per frame: a grid that pushes on would creep in by it.
        bool followed = m_lastFrame == frame - 1;
        Vector3 gain = followed ? Capped(grid.Linear - Linear) : Vector3.Zero;
        Vector3 turnGain = followed ? Capped(grid.Angular - Angular) : Vector3.Zero;
        m_lastFrame = frame;
        Linear = grid.Linear;
        Angular = grid.Angular;

        if (apart)
        {
            Free = grid.World;
            m_outside = true;
            WentIn = false;
            return Act.None;
        }
        Body next = grid with { Linear = grid.Linear + gain, Angular = grid.Angular + turnGain };
        Vector3 own = next.VelocityAt(point);
        Vector3 relative = own - ghost.VelocityAt(point);
        float speed = relative.Length();
        float share = OwnShare(own, relative);
        if (!clear(grid.World, ghost.World))
        {
            if (m_outside)
                WentIn = share > 0.01f && share >= 0.75f * speed;
            m_outside = false;
            if (!WentIn || !grid.AtRest || !ghost.AtRest)
            {
                m_restsSince = frame;
                NextLook = frame;
                return Act.None;
            }
            NextLook = Math.Max(m_restsSince + RestFrames, m_putBackFrame + PutBackFrames);
            return frame >= NextLook ? Act.PutBack : Act.None;
        }
        // Clear, but it came through the hull or was here from the start: a hangar, or a room.
        if (!m_outside)
            return Act.None;
        Free = grid.World;
        if (
            speed >= limit
            || share <= 0.01f
            || clear(next.Ahead(AheadSeconds), ghost.Ahead(AheadSeconds))
        )
            return Act.None;
        Vector3 along = relative / speed;
        Linear = grid.Linear - along * MathHelper.Clamp(Vector3.Dot(next.Linear, along), 0, share);
        Angular = -turnGain;
        return Act.Stop;
    }

    /// <summary>The caller could not stop the grid: what it does from here on is its own.</summary>
    internal void NotStopped(in Body grid)
    {
        Linear = grid.Linear;
        Angular = grid.Angular;
    }

    /// <summary>The grid stands at <see cref="Free"/> again, at rest.</summary>
    internal void PutBackDone(long frame)
    {
        m_putBackFrame = frame;
        m_outside = true;
        WentIn = false;
        Linear = Angular = Vector3.Zero;
    }

    /// <summary>The surroundings did not allow it: asked again after another <see cref="RestFrames"/>.</summary>
    internal void PutBackRefused(long frame)
    {
        m_restsSince = frame;
        NextLook = frame + RestFrames;
    }

    /// <summary>The part of the closing speed that the grid's own velocity makes: 0 when it stands still, or flies away
    /// from a ghost that catches up; all of it when the ghost stands still.</summary>
    internal static float OwnShare(Vector3 own, Vector3 relative)
    {
        float speed = relative.Length();
        return speed < 1e-4f ? 0 : MathHelper.Clamp(Vector3.Dot(own, relative) / speed, 0, speed);
    }

    private static Vector3 Capped(Vector3 gain)
    {
        float size = gain.Length();
        return size > MostGain ? Vector3.Zero : gain;
    }
}
