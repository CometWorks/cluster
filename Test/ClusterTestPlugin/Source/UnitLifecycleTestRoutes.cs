using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using ClusterPlugin;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Definitions;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Network;
using VRage.ObjectBuilders;
using VRage.Utils;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>
/// SE-2939 rig (Test/unit_lifecycle_scenario.py): grids made by the game's own server paths, so the unit pass has to
/// give each a unit, and a view of the node's unit labels. <c>POST /lifecycle-test-build</c> places one block in
/// space the way a client's build request does (<c>MyCubeBuilder.SpawnStaticGrid</c>/<c>SpawnDynamicGrid</c>, parallel
/// creation). <c>POST /lifecycle-test-paste</c> pastes a grid the way a client's paste does
/// (<c>MyCubeGrid.TryPasteGrid_Implementation</c>). <c>POST /lifecycle-test-weld</c> builds a rotor base on a grid the
/// way a projector's weld does (<c>BuildBlockRequestInternal</c> with <c>isProjection</c>), whose top part comes as a new
/// grid. <c>POST /lifecycle-test-bar</c> spawns armor - reactor - armor - armor, whose reactor
/// <c>/test-remove-block</c> takes out (a split). <c>POST /lifecycle-test-pair</c> spawns a station and a ship with
/// connectors 0.3 m apart (<c>seat=true</c>: the ship has a passenger seat), <c>POST /lifecycle-test-connect</c> locks
/// them. <c>POST /lifecycle-test-close?grid=</c> closes a grid. <c>POST /lifecycle-test-body</c> stands a
/// character nobody controls (a logged-off body). <c>GET /lifecycle-test-state?ids=</c> and
/// <c>GET /lifecycle-test-loose?x=&amp;y=&amp;z=&amp;radius=</c> show the unit, the partition and the physical group
/// of each entity, and the loose entities, bodies and grids near a point with the unit that adopted them.
/// <c>POST /lifecycle-test-rest</c> spawns a pad with a gravity generator and a small ship that comes to rest on it
/// unlocked; <c>POST /lifecycle-test-wrecks?count=</c> drops small wrecks on the planet, 200 m apart;
/// <c>POST /lifecycle-test-move?grid=&amp;dx=&amp;dy=&amp;dz=</c> teleports a grid by an offset and stops it.
/// </summary>
internal static class UnitLifecycleTestRoutes
{
    /// <summary>The grids each asynchronous build or paste added, by the token the route returned.</summary>
    private static readonly ConcurrentDictionary<string, List<long>> Results = new();

