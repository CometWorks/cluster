using System;
using System.Collections.Generic;
using VRageMath;
using static ClusterPlugin.VoxelJournalCodec;

namespace ClusterPlugin;

internal static class VoxelJournalCoverage
{
    /// <summary>
    /// SE-1893: a superseded entry keeps its sequence and operation id but no content, so a replica's journal stays
    /// contiguous and its gap check holds. It is a cutout relay far from any voxel: a node of this build applies it
    /// as nothing, and an older one relays a 1 m carve at 1,000,000 km on each axis to its clients, which touches no voxel.
    /// </summary>
    internal const string SupersededOrigin = "~superseded";
    internal static readonly Vector3D SupersededCenter = new(1e9, 1e9, 1e9);

    internal static bool IsSuperseded(VoxelJournalCodec.Entry entry) =>
        entry.Kind == VoxelJournalCodec.EntryKind.CutoutSphere
        && entry.OriginNode == SupersededOrigin;

    /// <summary>
    /// The sequence of the write that made <paramref name="entry"/> a stub, or 0 for a stub written before this was
    /// recorded. A replica that applies the stub has not caught up with that content until it applies the cover.
    /// The sequence rides on the stub's center, which is exact for any sequence below 2^52.
    /// </summary>
    internal static long CoverOf(VoxelJournalCodec.Entry entry) =>
        IsSuperseded(entry) ? Math.Max(0, (long)(entry.Center.Z - SupersededCenter.Z)) : 0;

    internal static VoxelJournalCodec.Entry Stub(VoxelJournalCodec.Entry entry, long cover = 0)
    {
        VoxelJournalCodec.Entry stub = new(
            entry.OperationId,
            entry.AuthorityGeneration,
            entry.Sequence,
            entry.StorageName,
            default,
            default,
            default,
            Array.Empty<byte>(),
            Array.Empty<byte>(),
            VoxelJournalCodec.EntryKind.CutoutSphere,
            SupersededOrigin,
            SupersededCenter + new Vector3D(0, 0, cover > entry.Sequence ? cover : 0),
            1f
        );
        int length = VoxelJournalCodec.Write(stub).Length;
        return stub.Index(length, length);
    }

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
