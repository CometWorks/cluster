using System;
using System.Collections.Generic;
using VRageMath;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>
    /// Which voxel edits the flip of a unit waits for: the unanswered and the just answered ones near it, and none for a
    /// unit away from them. The target is asked for the highest sequence per storage, only once every edit has one.
    /// </summary>
    private static void VoxelCutsRules()
    {
        void Check(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("voxel-cuts: " + message);
        }
        VoxelJournalCodec.Entry Edit(string storage, int at) =>
            new(
                Guid.NewGuid(),
                1,
                0,
                storage,
                new Vector3I(at),
                new Vector3I(at + 9),
                default,
                [],
                []
            );
        Dictionary<string, BoundingBoxI[]> At(string storage, int from, int to) =>
            new() { [storage] = [new BoundingBoxI(new Vector3I(from), new Vector3I(to))] };

        VoxelCuts cuts = new();
        Check(cuts.Meeting(At("Earth", 0, 1000)) == null, "no edit, no wait");
        VoxelJournalCodec.Entry first = Edit("Earth", 100),
            second = Edit("Earth", 105),
            refused = Edit("Earth", 300);
        cuts.Add(first, 0);
        cuts.Add(second, 0);
        cuts.Add(refused, 0);
        Check(cuts.Meeting(At("Earth", 0, 99)) == null, "an edit away from the unit");
        Check(cuts.Meeting(At("Moon", 0, 1000)) == null, "an edit in another storage");
        VoxelCuts.Near near = cuts.Meeting(At("Earth", 109, 200));
        Check(near?.Count == 2, "the edits that meet the box, its edge included");
        cuts.Answer(first, 7);
        Check(near.Position() == null, "one edit is still on its way");
        Check(!near.Within("{\"Earth\":99}"), "an unanswered edit is within no position");
        cuts.Answer(second, 9);
        Check(near.Position() == "{\"Earth\":9}", "the highest sequence: " + near.Position());
        Check(near.Within("{\"Moon\":1,\"Earth\":9}"), "within what the target confirmed");
        Check(!near.Within("{\"Earth\":8}"), "an edit after what the target confirmed");
        Check(!near.Within(null), "the target confirmed nothing");
        cuts.Answer(refused, -1);
        Check(
            cuts.Meeting(At("Earth", 300, 300)).Position() == "{}",
            "a refused edit asks for nothing"
        );
        cuts.AddBase("Rock", 40);
        Check(
            cuts.Meeting(At("Rock", 7, 9)).Position() == "{\"Rock\":40}",
            "every edit of an asteroid that came as a base"
        );
        Check(VoxelCuts.Near.Unknown.Position() == null, "unknown cuts have no position");

        VoxelJournalCodec.Entry waiting = Edit("Earth", 100);
        cuts.Add(waiting, 0);
        for (int i = 0; i < 2 * VoxelCuts.MaxAnswered; i++)
            cuts.Add(Edit("Earth", 5000), 10 + i);
        near = cuts.Meeting(At("Earth", 105, 105));
        Check(near.Position() == null, "an unanswered edit stays, however many follow");
        cuts.Answer(waiting, 1000);
        Check(near.Position() == "{\"Earth\":1000}", "and is answered: " + near.Position());
        near = cuts.Meeting(At("Earth", 0, 9999));
        Check(near.Count <= VoxelCuts.MaxAnswered, "answered edits are capped: " + near.Count);
        near = cuts.Meeting(At("Earth", 300, 300));
        Check(near.Position() is not (null or "{}"), "older edits become one that spans them");

        Check(Holds(9), "applied up to the position");
        Check(!Holds(8), "one entry short");
        Check(!Holds(9, unsettled: true), "an asteroid being replayed");
        Check(Holds(0, map: false), "no voxel map, no rock");
        Check(
            !Holds(9, unsettled: true, unreplayable: true),
            "a base that never fits holds a flip: the unit stays where the rock is right"
        );
        Check(
            Holds(9, unsettled: true, unreplayable: true, resume: true),
            "but no resume, whose unit no other node has"
        );
        Check(
            VoxelJournalService.AsteroidModule?.FieldType.IsSubclassOf(
                typeof(Sandbox.Game.World.Generator.MyProceduralWorldModule)
            ) == true
                && VoxelJournalService.RemovedSeeds?.FieldType
                    == typeof(HashSet<VRage.Game.MyObjectSeedParams>),
            "the game's asteroid generator is where it is looked for"
        );

        static bool Holds(
            long applied,
            bool map = true,
            bool unsettled = false,
            bool unreplayable = false,
            bool resume = false
        ) => VoxelReplayPolicy.Holds(map, unreplayable, unsettled, applied, 9, resume);

        System.IO.InvalidDataException broken = new("Asteroid base unavailable");
        Check(!VoxelReplayPolicy.NeverInstalls(broken, 1), "one failed install is tried again");
        Check(
            VoxelReplayPolicy.NeverInstalls(broken, VoxelReplayPolicy.UnusableTries),
            "a base that stays unusable keeps no unit away for good"
        );
        Check(
            VoxelReplayPolicy.NeverInstalls(new VoxelReplayPolicy.BaseSizeException(), 1),
            "a base of another size never fits"
        );
        Check(
            !VoxelReplayPolicy.NeverInstalls(
                new System.Net.Http.HttpRequestException("refused"),
                100
            ),
            "a Registry that does not answer says nothing about the base"
        );
    }
}
