using System.Collections.Generic;
using VRageMath;
using static ClusterPlugin.VoxelJournalCodec;

namespace ClusterPlugin;

internal static class VoxelJournalCoverage
{
    internal static bool Overlaps(Entry entry, Vector3I min, Vector3I max) =>
        min.X <= entry.Max.X
        && entry.Min.X <= max.X
        && min.Y <= entry.Max.Y
        && entry.Min.Y <= max.Y
        && min.Z <= entry.Max.Z
        && entry.Min.Z <= max.Z;

    // An absolute write replaces both channels, including the padded boundary.
    // Keep resets because deleting edits also changes the storage's leaf structure.
    public static bool CoveredBy(Entry earlier, Entry later) =>
        earlier.Kind == EntryKind.Range
        && !earlier.IsReset
        && later.Kind == EntryKind.Range
        && earlier.StorageName == later.StorageName
        && earlier.Sequence < later.Sequence
        && later.Min.X <= earlier.Min.X
        && later.Min.Y <= earlier.Min.Y
        && later.Min.Z <= earlier.Min.Z
        && later.Max.X >= earlier.Max.X
        && later.Max.Y >= earlier.Max.Y
        && later.Max.Z >= earlier.Max.Z;

    // One fetch holds at most 512 entries. Skip cutout relays and existing stubs
    // without scanning ahead for them.
    public static IEnumerable<int> CoveredOffsets(IReadOnlyList<Entry> batch)
    {
        for (int i = 0; i + 1 < batch.Count; i++)
        {
            if (batch[i].Kind != EntryKind.Range || batch[i].IsReset)
                continue;
            for (int j = i + 1; j < batch.Count; j++)
            {
                if (!CoveredBy(batch[i], batch[j]))
                    continue;
                yield return i;
                break;
            }
        }
    }
}
