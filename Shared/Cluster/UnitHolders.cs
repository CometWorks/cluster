using System.Collections.Generic;
using System.Linq;

namespace ClusterPlugin;

/// <summary>
/// SE-2941: the cleaners (wreckage, bot ships, unvisited NPC grids, drop containers) act only on what this node holds
/// wholly: a group all in one partition the node owns. A unit's grids are in no partition, so they never qualified, and
/// no node removed a wreck, an idle bot ship or an expired drop that was a unit. Here a grid of a unit this node
/// simulates gets a holder key of its own, the unit id with the top bit set (partition ids are small counters, entity
/// ids positive), so the cleaners' "one holder, owned here" rules apply to units unchanged. A unit in a flip, parked or
/// stopped is not simulated here and has no key: its owner of the moment acts on it. The cleaners close the grids; the
/// unit's own bookkeeping of grids that close is the unit service's.
/// </summary>
internal static class UnitHolders
{
    private const ulong UnitBit = 1UL << 63;

    /// <summary>Game thread: the grid is a copy of a grid another node simulates (a ghost, a shadow, a unit stopped or
    /// parked here).</summary>
    internal static bool IsCopy(Sandbox.Game.Entities.MyCubeGrid grid)
    {
        if (grid == null)
            return false;
        if (GhostGrids.IsGhost(grid))
            return true;
        long unit = UnitService.UnitOf(grid.EntityId);
        return unit != 0 && UnitService.StateOf(unit).Role != UnitNodeState.Sim;
    }

    internal static bool IsUnit(ulong holder) => (holder & UnitBit) != 0;

    internal static long UnitOf(ulong holder) => IsUnit(holder) ? (long)(holder & ~UnitBit) : 0;

    /// <summary>For a log line: "unit ID" or "partition ID".</summary>
    internal static string Label(ulong holder) =>
        IsUnit(holder) ? "unit " + UnitOf(holder) : "partition " + holder;

    /// <summary>Game thread: <paramref name="holders"/> (grid to partition) with those of <paramref name="grids"/> (every
    /// grid when null) that belong to a unit this node simulates and isn't flipping.</summary>
    internal static Dictionary<long, ulong> With(
        Dictionary<long, ulong> holders,
        IEnumerable<long> grids = null
    )
    {
        if (!UnitService.HasUnits)
            return holders;
        HashSet<long> simulated = UnitService
            .Owned()
            .Select(x => x.Unit)
            .Where(unit => UnitService.FlipOf(unit).Grant == 0)
            .ToHashSet();
        if (simulated.Count == 0)
            return holders;
        foreach (
            long grid in grids
                ?? Sandbox
                    .Game.Entities.MyEntities.GetEntities()
                    .OfType<Sandbox.Game.Entities.MyCubeGrid>()
                    .Select(x => x.EntityId)
        )
            if (
                !holders.ContainsKey(grid)
                && UnitService.UnitOf(grid) is var unit and not 0
                && simulated.Contains(unit)
            )
                holders[grid] = (ulong)unit | UnitBit;
        return holders;
    }

    /// <summary>The node may act on what <paramref name="holder"/> holds: a unit it simulates (only those get a key), or
    /// a partition it owns.</summary>
    internal static bool Owns(PartitionPersistence persistence, ulong holder) =>
        holder != 0 && (IsUnit(holder) || persistence.OwnsPartition(holder));
}
