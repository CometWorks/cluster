using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ClusterPlugin;

/// <summary>T-0364: when a node has to replay a storage's voxel journal from the World Authority.</summary>
internal static class VoxelReplayPolicy
{
    /// <summary>
    /// A replay is due when this node skipped entries for the storage while it did not hold it, or when the
    /// watermark was applied to another voxel instance (<paramref name="sameInstance"/> false: the storage was
    /// regenerated, so its content is the pristine shape again). Null: no watermark was applied to any instance.
    /// </summary>
    public static bool NeedsReplay(bool skipped, bool? sameInstance) =>
        skipped || sameInstance == false;

    /// <summary>A unit may start in this storage's rock: every entry up to <paramref name="wanted"/> is in it, or there
    /// is no rock here. A storage that is <paramref name="unsettled"/> (skipped entries, a replay, entries held for a
    /// covering one) isn't there yet, whatever its watermark says.</summary>
    internal static bool Holds(bool hasMap, bool unsettled, long applied, long wanted) =>
        !hasMap || !unsettled && applied >= wanted;

    /// <summary>How long after its last failure an asteroid's base is tried again: soon at first, as a node that holds
    /// the base may just be restarting, then once a minute for as long as it takes.</summary>
    internal static int RetryMs(int failures) => failures < 6 ? 10_000 : 60_000;

    /// <summary>A catalogued base already contains every entry up to its tail; without one the replay starts at the first entry.</summary>
    public static long ReplayFrom(long? baseTail) => baseTail ?? 0;

    /// <summary>The World Authority must still hold the suffix after the installed base,
    /// including every skipped write and any new appends during the load.</summary>
    internal static VoxelJournalCodec.Entry[] Retained(
        long from,
        long skippedThrough,
        IEnumerable<VoxelJournalCodec.Entry> journal
    )
    {
        var suffix = journal.Where(entry => entry.Sequence > from).ToArray();
        long tail = from;
        foreach (var entry in suffix)
            if (entry.Sequence != ++tail)
                throw new InvalidDataException("Gap in retained voxel journal");
        if (tail < skippedThrough)
            throw new InvalidDataException("Missing end of retained voxel journal");
        return suffix;
    }
}
