using System;
using System.Collections.Generic;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using VRage;
using VRage.Game;
using VRage.ObjectBuilders;
using VRageMath;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>SE-3161: a grid built block by block over many steps is the grid that a build in one go gives, is in nobody's
    /// way until it is done, and never takes an id that something in the world has.</summary>
    private static void SlicedBuildRules()
    {
        int dropped = 0;
        Assert(
            GhostGrids.LeaseEndFits(ref dropped, 6000),
            "the first ghost goes, whatever its size"
        );
        Assert(!GhostGrids.LeaseEndFits(ref dropped, 1), "no other one after a large one");
        dropped = 0;
        int small = 0;
        while (GhostGrids.LeaseEndFits(ref dropped, 70))
            small++;
        Assert(small == 28, $"{small} small ghosts go at once");

        // SE-3168: a velocity that goes to zero leaves the builder, and the number of the grid's children changes with it.
        const string Grid = "MyObjectBuilder_Sector/SectorObjects/MyObjectBuilder_EntityBase#7";
        const string Gun = Grid + "/CubeBlocks/MyObjectBuilder_CubeBlock#8/GunBase";
        List<string> left = DeltaClassifier.WithoutCounts(
            new List<string>
            {
                Grid + ": 9 != 8 child elements",
                Grid + "/AngularVelocity: present on the source side, absent on the target side",
                Gun + "/Items: 3 != 2 child elements",
            }
        );
        Assert(left.Count == 2, "a count whose element is named is no change of its own");
        Assert(
            DeltaClassifier.Classify(left[0]) == DeltaClassifier.Tier.Pose,
            "a velocity that comes or goes is the pose"
        );
        Assert(
            left[1].EndsWith("child elements", StringComparison.Ordinal),
            "a count that nothing explains stays"
        );
        Assert(
            DeltaClassifier.Field(Gun + "/RemainingAmmo") == "GunBase",
            "a gun's state is applied as a whole"
        );
        Assert(
            DeltaClassifier.Where(Gun + "/RemainingAmmo: 3 != 2") == "GunBase/RemainingAmmo",
            "the log names the place without ids and values"
        );
        GhostGrids.OutdatedShadowSelfTest();
        GhostGrids.SumSelfTest();
        Assert(GhostGrids.Lead(500, 220) == 500, "a target that answers in time changes no T");
        Assert(GhostGrids.Lead(500, 800) == 1200, "T is later for one that answers slowly");
        Assert(GhostGrids.Lead(500, 9000) == 2000, "but no more than 2 s ahead");

        const int Blocks = 24;
        long first = MyEntityIdentifier.AllocateId();
        long second = MyEntityIdentifier.AllocateId();
        MyObjectBuilder_CubeGrid Builder()
        {
            var builder = new MyObjectBuilder_CubeGrid
            {
                EntityId = first,
                GridSizeEnum = MyCubeSize.Large,
                IsStatic = true,
                PersistentFlags = MyPersistentEntityFlags2.InScene,
                PositionAndOrientation = new MyPositionAndOrientation(
                    new Vector3D(0, 0, -1e7),
                    Vector3.Forward,
                    Vector3.Up
                ),
            };
            for (int i = 0; i < Blocks; i++)
                builder.CubeBlocks.Add(
                    i == 0
                        ? new MyObjectBuilder_Reactor
                        {
                            SubtypeName = "LargeBlockSmallGenerator",
                            EntityId = second,
                        }
                        : new MyObjectBuilder_CubeBlock
                        {
                            SubtypeName = "LargeBlockArmorBlock",
                            Min = new Vector3I(i, 0, 0),
                        }
                );
            return builder;
        }

        var build = new SlicedBuild(Builder());
        while (!build.Step(0))
            Assert(
                !MyEntityIdentifier.ExistsById(first) && !MyEntityIdentifier.ExistsById(second),
                "an unfinished grid is in the world"
            );
        MyCubeGrid grid = build.Register();
        Assert(grid != null, "the grid was not built");
        try
        {
            Assert(build.Slices == Blocks + 1, $"{build.Slices} steps for {Blocks} blocks");
            Assert(grid.BlocksCount == Blocks, $"{grid.BlocksCount} of {Blocks} blocks");
            Assert(
                MyEntities.GetEntityById(first) == grid
                    && MyEntities.GetEntityById(second) is MyCubeBlock block
                    && block.CubeGrid == grid,
                "the grid and its reactor don't have their ids"
            );
            var again = new SlicedBuild(Builder());
            while (!again.Step(long.MaxValue)) { }
            Assert(again.Slices == 1, "a build with time left stopped");
            Assert(again.Register() == null, "a second grid got ids that are taken");
            Assert(MyEntities.GetEntityById(first) == grid, "the first grid lost its id");
        }
        finally
        {
            grid.Close();
        }
    }
}
