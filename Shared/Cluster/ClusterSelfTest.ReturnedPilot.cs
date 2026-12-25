using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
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
    private static void ReturnedPilot()
    {
        Exception failure = null;
        using var done = new System.Threading.ManualResetEventSlim();
        Sandbox.MySandboxGame.Static.Invoke(
            () =>
            {
                try
                {
                    CharacterUnits.ReturnedPilotRules(Assert);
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
            "self-test returned-pilot"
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
            var grid = (MyCubeGrid)MyEntities.CreateFromObjectBuilder(builder, fadeIn: false);
            MyCharacter pilot = grid?.GetFatBlocks<MyCockpit>().FirstOrDefault()?.Pilot;
            try
            {
                check(pilot != null, name + ": the seat has no pilot (the fixture is wrong)");
                // The game does it in the grid's first frame, which this one never has.
                grid.GetFatBlocks<MyCockpit>().First().Hierarchy.AddChild(pilot);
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

        // The client's view and what the body controls now: the old ship goes only for one that sat in it.
        void View(
            string name,
            long controlled,
            long satIn,
            long now,
            long expected,
            bool kept = true
        )
        {
            const long body = 0x7FFF_0000_0000_0B22;
            var view = new ClientHandoverState
            {
                CharacterEntityId = body,
                ControlledEntityId = controlled,
            };
            view.Replicables.Add(
                new ClientReplicableState
                {
                    IsBody = true,
                    Key = kept ? 1ul : 0,
                    RootKey =
                        !kept ? 0
                        : satIn == body ? 1ul
                        : StableNetworkIds.KeyOfGrid(satIn),
                }
            );
            LeaveOldShip(view, 1, now == -1 ? body : now);
            if (expected == -1)
                expected = body;
            check(
                view.ControlledEntityId == expected
                    && view.LeftGrid == (expected == controlled ? 0 : controlled),
                $"{name}: controls {view.ControlledEntityId}, left {view.LeftGrid}"
            );
        }

        const long ship = 101,
            piece = 102,
            remote = 103;
        View("in a piece of the ship", ship, ship, piece, piece);
        View("out of the seat that came back", ship, ship, -1, -1);
        View("in the ship the piece broke from", ship, ship, ship, ship);
        View("flies another ship by remote control", remote, ship, ship, remote);
        View("the same, and its own ship broke apart", remote, ship, piece, remote);
        View("in a ghost's seat", ship, ship, 0, ship);
        View("no view kept", ship, ship, piece, ship, kept: false);

        Case("the seat stayed away", returned: false, late: false, lives: false);
        Case("the seat came back", returned: true, late: false, lives: true);
        Case("the seat came back after a late hit", returned: true, late: true, lives: true);
        Case("the pilot left the seat that came back", true, late: false, lives: true, left: true);
        Case("the same after a late hit", true, late: true, lives: true, left: true);
    }
}
