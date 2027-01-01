using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HarmonyLib;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Engine.Physics;
using Sandbox.Engine.Voxels;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.GameSystems;
using Sandbox.Game.Replication;
using Sandbox.Game.World;
using SpaceEngineers.Game.Entities.Blocks;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Network;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>SE-3259: which grids a grid reaches over its antennas, as the terminal and remote control ask the game.</summary>
internal static class AntennaLinkRoutes
{
    /// <summary>SE-3292: the grid each antenna stood for when it was last sent, by client and antenna. A game client keeps
    /// that one until the antenna is sent again.</summary>
    private static readonly ConcurrentDictionary<
        (ulong Client, long Antenna),
        (MyDataBroadcaster By, long Grid)
    > SentAs = new();

    public static void Register()
    {
        new Harmony("ClusterTestPlugin.SentAntennas").Patch(
            AccessTools.Method(
                typeof(MyFarBroadcasterReplicable),
                nameof(MyFarBroadcasterReplicable.OnSave)
            ),
            postfix: new HarmonyMethod(typeof(AntennaLinkRoutes), nameof(Sent))
        );
        // GET /sent-antennas?client= -> [{antenna, sent, now}]: the grid the client lists the antenna under, and the one it
        // stands for
        TestRoutes.Add(
            "GET",
            "/sent-antennas",
            context =>
            {
                ulong client = (ulong)TestRoutes.Long(context, "client");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => SentTo(client)));
            }
        );
        // POST /docked-drones-spawn?x=&y=&z=&owner= -> {platform, drones}: a platform with three drones above its connectors,
        // not connected yet, each with an antenna of 50 km
        TestRoutes.Add(
            "POST",
            "/docked-drones-spawn",
            context =>
            {
                var at = new Vector3D(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                long owner = TestRoutes.Long(context, "owner");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Docked(at, owner)));
            }
        );
        // GET /antenna-links?grid=&owner= -> {here, reached: [entity ids of grids and proxies], usable: [the same, that
        // OWNER may control], closed: antennas without an entity still in the sets of the grid's own antennas}
        TestRoutes.Add(
            "GET",
            "/antenna-links",
            context =>
            {
                long grid = long.Parse(
                    TestRoutes.Query(context, "grid"),
                    CultureInfo.InvariantCulture
                );
                long owner = long.Parse(
                    TestRoutes.Query(context, "owner", "0"),
                    CultureInfo.InvariantCulture
                );
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Links(grid, owner)));
            }
        );
    }

    private static object Links(long id, long owner)
    {
        if (
            !MyEntities.TryGetEntityById(id, out MyEntity entity)
            || entity is not MyCubeGrid { MarkedForClose: false } grid
        )
            return new { here = false };
        var output = new HashSet<MyDataBroadcaster>();
        MyAntennaSystem.Static.GetAllRelayedBroadcasters(grid, owner, mutual: true, output);
        return new
        {
            here = true,
            reached = output.Select(b => b.Info.EntityId).Distinct().ToArray(),
            usable = output
                .Where(b => b.CanBeUsedByPlayer(owner))
                .Select(b => b.Info.EntityId)
                .Distinct()
                .ToArray(),
            closed = grid.GetFatBlocks<MyRadioAntenna>()
                .Select(a => a.Components.Get<MyDataReceiver>())
                .Sum(r => r.BroadcastersInRange.Count(b => b.Entity == null)),
            remotes = grid.GetFatBlocks<MyRemoteControl>().Count(r => r.IsWorking),
        };
    }

    private static void Sent(MyFarBroadcasterReplicable __instance, Endpoint clientEndpoint) =>
        SentAs[(clientEndpoint.Id.Value, __instance.Instance.AntennaEntityId)] = (
            __instance.Instance,
            __instance.Instance.Info.EntityId
        );

    private static object SentTo(ulong client) =>
        SentAs
            .Where(pair => pair.Key.Client == client && pair.Value.By.Entity != null)
            .Select(pair => new
            {
                antenna = pair.Key.Antenna,
                sent = pair.Value.Grid,
                now = pair.Value.By.Info.EntityId,
            })
            .ToArray();

    private static object Docked(Vector3D at, long owner)
    {
        MySession.Static.Settings.TrashRemovalEnabled = false;
        var platform = new RichTestHarness.GridBuilder("drone-base", at, owner) { IsStatic = true };
        for (int x = -1; x <= 13; x++)
        for (int z = -1; z <= 1; z++)
            platform.Armor(x, 0, z);
        platform
            .Add<MyObjectBuilder_BatteryBlock>("LargeBlockBatteryBlock", 0, 1, 1)
            .CurrentStoredPower = 3f;
        var drones = new List<long>();
        for (int n = 0; n < 3; n++)
        {
            int x = 2 + 4 * n;
            platform.Add<MyObjectBuilder_ShipConnector>(
                "Connector",
                x,
                1,
                0,
                Facing(Base6Directions.Direction.Up)
            );
            var drone = new RichTestHarness.GridBuilder(
                "drone-" + n,
                at + new Vector3D(x * 2.5, 5.3, 0),
                owner
            );
            drone.Add<MyObjectBuilder_ShipConnector>(
                "Connector",
                0,
                0,
                0,
                Facing(Base6Directions.Direction.Down)
            );
            drone.Armor(0, 1, 0);
            drone
                .Add<MyObjectBuilder_BatteryBlock>("LargeBlockBatteryBlock", 0, 2, 0)
                .CurrentStoredPower = 3f;
            Antenna(drone, 0, 3);
            drones.Add(drone.Build().EntityId);
        }
        return new { platform = platform.Build().EntityId, drones };
    }

    private static void Antenna(RichTestHarness.GridBuilder grid, int x, int y)
    {
        var antenna = grid.Add<MyObjectBuilder_RadioAntenna>("LargeBlockRadioAntenna", x, y, 0);
        antenna.BroadcastRadius = 50000;
        antenna.EnableBroadcasting = true;
    }

    private static SerializableBlockOrientation Facing(Base6Directions.Direction forward) =>
        new(forward, Base6Directions.GetPerpendicular(forward));
}
