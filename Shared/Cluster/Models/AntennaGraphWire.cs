using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace ClusterPlugin;

/// <summary>
/// One broadcaster in the cluster-wide antenna graph. <paramref name="GridEntityId"/> is what lets a node ask
/// "can I reach that grid": the proxy antenna it installs is a standalone entity, so without the source grid
/// recorded there is no way back from a reachable broadcaster to the grid it belongs to.
/// </summary>
// The Laser* fields carry the far side of the cross-node laser handshake (MyLaserAntenna.ClusterLaserPeer):
// the peer's target, state-machine state, power/rotation status, and head position. Zero/false for non-lasers.
public sealed record AntennaGraphEntry(
    string Origin,
    long AntennaEntityId,
    string Builder,
    long GridEntityId = 0,
    bool IsLaser = false,
    long LaserTargetId = 0,
    byte LaserState = 0,
    bool LaserPowered = false,
    bool LaserRotationFinished = false,
    double LaserHeadX = 0,
    double LaserHeadY = 0,
    double LaserHeadZ = 0
);

/// <summary>
/// One antenna-graph message, in either of its two shapes. FULL: <paramref name="Antennas"/> is the
/// whole set (a node's whole local set, or the authority's whole merged set). DELTA: Antennas is null
/// and <paramref name="Upserts"/>/<paramref name="Removed"/> are the entries that changed since the
/// state at <paramref name="Base"/>. Both carry the <paramref name="Revision"/> the message produces
/// and the <see cref="AntennaGraphCodec.Digest"/> of the whole set AFTER it is applied, so a receiver
/// that drifted (a report lost on a link flap, a delta applied to the wrong base) finds out on the
/// spot instead of relaying a wrong graph until the next full message.
/// </summary>
/// <remarks>
/// T-0154 (2026-09-15): before the delta form every node re-sent its whole local set (~1500
/// builders, ~4 MB, from the busiest node) and the authority re-published the whole merge (1992
/// entries, 5.8 MB, to every replica) on every change, i.e. continuously once anything flew:
/// 16 MB/s out of the World Authority through the gateway, and both at 14-15 GB RSS in 50 minutes.
/// A builder string changes only when its antenna moves or is re-configured, so a delta carries the
/// ships in flight (tens of entries) rather than the lattice (thousands).
/// </remarks>
public sealed record AntennaGraphMessage(
    AntennaGraphEntry[] Antennas = null,
    AntennaGraphEntry[] Upserts = null,
    long[] Removed = null,
    long Base = 0,
    long Revision = 0,
    long Digest = 0
)
{
    public bool IsFull => Antennas != null;
}

/// <summary>The FULL shape alone; what <see cref="AntennaGraphCodec.Read"/> returns for callers that only ever want the whole set.</summary>
public sealed record AntennaGraphSnapshot(AntennaGraphEntry[] Antennas);

public static partial class AntennaGraphCodec
{
    /// <summary>
    /// What a receiver accepts. SE-3306: at 4096 antennas a world grew past it, most of them on offline units. Every
    /// node then refused every message and asked for the whole graph again, without end.
    /// </summary>
    public const int MaxAntennas = 16384;

    /// <summary>Characters of one message. Its envelope has to stay below the 64 MB of a global frame.</summary>
    internal const int MaxPayload = 48 * 1024 * 1024;

    /// <summary>One entry's JSON besides its builder, rounded up.</summary>
    private const int EntryOverhead = 768;

