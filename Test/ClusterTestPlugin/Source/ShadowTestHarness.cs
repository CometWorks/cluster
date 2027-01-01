using System;
using System.Linq;
using System.Net;
using ClusterPlugin;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>
/// SE-2851 test seam (shadow_scenario.py): a station whose state changes all the time. Its programmable block runs every
/// 10 ticks: it moves a few items from one cargo container to the other through a conveyor junction, writes its run
/// count to Storage and to its custom data. Batteries power it.
/// </summary>
internal static class ShadowTestHarness
{
    private const string Script =
        @"int n;
public Program() { int.TryParse(Storage, out n); Runtime.UpdateFrequency = UpdateFrequency.Update10; }
public void Main(string argument, UpdateType updateSource) {
    n++;
    var a = GridTerminalSystem.GetBlockWithName(""shadow-a"") as IMyCargoContainer;
    var b = GridTerminalSystem.GetBlockWithName(""shadow-b"") as IMyCargoContainer;
    if (a != null && b != null) {
        var from = (n / 30) % 2 == 0 ? a : b;
        var to = from == a ? b : a;
        var inv = from.GetInventory(0);
        if (inv.ItemCount > 0) inv.TransferItemTo(to.GetInventory(0), 0, null, true, 1 + n % 5);
    }
    Storage = n.ToString();
    Me.CustomData = ""n="" + n;
}";

