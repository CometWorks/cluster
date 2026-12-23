using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// The ranges written on this node a short while ago, its own edits and the ones of other nodes it applied: what the
/// target of a flip may lack near a unit (<see cref="VoxelJournalService.CutsNear"/>). Any thread: the sync loop answers
/// what the game thread adds.
/// </summary>
internal sealed class VoxelCuts
{
    /// <summary>A cut the World Authority answered longer ago than this is taken to be on every node.</summary>
    internal const int KeptMs = 10_000;

    /// <summary>Answered cuts kept per storage; unanswered ones are always kept.</summary>
    internal const int MaxAnswered = 256;

    private sealed class Cut
    {
        public Guid Operation;
        public Vector3I Min;
        public Vector3I Max;

        /// <summary>0 while the World Authority has not answered, -1 when it refused the edit.</summary>
        public long Sequence;
        public long AnsweredMs;

        public bool Recent(long nowMs) => Sequence == 0 || nowMs - AnsweredMs <= KeptMs;
    }

    /// <summary>Per storage, oldest first.</summary>
    private readonly Dictionary<string, List<Cut>> m_cuts = new(StringComparer.Ordinal);

    /// <summary>A range written here; <paramref name="sequence"/> 0 for an edit of this node on its way to the World
    /// Authority.</summary>
    internal void Add(VoxelJournalCodec.Entry entry, long sequence, long nowMs)
    {
        lock (m_cuts)
        {
            if (!m_cuts.TryGetValue(entry.StorageName, out List<Cut> cuts))
                m_cuts[entry.StorageName] = cuts = new List<Cut>();
            int spare = cuts.Count(cut => cut.Sequence != 0) - MaxAnswered;
            cuts.RemoveAll(cut => cut.Sequence != 0 && (spare-- > 0 || !cut.Recent(nowMs)));
            cuts.Add(
                new Cut
                {
                    Operation = entry.OperationId,
                    Min = entry.Min,
                    Max = entry.Max,
                    Sequence = sequence,
                    AnsweredMs = nowMs,
                }
            );
        }
    }

    /// <summary>The World Authority answered this node's edit: with its sequence, or -1 when it never takes it.</summary>
    internal void Answer(VoxelJournalCodec.Entry entry, long sequence, long nowMs)
    {
        lock (m_cuts)
            if (
                m_cuts.TryGetValue(entry.StorageName, out List<Cut> cuts)
                && cuts.Find(cut => cut.Operation == entry.OperationId) is { } own
            )
            {
                own.Sequence = sequence;
                own.AnsweredMs = nowMs;
            }
    }

    /// <summary>The storages with a recent cut.</summary>
    internal string[] Storages(long nowMs)
    {
        lock (m_cuts)
            return m_cuts
                .Where(pair => pair.Value.Any(cut => cut.Recent(nowMs)))
                .Select(pair => pair.Key)
                .ToArray();
    }

    /// <summary>The recent cuts that meet these voxel boxes per storage, or null when none does.</summary>
    internal Near Meeting(IReadOnlyDictionary<string, BoundingBoxI[]> boxes, long nowMs)
    {
        List<(string, Cut)> found = new();
        lock (m_cuts)
            foreach ((string storage, BoundingBoxI[] reach) in boxes)
                if (m_cuts.TryGetValue(storage, out List<Cut> cuts))
                    found.AddRange(
                        cuts.Where(cut =>
                                cut.Recent(nowMs)
                                && reach.Any(box => Overlap(box, cut.Min, cut.Max))
                            )
                            .Select(cut => (storage, cut))
                    );
        return found.Count == 0 ? null : new Near(this, found);
    }

    internal static bool Overlap(BoundingBoxI box, Vector3I min, Vector3I max) =>
        box.Min.X <= max.X
        && box.Max.X >= min.X
        && box.Min.Y <= max.Y
        && box.Max.Y >= min.Y
        && box.Min.Z <= max.Z
        && box.Max.Z >= min.Z;

    /// <summary>The cuts found near one unit.</summary>
    internal sealed class Near
    {
        private readonly VoxelCuts m_owner;
        private readonly List<(string Storage, Cut Cut)> m_found;

        // The type of a cut is private to the ledger.
        internal Near(VoxelCuts owner, object found) =>
            (m_owner, m_found) = (owner, (List<(string, Cut)>)found);

        internal int Count => m_found.Count;

        /// <summary>What the target has to have applied, {storage: sequence} as JSON; null while the World Authority has
        /// not answered every cut.</summary>
        internal string Sequences()
        {
            lock (m_owner.m_cuts)
                return m_found.Any(found => found.Cut.Sequence == 0)
                    ? null
                    : JsonSerializer.Serialize(
                        m_found
                            .GroupBy(found => found.Storage)
                            .ToDictionary(
                                cuts => cuts.Key,
                                cuts => cuts.Max(found => found.Cut.Sequence)
                            )
                    );
        }
    }
}
