using System.Collections.Concurrent;
using System.Collections.Generic;
using Sandbox.Game.Entities;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-2881: what placement needs to know of a unit this node simulates: where it is and whether a player sits in it.
/// Measured on the game thread once a second; the heartbeat reports it (<see cref="UnitService.Reports"/>).
/// </summary>
internal static partial class GhostGrids
{
    internal readonly record struct UnitPlace(
        double X,
        double Y,
        double Z,
        double Radius,
        bool Aboard
    );

    private static readonly ConcurrentDictionary<long, UnitPlace> Places = new();
    private static long m_nextPlaceMs;

    /// <summary>Any thread: the last measured place of a unit simulated here.</summary>
    internal static UnitPlace? PlaceOf(long unit) =>
        Places.TryGetValue(unit, out UnitPlace place) ? place : null;

    /// <summary>Game thread, from <see cref="TickFlips"/>.</summary>
    private static void TickPlaces(long nowMs)
    {
        if (nowMs < m_nextPlaceMs)
            return;
        m_nextPlaceMs = nowMs + 1000;
        HashSet<long> simulated = new HashSet<long>();
        foreach ((long unit, long _) in UnitService.Owned())
        {
            List<MyCubeGrid> grids = UnitGrids(unit);
            if (grids.Count == 0)
                continue;
            BoundingSphereD sphere = grids[0].PositionComp.WorldVolume;
            for (int i = 1; i < grids.Count; i++)
                sphere = sphere.Include(grids[i].PositionComp.WorldVolume);
            Places[unit] = new UnitPlace(
                sphere.Center.X,
                sphere.Center.Y,
                sphere.Center.Z,
                sphere.Radius,
                Aboard(unit)
            );
            simulated.Add(unit);
        }
        foreach (long unit in Places.Keys)
            if (!simulated.Contains(unit))
                Places.TryRemove(unit, out _);
    }
}
