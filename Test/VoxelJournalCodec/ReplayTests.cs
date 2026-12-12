using ClusterPlugin;

internal static class ReplayTests
{
    internal static void Check(VoxelJournalCodec.Entry marker)
    {
        var retained = Enumerable.Range(2, 4).Select(n => marker with { Sequence = n }).ToArray();
        if (
            !VoxelReplayPolicy.NeedsReplay(true, null)
            || !VoxelReplayPolicy.NeedsReplay(false, false)
            || VoxelReplayPolicy.NeedsReplay(false, true)
        )
            throw new Exception("Incorrect late installation decision");

        // Sequence 2 is in the base, 3 and 4 were skipped, and 5 arrived while installing.
        var suffix = VoxelReplayPolicy.Retained(2, 4, retained);
        if (
            !suffix.Select(e => e.Sequence).SequenceEqual(new long[] { 3, 4, 5 })
            || VoxelReplayPolicy.Retained(5, 4, retained).Length != 0
            || VoxelReplayPolicy.Retained(0, 1, [marker with { Sequence = 1 }]).Length != 1
        )
            throw new Exception("Incorrect authority replay suffix");

        foreach (var missing in new[] { 2, 3, 4, 5 })
        {
            try
            {
                VoxelReplayPolicy.Retained(1, 5, retained.Where(e => e.Sequence != missing));
                throw new Exception("Authority accepted an incomplete replay");
            }
            catch (InvalidDataException) { }
        }
        Console.WriteLine(
            "PASS authority replay from zero, base, retained prefix, concurrent append, 4 gaps"
        );
    }
}
