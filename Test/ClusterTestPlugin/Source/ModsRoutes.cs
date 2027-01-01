using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using ClusterPlugin;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Entities.Cube;
using SpaceEngineers.Game.Entities.Blocks;
using VRage;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.Entity;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>SE-3168 (mods_flip_scenario.py): a ship with the blocks that the live world's mods put logic on, and what these
/// mods know of it. The mods are the Workshop's own; the routes read them by reflection.</summary>
internal static class ModsRoutes
{
    private const BindingFlags All =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly Dictionary<string, Type> Types = new();

    /// <summary>The type of a mod's script, by its full name.</summary>
    private static Type ModType(string name)
    {
        if (Types.TryGetValue(name, out Type type))
            return type;
        type = AppDomain
            .CurrentDomain.GetAssemblies()
            .Where(assembly => !assembly.IsDynamic || assembly.GetName().Name.Contains(".sbm"))
            .Select(assembly => assembly.GetType(name))
            .LastOrDefault(found => found != null);
        if (type != null)
            Types[name] = type;
        return type;
    }

    private static object Get(Type type, object target, string field)
    {
        for (Type at = type; at != null; at = at.BaseType)
            if (at.GetField(field, All | BindingFlags.DeclaredOnly) is { } info)
                return info.GetValue(target);
            else if (at.GetProperty(field, All | BindingFlags.DeclaredOnly) is { } property)
                return property.GetValue(target);
        return null;
    }

