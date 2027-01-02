using System;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Replication;
using VRage;
using VRage.Game;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRageMath;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>
    /// SE-3254, game thread: a closed pilot's replicable holds no antenna and no ship, as a cockpit may keep the pilot, and
    /// with it the replicable, for as long as the ship lives. The grid never enters the scene.
    /// </summary>
    private static void ClosedPilotAntennas()
    {
        Exception failure = null;
        using var done = new System.Threading.ManualResetEventSlim();
        Sandbox.MySandboxGame.Static.Invoke(
            () =>
            {
                try
                {
                    ClosedPilotAntennasRules();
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
            "self-test closed-pilot-antennas"
        );
        Assert(
            done.Wait(TimeSpan.FromSeconds(30)),
            "the game thread did not run the section within 30 s"
        );
        if (failure != null)
            throw failure;
    }

    private static void ClosedPilotAntennasRules()
    {
        var seat = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_Cockpit>(
            "LargeBlockCockpit"
        );
        seat.Pilot = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_Character>();
        seat.Pilot.CharacterModel = seat.Pilot.SubtypeName = "Default_Astronaut";
        var builder = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeGrid>();
        builder.GridSizeEnum = MyCubeSize.Large;
        builder.PositionAndOrientation = seat.Pilot.PositionAndOrientation =
            new MyPositionAndOrientation(new Vector3D(0, 0, -1e7), Vector3.Forward, Vector3.Up);
        builder.CubeBlocks.Add(seat);
        var grid = (MyCubeGrid)MyEntities.CreateFromObjectBuilder(builder, fadeIn: false);
        MyCharacter pilot = grid?.GetFatBlocks<MyCockpit>().FirstOrDefault()?.Pilot;
        try
        {
            Assert(pilot != null, "the seat has no pilot (the fixture is wrong)");
            var replicable = MyExternalReplicable.FindByObject(pilot) as MyCharacterReplicable;
            Assert(replicable != null, "the pilot has no replicable (the fixture is wrong)");
            replicable.m_dependencies.Add(replicable);
            replicable.m_dependencyParents.Add(grid);

            pilot.Delete(); // Close() waits for the end of the frame
            Assert(
                pilot.Closed && MyExternalReplicable.FindByObject(pilot) == null,
                "the pilot is not closed (the fixture is wrong)"
            );
            Assert(
                replicable.m_dependencies.Count == 0 && replicable.m_dependencyParents.Count == 0,
                $"the closed pilot keeps {replicable.m_dependencies.Count} antennas and {replicable.m_dependencyParents.Count} ships"
            );
        }
        finally
        {
            if (pilot is { MarkedForClose: false })
                pilot.Close();
            grid?.Close();
        }
    }
}
