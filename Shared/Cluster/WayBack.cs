using System;
using System.Collections.Generic;
using System.Linq;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-3526: the last places of a fast ship, and the place it goes back to when a part of it went through a wall
/// (GhostGrids.PutBack.cs).
///
/// That place is as near to the ship as it can be: from a place in front of the wall where it is clear of every grid,
/// straight toward where it is now, up to the last step that is still clear. The walk begins at the clear end, so nothing
/// lies between a place the ship has been at and the one it gets: it can't come out on the other side of a wall. When it
/// does not fit at the newest place the way it is turned now, the one before is tried.
///
/// No game types, so Test/GhostGrids checks it without the game.
/// </summary>
internal sealed class WayBack
{
    internal const double Step = 0.25;

    /// <summary>Two seconds of them, at ten a second.</summary>
    private const int Kept = 20;

    /// <summary>Places closer together than this are one.</summary>
    private const double Apart = 1;

    private readonly List<(MatrixD At, long Ms)> m_places = new();
    private (Vector3D At, long Ms)? m_last;

    internal int Count => m_places.Count;

    internal void Add(MatrixD place, long nowMs)
    {
        if (
            m_places.Count > 1
            && Vector3D.DistanceSquared(m_places[^2].At.Translation, place.Translation)
                < Apart * Apart
        )
            m_places.RemoveAt(m_places.Count - 1);
        m_places.Add((place, nowMs));
        if (m_places.Count > Kept)
            m_places.RemoveAt(0);
    }

    /// <summary>When the ship was at the oldest place.</summary>
    internal long SinceMs => m_places.Count > 0 ? m_places[0].Ms : long.MaxValue;

    /// <summary>
    /// To be told where the ship is at every look. It forgets the places of a ship that is farther from the last look than
    /// it can fly: it jumped, or something else moved it in one step. It went through nothing in between.
    /// </summary>
    internal void Seen(Vector3D at, long nowMs, double fastestMps)
    {
        if (m_last is { } last)
        {
            // Frames that catch up come faster than the clock, hence the least time and the half on top.
            double seconds = Math.Max(nowMs - last.Ms, 100) / 1000.0;
            if (Vector3D.Distance(last.At, at) > 1.5 * fastestMps * seconds)
                m_places.Clear();
        }
        m_last = (at, nowMs);
    }

    internal void ForgetBefore(long ms) => m_places.RemoveAll(place => place.Ms < ms);

    /// <summary>
    /// Whether a wall is between a part of the ship and where that part was before. The places behind the wall are
    /// forgotten then.
    ///
    /// A part that dips into a wall in a crash, or goes around its edge, is not behind it: the way of each part is followed
    /// from the oldest place to the next, as long as the line there doesn't go all the way through a wall. A place that
    /// can't be seen is left out. The part went through a wall when it is at such a place now.
    /// </summary>
    /// <param name="parts">In the frame of the ship.</param>
    /// <param name="near">Whether anything is near the ship on the leg between two places: no part is looked at if not.</param>
    /// <param name="hits">Whether a ray meets a wall. One that starts inside of it does not.</param>
    /// <param name="solid">Whether the ship has a body at that part. The corner of a wheel's cell is empty, and can be
    /// through a window that the wheel only touches. Asked for a part behind a wall only.</param>
    internal bool Passed(
        MatrixD now,
        IReadOnlyList<Vector3D> parts,
        Func<MatrixD, MatrixD, bool> near,
        Func<Vector3D, Vector3D, bool> hits,
        Func<Vector3D, bool> solid
    )
    {
        int count = m_places.Count;
        MatrixD Place(int i) => i < count ? m_places[i].At : now;
        int[] legs = Enumerable.Range(0, count).Where(i => near(Place(i), Place(i + 1))).ToArray();
        if (legs.Length == 0)
            return false;
        Vector3D[] way = new Vector3D[count + 1];
        foreach (Vector3D part in parts)
        {
            for (int i = 0; i <= count; i++)
                way[i] = Vector3D.Transform(part, Place(i));
            if (!legs.Any(i => hits(way[i], way[i + 1])))
                continue;
            int seen = 0;
            for (int i = 1; i <= count; i++)
                if (!hits(way[seen], way[i]) || !hits(way[i], way[seen]))
                    seen = i;
            if (seen == count || !solid(way[count]))
                continue;
            m_places.RemoveRange(seen + 1, count - seen - 1);
            return true;
        }
        return false;
    }

    /// <summary>How far to move the ship that is at <paramref name="now"/>, or null when there is no place.
    /// <paramref name="clear"/> tells whether it is clear of every grid after such a move.</summary>
    internal Vector3D? Find(Vector3D now, Func<Vector3D, bool> clear)
    {
        for (int i = m_places.Count - 1; i >= 0; i--)
        {
            Vector3D from = m_places[i].At.Translation - now;
            if (!clear(from))
                continue;
            double length = from.Length();
            Vector3D on = -from / Math.Max(length, Step);
            Vector3D best = from;
            for (double gone = Step; gone < length; gone += Step)
            {
                Vector3D next = from + on * gone;
                if (!clear(next))
                    break;
                best = next;
            }
            return best;
        }
        return null;
    }
}
