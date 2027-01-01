using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;
using ClusterPlugin;
using HarmonyLib;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Definitions;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.GameSystems;
using Sandbox.Game.Replication;
using Sandbox.Game.Replication.StateGroups;
using Sandbox.Game.Screens.Helpers;
using Sandbox.Game.World;
using SpaceEngineers.Game.Entities.Blocks;
using SpaceEngineers.Game.EntityComponents.Blocks;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Network;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>SE-3168 (changes_scenario.py): a ship whose blocks change all the time while it flips, and the comparison of
/// what the next owner starts with and the owner's last state.</summary>
internal static class ChangesRoutes
{
    private const int Wide = 24;

    private static readonly Dictionary<long, Run> Runs = new();
    private static readonly List<object> Results = new();

    /// <summary>The last frames of each ship's rotor top, for a comparison that finds it elsewhere.</summary>
    private static readonly Dictionary<long, Queue<string>> Tops = new();
    private static string s_dir;

    /// <summary>As ImportRoundTrip.ResidualsOfXml, which stops after 32 differences: a client's copy of a ship can have
    /// more than that from what the game never sends, and a real one would stay hidden behind them.</summary>
    private static List<string> Differs(string mine, string theirs)
    {
        XDocument a = XDocument.Parse(mine),
            b = XDocument.Parse(theirs);
        var found = new List<string>();
        Rule("NormalizeDocument", a);
        Rule("NormalizeDocument", b);
        Rule("MatchRaisedOreDetectorRanges", a, b);
        Rule("Collect", a.Root, b.Root, a.Root.Name.LocalName, found, int.MaxValue);
        return found;
    }

    private static void Rule(string name, params object[] arguments) =>
        AccessTools
            .Method(
                typeof(ImportRoundTrip),
                name,
                arguments.Select(each => each.GetType()).ToArray()
            )
            .Invoke(null, arguments);

    private sealed class Run
    {
        public string Mode;
        public string[] Skip;
        public int Every;
        public int Frame;
        public int Structural;
        public string Last;
        public double TopOff = 0.004;
        public Random Random;
        public readonly Dictionary<string, int> Made = new();
    }

