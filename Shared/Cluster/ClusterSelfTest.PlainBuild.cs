using System;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>
    /// SE-2331 import.stagePlainWorkers: which plugin patches make a build take its turn (PlainBuild.PatchCounts).
    /// A patch on a block class counts whatever the method, since any of it may run in the block's Init. On the
    /// classes every grid runs through, only a patch on the Init path counts, or one unrelated patch on
    /// MyCubeGrid would switch the parallel builds off for the whole node.
    /// </summary>
    private static void PlainBuildPatches()
    {
        void Check(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("plain-build: " + message);
        }

        Check(
            PlainBuild.PatchCounts("MyProjectorBase", "SetNewBlueprint"),
            "any method of a block class counts"
        );
        Check(
            PlainBuild.PatchCounts("MyThrust", "UpdateAfterSimulation"),
            "any method of a block class counts"
        );
        Check(PlainBuild.PatchCounts("MyCubeGrid", "Init"), "the grid's Init counts");
        Check(PlainBuild.PatchCounts("MyCubeGrid", "AddCubeBlock"), "adding a block counts");
        Check(PlainBuild.PatchCounts("MySlimBlock", ".ctor"), "a constructor counts");
        Check(
            PlainBuild.PatchCounts("MyEntities", "RaiseEntityCreated"),
            "the created event counts"
        );
        Check(
            !PlainBuild.PatchCounts("MyCubeGrid", "UpdateBeforeSimulation"),
            "the grid's update is not Init"
        );
        Check(
            !PlainBuild.PatchCounts("MyCubeGrid", "BuildBlockRequest"),
            "a build request is not Init"
        );
        Check(!PlainBuild.PatchCounts("MyEntities", "Add"), "activation is the game thread's");
        Check(
            !PlainBuild.PatchCounts("MyTerminalBlock", "SetCustomName"),
            "a terminal action is not Init"
        );
    }
}
