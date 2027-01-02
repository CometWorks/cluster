using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Definitions;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.GameSystems;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using SpaceEngineers.Game.Entities.Blocks;
using VRage.Game;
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
        bool? StayHome = null,
        bool BagsTold = false,
        UnitKeep Keep = null
    );

    /// <summary>SE-2943: what placement needs to keep units that rest on each other on one node: the unit's world box
    /// [minX, minY, minZ, maxX, maxY, maxZ] (the union of its grids' WorldAABB), each grid's box the same way (two units
    /// rest on each other when a grid box of one is near a grid box of the other, as in RestJoin; the union is only the
    /// first filter), whether every grid is at rest or loose (<see cref="GridAtRest"/>,
    /// <see cref="GridLoose"/>, RestJoin's test) and whether any grid is static.</summary>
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
            grids.All(grid => GridAtRest(grid, restSpeed) || GridLoose(grid)),
            grids.Any(grid => grid.IsStatic)
        );
    }

    /// <summary>SE-2939: a grid at rest for <see cref="RestJoin"/> and placement: static, without physics, or moving
    /// slower than <paramref name="restSpeed"/> m/s with nearly no spin.</summary>
    internal static bool GridAtRest(MyCubeGrid grid, double restSpeed) =>
        grid.Physics is not { } physics
        || grid.IsStatic
        || physics.LinearVelocity.Length() < restSpeed && physics.AngularVelocity.Length() < 0.05;

    /// <summary>DIS-0296: a grid that only the grids around it hold up: in natural gravity, slower than
    /// <c>unit.looseMps</c>, with no working thruster or wheel suspension and nobody steering it, like a piece tumbling in a
    /// grinder pit. It counts as at rest for <see cref="RestJoin"/> and placement. As a unit of its own it changed nodes or loaded
    /// apart from the base, and fell through the base until both were on one node.</summary>
    private static bool GridLoose(MyCubeGrid grid) =>
        UnitRegroupPlanner.Loose(
            grid.Physics?.LinearVelocity.Length() ?? 0,
            ClusterConfig.GetInt("unit.looseMps"),
            MyGravityProviderSystem
                .CalculateNaturalGravityInPoint(grid.PositionComp.GetPosition())
                .Length(),
            () =>
                grid.GridSystems?.ControlSystem?.IsControlled == true
                || grid.GetFatBlocks<MyThrust>().Any(thrust => thrust.IsWorking)
                || grid.GetFatBlocks<MyMotorSuspension>().Any(wheel => wheel.IsWorking)
        );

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

    /// <summary>SE-3063: the AppDomain slot in which a plugin declares which grids stay in the home region, a
    /// <c>Func&lt;long, bool&gt;</c> of a grid's id. Called on the game thread once a second for each grid simulated here.
    /// </summary>
    internal const string StayHomeSlot = "CometWorks.Cluster.StayHome.v1";

    private static bool m_stayHomeFailed;

    /// <summary>Whether a grid of <paramref name="unit"/> stays home; null when no plugin says, which leaves what the
    /// Registry knows.</summary>
    private static bool? StayHomeOf(long unit)
    {
        if (AppDomain.CurrentDomain.GetData(StayHomeSlot) is not Func<long, bool> declared)
            return null;
        try
        {
            bool stays = UnitGrids(unit).Any(grid => declared(grid.EntityId));
            m_stayHomeFailed = false;
            return stays;
        }
        catch (Exception error)
        {
            if (!m_stayHomeFailed)
                Console.WriteLine("[ClusterPlugin] " + StayHomeSlot + " threw: " + error);
            m_stayHomeFailed = true;
            return null;
        }
    }

    /// <summary>SE-3262: whom the Registry keeps a unit loaded for while they are online, the players among its big
    /// owners, and its grids' names. Owners is empty for a unit without power or without a working programmable block,
    /// remote control or antenna, and for one of NPCs alone. Script: it has a programmable block or remote control.</summary>
    internal sealed record UnitKeep(long[] Owners, string[] Names, bool Script);

    private static readonly UnitKeep NoKeep = new UnitKeep(
        Array.Empty<long>(),
        Array.Empty<string>(),
        false
    );

    private const long KeepMs = 15000;
    private static readonly Dictionary<long, (long Next, int Grids, UnitKeep Keep)> m_keep =
        new Dictionary<long, (long Next, int Grids, UnitKeep Keep)>();

    // Looked up every 15 s, and at once when a grid joins or leaves.
    private static UnitKeep KeepOf(long unit, long nowMs)
    {
        List<MyCubeGrid> grids = UnitGrids(unit);
        if (
            m_keep.TryGetValue(unit, out var known)
            && nowMs < known.Next
            && known.Grids == grids.Count
        )
            return known.Keep;
        UnitKeep keep = KeepOf(grids);
        m_keep[unit] = (nowMs + KeepMs, grids.Count, keep);
        return keep;
    }

    /// <summary>Game thread: of a unit's live grids.</summary>
    internal static UnitKeep KeepOf(IReadOnlyCollection<MyCubeGrid> grids)
    {
        bool script = false,
            antenna = false;
        foreach (MyCubeBlock block in grids.SelectMany(grid => grid.GetFatBlocks()))
        {
            script |= block is MyProgrammableBlock or MyRemoteControl && block.IsWorking;
            antenna |= block is MyRadioAntenna or MyLaserAntenna && block.IsWorking;
        }
        return (script || antenna) && grids.Any(WreckageCleaner.IsWorking)
            ? KeepFor(
                grids.SelectMany(grid => grid.BigOwners),
                grids.Select(grid => grid.DisplayName),
                script
            )
            : NoKeep;
    }

    /// <summary>Any thread: the same from a save. Whether its batteries hold anything decides about the power, and
    /// any reactor, engine, solar panel or turbine counts.</summary>
    internal static UnitKeep KeepOf(IReadOnlyCollection<MyObjectBuilder_CubeGrid> grids)
    {
        bool powered = false,
            script = false,
            antenna = false;
        foreach (MyObjectBuilder_CubeBlock block in grids.SelectMany(grid => grid.CubeBlocks))
        {
            if (
                !MyDefinitionManager.Static.TryGetCubeBlockDefinition(
                    block.GetId(),
                    out MyCubeBlockDefinition definition
                )
                || !new MyComponentStack(
                    definition,
                    block.IntegrityPercent,
                    block.BuildPercent
                ).IsFunctional
            )
                continue;
            powered |= block is MyObjectBuilder_BatteryBlock battery
                ? battery.CurrentStoredPower > 0
                : definition is MyPowerProducerDefinition;
            script |=
                block
                    is MyObjectBuilder_RemoteControl
                        or MyObjectBuilder_MyProgrammableBlock { Enabled: true };
            antenna |=
                block
                    is MyObjectBuilder_RadioAntenna { Enabled: true }
                        or MyObjectBuilder_LaserAntenna { Enabled: true };
        }
        return powered && (script || antenna)
            ? KeepFor(
                grids.SelectMany(OfflineGridRows.BigOwners),
                grids.Select(grid => grid.DisplayName),
                script
            )
            : NoKeep;
    }

    private static UnitKeep KeepFor(
        IEnumerable<long> owners,
        IEnumerable<string> names,
        bool script
    )
    {
        MyPlayerCollection players = MySession.Static.Players;
        SteamIdRanges bots = BotShipCleaner.Bots();
        long[] mine = owners
            .Distinct()
            .Where(owner =>
                owner != 0
                && !players.IdentityIsNpc(owner)
                && bots?.Contains(players.TryGetSteamId(owner)) != true
            )
            .OrderBy(owner => owner)
            .ToArray();
        return mine.Length == 0
            ? NoKeep
            : new UnitKeep(mine, names.OfType<string>().ToArray(), script);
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
            try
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
                    StayHomeOf(unit),
                    RidersTold.ContainsKey(unit),
                    KeepOf(unit, nowMs)
                );
                simulated.Add(unit);
            }
            catch (Exception exception)
            {
                Failed("unit place", unit, exception);
            }
        }
        foreach (long unit in Places.Keys)
            if (!simulated.Contains(unit))
            {
                Places.TryRemove(unit, out _);
                m_keep.Remove(unit);
            }
    }
}
