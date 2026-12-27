using System;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.Replication;
using VRage;
using VRage.Game;
using VRage.ObjectBuilders.Private;
using VRageMath;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>
    /// SE-3259, game thread: of two ships in range of each other one closes. Its antenna and its replicable hold nothing
    /// of the other one any more, and the open ship's antenna is as it was. No ship enters the scene.
    /// </summary>
    private static void ClosedGridLinksSection()
    {
        Exception failure = null;
        using var done = new System.Threading.ManualResetEventSlim();
        Sandbox.MySandboxGame.Static.Invoke(
            () =>
            {
                try
                {
                    ClosedGridLinksRules();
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
            "self-test closed-grid-links"
        );
        Assert(
            done.Wait(TimeSpan.FromSeconds(30)),
            "the game thread did not run the section within 30 s"
        );
        if (failure != null)
            throw failure;
    }

    private static MyCubeGrid AntennaShip(double x)
    {
        var builder = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeGrid>();
        builder.GridSizeEnum = MyCubeSize.Large;
        builder.PositionAndOrientation = new MyPositionAndOrientation(
            new Vector3D(x, 0, -1e7),
            Vector3.Forward,
            Vector3.Up
        );
        builder.CubeBlocks.Add(
            MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_RadioAntenna>(
                "LargeBlockRadioAntenna"
            )
        );
        return (MyCubeGrid)MyEntities.CreateFromObjectBuilder(builder, fadeIn: false);
    }

    private static void ClosedGridLinksRules()
    {
        MyCubeGrid open = AntennaShip(0),
            closing = AntennaShip(100);
        try
        {
            MyRadioAntenna mine = open.GetFatBlocks<MyRadioAntenna>().FirstOrDefault(),
                theirs = closing.GetFatBlocks<MyRadioAntenna>().FirstOrDefault();
            Assert(mine != null && theirs != null, "a ship has no antenna (the fixture is wrong)");
            MyDataReceiver myReceiver = mine.Components.Get<MyDataReceiver>(),
                theirReceiver = theirs.Components.Get<MyDataReceiver>();
            MyDataBroadcaster myBroadcaster = mine.Components.Get<MyDataBroadcaster>(),
                theirBroadcaster = theirs.Components.Get<MyDataBroadcaster>();
            Assert(
                myReceiver != null
                    && theirReceiver != null
                    && myBroadcaster != null
                    && theirBroadcaster != null,
                "an antenna has no receiver or broadcaster (the fixture is wrong)"
            );
            myReceiver.m_broadcastersInRange.Add(theirBroadcaster);
            myBroadcaster.m_receiversInRange.Add(theirReceiver);
            theirReceiver.m_broadcastersInRange.Add(myBroadcaster);
            theirReceiver.m_lastBroadcastersInRange.Add(myBroadcaster);
            theirBroadcaster.m_receiversInRange.Add(myReceiver);
            int told = 0;
            ClosedGridLinks.BeforeRemoved(theirBroadcaster) += _ => told++;
            int mineTold = 0;
            ClosedGridLinks.BeforeRemoved(myBroadcaster) += _ => mineTold++;

            var kept = MyExternalReplicable.FindByObject(open);
            var gone = MyExternalReplicable.FindByObject(closing);
            Assert(kept != null && gone != null, "a ship has no replicable (the fixture is wrong)");
            foreach (var (one, other) in new[] { (kept, gone), (gone, kept) })
            {
                var lists = ClosedGridLinks.Lists(one);
                lists.Scratch.Add(other);
                lists.Neighbors.Add(one);
                lists.Neighbors.Add(other);
            }

            closing.Delete(); // Close() waits for the end of the frame
            Assert(closing.Closed && told == 1, "the ship is not closed (the fixture is wrong)");
            Assert(
                theirReceiver.m_broadcastersInRange.Count
                    + theirReceiver.m_lastBroadcastersInRange.Count
                    + theirBroadcaster.m_receiversInRange.Count
                    == 0,
                "the closed antenna keeps the antennas that were in range"
            );
            Assert(
                ClosedGridLinks.BeforeRemoved(theirBroadcaster) == null,
                "the closed antenna keeps its handlers, and through them its ship"
            );
            Assert(
                ClosedGridLinks.Lists(gone) is { Scratch.Count: 0, Neighbors.Count: 0 },
                "the closed ship's replicable keeps its neighbors"
            );
            Assert(
                myReceiver.m_broadcastersInRange.Contains(theirBroadcaster)
                    && myBroadcaster.m_receiversInRange.Contains(theirReceiver),
                "the open antenna's sets changed before its next scan"
            );

            ClosedGridLinks.ScrubNeighbors();
            Assert(
                ClosedGridLinks.Lists(kept) is { Scratch.Count: 0, Neighbors.Count: 1 } left
                    && left.Neighbors.Contains(kept),
                "the open ship's replicable keeps the closed ship, or lost itself"
            );
            open.Delete();
            Assert(mineTold == 1, "the open antenna lost its handlers when the other ship closed");
        }
        finally
        {
            if (!closing.MarkedForClose)
                closing.Close();
            if (!open.MarkedForClose)
                open.Close();
        }
    }
}