    public static void Register()
    {
        // POST /shadow-test-spawn?x=&y=&z=&owner=[&rotor=1][&rotors=79][&pb=0][&static=0][&medbay=1][&antenna=1][&contract=1][&terminal=1][&safezone=1][&gravity=1][&job=1][&thrust=x|y][&room=1][&bodies=1|small][&name=][&tilt=1] (name: the grid, and its room as name-medbay)
        //   -> {grid, blocks, pcu, medbay, antenna, contract, terminal}
        TestRoutes.Add(
            "POST",
            "/shadow-test-spawn",
            context =>
            {
                Vector3D at = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                long owner = long.Parse(TestRoutes.Query(context, "owner", "0"));
                bool rotor = TestRoutes.Query(context, "rotor", "0") == "1";
                bool pb = TestRoutes.Query(context, "pb", "1") == "1";
                bool isStatic = TestRoutes.Query(context, "static", "1") == "1";
                bool medbay = TestRoutes.Query(context, "medbay", "0") == "1";
                var extras = new Extras(
                    TestRoutes.Query(context, "antenna", "0") == "1",
                    TestRoutes.Query(context, "contract", "0") == "1",
                    TestRoutes.Query(context, "terminal", "0") == "1",
                    TestRoutes.Query(context, "safezone", "0") == "1",
                    TestRoutes.Query(context, "gravity", "0") == "1",
                    TestRoutes.Query(context, "job", "0") == "1",
                    TestRoutes.Query(context, "thrust", ""),
                    TestRoutes.Query(context, "room", "0") == "1",
                    TestRoutes.Query(context, "bodies", "0"),
                    int.Parse(TestRoutes.Query(context, "rotors", "0"))
                );
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        Spawn(
                            at,
                            owner,
                            rotor,
                            pb,
                            isStatic,
                            medbay,
                            extras,
                            TestRoutes.Query(context, "name", "shadow-station"),
                            TestRoutes.Query(context, "tilt", "0") == "1"
                        )
                    )
                );
            }
        );
        // POST /shadow-test-job?grid=&data= (SE-2944): writes the station's projector's custom data, where a shipyard
        // plugin keeps its running build.
        TestRoutes.Add(
            "POST",
            "/shadow-test-job",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                string data = TestRoutes.Query(context, "data", "");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        MyProjectorBase projector = ((MyCubeGrid)MyEntities.GetEntityById(id))
                            .GetFatBlocks<MyProjectorBase>()
                            .First();
                        projector.CustomData = data;
                        return new { data = projector.CustomData };
                    })
                );
            }
        );
        // POST /shadow-test-cargo?grids=1,2,3&kg= (SE-2893): adds stone to each station's shadow-a container, a change
        // the unit's save fingerprint sees.
        TestRoutes.Add(
            "POST",
            "/shadow-test-cargo",
            context =>
            {
                long[] grids = TestRoutes
                    .Query(context, "grids", "")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(long.Parse)
                    .ToArray();
                int kg = int.Parse(TestRoutes.Query(context, "kg", "10"));
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        int added = 0;
                        foreach (long id in grids)
                            if (MyEntities.GetEntityById(id) is MyCubeGrid grid)
                            {
                                grid.GetFatBlocks<MyCargoContainer>()
                                    .First(block => block.CustomName.ToString() == "shadow-a")
                                    .GetInventory(0)
                                    .AddItems(
                                        kg,
                                        new MyObjectBuilder_Ore { SubtypeName = "Stone" }
                                    );
                                added++;
                            }
                        return new { added };
                    })
                );
            }
        );
        // POST /unit-fault?announce=&ack=&end=&started=&ackDelayMs=&cut=&messageDelayMs=&peerDelayMs=&holdOffer=&resumeHoldMs=&reconcileDelayMs=&blindAnnounce=&regroup=&loseBlock= (SE-2852, SE-2854, SE-2880, SE-2942, SE-2965, SE-3029, SE-3102): drops to make on this node, a held
        // ack and a cut link to the other nodes; each one given replaces what it was.
        TestRoutes.Add(
            "POST",
            "/unit-fault",
            context =>
            {
                static void Set(HttpListenerContext c, string name, ref int field)
                {
                    if (c.Request.QueryString[name] is { } value)
                        System.Threading.Volatile.Write(ref field, int.Parse(value));
                }
                Set(context, "announce", ref UnitFaults.DropAnnounce);
                Set(context, "ack", ref UnitFaults.DropAck);
                Set(context, "end", ref UnitFaults.DropEnd);
                Set(context, "started", ref UnitFaults.DropStarted);
                Set(context, "ackDelayMs", ref UnitFaults.AckDelayMs);
                Set(context, "cut", ref UnitFaults.Cut);
                Set(context, "messageDelayMs", ref UnitFaults.MessageDelayMs);
                Set(context, "peerDelayMs", ref UnitFaults.PeerDelayMs);
                // Delay closure after the role changes so a heartbeat can sample the live grids.
                Set(context, "parkDelayMs", ref UnitFaults.ParkDelayMs);
                Set(context, "holdOffer", ref UnitFaults.HoldOffer);
                Set(context, "resumeHoldMs", ref UnitFaults.ResumeHoldMs);
                Set(context, "reconcileDelayMs", ref UnitFaults.ReconcileDelayMs);
                Set(context, "blindAnnounce", ref UnitFaults.BlindAnnounce);
                Set(context, "regroup", ref UnitFaults.DropRegroup);
                Set(context, "loseBlock", ref UnitFaults.LoseBlock);
                Set(context, "failUndock", ref UnitFaults.FailUndock);
                Set(context, "failStarted", ref UnitFaults.FailStarted);
                Set(context, "failLogic", ref UnitFaults.FailLogic);
                Set(context, "holdSeats", ref UnitFaults.HoldSeats);
                TestRoutes.Json(
                    context,
                    200,
                    new
                    {
                        announce = UnitFaults.DropAnnounce,
                        ack = UnitFaults.DropAck,
                        end = UnitFaults.DropEnd,
                        started = UnitFaults.DropStarted,
                        ackDelayMs = UnitFaults.AckDelayMs,
                        cut = UnitFaults.Cut,
                        messageDelayMs = UnitFaults.MessageDelayMs,
                        peerDelayMs = UnitFaults.PeerDelayMs,
                        parkDelayMs = UnitFaults.ParkDelayMs,
                        holdOffer = UnitFaults.HoldOffer,
                        resumeHoldMs = UnitFaults.ResumeHoldMs,
                        reconcileDelayMs = UnitFaults.ReconcileDelayMs,
                        blindAnnounce = UnitFaults.BlindAnnounce,
                        regroup = UnitFaults.DropRegroup,
                        failUndock = UnitFaults.FailUndock,
                        failStarted = UnitFaults.FailStarted,
                        failLogic = UnitFaults.FailLogic,
                        holdSeats = UnitFaults.HoldSeats,
                    }
                );
            }
        );
        // POST /stop-fault?part=place|body|pilot (SE-3372): from now on that part of taking a body along fails when a unit
        // stops here; without part it works again. Answers how often it failed since the last call.
        TestRoutes.Add(
            "POST",
            "/stop-fault",
            context =>
            {
                string part = TestRoutes.Query(context, "part", "");
                int thrown = StopFault.Thrown;
                TestRoutes.OnGameThread<object>(() =>
                {
                    StopFault.Set(part);
                    return null;
                });
                TestRoutes.Json(context, 200, new { thrown });
            }
        );
        // POST /tick-fault?unit=&save= (SE-3379): the ghost grid tick fails each time it looks up this unit's grant, or
        // with save=1 each time it takes the unit's state for a save; unit 1, which is none, ends it.
        // Answers how often it failed since the last call.
        TestRoutes.Add(
            "POST",
            "/tick-fault",
            context =>
            {
                long unit = TestRoutes.Long(context, "unit");
                bool save = context.Request.QueryString["save"] == "1";
                int thrown = TestRoutes.OnGameThread(() => TickFault.Set(unit, save));
                TestRoutes.Json(context, 200, new { thrown });
            }
        );
        // POST /started-report-hold?unit=&ms= (SE-3243): once this node simulates the unit after a flip, its heartbeat goes on
        // to report what the node had of it before, for ms: the Registry commits the flip that much later. One flip per
        // request.
        TestRoutes.Add(
            "POST",
            "/started-report-hold",
            context =>
            {
                StartedReportHold.Set(
                    TestRoutes.Long(context, "unit"),
                    TestRoutes.Long(context, "ms")
                );
                TestRoutes.Json(context, 200, new { held = true });
            }
        );
        // POST /shadow-test-toggle?grids=1,2,3 (SE-2893): turns each station's shadow-battery-0 off or back on, a setting
        // change the unit's save watch sees.
        TestRoutes.Add(
            "POST",
            "/shadow-test-toggle",
            context =>
            {
                long[] grids = TestRoutes
                    .Query(context, "grids", "")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(long.Parse)
                    .ToArray();
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        int toggled = 0;
                        foreach (long id in grids)
                            if (MyEntities.GetEntityById(id) is MyCubeGrid grid)
                            {
                                MyFunctionalBlock battery = grid.GetFatBlocks<MyFunctionalBlock>()
                                    .First(block =>
                                        block.CustomName.ToString() == "shadow-battery-0"
                                    );
                                battery.Enabled = !battery.Enabled;
                                toggled++;
                            }
                        return new { toggled };
                    })
                );
            }
        );
        // POST /shadow-test-pile?x=&y=&z=&count=[&wide=] -> {grids} (SE-2898): a row of one-block ships along +x, each touching the
        // next, a resting pile once /shadow-test-sleep put it to sleep. wide: a heap of rows and layers this many ships
        // wide, down from y.
        TestRoutes.Add(
            "POST",
            "/shadow-test-pile",
            context =>
            {
                Vector3D at = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                int count = int.Parse(TestRoutes.Query(context, "count", "10"));
                int wide = int.Parse(TestRoutes.Query(context, "wide", count.ToString()));
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        new
                        {
                            grids = Enumerable
                                .Range(0, count)
                                .Select(i =>
                                    PileBlock(
                                        at
                                            + 2.5
                                                * new Vector3D(
                                                    i % wide,
                                                    -(i / (wide * wide)),
                                                    i / wide % wide
                                                )
                                    )
                                )
                                .ToArray(),
                        }
                    )
                );
            }
        );
        // POST /shadow-test-sleep?grids= (SE-2898): puts the grids' bodies to sleep now.
        TestRoutes.Add(
            "POST",
            "/shadow-test-sleep",
            context =>
            {
                long[] grids = GridList(context);
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        int slept = 0;
                        foreach (MyCubeGrid grid in Bodies(grids))
                        {
                            grid.Physics.HavokWorld?.DeactivateSimulationIslandRigidBodies(
                                grid.Physics.RigidBody
                            );
                            slept++;
                        }
                        return new { slept };
                    })
                );
            }
        );
        // POST /shadow-test-push?grids=&mps= (SE-2913): gives the grids a velocity along +x, which wakes them.
        TestRoutes.Add(
            "POST",
            "/shadow-test-push",
            context =>
            {
                long[] grids = GridList(context);
                float mps = (float)TestRoutes.Double(context, "mps");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        int pushed = 0;
                        foreach (MyCubeGrid grid in Bodies(grids))
                        {
                            grid.Physics.LinearVelocity = new Vector3(mps, 0, 0);
                            grid.Physics.AngularVelocity = Vector3.Zero;
                            pushed++;
                        }
                        return new { pushed };
                    })
                );
            }
        );
        // GET /shadow-test-awake?grids= -> {live, awake, positions, speeds, islands} (SE-2898): how many of the grids have an
        // awake body; islands: how many bodies share the grid's Havok island (SE-3029).
        TestRoutes.Add(
            "GET",
            "/shadow-test-awake",
            context =>
            {
                long[] grids = GridList(context);
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        MyCubeGrid[] live = Bodies(grids).ToArray();
                        return new
                        {
                            live = live.Length,
                            awake = live.Count(grid => grid.Physics.RigidBody.IsActive),
                            positions = live.Select(grid =>
                                    new[]
                                    {
                                        grid.PositionComp.GetPosition().X,
                                        grid.PositionComp.GetPosition().Y,
                                        grid.PositionComp.GetPosition().Z,
                                    }
                                )
                                .ToArray(),
                            speeds = live.Select(grid => grid.Physics.LinearVelocity.Length())
                                .ToArray(),
                            islands = live.Select(grid =>
                                    grid.Physics.RigidBody.GetSimulationIsland()
                                        is { IsValid: true } island
                                        ? island.GetEntityCount()
                                        : 0
                                )
                                .ToArray(),
                        };
                    })
                );
            }
        );
        // GET /entity-churn?x=&y=&z=&radius=[&reset=1] (SE-2916) -> the grids this node added and removed within radius
        // of the point since the last reset: each removal of a grid a client sees is a re-download for it. Hooked on the
        // first call, in the loaded session (the session's unload drops the handlers).
        TestRoutes.Add(
            "GET",
            "/entity-churn",
            context =>
            {
                Vector3D at = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                double radius = TestRoutes.Double(context, "radius");
                bool reset = TestRoutes.Query(context, "reset", "0") == "1";
                TestRoutes.OnGameThread(() =>
                {
                    if (!m_churnHooked)
                    {
                        m_churnHooked = true;
                        MyEntities.OnEntityAdd += entity => Churn("add", entity);
                        MyEntities.OnEntityRemove += entity => Churn("remove", entity);
                    }
                    return true;
                });
                lock (ChurnEvents)
                {
                    var near = ChurnEvents
                        .Where(e => Vector3D.Distance(e.At, at) <= radius)
                        .ToArray();
                    if (reset)
                        ChurnEvents.Clear();
                    TestRoutes.Json(
                        context,
                        200,
                        new
                        {
                            adds = near.Count(e => e.Kind == "add"),
                            removes = near.Count(e => e.Kind == "remove"),
                            events = near.Select(e => e.Kind + " " + e.Grid).ToArray(),
                        }
                    );
                }
            }
        );
        // GET /shadow-test-state?grid= -> the PB's run count and the containers' item amounts
        TestRoutes.Add(
            "GET",
            "/shadow-test-state",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => State(grid)));
            }
        );
    }

    private static bool m_churnHooked;
    private static readonly System.Collections.Generic.List<(
        string Kind,
        long Grid,
        Vector3D At
    )> ChurnEvents = new();

    private static void Churn(string kind, MyEntity entity)
    {
        if (entity is not MyCubeGrid grid)
            return;
        lock (ChurnEvents)
            if (ChurnEvents.Count < 100_000)
                ChurnEvents.Add((kind, grid.EntityId, grid.PositionComp.GetPosition()));
    }

    private static long[] GridList(HttpListenerContext context) =>
        TestRoutes
            .Query(context, "grids", "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(long.Parse)
            .ToArray();

    private static System.Collections.Generic.IEnumerable<MyCubeGrid> Bodies(long[] grids) =>
        grids
            .Select(id => MyEntities.GetEntityById(id) as MyCubeGrid)
            .Where(grid =>
                grid != null
                && !grid.MarkedForClose
                && grid.Physics?.RigidBody != null
                && grid.Physics.Enabled
            );

    private static long PileBlock(Vector3D at)
    {
        var builder = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeGrid>();
        builder.GridSizeEnum = MyCubeSize.Large;
        builder.IsStatic = false;
        builder.CreatePhysics = true;
        builder.PersistentFlags =
            MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.CastShadows;
        builder.PositionAndOrientation = new MyPositionAndOrientation(
            at,
            Vector3D.Forward,
            Vector3D.Up
        );
        builder.DisplayName = "shadow-pile";
        builder.CubeBlocks.Add(Block<MyObjectBuilder_CubeBlock>("LargeBlockArmorBlock", 0, 0, 0));
        return (
            MyEntities.CreateFromObjectBuilderAndAdd(builder, fadeIn: false)
            ?? throw new InvalidOperationException("Could not spawn a pile block")
        ).EntityId;
    }

    private static T Block<T>(string subtype, int x, int y, long owner, string name = null)
        where T : MyObjectBuilder_CubeBlock, new()
    {
        T block = MyObjectBuilderSerializerKeen.CreateNewObject<T>(subtype);
        block.Min = new SerializableVector3I(x, y, 0);
        block.Owner = owner;
        block.BuiltBy = owner;
        block.ShareMode = MyOwnershipShareModeEnum.All;
        if (block is MyObjectBuilder_TerminalBlock terminal && name != null)
            terminal.CustomName = name;
        if (block is MyObjectBuilder_FunctionalBlock functional)
            functional.Enabled = true;
        return block;
    }

    /// <summary>SE-2941: blocks for the unit ledger rig (unit_services_scenario.py): a radio antenna that broadcasts,
    /// a contract block, a Services terminal (ship storage), a safe zone block (off: /block-test-safezone-on).</summary>
    /// SE-2943: gravity=1 adds a gravity generator under the armor row, 1 g down onto it in a 150 m field, so a player
    /// standing on the station would fall through a missing floor.
    /// SE-3032: thrust=x or y (with static=0) adds a thruster that pushes against that axis, so y drops the deck away from
    /// a player on it, and a gyro that holds the ship level. /ghost-test-drive starts it. room=1 closes the deck between
    /// x=9 and 13 with armor: a room of three cells, its middle at x=11.
    /// SE-3064: bodies=1 adds blocks with physics bodies or detectors of their own: a connector, a collector, a door, a
    /// merge block and a landing gear. bodies=small spawns a small ship instead: armor, batteries, the programmable
    /// block, a connector, an ejector, a collector, a merge block and a landing gear.
    /// SE-3359: rotors=N adds N rotors with their tops on a wider deck, eight in a row: a unit of N + 1 grids.
    private sealed record Extras(
        bool Antenna,
        bool Contract,
        bool Terminal,
        bool SafeZone = false,
        bool Gravity = false,
        bool Job = false,
        string Thrust = "",
        bool Room = false,
        string Bodies = "0",
        int Rotors = 0
    );

    /// <summary>SE-2880: rotor=1 adds a rotor with its top, so the station is a unit of two grids. SE-2893: pb=0 leaves
    /// out the programmable block. SE-2898: static=0 spawns it as a ship. SE-2911: medbay=1 adds a medical room.</summary>
    private static object Spawn(
        Vector3D at,
        long owner,
        bool rotor = false,
        bool withPb = true,
        bool isStatic = true,
        bool medbay = false,
        Extras extras = null,
        string name = "shadow-station",
        bool tilt = false
    )
    {
        extras ??= new Extras(false, false, false);
        // SE-2906: tilt=1 turns the station about all three axes, so no axis of it lies along a world axis
        MatrixD orientation = tilt
            ? MatrixD.CreateFromYawPitchRoll(
                MathHelper.ToRadians(30),
                MathHelper.ToRadians(20),
                MathHelper.ToRadians(40)
            )
            : MatrixD.Identity;
        var builder = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeGrid>();
        builder.GridSizeEnum = MyCubeSize.Large;
        builder.IsStatic = isStatic;
        builder.CreatePhysics = true;
        builder.PersistentFlags =
            MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.CastShadows;
        builder.PositionAndOrientation = new MyPositionAndOrientation(
            at,
            orientation.Forward,
            orientation.Up
        );
        builder.DisplayName = name;
        for (int x = 0; x < 16; x++)
            builder.CubeBlocks.Add(
                Block<MyObjectBuilder_CubeBlock>("LargeBlockArmorBlock", x, 0, owner)
            );
        foreach (int x in new[] { 0, 15 })
        {
            var battery = Block<MyObjectBuilder_BatteryBlock>(
                "LargeBlockBatteryBlock",
                x,
                1,
                owner,
                "shadow-battery-" + x
            );
            battery.CurrentStoredPower = 3f;
            builder.CubeBlocks.Add(battery);
        }
        builder.CubeBlocks.Add(
            Block<MyObjectBuilder_CargoContainer>(
                "LargeBlockSmallContainer",
                5,
                1,
                owner,
                "shadow-a"
            )
        );
        builder.CubeBlocks.Add(Block<MyObjectBuilder_Conveyor>("LargeBlockConveyor", 6, 1, owner));
        builder.CubeBlocks.Add(
            Block<MyObjectBuilder_CargoContainer>(
                "LargeBlockSmallContainer",
                7,
                1,
                owner,
                "shadow-b"
            )
        );
        var pb = Block<MyObjectBuilder_MyProgrammableBlock>(
            "LargeProgrammableBlock",
            10,
            1,
            owner,
            "shadow-pb"
        );
        pb.Program = Script;
        pb.Storage = "";
        if (withPb)
            builder.CubeBlocks.Add(pb);
        if (medbay)
            builder.CubeBlocks.Add(
                Block<MyObjectBuilder_MedicalRoom>(
                    "LargeMedicalRoom",
                    1,
                    1,
                    owner,
                    // A named station's room is named after it: the respawn screen lists rooms by name.
                    name == "shadow-station"
                        ? "shadow-medbay"
                        : name + "-medbay"
                )
            );
        if (rotor)
            builder.CubeBlocks.Add(
                Block<MyObjectBuilder_MotorAdvancedStator>(
                    "LargeAdvancedStator",
                    12,
                    1,
                    owner,
                    "shadow-rotor"
                )
            );
        for (int i = 0; i < extras.Rotors; i++)
        {
            int z = 2 + 2 * (i / 8);
            if (i % 8 == 0)
                for (int x = 0; x < 32; x++)
                {
                    var deck = Block<MyObjectBuilder_CubeBlock>(
                        "LargeBlockArmorBlock",
                        x % 16,
                        0,
                        owner
                    );
                    deck.Min = new SerializableVector3I(x % 16, 0, z - x / 16);
                    builder.CubeBlocks.Add(deck);
                }
            var stator = Block<MyObjectBuilder_MotorAdvancedStator>(
                "LargeAdvancedStator",
                2 * (i % 8),
                1,
                owner
            );
            stator.Min = new SerializableVector3I(2 * (i % 8), 1, z);
            builder.CubeBlocks.Add(stator);
        }
        if (extras.Antenna)
        {
            var antenna = Block<MyObjectBuilder_RadioAntenna>(
                "LargeBlockRadioAntenna",
                3,
                1,
                owner,
                "shadow-antenna"
            );
            antenna.BroadcastRadius = 5000f;
            antenna.EnableBroadcasting = true;
            builder.CubeBlocks.Add(antenna);
        }
        if (extras.Contract)
            builder.CubeBlocks.Add(
                Block<MyObjectBuilder_ContractBlock>("ContractBlock", 8, 1, owner)
            );
        if (extras.Terminal)
            builder.CubeBlocks.Add(
                Block<MyObjectBuilder_FunctionalBlock>(
                    "ServicesTerminal",
                    9,
                    1,
                    owner,
                    "shadow-terminal"
                )
            );
        if (extras.SafeZone)
            // 2x2x3, under the armor row.
            builder.CubeBlocks.Add(
                Block<ObjectBuilders.SafeZone.MyObjectBuilder_SafeZoneBlock>(
                    "SafeZoneBlock",
                    4,
                    -2,
                    owner,
                    "shadow-safezone"
                )
            );
        if (extras.Gravity)
        {
            var gravity = Block<MyObjectBuilder_GravityGenerator>(
                "",
                13,
                -1,
                owner,
                "shadow-gravity"
            );
            gravity.FieldSize = new SerializableVector3(150, 150, 150);
            gravity.GravityAcceleration = 9.81f;
            builder.CubeBlocks.Add(gravity);
        }
        if (extras.Thrust != "")
        {
            // Its flame points away from every block: up from the deck, or out past the deck's end.
            bool down = extras.Thrust == "y";
            var thrust = Block<MyObjectBuilder_Thrust>(
                "LargeBlockSmallThrust",
                down ? 8 : 15,
                down ? 1 : -1,
                owner
            );
            thrust.BlockOrientation = down
                ? new SerializableBlockOrientation(
                    Base6Directions.Direction.Up,
                    Base6Directions.Direction.Forward
                )
                : new SerializableBlockOrientation(
                    Base6Directions.Direction.Right,
                    Base6Directions.Direction.Up
                );
            builder.CubeBlocks.Add(thrust);
            var gyro = Block<MyObjectBuilder_Gyro>("LargeBlockGyro", 5, -1, owner);
            gyro.GyroOverride = true;
            builder.CubeBlocks.Add(gyro);
        }
        if (extras.Room)
            for (int x = 9; x <= 13; x++)
            for (int y = 0; y <= 2; y++)
            for (int z = -1; z <= 1; z++)
            {
                if (z == 0 && (y == 0 || y == 1 && x is > 9 and < 13))
                    continue; // the deck itself and the inside
                var wall = Block<MyObjectBuilder_CubeBlock>("LargeBlockArmorBlock", x, y, owner);
                wall.Min = new SerializableVector3I(x, y, z);
                builder.CubeBlocks.Add(wall);
            }
        if (extras.Bodies == "1")
        {
            builder.CubeBlocks.Add(Block<MyObjectBuilder_ShipConnector>("Connector", 8, 1, owner));
            builder.CubeBlocks.Add(Block<MyObjectBuilder_Collector>("Collector", 11, 1, owner));
            builder.CubeBlocks.Add(
                Block<MyObjectBuilder_AirtightSlideDoor>("LargeBlockSlideDoor", 13, 1, owner)
            );
            builder.CubeBlocks.Add(
                Block<MyObjectBuilder_MergeBlock>("LargeShipMergeBlock", 9, 1, owner)
            );
            builder.CubeBlocks.Add(
                Block<MyObjectBuilder_LandingGear>("LargeBlockLandingGear", 12, -2, owner)
            );
        }
        if (extras.Bodies == "small")
        {
            builder.GridSizeEnum = MyCubeSize.Small;
            builder.CubeBlocks.Clear();
            // A deck three blocks deep: a landing gear, a connector and a merge block hang on its middle row, and a merge
            // drops what is attached to nothing. The programmable block hangs on the two blocks behind it, and
            // the merge block faces out past the deck's end.
            var deck =
                from x in Enumerable.Range(0, 16)
                from z in Enumerable.Range(0, 3)
                select new SerializableVector3I(x, 0, z);
            foreach (
                SerializableVector3I cell in deck.Append(new SerializableVector3I(1, 0, -1))
                    .Append(new SerializableVector3I(1, 1, -1))
            )
            {
                var armor = Block<MyObjectBuilder_CubeBlock>("SmallBlockArmorBlock", 0, 0, owner);
                armor.Min = cell;
                builder.CubeBlocks.Add(armor);
            }
            foreach (int x in new[] { 0, 11 })
            {
                var battery = Block<MyObjectBuilder_BatteryBlock>(
                    "SmallBlockSmallBatteryBlock",
                    x,
                    1,
                    owner
                );
                battery.CurrentStoredPower = 0.05f;
                builder.CubeBlocks.Add(battery);
            }
            foreach ((int x, string container) in new[] { (3, "shadow-a"), (4, "shadow-b") })
                builder.CubeBlocks.Add(
                    Block<MyObjectBuilder_CargoContainer>(
                        "SmallBlockSmallContainer",
                        x,
                        -1,
                        owner,
                        container
                    )
                );
            pb.SubtypeName = "SmallProgrammableBlock";
            pb.Min = new SerializableVector3I(1, 1, 0);
            builder.CubeBlocks.Add(pb);
            builder.CubeBlocks.Add(
                Block<MyObjectBuilder_ShipConnector>("ConnectorMedium", 2, 1, owner)
            );
            builder.CubeBlocks.Add(
                Block<MyObjectBuilder_ShipConnector>("ConnectorSmall", 6, 1, owner)
            );
            builder.CubeBlocks.Add(Block<MyObjectBuilder_Collector>("CollectorSmall", 8, 1, owner));
            builder.CubeBlocks.Add(
                Block<MyObjectBuilder_MergeBlock>("SmallShipMergeBlock", 15, 1, owner)
            );
            builder.CubeBlocks.Add(
                Block<MyObjectBuilder_LandingGear>("SmallBlockLandingGear", 12, -2, owner)
            );
        }
        if (extras.Job)
        {
            // SE-2944: a projection of three armor blocks, as a shipyard's running build has one.
            var plan = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeGrid>();
            plan.GridSizeEnum = MyCubeSize.Large;
            plan.PositionAndOrientation = MyPositionAndOrientation.Default;
            plan.DisplayName = "shadow-job";
            for (int x = 0; x < 3; x++)
                plan.CubeBlocks.Add(
                    Block<MyObjectBuilder_CubeBlock>("LargeBlockArmorBlock", x, 0, owner)
                );
            var projector = Block<MyObjectBuilder_Projector>(
                "LargeProjector",
                13,
                1,
                owner,
                "shadow-projector"
            );
            projector.ProjectedGrids = [plan];
            projector.ProjectionOffset = new SerializableVector3I(0, 5, 0);
            builder.CubeBlocks.Add(projector);
        }
        MyCubeGrid grid =
            MyEntities.CreateFromObjectBuilderAndAdd(builder, fadeIn: false) as MyCubeGrid
            ?? throw new InvalidOperationException("Could not spawn the shadow station");
        MyCargoContainer a = grid.GetFatBlocks<MyCargoContainer>()
            .First(block => block.CustomName.ToString() == "shadow-a");
        MyInventory inventory = a.GetInventory(0);
        inventory.AddItems(400, new MyObjectBuilder_Ingot { SubtypeName = "Iron" });
        inventory.AddItems(200, new MyObjectBuilder_Ore { SubtypeName = "Stone" });
        inventory.AddItems(50, new MyObjectBuilder_Component { SubtypeName = "SteelPlate" });
        foreach (
            var stator in grid.GetFatBlocks<Sandbox.Game.Entities.Blocks.MyMechanicalConnectionBlockBase>()
                .ToArray()
        )
            typeof(Sandbox.Game.Entities.Blocks.MyMechanicalConnectionBlockBase)
                .GetMethod(
                    "CreateTopPartAndAttach",
                    System.Reflection.BindingFlags.Instance
                        | System.Reflection.BindingFlags.NonPublic
                )
                .Invoke(
                    stator,
                    new object[]
                    {
                        owner,
                        MyMechanicalConnectionBlockBase.MyTopBlockSize.Normal,
                        true,
                    }
                );
        // SE-3032: a turntable on a ship under way, 3 rpm.
        if (rotor && extras.Thrust != "")
            foreach (MyMotorStator stator in grid.GetFatBlocks<MyMotorStator>())
                ((Sandbox.ModAPI.IMyMotorStator)stator).TargetVelocityRPM = 3;
        return new
        {
            top = grid.GetFatBlocks<Sandbox.Game.Entities.Blocks.MyMechanicalConnectionBlockBase>()
                .FirstOrDefault()
                ?.TopGrid?.EntityId
                ?? 0,
            grid = grid.EntityId,
            blocks = grid.BlocksCount,
            pcu = grid.GetBlocks().Sum(block => block.BlockDefinition.PCU),
            center = new[]
            {
                grid.PositionComp.WorldVolume.Center.X,
                grid.PositionComp.WorldVolume.Center.Y,
                grid.PositionComp.WorldVolume.Center.Z,
            },
            radius = grid.PositionComp.WorldVolume.Radius,
            medbay = grid.GetFatBlocks<SpaceEngineers.Game.Entities.Blocks.MyMedicalRoom>()
                .FirstOrDefault()
                ?.EntityId
                ?? 0,
            antenna = grid.GetFatBlocks<MyRadioAntenna>().FirstOrDefault()?.EntityId ?? 0,
            contract = grid.GetFatBlocks<MyContractBlock>().FirstOrDefault()?.EntityId ?? 0,
            terminal = grid.GetFatBlocks<MyFunctionalBlock>()
                .FirstOrDefault(block => block.CustomName.ToString() == "shadow-terminal")
                ?.EntityId
                ?? 0,
            safezone = grid.GetFatBlocks<SpaceEngineers.Game.Entities.Blocks.SafeZone.MySafeZoneBlock>()
                .FirstOrDefault()
                ?.EntityId
                ?? 0,
        };
    }

    private static object State(long gridId)
    {
        if (MyEntities.GetEntityById(gridId) is not MyCubeGrid grid || grid.MarkedForClose)
            return new { present = false };
        MyProgrammableBlock pb = grid.GetFatBlocks<MyProgrammableBlock>().FirstOrDefault();
        MyProjectorBase projector = grid.GetFatBlocks<MyProjectorBase>().FirstOrDefault();
        return new
        {
            present = true,
            ghost = GhostGrids.IsGhost(grid),
            groupGrids = MyCubeGridGroups.Static.Physical.GetGroupNodes(grid).Count,
            job = projector == null
                ? null
                : new
                {
                    data = projector.CustomData,
                    projected = (
                        (MyObjectBuilder_ProjectorBase)projector.GetObjectBuilderCubeBlock(true)
                    ).ProjectedGrids?.Sum(plan => plan.CubeBlocks.Count),
                },
            blocks = grid.BlocksCount,
            closed = grid.MarkedForClose,
            runs = ((Sandbox.ModAPI.Ingame.IMyProgrammableBlock)pb)?.CustomData,
            storage = pb == null ? null : ((Sandbox.ModAPI.IMyProgrammableBlock)pb).StorageData,
            containers = grid.GetFatBlocks<MyCargoContainer>()
                .Select(block => new
                {
                    name = block.CustomName.ToString(),
                    amount = (double)block.GetInventory(0).CurrentMass,
                    items = block.GetInventory(0).ItemCount,
                })
                .ToArray(),
        };
    }
}
