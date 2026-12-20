namespace ClusterRegistry;

internal sealed partial class GatewayRegistry
{
    /// <summary>SE-2941: every unit's newest auto-save, for the world export. A save is replaced, never changed, so
    /// the caller decodes the copied references outside the lock.</summary>
    internal UnitSave[] AllUnitSaves()
    {
        lock (_lock)
            return [.. _state.UnitSaves.Values];
    }
}