    public static void Register()
    {
        // POST /mods-ship?x=&y=&z=&computer=0|1: a ship of two grids with a pilot, nobody's. Trade Lanes turns a grid with
        // its lane computer into a station.
        TestRoutes.Add(
            "POST",
            "/mods-ship",
            context =>
            {
                Vector3D at = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                bool computer = TestRoutes.Double(context, "computer") != 0;
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Ship(at, computer)));
            }
        );
        // POST /mods-top?grid=: puts the rotor's top on, once the ship is in the world.
        TestRoutes.Add(
            "POST",
            "/mods-top",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        MyMechanicalConnectionBlockBase rotor = Grid(id)
                            .GetFatBlocks<MyMechanicalConnectionBlockBase>()
                            .First();
                        rotor.RecreateTop(
                            null,
                            MyMechanicalConnectionBlockBase.MyTopBlockSize.Normal,
                            true
                        );
                        return new { };
                    })
                );
            }
        );
        // GET /mods-state?grid=: the mods' logic on the ship and what the mods keep of it elsewhere.
        TestRoutes.Add(
            "GET",
            "/mods-state",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => State(id)));
            }
        );
        // POST /mods-data?grid=&text=: custom data of the remote control.
        TestRoutes.Add(
            "POST",
            "/mods-data",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                string text = TestRoutes.Query(context, "text", "");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        ((Sandbox.ModAPI.IMyTerminalBlock)Remote(id)).CustomData = text;
                        return new { };
                    })
                );
            }
        );
        // POST /mods-owner?grid=&index=0|1: all blocks of the ship go to one of two owners whose ids are next to each other.
        TestRoutes.Add(
            "POST",
            "/mods-owner",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                int index = (int)TestRoutes.Double(context, "index");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        long[] ids = Sandbox
                            .Game.World.MySession.Static.Players.GetAllIdentities()
                            .Select(identity => identity.IdentityId)
                            .OrderBy(x => x)
                            .ToArray();
                        int first = Enumerable
                            .Range(0, ids.Length - 1)
                            .MinBy(i => ids[i + 1] - ids[i]);
                        long owner = ids[first + index];
                        foreach (MyTerminalBlock block in Grids(id).SelectMany(Terminals))
                            block.ChangeOwner(owner, MyOwnershipShareModeEnum.Faction);
                        return new { owner = owner.ToString() };
                    })
                );
            }
        );
        // POST /mods-push?grid=&mps=: the ship flies that fast along x, its dampeners off.
        TestRoutes.Add(
            "POST",
            "/mods-push",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                float mps = (float)TestRoutes.Double(context, "mps");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        foreach (MyCubeGrid grid in Grids(id))
                        {
                            grid.EnableDampingInternal(false, true);
                            grid.Physics.LinearVelocity = new Vector3(mps, 0, 0);
                            grid.Physics.AngularVelocity = Vector3.Zero;
                        }
                        return new { };
                    })
                );
            }
        );
        // POST /mods-lane?grid=&length=&mps=: Trade Lanes takes the ship through a lane of that length along x.
        TestRoutes.Add(
            "POST",
            "/mods-lane",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                double length = TestRoutes.Double(context, "length");
                float mps = (float)TestRoutes.Double(context, "mps");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        MyCubeGrid grid = Grid(id);
                        object logic = Logic(grid)
                            .Single(x => x.GetType().Name == "CustomGridLogic");
                        Vector3D exit =
                            grid.PositionComp.WorldAABB.Center + Vector3D.Right * length;
                        MatrixD ring = MatrixD.CreateWorld(exit, Vector3D.Right, Vector3D.Up);
                        var box = new MyOrientedBoundingBoxD(
                            exit,
                            new Vector3D(30),
                            Quaternion.CreateFromRotationMatrix(ring)
                        );
                        DampenersOff(id);
                        logic.GetType().GetMethod("EnterLane", All).Invoke(logic, [ring, box, mps]);
                        return new { exit = exit.X };
                    })
                );
            }
        );
        // POST /mods-launch?station=&grid=: the station's lane computer takes the ship, as it does one that has docked.
        TestRoutes.Add(
            "POST",
            "/mods-launch",
            context =>
            {
                long station = TestRoutes.Long(context, "station");
                long id = TestRoutes.Long(context, "grid");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        DampenersOff(id);
                        object computer = LaneComputer(Grids(station));
                        Type type = computer.GetType();
                        var rings = (List<MyEntity>)Get(type, computer, "LaneGates");
                        object ring = ((IDictionary)Get(type, computer, "LaneDataDict"))[rings[0]];
                        ring.GetType().GetField("GridInWaitingLine").SetValue(ring, Grid(id));
                        ring.GetType().GetField("GridMergeStage").SetValue(ring, 3);
                        return new { exit = rings[^1].PositionComp.GetPosition().X };
                    })
                );
            }
        );
        // POST /mods-fail?times=: the stand-in mod (KeepViewRoutes) throws in its next inits.
        TestRoutes.Add(
            "POST",
            "/mods-fail",
            context =>
            {
                KeepViewRoutes.FailInits = (int)TestRoutes.Double(context, "times");
                TestRoutes.Json(context, 200, new { });
            }
        );
    }

    private static MyCubeGrid Grid(long id) =>
        MyEntities.GetEntityById(id) as MyCubeGrid
        ?? throw new InvalidOperationException("No grid " + id + " on this node");

    private static List<MyCubeGrid> Grids(long id)
    {
        MyCubeGrid grid = Grid(id);
        return MyCubeGridGroups
                .Static.Mechanical.GetGroup(grid)
                ?.Nodes.Select(node => node.NodeData)
                .ToList()
            ?? [grid];
    }

    private static void DampenersOff(long id)
    {
        Remote(id).ControlThrusters = true;
        Grid(id).EnableDampingInternal(false, true);
    }

    private static IEnumerable<MyTerminalBlock> Terminals(MyCubeGrid grid) =>
        grid.GetFatBlocks<MyTerminalBlock>().Where(block => block.IDModule != null);

    private static object LaneComputer(IEnumerable<MyCubeGrid> grids) =>
        grids
            .SelectMany(grid => grid.GetFatBlocks())
            .SelectMany(block => Logic(block))
            .FirstOrDefault(x => x.GetType().Name == "TradeLaneComputerBlockLogic");

    /// <summary>Where the ship's lane leads and its rings, also those in the world: a logic that ended must not leave its
    /// own.</summary>
    private static string Lane(List<MyCubeGrid> grids)
    {
        if (LaneComputer(grids) is not { } computer)
            return null;
        Type type = computer.GetType();
        var rings = (List<MyEntity>)Get(type, computer, "LaneGates");
        Vector3D at = grids[0].PositionComp.GetPosition();
        int world = MyEntities
            .GetEntities()
            .Count(entity =>
                entity.GetType() == typeof(MyEntity)
                && !entity.MarkedForClose
                && Vector3D.Distance(entity.PositionComp.GetPosition(), at) < 90000
            );
        return $"target={Get(type, computer, "HasTarget")} {Get(type, computer, "TargetPosition")} "
            + $"speed={Get(type, computer, "SuperluminalSpeed")} rings={rings.Count} world={world} "
            + $"last={(rings.Count == 0 ? 0 : Math.Round(rings[^1].PositionComp.GetPosition().X))}";
    }

    private static MyRemoteControl Remote(long id) =>
        Grid(id).GetFatBlocks<MyRemoteControl>().First();

    private static IEnumerable<object> Logic(MyEntity entity)
    {
        MyGameLogicComponent logic = entity.GameLogic;
        if (logic == null || logic is MyNullGameLogicComponent)
            return [];
        return logic is MyCompositeGameLogicComponent composite
            ? composite.m_logicComponents
            : [logic];
    }

    private static object State(long id)
    {
        if (MyEntities.GetEntityById(id) is not MyCubeGrid main)
            return new { present = false };
        List<MyCubeGrid> grids = Grids(id);
        List<MyEntity> parts = grids
            .Concat<MyEntity>(grids.SelectMany(grid => grid.GetFatBlocks()))
            .ToList();
        var logic = parts.SelectMany(part => Logic(part)).ToList();
        object lane = Logic(main).FirstOrDefault(x => x.GetType().Name == "CustomGridLogic");

        // Relative Top Speed: grids it knows.
        object speed =
            Sandbox.Game.World.MySession.Static.m_sessionComponents.Values.FirstOrDefault(x =>
                x.GetType().FullName == "RelativeTopSpeed.RelativeTopSpeed"
            );
        var limited = ((IEnumerable)Get(speed?.GetType(), speed, "grids"))
            ?.Cast<MyCubeGrid>()
            .ToList();
        // MES: its records of the grids, the behaviors on the remote control.
        Type manager = ModType("ModularEncountersSystems.Entities.GridManager");
        var records = ((IEnumerable)Get(manager, null, "Grids"))
            ?.Cast<object>()
            .Where(record => record != null)
            .ToList();
        // ToolCore: its record of each grid.
        Type tools = ModType("ToolCore.Session.ToolSession");
        object session = Get(tools, null, "Instance");
        var tooled =
            session == null ? null : Get(session.GetType(), session, "GridMap") as IEnumerable;
        // Trade Lanes: the ships it lets fly faster.
        Type computer = ModType("Psycho.TradeLanes.TradeLaneComputerBlockLogic");
        var ignored = (Get(computer, null, "GridIgnore") as IEnumerable)
            ?.Cast<MyCubeGrid>()
            .ToList();

        var mine = new HashSet<object>(grids);
        int Known(IEnumerable<object> found) => found?.Count(mine.Contains) ?? -1;
        return new
        {
            present = true,
            ghost = ClusterPlugin.GhostGrids.IsGhost(main),
            grids = grids.Count,
            blocks = grids.Sum(grid => grid.BlocksCount),
            entity = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(main),
            position = main.PositionComp.GetPosition().X,
            speed = main.Physics?.LinearVelocity.Length() ?? 0,
            body = $"static={main.IsStatic} enabled={main.Physics?.Enabled} active={main.Physics?.RigidBody?.IsActive} fixed={main.Physics?.RigidBody?.IsFixed} mass={main.Physics?.Mass} ghost={GhostGrids.IsGhost(main)}",
            pilots = grids
                .SelectMany(grid => grid.GetFatBlocks<MyCockpit>())
                .Count(seat => seat.Pilot != null),
            attached = grids
                .SelectMany(grid => grid.GetFatBlocks<MyMechanicalConnectionBlockBase>())
                .Count(block => block.TopBlock != null),
            data = Remote(id).CustomData,
            // Each type of logic and how many there are, and whether each has its entity.
            logic = logic
                .GroupBy(x => x.GetType().FullName)
                .OrderBy(group => group.Key, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Count()),
            closedLogic = logic
                .OfType<MyGameLogicComponent>()
                .Count(x => x.MarkedForClose || x.Closed),
            // The light's custom data is what the stand-in mod counts, one every 100 frames.
            counted = int.Parse(
                (
                    (Sandbox.ModAPI.IMyTerminalBlock)main.GetFatBlocks<MyInteriorLight>().First()
                ).CustomData
            ),
            storage = Stored(
                parts.Where(part => part is not MyInteriorLight),
                key => key != MesNpcData
            ),
            // MES writes it anew for each new grid.
            mesData = Stored(parts, key => key == MesNpcData),
            // Logic the game updates more than once in a frame, or still updates without an entity.
            updates = Updated()
                .GroupBy(x => x)
                .Where(group => group.Count() > 1 || group.Key.Item2.Entity == null)
                .Select(group =>
                    group.Key.Item1
                    + " "
                    + group.Key.Item2.GetType().FullName
                    + " x"
                    + group.Count()
                )
                .Distinct()
                .ToArray(),
            // Handlers of a mod's logic that is not on the ship any more.
            stale = parts
                .SelectMany(part => Stale(part, new HashSet<object>(logic)))
                .Distinct()
                .ToArray(),
            laneOf = Lane(grids),
            owners = grids
                .SelectMany(Terminals)
                .GroupBy(block => block.IDModule.Owner + "/" + block.IDModule.ShareMode)
                .OrderBy(group => group.Key, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Count()),
            transit = lane != null && Get(lane.GetType(), lane, "Transit") != null,
            laneIgnored = Known(ignored),
            laneIgnoredAll = ignored?.Count ?? -1,
            speedKnown = Known(limited),
            speedClosed = limited?.Count(grid => grid.Closed) ?? -1,
            mesKnown = records == null
                ? -1
                : records.Count(record =>
                    Get(record.GetType(), record, "CubeGrid") is { } grid && mine.Contains(grid)
                ),
            mesPhysics = records == null
                ? -1
                : records.Count(record =>
                    Get(record.GetType(), record, "CubeGrid") is { } grid
                    && mine.Contains(grid)
                    && Equals(Get(record.GetType(), record, "HasPhysics"), true)
                ),
            toolKnown = tooled == null
                ? -1
                : tooled
                    .Cast<object>()
                    .Count(pair => mine.Contains(Get(pair.GetType(), pair, "Key"))),
        };
    }

    private static IEnumerable<(string, MyGameLogicComponent)> Updated()
    {
        MyGameLogic.m_componentsForUpdateOnce.ApplyChanges();
        MyGameLogic.m_componentsForUpdate.List.ApplyChanges();
        MyGameLogic.m_componentsForUpdate10.List.ApplyChanges();
        MyGameLogic.m_componentsForUpdate100.List.ApplyChanges();
        return MyGameLogic
            .m_componentsForUpdateOnce.Select(x => ("once", x))
            .Concat(MyGameLogic.m_componentsForUpdate.List.Select(x => ("1", x)))
            .Concat(MyGameLogic.m_componentsForUpdate10.List.Select(x => ("10", x)))
            .Concat(MyGameLogic.m_componentsForUpdate100.List.Select(x => ("100", x)));
    }

    private static readonly Guid MesNpcData = new("29ffd684-13d7-4045-bf76-cd48bf80e36a");

    private static string[] Stored(IEnumerable<MyEntity> parts, Func<Guid, bool> wanted) =>
        parts
            .Where(part => part.Storage != null)
            .SelectMany(part =>
                ((Sandbox.Game.EntityComponents.MyModStorageComponent)part.Storage)
                    .Storage.Where(pair => wanted(pair.Key))
                    .Select(pair => part.EntityId + "/" + pair.Key + "=" + Hash(pair.Value))
            )
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();

    /// <summary>Events of the entity that call a mod's logic that ended.</summary>
    private static IEnumerable<string> Stale(MyEntity entity, HashSet<object> live)
    {
        for (Type at = entity.GetType(); at != null && at != typeof(object); at = at.BaseType)
            foreach (
                FieldInfo field in at.GetFields(
                    BindingFlags.Instance
                        | BindingFlags.Public
                        | BindingFlags.NonPublic
                        | BindingFlags.DeclaredOnly
                )
            )
                if (
                    typeof(Delegate).IsAssignableFrom(field.FieldType)
                    && field.GetValue(entity) is Delegate handlers
                )
                    foreach (Delegate handler in handlers.GetInvocationList())
                        if (
                            handler.Target is MyGameLogicComponent logic
                            && !live.Contains(logic)
                            && (logic.MarkedForClose || logic.Closed)
                        )
                            yield return at.Name + "." + field.Name + " -> " + logic.GetType().Name;
    }

    private static object Ship(Vector3D at, bool computer)
    {
        var builder = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeGrid>();
        builder.GridSizeEnum = MyCubeSize.Large;
        builder.CreatePhysics = true;
        builder.PersistentFlags =
            MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.CastShadows;
        builder.PositionAndOrientation = new MyPositionAndOrientation(
            at,
            Vector3D.Forward,
            Vector3D.Up
        );
        builder.DisplayName = "mods-ship";
        T Add<T>(string subtype, int x, int y, string name = null)
            where T : MyObjectBuilder_CubeBlock, new()
        {
            T block = MyObjectBuilderSerializerKeen.CreateNewObject<T>(subtype);
            block.Min = new SerializableVector3I(x, y, 0);
            block.ShareMode = MyOwnershipShareModeEnum.All;
            if (block is MyObjectBuilder_TerminalBlock terminal && name != null)
                terminal.CustomName = name;
            if (block is MyObjectBuilder_FunctionalBlock functional)
                functional.Enabled = true;
            builder.CubeBlocks.Add(block);
            return block;
        }
        for (int x = 0; x < 24; x++)
            Add<MyObjectBuilder_CubeBlock>("LargeBlockArmorBlock", x, 0);
        foreach (int x in new[] { 0, 23 })
            Add<MyObjectBuilder_BatteryBlock>("LargeBlockBatteryBlock", x, 1).CurrentStoredPower =
                3f;
        if (computer)
            Add<MyObjectBuilder_BatteryBlock>("TradeLaneComputer", 2, 1, "lane");
        Add<MyObjectBuilder_RemoteControl>("LargeBlockRemoteControl", 4, 1, "remote");
        Add<MyObjectBuilder_AirVent>("", 6, 1, "vent");
        Add<MyObjectBuilder_OreDetector>("LargeOreDetector", 8, 1, "ore");
        Add<MyObjectBuilder_ConveyorSorter>("OctahedronFilamentWelder", 10, 1, "filament");
        Add<MyObjectBuilder_InteriorLight>("SmallLight", 12, 1, "mod");
        Add<MyObjectBuilder_TransponderBlock>("LargeBlockTransponder", 14, 1, "transponder");
        Add<MyObjectBuilder_Gyro>("LargeBlockGyro", 16, 1);
        Add<MyObjectBuilder_MotorAdvancedStator>("LargeAdvancedStator", 18, 1, "rotor");
        Add<MyObjectBuilder_Cockpit>("LargeBlockCockpit", 21, 1, "seat");
        // The game writes the dampeners of a ship with a thruster only.
        Add<MyObjectBuilder_Thrust>("LargeBlockSmallThrust", 22, 1);
        if (MyEntities.CreateFromObjectBuilderAndAdd(builder, false) is not MyCubeGrid grid)
            throw new InvalidOperationException("No ship was made");
        foreach (MyInteriorLight light in grid.GetFatBlocks<MyInteriorLight>())
            ((Sandbox.ModAPI.IMyTerminalBlock)light).CustomData = "7";
        foreach (var block in grid.GetFatBlocks<MyBatteryBlock>())
            if (block.BlockDefinition.Id.SubtypeName == "TradeLaneComputer")
                ((Sandbox.ModAPI.IMyTerminalBlock)block).CustomData =
                    $"TLID:7\nSpeed:1000\nTarget:GPS:exit:{at.X + 60000}:{at.Y}:{at.Z}:";
        MyCockpit seat = grid.GetFatBlocks<MyCockpit>().First();
        MyCharacter pilot = MyCharacter.CreateCharacter(
            seat.WorldMatrix,
            Vector3.Zero,
            "mods-pilot",
            "Default_Astronaut",
            null,
            null,
            findNearPos: false,
            addDefaultItems: false
        );
        seat.AttachPilot(pilot, 0, storeOriginalPilotWorld: false);
        return new { grid = grid.EntityId, blocks = grid.BlocksCount };
    }

    /// <summary>The same on every node, unlike GetHashCode.</summary>
    private static uint Hash(string text) =>
        text.Aggregate(2166136261u, (hash, c) => (hash ^ c) * 16777619u);
}
