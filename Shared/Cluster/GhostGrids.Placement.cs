using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Game.Entities;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-2881: what placement needs to know of a unit this node simulates: where it is and whether a player sits in it.
/// Measured on the game thread once a second; the heartbeat reports it (<see cref="UnitService.Reports"/>). SE-2899:
/// and whether it is fast (T-0292, <see cref="FastMotionTracker"/>:
/// displacement between the once-a-second samples, over fast.enterMps): a player in a fast unit wakes no other unit.
/// </summary>
internal static partial class GhostGrids
{
    internal readonly record struct UnitPlace(
        double X,
        double Y,
        double Z,
        double Radius,
        bool Aboard,
        bool Fast,
        double Speed,
        double LoadUs,
        double[] Box,
        double[][] GridBoxes,
        bool AtRest,
        bool Static,
        string BlockedBy = null,
        long KeepWith = 0
    );

    /// <summary>SE-2943: what placement needs to keep units that rest on each other on one node: the unit's world box
    /// [minX, minY, minZ, maxX, maxY, maxZ] (the union of its grids' WorldAABB), each grid's box the same way (two units
    /// rest on each other when a grid box of one is near a grid box of the other, as in RestJoin; the union is only the
    /// first filter), whether every grid is at rest (<see cref="GridAtRest"/>, RestJoin's test) and whether any grid is
    /// static.</summary>
    internal readonly record struct UnitRest(
        double[] Box,
        double[][] GridBoxes,
        bool AtRest,
        bool Static
    );

    // Centimeters are plenty against a join gap of meters, and keep the heartbeat short.
    private static double[] Corners(BoundingBoxD box) =>
        new[] { box.Min.X, box.Min.Y, box.Min.Z, box.Max.X, box.Max.Y, box.Max.Z }
            .Select(v => Math.Round(v, 2))
            .ToArray();

    /// <summary>Game thread: <see cref="UnitRest"/> of <paramref name="grids"/>, none of them closed; null for none.</summary>
    internal static UnitRest? RestOf(List<MyCubeGrid> grids)
    {
        if (grids.Count == 0)
            return null;
        double restSpeed = ClusterConfig.GetInt("unit.restSpeedCms") / 100.0;
        BoundingBoxD box = grids[0].PositionComp.WorldAABB;
        for (int i = 1; i < grids.Count; i++)
            box.Include(grids[i].PositionComp.WorldAABB);
        return new UnitRest(
            Corners(box),
            grids.Select(grid => Corners(grid.PositionComp.WorldAABB)).ToArray(),
            grids.All(grid => GridAtRest(grid, restSpeed)),
            grids.Any(grid => grid.IsStatic)
        );
    }

    /// <summary>SE-2939: a grid at rest for <see cref="RestJoin"/> and placement: static, without physics, or moving
    /// slower than <paramref name="restSpeed"/> m/s with nearly no spin.</summary>
    internal static bool GridAtRest(MyCubeGrid grid, double restSpeed) =>
        grid.Physics is not { } physics
        || grid.IsStatic
        || physics.LinearVelocity.Length() < restSpeed && physics.AngularVelocity.Length() < 0.05;

    private static readonly ConcurrentDictionary<long, UnitPlace> Places = new();
    private static long m_nextPlaceMs;
    private static readonly FastMotionTracker UnitMotion = new FastMotionTracker();

    /// <summary>SE-2917: a unit's measured sim load, us/s: the per-grid cost (game-thread update time and physics
    /// share, ~10 s EMA, MemberCosts) summed over its grids. 0 before the first sample.</summary>
    private static double UnitLoadUs(long unit)
    {
        if (AppDomain.CurrentDomain.GetData(NodeLoad.GridCostSlot) is not Func<long, double> cost)
            return 0;
        double sum = 0;
        foreach (MyCubeGrid grid in UnitGrids(unit))
            sum += Math.Max(0, cost(grid.EntityId));
        return sum;
    }

    /// <summary>SE-2945: why a plugin keeps this unit loaded (PluginSdk <c>RegisterOfflineBlocker</c>), as
    /// "plugin/reason" of the first grid a blocker claims, or null. Placement keeps a blocked unit loaded: no idle unload,
    /// no spread or region move. A nearby player, a drain or a shutdown still moves it.</summary>
    private static string UnitBlocker(long unit)
    {
        foreach (MyCubeGrid grid in UnitGrids(unit))
            if (PluginOfflineService.Blocker(grid.EntityId) is { } reason)
                return reason;
        return null;
    }

    /// <summary>SE-3060: the AppDomain slot in which a plugin declares which grids belong together, a
    /// <c>Func&lt;long, long&gt;</c>: for a grid's id the id of a grid on whose node it has to be, 0 for none. Called on
    /// the game thread once a second for each grid simulated here. The other grid need not be on this node.</summary>
    internal const string KeepWithSlot = "CometWorks.Cluster.KeepWith.v1";

    private static bool m_keepWithFailed;

    /// <summary>The grid that <paramref name="unit"/> belongs with: the plugin's answer for the first of its grids that
    /// has one outside the unit.</summary>
    private static long KeepWithOf(long unit)
    {
        if (AppDomain.CurrentDomain.GetData(KeepWithSlot) is not Func<long, long> declared)
            return 0;
        try
        {
            foreach (MyCubeGrid grid in UnitGrids(unit))
                if (
                    declared(grid.EntityId) is not 0 and var other
                    && UnitService.UnitOf(other) != unit
                )
                    return other;
            m_keepWithFailed = false;
        }
        catch (Exception error)
        {
            if (!m_keepWithFailed)
                Console.WriteLine("[ClusterPlugin] " + KeepWithSlot + " threw: " + error);
            m_keepWithFailed = true;
        }
        return 0;
    }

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
        Dictionary<long, BoundingSphereD> spheres = new Dictionary<long, BoundingSphereD>();
        foreach ((long unit, long _) in UnitService.Owned())
        {
            List<MyCubeGrid> grids = UnitGrids(unit);
            if (grids.Count == 0)
                continue;
            BoundingSphereD sphere = grids[0].PositionComp.WorldVolume;
            for (int i = 1; i < grids.Count; i++)
                sphere = sphere.Include(grids[i].PositionComp.WorldVolume);
            spheres[unit] = sphere;
        }
        // The unit's first grid, not the sphere's center: a grid joining or leaving moves the center, not the grid.
        UnitMotion.Sample(
            spheres.Keys.Select(unit => new KeyValuePair<long, Vector3D>(
                unit,
                UnitGrids(unit)[0].PositionComp.GetPosition()
            )),
            nowMs / 1000.0
        );
        foreach ((long unit, BoundingSphereD sphere) in spheres)
        {
            UnitRest rest = RestOf(UnitGrids(unit)) ?? default;
            Places[unit] = new UnitPlace(
                sphere.Center.X,
                sphere.Center.Y,
                sphere.Center.Z,
                sphere.Radius,
                Aboard(unit),
                UnitMotion.IsFast(unit),
                UnitMotion.SpeedOf(unit),
                UnitLoadUs(unit),
                rest.Box,
                rest.GridBoxes,
                rest.AtRest,
                rest.Static,
                UnitBlocker(unit),
                KeepWithOf(unit)
            );
            simulated.Add(unit);
        }
        foreach (long unit in Places.Keys)
            if (!simulated.Contains(unit))
                Places.TryRemove(unit, out _);
    }
}
