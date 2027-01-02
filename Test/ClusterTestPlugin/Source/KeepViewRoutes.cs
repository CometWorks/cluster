using System;
using System.Collections.Generic;
using System.Linq;
using ClusterPlugin;
using HarmonyLib;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Definitions;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.EntityComponents;
using Sandbox.Game.Replication;
using Sandbox.Game.Weapons;
using Sandbox.Game.World;
using SpaceEngineers.Game.Entities.Blocks;
using SpaceEngineers.Game.Entities.Blocks.SafeZone;
using VRage;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.Definitions;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.Game.ObjectBuilders.ComponentSystem;
using VRage.ModAPI;
using VRage.Network;
using VRage.ObjectBuilders;
using VRage.Utils;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>SE-3007: grids whose copy a client shall keep over a change of its node, and changes made to them around
/// that change (keep_view_scenario.py).</summary>
internal static class KeepViewRoutes
{
    /// <summary>The game saves only the keys that a mod storage definition claims.</summary>
    internal static void ClaimStorage(Guid key)
    {
        var definition = new MyModStorageComponentDefinition();
        definition.Init(
            new MyObjectBuilder_ModStorageComponentDefinition
            {
                Id = new SerializableDefinitionId(
                    typeof(MyObjectBuilder_ModStorageComponent),
                    "KeepView" + key
                ),
                RegisteredStorageGuids = [key],
            },
            MyModContext.BaseGame
        );
        MyDefinitionManager.Static.m_definitions.m_entityComponentDefinitions[definition.Id] =
            definition;
    }

    private static Action s_pause;
    private static volatile bool s_late;

    private static bool HandlesReady(MyPacket packet)
    {
        if (s_late)
            packet.Return();
        return !s_late;
    }

    /// <summary>Stands for a mod's logic on a block, attached as the game does it for a mod's script. It counts in memory
    /// and writes the count into the block's custom data, which it reads only when it starts: a node that goes on with the
    /// logic a ghost had would count from an old value.</summary>
    [VRage.Game.Components.MyEntityComponentDescriptor(
        typeof(MyObjectBuilder_InteriorLight),
        false
    )]
    private sealed class ModLogic : VRage.Game.Components.MyGameLogicComponent
    {
        public int Count;
        public int Updates;

        private Sandbox.ModAPI.IMyTerminalBlock Block => (Sandbox.ModAPI.IMyTerminalBlock)Entity;

        public override void Init(VRage.ObjectBuilders.MyObjectBuilder_EntityBase objectBuilder)
        {
            if (FailInits > 0)
            {
                FailInits--;
                throw new InvalidOperationException("keep-view: the mod's logic fails to start");
            }
            s_live++;
            NeedsUpdate |= MyEntityUpdateEnum.BEFORE_NEXT_FRAME;
        }

        public override void UpdateOnceBeforeFrame()
        {
            if (Block.CustomName != ModBlock)
                return;
            int.TryParse(Block.CustomData, out Count);
            NeedsUpdate |= MyEntityUpdateEnum.EACH_100TH_FRAME;
        }

        public override void UpdateBeforeSimulation100()
        {
            Updates++;
            Block.CustomData = (++Count).ToString();
        }

        public override void Close()
        {
            s_live--;
        }

        public override VRage.ObjectBuilders.MyObjectBuilder_EntityBase GetObjectBuilder(
            bool copy = false
        ) => null;
    }

    private const string ModBlock = "mod";

    /// <summary>So many of the mod's next inits throw (mods_flip_scenario.py).</summary>
    public static int FailInits;

    private static int s_live;

    /// <summary>The game's own table of the mods' logic by block type.</summary>
    private static void AddModLogic(MyEntity entity)
    {
        MyScriptManager scripts = MyScriptManager.Static;
        if (scripts == null || scripts.TypeToModMap.ContainsKey(typeof(ModLogic)))
            return;
        scripts.TypeToModMap[typeof(ModLogic)] = MyModContext.BaseGame;
        VRage.ObjectBuilders.MyObjectBuilderType light = typeof(MyObjectBuilder_InteriorLight);
        if (!scripts.EntityScripts.TryGetValue(light, out HashSet<Type> types))
            scripts.EntityScripts[light] = types = new HashSet<Type>();
        types.Add(typeof(ModLogic));
    }

    private static object Mod(long id)
    {
        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
        MyInteriorLight light = grid.GetFatBlocks<MyInteriorLight>()
            .First(x => x.CustomName.ToString() == ModBlock);
        var logic = light.GameLogic?.GetAs<ModLogic>();
        return new
        {
            live = s_live,
            count = logic?.Count ?? -1,
            updates = logic?.Updates ?? -1,
        };
    }

    private static object Ship(long id)
    {
        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
        List<MyCubeGrid> grids =
            MyCubeGridGroups
                .Static.Mechanical.GetGroup(grid)
                ?.Nodes.Select(node => node.NodeData)
                .ToList()
            ?? [grid];
        var tops = grids
            .SelectMany(x =>
                x.GetFatBlocks<Sandbox.Game.Entities.Blocks.MyMechanicalConnectionBlockBase>()
            )
            .ToList();
        var ports = grids.SelectMany(x => x.GetFatBlocks()).Where(x => x.HasInventory).ToList();
        return new
        {
            grids = grids.Count,
            blocks = grids.Sum(x => x.BlocksCount),
            bases = tops.Count,
            attached = tops.Count(x => x.TopBlock != null),
            constraints = tops.Count(x => x.SafeConstraint is { InWorld: true }),
            pilots = grids
                .SelectMany(x => x.GetFatBlocks<MyCockpit>())
                .Where(x => x.Pilot != null)
                .Select(x => x.EntityId + ":" + x.Pilot.EntityId)
                .OrderBy(x => x)
                .ToArray(),
            items = ports.Sum(x => x.GetInventory(0).GetItems().Sum(item => (double)item.Amount)),
            working = grids.Sum(x => x.GetFatBlocks().Count(block => block.IsWorking)),
            mod = Mod(id),
        };
    }

