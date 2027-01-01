using System;
using System.Linq;
using System.Reflection;
using ObjectBuilders.SafeZone;
using Sandbox;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.EntityComponents;
using Sandbox.Game.SessionComponents;
using Sandbox.Game.Weapons;
using Sandbox.Game.World;
using SpaceEngineers.Game.Entities.Blocks;
using SpaceEngineers.Game.Entities.Blocks.SafeZone;
using SpaceEngineers.Game.EntityComponents.Blocks;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.ModAPI;
using VRage.Game.ObjectBuilders.Components;
using VRage.ModAPI;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>SE-3316 (welder_start_scenario.py): whether welders that are on go on working on the next node.</summary>
internal static class WelderStartRoutes
{
    private const BindingFlags Any =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly MyDefinitionId Plate = new(
        typeof(MyObjectBuilder_Component),
        "SteelPlate"
    );

    public static void Register()
    {
        // POST /welder-start-spawn?x=&zone=0|1&omni=0|1 -> {grid}: a base with four welders that are on, vanilla or ToolCore
        // ones, steel plates in each, and an armor block in reach of each. Omni Arc welders reach the whole base, so they
        // would hide vanilla welders that do nothing.
        TestRoutes.Add(
            "POST",
            "/welder-start-spawn",
            context =>
            {
                double x = TestRoutes.Double(context, "x");
                bool zone = TestRoutes.Double(context, "zone") != 0;
                bool omni = TestRoutes.Double(context, "omni") != 0;
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Spawn(x, zone, omni)));
            }
        );
        // POST /welder-start-on?grid=: activates the ToolCore welders, and the base's safe zone, which allows welding.
        TestRoutes.Add(
            "POST",
            "/welder-start-on",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => On(Grid(grid))));
            }
        );
        // POST /welder-start-damage?grid=: takes the welders' armor blocks down to 30% again.
        TestRoutes.Add(
            "POST",
            "/welder-start-damage",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        foreach (MySlimBlock block in Targets(Grid(grid)))
                            block.SetIntegrity(
                                block.MaxIntegrity * 0.3f,
                                block.MaxIntegrity * 0.3f,
                                MyIntegrityChangeEnum.Damage,
                                0
                            );
                        return State(grid);
                    })
                );
            }
        );
        TestRoutes.Add(
            "GET",
            "/welder-start-state",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => State(grid)));
            }
        );
    }

    private static MyCubeGrid Grid(long id) => MyEntities.GetEntityById(id) as MyCubeGrid;

    /// <summary>The blocks to weld, in front of the vanilla welders and above the batteries for the others.</summary>
    private static MySlimBlock[] Targets(MyCubeGrid grid) =>
        Enumerable
            .Range(0, 4)
            .SelectMany(i => new[] { new Vector3I(2 * i, 1, 1), new Vector3I(2 * i, 2, 0) })
            .Select(grid.GetCubeBlock)
            .Where(block => block != null)
            .ToArray();

    private static object Spawn(double x, bool zone, bool omni)
    {
        long owner = MySession
            .Static.Players.GetAllIdentities()
            .Select(identity => identity.IdentityId)
            .Order()
            .First();
        var made = new RichTestHarness.GridBuilder("welders", new Vector3D(x, 300000, 0), owner)
        {
            IsStatic = true,
        };
        made.Builder.IsUnsupportedStation = true;
        for (int i = 0; i < 20; i++)
        for (int k = 0; k < 8; k++)
            made.Armor(i, 0, k);
        for (int i = 0; i < 20; i++)
        {
            made.Add<MyObjectBuilder_BatteryBlock>(
                "LargeBlockBatteryBlock",
                i,
                1,
                0
            ).CurrentStoredPower = 3;
            if (i > 3)
                continue;
            if (omni)
            {
                made.Armor(2 * i, 2, 0);
                made.Add<MyObjectBuilder_ConveyorSorter>("OmniArcBeam", 2 * i, 1, 6).Enabled = true;
            }
            else
            {
                made.Armor(2 * i, 1, 1);
                made.Add<MyObjectBuilder_ShipWelder>("LargeShipWelder", 2 * i, 1, 2).Enabled = true;
            }
        }
        if (zone)
            made.Add<MyObjectBuilder_SafeZoneBlock>("SafeZoneBlock", 14, 1, 3);
        var grid = (MyCubeGrid)made.Build();
        foreach (MyCubeBlock block in grid.GetFatBlocks())
            if (block is MyShipWelder or MyConveyorSorter)
                block
                    .GetInventory()
                    .AddItems(500, new MyObjectBuilder_Component { SubtypeName = "SteelPlate" });
        return new { grid = grid.EntityId };
    }

    private static object On(MyCubeGrid grid)
    {
        // Without Track targets the beam goes straight ahead and misses the damaged blocks.
        foreach (object tool in grid.GetFatBlocks<MyConveyorSorter>().Select(Tool))
        foreach (string name in new[] { "Activated", "TrackTargets" })
            tool.GetType().GetProperty(name, Any).SetValue(tool, true);
        foreach (MySafeZoneBlock block in grid.GetFatBlocks<MySafeZoneBlock>())
        {
            var component = block.Components.Get<MySafeZoneComponent>();
            block.Enabled = true;
            component.m_upkeepTime = TimeSpan.FromMilliseconds(
                MySandboxGame.TotalGamePlayTimeInMilliseconds + 3600000.0
            );
            component.m_timeLeft = TimeSpan.FromHours(1);
            component.SafeZoneCreate_Server(skipActivationTimer: true);
            var zone = (MySafeZone)MyEntities.GetEntityById(component.SafeZoneEntityId);
            var settings = (MyObjectBuilder_SafeZone)zone.GetObjectBuilder();
            settings.Radius = 60;
            settings.AllowedActions |= MySafeZoneAction.Welding;
            MySessionComponentSafeZones.UpdateSafeZone_Implementation(settings);
        }
        return State(grid.EntityId);
    }

    /// <summary>ToolCore's state of its tool.</summary>
    private static object Tool(MyConveyorSorter block)
    {
        foreach (MyComponentBase part in block.Components)
            if (part.GetType().FullName == "ToolCore.Comp.ToolComp")
                return part;
        return null;
    }

    private static bool Is(object tool, string field) =>
        tool?.GetType().GetField(field, Any).GetValue(tool) is true;

    private static object State(long id)
    {
        if (Grid(id) is not { } grid)
            return new { present = false };
        return new
        {
            present = true,
            entity = grid.GetHashCode(),
            vanilla = grid.GetFatBlocks<MyShipWelder>()
                .Select(one => new
                {
                    on = one.Enabled,
                    working = one.IsWorking,
                    started = one.IsShooting,
                    updates = (one.NeedsUpdate & MyEntityUpdateEnum.EACH_10TH_FRAME) != 0,
                    // ms since its last pass over the blocks in reach, every 250 ms while it runs.
                    idleMs = MySandboxGame.TotalGamePlayTimeInMilliseconds - one.m_lastTimeActivate,
                })
                .ToArray(),
            omni = grid.GetFatBlocks<MyConveyorSorter>()
                .Select(one => (one, tool: Tool(one)))
                .Select(one => new
                {
                    on = one.one.Enabled,
                    working = one.one.IsWorking,
                    active = Is(one.tool, "_activated"),
                    tracks = Is(one.tool, "_trackTargets"),
                    powered = Is(one.tool, "Powered"),
                    ready = Is(one.tool, "FullInit"),
                })
                .ToArray(),
            targets = Targets(grid).Select(one => Math.Round(one.BuildLevelRatio, 2)).ToArray(),
            plates = grid.GetFatBlocks()
                .Where(one => one is MyShipWelder or MyConveyorSorter)
                .Select(one => (int)one.GetInventory().GetItemAmount(Plate))
                .ToArray(),
            zones = grid.GetFatBlocks<MySafeZoneBlock>()
                .Select(one => one.Components.Get<MySafeZoneComponent>())
                .Select(one => MyEntities.GetEntityById(one.SafeZoneEntityId) as MySafeZone)
                .Select(zone => new
                {
                    enabled = zone?.Enabled,
                    allows = zone?.AllowedActions.ToString(),
                    holds = MySessionComponentSafeZones.IsActionAllowed(
                        grid,
                        MySafeZoneAction.Welding
                    ),
                })
                .ToArray(),
        };
    }
}
