using System.Globalization;

namespace ClusterRegistry;

/// <summary>
/// SE-2946: the cluster runs on units alone (Docs/GhostGrids.md, "Units only"); the <c>partitions.enabled</c> switch of
/// SE-2943 is gone. Every partition step a node before SE-2946 might still ask for is refused with an error line that
/// starts with <c>PARTITIONS OFF</c>, and the invariant audit reports a partition row or a node that reports a
/// partition with members as a <c>partitions-off</c> finding. Such nodes read the switch from the handover config,
/// which always answers it false.
/// </summary>
internal sealed partial class GatewayRegistry
{
    // wire: nodes before SE-2946 read this; they run units only while it is false.
    internal const string PartitionsEnabledKey = "partitions.enabled";

    /// <summary>Interim, until the partition code it guards is deleted: the stored switch, on unless set false. Caller
    /// holds _lock.</summary>
    private bool PartitionsOn =>
        !(
            _state.HandoverConfig.TryGetValue(PartitionsEnabledKey, out string? value)
            && bool.TryParse(value, out bool on)
            && !on
        );

    /// <summary>What a node still owns, for the rotation and node control lines: its units. Caller holds _lock.</summary>
    private string OwnedText(string node)
    {
        long epoch = _state.Nodes.TryGetValue(node, out NodeRegistration? row) ? row.Epoch : -1;
        int units = _state.Units.Values.Count(x =>
            !x.Offline && x.Owner.Node == node && x.Owner.Epoch == epoch
        );
        return $"{units} unit(s)";
    }

    private long _partitionsOffErrors;

    /// <summary>How many partition operations were refused or reported with the switch off, since the start.</summary>
    internal long PartitionsOffErrors => Interlocked.Read(ref _partitionsOffErrors);

    private readonly Dictionary<ulong, DateTimeOffset> _partitionsOffSince = [];
    private readonly HashSet<(string Node, ulong Partition)> _partitionsOffReported = [];

    /// <summary>An error line for a partition operation with the switch off. Caller holds _lock.</summary>
    private void PartitionsOffError(string what)
    {
        Interlocked.Increment(ref _partitionsOffErrors);
        Console.Error.WriteLine("PARTITIONS OFF: " + what);
        Emit("partitions.off", "", new Dictionary<string, string> { ["what"] = what });
    }

    /// <summary>Refuses <paramref name="what"/> with the switch off: an error line and a 409. Caller holds _lock.</summary>
    private void RefusePartitionsOff(string what)
    {
        if (PartitionsOn)
            return;
        PartitionsOffError("refused " + what);
        throw new RegistryConflictException($"partitions are gone (SE-2946): {what} refused");
    }

    /// <summary>A heartbeat with the switch off: each partition a node reports with members is an error line, once per
    /// node and partition. Caller holds _lock.</summary>
    private void NotePartitionsReported(string node, long epoch, PartitionVersion[] ownerships)
    {
        if (PartitionsOn)
            return;
        foreach (PartitionVersion owned in ownerships.Where(x => x.Members > 0))
            if (_partitionsOffReported.Add((node, owned.Partition)))
                PartitionsOffError(
                    $"node {node} epoch {epoch} reports partition {owned.Partition} with {owned.Members} member(s)"
                );
    }

    /// <summary>The audit's partitions-off finding: with the switch off any partition row, and any partition a live
    /// node reports with members, is one. Caller holds _lock (AuditInvariants).</summary>
    private void AuditPartitionsOff(DateTimeOffset now)
    {
        HashSet<ulong> found = [];
        if (!PartitionsOn)
        {
            found.UnionWith(_state.Partitions.Keys);
            foreach ((string node, (long epoch, ulong[] partitions)) in _reportedWithMembers)
                if (LiveIncarnation(node, epoch, now))
                    found.UnionWith(partitions);
        }
        Track(
            "partitions-off",
            found,
            _partitionsOffSince,
            TimeSpan.Zero,
            now,
            partition =>
                $"partition {partition} exists in a units-only cluster: it has "
                + (
                    _state.Partitions.TryGetValue(partition, out PartitionOwnership? row)
                        ? $"a row (owner {row.Node ?? "none"}, generation {row.Generation.ToString(CultureInfo.InvariantCulture)})"
                        : "no row"
                )
                + (
                    ReportedHoldersLocked(partition, now) is { Length: > 0 } holders
                        ? "; reported with members by " + string.Join(", ", holders)
                        : ""
                )
        );
    }
}