    /// <summary>
    /// Leaves out what a full message has no room for, so the authority never publishes a graph its receivers refuse.
    /// The antennas in <paramref name="live"/> stay before the ones of offline units, then the lower ids, so the
    /// choice is the same every time. Returns how many it left out.
    /// </summary>
    internal static int Fit(Dictionary<long, AntennaGraphEntry> antennas, ISet<long> live)
    {
        // The builder is Base64, and JSON writes its '+' as the 6 characters of \u002B.
        static long Size(AntennaGraphEntry entry) =>
            entry.Builder.Length + 5L * entry.Builder.AsSpan().Count('+') + EntryOverhead;
        if (antennas.Count <= MaxAntennas && antennas.Values.Sum(Size) <= MaxPayload)
            return 0;
        int kept = 0;
        long size = 0;
        long[] left = antennas
            .Values.OrderByDescending(x => live.Contains(x.AntennaEntityId))
            .ThenBy(x => x.AntennaEntityId)
            .SkipWhile(x => ++kept <= MaxAntennas && (size += Size(x)) <= MaxPayload)
            .Select(x => x.AntennaEntityId)
            .ToArray();
        foreach (long id in left)
            antennas.Remove(id);
        return left.Length;
    }

    public static string Write(IEnumerable<AntennaGraphEntry> antennas) => WriteFull(antennas, 0);

    /// <summary>The FULL message: every entry, ordered by id, with its revision and digest.</summary>
    public static string WriteFull(IEnumerable<AntennaGraphEntry> antennas, long revision)
    {
        AntennaGraphEntry[] ordered = antennas.OrderBy(x => x.AntennaEntityId).ToArray();
        return JsonSerializer.Serialize(
            new AntennaGraphMessage(ordered, null, null, 0, revision, Digest(ordered))
        );
    }

    /// <summary>
    /// The DELTA message from the state at <paramref name="baseRevision"/> to <paramref name="revision"/>;
    /// <paramref name="digest"/> is of the whole set after the delta, not of the delta.
    /// </summary>
    public static string WriteDelta(
        IEnumerable<AntennaGraphEntry> upserts,
        IEnumerable<long> removed,
        long baseRevision,
        long revision,
        long digest
    ) =>
        JsonSerializer.Serialize(
            new AntennaGraphMessage(
                null,
                upserts.OrderBy(x => x.AntennaEntityId).ToArray(),
                removed.OrderBy(x => x).ToArray(),
                baseRevision,
                revision,
                digest
            )
        );

    public static AntennaGraphSnapshot Read(string payload)
    {
        AntennaGraphMessage message = ReadMessage(payload);
        if (!message.IsFull)
            throw new InvalidOperationException(
                "Invalid antenna graph payload: a full snapshot is required"
            );
        return new AntennaGraphSnapshot(message.Antennas);
    }

    public static AntennaGraphMessage ReadMessage(string payload)
    {
        if (payload == null || payload.Length > MaxPayload)
            throw new InvalidOperationException("Invalid antenna graph payload");
        AntennaGraphMessage message =
            JsonSerializer.Deserialize<AntennaGraphMessage>(payload)
            ?? throw new InvalidOperationException("Invalid antenna graph payload");
        if (message.IsFull)
        {
            if (
                message.Upserts != null
                || message.Removed != null
                || message.Base != 0
                || !ValidEntries(message.Antennas)
            )
                throw new InvalidOperationException("Invalid antenna graph payload");
            return message;
        }
        if (
            message.Upserts == null
            || message.Removed == null
            || message.Removed.Length > MaxAntennas
            || message.Base < 0
            || message.Revision <= message.Base
            || !ValidEntries(message.Upserts)
            || message.Removed.Any(x => x <= 0)
            || message.Removed.Distinct().Count() != message.Removed.Length
            || message.Upserts.Any(x => Array.IndexOf(message.Removed, x.AntennaEntityId) >= 0)
        )
            throw new InvalidOperationException("Invalid antenna graph delta");
        return message;
    }

    private static bool ValidEntries(AntennaGraphEntry[] entries) =>
        entries != null
        && entries.Length <= MaxAntennas
        && !entries.Any(x =>
            x == null
            || x.AntennaEntityId <= 0
            || x.Origin == null
            || x.Origin.Length > 128
            || string.IsNullOrEmpty(x.Builder)
            || x.Builder.Length > 1024 * 1024
        )
        && entries.Select(x => x.AntennaEntityId).Distinct().Count() == entries.Length;

