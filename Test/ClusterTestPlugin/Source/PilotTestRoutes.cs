using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using ClusterPlugin;
using HarmonyLib;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Network;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>
/// SE-3032 rig (Test/ghost_pilot_scenario.py), the pilot in a ghost's seat.
/// <c>POST /pilot-test-ship?x=&amp;y=&amp;z=&amp;owner=</c> spawns a ship with an open cockpit, a fighter cockpit, a
/// passenger seat and a cryo chamber in a row along world -X, all facing +Z;
/// <c>POST /pilot-test-seat?client=&amp;block=</c> seats a player's body as the game does;
/// <c>POST /pilot-test-leave?block=</c> takes the pilot out, <c>POST /pilot-test-kill?block=</c> kills it in the seat;
/// <c>GET /pilot-test-seats?grid=</c> shows who sits in the grid here.
/// </summary>
internal static class PilotTestRoutes
{
    private static readonly string[] SeatTypes =
    {
        "OpenCockpitLarge",
        "LargeBlockCockpitSeat",
        "PassengerSeatLarge",
        "LargeBlockCryoChamber",
    };

    public static void Register()
    {
        TestRoutes.Add(
            "POST",
            "/pilot-test-ship",
            context =>
            {
                Vector3D at = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                long owner = TestRoutes.Long(context, "owner");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Ship(at, owner)));
            }
        );
        // GET /pilot-test-ticks[?reset=true] -> {frames, pilotUs, maxPilotUs, standingFrames, solidFrames}: the time of
        // the seat step alone, and the frames of standing puppets, those with a body in the physics world apart.
        TestRoutes.Add(
            "GET",
            "/pilot-test-ticks",
            context =>
            {
                bool reset = TestRoutes.Query(context, "reset", "false") == "true";
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => PilotTickTimer.Read(reset))
                );
            }
        );
        // GET /pilot-test-phases[?reset=true] -> {name: {us, calls}}: the parts of the game's frame, each with all it
        // calls, so nested parts overlap.
        TestRoutes.Add(
            "GET",
            "/pilot-test-phases",
            context =>
            {
                bool reset = TestRoutes.Query(context, "reset", "false") == "true";
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => PhaseTimer.Read(reset))
                );
            }
        );
        // POST /pilot-test-repair?block=: the seat is whole again.
        TestRoutes.Add(
            "POST",
            "/pilot-test-repair",
            context =>
            {
                long block = TestRoutes.Long(context, "block");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        MyCockpit seat = Cockpit(block);
                        seat.SlimBlock.IncreaseMountLevelToDesiredRatio(1, seat.OwnerId);
                        return Seats(seat.CubeGrid.EntityId);
                    })
                );
            }
        );
        // POST /pilot-test-crowd?x=&y=&z=&count=: a platform with that many passenger seats, an NPC in each.
        TestRoutes.Add(
            "POST",
            "/pilot-test-crowd",
            context =>
            {
                Vector3D at = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                int count = (int)TestRoutes.Long(context, "count");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Crowd(at, count)));
            }
        );
        TestRoutes.Add(
            "POST",
            "/pilot-test-seat",
            context =>
            {
                ulong client = (ulong)TestRoutes.Long(context, "client");
                long block = TestRoutes.Long(context, "block");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Seat(client, block)));
            }
        );
        TestRoutes.Add(
            "POST",
            "/pilot-test-leave",
            context =>
            {
                long block = TestRoutes.Long(context, "block");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        Cockpit(block).RemovePilot();
                        return Seats(Cockpit(block).CubeGrid.EntityId);
                    })
                );
            }
        );
        TestRoutes.Add(
            "POST",
            "/pilot-test-kill",
            context =>
            {
                long block = TestRoutes.Long(context, "block");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        Cockpit(block).Pilot.DoDamage(10000f, MyDamageType.Suicide, true, 0L);
                        return Seats(Cockpit(block).CubeGrid.EntityId);
                    })
                );
            }
        );
        TestRoutes.Add(
            "GET",
            "/pilot-test-seats",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Seats(grid)));
            }
        );
    }

    private static MyCockpit Cockpit(long id) =>
        MyEntities.GetEntityById(id) as MyCockpit
        ?? throw new InvalidOperationException("No seat " + id + " on this node");

    private static object Ship(Vector3D at, long owner)
    {
        var builder = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeGrid>();
        builder.GridSizeEnum = MyCubeSize.Large;
        builder.IsStatic = false;
        builder.CreatePhysics = true;
        builder.PersistentFlags =
            MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.CastShadows;
        builder.PositionAndOrientation = new MyPositionAndOrientation(
            at,
            Vector3D.Backward,
            Vector3D.Up
        );
        builder.DisplayName = "se3032-pilot-ship";
        void Add(MyObjectBuilder_CubeBlock block, int x, int y)
        {
            block.Min = new SerializableVector3I(x, y, 0);
            block.Owner = block.BuiltBy = owner;
            block.ShareMode = MyOwnershipShareModeEnum.All;
            builder.CubeBlocks.Add(block);
        }
        for (int x = 0; x < 2 * SeatTypes.Length; x++)
            Add(
                MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeBlock>(
                    "LargeBlockArmorBlock"
                ),
                x,
                0
            );
        for (int i = 0; i < SeatTypes.Length; i++)
            Add(
                SeatTypes[i] == "LargeBlockCryoChamber"
                    ? MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CryoChamber>(
                        SeatTypes[i]
                    )
                    : MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_Cockpit>(
                        SeatTypes[i]
                    ),
                2 * i,
                1
            );
        var battery = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_BatteryBlock>(
            "LargeBlockBatteryBlock"
        );
        battery.CurrentStoredPower = 3;
        battery.Enabled = true;
        // Behind and below the seats' row, out of the view from the front.
        Add(battery, 2 * SeatTypes.Length - 1, -1);
        if (MyEntities.CreateFromObjectBuilderAndAdd(builder, false) is not MyCubeGrid grid)
            throw new InvalidOperationException("The ship was not created");
        return Seats(grid.EntityId);
    }

    private static object Crowd(Vector3D at, int count)
    {
        var builder = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeGrid>();
        builder.GridSizeEnum = MyCubeSize.Large;
        builder.IsStatic = true;
        builder.CreatePhysics = true;
        builder.PersistentFlags =
            MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.CastShadows;
        builder.PositionAndOrientation = new MyPositionAndOrientation(
            at,
            Vector3D.Backward,
            Vector3D.Up
        );
        builder.DisplayName = "se3032-pilot-crowd";
        for (int i = 0; i < count; i++)
        {
            var armor = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeBlock>(
                "LargeBlockArmorBlock"
            );
            armor.Min = new SerializableVector3I(i % 6, 0, i / 6);
            var seat = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_Cockpit>(
                "PassengerSeatLarge"
            );
            seat.Min = new SerializableVector3I(i % 6, 1, i / 6);
            builder.CubeBlocks.Add(armor);
            builder.CubeBlocks.Add(seat);
        }
        if (MyEntities.CreateFromObjectBuilderAndAdd(builder, false) is not MyCubeGrid grid)
            throw new InvalidOperationException("The platform was not created");
        int number = 0;
        foreach (MyCockpit seat in grid.GetFatBlocks<MyCockpit>().ToArray())
            seat.AttachPilot(
                MyCharacter.CreateCharacter(
                    seat.WorldMatrix,
                    Vector3.Zero,
                    "crowd-" + ++number,
                    null,
                    null,
                    null,
                    findNearPos: false,
                    useInventory: false
                ),
                0,
                storeOriginalPilotWorld: false,
                calledFromInit: true
            );
        return Seats(grid.EntityId);
    }

    private static object Seat(ulong client, long block)
    {
        MyCockpit cockpit = Cockpit(block);
        MyCharacter body = MySession
            .Static.Players.GetOnlinePlayers()
            .FirstOrDefault(p => p.Id.SteamId == client)
            is { } player
            ? player.Character
            : null;
        if (body == null)
            throw new InvalidOperationException("Client " + client + " has no body here");
        if (body.Parent is MyCockpit left)
            left.RemovePilot();
        cockpit.AttachPilot(body, 0);
        return Seats(cockpit.CubeGrid.EntityId);
    }

    private static object Seats(long gridId)
    {
        if (MyEntities.GetEntityById(gridId) is not MyCubeGrid grid)
            return new { grid = gridId, present = false };
        Vector3D center = grid.PositionComp.WorldAABB.Center;
        return new
        {
            grid = gridId,
            present = true,
            ghost = GhostGrids.IsGhost(grid),
            seats = grid.GetFatBlocks<MyCockpit>()
                .Select(seat =>
                {
                    Vector3D at = seat.PositionComp.GetPosition();
                    return new
                    {
                        subtype = seat.BlockDefinition.Id.SubtypeName,
                        block = seat.EntityId,
                        position = new[] { at.X, at.Y, at.Z },
                        pilot = seat.Pilot?.EntityId ?? 0,
                        puppet = seat.Pilot != null && GhostCharacters.IsGhost(seat.Pilot),
                        controller = seat.ControllerInfo?.ControllingIdentityId ?? 0,
                        health = seat.Pilot?.StatComp?.HealthRatio ?? 0,
                        integrity = seat.SlimBlock.Integrity,
                        functional = seat.IsFunctional,
                    };
                })
                .ToArray(),
            // The bodies on their own (not in a seat) within 30 m, puppets that stand among them.
            standing = MyEntities
                .GetEntities()
                .OfType<MyCharacter>()
                .Where(body =>
                    !body.MarkedForClose
                    && Vector3D.Distance(body.PositionComp.GetPosition(), center) < 30
                )
                .Select(body => new
                {
                    entity = body.EntityId,
                    identity = body.GetPlayerIdentityId(),
                    ghost = GhostCharacters.IsGhost(body),
                    dead = body.IsDead,
                })
                .ToArray(),
        };
    }
}

