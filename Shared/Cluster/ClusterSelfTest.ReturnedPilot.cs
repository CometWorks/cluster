using System;
using System.Collections.Generic;
using System.Linq;
using ObjectBuilders.SafeZone;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.SessionComponents;
using SpaceEngineers.Game.Entities.Blocks.SafeZone;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRageMath;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    private static void ReturnedPilot() =>
        OnPilotThread("returned-pilot", () => CharacterUnits.ReturnedPilotRules(Assert));

    /// <summary>SE-3258: a pilot who comes anew to a client that kept the grid.</summary>
    private static void NewBodyParts() =>
        OnPilotThread(
            "new-body-parts",
            () =>
            {
                MyCubeGrid grid = CharacterUnits.PilotedSeat();
                MyCharacter pilot = grid.GetFatBlocks<MyCockpit>().First().Pilot;
                try
                {
                    grid.SetReadyForReplication();
                    KeptView.PartsOfNewBody(grid, Assert);
                }
                finally
                {
                    pilot?.Close();
                    grid.Close();
                }
            }
        );

    /// <summary>SE-3261: a grid with a safe zone block leaves with its pilot. The zone goes at once and the pilot stays in
    /// the seat, where the clients have it.</summary>
    private static void SeatBesideZone() =>
        OnPilotThread(
            "seat-beside-zone",
            () =>
            {
                MyCubeGrid grid = CharacterUnits.PilotedSeat(
                    new MyObjectBuilder_SafeZoneBlock
                    {
                        SubtypeName = "SafeZoneBlock",
                        EntityId = MyEntityIdentifier.AllocateId(),
                        Min = new Vector3I(0, 0, 5),
                    }
                );
                MyCockpit seat = grid.GetFatBlocks<MyCockpit>().First();
                MySafeZoneBlock block = grid.GetFatBlocks<MySafeZoneBlock>().First();
                MyCharacter pilot = seat.Pilot;
                MyEntity zone = null;
                try
                {
                    zone = MySessionComponentSafeZones.CrateSafeZone(
                        block.WorldMatrix,
                        MySafeZoneShape.Sphere,
                        MySafeZoneAccess.Blacklist,
                        null,
                        null,
                        20f,
                        enable: false,
                        safeZoneBlockId: block.EntityId
                    );
                    block.m_safeZoneManager.m_safeZoneEntityId.Value = zone.EntityId;
                    GhostGrids.LeaveSelfTest(grid);
                    Assert(
                        seat.Pilot == pilot && pilot.Parent == seat && !pilot.MarkedForClose,
                        "the pilot was put out of the seat"
                    );
                    Assert(
                        !grid.MarkedForClose && GhostGrids.IsGhost(grid),
                        "the grid didn't stay as a ghost"
                    );
                    Assert(zone.Closed || zone.MarkedForClose, "the zone is still here");
                }
                finally
                {
                    pilot?.Close();
                    zone?.Close();
                    GhostGrids.EndSelfTest(grid);
                }
            }
        );

    private static void OnPilotThread(string section, Action rules)
    {
        Exception failure = null;
        using var done = new System.Threading.ManualResetEventSlim();
        Sandbox.MySandboxGame.Static.Invoke(
            () =>
            {
                try
                {
                    rules();
                }
                catch (Exception error)
                {
                    failure = error;
                }
                finally
                {
                    done.Set();
                }
            },
            "self-test " + section
        );
        Assert(
            done.Wait(TimeSpan.FromSeconds(30)),
            "the game thread did not run the section within 30 s"
        );
        if (failure != null)
            throw failure;
    }
}

internal static partial class CharacterUnits
{
    /// <summary>Game thread: a cockpit with a pilot, a grid that isn't in the scene.</summary>
    internal static MyCubeGrid PilotedSeat(params MyObjectBuilder_CubeBlock[] others)
    {
        var seat = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_Cockpit>(
            "LargeBlockCockpit"
        );
        seat.Pilot = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_Character>();
        seat.Pilot.CharacterModel = "Default_Astronaut";
        seat.Pilot.SubtypeName = "Default_Astronaut";
        var builder = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeGrid>();
        builder.GridSizeEnum = MyCubeSize.Large;
        builder.PositionAndOrientation = seat.Pilot.PositionAndOrientation =
            new MyPositionAndOrientation(new Vector3D(0, 0, -1e7), Vector3.Forward, Vector3.Up);
        builder.CubeBlocks.Add(seat);
        builder.CubeBlocks.AddRange(others);
        var grid = (MyCubeGrid)MyEntities.CreateFromObjectBuilder(builder, fadeIn: false);
        // The game does it in the grid's first frame, which this one never has.
        if (grid?.GetFatBlocks<MyCockpit>().FirstOrDefault() is { Pilot: { } pilot } cockpit)
            cockpit.Hierarchy.AddChild(pilot);
        return grid;
    }

