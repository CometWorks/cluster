using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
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
        // POST /dock-handover-test-spawn?x=&y=&z=[&static=false] - (x,y,z) is the site's spawn point, 4 m above the pit
        // floor. A 7x7 base slab on the floor, static like a station pad unless static=false, carries a connector with
        // a ship above it (docked), a landing gear grid (geared), a magnetic plate grid (plate) and two loose armor
        // ships (resting, resting2); two landing gear grids stand on the rock beside it (voxelGear, voxelGear2).
        // Nothing is linked yet: the scenario connects and locks once all rest.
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
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => Spawn(spawn, isStatic))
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

    private static object Spawn(Vector3D spawn, bool isStatic)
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

        MyEntity baseGrid = slab.Build(),
            dockedGrid = docked.Build();
        var uranium = RichTestHarness.NewItem<MyObjectBuilder_Ingot>("Uranium");
        RichTestHarness.Fill<MyReactor>(baseGrid, (uranium, 10));
        RichTestHarness.Fill<MyReactor>(dockedGrid, (uranium, 10));
        return new
        {
            @base = baseGrid.EntityId,
            docked = dockedGrid.EntityId,
            geared = geared.Build().EntityId,
            plate = plate.Build().EntityId,
            resting = resting.Build().EntityId,
            resting2 = resting2.Build().EntityId,
            voxelGear = voxelGear.Build().EntityId,
            voxelGear2 = voxelGear2.Build().EntityId,
        };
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
                    })
                    .ToArray(),
                gears = grid.GetFatBlocks()
                    .OfType<IMyLandingGear>()
                    .Select(gear => new
                    {
                        block = gear.EntityId,
                        lockMode = gear.LockMode.ToString(),
                        attached = gear.GetAttachedEntity()?.EntityId ?? 0,
                    })
                    .ToArray(),
            };
        }
        return new { grids };
    }

    private static double[] V(Vector3D v) => new[] { v.X, v.Y, v.Z };
}
