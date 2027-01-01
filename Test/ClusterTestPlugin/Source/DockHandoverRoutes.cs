using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Engine.Physics;
using Sandbox.Engine.Voxels;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using SpaceEngineers.Game.Entities.Blocks;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRageMath;
using IMyLandingGear = SpaceEngineers.Game.ModAPI.IMyLandingGear;
using IMyShipConnector = Sandbox.ModAPI.IMyShipConnector;

namespace ClusterTestPlugin;

/// <summary>
/// SE-2432: grids held by a connector, a landing gear or a magnetic plate, and one resting unlocked, on the floor of a
/// planet pit, across a handover. The pit comes from /voxel-fence-test-site with the direction (0,1,0), so the floor
/// is level and gravity points along -Y, the grids' default down.
/// </summary>
internal static class DockHandoverRoutes
{
    public static void Register()
    {
        // POST /dock-handover-test-spawn?x=&y=&z=[&static=false][&first=docked|geared]
        // [&tail=true] - (x,y,z) is the site's spawn point, 4 m above the pit
        // floor. A 7x7 base slab on the floor, static like a station pad unless static=false, carries a connector with
        // a ship above it (docked), a landing gear grid (geared), a magnetic plate grid (plate) and two loose armor
        // ships (resting, resting2); two landing gear grids stand on the rock beside it (voxelGear, voxelGear2).
        // Nothing is linked yet: the scenario connects and locks once all rest. first= is the grid that is built
        // first: it has the lowest entity id and becomes the root of their unit (SE-3458). tail= puts a third ship on a
        // connector on top of the docked one.
        TestRoutes.Add(
            "POST",
            "/dock-handover-test-spawn",
            context =>
            {
                var spawn = new Vector3D(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                bool isStatic = TestRoutes.Query(context, "static", "true") != "false";
                string first = TestRoutes.Query(context, "first", "base");
                bool tail = TestRoutes.Query(context, "tail", "") == "true";
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => Spawn(spawn, isStatic, first, tail))
                );
            }
        );
        // POST /dock-handover-test-cold-relock - SE-2572: a grid arrives with its gear locked to a planet sector that
        // this node has not created (or closed again), in a spot no Havok world covers, and the thaw's relock runs at
        // once, as in RestoreFrozen. The spot is the first planet surface point, over 26 directions from the planet's
        // center, that no Havok world's creation box reaches, has no sector and was not used by an earlier call.
        TestRoutes.Add(
            "POST",
            "/dock-handover-test-cold-relock",
            context => TestRoutes.Json(context, 200, TestRoutes.OnGameThread(ColdRelock))
        );
        // POST /gear-test-spawn?x=&y=&z=&name= - a ship of three armor blocks with a landing gear under them, the gear's
        // lock face 6.25 m below (x,y,z).
        TestRoutes.Add(
            "POST",
            "/gear-test-spawn",
            context =>
            {
                var ship = new RichTestHarness.GridBuilder(
                    TestRoutes.Query(context, "name", "gear-ship"),
                    new Vector3D(
                        TestRoutes.Double(context, "x"),
                        TestRoutes.Double(context, "y"),
                        TestRoutes.Double(context, "z")
                    ),
                    0
                );
                for (int z = 0; z <= 2; z++)
                    ship.Armor(0, 0, z);
                ship.Add<MyObjectBuilder_LandingGear>("LargeBlockLandingGear", 0, -2, 0).AutoLock =
                    false;
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => new { grid = ship.Build().EntityId })
                );
            }
        );
        // POST /gear-test-lock?grid=&on=true|false - locks or unlocks the grid's gears as a player does.
        TestRoutes.Add(
            "POST",
            "/gear-test-lock",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                bool on = TestRoutes.Query(context, "on", "true") == "true";
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
                        foreach (var gear in grid.GetFatBlocks().OfType<IMyLandingGear>())
                            if (on)
                                gear.Lock();
                            else
                                gear.Unlock();
                        return State(new[] { id }, 0);
                    })
                );
            }
        );
        // POST /dock-connect-test?connector= - SE-3458: docks the connector with the one it faces, and is the one of the
        // two that holds the link (the game's "master").
        TestRoutes.Add(
            "POST",
            "/dock-connect-test",
            context =>
            {
                long id = TestRoutes.Long(context, "connector");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Dock(id)));
            }
        );
        // POST /dock-far-test?ship=&base=&meters= - SE-3458: both grids are built again from their own saves, docked to
        // each other, with the ship that far off: what a save has after the link was lost.
        TestRoutes.Add(
            "POST",
            "/dock-far-test",
            context =>
            {
                long[] ids = [TestRoutes.Long(context, "ship"), TestRoutes.Long(context, "base")];
                double meters = TestRoutes.Double(context, "meters");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Apart(ids, meters)));
            }
        );
        // POST /dock-break-test?grid=&meters= - SE-3458: the links of the grid's docked connectors and locked gears leave
        // the Havok world, as the fault left them, and the grid moves that far along X. Its grid's body still lists a lost
        // link and adds it when it comes into a Havok world again. The move can do that too, and the link would pull the
        // grid back before the node's check sees the two apart, so a grid that is moved loses it from the list as well.
        TestRoutes.Add(
            "POST",
            "/dock-break-test",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                double meters = TestRoutes.Double(context, "meters");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Break(id, meters)));
            }
        );
        // POST /dock-unlock-test?connector= - SE-3458: undocks it, as a player's unlock does.
        TestRoutes.Add(
            "POST",
            "/dock-unlock-test",
            context =>
            {
                long id = TestRoutes.Long(context, "connector");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var block = (MyShipConnector)MyEntities.GetEntityById(id);
                        block.TryDisconnect();
                        return new { connected = block.Connected };
                    })
                );
            }
        );
        // POST /dock-reenter-test?grid= - SE-3458: the grid's body leaves its Havok world and comes back, as when the game
        // moves it to another one in flight.
        TestRoutes.Add(
            "POST",
            "/dock-reenter-test",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        MyPhysicsBody body = ((MyCubeGrid)MyEntities.GetEntityById(id)).Physics;
                        (Havok.HkWorld world, ulong cluster) = (
                            body.HavokWorld,
                            body.ClusterObjectID
                        );
                        body.Deactivate(world);
                        body.Activate(world, cluster);
                        return new { entered = body.IsInWorld };
                    })
                );
            }
        );
        // POST /dock-jump-test?grid=&meters= - SE-3458: the end of a jump, 10 s of charging left out: the grid and all that
        // is docked to it go that far along Z.
        TestRoutes.Add(
            "POST",
            "/dock-jump-test",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                double meters = TestRoutes.Double(context, "meters");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
                        MatrixD to = grid.WorldMatrix;
                        to.Translation += new Vector3D(0, 0, meters);
                        grid.Teleport(to);
                        return new { position = V(grid.WorldMatrix.Translation) };
                    })
                );
            }
        );
        // POST /dock-speed-test?grids=a,b,..&speed= - SE-3458: all of them fly down from one frame on, away from the
        // loose ships on the base, and no gear comes off.
        TestRoutes.Add(
            "POST",
            "/dock-speed-test",
            context =>
            {
                string[] ids = TestRoutes.Query(context, "grids").Split(',');
                var speed = new Vector3(0, -(float)TestRoutes.Double(context, "speed"), 0);
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        foreach (string id in ids)
                            ((MyCubeGrid)MyEntities.GetEntityById(long.Parse(id)))
                                .Physics
                                .LinearVelocity = speed;
                        return new { grids = ids.Length };
                    })
                );
            }
        );
        // POST /dock-check-cost-test?rounds= - SE-3458: what the unit pass' check of all locks costs on this node, in
        // microseconds.
        TestRoutes.Add(
            "POST",
            "/dock-check-cost-test",
            context =>
            {
                int rounds = (int)TestRoutes.Long(context, "rounds");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => CheckCost(rounds)));
            }
        );
        // POST /dock-outdated-test?grid= - SE-3458: the kept ghost of the grid counts as outdated, so the start of its unit
        // builds it again between the others.
        TestRoutes.Add(
            "POST",
            "/dock-outdated-test",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        ClusterPlugin.GhostGrids.Ghosts[id].Stale = "test";
                        return new { outdated = id };
                    })
                );
            }
        );
        // POST /dock-convert-test?grid= - SE-3458: "Convert to station", which makes the grid's physics anew.
        TestRoutes.Add(
            "POST",
            "/dock-convert-test",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
                        grid.ConvertToStatic();
                        return new { isStatic = grid.IsStatic };
                    })
                );
            }
        );
        // GET /dock-handover-test-state?grids=a,b,..&base= - each grid's pose, motion, connectors and gears, and its
        // pose in the base grid's frame.
        TestRoutes.Add(
            "GET",
            "/dock-handover-test-state",
            context =>
            {
                long[] ids = TestRoutes
                    .Query(context, "grids")
                    .Split(',')
                    .Select(long.Parse)
                    .ToArray();
                long baseId = long.Parse(TestRoutes.Query(context, "base", "0"));
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => State(ids, baseId)));
            }
        );
    }

    private static object Spawn(Vector3D spawn, bool isStatic, string first, bool tail)
    {
        Vector3D floor = spawn - new Vector3D(0, 4, 0);
        Vector3D origin = floor + new Vector3D(0, 1.45, 0);

        var slab = new RichTestHarness.GridBuilder("se2432-base", origin, 0)
        {
            IsStatic = isStatic,
        };
        for (int x = -3; x <= 3; x++)
        for (int z = -3; z <= 3; z++)
            slab.Armor(x, 0, z, "LargeHeavyBlockArmorBlock");
        // The connector's connect face is its Forward face: point it up.
        slab.Add<MyObjectBuilder_ShipConnector>(
            "Connector",
            0,
            1,
            0,
            Facing(Base6Directions.Direction.Up)
        );
        slab.Add<MyObjectBuilder_Reactor>("LargeBlockSmallGenerator", -3, 1, 3); // the corner, clear of resting2

        // Connector faces 0.3 m apart, the same gap as RichTestHarness' connector pair.
        var docked = new RichTestHarness.GridBuilder(
            "se2432-docked",
            origin + new Vector3D(0, 5.3, 0),
            0
        );
        docked.Add<MyObjectBuilder_ShipConnector>(
            "Connector",
            0,
            0,
            0,
            Facing(Base6Directions.Direction.Down)
        );
        docked.Armor(0, 1, 0);
        docked.Add<MyObjectBuilder_Reactor>("LargeBlockSmallGenerator", 0, 2, 0);
        // A seat for the client: the live report was a player in his docked miner.
        docked.Armor(1, 1, 0);
        docked.Add<MyObjectBuilder_Cockpit>("LargeBlockCockpit", 1, 2, 0);
        RichTestHarness.GridBuilder third = null;
        if (tail)
        {
            docked.Add<MyObjectBuilder_ShipConnector>(
                "Connector",
                0,
                3,
                0,
                Facing(Base6Directions.Direction.Up)
            );
            third = new RichTestHarness.GridBuilder(
                "se3458-tail",
                origin + new Vector3D(0, 15.6, 0),
                0
            );
            third.Add<MyObjectBuilder_ShipConnector>(
                "Connector",
                0,
                0,
                0,
                Facing(Base6Directions.Direction.Down)
            );
            third.Armor(0, 1, 0);
            third.Add<MyObjectBuilder_Reactor>("LargeBlockSmallGenerator", 0, 2, 0);
        }

        // The gear (1x2x3) hangs under a row of armor; its lock face is its bottom.
        var geared = new RichTestHarness.GridBuilder(
            "se2432-geared",
            origin + new Vector3D(5, 7.7, -7.5),
            0
        );
        for (int z = 0; z <= 2; z++)
            geared.Armor(0, 0, z);
        geared.Add<MyObjectBuilder_LandingGear>("LargeBlockLandingGear", 0, -2, 0).AutoLock = false;

        var plate = new RichTestHarness.GridBuilder(
            "se2432-plate",
            origin + new Vector3D(-7.75, 7.7, -7.75),
            0
        );
        for (int x = 0; x <= 2; x++)
        for (int z = 0; z <= 2; z++)
            plate.Armor(x, 0, z);
        plate.Add<MyObjectBuilder_LandingGear>("LargeBlockMagneticPlate", 0, -2, 0).AutoLock =
            false;

        var resting = new RichTestHarness.GridBuilder(
            "se2432-resting",
            origin + new Vector3D(5.5, 2.7, 5.5),
            0
        );
        for (int x = -1; x <= 1; x++)
        for (int z = -1; z <= 1; z++)
            resting.Armor(x, 0, z);

        // A second resting ship and a second gear on the rock: a staged load adds whole physical groups in an order
        // of its own, so two of each make it likely that one arrives before what it stands on (SE-2432).
        // 2x2 (x -6.15..-1.15, z 1.35..6.35), 0.1 m clear of the connector and the reactor.
        var resting2 = new RichTestHarness.GridBuilder(
            "se2432-resting2",
            origin + new Vector3D(-4.9, 2.7, 2.6),
            0
        );
        for (int x = 0; x <= 1; x++)
        for (int z = 0; z <= 1; z++)
            resting2.Armor(x, 0, z);

        var voxelGear2 = new RichTestHarness.GridBuilder(
            "se2432-voxelgear2",
            new Vector3D(origin.X - 13, floor.Y + 6.45, origin.Z + 5),
            0
        );
        for (int z = 0; z <= 2; z++)
            voxelGear2.Armor(0, 0, z);
        voxelGear2.Add<MyObjectBuilder_LandingGear>("LargeBlockLandingGear", 0, -2, 0).AutoLock =
            false;

        var voxelGear = new RichTestHarness.GridBuilder(
            "se2432-voxelgear",
            new Vector3D(origin.X + 13, floor.Y + 6.45, origin.Z - 2.5),
            0
        );
        for (int z = 0; z <= 2; z++)
            voxelGear.Armor(0, 0, z);
        voxelGear.Add<MyObjectBuilder_LandingGear>("LargeBlockLandingGear", 0, -2, 0).AutoLock =
            false;

        MyEntity dockedGrid = first == "docked" ? docked.Build() : null,
            gearedGrid = first == "geared" ? geared.Build() : null,
            baseGrid = slab.Build();
        dockedGrid ??= docked.Build();
        gearedGrid ??= geared.Build();
        var uranium = RichTestHarness.NewItem<MyObjectBuilder_Ingot>("Uranium");
        RichTestHarness.Fill<MyReactor>(baseGrid, (uranium, 10));
        RichTestHarness.Fill<MyReactor>(dockedGrid, (uranium, 10));
        MyEntity tailGrid = third?.Build();
        if (tailGrid != null)
            RichTestHarness.Fill<MyReactor>(tailGrid, (uranium, 10));
        return new
        {
            @base = baseGrid.EntityId,
            docked = dockedGrid.EntityId,
            tail = tailGrid?.EntityId ?? 0,
            geared = gearedGrid.EntityId,
            plate = plate.Build().EntityId,
            resting = resting.Build().EntityId,
            resting2 = resting2.Build().EntityId,
            voxelGear = voxelGear.Build().EntityId,
            voxelGear2 = voxelGear2.Build().EntityId,
        };
    }

    private static object Dock(long id)
    {
        var block = (MyShipConnector)MyEntities.GetEntityById(id);
        if (block.m_other is { } other && !block.Connected && !block.IsMaster)
        {
            // The game always takes the same one of two: here the other one, as a small ship docked to a large one is.
            block.Detach();
            block.IsMaster = true;
            other.IsMaster = false;
            block.CreateConstraint(other);
        }
        if (block.IsMaster)
            block.TryConnect();
        return new { connected = block.Connected, master = block.IsMaster };
    }

    private static object Break(long id, double meters)
    {
        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
        var links = grid.GetFatBlocks<MyShipConnector>()
            .Select(block => block.m_constraint)
            .Concat(grid.GetFatBlocks<MyLandingGear>().Select(gear => gear.m_constraint))
            .Where(link => link is { InWorld: true })
            .ToList();
        foreach (Havok.HkConstraint link in links)
        {
            grid.Physics.HavokWorld.RemoveConstraint(link);
            if (meters != 0)
                foreach (Havok.HkRigidBody body in new[] { link.RigidBodyA, link.RigidBodyB })
                    (body.UserObject as MyPhysicsBody)?.m_constraints.Remove(link);
        }
        if (meters != 0)
            grid.PositionComp.SetPosition(
                grid.PositionComp.GetPosition() + new Vector3D(meters, 0, 0)
            );
        return new { broken = links.Count };
    }

    private static object CheckCost(int rounds)
    {
        List<MyCubeGrid> grids = MyEntities
            .GetEntities()
            .OfType<MyCubeGrid>()
            .Where(grid => !grid.MarkedForClose && !ClusterPlugin.GhostGrids.IsGhost(grid))
            .ToList();
        // By name: the tests also run on packages from before the check.
        var check =
            HarmonyLib
                .AccessTools.Method(typeof(ClusterPlugin.GhostGrids), "CheckLocks")
                ?.CreateDelegate<Action<List<MyCubeGrid>>>()
            ?? throw new InvalidOperationException("This package has no CheckLocks");
        var times = new List<double>(rounds);
        long bytes = GC.GetAllocatedBytesForCurrentThread();
        int collections = GC.CollectionCount(0);
        for (int i = 0; i < rounds; i++)
        {
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            check(grids);
            times.Add(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMicroseconds);
        }
        bytes = (GC.GetAllocatedBytesForCurrentThread() - bytes) / rounds;
        collections = GC.CollectionCount(0) - collections;
        double first = times[0];
        times.Sort();
        return new
        {
            grids = grids.Count,
            locks = grids.Sum(grid =>
                MyCubeGridGroups.Static.Physical.GetNode(grid)?.ChildLinks.Count ?? 0
            ),
            first,
            median = times[rounds / 2],
            second = times[^2],
            longest = times[^1],
            bytes,
            collections,
        };
    }

    private static object Apart(long[] ids, double meters)
    {
        var builders = new List<MyObjectBuilder_CubeGrid>();
        foreach (long id in ids)
        {
            var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
            builders.Add((MyObjectBuilder_CubeGrid)grid.GetObjectBuilder());
        }
        int docked = builders
            .SelectMany(grid => grid.CubeBlocks)
            .OfType<MyObjectBuilder_ShipConnector>()
            .Count(block => block.ConnectedEntityId != 0);
        MyPositionAndOrientation at = builders[0].PositionAndOrientation.Value;
        at.Position.X += meters;
        builders[0].PositionAndOrientation = at;
        MyEntities.RemapObjectBuilderCollection(builders);
        foreach (MyObjectBuilder_CubeGrid grid in builders)
            MyEntities.CreateFromObjectBuilderAndAdd(grid, false);
        foreach (long id in ids)
            MyEntities.GetEntityById(id).Close();
        return new
        {
            docked,
            ship = builders[0].EntityId,
            @base = builders[1].EntityId,
        };
    }

    private static readonly HashSet<Vector3I> ColdRelockUsed = new HashSet<Vector3I>();

    private static object ColdRelock()
    {
        MyPlanet planet = MyEntities.GetEntities().OfType<MyPlanet>().FirstOrDefault();
        if (planet == null)
            return new { error = "no planet" };
        Vector3D center = planet.PositionComp.GetPosition();
        Vector3I direction = default;
        Vector3D surface = default;
        bool found = false;
        var covering = new List<VRageMath.Spatial.MyClusterTree.MyCluster>();
        foreach (Vector3I candidate in Directions())
        {
            if (ColdRelockUsed.Contains(candidate))
                continue;
            Vector3D point = planet.GetClosestSurfacePointGlobal(
                center + Vector3D.Normalize((Vector3D)candidate) * planet.MaximumRadius
            );
            // MyClusterTree.AddObject creates a world for a body only when none overlaps this box around it.
            var box = new BoundingBoxD(
                point - VRageMath.Spatial.MyClusterTree.IdealClusterSize / 2,
                point + VRageMath.Spatial.MyClusterTree.IdealClusterSize / 2
            );
            covering.Clear();
            MyPhysics.Clusters.m_clusterTree.OverlapAllBoundingBox(ref box, covering);
            if (covering.Count > 0)
                continue;
            direction = candidate;
            surface = point;
            found = true;
            break;
        }
        if (!found)
            return new { error = "no cold spot left" };
        ColdRelockUsed.Add(direction);
        // The sector key and id as MyPlanet.CreateVoxelPhysics and MyVoxelPhysics.Init derive them.
        Vector3I key = Vector3I.Floor(surface - planet.PositionLeftBottomCorner) / 1024;
        Vector3I increment = planet.Storage.Size / (planet.m_numCells + 1);
        Vector3I storageMin = key * increment;
        long hash = storageMin.X;
        hash = (hash * 397) ^ storageMin.Y;
        hash = (hash * 397) ^ storageMin.Z;
        hash = (hash * 397) ^ planet.EntityId;
        long sectorId = MyEntityIdentifier.ConstructId(
            MyEntityIdentifier.ID_OBJECT_TYPE.VOXEL_PHYSICS,
            hash & 0xFFFFFFFFFFFFFFL
        );
        bool sectorBefore =
            planet.m_physicsShapes?.ContainsKey(key) == true || MyEntities.EntityExists(sectorId);
        int clustersBefore = MyPhysics.Clusters.m_clusters.Count;
        Vector3D sectorCenter =
            planet.PositionLeftBottomCorner + (Vector3D)storageMin + (Vector3D)increment / 2;

        var builder = new RichTestHarness.GridBuilder(
            "se2572-coldgear",
            surface + Vector3D.Normalize(surface - center) * 3,
            0
        );
        for (int z = 0; z <= 2; z++)
            builder.Armor(0, 0, z);
        var lockedGear = builder.Add<MyObjectBuilder_LandingGear>(
            "LargeBlockLandingGear",
            0,
            -2,
            0
        );
        lockedGear.AutoLock = false;
        lockedGear.IsLocked = true;
        lockedGear.LockMode = SpaceEngineers.Game.ModAPI.Ingame.LandingGearMode.Locked;
        lockedGear.AttachedEntityId = sectorId;
        lockedGear.GearPivotPosition = Vector3.Zero;
        Matrix otherPivot = Matrix.CreateTranslation((Vector3)(surface - sectorCenter));
        lockedGear.OtherPivot = new CompressedPositionOrientation(ref otherPivot);
        var grid = (MyCubeGrid)builder.Build();
        int clustersAfterAdd = MyPhysics.Clusters.m_clusters.Count;
        var gear = grid.GetFatBlocks<MyLandingGear>().First();
        bool pending = gear.m_needsToRetryLock && gear.m_constraint == null;

        (int relocked, int left) = ClusterPlugin.LandingGearRelock.Relock(new MyEntity[] { grid });

        bool constraint = gear.m_constraint != null;
        MyEntities.TryGetEntityById(sectorId, out MyEntity sector);
        bool sameWorld =
            sector?.Physics is MyPhysicsBody body
            && body.RigidBody != null
            && body.HavokWorld == grid.Physics.HavokWorld;
        string lockMode = gear.LockMode.ToString();
        grid.Close();
        return new
        {
            direction = new[] { direction.X, direction.Y, direction.Z },
            sectorId,
            sectorBefore,
            clusterCreated = clustersAfterAdd > clustersBefore,
            pending,
            relocked,
            left,
            constraint,
            sectorExists = sector != null && !sector.MarkedForClose,
            sameWorld,
            lockMode,
        };
    }

    private static IEnumerable<Vector3I> Directions()
    {
        for (int x = -1; x <= 1; x++)
        for (int y = -1; y <= 1; y++)
        for (int z = -1; z <= 1; z++)
            if (x != 0 || y != 0 || z != 0)
                yield return new Vector3I(x, y, z);
    }

    private static SerializableBlockOrientation Facing(Base6Directions.Direction forward) =>
        new SerializableBlockOrientation(forward, Base6Directions.Direction.Forward);

    private static object State(long[] ids, long baseId)
    {
        MyEntities.TryGetEntityById(baseId, out MyEntity baseEntity);
        MatrixD? toBase =
            baseEntity == null || baseEntity.MarkedForClose
                ? null
                : MatrixD.Invert(baseEntity.WorldMatrix);
        var grids = new Dictionary<string, object>();
        foreach (long id in ids)
        {
            if (
                !MyEntities.TryGetEntityById(id, out MyEntity entity)
                || entity.MarkedForClose
                || entity is not MyCubeGrid grid
            )
            {
                grids[id.ToString()] = new { exists = false };
                continue;
            }
            MatrixD world = grid.WorldMatrix;
            object relative = null;
            if (toBase.HasValue)
            {
                MatrixD local = world * toBase.Value;
                relative = new
                {
                    position = V(local.Translation),
                    forward = V(local.Forward),
                    up = V(local.Up),
                };
            }
            grids[id.ToString()] = new
            {
                exists = true,
                position = V(world.Translation),
                forward = V(world.Forward),
                up = V(world.Up),
                relative,
                physics = grid.Physics?.Enabled ?? false,
                speed = grid.Physics?.LinearVelocity.Length() ?? 0,
                spin = grid.Physics?.AngularVelocity.Length() ?? 0,
                connectors = grid.GetFatBlocks()
                    .OfType<MyShipConnector>()
                    .Select(connector => new
                    {
                        block = connector.EntityId,
                        status = ((IMyShipConnector)connector).Status.ToString(),
                        other = ((IMyShipConnector)connector).OtherConnector?.EntityId ?? 0,
                        // False until its first UpdateOnceBeforeFrame, which re-forms a saved link before any physics step.
                        updated = connector.ConnectionStateUpdated,
                        // SE-3458: what holds the two together is in the Havok world.
                        held = connector.m_constraint is { InWorld: true },
                        master = connector.IsMaster,
                    })
                    .ToArray(),
                gears = grid.GetFatBlocks()
                    .OfType<IMyLandingGear>()
                    .Select(gear => new
                    {
                        block = gear.EntityId,
                        lockMode = gear.LockMode.ToString(),
                        attached = gear.GetAttachedEntity()?.EntityId ?? 0,
                        held = ((MyLandingGear)gear).m_constraint is { InWorld: true },
                    })
                    .ToArray(),
            };
        }
        return new { grids };
    }

    private static double[] V(Vector3D v) => new[] { v.X, v.Y, v.Z };
}
