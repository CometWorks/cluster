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
        Check(cuts.Meeting(At("Earth", 0, 1000), 0) == null, "no edit, no wait");
        VoxelJournalCodec.Entry first = Edit("Earth", 100),
            second = Edit("Earth", 105),
            refused = Edit("Earth", 300);
        cuts.Add(first, 0, 1000);
        cuts.Add(second, 0, 1000);
        cuts.Add(refused, 0, 1000);
        Check(cuts.Meeting(At("Earth", 0, 99), 1000) == null, "an edit away from the unit");
        Check(cuts.Meeting(At("Moon", 0, 1000), 1000) == null, "an edit in another storage");
        VoxelCuts.Near near = cuts.Meeting(At("Earth", 109, 200), 1000);
        Check(near?.Count == 2, "the edits that meet the box, its edge included");
        cuts.Answer(first, 7, 2000);
        Check(near.Sequences() == null, "one edit is still on its way");
        cuts.Answer(second, 9, 2000);
        Check(near.Sequences() == "{\"Earth\":9}", "the highest sequence: " + near.Sequences());
        cuts.Answer(refused, -1, 2000);
        Check(
            cuts.Meeting(At("Earth", 300, 300), 2000).Sequences() == "{\"Earth\":-1}",
            "a refused edit asks for nothing"
        );
        long later = 2001 + VoxelCuts.KeptMs;
        Check(cuts.Meeting(At("Earth", 0, 1000), later) == null, "answered long ago");
        Check(cuts.Storages(later).Length == 0, "no storage left to look at");

        VoxelJournalCodec.Entry waiting = Edit("Earth", 100);
        cuts.Add(waiting, 0, later);
        for (int i = 0; i < 2 * VoxelCuts.MaxAnswered; i++)
            cuts.Add(Edit("Earth", 100), 10 + i, later);
        near = cuts.Meeting(At("Earth", 100, 100), later + 60_000);
        Check(near?.Count == 1, "an unanswered edit stays, however old and however many follow");
        near = cuts.Meeting(At("Earth", 100, 100), later);
        Check(near.Count <= VoxelCuts.MaxAnswered + 2, "answered edits are capped: " + near.Count);
    }
}
