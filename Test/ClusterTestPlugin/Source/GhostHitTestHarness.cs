using System;
using System.Collections.Generic;
using System.Linq;
using ClusterPlugin;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.Weapons;
using Sandbox.ModAPI.Interfaces;
using VRage;
using VRage.Game;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>
/// SE-2853 test seam (ghost_hits_scenario.py): a 5 x 5 armor wall to shoot at, and the guns that shoot it: a small grid
/// with a fixed gatling gun firing along world -Z and a station with a gatling turret. Both grids are static and loaded
/// with ammunition; the guns hold fire until /ghost-hit-test-fire.
/// </summary>
internal static class GhostHitTestHarness
{
    private const string Ammo = "NATO_25x184mm";

    public static void Register()
    {
        // POST /ghost-hit-test-wall?x=&y=&z=&owner=&static=true|false -> {grid}: a wall facing +Z, centered on the
        // point; static=false makes it a ship that drifts (no thrusters, no gyros).
        TestRoutes.Add(
            "POST",
            "/ghost-hit-test-wall",
            context =>
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        Wall(
                            At(context),
                            Owner(context),
                            TestRoutes.Query(context, "static", "true") == "true"
                        )
                    )
                )
        );
        // POST /ghost-hit-test-gun?x=&y=&z=&owner=&kind=fixed|turret -> {grid}
        TestRoutes.Add(
            "POST",
            "/ghost-hit-test-gun",
            context =>
            {
                string kind = TestRoutes.Query(context, "kind", "fixed");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        Gun(At(context), Owner(context), kind == "turret")
                    )
                );
            }
        );
        // POST /ghost-hit-test-fire?grid=&on=true|false: fixed guns shoot, turrets are switched on (and aim themselves).
        TestRoutes.Add(
            "POST",
            "/ghost-hit-test-fire",
            context =>
            {
                long gridId = TestRoutes.Long(context, "grid");
                bool on = TestRoutes.Query(context, "on", "true") == "true";
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Fire(gridId, on)));
            }
        );
        // POST /ghost-hit-test-move?grid=&dx=&dy=&dz=: teleports a grid simulated here.
        TestRoutes.Add(
            "POST",
            "/ghost-hit-test-move",
            context =>
            {
                long gridId = TestRoutes.Long(context, "grid");
                Vector3D by = new(
                    TestRoutes.Double(context, "dx"),
                    TestRoutes.Double(context, "dy"),
                    TestRoutes.Double(context, "dz")
                );
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Move(gridId, by)));
            }
        );
        // POST /ghost-hit-test-velocity?grid=&vx=&vy=&vz=: sets the linear velocity of a ship simulated here and stops
        // its rotation.
        TestRoutes.Add(
            "POST",
            "/ghost-hit-test-velocity",
            context =>
            {
                long gridId = TestRoutes.Long(context, "grid");
                Vector3 velocity = new(
                    (float)TestRoutes.Double(context, "vx"),
                    (float)TestRoutes.Double(context, "vy"),
                    (float)TestRoutes.Double(context, "vz")
                );
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        if (
                            MyEntities.GetEntityById(gridId)
                            is not MyCubeGrid { Physics: { } physics }
                        )
                            throw new KeyNotFoundException("No grid " + gridId);
                        physics.LinearVelocity = velocity;
                        physics.AngularVelocity = Vector3.Zero;
                        return new { velocity = physics.LinearVelocity.ToString() };
                    })
                );
            }
        );
        // GET /ghost-hit-test-state?grid= -> the block integrities of the grid here, or of its ghost when this node
        // shows it as one (grid is the source's id).
        TestRoutes.Add(
            "GET",
            "/ghost-hit-test-state",
            context =>
            {
                long gridId = TestRoutes.Long(context, "grid");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => State(gridId)));
            }
        );
    }

    private static Vector3D At(System.Net.HttpListenerContext context) =>
        new(
            TestRoutes.Double(context, "x"),
            TestRoutes.Double(context, "y"),
            TestRoutes.Double(context, "z")
        );

    private static long Owner(System.Net.HttpListenerContext context) =>
        long.Parse(TestRoutes.Query(context, "owner", "0"));

    private static MyObjectBuilder_CubeGrid Grid(Vector3D at, MyCubeSize size, string name)
    {
        var builder = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeGrid>();
        builder.GridSizeEnum = size;
        builder.IsStatic = true;
        builder.CreatePhysics = true;
        builder.PersistentFlags =
            MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.CastShadows;
        builder.PositionAndOrientation = new MyPositionAndOrientation(
            at,
            Vector3D.Forward,
            Vector3D.Up
        );
        builder.DisplayName = name;
        return builder;
    }

    private static T Block<T>(string subtype, int x, int y, int z, long owner, string name = null)
        where T : MyObjectBuilder_CubeBlock, new()
    {
        T block = MyObjectBuilderSerializerKeen.CreateNewObject<T>(subtype);
        block.Min = new SerializableVector3I(x, y, z);
        block.Owner = owner;
        block.BuiltBy = owner;
        block.ShareMode = MyOwnershipShareModeEnum.Faction;
        if (block is MyObjectBuilder_TerminalBlock terminal && name != null)
            terminal.CustomName = name;
        if (block is MyObjectBuilder_FunctionalBlock functional)
            functional.Enabled = true;
        return block;
    }

    private static object Wall(Vector3D at, long owner, bool isStatic)
    {
        MyObjectBuilder_CubeGrid builder = Grid(at, MyCubeSize.Large, "ghost-hit-wall");
        builder.IsStatic = isStatic;
        for (int x = -2; x <= 2; x++)
        for (int y = -2; y <= 2; y++)
            builder.CubeBlocks.Add(
                Block<MyObjectBuilder_CubeBlock>("LargeBlockArmorBlock", x, y, 0, owner)
            );
        // Behind the wall (grid +Z faces the guns), off its center: a battery, so the turrets find a power system to aim
        // at, out of the fixed gun's line.
        var battery = Block<MyObjectBuilder_BatteryBlock>(
            "LargeBlockBatteryBlock",
            1,
            1,
            -1,
            owner,
            "ghost-hit-battery"
        );
        battery.CurrentStoredPower = 3f;
        builder.CubeBlocks.Add(battery);
        MyCubeGrid grid =
            MyEntities.CreateFromObjectBuilderAndAdd(builder, fadeIn: false) as MyCubeGrid
            ?? throw new InvalidOperationException("Could not spawn the wall");
        return new { grid = grid.EntityId, blocks = grid.BlocksCount };
    }

    private static object Gun(Vector3D at, long owner, bool turret)
    {
        MyObjectBuilder_CubeGrid builder;
        if (turret)
        {
            builder = Grid(at, MyCubeSize.Large, "ghost-hit-turret");
            var battery = Block<MyObjectBuilder_BatteryBlock>(
                "LargeBlockBatteryBlock",
                0,
                0,
                0,
                owner
            );
            battery.CurrentStoredPower = 3f;
            builder.CubeBlocks.Add(battery);
            var gun = Block<MyObjectBuilder_LargeGatlingTurret>(
                "",
                0,
                1,
                0,
                owner,
                "ghost-hit-gun"
            );
            gun.Enabled = false;
            gun.Range = 800;
            builder.CubeBlocks.Add(gun);
        }
        else
        {
            builder = Grid(at, MyCubeSize.Small, "ghost-hit-fixed");
            builder.CubeBlocks.Add(
                Block<MyObjectBuilder_SmallGatlingGun>("", 0, 0, 0, owner, "ghost-hit-gun")
            );
            var battery = Block<MyObjectBuilder_BatteryBlock>(
                "SmallBlockSmallBatteryBlock",
                0,
                1,
                3,
                owner
            );
            battery.CurrentStoredPower = 0.01f;
            builder.CubeBlocks.Add(battery);
        }
        MyCubeGrid grid =
            MyEntities.CreateFromObjectBuilderAndAdd(builder, fadeIn: false) as MyCubeGrid
            ?? throw new InvalidOperationException("Could not spawn the gun");
        foreach (MyUserControllableGun weapon in grid.GetFatBlocks<MyUserControllableGun>())
        {
            weapon
                .GetInventory(0)
                .AddItems(20, new MyObjectBuilder_AmmoMagazine { SubtypeName = Ammo });
            if (weapon is MyLargeTurretBase large)
            {
                Sandbox.ModAPI.IMyTerminalBlock terminal = large;
                terminal.SetValueBool("TargetNeutrals", true);
                terminal.SetValueBool("TargetStations", true);
                terminal.SetValueBool("TargetLargeShips", true);
            }
        }
        return new { grid = grid.EntityId, blocks = grid.BlocksCount };
    }

    private static object Fire(long gridId, bool on)
    {
        if (MyEntities.GetEntityById(gridId) is not MyCubeGrid grid)
            throw new KeyNotFoundException("No grid " + gridId);
        int guns = 0;
        foreach (MyUserControllableGun weapon in grid.GetFatBlocks<MyUserControllableGun>())
        {
            guns++;
            if (weapon is MyLargeTurretBase)
                weapon.Enabled = on;
            else
                ((Sandbox.ModAPI.Ingame.IMyUserControllableGun)weapon).Shoot = on;
        }
        return new
        {
            guns,
            on,
            state = grid.GetFatBlocks<MyUserControllableGun>()
                .Select(weapon => new
                {
                    name = weapon.CustomName.ToString(),
                    working = weapon.IsWorking,
                    functional = weapon.IsFunctional,
                    enabled = weapon.Enabled,
                    shooting = ((Sandbox.ModAPI.Ingame.IMyUserControllableGun)weapon).IsShooting,
                    ammo = (double)weapon.GetInventory(0).CurrentMass,
                    owner = weapon.OwnerId,
                    target = (weapon as MyLargeTurretBase)?.Target?.EntityId ?? 0,
                })
                .ToArray(),
            projectiles = MyProjectiles.Static?.m_projectileCount ?? -1,
        };
    }

    private static object Move(long gridId, Vector3D by)
    {
        if (MyEntities.GetEntityById(gridId) is not MyCubeGrid grid)
            throw new KeyNotFoundException("No grid " + gridId);
        MatrixD matrix = grid.WorldMatrix;
        matrix.Translation += by;
        grid.Teleport(matrix);
        return new { position = grid.PositionComp.GetPosition().ToString() };
    }

    private static object State(long gridId)
    {
        bool ghost = false;
        MyCubeGrid grid = MyEntities.GetEntityById(gridId) as MyCubeGrid;
        if (grid == null || grid.MarkedForClose)
        {
            grid = GhostGrids.GhostOf(gridId);
            ghost = grid != null;
        }
        if (grid == null || grid.MarkedForClose)
            return new { present = false };
        Dictionary<string, float> blocks = grid.GetBlocks()
            .ToDictionary(
                block => block.Position.X + "," + block.Position.Y + "," + block.Position.Z,
                block => block.Integrity
            );
        return new
        {
            present = true,
            ghost = ghost || GhostGrids.IsGhost(grid),
            position = new[]
            {
                grid.PositionComp.GetPosition().X,
                grid.PositionComp.GetPosition().Y,
                grid.PositionComp.GetPosition().Z,
            },
            velocity = grid.Physics?.LinearVelocity.Length() ?? 0,
            wallMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            count = blocks.Count,
            damaged = grid.GetBlocks().Count(block => block.Integrity < block.MaxIntegrity),
            blocks,
        };
    }
}