    public static void Register()
    {
        MyEntities.OnEntityAdd += AddModLogic;
        // GET /keep-view-mod?grid=: the mod's logic on the ship.
        TestRoutes.Add(
            "GET",
            "/keep-view-mod",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Mod(grid)));
            }
        );
        // POST /keep-view-ready?handled=: from now on, what the clients say they have loaded comes too late here, or not.
        // SE-3200: the next node has to get it from the relay.
        TestRoutes.Add(
            "POST",
            "/keep-view-ready",
            context =>
            {
                s_late = TestRoutes.Query(context, "handled") == "false";
                TestRoutes.Json(context, 200, new { late = s_late });
            }
        );
        new Harmony("ClusterTestPlugin.KeepView.Ready").Patch(
            AccessTools.Method(
                typeof(MyReplicationServer),
                nameof(MyReplicationServer.ReplicableReady)
            ),
            prefix: new HarmonyMethod(typeof(KeepViewRoutes), nameof(HandlesReady))
            {
                priority = Priority.First,
            }
        );
        // GET /keep-view-ship?grid=: what a handover must not change on the ship and the grids that hang on it.
        TestRoutes.Add(
            "GET",
            "/keep-view-ship",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Ship(grid)));
            }
        );
        // GET /keep-view-storage?grid=[&key=GUID] -> {storage}: what mods and plugins stored on the grid itself.
        // POST ?grid=&key=GUID&value=: stores a value there, as a plugin does. With a key: this node saves values of it.
        foreach (string method in new[] { "GET", "POST" })
            TestRoutes.Add(
                method,
                "/keep-view-storage",
                context =>
                {
                    long grid = long.Parse(TestRoutes.Query(context, "grid"));
                    string key = TestRoutes.Query(context, "key", "");
                    string value = TestRoutes.Query(context, "value", "");
                    TestRoutes.Json(
                        context,
                        200,
                        TestRoutes.OnGameThread(() =>
                        {
                            if (key != "")
                                ClaimStorage(Guid.Parse(key));
                            var at = (MyCubeGrid)MyEntities.GetEntityById(grid);
                            if (method == "POST")
                            {
                                at.Storage ??= new MyModStorageComponent();
                                at.Storage[Guid.Parse(key)] = value;
                            }
                            return new
                            {
                                storage = (
                                    at.Storage as MyModStorageComponent
                                )?.Storage.ToDictionary(
                                    pair => pair.Key.ToString(),
                                    pair => pair.Value
                                )
                                    ?? new Dictionary<string, string>(),
                            };
                        })
                    );
                }
            );
        // POST /keep-view-fuel?grid=&fuel=: what the grid's hydrogen engines hold from now on.
        // GET ?grid= -> {fuel}, one value per engine.
        foreach (string method in new[] { "GET", "POST" })
            TestRoutes.Add(
                method,
                "/keep-view-fuel",
                context =>
                {
                    long grid = long.Parse(TestRoutes.Query(context, "grid"));
                    float fuel = float.Parse(TestRoutes.Query(context, "fuel", "0"));
                    TestRoutes.Json(
                        context,
                        200,
                        TestRoutes.OnGameThread(() =>
                        {
                            MyHydrogenEngine[] engines = (
                                (MyCubeGrid)MyEntities.GetEntityById(grid)
                            )
                                .GetFatBlocks()
                                .OfType<MyHydrogenEngine>()
                                .ToArray();
                            if (method == "POST")
                                foreach (MyHydrogenEngine engine in engines)
                                    engine.Capacity = fuel;
                            return new { fuel = engines.Select(x => x.Capacity).ToArray() };
                        })
                    );
                }
            );
        // POST /keep-view-text?grid=&text=: on each text panel of the grid.
        TestRoutes.Add(
            "POST",
            "/keep-view-text",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                string text = TestRoutes.Query(context, "text", "");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
                        MyTextPanel[] panels = grid.GetFatBlocks<MyTextPanel>().ToArray();
                        foreach (MyTextPanel panel in panels)
                            ((Sandbox.ModAPI.Ingame.IMyTextSurface)panel).WriteText(text);
                        return new { panels = panels.Length };
                    })
                );
            }
        );
        // POST /keep-view-spawn?x=&y=&z=&name=[&static=true][&gravity=true][&sound=true][&docked=true][&cabin=true][&lower=true][&extra=N][&rotors=N][&tools=true][&pistons=true][&stacks=true]
        //   -> {grid, docked, blocks:{NAME: ENTITY}}: a 7x7 floor with a seat, a container, a light, a text panel, a
        //   rotor, a jukebox and a sound block; docked: a small ship over its connector;
        //   spare: a second gyroscope and a battery at the rear, for a ship that loses its front;
        //   cabin: a seat, a battery and a gyroscope on a floor of their own, joined by one armor block;
        //   pistons: one of each type, extended and moving, and a landing gear over a plate, close enough to lock;
        //   tools: a drill, a welder and a grinder on stalks under it, clear of everything;
        //   rotors: N more rotors on a plate beside the floor, each with a grid of its own on it (keep-view-link);
        //   extra: N more blocks in slabs under it, four in ten with a terminal, past 10,000 one in ten;
        //   stacks: ten stacks of random items in every container, there before any client gets the grid.
        TestRoutes.Add(
            "POST",
            "/keep-view-spawn",
            context =>
            {
                Vector3D at = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                string name = TestRoutes.Query(context, "name", "keep-view");
                bool Has(string key) => TestRoutes.Query(context, key, "false") == "true";
                int extra = int.Parse(TestRoutes.Query(context, "extra", "0"));
                (bool isStatic, bool gravity, bool docked) = (
                    Has("static"),
                    Has("gravity"),
                    Has("docked")
                );
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        dynamic made = Spawn(
                            at,
                            name,
                            isStatic,
                            gravity,
                            docked,
                            extra,
                            Has("lower"),
                            Has("cabin"),
                            int.Parse(TestRoutes.Query(context, "rotors", "0")),
                            Has("tools"),
                            Has("pistons"),
                            Has("spare")
                        );
                        if (Has("stacks"))
                            ChangesRoutes.Fill(
                                (MyCubeGrid)MyEntities.GetEntityById((long)made.grid)
                            );
                        return (object)made;
                    })
                );
            }
        );
        // POST /keep-view-link?grid=[&docked=]: puts the rotor's top on and connects the docked ship.
        TestRoutes.Add(
            "POST",
            "/keep-view-link",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                int load = int.Parse(TestRoutes.Query(context, "load", "0"));
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Link(grid, load)));
            }
        );
        // POST /keep-view-dock?grid=&docked=: once this node simulates the grid, the small ship comes to its connector
        // and locks at once.
        TestRoutes.Add(
            "POST",
            "/keep-view-dock",
            context =>
            {
                (m_dock, m_docked) = (
                    TestRoutes.Long(context, "grid"),
                    TestRoutes.Long(context, "docked")
                );
                TestRoutes.Json(context, 200, new { });
            }
        );
        // POST /keep-view-change?grid=&step=N[&grow=true][&served=MS[&again=MS]]: one of each kind of change a client has to
        // see. N picks the armor blocks, so each call changes others. grow: no block goes, however often it is called. When
        // one goes, the game splits off what isn't mounted: the light, the panel, the sound block and the extra slabs.
        TestRoutes.Add(
            "POST",
            "/keep-view-change",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                int step = (int)TestRoutes.Long(context, "step");
                // served=MS: not now but MS after this node has sent another node its next big snapshot of a grid.
                string served = TestRoutes.Query(context, "served", "");
                if (served != "")
                {
                    AfterSnapshot(() =>
                    {
                        System.Threading.Thread.Sleep(int.Parse(served));
                        TestRoutes.OnGameThread(() => Change(grid, step, false));
                        // again=MS: that long after it a second split, as /keep-view-cut makes it.
                        string again = TestRoutes.Query(context, "again", "");
                        if (again == "")
                            return;
                        System.Threading.Thread.Sleep(int.Parse(again));
                        TestRoutes.OnGameThread(() => Cut(grid));
                    });
                    TestRoutes.Json(context, 200, new { waits = true });
                    return;
                }
                bool grow = TestRoutes.Query(context, "grow", "false") == "true";
                // calm=true: only what a shadow takes over (flip.keepParts): an item, the light.
                bool calm = TestRoutes.Query(context, "calm", "") == "true";
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => Change(grid, step, grow, calm))
                );
            }
        );
        // POST /keep-view-cut?grid=: the floor loses its hold on the first slab.
        TestRoutes.Add(
            "POST",
            "/keep-view-cut",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Cut(grid)));
            }
        );
        // POST /keep-view-break?grid=&times=N&ms=N: every so many ms two more rows of its slabs break off.
        TestRoutes.Add(
            "POST",
            "/keep-view-break",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                int times = (int)TestRoutes.Long(context, "times");
                int wait = (int)TestRoutes.Long(context, "ms");
                System.Threading.Tasks.Task.Run(() =>
                {
                    for (int i = 0; i < times; i++)
                    {
                        TestRoutes.OnGameThread(() => Break(id, 17 - 3 * i));
                        System.Threading.Thread.Sleep(wait);
                    }
                });
                TestRoutes.Json(context, 200, new { });
            }
        );
        // POST /keep-view-cut-cabin?grid=&ms=N: the cabin comes off that long from now.
        TestRoutes.Add(
            "POST",
            "/keep-view-cut-cabin",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                int wait = int.Parse(TestRoutes.Query(context, "ms", "0"));
                System.Threading.Tasks.Task.Run(() =>
                {
                    System.Threading.Thread.Sleep(wait);
                    TestRoutes.OnGameThread(() =>
                    {
                        MyLog.Default.WriteLineAndConsole($"keep-view-cut-cabin grid={id}");
                        ((MyCubeGrid)MyEntities.GetEntityById(id)).RazeBlock(CabinNeck);
                        return true;
                    });
                });
                TestRoutes.Json(context, 200, new { });
            }
        );
        // POST /keep-view-switch?grid=&x=&y=&z=&on=: the node switches the block there.
        TestRoutes.Add(
            "POST",
            "/keep-view-switch",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                var at = new Vector3I(
                    (int)TestRoutes.Long(context, "x"),
                    (int)TestRoutes.Long(context, "y"),
                    (int)TestRoutes.Long(context, "z")
                );
                bool on = bool.Parse(TestRoutes.Query(context, "on", "true"));
                TestRoutes.OnGameThread(() =>
                {
                    var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
                    ((MyFunctionalBlock)grid.GetCubeBlock(at).FatBlock).Enabled = on;
                    return true;
                });
                TestRoutes.Json(context, 200, new { });
            }
        );
        // POST /keep-view-cut-seat?grid=: the floor under the cockpit goes, and the cockpit is a grid of its own.
        TestRoutes.Add(
            "POST",
            "/keep-view-cut-seat",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
                        grid.RazeBlock(new Vector3I(0, 0, -2));
                        return new { blocks = grid.BlocksCount };
                    })
                );
            }
        );
        // POST /keep-view-give?body=&plates=N: steel plates into the body's suit.
        TestRoutes.Add(
            "POST",
            "/keep-view-give",
            context =>
            {
                (long id, long plates) = (
                    TestRoutes.Long(context, "body"),
                    TestRoutes.Long(context, "plates")
                );
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        new
                        {
                            given = MyEntityExtensions
                                .GetInventory(MyEntities.GetEntityById(id))
                                .AddItems(
                                    (int)plates,
                                    new MyObjectBuilder_Component { SubtypeName = "SteelPlate" }
                                ),
                        }
                    )
                );
            }
        );
        // POST /keep-view-armor?grid=&on=[&served=BYTES]: takes one armor block off the floor's edge, or builds it again.
        // kind=gyro|tank: another block in its place. The tank also fills the cell below, which is its position.
        // served: once this node has sent another node a snapshot of more than so many bytes.
        TestRoutes.Add(
            "POST",
            "/keep-view-armor",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                bool on = TestRoutes.Query(context, "on", "") == "true";
                string kind = TestRoutes.Query(context, "kind", "");
                string served = TestRoutes.Query(context, "served", "");
                if (served != "")
                {
                    AfterSnapshot(() => TestRoutes.OnGameThread(Armor), int.Parse(served));
                    TestRoutes.Json(context, 200, new { waits = true });
                    return;
                }
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(Armor));

                object Armor()
                {
                    var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
                    if (!on)
                        grid.RazeBlock(ArmorCell);
                    else if (kind == "gyro")
                        Build(grid, ArmorCell, new(typeof(MyObjectBuilder_Gyro), "LargeBlockGyro"));
                    else if (kind == "tank")
                        Build(
                            grid,
                            ArmorCell - Vector3I.Up,
                            new(typeof(MyObjectBuilder_OxygenTank), "LargeHydrogenTankSmall"),
                            Vector3.Up,
                            ArmorCell
                        );
                    else
                        Build(grid, ArmorCell);
                    return new { blocks = grid.BlocksCount };
                }
            }
        );
        // POST /keep-view-start-cut?grid=&step=N: once this node starts to simulate the grid, the armor block goes that
        // the new block of step N hangs on: a part splits off before another node hears of any change here.
        TestRoutes.Add(
            "POST",
            "/keep-view-start-cut",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                var at = new Vector3I((int)TestRoutes.Long(context, "step") % 6 - 3, -1, 3);
                System.Threading.Tasks.Task.Run(() =>
                {
                    for (int i = 0; i < 6000; i++)
                    {
                        System.Threading.Thread.Sleep(5);
                        if (
                            TestRoutes.OnGameThread(() =>
                            {
                                if (
                                    MyEntities.GetEntityById(id)
                                        is not MyCubeGrid { MarkedForClose: false } grid
                                    || GhostGrids.IsGhost(grid)
                                )
                                    return false;
                                grid.RazeBlock(at);
                                return true;
                            })
                        )
                            return;
                    }
                });
                TestRoutes.Json(context, 200, new { waits = true });
            }
        );
        // POST /keep-view-start-hit?grid=&step=N: in the frame that this node starts to simulate its ghost of the grid in
        // place, the armor block N-4,-1,3 (N is 1 to 6) takes 30% damage. One hit per request.
        TestRoutes.Add(
            "POST",
            "/keep-view-start-hit",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                var at = new Vector3I((int)TestRoutes.Long(context, "step") - 4, -1, 3);
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => HitAtStart(id, at)));
            }
        );
        // POST /keep-view-refresh?grid=: this node fetches its ghost of the grid again.
        TestRoutes.Add(
            "POST",
            "/keep-view-refresh",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        GhostGrids.Ghost ghost = GhostGrids.Ghosts[id];
                        GhostGrids.Rebuild(ghost, GhostGrids.Detail.Full);
                        return new { blocks = ghost.Entity?.BlocksCount ?? 0 };
                    })
                );
            }
        );
        // GET /keep-view-blocks -> every grid this node has: its blocks, and whether the node only shows it.
        TestRoutes.Add(
            "GET",
            "/keep-view-blocks",
            context =>
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        MyEntities
                            .GetEntities()
                            .OfType<MyCubeGrid>()
                            .Where(grid => !grid.MarkedForClose)
                            .Select(grid => new
                            {
                                id = grid.EntityId,
                                name = grid.DisplayName,
                                blocks = grid.BlocksCount,
                                ghost = GhostGrids.IsGhost(grid),
                            })
                            .ToArray()
                    )
                )
        );
        // POST /keep-view-take?block=&x=&y=&z= -> {grid}: a grid simulated here whose light has the entity id of a block
        // of another node's unit.
        TestRoutes.Add(
            "POST",
            "/keep-view-take",
            context =>
            {
                long block = TestRoutes.Long(context, "block");
                Vector3D at = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        // This node's ghost of the unit has it so far.
                        GhostGrids.FreeIds("keep-view-take", [block], [], GhostGrids.MakesWay);
                        var taker = new RichTestHarness.GridBuilder("taker", at, 0)
                        {
                            IsStatic = true,
                        };
                        taker.Armor(0, 0, 0);
                        taker.Add<MyObjectBuilder_InteriorLight>("SmallLight", 0, 1, 0).EntityId =
                            block;
                        return new { grid = ((MyCubeGrid)taker.Build()).EntityId };
                    })
                );
            }
        );
        // POST /keep-view-seats?grid= -> {passenger, cryo}: a passenger seat on the rotor's top, which is a grid of its
        // own, and a cryo chamber on the floor.
        TestRoutes.Add(
            "POST",
            "/keep-view-seats",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Seats(grid)));
            }
        );
        // POST /keep-view-passenger-seat?grid=&x=&y=&z=: a passenger seat in that cell.
        TestRoutes.Add(
            "POST",
            "/keep-view-passenger-seat",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                var at = new Vector3I(
                    int.Parse(TestRoutes.Query(context, "x", "0")),
                    int.Parse(TestRoutes.Query(context, "y", "0")),
                    int.Parse(TestRoutes.Query(context, "z", "0"))
                );
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var on = (MyCubeGrid)MyEntities.GetEntityById(grid);
                        Build(
                            on,
                            at,
                            new(typeof(MyObjectBuilder_Cockpit), "PassengerSeatLarge"),
                            Vector3.Up
                        );
                        return new { block = on.GetCubeBlock(at)?.FatBlock?.EntityId ?? 0 };
                    })
                );
            }
        );
        // POST /keep-view-power?grid=&on=[&countdown=]: its batteries on or off. countdown: the seconds a safe zone
        // block takes on this node from its power to its zone, 120 in the game.
        TestRoutes.Add(
            "POST",
            "/keep-view-power",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                bool on = TestRoutes.Query(context, "on", "") == "true";
                uint countdown = uint.Parse(TestRoutes.Query(context, "countdown", "0"));
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        if (countdown > 0)
                            foreach (
                                MySafeZoneBlock block in (
                                    (MyCubeGrid)MyEntities.GetEntityById(grid)
                                ).GetFatBlocks<MySafeZoneBlock>()
                            )
                                block.Definition.SafeZoneActivationTimeS = countdown;
                        MyBatteryBlock[] all = ((MyCubeGrid)MyEntities.GetEntityById(grid))
                            .GetFatBlocks<MyBatteryBlock>()
                            .ToArray();
                        foreach (MyBatteryBlock battery in all)
                            battery.Enabled = on;
                        return new { batteries = all.Length };
                    })
                );
            }
        );
        // POST /keep-view-zone-block?grid=: a safe zone block beside the floor of a ship from /keep-view-spawn. A ship has no
        // zone, only the block.
        TestRoutes.Add(
            "POST",
            "/keep-view-zone-block",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => ZoneBlock(grid)));
            }
        );
        // POST /keep-view-seat?client=[&block=]: puts the client's body into that seat, or without one out of its seat.
        TestRoutes.Add(
            "POST",
            "/keep-view-seat",
            context =>
            {
                ulong client = (ulong)TestRoutes.Long(context, "client");
                long block = long.Parse(TestRoutes.Query(context, "block", "0"));
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Seat(client, block)));
            }
        );
        // GET /keep-view-tools?grid= -> its drills, welders and grinders, and what its seats take for held; POST with
        // &enabled=: switches them, as the terminal does.
        foreach (string verb in new[] { "GET", "POST" })
            TestRoutes.Add(
                verb,
                "/keep-view-tools",
                context =>
                {
                    long grid = TestRoutes.Long(context, "grid");
                    string enabled = TestRoutes.Query(context, "enabled", "");
                    TestRoutes.Json(
                        context,
                        200,
                        TestRoutes.OnGameThread(() => Tools(grid, enabled))
                    );
                }
            );
        // GET /keep-view-pistons?grid= -> its pistons and how their tops hold, its landing gear and who flies it;
        // &seat=: from that seat instead of its own.
        TestRoutes.Add(
            "GET",
            "/keep-view-pistons",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                long seat = long.Parse(TestRoutes.Query(context, "seat", "0"));
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Pistons(grid, seat)));
            }
        );
        // POST /keep-view-fly?grid=&on=: the grid speeds up and turns until it is switched off, then it stands still.
        // Returns {speed, spin} it had.
        TestRoutes.Add(
            "POST",
            "/keep-view-fly",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                bool on = bool.Parse(TestRoutes.Query(context, "on", "true"));
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Fly(grid, on)));
            }
        );
        // GET /keep-view-bodies -> every body on this node that is no ghost: {id, identity, dead, seat, grid}.
        TestRoutes.Add(
            "GET",
            "/keep-view-bodies",
            context => TestRoutes.Json(context, 200, TestRoutes.OnGameThread(Bodies))
        );
        // POST /keep-view-sender?ms=N: the thread that sends the game's packets pauses that long after each round, 0 for
        // not at all. Whatever is queued last before a client leaves waits as it does on a busy host.
        TestRoutes.Add(
            "POST",
            "/keep-view-sender",
            context =>
            {
                int pause = int.Parse(TestRoutes.Query(context, "ms", "0"));
                // By name: to the compiler the event and its field are both visible here.
                System.Reflection.EventInfo tick =
                    typeof(Sandbox.Engine.Networking.MyNetworkMonitor).GetEvent("OnTick");
                tick.RemoveEventHandler(null, s_pause);
                s_pause = () => System.Threading.Thread.Sleep(pause);
                if (pause > 0)
                    tick.AddEventHandler(null, s_pause);
                TestRoutes.Json(context, 200, new { });
            }
        );
        // GET /keep-view-ids?client= -> the network ids of what this node has given that client.
        TestRoutes.Add(
            "GET",
            "/keep-view-ids",
            context =>
            {
                ulong client = (ulong)TestRoutes.Long(context, "client");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Ids(client)));
            }
        );
        // GET /keep-view-given?client= -> the same, each with what it is: {id: "type of owner"}.
        TestRoutes.Add(
            "GET",
            "/keep-view-given",
            context =>
            {
                ulong client = (ulong)TestRoutes.Long(context, "client");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Given(client)));
            }
        );
        // GET /keep-view-pending?client= -> the objects this node has given that client, and those the client has not
        // confirmed yet.
        TestRoutes.Add(
            "GET",
            "/keep-view-pending",
            context =>
            {
                ulong client = (ulong)TestRoutes.Long(context, "client");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Pending(client)));
            }
        );
        // POST /keep-view-programmable?grid=&count=N: programmable blocks under the floor, built as a player builds them.
        TestRoutes.Add(
            "POST",
            "/keep-view-programmable",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                int count = (int)TestRoutes.Long(context, "count");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => Programmables(grid, count))
                );
            }
        );
        // POST /keep-view-wound?grid=&what=build|hit|repair: two armor blocks and two gyroscopes under the floor. hit damages
        // the first of each and destroys the second, repair makes both as build made them.
        TestRoutes.Add(
            "POST",
            "/keep-view-wound",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                string what = TestRoutes.Query(context, "what", "hit");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Wound(grid, what)));
            }
        );
        // POST /keep-view-paint?grid=&hue=N: paints one block and tells no client, as when the message is lost in the moment of
        // a change of node.
        TestRoutes.Add(
            "POST",
            "/keep-view-paint",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                float hue = TestRoutes.Long(context, "hue") % 10 / 10f;
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
                        MySlimBlock block = grid.GetCubeBlock(new Vector3I(-3, 0, 3));
                        bool painted = grid.ChangeColorAndSkin(block, new Vector3(hue, 0.5f, 0.2f));
                        Vector3I at = block.Position;
                        return new { painted, at = $"{at.X},{at.Y},{at.Z}" };
                    })
                );
            }
        );
        // POST /keep-view-panel?grid=&tag=&by=player|script: adds the tag to the text panel's text, as a player does who sees
        // the screen, or as a script with GetText and WriteText.
        TestRoutes.Add(
            "POST",
            "/keep-view-panel",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                string tag = TestRoutes.Query(context, "tag", "");
                bool script = TestRoutes.Query(context, "by", "player") == "script";
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
                        MyTextPanel panel = grid.GetFatBlocks<MyTextPanel>().First();
                        if (script)
                            grid.GetFatBlocks<MyProgrammableBlock>()
                                .First()
                                .Run(tag, Sandbox.ModAPI.Ingame.UpdateType.Terminal);
                        else
                            panel.SendChangeDescriptionMessage(
                                new System.Text.StringBuilder(panel.PanelComponent.Text + tag),
                                true
                            );
                        return new { tag };
                    })
                );
            }
        );
        // POST /keep-view-grow?grid=&what=frames|weld|paint|swap|raze: a row of blocks beside the floor is built as frames,
        // welded for an owner, painted, one replaced by another kind, one taken off.
        // [&served=MS]: MS after this node has sent another node its next snapshot of a grid, so the copy lacks it.
        TestRoutes.Add(
            "POST",
            "/keep-view-grow",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                string what = TestRoutes.Query(context, "what", "frames");
                string served = TestRoutes.Query(context, "served", "");
                if (served == "")
                {
                    TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Grow(grid, what)));
                    return;
                }
                long sent = GhostGrids.m_snapshotBytesOut;
                System.Threading.Tasks.Task.Run(() =>
                {
                    for (int i = 0; i < 30000; i++)
                    {
                        if (
                            System.Threading.Volatile.Read(ref GhostGrids.m_snapshotBytesOut)
                            != sent
                        )
                            break;
                        System.Threading.Thread.Sleep(2);
                    }
                    System.Threading.Thread.Sleep(int.Parse(served));
                    TestRoutes.OnGameThread(() => Grow(grid, what));
                });
                TestRoutes.Json(context, 200, new { waits = true });
            }
        );
        // POST /keep-view-weld-run?grid=&seconds=&welds=N&builds=N: that many blocks of the grid are ground down or welded
        // and that many new ones built every 100 ms, as several big welders do.
        TestRoutes.Add(
            "POST",
            "/keep-view-weld-run",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                int welds = (int)TestRoutes.Long(context, "welds"),
                    builds = int.Parse(TestRoutes.Query(context, "builds", "0"));
                long until = Environment.TickCount64 + 1000 * TestRoutes.Long(context, "seconds");
                System.Threading.Tasks.Task.Run(() =>
                {
                    for (int i = 0; Environment.TickCount64 < until; i++)
                    {
                        TestRoutes.OnGameThread(() => WeldRun(grid, i, welds, builds));
                        System.Threading.Thread.Sleep(100);
                    }
                });
                TestRoutes.Json(context, 200, new { });
            }
        );
        // POST /keep-view-hits?grid=&ms=: for that long, and while this node simulates the grid, every armor block of the row
        // is repaired and hit again as often as the game thread takes it.
        TestRoutes.Add(
            "POST",
            "/keep-view-hits",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                long until = Environment.TickCount64 + TestRoutes.Long(context, "ms");
                System.Threading.Tasks.Task.Run(() =>
                {
                    for (int i = 0; Environment.TickCount64 < until; i++)
                    {
                        TestRoutes.OnGameThread(() => Hits(grid, i));
                        System.Threading.Thread.Sleep(10);
                    }
                });
                TestRoutes.Json(context, 200, new { hits = true });
            }
        );
        // POST /keep-view-texts?grid=&what=build|write|late|wing|fill: build adds the blocks with other texts than the grid has, write
        // gives all a first text, late adds a cockpit, wing 700 blocks, and fill gives those 2,048 characters each.
        // what=panels&blocks=ID_ID&text= writes the text to these panels and to two others of the grid -> {ID: "x,y,z"}.
        // what=switch&blocks=ID_ID&text=true|false switches these panels on or off.
        TestRoutes.Add(
            "POST",
            "/keep-view-texts",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                string what = TestRoutes.Query(context, "what", "build");
                string blocks = TestRoutes.Query(context, "blocks", "");
                string text = TestRoutes.Query(context, "text", "");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        what == "panels" ? WritePanels(grid, blocks, text)
                        : what == "switch" ? SwitchPanels(grid, blocks, bool.Parse(text))
                        : AddTexts(grid, what)
                    )
                );
            }
        );
        // GET /keep-view-settings?grid= -> {FIELD@CELL: VALUE}, as the client's probe lists them. POST with &what=build adds a
        // light, a door, a container, a jump drive, a screen and a programmable block, lights adds 200 lights. A number
        // changes them, a battery and the grid, and gives {FIELD@CELL: VALUE} of what differs then. blink&ms= switches all
        // lights each second for so long.
        foreach (string verb in new[] { "GET", "POST" })
            TestRoutes.Add(
                verb,
                "/keep-view-settings",
                context =>
                {
                    long grid = TestRoutes.Long(context, "grid");
                    string what = TestRoutes.Query(context, "what", "");
                    if (what == "blink")
                    {
                        long until = Environment.TickCount64 + TestRoutes.Long(context, "ms");
                        System.Threading.Tasks.Task.Run(() =>
                        {
                            for (bool on = false; Environment.TickCount64 < until; on = !on)
                            {
                                TestRoutes.OnGameThread(() => Blink(grid, on));
                                System.Threading.Thread.Sleep(1000);
                            }
                        });
                        TestRoutes.Json(context, 200, new { blinks = true });
                        return;
                    }
                    TestRoutes.Json(
                        context,
                        200,
                        TestRoutes.OnGameThread(() => ChangeSettings(grid, what))
                    );
                }
            );
        // POST /keep-view-slab?grid=&blocks=N: armor blocks beside the floor, 7 in a row, N in all.
        TestRoutes.Add(
            "POST",
            "/keep-view-slab",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                int count = (int)TestRoutes.Long(context, "blocks");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
                        for (int i = 0; i < count; i++)
                            Build(grid, new Vector3I(4 + i / 7, 0, i % 7 - 3));
                        return new { blocks = grid.BlocksCount };
                    })
                );
            }
        );
        // GET /keep-view-texts?grid= -> {KEY: TEXT}, as the client's probe lists them.
        TestRoutes.Add(
            "GET",
            "/keep-view-texts",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        KeepViewProbe.Texts.Read((MyCubeGrid)MyEntities.GetEntityById(grid))
                    )
                );
            }
        );
        // GET /keep-view-state?grid= -> the grid as this node has it, in the form of the client probe's "state".
        TestRoutes.Add(
            "GET",
            "/keep-view-state",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => State(grid)));
            }
        );
        // POST /keep-view-level?grid=[&x=&y=&z=]: turns the ship and what hangs on it upright, there or where it is, and
        // stops it. The gravity of a rolled ship pulls who stands on another grid beside it off that grid.
        // -> when, how upright it was and is, how far it went, how fast it was and turned, its blocks, and the other grids
        // around it before.
        TestRoutes.Add(
            "POST",
            "/keep-view-level",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                Vector3D? to =
                    TestRoutes.Query(context, "x", "") == ""
                        ? null
                        : new Vector3D(
                            TestRoutes.Double(context, "x"),
                            TestRoutes.Double(context, "y"),
                            TestRoutes.Double(context, "z")
                        );
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
                        double up = grid.WorldMatrix.Up.Y;
                        Vector3D from = grid.PositionComp.GetPosition();
                        double speed = grid.Physics?.LinearVelocity.Length() ?? 0;
                        double turning = grid.Physics?.AngularVelocity.Length() ?? 0;
                        var group = MyCubeGridGroups.Static.Physical.GetGroupNodes(grid);
                        BoundingBoxD room = grid.PositionComp.WorldAABB.GetInflated(3);
                        MyCubeGrid[] near = MyEntities
                            .GetEntities()
                            .OfType<MyCubeGrid>()
                            .Where(one =>
                                one != grid && one.PositionComp.WorldAABB.Intersects(room)
                            )
                            .ToArray();
                        string[] beside = near.Select(one =>
                                $"{one.EntityId} {one.DisplayName} {one.BlocksCount} {(group.Contains(one) ? "with it" : "apart")}"
                            )
                            .ToArray();
                        // The docked ship may be loose by now: turned without it, the ship would hit it.
                        // Not Teleport: it takes only the place of the matrix.
                        MatrixD turn =
                            MatrixD.Invert(grid.WorldMatrix)
                            * MatrixD.CreateTranslation(to ?? grid.PositionComp.GetPosition());
                        foreach (
                            MyCubeGrid one in group.Union(
                                near.Where(one =>
                                    !one.IsStatic && !ClusterPlugin.GhostGrids.IsGhost(one)
                                )
                            )
                        )
                        {
                            MatrixD matrix = one.WorldMatrix * turn;
                            one.PositionComp.SetWorldMatrix(ref matrix);
                            one.Physics?.ClearSpeed();
                        }
                        return new
                        {
                            at = DateTime.UtcNow.ToString("HH:mm:ss.fff"),
                            before = up,
                            after = grid.WorldMatrix.Up.Y,
                            meters = Vector3D.Distance(from, grid.PositionComp.GetPosition()),
                            speed,
                            turning,
                            blocks = grid.BlocksCount,
                            beside,
                        };
                    })
                );
            }
        );
        // GET /keep-view-control?grid= -> what it takes to turn the ship: its gyroscopes, power and cockpits, and its spin around its own axes.
        TestRoutes.Add(
            "GET",
            "/keep-view-control",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Control(grid)));
            }
        );
        // GET /keep-view-near?x=&y=&z=[&radius=15] -> what is solid there, as the client's probe lists it.
        TestRoutes.Add(
            "GET",
            "/keep-view-near",
            context =>
            {
                Vector3D at = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                double radius = double.Parse(TestRoutes.Query(context, "radius", "15"));
                string rows = TestRoutes.OnGameThread(() =>
                    KeepViewProbe.NearBodies.List(at, radius)
                );
                TestRoutes.Json(
                    context,
                    200,
                    System.Text.Json.JsonSerializer.Deserialize<object>(rows)
                );
            }
        );
        // POST /keep-view-sound?grid=&play=true|false: the jukebox and the sound block, as their buttons do it.
        TestRoutes.Add(
            "POST",
            "/keep-view-sound",
            context =>
            {
                long id = TestRoutes.Long(context, "grid");
                bool play = TestRoutes.Query(context, "play", "true") == "true";
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
                        MyJukebox jukebox = grid.GetFatBlocks<MyJukebox>().First();
                        MySoundBlock sound = grid.GetFatBlocks<MySoundBlock>()
                            .First(block => block is not MyJukebox);
                        if (jukebox.IsJukeboxPlaying != play)
                            jukebox.PlayOrStop();
                        if (play)
                            sound.RequestPlaySound();
                        else
                            sound.RequestStopSound();
                        return new
                        {
                            jukebox = jukebox.IsJukeboxPlaying,
                            working = sound.IsWorking,
                        };
                    })
                );
            }
        );
    }

    private static long m_dock,
        m_docked;

    /// <summary>Every frame: locks the connector of a grid that came here, in the first frame this node simulates it.</summary>
    public static void Update()
    {
        if (
            m_dock == 0
            || MyEntities.GetEntityById(m_dock) is not MyCubeGrid { Physics: not null } grid
            || ClusterPlugin.GhostGrids.IsGhost(grid)
            || grid.GetFatBlocks<MyShipConnector>().FirstOrDefault()
                is not Sandbox.ModAPI.IMyShipConnector connector
        )
            return;
        if (MyEntities.GetEntityById(m_docked) is MyCubeGrid small)
        {
            MatrixD at = MatrixD.CreateTranslation(Docked) * grid.WorldMatrix;
            if (Vector3D.Distance(small.WorldMatrix.Translation, at.Translation) > 0.5)
                small.PositionComp.SetWorldMatrix(at);
        }
        connector.Connect();
        if (connector.Status == Sandbox.ModAPI.Ingame.MyShipConnectorStatus.Connected)
            m_dock = 0;
    }

    /// <summary>Where the small ship's connector meets the floor's.</summary>
    private static readonly Vector3D Docked = new(-7.5, 5.3, 7.5);

    private static object Spawn(
        Vector3D at,
        string name,
        bool isStatic,
        bool gravity,
        bool withDocked,
        int extra,
        bool lower,
        bool cabin,
        int rotors,
        bool tools,
        bool pistons,
        bool spare
    )
    {
        var floor = new RichTestHarness.GridBuilder(name, at, 0) { IsStatic = isStatic };
        for (int x = -3; x <= 3; x++)
        for (int z = -3; z <= 3; z++)
            floor.Armor(x, 0, z);
        // Under the floor, away from everything: what Change grinds, repaints and removes.
        for (int x = -3; x <= 3; x++)
            floor.Armor(x, -1, 3);
        floor
            .Add<MyObjectBuilder_BatteryBlock>("LargeBlockBatteryBlock", -3, 1, -3)
            .CurrentStoredPower = 3f;
        floor.Add<MyObjectBuilder_Reactor>("LargeBlockSmallGenerator", -2, 1, -3);
        Named(floor.Add<MyObjectBuilder_Cockpit>("LargeBlockCockpit", 0, 1, -2), "seat");
        // Another seat on the far side for a passenger, and an antenna, so that its pilot reaches other grids.
        if (name == "crew")
        {
            floor.Add<MyObjectBuilder_Cockpit>("LargeBlockCockpit", -2, 1, 2);
            var antenna = floor.Add<MyObjectBuilder_RadioAntenna>(
                "LargeBlockRadioAntenna",
                2,
                1,
                2
            );
            antenna.Enabled = antenna.EnableBroadcasting = true;
            antenna.BroadcastRadius = 50000f;
        }
        Named(
            floor.Add<MyObjectBuilder_CargoContainer>("LargeBlockSmallContainer", 3, 1, -3),
            "box"
        );
        Named(floor.Add<MyObjectBuilder_InteriorLight>("SmallLight", 2, 1, -3), "light");
        Named(floor.Add<MyObjectBuilder_TextPanel>("LargeTextPanel", 1, 1, -3), "panel");
        MyObjectBuilder_Jukebox jukebox = Named(
            floor.Add<MyObjectBuilder_Jukebox>("Jukebox", 3, 1, 0),
            "jukebox"
        );
        jukebox.SelectedSounds = new List<string> { "MusCalm_01", "MusCalm_02" };
        jukebox.CueName = "MusCalm_01";
        MyObjectBuilder_SoundBlock sound = Named(
            floor.Add<MyObjectBuilder_SoundBlock>("LargeBlockSoundBlock", 3, 1, 1),
            "sound"
        );
        sound.CueName = "DroneLoopSmall";
        sound.LoopPeriod = 1800;
        foreach (MyObjectBuilder_SoundBlock block in new[] { jukebox, sound })
        {
            block.Range = 200;
            block.Volume = 1;
        }
        floor.Add<MyObjectBuilder_MotorAdvancedStator>("LargeAdvancedStator", -3, 1, 0);
        floor.Add<MyObjectBuilder_Gyro>("LargeBlockGyro", 3, 1, -2);
        if (spare)
        {
            floor.Add<MyObjectBuilder_Gyro>("LargeBlockGyro", 3, 1, 3);
            floor
                .Add<MyObjectBuilder_BatteryBlock>("LargeBlockBatteryBlock", 3, 1, 2)
                .CurrentStoredPower = 3f;
        }
        if (gravity)
        {
            MyObjectBuilder_GravityGenerator field = floor.Add<MyObjectBuilder_GravityGenerator>(
                "",
                0,
                -1,
                0
            );
            field.FieldSize = new SerializableVector3(150, 150, 150);
            field.GravityAcceleration = 9.81f;
        }
        if (withDocked)
        {
            floor.Add<MyObjectBuilder_ShipConnector>("Connector", -3, 1, 3, Up);
            // Forward and back, their flames clear of the ship.
            foreach (
                (int z, Base6Directions.Direction flame) in new[]
                {
                    (3, Base6Directions.Direction.Backward),
                    (-4, Base6Directions.Direction.Forward),
                }
            )
                for (int x = -1; x <= 1; x += 2)
                    floor
                        .Add<MyObjectBuilder_Thrust>(
                            "LargeBlockSmallThrust",
                            x,
                            1,
                            z,
                            Facing(flame)
                        )
                        .Enabled = true;
        }
        if (cabin)
        {
            floor.Armor(CabinNeck.X, CabinNeck.Y, CabinNeck.Z);
            for (int x = -1; x <= 1; x++)
            for (int z = -7; z <= -5; z++)
                floor.Armor(x, 0, z);
            floor.Add<MyObjectBuilder_Cockpit>("LargeBlockCockpit", 0, 1, -6);
            floor
                .Add<MyObjectBuilder_BatteryBlock>("LargeBlockBatteryBlock", 1, 1, -7)
                .CurrentStoredPower = 3f;
            floor.Add<MyObjectBuilder_Gyro>("LargeBlockGyro", -1, 1, -7);
        }
        if (tools)
        {
            for (int y = -4; y < 0; y++)
            for (int x = -2; x <= 2; x += 2)
                floor.Armor(x, y, 1);
            floor.Add<MyObjectBuilder_Drill>("LargeBlockDrill", -2, -4, -2).Enabled = false;
            floor.Add<MyObjectBuilder_ShipWelder>("LargeShipWelder", 0, -4, -1).Enabled = false;
            floor.Add<MyObjectBuilder_ShipGrinder>("LargeShipGrinder", 2, -4, -1).Enabled = false;
        }
        if (pistons)
        {
            foreach (
                MyObjectBuilder_PistonBase piston in new[]
                {
                    floor.Add<MyObjectBuilder_ExtendedPistonBase>("LargePistonBase", -1, 1, 2),
                    floor.Add<MyObjectBuilder_PistonBase>("LargePistonBase", 2, 1, 2),
                }
            )
            {
                piston.CurrentPosition = 1;
                piston.Velocity = 0.01f;
            }
            floor.Add<MyObjectBuilder_LandingGear>("LargeBlockLandingGear", 0, -2, -1).AutoLock =
                false;
        }
        for (int i = 0; i < rotors; i++)
        {
            floor.Armor(4 + i / 7, 0, i % 7 - 3);
            floor.Add<MyObjectBuilder_MotorAdvancedStator>(
                "LargeAdvancedStator",
                4 + i / 7,
                1,
                i % 7 - 3
            );
        }
        if (rotors > 0)
            Named(floor.Add<MyObjectBuilder_InteriorLight>("SmallLight", 2, 1, 3), ModBlock);
        if (extra > 0)
            for (int y = -3; y < 0; y++)
                floor.Armor(-3, y, -3);
        if (extra > 39)
            floor.Add<MyObjectBuilder_HydrogenEngine>("LargeHydrogenEngine", 5, -3, -20);
        for (int i = 0; i < extra; i++)
        {
            (int x, int y, int z) = (i % 40 - 20, -4 - i / 1600, i / 40 % 40 - 20);
            // Past 10,000 one block in ten has a terminal, like a big station's.
            switch (i % (i < 10000 ? 10 : 40))
            {
                case 0:
                    floor.Add<MyObjectBuilder_CargoContainer>("LargeBlockSmallContainer", x, y, z);
                    break;
                case 1:
                    floor.Add<MyObjectBuilder_InteriorLight>("SmallLight", x, y, z);
                    break;
                case 2:
                    floor.Add<MyObjectBuilder_BatteryBlock>("LargeBlockBatteryBlock", x, y, z);
                    break;
                case 3:
                    floor.Add<MyObjectBuilder_TextPanel>("LargeTextPanel", x, y, z);
                    break;
                default:
                    floor.Armor(x, y, z);
                    break;
            }
        }
        MyEntity docked = null;
        // First, so that the unit is named after it. lower: the small ship's unit is the one that stays when both dock.
        MyCubeGrid grid = lower ? null : (MyCubeGrid)floor.Build();
        if (withDocked)
        {
            var ship = new RichTestHarness.GridBuilder(
                name + "-docked",
                // lower: apart, or both would be one unit from the start.
                at + Docked + (lower ? new Vector3D(0, 60, 0) : Vector3D.Zero),
                0
            );
            ship.Add<MyObjectBuilder_ShipConnector>("Connector", 0, 0, 0, Down);
            ship.Armor(0, 1, 0);
            ship.Add<MyObjectBuilder_Reactor>("LargeBlockSmallGenerator", 0, 2, 0);
            docked = ship.Build();
        }
        grid ??= (MyCubeGrid)floor.Build();
        long plateSeat = 0;
        if (pistons)
        {
            var plate = new RichTestHarness.GridBuilder(name + "-plate", at - 7 * Vector3D.Up, 0);
            for (int x = -2; x <= 2; x++)
            for (int z = -2; z <= 2; z++)
                plate.Armor(x, 0, z);
            plate.Add<MyObjectBuilder_Cockpit>("LargeBlockCockpit", -2, 1, 0);
            plate
                .Add<MyObjectBuilder_BatteryBlock>("LargeBlockBatteryBlock", 2, 1, -2)
                .CurrentStoredPower = 3f;
            plate.Add<MyObjectBuilder_Gyro>("LargeBlockGyro", 2, 1, 2);
            plateSeat = ((MyCubeGrid)plate.Build()).GetFatBlocks<MyCockpit>().First().EntityId;
        }
        return new
        {
            grid = grid.EntityId,
            docked = docked?.EntityId ?? 0,
            plateSeat,
            blocks = grid.GetFatBlocks<MyTerminalBlock>()
                .GroupBy(block => block.CustomName.ToString())
                .ToDictionary(x => x.Key, x => x.First().EntityId),
        };
    }

    private static readonly SerializableBlockOrientation Up = Facing(Base6Directions.Direction.Up);
    private static readonly SerializableBlockOrientation Down = Facing(
        Base6Directions.Direction.Down
    );

    private static SerializableBlockOrientation Facing(Base6Directions.Direction forward) =>
        new(forward, Base6Directions.GetPerpendicular(forward));

    private static T Named<T>(T block, string name)
        where T : MyObjectBuilder_TerminalBlock
    {
        block.CustomName = name;
        return block;
    }

    private static object Link(long id, int load)
    {
        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
        MyMotorAdvancedStator[] rotors = grid.GetFatBlocks<MyMotorAdvancedStator>().ToArray();
        foreach (MyMotorAdvancedStator each in rotors)
            if (each.TopBlock == null)
                each.RecreateTop(0, instantBuild: true);
        // load: this many blocks more on each of the first two tops, past the one of the plain ship.
        if (load > 0)
            for (int i = 0; i < 2; i++)
                Load(
                    rotors[rotors.Length - 7 + 6 * i],
                    load,
                    10 + 5 * i,
                    rotors[rotors.Length - 1 - 6 * i]
                );
        foreach (MyPistonBase piston in grid.GetFatBlocks<MyPistonBase>())
            if (piston.TopBlock == null)
                piston.RecreateTop(0, instantBuild: true);
        MyMotorAdvancedStator rotor = rotors.First();
        var connector = (Sandbox.ModAPI.IMyShipConnector)
            grid.GetFatBlocks<MyShipConnector>().FirstOrDefault();
        connector?.Connect();
        return new
        {
            top = rotor.TopGrid?.EntityId ?? 0,
            blocks = new[] { grid }
                .Concat(rotors.Select(each => each.TopGrid).Where(x => x != null))
                .Select(x => x.BlocksCount)
                .OrderByDescending(x => x)
                .Take(4),
            tops = rotors.Select(each => each.TopGrid?.EntityId ?? 0).ToArray(),
            connector = connector?.Status.ToString(),
        };
    }

    /// <summary>A slab of blocks on the rotor's top, on a mast that leaves the other rotor's one a hole.</summary>
    private static void Load(
        MyMotorAdvancedStator rotor,
        int blocks,
        int height,
        MyMotorAdvancedStator other
    )
    {
        MyCubeGrid top = rotor.TopGrid;
        if (top == null || top.BlocksCount > 1)
            return;
        var add = HarmonyLib.AccessTools.Method(
            typeof(MyCubeGrid),
            "AddBlock",
            new[] { typeof(MyObjectBuilder_CubeBlock), typeof(bool) }
        );
        Vector3I mast = top.WorldToGridInteger(other.PositionComp.GetPosition());
        void Put(int x, int y, int z, int kind)
        {
            MyObjectBuilder_CubeBlock block = kind switch
            {
                0 => new MyObjectBuilder_CargoContainer
                {
                    SubtypeName = "LargeBlockSmallContainer",
                },
                1 => new MyObjectBuilder_InteriorLight { SubtypeName = "SmallLight" },
                2 => new MyObjectBuilder_TextPanel { SubtypeName = "LargeTextPanel" },
                _ => new MyObjectBuilder_CubeBlock { SubtypeName = "LargeBlockArmorBlock" },
            };
            block.Min = new Vector3I(x, y, z);
            block.IntegrityPercent = block.BuildPercent = 1;
            block.EntityId = kind < 3 ? MyEntityIdentifier.AllocateId() : 0;
            add.Invoke(top, new object[] { block, false });
        }
        for (int y = 1; y < height; y++)
            Put(0, y, 0, 9);
        for (int i = 0, put = 0; put < blocks; i++)
        {
            (int x, int y, int z) = (i % 40 - 20, height + i / 1600, i / 40 % 40 - 20);
            if (Math.Abs(x - mast.X) <= 2 && Math.Abs(z - mast.Z) <= 2)
                continue;
            Put(x, y, z, put++ % 10);
        }
    }

    /// <summary>All that holds the cabin.</summary>
    private static readonly Vector3I CabinNeck = new(0, 0, -4);

    /// <summary>Beside the row that <see cref="Change"/> works on: nothing hangs on it.</summary>
    private static readonly Vector3I ArmorCell = new(3, -1, 3);

    /// <summary>Doesn't wait: the node answers one request at a time, the one for the snapshot included.</summary>
    private static void AfterSnapshot(Action then, int bytes = 20000)
    {
        long sent = GhostGrids.m_snapshotBytesOut;
        System.Threading.Tasks.Task.Run(() =>
        {
            for (int i = 0; i < 15000; i++)
            {
                long now = System.Threading.Volatile.Read(ref GhostGrids.m_snapshotBytesOut);
                if (now - sent > bytes)
                    break;
                sent = now;
                System.Threading.Thread.Sleep(2);
            }
            MyLog.Default.WriteLineAndConsole(
                $"keep-view: a snapshot of {GhostGrids.m_snapshotBytesOut - sent} bytes went out"
            );
            then();
        });
    }

    private static object Cut(long id)
    {
        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
        grid.RazeBlock(new Vector3I(-3, -2, -3));
        return new { blocks = grid.BlocksCount };
    }

    /// <summary>All blocks with this x go, so what is beyond them is no longer held.</summary>
    private static object Break(long id, int x)
    {
        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
        List<Vector3I> row = grid
            .CubeBlocks.Select(block => block.Position)
            .Where(at => at.X == x && at.Y <= -4)
            .ToList();
        grid.RazeBlocks(row);
        MyLog.Default.WriteLineAndConsole(
            $"keep-view-break grid={id} x={x} razed={row.Count} blocks={grid.BlocksCount}"
        );
        return true;
    }

    private static object Change(long id, int step, bool grow, bool calm = false)
    {
        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
        var row = new Vector3I(step % 6 - 3, -1, 3);
        // Ground down and built up again from time to time: the block stays for the next steps.
        MySlimBlock armor = grid.GetCubeBlock(row);
        float integrity = 0;
        if (armor != null && !calm && !(grow && armor.Integrity < armor.MaxIntegrity * 0.5f))
        {
            armor.IncreaseMountLevel(
                armor.MaxIntegrity * 0.1f,
                0,
                null,
                0,
                false,
                MyOwnershipShareModeEnum.None
            );
            // sync: as every hit in the game, or the clients don't hear of it.
            armor.DoDamage(
                armor.MaxIntegrity * (0.1f + 0.05f * (step % 5)),
                MyDamageType.Bullet,
                true,
                null,
                0
            );
            integrity = armor.Integrity;
        }
        if (!calm)
            grid.SkinBlocks(
                new Vector3I(3, 0, 3 - step % 4),
                new Vector3I(3, 0, 3 - step % 4),
                new Vector3(step % 10 / 10f, 0.5f, 0.2f),
                null,
                false
            );
        // A new block below the row, and the one of the step before is taken off.
        var at = new Vector3I(step % 6 - 3, -2, 3);
        MySlimBlock old = grid.GetCubeBlock(new Vector3I((step + 5) % 6 - 3, -2, 3));
        if (old != null && !grow && !calm)
            grid.RazeBlock(old.Position);
        if (!calm)
            Build(grid, at);
        grid.GetFatBlocks<MyCargoContainer>()
            .First()
            .GetInventory(0)
            .AddItems(1 + step % 3, new MyObjectBuilder_Ingot { SubtypeName = "Iron" });
        // The light hangs on nothing: a ship that was cut has none.
        if (grid.GetFatBlocks<MyInteriorLight>().FirstOrDefault() is { } light)
        {
            light.Enabled = !light.Enabled;
            light.SetCustomName("Light " + step);
            light.CustomData = "step=" + step;
        }
        return new { step, integrity };
    }

    private static object Wound(long id, string what)
    {
        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
        (Vector3I Hurt, Vector3I Gone, MyDefinitionId? Type)[] pairs =
        [
            (new(-3, -1, -3), new(-2, -1, -3), null),
            (new(-1, -1, -3), new(1, -1, -3), new(typeof(MyObjectBuilder_Gyro), "LargeBlockGyro")),
        ];
        foreach ((Vector3I hurt, Vector3I gone, MyDefinitionId? type) in pairs)
        {
            if (what == "hit")
            {
                foreach ((Vector3I at, float share) in new[] { (hurt, 0.4f), (gone, 10f) })
                {
                    MySlimBlock block = grid.GetCubeBlock(at);
                    block.DoDamage(block.MaxIntegrity * share, MyDamageType.Bullet, true, null, 0);
                }
                continue;
            }
            Build(grid, hurt, type);
            Build(grid, gone, type);
            MySlimBlock first = grid.GetCubeBlock(hurt);
            first?.IncreaseMountLevel(
                first.MaxIntegrity,
                0,
                null,
                0,
                false,
                MyOwnershipShareModeEnum.None
            );
        }
        return new { what };
    }

    private static (long Grid, Vector3I At)? s_startHit;
    private static bool s_startPatched;

    private static object HitAtStart(long id, Vector3I at)
    {
        if (!s_startPatched)
            new Harmony("ClusterTestPlugin.StartHit").Patch(
                AccessTools.Method(typeof(GhostGrids), "SimulateKept"),
                postfix: new HarmonyMethod(typeof(KeepViewRoutes), nameof(StartedKept))
            );
        s_startPatched = true;
        s_startHit = (id, at);
        return new { waits = true };
    }

    private static void StartedKept()
    {
        if (
            s_startHit is not { } hit
            || MyEntities.GetEntityById(hit.Grid) is not MyCubeGrid grid
            || GhostGrids.IsGhost(grid)
        )
            return;
        s_startHit = null;
        MySlimBlock block = grid.GetCubeBlock(hit.At);
        block?.DoDamage(block.MaxIntegrity * 0.3f, MyDamageType.Bullet, true, null, 0);
        Plugin.Log($"keep-view: hit {hit.At} of {hit.Grid} at its start, found={block != null}");
    }

    private static object Hits(long id, int step)
    {
        if (
            MyEntities.GetEntityById(id) is not MyCubeGrid { MarkedForClose: false } grid
            || GhostGrids.IsGhost(grid)
        )
            return null;
        for (int x = -3; x < 3; x++)
            if (grid.GetCubeBlock(new Vector3I(x, -1, 3)) is { } block)
            {
                block.IncreaseMountLevel(
                    block.MaxIntegrity,
                    0,
                    null,
                    0,
                    false,
                    MyOwnershipShareModeEnum.None
                );
                block.DoDamage(
                    block.MaxIntegrity * (0.2f + 0.05f * (step % 3)),
                    MyDamageType.Bullet,
                    true,
                    null,
                    0
                );
            }
        return null;
    }

    /// <summary>A strip of armor beside the floor, and other blocks under it.</summary>
    private static readonly (Vector3I At, MyDefinitionId? Type)[] Row =
    [
        .. Enumerable.Range(-3, 7).Select(z => (new Vector3I(4, 0, z), (MyDefinitionId?)null)),
        (new(4, -1, -3), new(typeof(MyObjectBuilder_CubeBlock), "LargeBlockArmorBlock")),
        (new(4, -1, -2), new(typeof(MyObjectBuilder_InteriorLight), "SmallLight")),
        (new(4, -1, -1), new(typeof(MyObjectBuilder_CargoContainer), "LargeBlockSmallContainer")),
        (new(4, -1, 0), new(typeof(MyObjectBuilder_MyProgrammableBlock), "LargeProgrammableBlock")),
        (new(4, -1, 1), new(typeof(MyObjectBuilder_Cockpit), "LargeBlockCockpit")),
        (new(4, -1, 2), new(typeof(MyObjectBuilder_Gyro), "LargeBlockGyro")),
        (new(4, -1, 3), new(typeof(MyObjectBuilder_CubeBlock), "LargeBlockArmorBlock")),
    ];

    private static object Grow(long id, string what)
    {
        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
        const long Welder = 144115188075855900;
        foreach ((Vector3I at, MyDefinitionId? type) in Row)
            switch (what)
            {
                case "frames":
                    Build(grid, at, type);
                    MySlimBlock made = grid.GetCubeBlock(at);
                    made?.SetIntegrity_Server(
                        made.MaxIntegrity * 0.1f,
                        made.MaxIntegrity * 0.1f,
                        MyIntegrityChangeEnum.DeconstructionProcess,
                        0
                    );
                    break;
                case "weld":
                    if (grid.GetCubeBlock(at) is { } block)
                    {
                        block.IncreaseMountLevel(
                            block.MaxIntegrity,
                            Welder,
                            null,
                            0,
                            false,
                            MyOwnershipShareModeEnum.Faction
                        );
                        block.FatBlock?.ChangeOwner(Welder, MyOwnershipShareModeEnum.Faction);
                    }
                    break;
                case "paint":
                    grid.ColorBlocks(at, at, new Vector3(0.3f, 0.2f, 0.1f), false);
                    break;
            }
        if (what is "swap" or "raze")
            grid.RazeBlock(Row[^1].At);
        if (what == "swap")
            Build(grid, Row[^1].At, Row[^2].Type);
        return new { what, there = Row.Count(row => grid.GetCubeBlock(row.At) != null) };
    }

    /// <summary>The blocks that <see cref="WeldRun"/> built.</summary>
    private static int m_run;

    private static object WeldRun(long id, int step, int welds, int builds)
    {
        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
        MySlimBlock[] blocks = grid
            .CubeBlocks.Skip(step * welds % Math.Max(1, grid.BlocksCount - welds))
            .Take(welds)
            .ToArray();
        foreach (MySlimBlock block in blocks)
        {
            float to = block.MaxIntegrity * (step / 20 % 2 == 0 ? 0.6f : 1f);
            block.SetIntegrity_Server(
                to,
                to,
                block.Integrity > to
                    ? MyIntegrityChangeEnum.DeconstructionProcess
                    : MyIntegrityChangeEnum.ConstructionProcess,
                block.OwnerId
            );
        }
        for (int end = m_run + builds; m_run < end; m_run++)
            Build(
                grid,
                new Vector3I(4 + m_run / 35, m_run / 7 % 5, m_run % 7 - 3),
                new(typeof(MyObjectBuilder_CargoContainer), "LargeBlockSmallContainer")
            );
        return null;
    }

    private static object WritePanels(long id, string blocks, string text)
    {
        string[] named = blocks.Split('_');
        var grid = MyEntities.GetEntityById(id) as MyCubeGrid;
        MyTextPanel[] all = grid?.GetFatBlocks().OfType<MyTextPanel>().ToArray() ?? [];
        MyTextPanel[] asked = all.Where(one => named.Contains(one.EntityId.ToString())).ToArray();
        MyTextPanel[] chosen = [.. asked, .. all.Except(asked).Take(2)];
        foreach (MyTextPanel panel in chosen)
            ((Sandbox.ModAPI.Ingame.IMyTextSurface)panel).WriteText(text);
        return chosen.ToDictionary(
            one => one.EntityId.ToString(),
            one => $"{one.Position.X},{one.Position.Y},{one.Position.Z}"
        );
    }

    private static object SwitchPanels(long id, string blocks, bool on)
    {
        string[] named = blocks.Split('_');
        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
        foreach (MyTextPanel panel in grid.GetFatBlocks().OfType<MyTextPanel>())
            if (named.Contains(panel.EntityId.ToString()))
                panel.Enabled = on;
        return new { on };
    }

    /// <summary>Beside the row that <see cref="Change"/> works on and the wing of <see cref="AddTexts"/>.</summary>
    private static readonly Vector3I SettingsLight = new(-3, -1, 0),
        SettingsDoor = new(1, 1, 3),
        SettingsBox = new(3, -1, 0),
        SettingsLcd = new(3, -1, 2),
        SettingsScreens = new(-3, -1, 2),
        SettingsJump = new(-5, 0, 0);

    private static object Blink(long id, bool on)
    {
        foreach (
            MyInteriorLight light in (
                (MyCubeGrid)MyEntities.GetEntityById(id)
            ).GetFatBlocks<MyInteriorLight>()
        )
            light.Enabled = on;
        return null;
    }

    private static Dictionary<string, string> ChangeSettings(long id, string what)
    {
        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
        if (what == "build")
        {
            Light(grid, SettingsLight);
            Build(grid, SettingsDoor, new(typeof(MyObjectBuilder_Door), ""), Vector3.Up);
            Build(
                grid,
                SettingsBox,
                new(typeof(MyObjectBuilder_CargoContainer), "LargeBlockSmallContainer")
            );
            // Beside the floor, 3x3x2.
            Build(
                grid,
                SettingsJump,
                new(typeof(MyObjectBuilder_JumpDrive), "LargeJumpDrive"),
                to: SettingsJump + Vector3I.One,
                from: SettingsJump - new Vector3I(1, 1, 0)
            );
            // It hangs on the block behind it.
            Build(grid, SettingsLcd + Vector3I.Backward);
            Build(grid, SettingsLcd, new(typeof(MyObjectBuilder_TextPanel), "LargeLCDPanel"));
            Build(
                grid,
                SettingsScreens,
                new(typeof(MyObjectBuilder_MyProgrammableBlock), "LargeProgrammableBlock")
            );
        }
        else if (what == "lights")
            // Each hangs under its block.
            foreach (
                Vector3I at in from x in Enumerable.Range(4, 29)
                from z in Enumerable.Range(-3, 7)
                select new Vector3I(x, 0, z)
            )
            {
                Build(grid, at);
                Light(grid, at + Vector3I.Down);
            }
        Dictionary<string, string> was = KeepViewProbe.Settings.Read(grid);
        if (!int.TryParse(what, out int step))
            return was;
        var light = (MyInteriorLight)grid.GetCubeBlock(SettingsLight).FatBlock;
        var door = (MyDoorBase)grid.GetCubeBlock(SettingsDoor).FatBlock;
        MyBatteryBlock battery = grid.GetFatBlocks<MyBatteryBlock>().First();
        light.Enabled = step % 2 == 0;
        light.Color = new Color(20 * step % 256, 200, 30);
        light.Radius = 3 + step % 5;
        light.SetCustomName("light " + step);
        light.CustomData = "data " + step;
        light.ShowOnHUD = step % 2 == 1;
        door.Open = step % 2 == 1;
        MyInventory box = grid.GetCubeBlock(SettingsBox).FatBlock.GetInventory(0);
        if (step % 2 == 1)
            box.AddItems(100 * step, new MyObjectBuilder_Ore { SubtypeName = "Iron" });
        else
            box.RemoveItemsAt(0, 10 * step);
        // As a script's WriteText does in its next update.
        MyTextPanelComponent lcd = (
            (MyTextPanel)grid.GetCubeBlock(SettingsLcd).FatBlock
        ).PanelComponent;
        lcd.m_changeTextRequest(lcd, "lcd " + step);
        lcd.AddImagesToSelectionRequest(lcd, [step]);
        (
            (MyProgrammableBlock)grid.GetCubeBlock(SettingsScreens).FatBlock
        ).MultiTextPanel.SendChangeTextRequest(0, "screen " + step);
        ((MyJumpDrive)grid.GetCubeBlock(SettingsJump).FatBlock).m_isRecharging.Value =
            step % 2 == 0;
        grid.m_isPowerSwitchOn.Value = step % 2 == 0;
        grid.m_dampenersEnabled.Value = step % 2 == 0;
        grid.m_handBrakeSync.Value = step % 2 == 1;
        battery.ChargeMode =
            step % 2 == 1
                ? Sandbox.ModAPI.Ingame.ChargeMode.Discharge
                : Sandbox.ModAPI.Ingame.ChargeMode.Auto;
        return KeepViewProbe
            .Settings.Read(grid)
            .Where(one => was[one.Key] != one.Value)
            .ToDictionary(one => one.Key, one => one.Value);
    }

    private static object AddTexts(long id, string what)
    {
        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
        // Under the floor's edge, away from what Change and Wound use.
        (Vector3I At, MyDefinitionId Type)[] blocks =
            what == "late"
                ? [(new(-3, -1, -1), new(typeof(MyObjectBuilder_Cockpit), "LargeBlockCockpit"))]
                :
                [
                    (
                        new(-3, -1, 1),
                        new(typeof(MyObjectBuilder_MyProgrammableBlock), "LargeProgrammableBlock")
                    ),
                    (new(3, -1, 1), new(typeof(MyObjectBuilder_ButtonPanel), "ButtonPanelLarge")),
                    (new(3, -1, -1), new(typeof(MyObjectBuilder_Beacon), "LargeBlockBeacon")),
                ];
        // A wing of 700 blocks beside the floor, and the custom data of each: what a script may write in a base.
        IEnumerable<Vector3I> wing =
            from x in Enumerable.Range(4, 25)
            from y in Enumerable.Range(0, 4)
            from z in Enumerable.Range(-3, 7)
            select new Vector3I(x, y, z);
        if (what == "wing")
            blocks = wing.Select(at =>
                    (
                        at,
                        new MyDefinitionId(
                            typeof(MyObjectBuilder_CargoContainer),
                            "LargeBlockSmallContainer"
                        )
                    )
                )
                .ToArray();
        if (what == "fill")
            foreach (Vector3I at in wing)
                if (grid.GetCubeBlock(at)?.FatBlock is MyTerminalBlock block)
                    block.CustomData = string.Concat(
                        Enumerable.Repeat(Guid.NewGuid().ToString("N"), 64)
                    );
        if (what is "write")
            KeepViewProbe.Texts.Append(grid, "//start");
        else if (what != "fill")
            foreach ((Vector3I at, MyDefinitionId type) in blocks)
                Build(grid, at, type);
        return KeepViewProbe.Texts.Read(grid);
    }

    private static object Pending(ulong client)
    {
        var server = (MyReplicationServer)
            Sandbox.Engine.Multiplayer.MyMultiplayer.Static.ReplicationLayer;
        MyClient view = server.m_clientStates.Values.Single(each =>
            each.State.EndpointId.Id.Value == client
        );
        string[] waits = view
            .Replicables.Where(each => each.Value.IsPending || each.Value.IsStreaming)
            .Select(each => each.Key.GetType().Name)
            .ToArray();
        return new
        {
            given = view.Replicables.Count,
            pending = waits.Length,
            types = waits
                .GroupBy(each => each)
                .ToDictionary(each => each.Key, each => each.Count()),
        };
    }

    private static object Programmables(long id, int count)
    {
        if (!MyEntities.TryGetEntityById(id, out MyEntity entity) || entity is not MyCubeGrid grid)
            throw new KeyNotFoundException("No grid " + id);
        var type = new MyDefinitionId(
            typeof(MyObjectBuilder_MyProgrammableBlock),
            "LargeProgrammableBlock"
        );
        // A cell under a block of the floor is next to it, which the build asks for.
        Vector3I[] free = grid
            .CubeBlocks.Select(block => block.Position)
            .Where(at => at.Y is -1 or 0 && grid.GetCubeBlock(at + Vector3I.Down) == null)
            .Select(at => at + Vector3I.Down)
            .OrderByDescending(at => Math.Abs(at.X))
            .Take(count)
            .ToArray();
        foreach (Vector3I at in free)
            Build(grid, at, type);
        long[] blocks = free.Select(at => grid.GetCubeBlock(at)?.FatBlock?.EntityId ?? 0).ToArray();
        if (blocks.Length < count || blocks.Contains(0))
            throw new InvalidOperationException("Not every block could be built");
        return new { blocks };
    }

    private static uint[] Ids(ulong client)
    {
        var server = (MyReplicationServer)
            Sandbox.Engine.Multiplayer.MyMultiplayer.Static.ReplicationLayer;
        return server
            .m_clientStates.Values.Single(each => each.State.EndpointId.Id.Value == client)
            .Replicables.Keys.Select(each => server.GetNetworkIdByObject(each).Value)
            .ToArray();
    }

    private static Dictionary<string, string> Given(ulong client)
    {
        var server = (MyReplicationServer)
            Sandbox.Engine.Multiplayer.MyMultiplayer.Static.ReplicationLayer;
        var given = new Dictionary<string, string>();
        foreach (
            IMyReplicable each in server
                .m_clientStates.Values.Single(one => one.State.EndpointId.Id.Value == client)
                .Replicables.Keys
        )
        {
            object what = (each as MyExternalReplicable)?.GetInstance();
            IMyEntity owner = (what as MyEntityComponentBase)?.Entity ?? what as IMyEntity;
            string grid = (owner as MyCubeBlock)?.CubeGrid?.DisplayName;
            given[server.GetNetworkIdByObject(each).Value.ToString()] =
                $"{(what ?? each).GetType().Name} of {owner} on {grid}";
        }
        return given;
    }

    private static object Seats(long id)
    {
        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
        MyCubeGrid top = grid.GetFatBlocks<MyMotorAdvancedStator>().First().TopGrid;
        // The first free place on the floor, from the bow.
        Vector3I free = Enumerable
            .Range(0, 49)
            .Select(i => new Vector3I(i % 7 - 3, 1, i / 7 - 3))
            .First(at =>
                grid.GetCubeBlock(at) == null
                && grid.GetCubeBlock(at + Vector3I.Down)?.BlockDefinition.Id.SubtypeName
                    == "LargeBlockArmorBlock"
            );
        long Placed(MyCubeGrid on, Vector3I at, MyDefinitionId type)
        {
            Build(on, at, type, Vector3.Up);
            return (on.GetCubeBlock(at)?.FatBlock as MyCockpit)?.EntityId
                ?? throw new InvalidOperationException("No " + type + " at " + at);
        }
        return new
        {
            passenger = Placed(
                top,
                Vector3I.Up,
                new MyDefinitionId(typeof(MyObjectBuilder_Cockpit), "PassengerSeatLarge")
            ),
            cryo = Placed(
                grid,
                free,
                new MyDefinitionId(typeof(MyObjectBuilder_CryoChamber), "LargeBlockCryoChamber")
            ),
        };
    }

    private static object ZoneBlock(long id)
    {
        var grid = (MyCubeGrid)MyEntities.GetEntityById(id);
        for (int x = -5; x <= -4; x++)
        for (int z = -1; z <= 1; z++)
            Build(grid, new Vector3I(x, 0, z));
        var at = new Vector3I(-5, 1, -1);
        Build(
            grid,
            at,
            new MyDefinitionId(
                typeof(ObjectBuilders.SafeZone.MyObjectBuilder_SafeZoneBlock),
                "SafeZoneBlock"
            ),
            Vector3.Up,
            at + new Vector3I(1, 1, 2)
        );
        return new
        {
            block = (
                grid.GetCubeBlock(at)?.FatBlock
                as SpaceEngineers.Game.Entities.Blocks.SafeZone.MySafeZoneBlock
            )?.EntityId
                ?? throw new InvalidOperationException("No safe zone block at " + at),
        };
    }

    private static object Seat(ulong client, long block)
    {
        MyCharacter body =
            MySession.Static.Players.GetPlayerById(new MyPlayer.PlayerId(client, 0))?.Character
            ?? throw new InvalidOperationException("No body of client " + client);
        (body.Parent as MyCockpit)?.RemovePilot();
        if (block != 0)
            ((MyCockpit)MyEntities.GetEntityById(block)).AttachPilot(body, 0);
        return new { body = body.EntityId, seat = (body.Parent as MyCockpit)?.EntityId ?? 0 };
    }

    private static object Pistons(long id, long seatId)
    {
        if (MyEntities.GetEntityById(id) is not MyCubeGrid grid)
            throw new KeyNotFoundException("No grid " + id);
        MyCockpit seat =
            seatId != 0
                ? MyEntities.GetEntityById(seatId) as MyCockpit
                : grid.GetFatBlocks<MyCockpit>().FirstOrDefault();
        var gear = grid.GetFatBlocks<SpaceEngineers.Game.Entities.Blocks.MyLandingGear>()
            .FirstOrDefault();
        return new
        {
            pistons = grid.GetFatBlocks<MyPistonBase>()
                .ToDictionary(
                    piston => piston.GetType().Name,
                    piston => new
                    {
                        position = piston.CurrentPosition,
                        top = piston.TopGrid?.EntityId ?? 0,
                        holds = piston.Constraint is { InWorld: true },
                        off = piston.TopBlock == null || piston.Subpart3 == null
                            ? -1
                            : Vector3D.Distance(
                                piston.GetTopGridMatrix().Translation,
                                piston.TopGrid.GridIntegerToWorld(piston.TopBlock.Position)
                            ),
                        sameGroup = piston.TopGrid != null
                            && MyCubeGridGroups.Static.Physical.HasSameGroup(grid, piston.TopGrid),
                    }
                ),
            gear = gear?.LockMode.ToString(),
            holds = gear?.GetAttachedEntity()?.GetTopMostParent().EntityId ?? 0,
            pilot = seat?.Pilot?.EntityId ?? 0,
            flies = seat == null
                ? 0
                : MySession.Static.Players.GetControllingPlayer(seat)?.Id.SteamId ?? 0,
        };
    }

    private static object Tools(long id, string enabled)
    {
        if (MyEntities.GetEntityById(id) is not MyCubeGrid grid)
            throw new KeyNotFoundException("No grid " + id);
        MyFunctionalBlock[] tools = grid.GetFatBlocks<MyFunctionalBlock>()
            .Where(block => block is MyShipDrill or MyShipToolBase)
            .ToArray();
        if (enabled != "")
            foreach (MyFunctionalBlock tool in tools)
                tool.Enabled = enabled == "true";
        return new
        {
            held = grid.GetFatBlocks<MyShipController>().Any(seat => seat.IsShooting()),
            tools = tools.ToDictionary(
                tool => tool.GetType().Name,
                tool => new
                {
                    enabled = tool.Enabled,
                    working = tool.IsWorking,
                    runs = tool switch
                    {
                        MyShipDrill drill => drill.IsShooting,
                        MyShipToolBase other => other.IsShooting,
                        _ => false,
                    },
                    wants = tool switch
                    {
                        MyShipDrill drill => drill.m_wantsToDrill,
                        MyShipToolBase other => other.m_wantsToActivate,
                        _ => false,
                    },
                    byHand = tool switch
                    {
                        MyShipDrill drill => drill.m_isManuallyActivated,
                        MyShipToolBase other => other.m_isManuallyActivated,
                        _ => false,
                    },
                }
            ),
        };
    }

    private static object Fly(long id, bool on)
    {
        if (MyEntities.GetEntityById(id) is not MyCubeGrid { Physics: not null } grid)
            throw new KeyNotFoundException("No grid " + id);
        var was = new
        {
            speed = grid.Physics.LinearVelocity.Length(),
            spin = grid.Physics.AngularVelocity.Length(),
        };
        // A gyro would stop the turn.
        foreach (MyGyro gyro in grid.GetFatBlocks<MyGyro>())
            gyro.Enabled = !on;
        MyThrust[] thrusters = grid.GetFatBlocks<MyThrust>().ToArray();
        foreach (MyThrust thrust in thrusters)
            thrust.ThrustOverride =
                on && thrust.Orientation.Forward == thrusters[0].Orientation.Forward
                    ? thrust.BlockDefinition.ForceMagnitude * 0.3f
                    : 0;
        foreach (MyCubeGrid part in MyCubeGridGroups.Static.Physical.GetGroupNodes(grid).ToArray())
        {
            part.Physics.LinearVelocity = VRageMath.Vector3.Zero;
            part.Physics.AngularVelocity = on
                ? new VRageMath.Vector3(0, 0.3f, 0)
                : VRageMath.Vector3.Zero;
        }
        return was;
    }

    private static object Bodies() =>
        MyEntities
            .GetEntities()
            .OfType<MyCharacter>()
            .Concat(
                MyEntities
                    .GetEntities()
                    .OfType<MyCubeGrid>()
                    .SelectMany(grid => grid.GetFatBlocks<MyCockpit>())
                    .Select(seat => seat.Pilot)
                    .Where(pilot => pilot != null)
            )
            .Distinct()
            .Where(body => !body.MarkedForClose && !ClusterPlugin.GhostCharacters.IsGhost(body))
            .Select(body => new
            {
                id = body.EntityId,
                identity = body.GetPlayerIdentityId(),
                dead = body.IsDead,
                seat = (body.Parent as MyCockpit)?.EntityId ?? 0,
                grid = (body.Parent as MyCockpit)?.CubeGrid.EntityId ?? 0,
                items = MyEntityExtensions
                    .GetInventory(body)
                    ?.GetItems()
                    .Select(item => item.Content.SubtypeName + " " + (float)item.Amount)
                    .OrderBy(item => item, StringComparer.Ordinal)
                    .ToArray(),
            })
            .ToArray();

    /// <summary>Adds a block, armor by default, with the game's own replicated build call.</summary>
    /// <param name="up">Upside down by default, its foot at the block above: a programmable block holds on by its foot
    /// only.</param>
    /// <param name="to">Its last cell, for one that is bigger than <paramref name="at"/>.</param>
    /// <summary>It hangs on the block above.</summary>
    private static void Light(MyCubeGrid grid, Vector3I at) =>
        Build(
            grid,
            at,
            new(typeof(MyObjectBuilder_InteriorLight), "SmallLight"),
            up: Vector3.Forward,
            forward: Vector3.Down
        );

    internal static void Build(
        MyCubeGrid grid,
        Vector3I at,
        MyDefinitionId? type = null,
        Vector3? up = null,
        Vector3I? to = null,
        Vector3? forward = null,
        Vector3I? from = null
    )
    {
        if (grid.GetCubeBlock(at) != null)
            return;
        var definition = Sandbox.Definitions.MyDefinitionManager.Static.GetCubeBlockDefinition(
            type ?? new MyDefinitionId(typeof(MyObjectBuilder_CubeBlock), "LargeBlockArmorBlock")
        );
        grid.BuildBlocks(
            new Vector3(0, 0, 0),
            MyStringHash.NullOrEmpty,
            new HashSet<MyCubeGrid.MyBlockLocation>
            {
                new(
                    definition.Id,
                    from ?? at,
                    to ?? at,
                    at,
                    Quaternion.CreateFromForwardUp(forward ?? Vector3.Forward, up ?? Vector3.Down),
                    MyEntityIdentifier.AllocateId(),
                    0
                ),
            },
            0,
            0
        );
    }

    private static object Control(long id)
    {
        if (!MyEntities.TryGetEntityById(id, out MyEntity entity) || entity is not MyCubeGrid grid)
            return new { found = false };
        Vector3 spin = Vector3.TransformNormal(
            grid.Physics?.AngularVelocity ?? Vector3.Zero,
            grid.PositionComp.WorldMatrixNormalizedInv
        );
        return new
        {
            found = true,
            spin = new[] { spin.X, spin.Y, spin.Z },
            parts = grid.GetFatBlocks<MyTerminalBlock>()
                .Where(block => block is MyGyro or MyCockpit or MyBatteryBlock or MyReactor)
                .Select(block => new
                {
                    type = block.BlockDefinition.Id.SubtypeName,
                    at = block.Position.ToString(),
                    working = block.IsWorking,
                    functional = block.IsFunctional,
                    integrity = Math.Round(
                        block.SlimBlock.Integrity / block.SlimBlock.MaxIntegrity,
                        2
                    ),
                    pilot = (block as MyCockpit)?.Pilot?.EntityId ?? 0,
                    controller = (block as MyCockpit)?.ControllerInfo?.ControllingIdentityId ?? 0,
                })
                .ToArray(),
        };
    }

    internal static object State(long id)
    {
        if (!MyEntities.TryGetEntityById(id, out MyEntity entity) || entity is not MyCubeGrid grid)
            return new { found = false };
        return new
        {
            found = true,
            at = new[]
            {
                grid.PositionComp.GetPosition().X,
                grid.PositionComp.GetPosition().Y,
                grid.PositionComp.GetPosition().Z,
            },
            spin = grid.Physics?.AngularVelocity.Length() ?? 0,
            speed = grid.Physics?.LinearVelocity.Length() ?? 0,
            owners = grid
                .CubeBlocks.Where(block => block.FatBlock?.IDModule != null)
                .ToDictionary(
                    block => $"{block.Position.X},{block.Position.Y},{block.Position.Z}",
                    block => $"{block.FatBlock.IDModule.Owner}|{block.FatBlock.IDModule.ShareMode}"
                ),
            blocks = grid.CubeBlocks.ToDictionary(
                block => $"{block.Position.X},{block.Position.Y},{block.Position.Z}",
                block =>
                    $"{block.BlockDefinition.Id.SubtypeName}|{Math.Round(block.Integrity / block.MaxIntegrity, 2):0.00}|{block.ColorMaskHSV.PackHSVToUint():x}|{(block.FatBlock as MyFunctionalBlock)?.Enabled}|{(block.FatBlock?.HasInventory == true ? Math.Round((double)block.FatBlock.GetInventory(0).CurrentMass, 1) : 0)}|{(block.FatBlock as MyTerminalBlock)?.CustomName}|{(block.FatBlock as MyTerminalBlock)?.CustomData}"
            ),
        };
    }
}