    public static void Register()
    {
        RegisterView();
        SyncDefaultsRoutes.Register();
        ApplyTwinRoutes.Register();
        // POST /changes-watch?dir=: every final state is kept in the folder, and every start is compared with it.
        TestRoutes.Add(
            "POST",
            "/changes-watch",
            context =>
            {
                string dir = TestRoutes.Query(context, "dir");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Watch(dir)));
            }
        );
        // GET /changes-storage?grid= -> {key: value}: what mods and plugins keep on the grid.
        TestRoutes.Add(
            "GET",
            "/changes-storage",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        MyEntities
                            .GetEntityById(id)
                            .Storage?.ToDictionary(one => one.Key.ToString(), one => one.Value)
                        ?? new()
                    )
                );
            }
        );
        // GET /changes-results: the comparisons so far.
        TestRoutes.Add(
            "GET",
            "/changes-results",
            context =>
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Results.ToArray()))
        );
        // POST /changes-ship?x=&y=&z=&armor=N -> {grid}: a ship with N armor blocks under its functional ones.
        TestRoutes.Add(
            "POST",
            "/changes-ship",
            context =>
            {
                Vector3D at = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                int armor = (int)TestRoutes.Long(context, "armor");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Ship(at, armor)));
            }
        );
        // POST /changes-run?grid=&mode=&every=FRAMES&seed=: one change after another for as long as this node simulates
        // the ship. mode values: what a shadow follows; once: two changes of blocks first, then values; all: any.
        TestRoutes.Add(
            "POST",
            "/changes-run",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                var run = new Run
                {
                    Mode = TestRoutes.Query(context, "mode"),
                    Skip = TestRoutes.Query(context, "skip", "").Split(','),
                    Every = (int)TestRoutes.Long(context, "every"),
                    Random = new Random((int)TestRoutes.Long(context, "seed")),
                };
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        Dictionary<string, int> before = Runs.TryGetValue(grid, out Run old)
                            ? old.Made
                            : new();
                        Runs[grid] = run;
                        Tops.TryAdd(grid, new());
                        return before;
                    })
                );
            }
        );
        // POST /changes-stop?grid= -> the changes made since the run began, by kind.
        TestRoutes.Add(
            "POST",
            "/changes-stop",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        Runs.Remove(grid, out Run run) ? run.Made : new Dictionary<string, int>()
                    )
                );
            }
        );
    }

    /// <summary>For changes_view_scenario.py: what the clients show of a grid against what a node has.</summary>
    private static void RegisterView()
    {
        // GET /changes-view?grid= -> what a player should see of the grid, by this node's copy of it.
        TestRoutes.Add(
            "GET",
            "/changes-view",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => KeepViewProbe.GridView.Of(Grid(id)))
                );
            }
        );
        // GET /changes-items?grid=&client=[&ids=true] -> "x,y,z items0": what this node takes for the client's items. It sends the
        // difference to its own ones once the client opens the inventory, so a client that has other items shows wrong ones.
        TestRoutes.Add(
            "GET",
            "/changes-items",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                var client = new EndpointId((ulong)TestRoutes.Long(context, "client"));
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        Items(
                            Grid(id),
                            new Endpoint(client, 0),
                            TestRoutes.Query(context, "ids", "") == "true"
                        )
                    )
                );
            }
        );
        // POST /changes-stacks?grid=&what=[&body=] -> {block, at, items, ids, suit}: one container of the ship. one: 40 iron
        // ingots in one stack and nothing else; split: half of the first stack becomes a second one; merge: back into one;
        // iron: 10 iron on top; more: that and 7 nickel as a new stack; else: as it is, {} without the grid.
        // suit: the body's items.
        TestRoutes.Add(
            "POST",
            "/changes-stacks",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                string what = TestRoutes.Query(context, "what");
                long body = long.Parse(TestRoutes.Query(context, "body", "0"));
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        what == "" && !MyEntities.EntityExists(id)
                            ? new { }
                            : Stacks(Grid(id), what, body)
                    )
                );
            }
        );
        // POST /changes-wrong?grid=&client=&what=amount|stack&on=true|false: on purpose, and without telling anybody. amount:
        // 3 more in what this node takes for the client's first item of the ship's first container; stack: one more in there.
        TestRoutes.Add(
            "POST",
            "/changes-wrong",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                var client = new EndpointId((ulong)TestRoutes.Long(context, "client"));
                string what = TestRoutes.Query(context, "what");
                bool on = TestRoutes.Query(context, "on") == "true";
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => Wrong(Grid(id), new(client, 0), what, on))
                );
            }
        );
        // POST /changes-feed?grid=&on=true|false[&every=FRAMES] -> {fed, still, added}: 1 iron ingot more in every frame, or
        // in every so many, in the ship's first container, until off; its second one keeps the 40 it gets.
        TestRoutes.Add(
            "POST",
            "/changes-feed",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                bool on = TestRoutes.Query(context, "on") == "true";
                int every = int.Parse(TestRoutes.Query(context, "every", "1"));
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => Feed(Grid(id), on, every))
                );
            }
        );
        // GET /changes-timing -> [{what, ms}]: how long each client's view took to capture and to adopt since the last call.
        TestRoutes.Add(
            "GET",
            "/changes-timing",
            context => TestRoutes.Json(context, 200, TestRoutes.OnGameThread(Timing))
        );
        // GET /changes-compare?grid=&file= -> how the builder a client wrote differs from this node's, field by field.
        TestRoutes.Add(
            "GET",
            "/changes-compare",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                string theirs = File.ReadAllText(TestRoutes.Query(context, "file"));
                MyObjectBuilder_CubeGrid builder = TestRoutes.OnGameThread(() =>
                    KeepViewProbe.GridView.Builder(Grid(id))
                );
                using var mine = new MemoryStream();
                MyObjectBuilderSerializerKeen.SerializeXML(mine, builder);
                List<string> differs = Differs(
                    System.Text.Encoding.UTF8.GetString(mine.ToArray()).TrimStart('\uFEFF'),
                    theirs.TrimStart('\uFEFF')
                );
                TestRoutes.Json(
                    context,
                    200,
                    new { differs, shape = ImportRoundTrip.ResidualShape(differs, out _) }
                );
            }
        );
        // POST /changes-crew?grid= -> its seats and the body of an NPC beside the ship; then POST /changes-sit?body=&block=
        // once the clients have the body: a player's use of a seat ends the same way.
        TestRoutes.Add(
            "POST",
            "/changes-crew",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        MyCockpit[] seats = Grid(id).GetFatBlocks<MyCockpit>().ToArray();
                        MyCockpit open = Seat(seats, "OpenCockpitLarge");
                        MatrixD at = open.WorldMatrix;
                        return new
                        {
                            npc = open.EntityId,
                            body = GhostCharacterTestRoutes
                                .Body(at.Translation + at.Up * 5)
                                .EntityId,
                            passenger = Seat(seats, "PassengerSeatLarge").EntityId,
                        };
                    })
                );
            }
        );
        TestRoutes.Add(
            "POST",
            "/changes-sit",
            context =>
            {
                long body = TestRoutes.Long(context, "body"),
                    block = TestRoutes.Long(context, "block");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var seat = (MyCockpit)MyEntities.GetEntityById(block);
                        seat.AttachPilot((MyCharacter)MyEntities.GetEntityById(body), 0);
                        return new { pilot = seat.Pilot?.EntityId ?? 0 };
                    })
                );
            }
        );
        // POST /changes-turn?grid=&yaw=: the ship and its rotor's top face that way, at rest.
        TestRoutes.Add(
            "POST",
            "/changes-turn",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                double yaw = TestRoutes.Double(context, "yaw");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        MyCubeGrid ship = Grid(grid);
                        MatrixD to = MatrixD.CreateRotationY(MathHelper.ToRadians(yaw));
                        to.Translation = ship.PositionComp.GetPosition();
                        // Teleport() keeps the orientation.
                        MatrixD turn = ship.PositionComp.WorldMatrixInvScaled * to;
                        foreach (
                            MyCubeGrid part in MyCubeGridGroups
                                .Static.Physical.GetGroupNodes(ship)
                                .ToArray()
                        )
                        {
                            MatrixD pose = part.PositionComp.WorldMatrixRef * turn;
                            part.PositionComp.SetWorldMatrix(ref pose, null, true);
                            part.Physics.LinearVelocity = part.Physics.AngularVelocity =
                                Vector3.Zero;
                        }
                        return new { };
                    })
                );
            }
        );
        // GET /changes-top?grid= -> how far the top is off the rotor that holds it; -1: none holds one.
        TestRoutes.Add(
            "GET",
            "/changes-top",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => new { off = TopOff(Grid(grid), -1) })
                );
            }
        );
        // GET /changes-dock?grid= -> what holds the grid's connectors to the others, and how well (dock_time_scenario.py).
        TestRoutes.Add(
            "GET",
            "/changes-dock",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Docks(Grid(grid))));
            }
        );
        // POST /changes-dock-act?grid=&action=move|open|close: 5 ore from the grid's connector to the other one, as a script
        // does it; undock; dock again.
        TestRoutes.Add(
            "POST",
            "/changes-dock-act",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                string action = TestRoutes.Query(context, "action");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => DockAct(Grid(grid), action))
                );
            }
        );
        // POST /changes-geared?x=&y=&z= -> {plate, ship}: a ship with a piston over a plate with a rotor, its landing gear
        // close enough to lock.
        TestRoutes.Add(
            "POST",
            "/changes-geared",
            context =>
            {
                Vector3D at = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Geared(at)));
            }
        );
    }

    private static MyCubeGrid Grid(long id) =>
        MyEntities.GetEntityById(id) as MyCubeGrid
        ?? throw new KeyNotFoundException("No grid " + id);

    private static MyCockpit Seat(MyCockpit[] seats, string subtype) =>
        seats.First(seat => seat.BlockDefinition.Id.SubtypeName == subtype);

    private static Dictionary<string, string> Items(MyCubeGrid grid, Endpoint client, bool ids)
    {
        var server = (MyReplicationServer)MyMultiplayer.ReplicationLayer;
        var found = new Dictionary<string, string>();
        foreach (MyCubeBlock block in grid.GetFatBlocks())
            for (int i = 0; i < block.InventoryCount; i++)
                foreach (
                    MyEntityInventoryStateGroup group in server
                        .m_replicableGroups.Where(pair =>
                            pair.Key is MyInventoryReplicable items
                            && items.Instance == block.GetInventory(i)
                        )
                        .SelectMany(pair => pair.Value)
                        .OfType<MyEntityInventoryStateGroup>()
                )
                    if (group.m_clientInventoryUpdate?.TryGetValue(client, out var data) == true)
                        found[
                            $"{block.Position.X},{block.Position.Y},{block.Position.Z} items{i}"
                        ] = string.Join(
                            " ",
                            data.ClientItems.Select(item =>
                                (ids ? item.Item.ItemId + "/" : "")
                                + item.Item.Content.SubtypeName
                                + ":"
                                + KeepViewProbe.GridView.N((double)item.Amount)
                            )
                        );
        return found;
    }

    private static object Wrong(MyCubeGrid grid, Endpoint client, string what, bool on)
    {
        const uint id = 4000000;
        MyInventory box = Cargo(grid)[0];
        if (what == "stack" && on)
            box.m_items.Add(
                new MyPhysicalInventoryItem(1, new MyObjectBuilder_Ingot { SubtypeName = "Gold" })
                {
                    ItemId = id,
                }
            );
        else if (what == "stack")
            box.m_items.RemoveAll(item => item.ItemId == id);
        else
        {
            var server = (MyReplicationServer)MyMultiplayer.ReplicationLayer;
            List<MyEntityInventoryStateGroup.ClientInvetoryData> has = server
                .m_replicableGroups.Where(pair =>
                    pair.Key is MyInventoryReplicable items && items.Instance == box
                )
                .SelectMany(pair => pair.Value)
                .OfType<MyEntityInventoryStateGroup>()
                .Single()
                .m_clientInventoryUpdate[client]
                .ClientItems;
            MyEntityInventoryStateGroup.ClientInvetoryData first = has[0];
            first.Amount += on ? 3 : -3;
            has[0] = first;
        }
        return new { on };
    }

    private static readonly Dictionary<long, (int Every, int Frames, int Added)> Feeds = new();

    private static object Feed(MyCubeGrid grid, bool on, int every)
    {
        Feeds.Remove(grid.EntityId, out var was);
        MyInventory[] boxes = Cargo(grid).Take(2).ToArray();
        if (on)
        {
            Feeds[grid.EntityId] = (every, 0, 0);
            foreach (MyInventory box in boxes)
            {
                box.ClearItems();
                box.AddItems(40, new MyObjectBuilder_Ingot { SubtypeName = "Iron" });
            }
        }
        string[] at = boxes
            .Select(box => ((MyCubeBlock)box.Owner).Position)
            .Select(at => $"{at.X},{at.Y},{at.Z}")
            .ToArray();
        return new
        {
            fed = at[0],
            still = at[1],
            block = ((MyCubeBlock)boxes[0].Owner).EntityId,
            added = was.Added,
        };
    }

    internal static object Fill(MyCubeGrid grid)
    {
        List<MyInventory> boxes = grid.GetFatBlocks<MyCargoContainer>()
            .Select(box => (MyInventory)box.GetInventory(0))
            .ToList();
        // Different in every container, as in a player's base: the state that carries them is packed.
        var random = new Random(1);
        MyDefinitionId[] items = MyDefinitionManager
            .Static.GetAllDefinitions()
            .OfType<MyPhysicalItemDefinition>()
            .Select(item => item.Id)
            .Where(id =>
                id.TypeId == typeof(MyObjectBuilder_Component)
                || id.TypeId == typeof(MyObjectBuilder_Ingot)
                || id.TypeId == typeof(MyObjectBuilder_Ore)
            )
            .OrderBy(id => id.ToString())
            .ToArray();
        foreach (MyInventory box in boxes)
        {
            box.ClearItems();
            box.m_nextItemID = (uint)random.Next(2000);
            random.Shuffle(items);
            foreach (MyDefinitionId id in items.Take(10))
                box.AddItems(
                    id.TypeId == typeof(MyObjectBuilder_Component)
                        ? random.Next(1, 30)
                        : (MyFixedPoint)(1 + 50 * random.NextDouble()),
                    MyObjectBuilderSerializerKeen.CreateNewObject(id)
                );
        }
        return new { containers = boxes.Count, stacks = boxes.Sum(box => box.GetItemsCount()) };
    }

    private static readonly List<object> Timings = new();
    private static bool s_timed;

    private static object Timing()
    {
        if (!s_timed)
            foreach (
                string method in new[]
                {
                    nameof(ReplicationClientViewPatch.Export),
                    nameof(ReplicationClientViewPatch.Adopt),
                }
            )
                new Harmony("ClusterTestPlugin.timing").Patch(
                    AccessTools.Method(typeof(ReplicationClientViewPatch), method),
                    prefix: new HarmonyMethod(typeof(ChangesRoutes), nameof(Begins)),
                    postfix: new HarmonyMethod(typeof(ChangesRoutes), nameof(Ends))
                );
        s_timed = true;
        object[] rows = Timings.ToArray();
        Timings.Clear();
        return rows;
    }

    private static void Begins(out long __state) =>
        __state = System.Diagnostics.Stopwatch.GetTimestamp();

    private static void Ends(System.Reflection.MethodBase __originalMethod, long __state) =>
        Timings.Add(
            new
            {
                what = __originalMethod.Name,
                ms = Math.Round(
                    System.Diagnostics.Stopwatch.GetElapsedTime(__state).TotalMilliseconds,
                    1
                ),
            }
        );

    private static object Stacks(MyCubeGrid grid, string what, long body)
    {
        MyInventory box = Cargo(grid)[0];
        if (what == "one")
        {
            box.ClearItems();
            box.AddItems(40, new MyObjectBuilder_Ingot { SubtypeName = "Iron" });
        }
        else if (what == "split")
            MyInventory.Transfer(box, box, box.GetItemAt(0).Value.ItemId, box.GetItemsCount(), 20);
        else if (what == "merge")
            MyInventory.Transfer(box, box, box.GetItemAt(1).Value.ItemId, 0);
        else if (what is "iron" or "more")
        {
            box.AddItems(10, new MyObjectBuilder_Ingot { SubtypeName = "Iron" });
            if (what == "more")
                box.AddItems(7, new MyObjectBuilder_Ingot { SubtypeName = "Nickel" });
        }
        var block = (MyCubeBlock)box.Owner;
        return new
        {
            block = block.EntityId,
            at = $"{block.Position.X},{block.Position.Y},{block.Position.Z}",
            items = KeepViewProbe.GridView.Items(box),
            ids = KeepViewProbe.GridView.Items(box, ids: true),
            suit = MyEntities.TryGetEntityById(body, out MyEntity wearer)
                ? KeepViewProbe.GridView.Items(MyEntityExtensions.GetInventory(wearer))
                : null,
        };
    }

    private static object DockAct(MyCubeGrid grid, string action)
    {
        MyShipConnector connector = grid.GetFatBlocks<MyShipConnector>().First();
        var script = (Sandbox.ModAPI.Ingame.IMyShipConnector)connector;
        if (action != "move")
        {
            if (action == "open")
                script.Disconnect();
            else
                script.Connect();
            return new { status = script.Status.ToString() };
        }
        MyInventory from = connector.GetInventory(),
            to = connector.m_other.GetInventory();
        from.AddItems(5, new MyObjectBuilder_Ore { SubtypeName = "Iron" });
        MyFixedPoint had = to.CurrentMass;
        int last = from.GetItemsCount() - 1;
        bool moved = ((VRage.Game.ModAPI.Ingame.IMyInventory)from).TransferItemTo(
            (VRage.Game.ModAPI.Ingame.IMyInventory)to,
            last,
            null,
            true,
            null
        );
        return new { moved, arrived = (double)(to.CurrentMass - had) };
    }

    private static object Docks(MyCubeGrid grid) =>
        grid.GetFatBlocks<MyShipConnector>()
            .Where(connector => connector.m_connectionState.Value.OtherEntityId != 0)
            .Select(connector =>
            {
                MyShipConnector other = connector.m_other;
                Vector3 speed = default;
                if (other != null)
                    speed =
                        grid.Physics.GetVelocityAtPoint(other.PositionComp.GetPosition())
                        - other.CubeGrid.Physics.GetVelocityAtPoint(
                            other.PositionComp.GetPosition()
                        );
                return new
                {
                    connector.Connected,
                    connector.InConstraint,
                    inWorld = connector.m_constraint?.InWorld,
                    status = ((Sandbox.ModAPI.Ingame.IMyShipConnector)connector).Status.ToString(),
                    sameGroup = other != null
                        && MyCubeGridGroups.Static.Physical.HasSameGroup(grid, other.CubeGrid),
                    apart = other == null
                        ? -1
                        : Vector3D.Distance(
                            connector.PositionComp.GetPosition(),
                            other.PositionComp.GetPosition()
                        ),
                    speed = speed.Length(),
                };
            })
            .ToArray();

    private static object Geared(Vector3D at)
    {
        var plate = new RichTestHarness.GridBuilder(
            "changes-plate",
            at + new Vector3D(0, -7, 0),
            Owner(0)
        );
        for (int x = -4; x <= 4; x++)
        for (int z = -4; z <= 4; z++)
            plate.Armor(x, 0, z);
        plate.Add<MyObjectBuilder_Reactor>("LargeBlockSmallGenerator", 4, 1, 4);
        plate.Add<MyObjectBuilder_InteriorLight>("SmallLight", 4, 1, 2);
        plate.Add<MyObjectBuilder_MotorStator>("LargeStator", -4, 1, -4);
        var ship = new RichTestHarness.GridBuilder("changes-geared", at, Owner(0));
        for (int z = 0; z <= 2; z++)
            ship.Armor(0, 0, z);
        ship.Add<MyObjectBuilder_LandingGear>("LargeBlockLandingGear", 0, -2, 0).AutoLock = false;
        ship.Add<MyObjectBuilder_Reactor>("LargeBlockSmallGenerator", 0, 1, 0);
        ship.Add<MyObjectBuilder_ExtendedPistonBase>("LargePistonBase", 0, 1, 2).Velocity = 0.03f;
        MyEntity first = plate.Build();
        return new { plate = first.EntityId, ship = ship.Build().EntityId };
    }

    // ------------------------------------------------------------------ the comparison

    private static object Watch(string dir)
    {
        Directory.CreateDirectory(dir);
        if (s_dir == null)
        {
            var harmony = new Harmony("ClusterTestPlugin.changes");
            Type type = typeof(GhostGrids);
            harmony.Patch(
                AccessTools.Method(type, "SendEnd"),
                prefix: new HarmonyMethod(typeof(ChangesRoutes), nameof(Ending))
            );
            harmony.Patch(
                AccessTools.Method(type, "WriteUnitSave"),
                prefix: new HarmonyMethod(typeof(ChangesRoutes), nameof(Saved))
            );
            harmony.Patch(
                AccessTools.Method(type, "StartUnit"),
                postfix: new HarmonyMethod(typeof(ChangesRoutes), nameof(Started))
            );
            harmony.Patch(
                AccessTools.Method(type, "Materialize"),
                postfix: new HarmonyMethod(typeof(ChangesRoutes), nameof(Built))
            );
        }
        s_dir = dir;
        return new { dir };
    }

    private static string FileOf(long unit, long stamp) => Path.Combine(s_dir, $"{unit}-{stamp}");

    /// <summary>The state of a stopped or parked unit, as its owner has it.</summary>
    private static void Saved(
        long unit,
        MyObjectBuilder_CubeGrid[] builders,
        long stamp,
        long periodicEpoch
    )
    {
        string file = FileOf(unit, stamp);
        if (periodicEpoch != 0 || File.Exists(file + ".json"))
            return;
        File.WriteAllBytes(file + ".state", PartitionSaveFile.SerializeEntities(builders));
        foreach (MyObjectBuilder_CubeGrid grid in builders)
            File.WriteAllBytes(
                $"{file}-{grid.EntityId}.owner-header",
                GhostGrids.Encode(grid).Header
            );
        var hashes = builders.ToDictionary(
            grid => grid.EntityId,
            grid => Hashes(GhostGrids.Encode(grid))
        );
        File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(hashes));
        File.Move(file + ".tmp", file + ".json");
        Plugin.Log($"changes: saved stamp={stamp} {Poses(builders)} live {LivePoses(builders)}");
        if (Tops.TryGetValue(unit, out Queue<string> lines))
            File.WriteAllLines(file + ".top", lines);
    }

    /// <summary>The save of a stopped unit can come after its start, when a periodic one is still being written.</summary>
    private static void Ending(GhostGrids.StoppedUnit stopped) =>
        Saved(stopped.Unit, stopped.Builders, stopped.Stamp, 0);

    private static Dictionary<long, string> Hashes(GhostGrids.GridState state)
    {
        Dictionary<long, string> hashes = state.Blocks.ToDictionary(
            block => block.Key,
            block => Hash(block.Value)
        );
        hashes[0] = Hash(state.Header);
        return hashes;
    }

    private static string Hash(byte[] bytes) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes), 0, 8);

    private static void Started(GhostGrids.ShadowUnit shadow)
    {
        // Byte by byte: what this node was sent and what the owner stopped with.
        string file = FileOf(shadow.Unit, shadow.Stamp) + ".json";
        List<string> wire = new();
        if (!File.Exists(file))
            wire.Add("no final state of the owner");
        else
        {
            var owner = JsonSerializer.Deserialize<Dictionary<long, Dictionary<long, string>>>(
                File.ReadAllText(file)
            );
            foreach (long grid in owner.Keys.Union(shadow.Grids.Keys))
            {
                if (
                    !owner.TryGetValue(grid, out Dictionary<long, string> theirs)
                    || !shadow.Grids.TryGetValue(grid, out GhostGrids.GridState state)
                )
                {
                    wire.Add($"grid {grid} is on one side only");
                    continue;
                }
                Dictionary<long, string> mine = Hashes(state);
                if (theirs.GetValueOrDefault(0) != mine[0])
                    File.WriteAllBytes(
                        FileOf(shadow.Unit, shadow.Stamp) + $"-{grid}.target-header",
                        state.Header
                    );
                wire.AddRange(
                    theirs
                        .Keys.Union(mine.Keys)
                        .Where(key => theirs.GetValueOrDefault(key) != mine.GetValueOrDefault(key))
                        .Select(key => $"grid {grid} block {key}")
                );
            }
        }
        Compare("flip", shadow.Unit, shadow.Stamp, wire, shadow.Patched, shadow.Rebuilt);
    }

    private static void Built(long unit, long stamp, string from)
    {
        if (!from.StartsWith("its shadow", StringComparison.Ordinal))
            Compare(from, unit, stamp, new(), 0, 0);
    }

    /// <summary>Field by field, in the frame of the start: the grids here and the owner's last state.</summary>
    private static void Compare(
        string how,
        long unit,
        long stamp,
        List<string> wire,
        long patched,
        long rebuilt
    )
    {
        List<string> differs;
        int blocks = 0,
            grids = 0;
        double topOffInState = -1;
        string file = FileOf(unit, stamp) + ".state";
        if (!File.Exists(file))
            differs = ["no final state of the owner"];
        else
        {
            int count = JsonSerializer
                .Deserialize<Dictionary<long, Dictionary<long, string>>>(
                    File.ReadAllText(FileOf(unit, stamp) + ".json")
                )
                .Count;
            MyObjectBuilder_EntityBase[] owner = PartitionSaveFile
                .DeserializeEntities(File.ReadAllBytes(file), count)
                .OrderBy(grid => grid.EntityId)
                .ToArray();
            MyObjectBuilder_EntityBase[] mine = owner
                .Select(grid => MyEntities.GetEntityById(grid.EntityId))
                .Where(grid => grid is { MarkedForClose: false } && !GhostGrids.IsGhost(grid))
                .Select(grid => grid.GetObjectBuilder())
                .ToArray();
            topOffInState = TopOff(unit, owner.Cast<MyObjectBuilder_CubeGrid>().ToArray());
            grids = mine.Length;
            blocks = mine.OfType<MyObjectBuilder_CubeGrid>().Sum(grid => grid.CubeBlocks.Count);
            // The order of a grid's blocks says nothing.
            foreach (
                MyObjectBuilder_CubeGrid grid in owner.Concat(mine).Cast<MyObjectBuilder_CubeGrid>()
            )
                grid.CubeBlocks.Sort(
                    (a, b) =>
                        (a.Min.X, a.Min.Y, a.Min.Z, a.EntityId).CompareTo(
                            (b.Min.X, b.Min.Y, b.Min.Z, b.EntityId)
                        )
                );
            differs = ImportRoundTrip.Residuals(owner, mine);
            Plugin.Log(
                $"changes: {how} stamp={stamp} owner {Poses(owner)} here {Poses(mine)} live {LivePoses(owner)}"
            );
            if (mine.Length != owner.Length)
                differs.Add($"{mine.Length} grids of {owner.Length}");
        }
        Results.Add(
            new
            {
                how,
                unit,
                stamp,
                grids,
                blocks,
                topOff = MyEntities.GetEntityById(unit) is MyCubeGrid hull ? TopOff(hull) : -1,
                topOffInState,
                patched,
                rebuilt,
                wire = wire.Count,
                wireFirst = wire.Take(5).ToArray(),
                differs = differs.Count,
                differsFirst = differs.Take(12).ToArray(),
                shape = ImportRoundTrip.ResidualShape(differs, out _).Take(12).ToArray(),
            }
        );
        Plugin.Log(
            $"changes: {how} unit={unit} stamp={stamp} grids={grids} blocks={blocks} wire={wire.Count} differs={differs.Count} {string.Join(" | ", differs.Take(6))}"
        );
    }

    // ------------------------------------------------------------------ the ship

    private static object Ship(Vector3D at, int armor)
    {
        var ship = new RichTestHarness.GridBuilder("changes-ship", at, Owner(0));
        int made = 0;
        for (int y = 0; made < Math.Max(armor, Wide * Wide); y--)
        for (int x = 0; x < Wide; x++)
        for (int z = 0; z < Wide && made < Math.Max(armor, Wide * Wide); z++, made++)
            ship.Armor(x, y, z);
        // The panel and the light hold on to one of their neighbors.
        for (int x = 12; x <= 16; x++)
        {
            ship.Armor(x, 2, 1);
            ship.Armor(x, 1, 0);
            ship.Armor(x, 1, 2);
            if (x % 2 == 0)
                ship.Armor(x, 1, 1);
        }
        ship.Add<MyObjectBuilder_Reactor>("LargeBlockSmallGenerator", 1, 1, 1);
        ship.Add<MyObjectBuilder_BatteryBlock>(
            "LargeBlockBatteryBlock",
            3,
            1,
            1
        ).CurrentStoredPower = 1;
        ship.Add<MyObjectBuilder_Cockpit>("LargeBlockCockpitSeat", 5, 1, 1);
        ship.Add<MyObjectBuilder_TimerBlock>("TimerBlockLarge", 7, 1, 1);
        ship.Add<MyObjectBuilder_CargoContainer>("LargeBlockSmallContainer", 9, 1, 1);
        ship.Add<MyObjectBuilder_CargoContainer>("LargeBlockSmallContainer", 11, 1, 1);
        ship.Add<MyObjectBuilder_TextPanel>("LargeTextPanel", 13, 1, 1);
        ship.Add<MyObjectBuilder_InteriorLight>("SmallLight", 15, 1, 1);
        ship.Add<MyObjectBuilder_Gyro>("LargeBlockGyro", 17, 1, 1);
        ship.Add<MyObjectBuilder_RemoteControl>("LargeBlockRemoteControl", 19, 1, 1);
        ship.Add<MyObjectBuilder_MyProgrammableBlock>("LargeProgrammableBlock", 21, 1, 1);
        ship.Add<MyObjectBuilder_Assembler>("LargeAssembler", 1, 1, 6);
        ship.Add<MyObjectBuilder_Refinery>("LargeRefinery", 6, 1, 6);
        ship.Add<MyObjectBuilder_OxygenTank>("LargeHydrogenTank", 11, 1, 6);
        ship.Add<MyObjectBuilder_MotorStator>("LargeStator", 17, 1, 6);
        ship.Add<MyObjectBuilder_SmallMissileLauncher>("LargeMissileLauncher", 20, 1, 6);
        // It holds on to one of its neighbors too.
        ship.Armor(14, 1, 3);
        ship.Armor(14, 1, 5);
        ship.Armor(13, 1, 4);
        ship.Armor(15, 1, 4);
        ship.Armor(14, 2, 4);
        ship.Armor(14, 2, 3); // Holds the one above: the sound block has a mount on its back only.
        ship.Add<MyObjectBuilder_SoundBlock>("LargeBlockSoundBlock", 14, 1, 4);
        ship.Add<MyObjectBuilder_Jukebox>("Jukebox", 9, 1, 11);
        ship.Add<MyObjectBuilder_Thrust>("LargeBlockSmallThrust", 23, 1, 6);
        ship.Add<MyObjectBuilder_AirtightSlideDoor>("LargeBlockSlideDoor", 1, 1, 11);
        ship.Add<MyObjectBuilder_Cockpit>("OpenCockpitLarge", 3, 1, 11);
        ship.Add<MyObjectBuilder_Cockpit>("PassengerSeatLarge", 5, 1, 11);
        // SE-3358: each between armor blocks, whichever side it holds on to.
        for (int x = 12; x <= 20; x += 2)
            ship.Armor(x, 1, 11);
        for (int x = 17; x <= 19; x += 2)
        {
            ship.Armor(x, 1, 10);
            ship.Armor(x, 1, 12);
        }
        ship.Add<MyObjectBuilder_Beacon>("LargeBlockBeacon", 13, 1, 11);
        ship.Add<MyObjectBuilder_Searchlight>("LargeSearchlight", 15, 1, 11);
        ship.Add<MyObjectBuilder_SensorBlock>("LargeBlockSensor", 17, 1, 11);
        ship.Add<MyObjectBuilder_TerminalBlock>("LargeBlockAccessPanel3", 19, 1, 11);
        // SE-3369: with settings that no Sync carries. On a strip beside the hull, between armor blocks.
        for (int z = 0; z <= 10; z++)
        {
            ship.Armor(-1, 0, z);
            ship.Armor(-2, 0, z);
            if (z % 2 == 0)
                ship.Armor(-2, 1, z);
        }
        ship.Add<MyObjectBuilder_ConveyorSorter>("LargeBlockConveyorSorter", -2, 1, 1);
        ship.Add<MyObjectBuilder_Projector>("LargeProjector", -2, 1, 3);
        ship.Add<MyObjectBuilder_EventControllerBlock>("EventControllerLarge", -2, 1, 5);
        ship.Add<MyObjectBuilder_TurretControlBlock>("LargeTurretControlBlock", -2, 1, 7);
        ship.Add<MyObjectBuilder_Warhead>("LargeWarhead", -2, 1, 9).CountdownMs = 3600000;
        // SE-3184: behind them, a farm and a door that swings. Not from z = 14 on, where Raze takes blocks.
        for (int z = 11; z <= 12; z++)
        for (int x = -4; x <= -1; x++)
            ship.Armor(x, 0, z);
        ship.Add<MyObjectBuilder_FunctionalBlock>("LargeBlockAlgaeFarm", -4, 1, 12);
        ship.Add<MyObjectBuilder_Door>("", -3, 1, 11);
        var grid = (MyCubeGrid)ship.Build();
        // A shadow that used the toolbar of its sensor would switch its light, which the owner has done.
        First<MySensorBlock>(grid)
            .Toolbar.SetItemAtIndex(
                0,
                MyToolbarItemFactory.CreateToolbarItem(
                    new MyObjectBuilder_ToolbarItemTerminalBlock
                    {
                        _Action = "OnOff",
                        BlockEntityId = First<MyInteriorLight>(grid).EntityId,
                    }
                )
            );
        foreach (MyRefinery refinery in grid.GetFatBlocks<MyRefinery>())
            refinery.InputInventory.AddItems(
                5000,
                new MyObjectBuilder_Ore { SubtypeName = "Iron" }
            );
        return new { grid = grid.EntityId, blocks = grid.BlocksCount };
    }

    /// <summary>Identities every node has. Their ids are near each other.</summary>
    private static long Owner(int index)
    {
        long[] all = MySession
            .Static.Players.GetAllIdentities()
            .Select(identity => identity.IdentityId)
            .OrderBy(id => id)
            .ToArray();
        return all.Length == 0 ? 0 : all[index % all.Length];
    }

    // ------------------------------------------------------------------ the changes

    public static void Update()
    {
        foreach ((long id, Queue<string> lines) in Tops)
            if (MyEntities.GetEntityById(id) is MyCubeGrid { MarkedForClose: false } ship)
            {
                WatchJump(id, ship);
                lines.Enqueue(TopLine(ship));
                if (lines.Count > 400)
                    lines.Dequeue();
            }
        foreach (long id in Feeds.Keys.ToArray())
            if (
                MyEntities.GetEntityById(id) is MyCubeGrid { MarkedForClose: false } fed
                && !GhostGrids.IsGhost(fed)
            )
            {
                (int every, int frames, int added) = Feeds[id];
                bool now = ++frames % every == 0;
                if (now)
                    Cargo(fed)[0].AddItems(1, new MyObjectBuilder_Ingot { SubtypeName = "Iron" });
                Feeds[id] = (every, frames, added + (now ? 1 : 0));
            }
        foreach ((long id, Run run) in Runs)
        {
            if (
                MyEntities.GetEntityById(id) is not MyCubeGrid { MarkedForClose: false } grid
                || GhostGrids.IsGhost(grid)
            )
                continue;
            WatchTop(grid, run);
            if (++run.Frame % run.Every != 0)
                continue;
            bool structural =
                run.Mode == "all" && run.Random.Next(3) == 0
                || run.Mode is "once" or "all" && run.Structural < 2;
            // calm: without the toolbars, whose changes make the target build the ship again.
            Action<MyCubeGrid, Random>[] kinds =
                structural ? Structural
                : run.Mode == "calm"
                    ? [.. Values.Where(kind => kind != Bar && !run.Skip.Contains(kind.Method.Name))]
                : Values;
            Action<MyCubeGrid, Random> kind = kinds[run.Random.Next(kinds.Length)];
            if (run.Mode == "each") // every kind once, blocks first: a later one may need the new ones
            {
                structural = false;
                kinds =
                [
                    .. Structural
                        .Concat(Values)
                        .Concat(Others)
                        .Where(one => !run.Skip.Contains(one.Method.Name)),
                ];
                if (run.Frame / run.Every > kinds.Length)
                    continue;
                kind = kinds[run.Frame / run.Every - 1];
            }
            if (structural)
                run.Structural++;
            try
            {
                kind(grid, run.Random);
            }
            catch (InvalidOperationException exception)
            {
                Results.Add(
                    new
                    {
                        unit = id,
                        how = "change",
                        kind = kind.Method.Name,
                    }
                );
                Plugin.Log(
                    $"changes: {kind.Method.Name} of {id} fails, {exception.Message}: {string.Join(", ", grid.GetFatBlocks().Select(block => block.GetType().Name + block.Position))}"
                );
                continue;
            }
            run.Last = kind.Method.Name;
            run.Made[kind.Method.Name] = run.Made.GetValueOrDefault(kind.Method.Name) + 1;
        }
    }

    /// <summary>Logs when the rotor's top gets further from its place than before, with the change made last.</summary>
    private static void WatchTop(MyCubeGrid grid, Run run)
    {
        double off = TopOff(grid);
        if (off < run.TopOff * 1.5)
            return;
        run.TopOff = off;
        Plugin.Log(
            $"changes: the rotor's top of {grid.EntityId} is {off:0.0000} m off, frame {run.Frame}, after {run.Last}, {TopLine(grid)}"
        );
    }

    private static string Poses(IEnumerable<MyObjectBuilder_EntityBase> grids) =>
        string.Join(
            ", ",
            grids
                .OfType<MyObjectBuilder_CubeGrid>()
                .Select(grid =>
                    Pose(
                        grid.PositionAndOrientation.Value.GetMatrix(),
                        grid.LinearVelocity,
                        grid.AngularVelocity
                    )
                )
        );

    private static string LivePoses(IEnumerable<MyObjectBuilder_EntityBase> grids) =>
        string.Join(
            ", ",
            grids
                .Select(grid => MyEntities.GetEntityById(grid.EntityId) as MyCubeGrid)
                .Where(grid => grid?.Physics != null)
                .Select(grid =>
                    Pose(
                        grid.WorldMatrix,
                        grid.Physics.LinearVelocity,
                        grid.Physics.AngularVelocity
                    )
                )
        );

    private static string Pose(MatrixD at, Vector3 speed, Vector3 spin)
    {
        static string Three(Vector3D v) => $"{v.X:0.00000} {v.Y:0.00000} {v.Z:0.00000}";
        return $"[at {Three(at.Translation)} f {Three(at.Forward)} u {Three(at.Up)} v {Three(speed)} w {Three(spin)}]";
    }

    private static string TopLine(MyCubeGrid grid)
    {
        if (grid.GetFatBlocks<MyMotorStator>().FirstOrDefault() is not { } rotor)
            return "no rotor";
        MyGridPhysics hull = grid.Physics,
            top = rotor.TopGrid?.Physics;
        Vector3 at =
            top == null
                ? default
                : hull.GetVelocityAtPoint(rotor.TopGrid.PositionComp.GetPosition());
        return $"{Sandbox.MySandboxGame.Static.SimulationFrameCounter} ghost {GhostGrids.IsGhost(grid)} off {TopOff(grid):0.0000} speed {hull?.LinearVelocity.Length():0.00} spin {hull?.AngularVelocity.Length():0.000} "
            + $"the top moves by {(top == null ? -1 : (top.LinearVelocity - at).Length()):0.000}, attached {rotor.IsAttached}, constraint {rotor.SafeConstraint?.InWorld} {rotor.SafeConstraint?.Enabled}, "
            + $"active {hull?.RigidBody?.IsActive} {top?.RigidBody?.IsActive}, type {hull?.RigidBody?.GetMotionType()} {top?.RigidBody?.GetMotionType()}, mass {hull?.RigidBody?.Mass:0} {top?.RigidBody?.Mass:0}, "
            + $"velocity {rotor.TargetVelocityRPM:0.0}, locked {rotor.m_rotorLock.Value}, lock {rotor.m_isLockActive.Value}";
    }

    /// <summary>By the measure of MyMotorStator.AlignGridsForAttach.</summary>
    private static double TopOff(MyCubeGrid grid, double none = 0) =>
        grid.GetFatBlocks<MyMotorStator>()
            .Where(rotor => rotor.TopBlock != null)
            .Select(rotor =>
                Vector3D.Distance(
                    Vector3D.Transform(rotor.DummyPosition, grid.WorldMatrix),
                    Vector3D.Transform(
                        rotor.TopBlock.Position * rotor.TopGrid.GridSize,
                        rotor.TopGrid.WorldMatrix
                    )
                )
            )
            .DefaultIfEmpty(none)
            .Max();

    /// <summary>The same in a state. The game sends an orientation as three parts of a quaternion, and the fourth follows
    /// from them: for a ship that is turned by nearly 180 degrees that is up to 0.2 degrees off.</summary>
    private static double TopOff(long unit, MyObjectBuilder_CubeGrid[] state)
    {
        if (
            MyEntities.GetEntityById(unit) is not MyCubeGrid hull
            || hull.GetFatBlocks<MyMotorStator>().FirstOrDefault() is not { } rotor
            || Top(rotor) is not { } top
        )
            return -1;
        MatrixD Of(MyCubeGrid grid) =>
            state
                .First(one => one.EntityId == grid.EntityId)
                .PositionAndOrientation.Value.GetMatrix();
        return Vector3D.Distance(
            Vector3D.Transform(rotor.DummyPosition, Of(hull)),
            Vector3D.Transform(top.Position * top.CubeGrid.GridSize, Of(top.CubeGrid))
        );
    }

    /// <summary>The top the rotor holds or, in its first frame, is about to take.</summary>
    private static MyCubeBlock Top(MyMotorStator rotor) =>
        MyEntities.GetEntityById(rotor.m_connectionState.Value.TopBlockId ?? 0) as MyCubeBlock;

    /// <summary>Where the top was in the ship in the last frame. One that is put back into place jumps.</summary>
    private static readonly Dictionary<long, Vector3D> TopAt = new();

    private static void WatchJump(long id, MyCubeGrid ship)
    {
        if (
            GhostGrids.IsGhost(ship)
            || ship.GetFatBlocks<MyMotorStator>().FirstOrDefault() is not { } rotor
            || Top(rotor) is not { } top
        )
        {
            TopAt.Remove(id);
            return;
        }
        Vector3D at = Vector3D.Transform(
            top.PositionComp.GetPosition(),
            ship.PositionComp.WorldMatrixNormalizedInv
        );
        if (TopAt.TryGetValue(id, out Vector3D before) && Vector3D.Distance(at, before) > 0.005)
            Plugin.Log(
                $"changes: the rotor's top of {id} jumps by {Vector3D.Distance(at, before):0.0000} m"
            );
        TopAt[id] = at;
    }

    private static readonly Action<MyCubeGrid, Random>[] Structural =
    [
        AddBlock,
        AddLight,
        Raze,
        Grind,
        Damage,
        Paint,
    ];

    private static readonly Action<MyCubeGrid, Random>[] Values =
    [
        Name,
        CustomData,
        Text,
        Light,
        Move,
        Items,
        Produce,
        Ore,
        Bar,
        NewOwner,
        Share,
        Battery,
        Tank,
        Gyro,
        Rotor,
        Sound,
        Music,
        Thrust,
        Dampeners,
        Radius,
        Searchlight,
        Stockpile,
        Sensor,
        Panel,
        Door,
        SwingDoor,
        Farm,
    ];

    /// <summary>What a shadow doesn't follow in place, made after a start only.</summary>
    private static readonly Action<MyCubeGrid, Random>[] Others =
    [
        Group,
        Filter,
        AssemblerMode,
        Projection,
        Image,
        Watched,
        Tools,
        Countdown,
    ];

    private static void Filter(MyCubeGrid grid, Random random) =>
        ((Sandbox.ModAPI.Ingame.IMyConveyorSorter)First<MyConveyorSorter>(grid)).SetFilter(
            random.Next(2) == 0
                ? Sandbox.ModAPI.Ingame.MyConveyorSorterMode.Whitelist
                : Sandbox.ModAPI.Ingame.MyConveyorSorterMode.Blacklist,
            [
                new(
                    new MyDefinitionId(
                        typeof(MyObjectBuilder_Ingot),
                        random.Next(2) == 0 ? "Iron" : "Nickel"
                    )
                ),
            ]
        );

    private static void AssemblerMode(MyCubeGrid grid, Random random)
    {
        MyAssembler assembler = First<MyAssembler>(grid);
        assembler.RequestDisassembleEnabled(false);
        assembler.RequestRepeatEnabled(!assembler.RepeatEnabled);
        // The client swaps its queues with this one.
        assembler.RequestDisassembleEnabled(assembler.RepeatEnabled);
    }

    private static void Projection(MyCubeGrid grid, Random random) =>
        First<MyProjectorBase>(grid)
            .SendNewOffset(
                new Vector3I(random.Next(9), random.Next(9), random.Next(9)),
                new Vector3I(random.Next(3), 0, 0),
                1,
                random.Next(2) == 0
            );

    private static void Image(MyCubeGrid grid, Random random)
    {
        var screen = (Sandbox.ModAPI.Ingame.IMyTextSurface)First<MyTextPanel>(grid);
        var all = new List<string>();
        screen.GetSelectedImages(all);
        screen.RemoveImagesFromSelection(all);
        screen.AddImageToSelection(random.Next(2) == 0 ? "Danger" : "Arrow");
    }

    /// <summary>One block instead of the one before.</summary>
    private static void Watched(MyCubeGrid grid, Random random)
    {
        MyEventControllerBlock controller = First<MyEventControllerBlock>(grid);
        List<long> before = controller.m_selectedBlocks.Keys.ToList();
        MyMultiplayer.RaiseEvent(controller, x => x.RemoveBlocks, before);
        MyMultiplayer.RaiseEvent(
            controller,
            x => x.AddBlocks,
            new List<long> { Any(grid, random).EntityId }
        );
    }

    private static void Tools(MyCubeGrid grid, Random random)
    {
        MyTurretControlBlock turret = First<MyTurretControlBlock>(grid);
        long gun = First<Sandbox.Game.Weapons.MySmallMissileLauncher>(grid).EntityId;
        if (turret.m_boundTools.ContainsKey(gun))
            MyMultiplayer.RaiseEvent(turret, x => x.ToolUnselectionRequest, new List<long> { gun });
        else
            MyMultiplayer.RaiseEvent(turret, x => x.ToolSelectionRequest, new List<long> { gun });
    }

    private static void Countdown(MyCubeGrid grid, Random random)
    {
        MyWarhead warhead = First<MyWarhead>(grid);
        MyMultiplayer.RaiseEvent(warhead, x => x.SetCountdown, !warhead.IsCountingDown);
    }

    private static void Door(MyCubeGrid grid, Random random)
    {
        MyAirtightDoorGeneric door = First<MyAirtightDoorGeneric>(grid);
        door.Open = !door.Open;
    }

    private static void SwingDoor(MyCubeGrid grid, Random random)
    {
        MyDoor door = First<MyDoor>(grid);
        door.Open = !door.Open;
    }

    private static void Farm(MyCubeGrid grid, Random random)
    {
        MySolarFoodGenerator farm = grid.GetFatBlocks()
            .Select(block => block.Components.TryGet(out MySolarFoodGenerator one) ? one : null)
            .First(one => one != null);
        farm.m_itemProductionRemainingFrames = 1000 + random.Next(5000);
        farm.m_progress.Value = (float)random.NextDouble();
    }

    private static void Group(MyCubeGrid grid, Random random)
    {
        var group = new MyBlockGroup();
        group.Name.Append("group " + random.Next(3));
        for (int i = 0; i < 3; i++)
            group.Blocks.Add(Any(grid, random));
        grid.ModifyGroup(group);
    }

    private static T First<T>(MyCubeGrid grid)
        where T : MyCubeBlock => grid.GetFatBlocks<T>().First();

    private static MyTerminalBlock Any(MyCubeGrid grid, Random random)
    {
        MyTerminalBlock[] all = grid.GetFatBlocks<MyTerminalBlock>().ToArray();
        return all[random.Next(all.Length)];
    }

    private static Vector3I Spot(Random random) =>
        new(random.Next(Wide), 1, 14 + random.Next(Wide - 14));

    private static void AddBlock(MyCubeGrid grid, Random random) =>
        KeepViewRoutes.Build(grid, Spot(random));

    private static void AddLight(MyCubeGrid grid, Random random) =>
        KeepViewRoutes.Build(
            grid,
            Spot(random),
            new MyDefinitionId(typeof(MyObjectBuilder_InteriorLight), "SmallLight"),
            Vector3.Up
        );

    /// <summary>One of the blocks added, else one of the armor blocks at the edge.</summary>
    private static MySlimBlock Loose(MyCubeGrid grid, Random random)
    {
        MySlimBlock[] added = grid
            .CubeBlocks.Where(block => block.Position.Y == 1 && block.Position.Z >= 14)
            .OrderBy(block => block.Position.X * 100 + block.Position.Z)
            .ToArray();
        return added.Length > 0
            ? added[random.Next(added.Length)]
            : grid.GetCubeBlock(new Vector3I(random.Next(Wide), 0, Wide - 1));
    }

    private static void Raze(MyCubeGrid grid, Random random)
    {
        if (Loose(grid, random) is { } block)
            grid.RazeBlock(block.Position);
    }

    private static void Grind(MyCubeGrid grid, Random random) =>
        grid.GetCubeBlock(new Vector3I(random.Next(Wide), 0, random.Next(14, Wide)))
            ?.DecreaseMountLevel(20 + random.Next(100), null);

    private static void Damage(MyCubeGrid grid, Random random) =>
        grid.GetCubeBlock(new Vector3I(random.Next(Wide), 0, random.Next(14, Wide)))
            ?.DoDamage(10 + random.Next(300), MyDamageType.Bullet, true, null, 0);

    private static void Paint(MyCubeGrid grid, Random random)
    {
        var at = new Vector3I(random.Next(Wide), 0, random.Next(Wide));
        grid.SkinBlocks(at, at, new Vector3((float)random.NextDouble(), 0.5f, 0.2f), null, false);
    }

    private static void Name(MyCubeGrid grid, Random random) =>
        Any(grid, random).SetCustomName("name " + random.Next());

    private static void CustomData(MyCubeGrid grid, Random random) =>
        Any(grid, random).CustomData = new string('x', random.Next(200)) + random.Next();

    private static void Text(MyCubeGrid grid, Random random)
    {
        var panel = (Sandbox.ModAPI.Ingame.IMyTextSurface)First<MyTextPanel>(grid);
        panel.WriteText("text " + random.Next());
        panel.FontSize = 1 + random.Next(20) / 10f;
    }

    private static void Light(MyCubeGrid grid, Random random)
    {
        MyInteriorLight light = First<MyInteriorLight>(grid);
        light.Enabled = !light.Enabled;
        light.LightColorSync.Value = new Color(
            random.Next(256),
            random.Next(256),
            random.Next(256)
        );
    }

    private static MyInventory[] Cargo(MyCubeGrid grid) =>
        grid.GetFatBlocks<MyCargoContainer>()
            .Where(box => box.Position.Y == 1)
            .Select(box => (MyInventory)box.GetInventory(0))
            .ToArray();

    private static void Move(MyCubeGrid grid, Random random)
    {
        MyInventory[] cargo = Cargo(grid);
        int from = random.Next(2);
        if (cargo[from].GetItemAt(0) is { } item)
            MyInventory.TransferByUser(
                cargo[from],
                cargo[1 - from],
                item.ItemId,
                -1,
                (MyFixedPoint)(random.NextDouble() * 5)
            );
    }

    private static void Items(MyCubeGrid grid, Random random)
    {
        MyInventory box = Cargo(grid)[random.Next(2)];
        if (random.Next(4) == 0)
            box.RemoveItemsOfType(
                (MyFixedPoint)(random.NextDouble() * 20),
                new MyObjectBuilder_Ingot { SubtypeName = "Iron" }
            );
        else
            box.AddItems(
                (MyFixedPoint)(random.NextDouble() * 10),
                random.Next(2) == 0
                    ? new MyObjectBuilder_Ingot { SubtypeName = "Iron" }
                    : new MyObjectBuilder_Ore { SubtypeName = "Ice" }
            );
    }

    private static void Produce(MyCubeGrid grid, Random random)
    {
        MyAssembler assembler = First<MyAssembler>(grid);
        assembler.InputInventory.AddItems(50, new MyObjectBuilder_Ingot { SubtypeName = "Iron" });
        MyBlueprintDefinitionBase plate =
            MyDefinitionManager.Static.TryGetBlueprintDefinitionByResultId(
                new MyDefinitionId(
                    typeof(MyObjectBuilder_Component),
                    random.Next(2) == 0 ? "SteelPlate" : "InteriorPlate"
                )
            );
        assembler.InsertQueueItemRequest(-1, plate, 1 + random.Next(20));
    }

    private static void Ore(MyCubeGrid grid, Random random) =>
        First<MyRefinery>(grid)
            .InputInventory.AddItems(
                1 + random.Next(100),
                new MyObjectBuilder_Ore { SubtypeName = "Iron" }
            );

    private static void Bar(MyCubeGrid grid, Random random)
    {
        MyToolbar bar =
            random.Next(2) == 0
                ? First<MyCockpit>(grid).Toolbar
                : First<MyTimerBlock>(grid).Toolbar;
        MyTerminalBlock target = Any(grid, random);
        bar.SetItemAtIndex(
            random.Next(9),
            random.Next(4) == 0
                ? null
                : MyToolbarItemFactory.CreateToolbarItem(
                    new MyObjectBuilder_ToolbarItemTerminalBlock
                    {
                        _Action = "OnOff",
                        BlockEntityId = target.EntityId,
                    }
                )
        );
    }

    private static void NewOwner(MyCubeGrid grid, Random random) =>
        Own(Any(grid, random), Owner(random.Next(6)), MyOwnershipShareModeEnum.Faction);

    /// <summary>As the game does it on a client's request: here and on the clients.</summary>
    private static void Own(MyCubeBlock block, long owner, MyOwnershipShareModeEnum share)
    {
        block.CubeGrid.OnChangeOwner(block.EntityId, owner, share);
        MyMultiplayer.RaiseEvent(
            block.CubeGrid,
            (MyCubeGrid x) => x.OnChangeOwner,
            block.EntityId,
            owner,
            share
        );
    }

    private static void Share(MyCubeGrid grid, Random random)
    {
        MyTerminalBlock block = Any(grid, random);
        Own(block, block.OwnerId, (MyOwnershipShareModeEnum)random.Next(3));
    }

    private static void Battery(MyCubeGrid grid, Random random)
    {
        MyBatteryBlock battery = First<MyBatteryBlock>(grid);
        battery.CurrentStoredPower = (float)random.NextDouble() * battery.MaxStoredPower;
        // The game sends it only while the battery charges or gives power.
        battery.m_storedPower.Value = battery.CurrentStoredPower;
        ((Sandbox.ModAPI.Ingame.IMyBatteryBlock)battery).ChargeMode =
            (Sandbox.ModAPI.Ingame.ChargeMode)random.Next(3);
    }

    private static void Tank(MyCubeGrid grid, Random random) =>
        First<MyGasTank>(grid).ChangeFilledRatio(random.NextDouble(), true);

    private static void Gyro(MyCubeGrid grid, Random random)
    {
        var gyro = (Sandbox.ModAPI.Ingame.IMyGyro)First<MyGyro>(grid);
        gyro.GyroPower = (float)random.NextDouble();
        gyro.GyroOverride = random.Next(2) == 0;
        if (gyro.GyroOverride)
            gyro.Yaw = random.Next(3);
    }

    private static void Rotor(MyCubeGrid grid, Random random) =>
        ((Sandbox.ModAPI.Ingame.IMyMotorStator)First<MyMotorStator>(grid)).TargetVelocityRPM =
            random.Next(10) / 10f;

    private static void Sound(MyCubeGrid grid, Random random)
    {
        MySoundBlock sound = grid.GetFatBlocks<MySoundBlock>()
            .First(block => block is not MyJukebox);
        sound.Volume = (float)random.NextDouble();
        sound.LoopPeriod = 600;
        sound.SelectSound(random.Next(2) == 0 ? "SoundBlockAlert1" : "SoundBlockAlert2", true);
        if (random.Next(2) == 0)
            sound.RequestPlaySound();
        else
            sound.RequestStopSound();
    }

    private static void Music(MyCubeGrid grid, Random random)
    {
        MyJukebox box = First<MyJukebox>(grid);
        if (box.m_selectedSounds.Count == 0)
            box.m_selectedSounds.AddRange(["SoundBlockAlert1", "SoundBlockAlert2"]);
        if (random.Next(2) == 0)
            box.PlayNext();
        else
            box.PlayOrStop();
    }

    private static void Thrust(MyCubeGrid grid, Random random) =>
        ((Sandbox.ModAPI.Ingame.IMyThrust)First<MyThrust>(grid)).ThrustOverridePercentage =
            random.Next(4) / 100f;

    private static void Dampeners(MyCubeGrid grid, Random random) =>
        grid.EnableDampingInternal(!grid.DampenersEnabled, true);

    private static void Radius(MyCubeGrid grid, Random random) =>
        First<MyBeacon>(grid).m_radius.Value = 100 + random.Next(5000);

    private static void Searchlight(MyCubeGrid grid, Random random)
    {
        MySearchlight light = First<MySearchlight>(grid);
        light.Rotation = (float)random.NextDouble() * 3;
        light.Elevation = (float)random.NextDouble();
        light.SyncRotationAndOrientation();
    }

    private static void Stockpile(MyCubeGrid grid, Random random)
    {
        MyGasTank tank = First<MyGasTank>(grid);
        tank.ChangeStockpileMode(!tank.m_isStockpiling);
    }

    private static void Sensor(MyCubeGrid grid, Random random)
    {
        MySensorBlock sensor = First<MySensorBlock>(grid);
        sensor.m_active.Value = !sensor.m_active.Value;
    }

    private static void Panel(MyCubeGrid grid, Random random)
    {
        MyMaintenancePanelComponent panel = grid.GetFatBlocks()
            .Select(block =>
                block.Components.TryGet(out MyMaintenancePanelComponent one) ? one : null
            )
            .First(one => one != null);
        panel.SetOpen(random.Next(2) == 0);
    }
}
