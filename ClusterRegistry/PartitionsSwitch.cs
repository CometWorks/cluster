using System.Globalization;

namespace ClusterRegistry;

/// <summary>
/// SE-2943: <c>partitions.enabled</c> false runs the world on units alone (Docs/GhostGrids.md, "Units only"). The
/// Registry then refuses every partition claim, id allocation, save registration, handover and offline partition, with
/// an error line that starts with <c>PARTITIONS OFF</c>; the invariant audit reports a partition row or a node that
/// reports a partition with members as a <c>partitions-off</c> finding; and the Gateway runs its unit loop instead of
/// the partition balancer (DirectGateway.UnitControl.cs). On (the default) changes nothing. SE-2946 deletes the
/// partition code and this switch.
/// </summary>
internal sealed partial class GatewayRegistry
{
    internal const string PartitionsEnabledKey = "partitions.enabled";

    /// <summary>The switch as the handover config has it; a key that is not set or not a boolean is on. Caller holds _lock.</summary>
    private bool PartitionsOn =>
        !(
            _state.HandoverConfig.TryGetValue(PartitionsEnabledKey, out string? value)
            && bool.TryParse(value, out bool on)
            && !on
        );

    internal bool PartitionsEnabled()
    {
        lock (_lock)
            return PartitionsOn;
    }

    /// <summary>
    /// What a node still owns, for the rotation and node control lines: its partitions, or with the switch off its
    /// units. Caller holds _lock.
    /// </summary>
    private string OwnedText(string node)
    {
        if (PartitionsOn)
            return $"{OwnedPartitions(node)} partition(s)";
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
        throw new RegistryConflictException(
            $"partitions are off ({PartitionsEnabledKey}=false): {what} refused"
        );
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
                $"{PartitionsEnabledKey} is false but partition {partition} has "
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
