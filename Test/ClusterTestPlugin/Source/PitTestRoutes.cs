using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using VRage.Game;
using VRage.ObjectBuilders;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>
/// SE-3484 rig (Test/pit_scenario.py). <c>POST /pit-test-pit?x=&amp;y=&amp;z=[&amp;half=4&amp;layers=1&amp;walls=4]</c> spawns a
/// static grinder pit: a floor of 2 * half + 1 large armor blocks a side (top face at y + 1.25), walls of that many
/// blocks, and switched-off grinders on the floor.
/// <c>POST /pit-test-ship?...&amp;sx=&amp;sy=&amp;sz=[&amp;thrust=true]</c> spawns a small grid ship, a shell of light armor
/// filled with more armor every other cell, its lowest face at y, with a cockpit on top and a body in it
/// (<c>pilot=false</c>: an empty one). With thrust it has batteries, a gyro, a remote control and atmospheric thrusters
/// in all directions, and its dampeners are on.
/// <c>POST /pit-test-station-keep?grid=</c> has the autopilot of its remote
/// control hold it where it is. <c>GET /pit-test-reach?grid=&amp;x=&amp;y=&amp;z=</c> has the meters from there to the
/// farthest block corner of the grid.
/// </summary>
internal static class PitTestRoutes
{
    public static void Register()
    {
        Add(
            "/pit-test-pit",
            (context, at) =>
                Pit(
                    at,
                    int.Parse(TestRoutes.Query(context, "half", "4")),
                    int.Parse(TestRoutes.Query(context, "layers", "1")),
                    int.Parse(TestRoutes.Query(context, "walls", "4"))
                )
        );
        Add(
            "/pit-test-ship",
            (context, at) =>
                Ship(
                    at,
                    int.Parse(TestRoutes.Query(context, "sx", "5")),
                    int.Parse(TestRoutes.Query(context, "sy", "3")),
                    int.Parse(TestRoutes.Query(context, "sz", "7")),
                    TestRoutes.Query(context, "thrust", "false") == "true",
                    TestRoutes.Query(context, "pilot", "true") == "true"
                )
        );
        TestRoutes.Add(
            "POST",
            "/pit-test-station-keep",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => StationKeep(grid)));
            }
        );
        TestRoutes.Add(
            "GET",
            "/pit-test-reach",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                Vector3D from = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Reach(id, from)));
            }
        );
    }

    private static void Add(
        string path,
        Func<System.Net.HttpListenerContext, Vector3D, object> run
    ) =>
        TestRoutes.Add(
            "POST",
            path,
            context =>
            {
                Vector3D at = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => run(context, at)));
            }
        );

    private static object Pit(Vector3D at, int half, int layers, int walls)
    {
        var pit = new RichTestHarness.GridBuilder("pit", at, 0) { IsStatic = true };
        for (int x = -half; x <= half; x++)
        for (int z = -half; z <= half; z++)
        {
            bool edge = Math.Abs(x) == half || Math.Abs(z) == half;
            for (int y = 1 - layers; y <= (edge ? walls : 0); y++)
                pit.Armor(x, y, z);
        }
        for (int x = -2; x <= 2; x += 2)
            pit.Add<MyObjectBuilder_ShipGrinder>(
                "LargeShipGrinder",
                x,
                1,
                0,
                new SerializableBlockOrientation(
                    Base6Directions.Direction.Up,
                    Base6Directions.Direction.Forward
                )
            ).Enabled = false;
        return Made((MyCubeGrid)pit.Build());
    }

    private static object Ship(Vector3D at, int sx, int sy, int sz, bool thrust, bool seated)
    {
        var ship = new RichTestHarness.GridBuilder("pit-ship", at + new Vector3D(0, 0.25, 0), 0);
        ship.Builder.GridSizeEnum = MyCubeSize.Small;
        for (int x = 0; x < sx; x++)
        for (int y = 0; y < sy; y++)
        for (int z = 0; z < sz; z++)
            if (
                x == 0
                || y == 0
                || z == 0
                || x == sx - 1
                || y == sy - 1
                || z == sz - 1
                || x % 2 == 0
            )
                ship.Armor(x - sx / 2, y, z - sz / 2, "SmallBlockArmorBlock");
        ship.Add<MyObjectBuilder_Cockpit>("SmallBlockCockpit", -1, sy, -1);
        if (thrust)
            Thrusters(ship, sy + 5);
        MyCubeGrid grid = (MyCubeGrid)ship.Build();
        if (!seated)
            return Made(grid);
        MyCockpit cockpit = grid.GetFatBlocks<MyCockpit>().First();
        MyCharacter pilot = MyCharacter.CreateCharacter(
            cockpit.WorldMatrix,
            Vector3.Zero,
            "se3484-pilot",
            "Default_Astronaut",
            null,
            null,
            findNearPos: false,
            addDefaultItems: false
        );
        cockpit.AttachPilot(pilot, 0, storeOriginalPilotWorld: false);
        return Made(grid);
    }

    private static void Thrusters(RichTestHarness.GridBuilder ship, int y)
    {
        ship.Builder.DampenersEnabled = true;
        for (int mast = y - 5; mast < y; mast++)
            ship.Armor(4, mast, 6, "SmallBlockArmorBlock");
        // A thruster pushes away from its flame, which leaves it forward. Three of them lift.
        (Base6Directions.Direction Flame, int X, int Z)[] all =
        {
            (Base6Directions.Direction.Down, -4, -6),
            (Base6Directions.Direction.Down, 0, -6),
            (Base6Directions.Direction.Down, 4, -6),
            (Base6Directions.Direction.Up, -4, -2),
            (Base6Directions.Direction.Left, 0, -2),
            (Base6Directions.Direction.Right, 4, -2),
            (Base6Directions.Direction.Forward, -4, 2),
            (Base6Directions.Direction.Backward, 0, 2),
        };
        foreach ((Base6Directions.Direction flame, int x, int z) in all)
            ship.Add<MyObjectBuilder_Thrust>(
                "SmallBlockSmallAtmosphericThrust",
                x,
                y,
                z,
                new SerializableBlockOrientation(flame, Base6Directions.GetPerpendicular(flame))
            );
        for (int x = -4; x <= 4; x += 4)
            ship.Add<MyObjectBuilder_BatteryBlock>(
                "SmallBlockBatteryBlock",
                x,
                y + 4,
                0
            ).CurrentStoredPower = 1;
        ship.Add<MyObjectBuilder_Gyro>("SmallBlockGyro", 4, y, 2);
        ship.Add<MyObjectBuilder_RemoteControl>("SmallBlockRemoteControl", 0, y, 6);
    }

    private static object StationKeep(long id)
    {
        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
        MyRemoteControl remote = grid.GetFatBlocks<MyRemoteControl>().First();
        var autopilot = (Sandbox.ModAPI.IMyRemoteControl)remote;
        // Waypoints take a frame to arrive: the next call switches the autopilot on. Between two points at one place it
        // never arrives for good.
        var waypoints = new List<Sandbox.ModAPI.Ingame.MyWaypointInfo>();
        autopilot.GetWaypointInfo(waypoints);
        if (waypoints.Count == 0)
            for (int i = 0; i < 2; i++)
                autopilot.AddWaypoint(remote.PositionComp.GetPosition(), "here " + i);
        autopilot.FlightMode = Sandbox.ModAPI.Ingame.FlightMode.Circle;
        autopilot.SpeedLimit = 1;
        autopilot.SetCollisionAvoidance(false);
        autopilot.SetAutoPilotEnabled(true);
        return new { on = autopilot.IsAutoPilotEnabled, working = remote.IsWorking };
    }

    private static object Reach(long id, Vector3D from)
    {
        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
        double most = 0;
        foreach (var block in grid.GetBlocks())
        {
            BoundingBoxD box = new(
                ((Vector3D)block.Min - 0.5) * grid.GridSize,
                ((Vector3D)block.Max + 0.5) * grid.GridSize
            );
            for (int i = 0; i < 8; i++)
                most = Math.Max(
                    most,
                    (Vector3D.Transform(box.GetCorner(i), grid.WorldMatrix) - from).Length()
                );
        }
        return new { meters = most };
    }

    private static object Made(MyCubeGrid grid) =>
        new
        {
            grid = grid.EntityId,
            blocks = grid.BlocksCount,
            cockpit = grid.GetFatBlocks<MyCockpit>().FirstOrDefault()?.EntityId ?? 0,
        };
}
