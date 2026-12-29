using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClusterRegistry;

/// <summary>What the cleanup found, and what it removed or would remove. Sizes are characters of the Registry's
/// store.</summary>
internal sealed record OfflineNpcCleanup(
    [property: JsonPropertyName("limit")] int Limit,
    // The offline units with a grid of a MES spawn that an NPC still owns: what the limit counts.
    [property: JsonPropertyName("units")] int Units,
    [property: JsonPropertyName("encounters")] int Encounters,
    [property: JsonPropertyName("removable")] int Removable,
    [property: JsonPropertyName("kept")] SortedDictionary<string, int> Kept,
    // Offline units with NPC grids that no node has read for the facts yet. Not counted and not removed.
    [property: JsonPropertyName("unknown")] int Unknown,
    // Offline units with NPC grids and no MES record. Not counted and not removed.
    [property: JsonPropertyName("otherNpc")] int OtherNpc,
    [property: JsonPropertyName("size")] OfflineNpcSize Size,
    [property: JsonPropertyName("removal")] OfflineNpcSize Removal
);

/// <summary>Units with their saves, antennas and ledgers (the antennas' part included).</summary>
internal sealed record OfflineNpcSize(
    [property: JsonPropertyName("units")] int Units,
    [property: JsonPropertyName("grids")] int Grids,
    [property: JsonPropertyName("saveChars")] long SaveChars,
    [property: JsonPropertyName("antennas")] int Antennas,
    [property: JsonPropertyName("ledgerChars")] long LedgerChars
);