    public static void Register()
    {
        TestRoutes.Add(
            "POST",
            "/lifecycle-test-build",
            context =>
            {
                Vector3D at = Point(context);
                bool isStatic = TestRoutes.Query(context, "static", "false") == "true";
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Build(at, isStatic)));
            }
        );
        TestRoutes.Add(
            "POST",
            "/lifecycle-test-paste",
            context =>
            {
                Vector3D at = Point(context);
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Paste(at)));
            }
        );
        TestRoutes.Add(
            "GET",
            "/lifecycle-test-result",
            context =>
            {
                string token = TestRoutes.Query(context, "token");
                TestRoutes.Json(
                    context,
                    200,
                    Results.TryGetValue(token, out List<long> grids)
                        ? new { done = true, grids = grids.ToArray() }
                        : new { done = false, grids = Array.Empty<long>() }
                );
            }
        );
        TestRoutes.Add(
            "POST",
            "/lifecycle-test-weld",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Weld(grid)));
            }
        );
        TestRoutes.Add(
            "POST",
            "/lifecycle-test-bar",
            context =>
            {
                Vector3D at = Point(context);
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Bar(at)));
            }
        );
        TestRoutes.Add(
            "POST",
            "/lifecycle-test-pair",
            context =>
            {
                Vector3D at = Point(context);
                double lift = double.Parse(
                    TestRoutes.Query(context, "lift", "0"),
                    System.Globalization.CultureInfo.InvariantCulture
                );
                long owner = long.Parse(TestRoutes.Query(context, "owner", "0"));
                string name = TestRoutes.Query(context, "name", "se2939-station");
                bool medbay = TestRoutes.Query(context, "medbay", "0") == "1";
                bool seat = TestRoutes.Query(context, "seat", "false") == "true";
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => Pair(at, lift, owner, name, medbay, seat))
                );
            }
        );
        TestRoutes.Add(
            "POST",
            "/lifecycle-test-rest",
            context =>
            {
                Vector3D at = Point(context);
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Rest(at)));
            }
        );
        TestRoutes.Add(
            "POST",
            "/lifecycle-test-wrecks",
            context =>
            {
                int count = (int)TestRoutes.Long(context, "count");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Wrecks(count)));
            }
        );
        TestRoutes.Add(
            "POST",
            "/lifecycle-test-move",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                Vector3D by = new(
                    TestRoutes.Double(context, "dx"),
                    TestRoutes.Double(context, "dy"),
                    TestRoutes.Double(context, "dz")
                );
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Move(grid, by)));
            }
        );
        // Gap 12: read off the game thread, so a dormant node's 4 Hz loop doesn't delay the sample.
        TestRoutes.Add(
            "GET",
            "/lifecycle-test-frames",
            context =>
                TestRoutes.Json(
                    context,
                    200,
                    new
                    {
                        frame = Sandbox.Game.World.MySession.Static?.GameplayFrameCounter ?? 0,
                        utcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        dormant = ClusterRuntime.IsDormant,
                        hz = WaitForTargetFrameRateSeams.ClusterTargetFrequency,
                        hasUnits = UnitService.HasUnits,
                    }
                )
        );
        TestRoutes.Add(
            "POST",
            "/lifecycle-test-mark",
            context =>
            {
                string text = TestRoutes.Query(context, "text");
                MyLog.Default?.WriteLineAndConsole("[ClusterTestPlugin] mark: " + text);
                TestRoutes.Json(context, 200, new { marked = text });
            }
        );
        TestRoutes.Add(
            "POST",
            "/lifecycle-test-connect",
            context =>
            {
                long connector = TestRoutes.Long(context, "connector");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Connect(connector)));
            }
        );
        // SE-3026: a player's body as this node has it, for a before and after comparison.
        TestRoutes.Add(
            "GET",
            "/player-belongings-test",
            context =>
            {
                long client = TestRoutes.Long(context, "userId");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => Belongings((ulong)client))
                );
            }
        );
        TestRoutes.Add(
            "POST",
            "/lifecycle-test-close",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        // Like the last block ground off, also with a rotor's other half attached.
                        ((MyCubeGrid)MyEntities.GetEntityById(id)).Close();
                        return new { closed = id };
                    })
                );
            }
        );
        TestRoutes.Add(
            "POST",
            "/lifecycle-test-body",
            context =>
            {
                Vector3D at = Point(context);
                long identity = long.Parse(TestRoutes.Query(context, "identityId", "0"));
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Body(at, identity)));
            }
        );
        TestRoutes.Add(
            "GET",
            "/lifecycle-test-units",
            context =>
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        UnitService
                            .Owned()
                            .Select(row => new
                            {
                                id = row.Unit,
                                epoch = row.Epoch,
                                members = GhostGrids
                                    .UnitGrids(row.Unit)
                                    .Select(grid => new
                                    {
                                        id = grid.EntityId,
                                        name = grid.DisplayName,
                                    })
                                    .ToArray(),
                            })
                            .ToArray()
                    )
                )
        );
        TestRoutes.Add(
            "GET",
            "/lifecycle-test-state",
            context =>
            {
                long[] ids = TestRoutes
                    .Query(context, "ids")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(long.Parse)
                    .ToArray();
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => State(ids)));
            }
        );
        TestRoutes.Add(
            "GET",
            "/lifecycle-test-loose",
            context =>
            {
                var sphere = new BoundingSphereD(
                    Point(context),
                    TestRoutes.Double(context, "radius")
                );
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Loose(sphere)));
            }
        );
    }

    private static Vector3D Point(System.Net.HttpListenerContext context) =>
        new(
            TestRoutes.Double(context, "x"),
            TestRoutes.Double(context, "y"),
            TestRoutes.Double(context, "z")
        );

    private static string Track(out Action<MyEntity> done)
    {
        string token = Guid.NewGuid().ToString("N");
        done = entity =>
            Results.AddOrUpdate(
                token,
                _ => new List<long> { entity?.EntityId ?? 0 },
                (_, list) =>
                {
                    list.Add(entity?.EntityId ?? 0);
                    return list;
                }
            );
        return token;
    }

    /// <summary>What the server does for a client's request to place a block in space, the builder's checks aside.</summary>
    private static object Build(Vector3D at, bool isStatic)
    {
        MyCubeBlockDefinition definition = MyDefinitionManager.Static.GetCubeBlockDefinition(
            new MyDefinitionId(typeof(MyObjectBuilder_CubeBlock), "LargeBlockArmorBlock")
        );
        MatrixD matrix = MatrixD.CreateWorld(at, Vector3D.Forward, Vector3D.Up);
        string token = Track(out Action<MyEntity> done);
        MyCubeBuilder.SpawnFlags flags =
            MyCubeBuilder.SpawnFlags.Default | MyCubeBuilder.SpawnFlags.SpawnAsMaster;
        if (isStatic)
            MyCubeBuilder.SpawnStaticGrid(
                definition,
                null,
                matrix,
                Vector3.Zero,
                MyStringHash.NullOrEmpty,
                flags,
                0,
                done
            );
        else
            // A dynamic grid needs the builder: its position (the character's, in the game) gives the spawn's offset.
            MyCubeBuilder.SpawnDynamicGrid(
                definition,
                MyEntities.GetEntities().OfType<MyCubeGrid>().First(g => g.IsStatic),
                matrix,
                Vector3.Zero,
                MyStringHash.NullOrEmpty,
                0,
                flags,
                0,
                done
            );
        return new { token };
    }

    /// <summary>A client's paste of a three-block grid, as the server runs it (locally invoked, so no rights check).</summary>
    private static object Paste(Vector3D at)
    {
        var builder = new RichTestHarness.GridBuilder("se2939-paste", at, 0);
        builder.Armor(0, 0, 0);
        builder.Armor(1, 0, 0);
        builder.Add<MyObjectBuilder_Reactor>("LargeBlockSmallGenerator", 2, 0, 0);
        MyObjectBuilder_CubeGrid grid = builder.Builder;
        string token = Track(out Action<MyEntity> done);
        var parameters = new MyCubeGrid.MyPasteGridParameters(
            new List<MyObjectBuilder_CubeGrid> { grid },
            false,
            Vector3.Zero,
            true,
            default,
            new List<ulong>()
        );
        parameters.OnPasteFinished = (success, grids) =>
        {
            foreach (MyCubeGrid pasted in grids ?? new List<MyCubeGrid>())
                done(pasted);
            if (!success || grids == null || grids.Count == 0)
                done(null);
        };
        using (MyEventContext.Set(new EndpointId(Sync.MyId), null, true))
            MyCubeGrid.TryPasteGrid_Implementation(parameters);
        return new { token };
    }

    /// <summary>A projector's weld of a rotor base onto <paramref name="gridId"/> past its own checks: the base's
    /// OnBuildSuccess adds the rotor top as a new grid.</summary>
    private static object Weld(long gridId)
    {
        if (
            !MyEntities.TryGetEntityById(gridId, out MyEntity entity)
            || entity is not MyCubeGrid grid
        )
            throw new InvalidOperationException("No grid " + gridId + " on this node");
        var definition = new MyDefinitionId(typeof(MyObjectBuilder_MotorStator), "LargeStator");
        Vector3I cell = grid.Max + new Vector3I(0, 1, 0);
        var location = new MyCubeGrid.MyBlockLocation(
            definition,
            cell,
            cell,
            cell,
            Quaternion.Identity,
            MyEntityIdentifier.AllocateId(),
            0
        );
        HashSet<long> grids = MyEntities
            .GetEntities()
            .OfType<MyCubeGrid>()
            .Select(g => g.EntityId)
            .ToHashSet();
        MyCubeBlockDefinition stator = MyDefinitionManager.Static.GetCubeBlockDefinition(
            definition
        );
        grid.BuildBlockRequestInternal(
            new MyCubeGrid.MyBlockVisuals(0, MyStringHash.NullOrEmpty),
            location,
            MyCubeGrid.CreateBlockObjectBuilder(
                stator,
                cell,
                MyBlockOrientation.Identity,
                location.EntityId,
                0,
                true
            ),
            0,
            true,
            0,
            Sync.MyId,
            isProjection: true
        );
        MySlimBlock built = grid.GetCubeBlock(cell);
        long[] added = MyEntities
            .GetEntities()
            .OfType<MyCubeGrid>()
            .Where(g => !grids.Contains(g.EntityId))
            .Select(g => g.EntityId)
            .ToArray();
        return new
        {
            built = built?.FatBlock?.EntityId ?? 0,
            type = built?.BlockDefinition?.Id.ToString(),
            top = (built?.FatBlock as MyMechanicalConnectionBlockBase)?.TopGrid?.EntityId ?? 0,
            added,
        };
    }

    /// <summary>armor - reactor - armor - armor: removing the reactor splits the grid in two.</summary>
    private static object Bar(Vector3D at)
    {
        var builder = new RichTestHarness.GridBuilder("se2939-bar", at, 0) { IsStatic = true };
        builder.Armor(0, 0, 0);
        builder.Add<MyObjectBuilder_Reactor>("LargeBlockSmallGenerator", 1, 0, 0);
        builder.Armor(2, 0, 0);
        builder.Armor(3, 0, 0);
        var grid = (MyCubeGrid)builder.Build();
        return new
        {
            grid = grid.EntityId,
            middle = grid.GetCubeBlock(new Vector3I(1, 0, 0))?.FatBlock?.EntityId ?? 0,
        };
    }

    /// <summary>A static station with a connector facing up and a ship above it with a connector facing down, the
    /// faces 0.3 m apart (RichTestHarness' gap), not locked.</summary>
    /// <summary>A station and a ship whose connectors are 0.3 m apart, or <paramref name="lift"/> m further: a ship
    /// at rest that close is in the station's unit already (unit.restJoinMeters). With an <paramref name="owner"/> the
    /// ship is that player's and has an antenna and a remote control, and both have a charged battery (SE-3026).</summary>
    private static object Pair(
        Vector3D at,
        double lift,
        long owner,
        string name,
        bool medbay,
        bool seat
    )
    {
        var station = new RichTestHarness.GridBuilder(name, at, owner) { IsStatic = true };
        for (int x = -1; x <= 1; x++)
        for (int z = -1; z <= 1; z++)
            station.Armor(x, 0, z);
        station.Add<MyObjectBuilder_ShipConnector>(
            "Connector",
            0,
            1,
            0,
            new SerializableBlockOrientation(
                Base6Directions.Direction.Up,
                Base6Directions.Direction.Forward
            )
        );
        station.Add<MyObjectBuilder_Reactor>("LargeBlockSmallGenerator", 1, 1, 1);
        var ship = new RichTestHarness.GridBuilder(
            "se2939-ship",
            at + new Vector3D(0, 5.3 + lift, 0),
            owner
        );
        ship.Add<MyObjectBuilder_ShipConnector>(
            "Connector",
            0,
            0,
            0,
            new SerializableBlockOrientation(
                Base6Directions.Direction.Down,
                Base6Directions.Direction.Forward
            )
        );
        ship.Armor(0, 1, 0);
        ship.Add<MyObjectBuilder_Reactor>("LargeBlockSmallGenerator", 0, 2, 0);
        if (seat)
            ship.Add<MyObjectBuilder_Cockpit>("PassengerSeatLarge", 0, 1, 1);
        if (owner != 0)
        {
            ship.Add<MyObjectBuilder_RemoteControl>("LargeBlockRemoteControl", 1, 1, 0);
            var antenna = ship.Add<MyObjectBuilder_RadioAntenna>("LargeBlockRadioAntenna", 0, 3, 0);
            antenna.Enabled = true;
            antenna.BroadcastRadius = 50000f;
            antenna.EnableBroadcasting = true;
            // The reactors of this pair have no fuel.
            ship.Add<MyObjectBuilder_BatteryBlock>(
                "LargeBlockBatteryBlock",
                -1,
                1,
                0
            ).CurrentStoredPower = 3f;
            station
                .Add<MyObjectBuilder_BatteryBlock>("LargeBlockBatteryBlock", -1, 1, -1)
                .CurrentStoredPower = 3f;
        }
        // A base with a respawn point, and a seat in the ship docked to it.
        if (medbay)
        {
            for (int x = 2; x <= 5; x++)
            for (int z = -2; z <= 2; z++)
                station.Armor(x, 0, z);
            station.Add<MyObjectBuilder_MedicalRoom>("LargeMedicalRoom", 3, 1, 0).CustomName =
                name + "-medbay";
            station
                .Add<MyObjectBuilder_BatteryBlock>("LargeBlockBatteryBlock", -1, 1, -1)
                .CurrentStoredPower = 3f;
            ship.Add<MyObjectBuilder_Cockpit>("LargeBlockCockpit", 1, 1, 0);
            ship.Add<MyObjectBuilder_BatteryBlock>(
                "LargeBlockBatteryBlock",
                -1,
                1,
                0
            ).CurrentStoredPower = 3f;
        }
        var stationGrid = (MyCubeGrid)station.Build();
        var shipGrid = (MyCubeGrid)ship.Build();
        return new
        {
            station = stationGrid.EntityId,
            ship = shipGrid.EntityId,
            medbay = stationGrid
                .GetFatBlocks<SpaceEngineers.Game.Entities.Blocks.MyMedicalRoom>()
                .FirstOrDefault()
                ?.EntityId
                ?? 0,
            stationConnector = stationGrid.GetFatBlocks<MyShipConnector>().First().EntityId,
            shipConnector = shipGrid.GetFatBlocks<MyShipConnector>().First().EntityId,
            remote = shipGrid.GetFatBlocks<MyRemoteControl>().FirstOrDefault()?.EntityId ?? 0,
            seat = shipGrid.GetFatBlocks<MyCockpit>().FirstOrDefault()?.EntityId ?? 0,
        };
    }

    /// <summary>A static pad (7x7 large armor) with a powered gravity generator under it, its 40 m field pulling
    /// along -Y, and a small ship (3x3 small blocks with an artificial mass, no gear, no connector) 0.3 m above the
    /// pad: it falls and rests on the pad unlocked. Turns the session's gravity drives on.</summary>
    private static object Rest(Vector3D at)
    {
        var pad = new RichTestHarness.GridBuilder("se2939-pad", at, 0) { IsStatic = true };
        for (int x = -3; x <= 3; x++)
        for (int z = -3; z <= 3; z++)
            pad.Armor(x, 0, z);
        var generator = pad.Add<MyObjectBuilder_GravityGenerator>("", 0, -1, 0);
        generator.FieldSize = new SerializableVector3(40, 40, 40);
        pad.Add<MyObjectBuilder_BatteryBlock>(
            "LargeBlockBatteryBlock",
            2,
            -1,
            0
        ).CurrentStoredPower = 3;
        pad.Add<MyObjectBuilder_Reactor>("LargeBlockSmallGenerator", -2, -1, 0);
        // The pad's top face is 1.25 m above its origin; a small block is 0.5 m.
        var ship = new RichTestHarness.GridBuilder(
            "se2939-rester",
            at + new Vector3D(0, 1.25 + 0.25 + 0.3, 0),
            0
        );
        ship.Builder.GridSizeEnum = MyCubeSize.Small;
        for (int x = -1; x <= 1; x++)
        for (int z = -1; z <= 1; z++)
            if (x != 0 || z != 0)
                ship.Armor(x, 0, z, "SmallBlockArmorBlock");
        // A generator's field pulls a grid only through an artificial mass block, and only with gravity drives
        // allowed (MyGravityGeneratorBase): the ship carries one, at its center, powered by a small battery.
        MySession.Static.Settings.AllowGravityDrives = true;
        ship.Add<MyObjectBuilder_VirtualMass>("VirtualMassSmall", 0, 0, 0);
        ship.Add<MyObjectBuilder_BatteryBlock>(
            "SmallBlockSmallBatteryBlock",
            0,
            1,
            0
        ).CurrentStoredPower = 0.05f;
        MyCubeGrid padGrid = (MyCubeGrid)pad.Build();
        MyCubeGrid shipGrid = (MyCubeGrid)ship.Build();
        return new
        {
            pad = padGrid.EntityId,
            ship = shipGrid.EntityId,
            generator = padGrid
                .GetFatBlocks<MyFunctionalBlock>()
                .Where(b => b.BlockDefinition.Id.TypeId.ToString().EndsWith("GravityGenerator"))
                .Select(b => new { id = b.EntityId, working = b.IsWorking })
                .FirstOrDefault(),
            mass = shipGrid
                .GetFatBlocks<MyFunctionalBlock>()
                .Where(b => b.BlockDefinition.Id.TypeId.ToString().EndsWith("VirtualMass"))
                .Select(b => new { id = b.EntityId, working = b.IsWorking })
                .FirstOrDefault(),
        };
    }

    /// <summary>SE-3463: small unpowered wrecks 2 m above the ground. A planet's gravity lets a body fall asleep; the field
    /// of a gravity generator pushes it every frame.</summary>
    private static object Wrecks(int count)
    {
        MyPlanet planet =
            MyEntities.GetEntities().OfType<MyPlanet>().FirstOrDefault()
            ?? throw new InvalidOperationException("No planet");
        Vector3D center = planet.PositionComp.GetPosition();
        var wrecks = new List<long>();
        for (int i = 0; i < count; i++)
        {
            Vector3D above =
                center + new Vector3D(200 * (i % 4), planet.MaximumRadius, 200 * (i / 4));
            Vector3D ground = planet.GetClosestSurfacePointGlobal(above);
            var wreck = new RichTestHarness.GridBuilder(
                "se3463-wreck",
                ground + Vector3D.Normalize(ground - center) * 2,
                0
            );
            wreck.Builder.GridSizeEnum = MyCubeSize.Small;
            for (int x = -1; x <= 1; x++)
            for (int z = -1; z <= 1; z++)
                wreck.Armor(x, 0, z, "SmallBlockArmorBlock");
            wrecks.Add(((MyCubeGrid)wreck.Build()).EntityId);
        }
        return new { wrecks };
    }

    /// <summary>Moves a grid by an offset and stops it, as a teleport does.</summary>
    private static object Move(long gridId, Vector3D by)
    {
        if (!MyEntities.TryGetEntityById(gridId, out MyCubeGrid grid))
            throw new InvalidOperationException("No grid " + gridId + " on this node");
        MatrixD matrix = grid.WorldMatrix;
        matrix.Translation += by;
        grid.Teleport(matrix);
        if (grid.Physics != null)
        {
            grid.Physics.LinearVelocity = Vector3.Zero;
            grid.Physics.AngularVelocity = Vector3.Zero;
        }
        Vector3D now = grid.PositionComp.GetPosition();
        return new { grid = gridId, position = new[] { now.X, now.Y, now.Z } };
    }

    private static object Connect(long connectorId)
    {
        if (
            !MyEntities.TryGetEntityById(connectorId, out MyEntity entity)
            || entity is not MyShipConnector connector
        )
            throw new InvalidOperationException("No connector " + connectorId + " on this node");
        connector.TryConnect();
        return new
        {
            connector = connectorId,
            connected = connector.Connected,
            other = connector.Other?.EntityId ?? 0,
        };
    }

    private static object Belongings(ulong client)
    {
        MyCharacter body =
            Sandbox
                .Game.World.MySession.Static.Players.GetPlayerById(new MyPlayer.PlayerId(client))
                ?.Character
            ?? throw new InvalidOperationException("Player " + client + " has no body here");
        Vector3D at = body.PositionComp.GetPosition();
        return new
        {
            character = body.EntityId,
            position = new[] { at.X, at.Y, at.Z },
            items = Sandbox
                .Game.Entities.MyEntityExtensions.GetInventory(body)
                .GetItems()
                .Select(item => item.Content.GetId() + " x" + item.Amount)
                .OrderBy(item => item, StringComparer.Ordinal)
                .ToArray(),
        };
    }

    /// <summary>A character standing in space that no player controls: a logged-off player's body.</summary>
    private static object Body(Vector3D at, long identity)
    {
        MyCharacter character = MyCharacter.CreateCharacter(
            MatrixD.CreateWorld(at, Vector3D.Forward, Vector3D.Up),
            Vector3.Zero,
            "se2939-body",
            "Default_Astronaut",
            null,
            null,
            findNearPos: false,
            identityId: identity,
            addDefaultItems: false
        );
        return new
        {
            body = character.EntityId,
            identity = character.GetIdentity()?.IdentityId ?? 0,
            controlled = Sandbox.Game.World.MySession.Static.Players.GetControllingPlayer(character)
                != null,
        };
    }

    private static object Entry(MyEntity entity, long id)
    {
        long unit = UnitService.UnitOf(id);
        return new
        {
            id,
            exists = entity != null && !entity.MarkedForClose,
            type = entity?.GetType().Name,
            name = entity?.DisplayName,
            position = entity == null
                ? null
                : new[]
                {
                    entity.PositionComp.GetPosition().X,
                    entity.PositionComp.GetPosition().Y,
                    entity.PositionComp.GetPosition().Z,
                },
            speed = entity?.Physics?.LinearVelocity.Length() ?? 0f,
            spin = entity?.Physics?.AngularVelocity.Length() ?? 0f,
            active = entity?.Physics?.IsActive ?? false,
            acceleration = entity?.Physics?.LinearAcceleration.Length() ?? 0f,
            unready = entity is MyCubeGrid { Physics: not null } body
                ? OfflineCompensation.Readiness(body)
                : null,
            unit,
            unitGrids = unit != 0 ? UnitService.GridIdsOf(unit) : Array.Empty<long>(),
            isNew = UnitService.NewGrids().Contains(id),
            adoptedBy = GhostGrids.Adopted.TryGetValue(id, out long by) ? by : 0,
            group = entity is MyCubeGrid grid
                ? MyCubeGridGroups
                    .Static.Physical.GetGroupNodes(grid)
                    .Select(g => g.EntityId)
                    .OrderBy(x => x)
                    .ToArray()
                : Array.Empty<long>(),
        };
    }

    private static object State(long[] ids) =>
        new
        {
            entities = ids.Select(id => Entry(MyEntities.GetEntityById(id), id)).ToArray(),
            lifecycle = GhostGrids.LifecycleStatus(),
        };

    private static object Loose(BoundingSphereD sphere)
    {
        List<MyEntity> found = MyEntities.GetTopMostEntitiesInSphere(ref sphere);
        object[] rows = found
            .Where(entity =>
                !entity.MarkedForClose
                && (
                    GhostGrids.IsLooseEntity(entity)
                    || entity is MyCharacter
                    || entity is MyCubeGrid { Save: true }
                        && !GhostGrids.IsGhost(entity as MyCubeGrid)
                )
            )
            .Select(entity => Entry(entity, entity.EntityId))
            .ToArray();
        found.Clear();
        return new { loose = rows };
    }
}
