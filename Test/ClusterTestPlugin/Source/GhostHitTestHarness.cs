using System;
using System.Collections.Generic;
using System.Linq;
using ClusterPlugin;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Engine.Physics;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.Weapons;
using Sandbox.ModAPI.Interfaces;
using VRage;
using VRage.Game;
using VRage.Game.ModAPI;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>
/// SE-2853 test seam (ghost_hits_scenario.py): a 5 x 5 armor wall to shoot at, and the guns that shoot it: a small grid
/// with a fixed gatling gun firing along world -Z and a station with a gatling turret. Both grids are static and loaded
/// with ammunition; the guns hold fire until /ghost-hit-test-fire. SE-2860 (ghost_missiles_scenario.py) adds the
/// missile weapons (<see cref="MissileGuns"/>), a wall several blocks deep, single shots and the explosions a node saw.
/// </summary>
internal static class GhostHitTestHarness
{
    private const string Ammo = "NATO_25x184mm";

    /// <summary>kind -> grid size, block type and subtype, magazine. Each fires a MyMissile.</summary>
    private static readonly Dictionary<
        string,
        (MyCubeSize Size, string Type, string Subtype, string Magazine)
    > MissileGuns = new()
    {
        ["rocket"] = (
            MyCubeSize.Large,
            "SmallMissileLauncher",
            "LargeMissileLauncher",
            "Missile200mm"
        ),
        ["reload"] = (
            MyCubeSize.Small,
            "SmallMissileLauncherReload",
            "SmallRocketLauncherReload",
            "Missile200mm"
        ),
        ["artillery"] = (
            MyCubeSize.Large,
            "SmallMissileLauncher",
            "LargeBlockLargeCalibreGun",
            "LargeCalibreAmmo"
        ),
        ["assault"] = (
            MyCubeSize.Small,
            "SmallMissileLauncherReload",
            "SmallBlockMediumCalibreGun",
            "MediumCalibreAmmo"
        ),
        ["railgun"] = (
            MyCubeSize.Large,
            "SmallMissileLauncherReload",
            "LargeRailgun",
            "LargeRailgunAmmo"
        ),
        ["smallrailgun"] = (
            MyCubeSize.Small,
            "SmallMissileLauncherReload",
            "SmallRailgun",
            "SmallRailgunAmmo"
        ),
        ["torpedo"] = (
            MyCubeSize.Large,
            "SmallMissileLauncher",
            "LargeBlockTorpedoLauncher",
            "Torpedo"
        ),
    };

    /// <summary>The explosions this node started since the last reset (MyExplosions.OnExplosion).</summary>
    private static readonly List<object> Explosions = new();

