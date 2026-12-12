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

    /// <summary>
    /// A foreign write is about to land on a range this node changed and has not published. The capture keeps the
    /// local content, so on its own it would undo the foreign write everywhere in the range, including cells this
    /// node never touched. In the overlap, the lower content wins with its material: mining only removes content,
    /// so that keeps both cuts. A foreign fill inside the unpublished range is lost, as the local cut was before.
    /// Returns the number of cells taken from the foreign write.
    /// </summary>
    internal static int KeepBothCuts(
        Vector3I min,
        Vector3I max,
        byte[] content,
        byte[] material,
        Entry foreign
    )
    {
        if (foreign.Kind != EntryKind.Range || foreign.IsReset || foreign.Content.Length == 0)
            return 0;
        Vector3I size = max - min + 1;
        Vector3I foreignSize = foreign.Max - foreign.Min + 1;
        bool materials =
            foreign.Material.Length == foreign.Content.Length && material.Length == content.Length;
        Vector3I lo = Vector3I.Max(min, foreign.Min);
        Vector3I hi = Vector3I.Min(max, foreign.Max);
        int taken = 0;
        for (int z = lo.Z; z <= hi.Z; z++)
        for (int y = lo.Y; y <= hi.Y; y++)
        for (int x = lo.X; x <= hi.X; x++)
        {
            int i = x - min.X + (y - min.Y) * size.X + (z - min.Z) * size.X * size.Y;
            int j =
                x
                - foreign.Min.X
                + (y - foreign.Min.Y) * foreignSize.X
                + (z - foreign.Min.Z) * foreignSize.X * foreignSize.Y;
            if (foreign.Content[j] >= content[i])
                continue;
            content[i] = foreign.Content[j];
            if (materials)
                material[i] = foreign.Material[j];
            taken++;
        }
        return taken;
    }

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
