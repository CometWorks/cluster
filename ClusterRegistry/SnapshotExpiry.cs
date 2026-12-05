namespace ClusterRegistry;

/// <summary>
/// SE-2054 (SE-2008): registry snapshots expire. Every Quasar online backup records a save-all snapshot, and
/// PlanRetention keeps every save a snapshot names, so before this each backup pinned its saves for good: live had
/// 195 snapshots, and saves only they held were about 86,000 of the runtime's files. A Quasar restore brings back
/// the registry copy taken with its backup, which holds that backup's own snapshot, so the live registry needs only
/// the recent ones.
/// </summary>
internal sealed partial class GatewayRegistry
{
    /// <summary>How many of the newest snapshots retention keeps, whatever their kind.</summary>
    internal const int SnapshotKeep = 4;

    /// <summary>
    /// PlanRetention, under _lock, before it collects what snapshots need: drops every snapshot but the
    /// <see cref="SnapshotKeep"/> newest, the newest of each kind (the last clean shutdown, the conversion) and the
    /// newest one without dirty entries (the recovery point). Returns how many went.
    /// </summary>
    private int ExpireSnapshots()
    {
        List<SnapshotRegistration> snapshots = _state.Snapshots;
        if (snapshots.Count <= SnapshotKeep)
            return 0;
        HashSet<SnapshotRegistration> keep =
        [
            .. snapshots.OrderByDescending(x => x.ClusterTime).Take(SnapshotKeep),
            .. snapshots.GroupBy(x => x.Kind).Select(x => x.MaxBy(y => y.ClusterTime)!),
        ];
        if (snapshots.Where(x => x.Dirty.Length == 0).MaxBy(x => x.ClusterTime) is { } clean)
            keep.Add(clean);
        int removed = snapshots.RemoveAll(x => !keep.Contains(x));
        if (removed != 0)
            Console.WriteLine(
                $"registry: retention: {removed} old snapshot(s) expired, {snapshots.Count} kept"
            );
        return removed;
    }
}
