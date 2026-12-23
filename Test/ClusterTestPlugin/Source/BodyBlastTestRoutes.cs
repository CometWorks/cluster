using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.Weapons;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using VRage;
using VRage.Game;
using VRage.Library.Utils;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>
/// SE-3032 test seam (ghost_character_blasts_scenario.py): the health and box of a client's body on this node, a way to
/// take the same blast many times without dying, an explosion of a chosen size, and a gun put in line with a body.
/// </summary>
internal static class BodyBlastTestRoutes
{
    public static void Register()
    {
        // GET /body-blast-test-state?client= -> {present, character, identity, health, dead, position, min, max}
        TestRoutes.Add(
            "GET",
            "/body-blast-test-state",
            context =>
            {
                ulong client = (ulong)TestRoutes.Long(context, "client");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => State(Body(client))));
            }
        );
        // POST /body-blast-test-ready?client=&modifier=1: full health, and every damage to the body times the modifier
        // (the game's CharacterGeneralDamageModifier), so a deadly blast can be measured.
        TestRoutes.Add(
            "POST",
            "/body-blast-test-ready",
            context =>
            {
                ulong client = (ulong)TestRoutes.Long(context, "client");
                float modifier = (float)TestRoutes.Double(context, "modifier");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        MyCharacter body =
                            Body(client) ?? throw new KeyNotFoundException("No body of " + client);
                        body.CharacterGeneralDamageModifier = modifier;
                        body.StatComp.Health.Value = body.StatComp.Health.MaxValue;
                        return State(body);
                    })
                );
            }
        );
        // POST /body-blast-test-mode?survival=true|false: the game mode of this node alone. The planet fixture is
        // creative, where no player takes damage.
        TestRoutes.Add(
            "POST",
            "/body-blast-test-mode",
            context =>
            {
                bool survival = TestRoutes.Query(context, "survival") == "true";
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        MySession.Static.Settings.GameMode = survival
                            ? MyGameModeEnum.Survival
                            : MyGameModeEnum.Creative;
                        return new { survival };
                    })
                );
            }
        );
        // POST /body-blast-test-explode?x=&y=&z=&radius=&damage=&client=[&blocks=true]: a blast without voxel damage or push that the
        // body of the client on this node owns, as a hand launcher's rocket that respects the friendly fire setting.
        // It damages blocks with blocks=true, without removing them, as a rocket does.
        TestRoutes.Add(
            "POST",
            "/body-blast-test-explode",
            context =>
            {
                ulong client = (ulong)TestRoutes.Long(context, "client");
                Vector3D at = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                double radius = TestRoutes.Double(context, "radius");
                float damage = (float)TestRoutes.Double(context, "damage");
                bool blocks = TestRoutes.Query(context, "blocks", "false") == "true";
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        MyExplosionInfo info = new(
                            0,
                            damage,
                            new BoundingSphereD(at, radius),
                            MyExplosionTypeEnum.MISSILE_EXPLOSION,
                            playSound: true
                        )
                        {
                            ExplosionFlags =
                                MyExplosionFlags.APPLY_FORCE_AND_DAMAGE
                                | MyExplosionFlags.CREATE_PARTICLE_EFFECT
                                | (blocks ? MyExplosionFlags.APPLY_DEFORMATION : 0),
                            KeepAffectedBlocks = true,
                            OwnerEntity = Body(client),
                            IgnoreFriendlyFireSetting = false,
                        };
                        MyExplosions.AddExplosion(ref info);
                        return new { owned = info.OwnerEntity != null };
                    })
                );
            }
        );
        // POST /body-blast-test-sit?client=&seat= -> {seated}: the client's body takes the seat. The client must have the
        // grid by then: its HUD throws on a controlled grid that isn't complete, which ends the game.
        TestRoutes.Add(
            "POST",
            "/body-blast-test-sit",
            context =>
            {
                ulong client = (ulong)TestRoutes.Long(context, "client");
                long seat = TestRoutes.Long(context, "seat");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        MyCharacter body = Body(client);
                        var cockpit = MyEntities.GetEntityById(seat) as MyCockpit;
                        if (body == null || cockpit == null)
                            throw new KeyNotFoundException("No body or no seat");
                        cockpit.AttachPilot(body, 0);
                        return new { seated = cockpit.Pilot == body };
                    })
                );
            }
        );
        // POST /body-blast-test-seat?x=&y=&z=&owner= -> {grid, seat}: an open cockpit on an armor block, facing
        // world +Z.
        TestRoutes.Add(
            "POST",
            "/body-blast-test-seat",
            context =>
            {
                long owner = TestRoutes.Long(context, "owner");
                Vector3D at = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Seat(at, owner)));
            }
        );
        // POST /body-blast-test-aim?grid=&x=&y= -> {muzzle}: moves the grid sideways until its gun's muzzle is at x, y,
        // so the shot along world -Z passes there.
        TestRoutes.Add(
            "POST",
            "/body-blast-test-aim",
            context =>
            {
                long gridId = TestRoutes.Long(context, "grid");
                double x = TestRoutes.Double(context, "x"),
                    y = TestRoutes.Double(context, "y");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Aim(gridId, x, y)));
            }
        );
        // POST /body-blast-test-rules?a=&b=&world=true|false&faction=true|false&allies=true|false: the world's friendly
        // fire setting, and a faction of the two clients with its own setting, on this node only (no command, no
        // sync); allies=false takes both out of it.
        TestRoutes.Add(
            "POST",
            "/body-blast-test-rules",
            context =>
            {
                ulong a = (ulong)TestRoutes.Long(context, "a"),
                    b = (ulong)TestRoutes.Long(context, "b");
                bool world = TestRoutes.Query(context, "world") == "true",
                    faction = TestRoutes.Query(context, "faction") == "true",
                    allies = TestRoutes.Query(context, "allies") == "true";
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => Rules(a, b, world, faction, allies))
                );
            }
        );
    }

    private static MyCharacter Body(ulong client) =>
        MySession.Static.Players.TryGetPlayerBySteamId(client, out MyPlayer player)
        && player.Character is { MarkedForClose: false } body
            ? body
            : null;

    private static object State(MyCharacter body)
    {
        if (body == null)
            return new { present = false };
        BoundingBoxD box = body.PositionComp.WorldAABB;
        return new
        {
            present = true,
            character = body.EntityId,
            identity = body.GetPlayerIdentityId(),
            seated = body.UsingEntity is MyCockpit,
            health = body.StatComp?.Health?.Value ?? -1,
            dead = body.IsDead,
            position = Raw(body.PositionComp.GetPosition()),
            min = Raw(box.Min),
            max = Raw(box.Max),
        };
    }

    private static double[] Raw(Vector3D v) => new[] { v.X, v.Y, v.Z };

    private static object Seat(Vector3D at, long owner)
    {
        var builder = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeGrid>();
        builder.GridSizeEnum = MyCubeSize.Large;
        builder.IsStatic = true;
        builder.CreatePhysics = true;
        builder.PersistentFlags = MyPersistentEntityFlags2.InScene;
        builder.PositionAndOrientation = new MyPositionAndOrientation(
            at,
            Vector3D.Backward,
            Vector3D.Up
        );
        builder.DisplayName = "body-blast-seat";
        var seat = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_Cockpit>(
            "OpenCockpitLarge"
        );
        var floor = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeBlock>(
            "LargeBlockArmorBlock"
        );
        floor.Min = new SerializableVector3I(0, -1, 0);
        foreach (MyObjectBuilder_CubeBlock block in new[] { seat, floor })
        {
            block.Owner = block.BuiltBy = owner;
            builder.CubeBlocks.Add(block);
        }
        MyCubeGrid grid =
            MyEntities.CreateFromObjectBuilderAndAdd(builder, fadeIn: false) as MyCubeGrid
            ?? throw new InvalidOperationException("Could not spawn the seat");
        return new { grid = grid.EntityId, seat = grid.GetFatBlocks<MyCockpit>().First().EntityId };
    }

    private static object Aim(long gridId, double x, double y)
    {
        if (MyEntities.GetEntityById(gridId) is not MyCubeGrid grid)
            throw new KeyNotFoundException("No grid " + gridId);
        foreach (MyUserControllableGun gun in grid.GetFatBlocks<MyUserControllableGun>())
        {
            Vector3D muzzle = gun.GunBase.GetMuzzleWorldPosition();
            MatrixD matrix = grid.WorldMatrix;
            matrix.Translation += new Vector3D(x - muzzle.X, y - muzzle.Y, 0);
            grid.Teleport(matrix);
            return new { muzzle = Raw(gun.GunBase.GetMuzzleWorldPosition()) };
        }
        throw new InvalidOperationException("The grid has no gun");
    }

    private const long FactionId = 303200001;

    private static object Rules(ulong a, ulong b, bool world, bool faction, bool allies)
    {
        MySession.Static.Settings.EnableFriendlyFire = world;
        MyFactionCollection factions = MySession.Static.Factions;
        long first = MySession.Static.Players.TryGetIdentityId(a),
            second = MySession.Static.Players.TryGetIdentityId(b);
        if (first == 0 || second == 0)
            throw new KeyNotFoundException("An identity of the two clients is missing here");
        if (!factions.m_factions.TryGetValue(FactionId, out MyFaction made))
        {
            made = new MyFaction(FactionId, "BLT", "Blast test", "", "", first);
            made.m_members[second] = new MyFactionMember(second, isLeader: false);
            factions.m_factions[FactionId] = made;
        }
        made.EnableFriendlyFire = faction;
        foreach (long identity in new[] { first, second })
            if (allies)
                factions.m_playerFaction[identity] = FactionId;
            else
                factions.m_playerFaction.Remove(identity);
        return new
        {
            world,
            faction,
            allies,
        };
    }
}