/// <summary>What the pilots of the ghosts' seats cost a frame, without the noise of the rest of the frame.</summary>
internal static class PilotTickTimer
{
    private static bool m_installed;
    private static long m_frames,
        m_ticks,
        m_max,
        m_standing,
        m_solid;

    private static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();

    private static void Postfix(long __state)
    {
        long ticks = Stopwatch.GetTimestamp() - __state;
        m_frames++;
        m_ticks += ticks;
        m_max = Math.Max(m_max, ticks);
        // After the measurement: a puppet that stands until the clients have it must be in no physics world.
        if (GhostCharacters.AnyPilot)
            foreach (MyEntity entity in MyEntities.GetEntities())
                if (entity is MyCharacter puppet && GhostCharacters.IsPilot(puppet))
                {
                    m_standing++;
                    if (puppet.Physics is { } physics && (physics.Enabled || physics.IsInWorld))
                        m_solid++;
                }
    }

    /// <summary>Game thread. The first call installs the timer.</summary>
    internal static object Read(bool reset)
    {
        if (!m_installed)
        {
            m_installed = true;
            new Harmony("ClusterTestPlugin.PilotTicks").Patch(
                AccessTools.Method(typeof(GhostCharacters), nameof(GhostCharacters.TickPilots)),
                new HarmonyMethod(typeof(PilotTickTimer), nameof(Prefix)),
                new HarmonyMethod(typeof(PilotTickTimer), nameof(Postfix))
            );
        }
        object result = new
        {
            frames = m_frames,
            pilotUs = m_ticks * 1e6 / Stopwatch.Frequency,
            maxPilotUs = m_max * 1e6 / Stopwatch.Frequency,
            standingFrames = m_standing,
            solidFrames = m_solid,
        };
        if (reset)
            m_frames = m_ticks = m_max = m_standing = m_solid = 0;
        return result;
    }
}

