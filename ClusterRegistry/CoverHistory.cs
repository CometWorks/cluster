namespace ClusterRegistry;

// Keep positions in the lineage list. Collapse replaces records in place.
internal sealed class CoverHistory
{
    internal readonly record struct Entry(long Generation, int Index, LineageKind Kind);

    private readonly Entry[] splits;
    private readonly Entry[] merges;

    public CoverHistory(IEnumerable<Entry> producers)
    {
        Entry[] ordered = producers.OrderBy(x => x.Generation).ToArray();
        // The previous stable descending scan picked the first split on a tie.
        splits = ordered
            .Where(x => x.Kind == LineageKind.Split)
            .DistinctBy(x => x.Generation)
            .ToArray();
        merges = ordered.Where(x => x.Kind == LineageKind.Merge).ToArray();
    }

    private static int Bound(Entry[] entries, long generation, bool inclusive)
    {
        int lo = 0,
            hi = entries.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            long value = entries[mid].Generation;
            if (value < generation || (inclusive && value == generation))
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    public int? SplitBefore(long until)
    {
        int end = Bound(splits, until, inclusive: false);
        return end == 0 ? null : splits[end - 1].Index;
    }

    public bool SplitBetween(long after, long through) =>
        Bound(splits, after, inclusive: true) < Bound(splits, through, inclusive: true);

    public IEnumerable<int> MergesBetween(long after, long until)
    {
        for (
            int i = Bound(merges, after, inclusive: true);
            i < merges.Length && merges[i].Generation < until;
            i++
        )
            yield return merges[i].Index;
    }
}