internal sealed partial class GatewayRegistry
{
    /// <summary>
    /// SE-2130: offline MES encounters pile up, because the nodes' NPC cleanup only sees grids a node simulates. While
    /// <paramref name="limit"/> or more encounter units are offline, encounters picked at random go until fewer are
    /// left, at most <paramref name="max"/> units per call (one encounter of more units still goes whole).
    ///
    /// The Registry decides alone and under its lock, so a unit that a node loads at the same moment is either gone
    /// before the load or online before the pick. Nothing is remembered between two calls: after a restart the next one
    /// counts again.
    ///
    /// A unit stays unless everything about it is known and speaks for its removal: see <see cref="StayReason"/>. An
    /// encounter goes with all its units or not at all. The save of a removed unit is kept for
    /// <c>unit.endedSaveKeepHours</c> and POST /registry/units/restore brings it back.
    /// </summary>
    /// <param name="remove">False for a dry run.</param>
    /// <param name="held">Units placement holds or was just asked for.</param>
    internal OfflineNpcCleanup CleanOfflineNpc(
        int limit,
        int max,
        bool remove,
        double restJoin,
        Func<long, bool> held,
        Random random
    )
    {
        lock (_lock)
        {
            var kept = new SortedDictionary<string, int>(StringComparer.Ordinal);
            int unknown = 0,
                other = 0;
            var spawns = new List<(long Unit, bool Offline, string Spawn)>();
            foreach (UnitLedger ledger in _state.UnitLedgers.Values)
            {
                if (
                    !_state.Units.TryGetValue(ledger.Unit, out UnitRow? row)
                    || ledger.Npc?.Any(grid => grid.IsNpc) != true
                )
                    continue;
                string?[] own =
                [
                    .. ledger.Npc.Where(grid => grid.IsNpc).Select(grid => SpawnOf(row.Unit, grid)),
                ];
                spawns.AddRange(
                    own.Where(spawn => !string.IsNullOrEmpty(spawn))
                        .Select(spawn => (row.Unit, row.Offline, spawn!))
                );
                if (!row.Offline || own.Any(spawn => !string.IsNullOrEmpty(spawn)))
                    continue;
                if (own.Contains(null))
                    unknown++;
                else
                    other++;
            }
            int[] numbers = NpcEncounters.Number([.. spawns.Select(x => x.Spawn)]);
            ILookup<int, long> unitsOf = spawns
                .Zip(numbers)
                .ToLookup(x => x.Second, x => x.First.Unit);
            ILookup<long, int> encountersOf = spawns
                .Zip(numbers)
                .ToLookup(x => x.First.Unit, x => x.Second);
            long[] units = [.. spawns.Where(x => x.Offline).Select(x => x.Unit).Distinct()];

            HashSet<long> aboard =
            [
                .. _state.CharacterUnits.Values.Select(x => x.Carrier),
                LobbyUnit(),
            ];
            var stay = new Dictionary<long, string>();
            foreach (long unit in units)
                if (StayReason(unit, aboard, held) is { } reason)
                    stay[unit] = reason;
            // What goes together or not at all: the units of one encounter, and units that rest on each other, since the
            // upper one would fall when it loads.
            ILookup<long, long> rests = UnitRestPlacement
                .Pairs(
                    _state
                        .Units.Values.Select(UnitRestPlacement.OfflineBody)
                        .OfType<UnitRestPlacement.Body>(),
                    restJoin
                )
                .SelectMany(pair =>
                    new[]
                    {
                        (A: pair.Mover.Unit, B: pair.Keeper.Unit),
                        (A: pair.Keeper.Unit, B: pair.Mover.Unit),
                    }
                )
                .ToLookup(x => x.A, x => x.B);
            HashSet<long> free = [.. units.Where(unit => !stay.ContainsKey(unit))];
            var groups = new List<long[]>();
            var seen = new HashSet<long>();
            foreach (long first in units)
            {
                if (!seen.Add(first))
                    continue;
                var group = new List<long> { first };
                for (int i = 0; i < group.Count; i++)
                    foreach (
                        long tied in encountersOf[group[i]]
                            .SelectMany(encounter => unitsOf[encounter])
                            .Concat(rests[group[i]])
                    )
                        if (seen.Add(tied))
                            group.Add(tied);
                if (group.All(free.Contains))
                    groups.Add([.. group]);
                else
                    foreach (long unit in group.Where(free.Contains))
                        stay[unit] = group.Any(x => !_state.Units[x].Offline)
                            ? "part of an online encounter"
                            : "tied to a unit that stays";
            }
            foreach (string reason in stay.Values)
                kept[reason] = kept.GetValueOrDefault(reason) + 1;

            var picked = new List<long>();
            int excess = limit > 0 ? units.Length - limit + 1 : 0;
            long[][] order = [.. groups];
            random.Shuffle(order);
            foreach (long[] group in order)
            {
                if (picked.Count >= excess)
                    break;
                if (remove && picked.Count > 0 && picked.Count + group.Length > max)
                    break;
                picked.AddRange(group);
            }
            var result = new OfflineNpcCleanup(
                limit,
                units.Length,
                units.SelectMany(unit => encountersOf[unit]).Distinct().Count(),
                units.Length - stay.Count,
                kept,
                unknown,
                other,
                SizeOf(units),
                SizeOf(picked)
            );
            if (!remove)
                return result;
            int saves = _state.UnitSavesKept.Count;
            DropOldKeptSaves();
            if (picked.Count == 0 && saves == _state.UnitSavesKept.Count)
                return result;
            foreach (long unit in picked)
            {
                UnitRow row = _state.Units[unit];
                KeepSave(row, "the offline NPC cleanup");
                EndUnit(row, "removed by the offline NPC cleanup (npc.offlineMax)");
                _state.UnitLedgers.Remove(unit);
                _state.UnitGridRows.Remove(unit);
            }
            // Not flushed here: a crash before the next write brings the units back, and the next call counts them.
            Persist();
            return result;
        }
    }