/// <summary>Where a node's frame goes: the wall time of the frame's parts, to compare a crowd of puppets with empty
/// seats.</summary>
internal static class PhaseTimer
{
    private sealed class Slot
    {
        public long Ticks,
            Calls;
    }

    private static readonly ConcurrentDictionary<MethodBase, Slot> Slots = new();

    private static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();

    private static void Postfix(long __state, MethodBase __originalMethod)
    {
        Slot slot = Slots.GetOrAdd(__originalMethod, _ => new Slot());
        Interlocked.Add(ref slot.Ticks, Stopwatch.GetTimestamp() - __state);
        Interlocked.Increment(ref slot.Calls);
    }

    private static bool m_installed;

    /// <summary>Game thread. The first call installs the timers.</summary>
    internal static object Read(bool reset)
    {
        if (!m_installed)
        {
            m_installed = true;
            var harmony = new Harmony("ClusterTestPlugin.PhaseTimer");
            Type orchestrator = typeof(MyParallelEntityUpdateOrchestrator);
            Type replication = typeof(MyReplicationServer);
            foreach (
                (Type type, string name) in new[]
                {
                    (orchestrator, "DispatchOnceBeforeFrame"),
                    (orchestrator, "DispatchBeforeSimulation"),
                    (orchestrator, "DispatchSimulate"),
                    (orchestrator, "DispatchAfterSimulation"),
                    (replication, "UpdateBefore"),
                    (replication, "UpdateClientStateGroups"),
                    (replication, "SendUpdate"),
                    (typeof(MySession), "UpdateComponents"),
                    (typeof(MyPlayerCollection), "SendDirtyBlockLimits"),
                    (typeof(ClusterRuntime), "Tick"),
                    (typeof(ClusterRuntime), "Update"),
                    (typeof(GhostGrids), "Tick"),
                    (typeof(GhostCharacters), "Tick"),
                    (typeof(GhostCharacters), "TickPilots"),
                    (typeof(MyCharacter), "UpdateBeforeSimulation"),
                    (typeof(MyCharacter), "UpdateAfterSimulation"),
                    (typeof(MyCharacter), "UpdateAfterSimulationParallel"),
                    (typeof(MyCharacter), "Simulate"),
                    (typeof(MyCockpit), "UpdateBeforeSimulation"),
                    (typeof(MyCockpit), "UpdateBeforeSimulation10"),
                    (typeof(MyCockpit), "UpdateAfterSimulation10"),
                }
            )
                if (AccessTools.DeclaredMethod(type, name) is { } method)
                    harmony.Patch(
                        method,
                        new HarmonyMethod(typeof(PhaseTimer), nameof(Prefix)),
                        new HarmonyMethod(typeof(PhaseTimer), nameof(Postfix))
                    );
        }
        var result = Slots.ToDictionary(
            slot => slot.Key.DeclaringType?.Name + "." + slot.Key.Name,
            slot => new
            {
                us = Math.Round(slot.Value.Ticks * 1e6 / Stopwatch.Frequency),
                calls = slot.Value.Calls,
            }
        );
        if (reset)
            Slots.Clear();
        return result;
    }
}