    /// <summary>
    /// The set after <paramref name="delta"/> is applied to <paramref name="current"/>: upserts replace or
    /// add by antenna id, removals of unknown ids are no-ops. Returned ordered by id. Throws when the
    /// result's digest is not the one the sender computed, which is the "wrong base" signal: the caller
    /// then re-synchronises from a full message rather than relaying a graph nobody else has.
    /// </summary>
    public static AntennaGraphEntry[] ApplyDelta(
        IEnumerable<AntennaGraphEntry> current,
        AntennaGraphMessage delta,
        Func<AntennaGraphEntry, AntennaGraphEntry> map = null
    )
    {
        if (delta == null || delta.IsFull)
            throw new ArgumentException("A delta is required", nameof(delta));
        var state = current.ToDictionary(x => x.AntennaEntityId);
        foreach (long removed in delta.Removed)
            state.Remove(removed);
        foreach (AntennaGraphEntry entry in delta.Upserts)
            state[entry.AntennaEntityId] = map == null ? entry : map(entry);
        if (state.Count > MaxAntennas)
            throw new InvalidOperationException("Antenna graph delta exceeds the entry cap");
        AntennaGraphEntry[] result = state.Values.OrderBy(x => x.AntennaEntityId).ToArray();
        long digest = Digest(result);
        if (digest != delta.Digest)
            throw new InvalidOperationException(
                "Antenna graph delta digest mismatch: base="
                    + delta.Base
                    + " revision="
                    + delta.Revision
                    + " expected="
                    + delta.Digest
                    + " got="
                    + digest
            );
        return result;
    }

    /// <summary>
    /// Order-independent digest of a set: the unchecked sum of the per-entry hashes, so a sender can keep
    /// it incrementally and a receiver can recompute it from the set alone. Stable across processes
    /// (FNV-1a, never string.GetHashCode) and independent of <see cref="AntennaGraphEntry.Origin"/>,
    /// which the authority overwrites with the reporting node's id on the way through.
    /// </summary>
    public static long Digest(IEnumerable<AntennaGraphEntry> entries)
    {
        long sum = 0;
        foreach (AntennaGraphEntry entry in entries)
            sum = unchecked(sum + (long)EntryDigests.GetValue(entry, static x => EntryDigest(x)));
        return sum;
    }

    /// <summary>
    /// SE-3306: an entry never changes, so it is hashed once. Every change of the graph hashed the text of every antenna
    /// again on each node's game thread, 9 ms at 4300 antennas.
    /// </summary>
    private static readonly ConditionalWeakTable<AntennaGraphEntry, object> EntryDigests = new();

    public static long EntryDigest(AntennaGraphEntry entry)
    {
        const ulong Prime = 1099511628211UL;
        ulong hash = 14695981039346656037UL;
        void Mix(ulong value)
        {
            for (int shift = 0; shift < 64; shift += 8)
                hash = unchecked((hash ^ ((value >> shift) & 0xFF)) * Prime);
        }
        Mix((ulong)entry.AntennaEntityId);
        Mix((ulong)entry.GridEntityId);
        Mix(entry.IsLaser ? 1UL : 0UL);
        Mix((ulong)entry.LaserTargetId);
        Mix(entry.LaserState);
        Mix((entry.LaserPowered ? 1UL : 0UL) | (entry.LaserRotationFinished ? 2UL : 0UL));
        Mix((ulong)BitConverter.DoubleToInt64Bits(entry.LaserHeadX));
        Mix((ulong)BitConverter.DoubleToInt64Bits(entry.LaserHeadY));
        Mix((ulong)BitConverter.DoubleToInt64Bits(entry.LaserHeadZ));
        foreach (char character in entry.Builder)
            hash = unchecked((hash ^ character) * Prime);
        return unchecked((long)hash);
    }
}
