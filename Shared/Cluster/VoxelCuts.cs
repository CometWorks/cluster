using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// The ranges written on this node, its own edits and the ones of other nodes it applied: what the target of a flip may
/// lack near a unit (<see cref="VoxelJournalService.CutsNear"/>). Any thread: the sync loop answers what the game thread
/// adds.
/// </summary>
internal sealed class VoxelCuts
{
    /// <summary>Answered cuts kept apart per storage. Older ones become one, whose box spans them all.</summary>
    internal const int MaxAnswered = 256;

    private sealed class Cut
    {
        public Guid Operation;
        public Vector3I Min;
        public Vector3I Max;

        /// <summary>0 while the World Authority has not answered, -1 when it refused the edit.</summary>
        public long Sequence;
        public long AddedMs = Environment.TickCount64;
    }

    /// <summary>Per storage, oldest first.</summary>
    private readonly Dictionary<string, List<Cut>> m_cuts = new(StringComparer.Ordinal);

    /// <summary>A range written here; <paramref name="sequence"/> 0 for an edit of this node on its way to the World
    /// Authority.</summary>
    internal void Add(VoxelJournalCodec.Entry entry, long sequence)
    {
        lock (m_cuts)
        {
            if (!m_cuts.TryGetValue(entry.StorageName, out List<Cut> cuts))
                m_cuts[entry.StorageName] = cuts = new List<Cut>();
            cuts.Add(
                new Cut
                {
                    Operation = entry.OperationId,
                    Min = entry.Min,
                    Max = entry.Max,
                    Sequence = sequence,
                }
            );
            if (cuts.Count <= MaxAnswered)
                return;
            Cut[] answered = cuts.Where(cut => cut.Sequence != 0).Take(2).ToArray();
            if (answered.Length < 2)
                return;
            // A new object: a flip that found one of the two keeps what it found.
            cuts[cuts.IndexOf(answered[0])] = new Cut
            {
                Min = Vector3I.Min(answered[0].Min, answered[1].Min),
                Max = Vector3I.Max(answered[0].Max, answered[1].Max),
                Sequence = Math.Max(answered[0].Sequence, answered[1].Sequence),
            };
            cuts.Remove(answered[1]);
        }
    }

    /// <summary>This node has an asteroid from a base that holds every edit up to this sequence, somewhere in it.</summary>
    internal void AddBase(string storage, long sequence)
    {
        lock (m_cuts)
        {
            if (!m_cuts.TryGetValue(storage, out List<Cut> cuts))
                m_cuts[storage] = cuts = new List<Cut>();
            cuts.Add(new Cut { Max = Vector3I.MaxValue, Sequence = sequence });
        }
    }

    /// <summary>The World Authority answered this node's edit: with its sequence, or -1 when it never takes it.</summary>
    internal void Answer(VoxelJournalCodec.Entry entry, long sequence)
    {
        lock (m_cuts)
            if (
                m_cuts.TryGetValue(entry.StorageName, out List<Cut> cuts)
                && cuts.Find(cut => cut.Operation == entry.OperationId) is { } own
            )
                own.Sequence = sequence;
    }

    /// <summary>The storages with a cut.</summary>
    internal string[] Storages()
    {
        lock (m_cuts)
            return m_cuts.Keys.ToArray();
    }

    /// <summary>The cuts that meet these voxel boxes per storage, or null when none does.</summary>
    internal Near Meeting(IReadOnlyDictionary<string, BoundingBoxI[]> boxes)
    {
        List<(string, Cut)> found = new();
        lock (m_cuts)
            foreach ((string storage, BoundingBoxI[] reach) in boxes)
                if (m_cuts.TryGetValue(storage, out List<Cut> cuts))
                    found.AddRange(
                        cuts.Where(cut => reach.Any(box => Overlap(box, cut.Min, cut.Max)))
                            .Select(cut => (storage, cut))
                    );
        return found.Count == 0 ? null : new Near(this, found);
    }

    internal static Dictionary<string, long> Read(string position) =>
        JsonSerializer.Deserialize<Dictionary<string, long>>(position);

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
        /// <summary>The cuts could not be read or published: no target can confirm them.</summary>
        internal static readonly Near Unknown = new(new VoxelCuts(), null);

        private readonly VoxelCuts m_owner;
        private readonly List<(string Storage, Cut Cut)> m_found;

        // The type of a cut is private to the ledger.
        internal Near(VoxelCuts owner, object found) =>
            (m_owner, m_found) = (owner, (List<(string, Cut)>)found);

        internal int Count => m_found?.Count ?? 0;

        /// <summary>The position these cuts reach in the journal, {storage: sequence} as JSON; null while the World
        /// Authority has not answered every cut. An empty one when it refused them all.</summary>
        internal string Position()
        {
            lock (m_owner.m_cuts)
                return m_found == null || m_found.Any(found => found.Cut.Sequence == 0)
                    ? null
                    : JsonSerializer.Serialize(
                        m_found
                            .Where(found => found.Cut.Sequence > 0)
                            .GroupBy(found => found.Storage)
                            .ToDictionary(
                                cuts => cuts.Key,
                                cuts => cuts.Max(found => found.Cut.Sequence)
                            )
                    );
        }

        /// <summary>When the oldest cut the World Authority has not answered was made (tick count), null when it answered
        /// them all.</summary>
        internal long? UnansweredSince
        {
            get
            {
                lock (m_owner.m_cuts)
                    return m_found
                        ?.Where(found => found.Cut.Sequence == 0)
                        .Min(found => (long?)found.Cut.AddedMs);
            }
        }

        /// <summary>Every cut is within a position the target confirmed.</summary>
        internal bool Within(string confirmed)
        {
            if (confirmed == null || Position() is not { } position)
                return false;
            Dictionary<string, long> there = Read(confirmed);
            return Read(position)
                .All(pair =>
                    there.TryGetValue(pair.Key, out long sequence) && sequence >= pair.Value
                );
        }
    }
}
