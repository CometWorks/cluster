namespace ClusterRegistry;

internal sealed partial class GatewayRegistry
{
    /// <summary>SE-2941: every unit's newest auto-save at one moment, for the world export. The caller decodes them
    /// outside the lock. SE-3427: the stored bodies come one at a time from a snapshot of the store taken under the lock,
    /// so a merge or a split meanwhile puts no grid into two saves.</summary>
    internal IEnumerable<UnitSave> AllUnitSaves()
    {
        UnitSave[] saves;
        StoredSaves snapshot;
        lock (_lock)
        {
            saves = [.. _state.UnitSaves.Values];
            snapshot = _store.SnapshotSaves();
        }
        using (snapshot)
            foreach (UnitSave save in saves)
                yield return save.TryLoaded(snapshot)
                    ?? throw new InvalidDataException(
                        $"The registry store doesn't hold the save of unit {save.Unit} at stamp {save.Stamp}"
                    );
    }
}