    /// <summary>
    /// SE-2849, node self-test "returned-pilot", game thread: a ship leaves with its pilot, breaks apart on the other
    /// node, and the piece with the seat comes back as another unit before the Gateway's drop of the first departure. The
    /// drop closes the copy when the seat did not come back, and leaves the pilot alone when it did, also after a hit
    /// that the old copy took. SE-3143: the entry goes in the frame in which the seat is simulated here, so the pilot also
    /// lives when the drop finds the seat empty or gone. The grids never enter the scene.
    /// </summary>
    internal static void ReturnedPilotRules(Action<bool, string> check)
    {
        const ulong client = 2849; // no Steam id
        const long gone = 0x7FFF_0000_0000_0B21; // a unit this node does not know

        void Case(string name, bool returned, bool late, bool lives, bool left = false)
        {
            MyCubeGrid grid = PilotedSeat();
            MyCharacter pilot = grid?.GetFatBlocks<MyCockpit>().FirstOrDefault()?.Pilot;
            try
            {
                check(pilot != null, name + ": the seat has no pilot (the fixture is wrong)");
                Sent[client] = new SentBody
                {
                    Client = client,
                    Character = pilot.EntityId,
                    Unit = gone,
                    Seated = true,
                    Released = late,
                };
                if (late)
                {
                    check(
                        DefersDeath(
                            pilot,
                            new MyDamageInformation(false, 1000, MyDamageType.Bullet, 0)
                        ),
                        name + ": the hit was not deferred"
                    );
                    pilot.StatComp.Health.Value = 0;
                }
                ForgetReturned(_ => false, _ => pilot);
                check(Sent.ContainsKey(client), name + ": the entry went with the seat away");
                if (left)
                {
                    ForgetReturned(one => one == grid, _ => pilot);
                    check(!Sent.ContainsKey(client), name + ": the entry outlived the return");
                }
                // One who left the seat, or lost it, is in no cockpit the drop could find.
                bool dropped = Drop(client, returned && !left ? [grid] : []);
                check(!Sent.ContainsKey(client), name + ": the entry is still there");
                check(
                    dropped != lives && pilot.MarkedForClose != lives && !Dies(pilot),
                    $"{name}: dropped={dropped} closed={pilot.MarkedForClose} dies={Dies(pilot)}"
                );
                check(
                    !lives || pilot.StatComp.Health.Value > 0,
                    name + ": the pilot has no health left"
                );
            }
            finally
            {
                Sent.TryRemove(client, out _);
                if (pilot is { MarkedForClose: false })
                    pilot.Close();
                grid?.Close();
            }
        }

        const long ship = 101,
            piece = 102,
            body = 0x7FFF_0000_0000_0B22;

        // The client's view and what the body controls now: the old ship goes only for one that sat in it. The view goes
        // through the codec, as it does between the nodes, and lists no body, as after a ship that lost its seat.
        void View(string name, long controlled, bool seated, long now, long expected)
        {
            ClientHandoverState view = ClientHandoverCodec.Read(
                ClientHandoverCodec.Write(
                    new ClientHandoverState
                    {
                        CharacterEntityId = body,
                        ControlledEntityId = controlled,
                        Seated = seated,
                    }
                )
            );
            LeaveOldShip(view, now);
            check(
                view.ControlledEntityId == expected
                    && view.LeftGrid == (expected == controlled ? 0 : controlled),
                $"{name}: controls {view.ControlledEntityId}, left {view.LeftGrid}"
            );
        }

        View("in a piece of the ship", ship, true, piece, piece);
        View("out of the seat that came back", ship, true, body, body);
        View("in the ship the piece broke from", ship, true, ship, ship);
        View("in a ghost's seat", ship, true, 0, ship);
        View("not from a seat", ship, false, piece, ship);
        View("on its feet all along", body, false, body, body);

        Case("the seat stayed away", returned: false, late: false, lives: false);
        Case("the seat came back", returned: true, late: false, lives: true);
        Case("the seat came back after a late hit", returned: true, late: true, lives: true);
        Case("the pilot left the seat that came back", true, late: false, lives: true, left: true);
        Case("the same after a late hit", true, late: true, lives: true, left: true);
    }
}
