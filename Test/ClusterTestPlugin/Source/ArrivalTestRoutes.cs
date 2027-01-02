using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Entities.Cube;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.ObjectBuilders;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>
/// SE-3526 rig (Test/arrival_scenario.py). <c>POST /arrival-test-station?x=&amp;y=&amp;z=[&amp;size=12]</c> spawns a static
/// hollow station: the corner of a cube, its front a face of sloped windows that looks to (1, -1, -1).
/// <c>POST /arrival-test-ship?...[&amp;turn=0&amp;wheels=true&amp;pilot=true&amp;belly=&amp;autolock=false]</c> spawns a small grid ship of
/// about 400 blocks with two wheels on suspensions, turned at random by the seed <c>turn</c>, and answers with its grids.
/// With <c>belly</c>, degrees of tilt, it has its belly toward the glass and two magnetic plates below it.
/// <c>POST /arrival-test-fly?grid=&amp;x=&amp;y=&amp;z=[&amp;lane=0&amp;drop=900&amp;from=50&amp;speed=100&amp;accel=20&amp;spin=0&amp;push=1&amp;unlock=&amp;debris=]</c>
/// flies it to that point: <c>lane</c> meters a frame by teleport, as a Trade Lane does, until it is <c>drop</c> meters
/// away, then with its thrust from <c>from</c> to <c>speed</c> m/s. <c>push</c> seconds after it lost a tenth of its
/// speed it brakes to a stop. <c>debris</c> switches Havok's continuous collision detection off for it.
/// <c>POST /arrival-test-carrier?x=&amp;y=&amp;z=</c> spawns a closed, hollow ship of large blocks whose back wall, at -Z, is
/// windows. <c>POST /arrival-test-glide?grids=1,2&amp;speed=&amp;hold=&amp;brake=</c> moves those grids along +Z side by side: they
/// keep the speed for <c>hold</c> frames and brake together. <c>POST /arrival-test-jump?grid=&amp;x=&amp;y=&amp;z=</c> moves one there
/// in a single step, as a jump drive does.
/// <c>GET /arrival-test-state?grid=</c> has where the ship is, how fast it is, the blocks it has left, how many of its
/// cells have their middle in a block of another grid, and how far it is past the glass (<c>beyond</c>).
/// </summary>
internal static class ArrivalTestRoutes
{
    public static void Register()
    {
        TestRoutes.Add(
            "POST",
            "/arrival-test-station",
            context =>
            {
                Vector3D at = At(context);
                int size = int.Parse(TestRoutes.Query(context, "size", "12"));
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Station(at, size)));
            }
        );
        TestRoutes.Add(
            "POST",
            "/arrival-test-ship",
            context =>
            {
                Vector3D at = At(context);
                bool wheels = TestRoutes.Query(context, "wheels", "true") == "true";
                int turn = int.Parse(TestRoutes.Query(context, "turn", "0"));
                bool pilot = TestRoutes.Query(context, "pilot", "true") == "true";
                bool autoLock = TestRoutes.Query(context, "autolock", "false") == "true";
                string tilt = TestRoutes.Query(context, "belly", "");
                float? belly =
                    tilt == ""
                        ? null
                        : float.Parse(tilt, System.Globalization.CultureInfo.InvariantCulture);
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => Ship(at, turn, wheels, pilot, belly, autoLock))
                );
            }
        );
        TestRoutes.Add(
            "POST",
            "/arrival-test-fly",
            context =>
            {
                float Number(string name, string other) =>
                    float.Parse(
                        TestRoutes.Query(context, name, other),
                        System.Globalization.CultureInfo.InvariantCulture
                    );
                long id = TestRoutes.Long(context, "grid");
                bool debris = TestRoutes.Query(context, "debris", "false") == "true";
                bool unlock = TestRoutes.Query(context, "unlock", "false") == "true";
                var flight = new Flight
                {
                    Target = At(context),
                    Lane = Number("lane", "0"),
                    Drop = Number("drop", "900"),
                    From = Number("from", "50"),
                    Speed = Number("speed", "100"),
                    Accel = Number("accel", "20"),
                    Spin = Number("spin", "0"),
                    PushFrames = (int)(60 * Number("push", "1")),
                };
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        flight.Grid = (MyCubeGrid)MyEntities.GetEntityById(id);
                        if (debris)
                            flight.Grid.Physics.RigidBody.Quality = Havok
                                .HkCollidableQualityType
                                .Debris;
                        if (unlock)
                            foreach (
                                var gear in flight.Grid.GetFatBlocks<SpaceEngineers.Game.Entities.Blocks.MyLandingGear>()
                            )
                            {
                                gear.AutoLock = false;
                                gear.RequestLock(false);
                            }
                        return Fly(flight);
                    })
                );
            }
        );
        TestRoutes.Add(
            "POST",
            "/arrival-test-carrier",
            context =>
            {
                Vector3D at = At(context);
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Carrier(at)));
            }
        );
        TestRoutes.Add(
            "POST",
            "/arrival-test-glide",
            context =>
            {
                long[] ids = TestRoutes
                    .Query(context, "grids", "")
                    .Split(',')
                    .Select(long.Parse)
                    .ToArray();
                var glide = new Glide
                {
                    Speed = (float)TestRoutes.Double(context, "speed"),
                    HoldFrames = int.Parse(TestRoutes.Query(context, "hold", "120")),
                    Brake = (float)TestRoutes.Double(context, "brake"),
                };
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        glide.Grids = ids.Select(id => (MyCubeGrid)MyEntities.GetEntityById(id))
                            .ToArray();
                        Glides.Add(glide);
                        return new { glides = Glides.Count };
                    })
                );
            }
        );
        TestRoutes.Add(
            "POST",
            "/arrival-test-jump",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                Vector3D at = At(context);
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
                        MatrixD world = grid.WorldMatrix;
                        world.Translation = at;
                        ((VRage.Game.ModAPI.IMyCubeGrid)grid).Teleport(world);
                        return new { done = true };
                    })
                );
            }
        );
        TestRoutes.Add(
            "GET",
            "/arrival-test-state",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => State(id)));
            }
        );
    }

    private sealed class Glide
    {
        public MyCubeGrid[] Grids;
        public float Speed;
        public int HoldFrames;
        public float Brake;
    }

    private static readonly List<Glide> Glides = new();

    private static void Step(Glide glide)
    {
        if (glide.HoldFrames-- <= 0)
            glide.Speed = Math.Max(0, glide.Speed - glide.Brake / 60);
        foreach (MyCubeGrid grid in glide.Grids)
        {
            grid.Physics.LinearVelocity = new Vector3(0, 0, glide.Speed);
            grid.Physics.AngularVelocity = Vector3.Zero;
        }
    }

    private static object Carrier(Vector3D at)
    {
        var carrier = new RichTestHarness.GridBuilder("arrival-carrier", at, 0);
        for (int x = -4; x <= 4; x++)
        for (int y = -4; y <= 4; y++)
        for (int z = -6; z <= 6; z++)
            if (Math.Abs(x) == 4 || Math.Abs(y) == 4 || Math.Abs(z) == 6)
                carrier.Armor(x, y, z, z == -6 ? "LargeWindowSquare" : "LargeBlockArmorBlock");
        var grid = (MyCubeGrid)carrier.Build();
        return new { grid = grid.EntityId, blocks = grid.BlocksCount };
    }

    private sealed class Flight
    {
        public MyCubeGrid Grid;
        public Vector3D Target;
        public double Lane;
        public double Drop;
        public float From;
        public float Speed;
        public float Accel;
        public float Spin;
        public int PushFrames;
        public bool Flying;
        public bool Hit;
        public float Fastest;
    }

    private static readonly List<Flight> Flights = new();

    private static object Fly(Flight flight)
    {
        Flights.RemoveAll(one => one.Grid == flight.Grid);
        Flights.Add(flight);
        return new { flights = Flights.Count };
    }

    /// <summary>Game thread, every frame (Plugin.Update).</summary>
    public static void Update()
    {
        Glides.RemoveAll(glide =>
            glide.Speed <= 0
            || glide.Grids.Any(grid => grid.MarkedForClose || grid.Physics is not { Enabled: true })
        );
        Glides.ForEach(Step);
        for (int i = Flights.Count - 1; i >= 0; i--)
            if (
                Flights[i].Grid.MarkedForClose
                || Flights[i].Grid.Physics is not { Enabled: true }
                || ClusterPlugin.GhostGrids.IsGhost(Flights[i].Grid)
            )
                Flights.RemoveAt(i);
            else
                Step(Flights[i]);
    }

    private static void Step(Flight flight)
    {
        MyCubeGrid grid = flight.Grid;
        Vector3D way = flight.Target - grid.PositionComp.WorldAABB.Center;
        double left = way.Length();
        Vector3 ahead = (Vector3)(way / Math.Max(left, 0.001));
        List<MyCubeGrid> own = Group(grid);
        if (!flight.Flying)
        {
            if (flight.Lane > 0 && left > flight.Drop)
            {
                MatrixD world = grid.WorldMatrix;
                world.Translation +=
                    (Vector3D)ahead * Math.Min(flight.Lane, left - flight.Drop + 0.01);
                ((VRage.Game.ModAPI.IMyCubeGrid)grid).Teleport(world);
                return;
            }
            flight.Flying = true;
            foreach (MyCubeGrid one in own)
                one.Physics.LinearVelocity = ahead * flight.From;
            return;
        }
        Vector3 velocity = grid.Physics.LinearVelocity;
        float speed = velocity.Length();
        flight.Fastest = Math.Max(flight.Fastest, speed);
        flight.Hit |= speed < 0.9f * flight.Fastest;
        if (flight.Hit)
            flight.PushFrames--;
        bool brakes = flight.PushFrames < 0;
        float most = flight.Accel / 60;
        // The thrust: toward the wanted velocity as far as it can in a frame, so it holds the ship to its course too.
        Vector3 change = (brakes ? Vector3.Zero : ahead * flight.Speed) - velocity;
        if (flight.Hit && !brakes)
            change = ahead * most;
        if (change.Length() > most)
            change = Vector3.Normalize(change) * most;
        foreach (MyCubeGrid one in own)
        {
            one.Physics.AddForce(
                VRage
                    .Game
                    .Components
                    .MyPhysicsForceType
                    .APPLY_WORLD_IMPULSE_AND_WORLD_ANGULAR_IMPULSE,
                change * one.Physics.Mass,
                one.Physics.CenterOfMassWorld,
                null
            );
        }
        // The gyros: a turn the pilot holds, then none.
        Vector3 spin = brakes ? Vector3.Zero : (Vector3)grid.WorldMatrix.Up * flight.Spin;
        grid.Physics.AngularVelocity += (spin - grid.Physics.AngularVelocity) * 0.1f;
    }

    private static Vector3D At(System.Net.HttpListenerContext context) =>
        new(
            TestRoutes.Double(context, "x"),
            TestRoutes.Double(context, "y"),
            TestRoutes.Double(context, "z")
        );

    /// <summary>A corner with its front cut off: armor on the three sides that meet at a right angle, and sloped windows,
    /// as the glass faces of a station have them, in between. Hollow and closed.</summary>
    private const int StationSize = 12;

    private static object Station(Vector3D at, int size)
    {
        var station = new RichTestHarness.GridBuilder("arrival-station", at, 0) { IsStatic = true };
        SerializableBlockOrientation outer = new(
            Base6Directions.Direction.Backward,
            Base6Directions.Direction.Down
        );
        SerializableBlockOrientation inner = new(
            Base6Directions.Direction.Right,
            Base6Directions.Direction.Down
        );
        for (int x = -1; x <= size; x++)
        for (int y = -1; Math.Max(x, 0) + Math.Max(y, 0) <= size; y++)
        {
            int front = Math.Max(x, 0) + Math.Max(y, 0) - size;
            for (int z = front; z <= 1; z++)
                if (x < 0 || y < 0 || z == 1)
                    station.Armor(x, -y, z);
                else if (z <= front + 1)
                    station.Add<MyObjectBuilder_CubeBlock>(
                        z == front ? "Window1x1Face" : "Window1x1Inv",
                        x,
                        -y,
                        z,
                        z == front ? outer : inner
                    );
        }
        var grid = (MyCubeGrid)station.Build();
        return new { grid = grid.EntityId, blocks = grid.BlocksCount };
    }

    private static object Ship(
        Vector3D at,
        int turn,
        bool wheels,
        bool seated,
        float? belly,
        bool autoLock
    )
    {
        const int width = 7,
            height = 5,
            length = 15;
        var ship = new RichTestHarness.GridBuilder("arrival-ship", at, 0);
        ship.Builder.GridSizeEnum = MyCubeSize.Small;
        var random = new Random(turn);
        float Angle() => turn == 0 ? 0 : (float)(random.NextDouble() * Math.PI * 2);
        ship.Builder.PositionAndOrientation = new MyPositionAndOrientation(
            MatrixD.CreateFromYawPitchRoll(Angle(), Angle(), Angle())
                * MatrixD.CreateTranslation(at)
        );
        if (belly is { } tilt)
        {
            // On its belly on the glass of the test station, turned by the tilt and by the seed around its up.
            Vector3D up = Vector3D.Normalize(new Vector3D(1, -1, -1));
            Vector3D ahead = Vector3D.Normalize(Vector3D.Cross(up, Vector3D.Up));
            ahead = Vector3D.Transform(ahead, MatrixD.CreateFromAxisAngle(up, Angle()));
            MatrixD world = MatrixD.CreateWorld(Vector3D.Zero, ahead, up);
            world *= MatrixD.CreateFromAxisAngle(world.Right, MathHelper.ToRadians(tilt));
            ship.Builder.PositionAndOrientation = new MyPositionAndOrientation(
                world * MatrixD.CreateTranslation(at)
            );
            foreach (int z in new[] { -6, 4 })
                ship.Add<MyObjectBuilder_LandingGear>(
                    "SmallBlockMagneticPlate",
                    -1,
                    -2,
                    z
                ).AutoLock = autoLock;
        }
        for (int x = 0; x < width; x++)
        for (int y = 0; y < height; y++)
        for (int z = 0; z < length; z++)
            if (
                x == 0
                || y == 0
                || z == 0
                || x == width - 1
                || y == height - 1
                || z == length - 1
                || x == width / 2
            )
                ship.Armor(x - width / 2, y, z - length / 2, "SmallBlockArmorBlock");
        ship.Add<MyObjectBuilder_Cockpit>("SmallBlockCockpit", -1, height, -1);
        ship.Add<MyObjectBuilder_BatteryBlock>(
            "SmallBlockBatteryBlock",
            -1,
            height,
            4
        ).CurrentStoredPower = 1;
        if (wheels)
            foreach (int z in new[] { -5, 3 })
                ship.Add<MyObjectBuilder_MotorSuspension>(
                    "SmallSuspension3x3",
                    width / 2 + 1,
                    1,
                    z,
                    new SerializableBlockOrientation(
                        Base6Directions.Direction.Forward,
                        Base6Directions.Direction.Right
                    )
                );
        var grid = (MyCubeGrid)ship.Build();
        foreach (MyMotorSuspension wheel in grid.GetFatBlocks<MyMotorSuspension>().ToArray())
            AccessTools
                .Method(typeof(MyMechanicalConnectionBlockBase), "CreateTopPartAndAttach")
                .Invoke(
                    wheel,
                    new object[] { 0L, MyMechanicalConnectionBlockBase.MyTopBlockSize.Normal, true }
                );
        MyCockpit cockpit = grid.GetFatBlocks<MyCockpit>().First();
        if (seated)
            cockpit.AttachPilot(
                MyCharacter.CreateCharacter(
                    cockpit.WorldMatrix,
                    Vector3.Zero,
                    "se3526-pilot",
                    "Default_Astronaut",
                    null,
                    null,
                    findNearPos: false,
                    addDefaultItems: false
                ),
                0,
                storeOriginalPilotWorld: false
            );
        return new
        {
            grid = grid.EntityId,
            grids = Group(grid).Select(one => one.EntityId).ToArray(),
            blocks = Group(grid).Sum(one => one.BlocksCount),
            cockpit = cockpit.EntityId,
        };
    }

    private static List<MyCubeGrid> Group(MyCubeGrid grid) =>
        MyCubeGridGroups.Static.GetGroups(GridLinkTypeEnum.Mechanical).GetGroupNodes(grid);

    private static string Body(MyCubeGrid grid) =>
        grid.Physics?.RigidBody is not { } body
            ? "none"
            : $"{body.Quality} {body.GetMotionType()} layer {body.Layer} max {body.MaxLinearVelocity:F0} damping {body.LinearDamping:F2} delay {body.ContactPointCallbackDelay} flags {grid.Physics.Flags} penetration {body.AllowedPenetrationDepth:F3}";

    private static object State(long id)
    {
        if (MyEntities.GetEntityById(id) is not MyCubeGrid grid)
            return new { present = false };
        List<MyCubeGrid> own = Group(grid);
        BoundingBoxD box = BoundingBoxD.CreateInvalid();
        foreach (MyCubeGrid one in own)
            box.Include(one.PositionComp.WorldAABB);
        List<MyEntity> near = new();
        MyEntities.GetTopMostEntitiesInBox(ref box, near);
        List<MyCubeGrid> others = near.OfType<MyCubeGrid>().Except(own).ToList();
        int stuck = 0;
        double beyond = -99;
        int shares = 0,
            tested = 0,
            touching = 0;
        double deep = 0;
        MyCubeGrid station = others.FirstOrDefault(other => other.IsStatic);
        foreach (MyCubeGrid one in own)
        foreach (MyCubeGrid other in others)
        {
            var found = new HashSet<Vector3I>();
            ClusterPlugin.UnitOverlap.Test(
                ClusterPlugin.GhostGrids.OverlapBody(one, one.WorldMatrix),
                ClusterPlugin.GhostGrids.OverlapBody(other, other.WorldMatrix),
                0.05f,
                false,
                found
            );
            shares += found.Count;
            var all = ClusterPlugin.GhostGrids.ShapeOverlap(one, one.WorldMatrix, other, found, 99);
            tested += all.Tested;
            touching += all.Touching + all.Deep;
            foreach (float depth in new[] { 0.05f, 0.1f, 0.25f, 0.5f, 1f, 1.5f })
                if (
                    depth > deep
                    && ClusterPlugin
                        .GhostGrids.ShapeOverlap(one, one.WorldMatrix, other, found, depth)
                        .Deep > 0
                )
                    deep = depth;
        }
        foreach (MyCubeGrid one in own)
        foreach (MySlimBlock block in one.GetBlocks())
            for (int x = block.Min.X; x <= block.Max.X; x++)
            for (int y = block.Min.Y; y <= block.Max.Y; y++)
            for (int z = block.Min.Z; z <= block.Max.Z; z++)
            {
                Vector3D middle = one.GridIntegerToWorld(new Vector3I(x, y, z));
                if (station != null)
                {
                    Vector3D cell =
                        Vector3D.Transform(middle, station.PositionComp.WorldMatrixNormalizedInv)
                        / station.GridSize;
                    double past =
                        (cell.Z - cell.X + cell.Y + StationSize - 0.5)
                        * station.GridSize
                        / Math.Sqrt(3);
                    if (cell.Z < 1)
                        beyond = Math.Max(beyond, past);
                }
                if (
                    others.Any(other =>
                        other.GetCubeBlock(other.WorldToGridInteger(middle)) != null
                    )
                )
                    stuck++;
            }
        Vector3D at = grid.PositionComp.GetPosition();
        return new
        {
            present = true,
            position = new[] { at.X, at.Y, at.Z },
            speed = grid.Physics?.LinearVelocity.Length() ?? 0,
            isStatic = grid.IsStatic,
            grids = own.Count,
            blocks = own.Sum(one => one.BlocksCount),
            stuck,
            beyond,
            locked = own.SelectMany(one =>
                    one.GetFatBlocks<SpaceEngineers.Game.Entities.Blocks.MyLandingGear>()
                )
                .Count(gear => gear.IsLocked),
            deep,
            shares,
            body = Body(grid),
            stationBody = station == null ? null : Body(station),
            tested,
            touching,
            hit = Flights.Any(flight => flight.Grid == grid && flight.Hit),
            fastest = Flights
                .Where(flight => flight.Grid == grid)
                .Select(f => f.Fastest)
                .FirstOrDefault(),
            // Grids in two physics worlds don't collide.
            apart = others.Any(other =>
                other.Physics?.HavokWorld is { } there && grid.Physics?.HavokWorld != there
            ),
            // Its middle is within the box of another grid: inside of it, as the station is a closed one.
            within = others.Any(other =>
                other.PositionComp.WorldAABB.Contains(box.Center) == ContainmentType.Contains
            ),
        };
    }
}