    /// <summary>Why the offline encounter unit stays, null when it may go. Under the lock.</summary>
    private string? StayReason(long unit, HashSet<long> aboard, Func<long, bool> held)
    {
        UnitLedger ledger = _state.UnitLedgers[unit];
        if (!_state.UnitSaves.TryGetValue(unit, out UnitSave? save))
            return "no save";
        // The node that parked it holds its copy until it has the answer to its offer. A unit without a row gets none.
        if (_state.Units[unit].Tell.Any(tell => !UnitNodeLost(tell.To)))
            return "just unloaded";
        if (CurrentGridRows(unit)?.Npc is not { } facts)
            return "not read yet";
        if (facts.Stay != "")
            return facts.Stay;
        if (ledger.Npc!.Any(grid => grid.Kind != "npc"))
            return ledger.Npc!.Any(grid => grid.Kind == "unowned")
                ? "ownerless grid aboard"
                : "kept faction or station";
        if (ledger.Encounters is { Count: > 0 })
            return "global encounter";
        if (
            aboard.Contains(unit)
            || save.Bodies is { Length: > 0 }
            || _state.UnitRiders.TryGetValue(unit, out double[][]? riders) && riders.Length > 0
        )
            return "body or bag aboard";
        return held(unit) ? "asked for" : null;
    }

    private OfflineNpcSize SizeOf(IReadOnlyCollection<long> units)
    {
        int grids = 0,
            antennas = 0;
        long saves = 0,
            ledgers = 0;
        foreach (long unit in units)
        {
            if (_state.UnitSaves.TryGetValue(unit, out UnitSave? save))
            {
                grids += save.Grids;
                saves += save.Body.Length + (save.Profiles?.Length ?? 0);
            }
            UnitLedger ledger = _state.UnitLedgers[unit];
            ledgers +=
                (ledger.Usage?.Length ?? 0)
                + (ledger.SafeZones?.Length ?? 0)
                + (ledger.Antennas?.Length ?? 0);
            if (ledger.Antennas is { Length: > 2 } json)
                using (JsonDocument list = JsonDocument.Parse(json))
                    antennas += list.RootElement.GetArrayLength();
        }
        return new(units.Count, grids, saves, antennas, ledgers);
    }
}

internal sealed partial class DirectGateway
{
    private DateTime _offlineNpcNext;

    private OfflineNpcCleanup CleanOfflineNpc(int limit, int max, bool remove, DateTime now) =>
        _registry!.CleanOfflineNpc(
            limit,
            max,
            remove,
            HandoverSetting("unit.restJoinMeters", 1),
            unit =>
                _unitPins.ContainsKey(unit)
                || _unitSummons.TryGetValue(unit, out var summons) && summons.Until > now,
            Random.Shared
        );

    /// <summary>SE-2130, from the unit loop, so never in a maintenance: the next few offline encounters go while
    /// there are <c>npc.offlineMax</c> or more (0 = off).</summary>
    private void OfflineNpcPass(DateTime now)
    {
        int limit = (int)HandoverSetting("npc.offlineMax", 0);
        if (limit <= 0 || now < _offlineNpcNext)
            return;
        _offlineNpcNext = now.AddSeconds(
            Math.Max(1, HandoverSetting("npc.offlineCleanupSeconds", 10))
        );
        OfflineNpcCleanup done = CleanOfflineNpc(
            limit,
            (int)Math.Max(1, HandoverSetting("npc.offlineCleanupBatch", 10)),
            remove: true,
            now
        );
        if (done.Removal.Units > 0)
            Console.WriteLine(
                $"Offline NPC cleanup: {done.Removal.Units} units removed ({done.Removal.Grids} grids), "
                    + $"{done.Units - done.Removal.Units} offline encounter units left, limit {limit}; kept: "
                    + string.Join(", ", done.Kept.Select(x => $"{x.Key} {x.Value}"))
            );
    }

    /// <summary>SE-2130: GET /registry/npc-offline-cleanup?limit= : what the cleanup would do at that limit
    /// (<c>npc.offlineMax</c> without one). Changes nothing.</summary>
    private void HandleOfflineNpcCleanup(HttpListenerContext context)
    {
        int limit = int.TryParse(context.Request.QueryString["limit"], out int asked)
            ? asked
            : (int)HandoverSetting("npc.offlineMax", 0);
        WriteJson(
            context,
            200,
            CleanOfflineNpc(limit, int.MaxValue, remove: false, DateTime.UtcNow)
        );
    }
}
