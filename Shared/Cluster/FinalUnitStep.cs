namespace ClusterPlugin;

/// <summary>
/// SE-2943: what a Closed node's final pass (GhostGrids.Final) does with a unit it owns. A grant out of the node whose
/// target is lost gives the unit back at a new unit epoch, and the Registry refuses the node's Empty report until a save
/// at that epoch is in (UnitsHoldingEmpty). Before, a final state taken at the old epoch counted as done: the node never
/// reported Empty, was killed at the drain deadline and the stop ended dirty (Models/UnitSaves, GrantLostStuck.cfg).
/// </summary>
internal static class FinalUnitStep
{
    internal enum Action
    {
        /// <summary>Nothing to do: the final state is taken at the epoch the node owns the unit at, or the unit has no
        /// grids here yet (its resume runs, and the pass waits for it).</summary>
        Keep,

        /// <summary>Take the unit's final state: none is taken yet, or the unit's grids are live again.</summary>
        Retake,

        /// <summary>Send the state taken at an older epoch again, at the epoch the node owns the unit at now. No node
        /// simulated the unit since (the grant never committed), so that state is still the unit's state.</summary>
        Resend,
    }

    /// <param name="taken">The unit epoch the final state was taken at, null if none was taken.</param>
    /// <param name="owned">The unit epoch the node owns the unit at.</param>
    /// <param name="liveGrids">How many of the unit's grids are live on the node.</param>
    internal static Action Decide(long? taken, long owned, int liveGrids) =>
        taken == owned ? Action.Keep
        : liveGrids > 0 ? Action.Retake
        : taken != null ? Action.Resend
        : Action.Keep;
}
