namespace ClusterRegistry;

/// <summary>
/// SE-2941: the NPC census rows of the units. A unit's grids are in no partition, so neither a partition report nor an
/// offline partition carries them. The unit's owner sends them with the unit's ledger (UnitLedgers.cs), the Registry keeps
/// the last one, and the census counts them as online while the unit is loaded and as offline, as they were at the
/// unload, while it isn't.
/// </summary>
internal sealed partial class GatewayRegistry
{
    internal (NpcGrid[] Grids, Dictionary<long, long> Encounters) UnitNpcCensus()
    {
        var grids = new List<NpcGrid>();
        var encounters = new Dictionary<long, long>();
        var spawns = new List<string?>();
        lock (_lock)
            foreach (UnitLedger ledger in _state.UnitLedgers.Values)
            {
                if (!_state.Units.TryGetValue(ledger.Unit, out UnitRow? row))
                    continue;
                foreach (NpcGrid grid in ledger.Npc ?? [])
                {
                    grids.Add(grid with { Offline = row.Offline, Spawn = null });
                    // A kept grid of an unknown spawn is a station rather than an encounter.
                    string? spawn = SpawnOf(row.Unit, grid);
                    // An emptied record names no spawn, so it takes no place in a cube either.
                    spawns.Add(
                        spawn == null && grid.Kind is "keep" or "unowned"
                        || spawn == NpcEncounters.Emptied
                            ? ""
                            : spawn
                    );
                }
                foreach ((long id, long deadline) in ledger.Encounters ?? [])
                    DirectGateway.MergeEncounter(encounters, id, deadline);
            }
        int[] numbers = NpcEncounters.Number(spawns);
        return (
            [
                .. grids
                    .Select((grid, index) => grid with { Encounter = numbers[index] })
                    .OrderBy(x => x.Id),
            ],
            encounters
        );
    }
}