    public static void Register()
    {
        // By reflection: the publicized assembly shows the event and its backing field under one name.
        OnExplosionDel seen = (ref MyExplosionInfo explosion) =>
        {
            Vector3D center = explosion.ExplosionSphere.Center;
            lock (Explosions)
                Explosions.Add(
                    new
                    {
                        at = new[] { center.X, center.Y, center.Z },
                        radius = explosion.ExplosionSphere.Radius,
                        damage = explosion.Damage,
                        flags = explosion.ExplosionFlags.ToString(),
                        // The effect of a destroyed block (MySlimBlock.OnDestroyVisual): no damage, the block's
                        // grid as owner and hit entity. The game adds it without sync, so it is never relayed.
                        blockEffect = explosion.Damage == 0
                            && explosion.OwnerEntity is MyCubeGrid
                            && explosion.HitEntity == explosion.OwnerEntity,
                    }
                );
        };
        typeof(MyExplosions).GetEvent("OnExplosion")!.AddEventHandler(null, seen);
        // GET /ghost-hit-test-explosions[?reset=true] -> {explosions: [{at, radius, damage, flags, blockEffect}]}
        TestRoutes.Add(
            "GET",
            "/ghost-hit-test-explosions",
            context =>
            {
                object[] seen;
                lock (Explosions)
                {
                    seen = Explosions.ToArray();
                    if (TestRoutes.Query(context, "reset", "false") == "true")
                        Explosions.Clear();
                }
                TestRoutes.Json(context, 200, new { explosions = seen });
            }
        );
        // POST /ghost-hit-test-shoot?grid=: one shot from every gun of the grid, capacitors charged first, and every
        // warhead of it detonated.
        TestRoutes.Add(
            "POST",
            "/ghost-hit-test-shoot",
            context =>
            {
                long gridId = TestRoutes.Long(context, "grid");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => ShootOnce(gridId)));
            }
        );
        // POST /ghost-hit-test-lock?grid=&target=: every gun of the grid launches its guided missiles at a block of the
        // target grid (a ghost's as well), as with a pilot's lock on it.
        TestRoutes.Add(
            "POST",
            "/ghost-hit-test-lock",
            context =>
            {
                long gridId = TestRoutes.Long(context, "grid");
                long targetId = TestRoutes.Long(context, "target");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => Lock(gridId, targetId))
                );
            }
        );
        // POST /ghost-hit-test-wall?x=&y=&z=&owner=&static=true|false&depth=1 -> {grid}: a wall facing +Z, centered on
        // the point, depth blocks thick; static=false makes it a ship that drifts (no thrusters, no gyros).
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
                            TestRoutes.Query(context, "static", "true") == "true",
                            int.Parse(TestRoutes.Query(context, "depth", "1"))
                        )
                    )
                )
        );
        // POST /ghost-hit-test-gun?x=&y=&z=&owner=&kind=fixed|turret|interior|rocket|reload|artillery|assault|railgun|
        // smallrailgun|torpedo|warhead -> {grid}: the missile kinds are one fixed weapon firing along world -Z; the
        // warhead is one armed large warhead on an armor block, which /ghost-hit-test-shoot detonates. neutrals=false:
        // the turret leaves neutrals alone, as it does when placed. lateStart=: ticks a fixed gun waits before its first
        // round, instead of the game's random draw.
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
                        kind == "warhead" ? Warhead(At(context), Owner(context))
                        : MissileGuns.ContainsKey(kind)
                            ? MissileGun(At(context), Owner(context), kind)
                        : Gun(
                            At(context),
                            Owner(context),
                            kind,
                            TestRoutes.Query(context, "neutrals", "true") == "true",
                            int.Parse(TestRoutes.Query(context, "lateStart", "-1"))
                        )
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

    private static object Wall(Vector3D at, long owner, bool isStatic, int depth)
    {
        MyObjectBuilder_CubeGrid builder = Grid(at, MyCubeSize.Large, "ghost-hit-wall");
        builder.IsStatic = isStatic;
        for (int x = -2; x <= 2; x++)
        for (int y = -2; y <= 2; y++)
        for (int z = 0; z > -depth; z--)
            builder.CubeBlocks.Add(
                Block<MyObjectBuilder_CubeBlock>("LargeBlockArmorBlock", x, y, z, owner)
            );
        // Behind the wall (grid +Z faces the guns), off its center: a battery, so the turrets find a power system to aim
        // at, out of the fixed gun's line.
        var battery = Block<MyObjectBuilder_BatteryBlock>(
            "LargeBlockBatteryBlock",
            1,
            1,
            -depth,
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

    private static object Gun(Vector3D at, long owner, string kind, bool neutrals, int lateStart)
    {
        MyObjectBuilder_CubeGrid builder;
        if (kind is "turret" or "interior")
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
            MyObjectBuilder_TurretBase gun =
                kind == "interior"
                    ? Block<MyObjectBuilder_InteriorTurret>(
                        "LargeInteriorTurret",
                        0,
                        1,
                        0,
                        owner,
                        "ghost-hit-gun"
                    )
                    : Block<MyObjectBuilder_LargeGatlingTurret>(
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
                .AddItems(
                    20,
                    new MyObjectBuilder_AmmoMagazine
                    {
                        SubtypeName = kind == "interior" ? "AntiPersonnelTurret_Mag" : Ammo,
                    }
                );
            if (lateStart >= 0 && weapon is MySmallGatlingGun gatling)
                gatling.m_lateStartRandom.Value = lateStart;
            if (weapon is MyLargeTurretBase large)
            {
                Sandbox.ModAPI.IMyTerminalBlock terminal = large;
                terminal.SetValueBool("TargetNeutrals", neutrals);
                terminal.SetValueBool("TargetStations", true);
                terminal.SetValueBool("TargetLargeShips", true);
            }
        }
        return new { grid = grid.EntityId, blocks = grid.BlocksCount };
    }

    private static object Warhead(Vector3D at, long owner)
    {
        MyObjectBuilder_CubeGrid builder = Grid(at, MyCubeSize.Large, "ghost-hit-warhead");
        // Armed, as a warhead someone means to use: only an armed one answers a blast with its own explosion.
        var warhead = Block<MyObjectBuilder_Warhead>("LargeWarhead", 0, 0, 0, owner);
        warhead.IsArmed = true;
        builder.CubeBlocks.Add(warhead);
        builder.CubeBlocks.Add(
            Block<MyObjectBuilder_CubeBlock>("LargeBlockArmorBlock", 0, -1, 0, owner)
        );
        MyCubeGrid grid =
            MyEntities.CreateFromObjectBuilderAndAdd(builder, fadeIn: false) as MyCubeGrid
            ?? throw new InvalidOperationException("Could not spawn the warhead");
        return new { grid = grid.EntityId, blocks = grid.BlocksCount };
    }

    private static object MissileGun(Vector3D at, long owner, string kind)
    {
        (MyCubeSize size, string type, string subtype, string magazine) = MissileGuns[kind];
        MyObjectBuilder_CubeGrid builder = Grid(at, size, "ghost-hit-" + kind);
        var gun = (MyObjectBuilder_CubeBlock)
            MyObjectBuilderSerializerKeen.CreateNewObject(
                MyObjectBuilderType.Parse("MyObjectBuilder_" + type),
                subtype
            );
        gun.Min = new SerializableVector3I(0, 0, 0);
        gun.Owner = owner;
        gun.BuiltBy = owner;
        gun.ShareMode = MyOwnershipShareModeEnum.Faction;
        ((MyObjectBuilder_TerminalBlock)gun).CustomName = "ghost-hit-gun";
        ((MyObjectBuilder_FunctionalBlock)gun).Enabled = true;
        // A torpedo launcher holds fire without a lock; /ghost-hit-test-lock gives it a target.
        if (gun is MyObjectBuilder_SmallMissileLauncher launcher)
            launcher.RequireTargetLock = false;
        builder.CubeBlocks.Add(gun);
        // Below the gun's first cell: every gun grows from it along +X, +Y and +Z, and fires along -Z.
        var battery = Block<MyObjectBuilder_BatteryBlock>(
            size == MyCubeSize.Large ? "LargeBlockBatteryBlock" : "SmallBlockSmallBatteryBlock",
            0,
            -1,
            0,
            owner
        );
        battery.CurrentStoredPower = size == MyCubeSize.Large ? 3f : 0.01f;
        builder.CubeBlocks.Add(battery);
        MyCubeGrid grid =
            MyEntities.CreateFromObjectBuilderAndAdd(builder, fadeIn: false) as MyCubeGrid
            ?? throw new InvalidOperationException("Could not spawn the " + kind);
        foreach (MyUserControllableGun weapon in grid.GetFatBlocks<MyUserControllableGun>())
        {
            // One magazine: several torpedoes or shells don't fit, and each test fires once.
            if (
                !weapon
                    .GetInventory(0)
                    .AddItems(1, new MyObjectBuilder_AmmoMagazine { SubtypeName = magazine })
            )
                throw new InvalidOperationException(magazine + " does not fit the " + kind);
            // The tests compare one shot with another, and a blast's damage depends on where it is: no scatter in
            // this world (the rocket launcher's 0.1 degrees is half a meter at 300 m).
            weapon.GunBase.WeaponDefinition.DeviateShotAngle = 0;
            weapon.GunBase.WeaponDefinition.DeviateShotAngleAiming = 0;
        }
        return new { grid = grid.EntityId, blocks = grid.BlocksCount };
    }

    private static object ShootOnce(long gridId)
    {
        if (MyEntities.GetEntityById(gridId) is not MyCubeGrid grid)
            throw new KeyNotFoundException("No grid " + gridId);
        foreach (MyUserControllableGun weapon in grid.GetFatBlocks<MyUserControllableGun>())
        {
            // A railgun charges for a while off a battery: the test does not wait for it.
            if (weapon is MySmallMissileLauncher { CapacitorComponent: { } capacitor })
                capacitor.SetStoredPower(capacitor.Capacity);
            // A gun that holds fire fails the call with the game's reason, not the test a minute later.
            if (!weapon.CanShoot(MyShootActionEnum.PrimaryAction, weapon.OwnerId, out var status))
                throw new InvalidOperationException(
                    weapon.BlockDefinition.Id + " can't shoot: " + status
                );
            if (
                weapon is MySmallMissileLauncher { IsTargetLockRequired: true } launcher
                && !launcher.HasSeekTarget()
            )
                throw new InvalidOperationException(
                    weapon.BlockDefinition.Id + " needs a target lock"
                );
            ((Sandbox.ModAPI.Ingame.IMyUserControllableGun)weapon).ShootOnce();
        }
        foreach (MyWarhead warhead in grid.GetFatBlocks<MyWarhead>().ToArray())
            warhead.Detonate();
        return Fire(gridId, false);
    }

    private static object Lock(long gridId, long targetId)
    {
        if (MyEntities.GetEntityById(gridId) is not MyCubeGrid grid)
            throw new KeyNotFoundException("No grid " + gridId);
        MyCubeGrid target =
            MyEntities.GetEntityById(targetId) as MyCubeGrid
            ?? GhostGrids.GhostOf(targetId)
            ?? throw new KeyNotFoundException("No grid or ghost " + targetId);
        long block =
            target.GetFatBlocks().FirstOrDefault()?.EntityId
            ?? throw new InvalidOperationException("The target has no block to home on");
        foreach (MyUserControllableGun weapon in grid.GetFatBlocks<MyUserControllableGun>())
            weapon.SetSeekTargetResolver(
                (bool _, bool resolveBlock, out MySeekTargetStatus status) =>
                {
                    status = MySeekTargetStatus.Ready;
                    return resolveBlock ? block : 0;
                }
            );
        return new { grid = gridId, block };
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
                    // Rounds left in the magazine and the inventory, and why the gun would not fire now.
                    rounds = weapon.GunBase.CurrentAmmo,
                    magazines = weapon.GetInventory(0).GetItems().Sum(item => (double)item.Amount),
                    status = StatusOf(weapon),
                    // Ticks a gatling gun waits after each start before its first round: drawn at random, 0 to 29, once
                    // per gun. A burst shorter than that is silent.
                    lateStart = (weapon as MySmallGatlingGun)?.LateStartRandom ?? 0,
                    ahead = Ahead(weapon),
                })
                .ToArray(),
            projectiles = MyProjectiles.Static?.m_projectileCount ?? -1,
        };
    }

    private static string StatusOf(MyUserControllableGun weapon)
    {
        weapon.CanShoot(
            MyShootActionEnum.PrimaryAction,
            weapon.OwnerId,
            out MyGunStatusEnum status
        );
        return status.ToString();
    }

    // What a projectile of the gun would meet in the next 40 m, nearest first.
    private static object Ahead(MyUserControllableGun weapon)
    {
        Vector3D from = weapon.GunBase.GetMuzzleWorldPosition();
        List<MyPhysics.HitInfo> hits = [];
        MyPhysics.CastRay(from, from + weapon.WorldMatrix.Forward * 40, hits, 15);
        return hits.Select(hit =>
            {
                VRage.ModAPI.IMyEntity entity = hit.HkHitInfo.GetHitEntity();
                return new
                {
                    type = entity?.GetType().Name,
                    id = entity?.EntityId ?? 0,
                    name = entity?.DisplayName,
                    meters = Math.Round((hit.Position - from).Length(), 2),
                };
            })
            .Take(4)
            .ToArray();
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
