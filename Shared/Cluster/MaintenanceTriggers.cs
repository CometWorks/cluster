using System.Collections.Generic;

namespace ClusterPlugin;

/// <summary>
/// Orchestration.md 11.2: the node half of <c>POST /trigger/&lt;task&gt;</c> - run a scheduled maintenance
/// task now so a scenario never has to wait out a cadence.
/// </summary>
/// <remarks>
/// Every entry calls exactly the routine the scheduler calls; there is no test-only variant, which is the
/// contract P1-INF-02 asserts by comparing a scheduled run's event log against a triggered one.
///
/// Runs on the game thread (the caller marshals), which is also the idempotence guarantee: a second
/// trigger cannot interleave with the first.
/// </remarks>
internal static class MaintenanceTriggers
{
    internal static object Run(string task)
    {
        switch (task)
        {
            case "save":
                return GhostGrids.QueueUnitSaves();
            case "compact":
                return new { task, compacted = VoxelJournalService.Instance?.Compact() };
            default:
                throw new KeyNotFoundException("Unknown maintenance task " + task);
        }
    }
}
