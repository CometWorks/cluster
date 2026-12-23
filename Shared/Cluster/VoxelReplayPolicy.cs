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
    /// is no rock here. A storage that is <paramref name="unsettled"/> (skipped
    /// entries, a replay, entries held for a covering one) isn't there yet, whatever its watermark says.
    /// A resume, whose unit no other node has, doesn't wait for a base that can never be installed either. A flip does: its
    /// unit stays where the rock is right.</summary>
    internal static bool Holds(
        bool hasMap,
        bool unreplayable,
        bool unsettled,
        long applied,
        long wanted,
        bool resume
    ) => !hasMap || resume && unreplayable || !unsettled && applied >= wanted;

    /// <summary>Failed installs without a success between them. A try starts 10 s after the last one failed and can take
    /// 45 s to fetch the base, so this is 1 to 5.5 minutes: long enough for a node that holds the base to restart.</summary>
    internal const int UnusableTries = 6;

    /// <summary>The base of an asteroid can't be installed on this node: it has another size than the map generated
    /// here, or it was missing, broken or could not be fetched in <see cref="UnusableTries"/> tries. A try in which the
    /// Registry did not even name the base doesn't count.</summary>
    internal static bool NeverInstalls(System.Exception failure, int failures) =>
        failure is BaseSizeException
        || failure is InvalidDataException && failures >= UnusableTries;

    /// <summary>The saved base and the asteroid generated here have different sizes.</summary>
    internal sealed class BaseSizeException()
        : System.Exception("Regenerated asteroid and base have different sizes");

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
