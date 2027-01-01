using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClusterRegistry;

/// <summary>What the cleanup found, and what it removed or would remove. Sizes are characters of the Registry's
/// store. The parts that only describe (the splits and Size) are null outside a dry run, and a removal pass below the
/// limit counts without looking for reasons to stay.</summary>
internal sealed record OfflineNpcCleanup(
    [property: JsonPropertyName("limit")] int Limit,
    // The offline units with a grid of a MES spawn that an NPC still owns, and those with an emptied MES record: what
    // the limit counts. Those that must stay count too, except live global encounters.
    [property: JsonPropertyName("units")] int Units,
    [property: JsonPropertyName("encounters")] int Encounters,
    [property: JsonPropertyName("removable")] int Removable,
    [property: JsonPropertyName("kept")] SortedDictionary<string, int> Kept,
    // Those of Units whose MES records all are emptied: a count, and the same split as Other.
    [property: JsonPropertyName("emptied")] int Emptied,
    [property: JsonPropertyName("emptiedSplit")] OfflineNpcOther? EmptiedSplit,
    // Offline units of live global encounters, with a MES record or not. Not counted anywhere else and not removed.
    [property: JsonPropertyName("globalEncounters")] int GlobalEncounters,
    // Offline units with NPC grids that no node has read for the facts yet. Not counted and not removed.
    [property: JsonPropertyName("unknown")] int Unknown,
    // Offline units with NPC grids and no MES record. Not counted and not removed.
    [property: JsonPropertyName("otherNpc")] int OtherNpc,
    // The same units in detail, to decide whether they should go too.
    [property: JsonPropertyName("other")] OfflineNpcOther? Other,
    // The grids contracts point at; null until the World Authority has told them, and nothing is removed before that.
    [property: JsonPropertyName("contractGrids")] int? ContractGrids,
    [property: JsonPropertyName("size")] OfflineNpcSize? Size,
    [property: JsonPropertyName("removal")] OfflineNpcSize Removal
);

/// <summary>Offline NPC units that no MES record names, or that have emptied records only: those that pass every rule an
/// encounter has to pass, and why the others would stay.</summary>
internal sealed record OfflineNpcOther(
    [property: JsonPropertyName("removable")] int Removable,
    [property: JsonPropertyName("kept")] SortedDictionary<string, int> Kept,
    [property: JsonPropertyName("byFaction")] SortedDictionary<string, OfflineNpcShare> ByFaction,
    // By the time since the unit's last save, which is how long it has been offline. Its age isn't stored.
    [property: JsonPropertyName("byOffline")] SortedDictionary<string, OfflineNpcShare> ByOffline,
    [property: JsonPropertyName("removableSize")] OfflineNpcSize RemovableSize
);

internal sealed record OfflineNpcShare(
    [property: JsonPropertyName("units")] int Units,
    [property: JsonPropertyName("removable")] int Removable
);

/// <summary>Source wants these grids kept, in place of its last list.</summary>
internal sealed record NpcKeepRequest(string? Source, long[]? Grids);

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
    /// left (live global encounters stay and don't count), at most <paramref name="max"/> units per call (one encounter of
    /// more units still goes whole).
    ///
    /// A unit with an emptied MES record (MES writes one over its own after a handover) is an encounter too, one of its
    /// own, since nothing tells what it came with.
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
            int unknown = 0;
            var global = new HashSet<long>();
            var others = new List<long>();
            var emptied = new List<long>();
            // A null is an encounter of its own.
            var spawns = new List<(long Unit, bool Offline, string? Spawn)>();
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
                    own.Where(NpcEncounters.IsSpawn).Select(spawn => (row.Unit, row.Offline, spawn))
                );
                // Before any other rule: one whose save no node has read yet would count as an encounter otherwise.
                if (row.Offline && ledger.Encounters is { Count: > 0 })
                {
                    global.Add(ledger.Unit);
                    continue;
                }
                if (!row.Offline || own.Any(NpcEncounters.IsSpawn))
                    continue;
                if (own.Contains(null))
                    unknown++;
                else if (own.Contains(NpcEncounters.Emptied))
                {
                    emptied.Add(ledger.Unit);
                    spawns.Add((ledger.Unit, true, null));
                }
                else
                    others.Add(ledger.Unit);
            }
            long[] units =
            [
                .. spawns
                    .Where(x => x.Offline && !global.Contains(x.Unit))
                    .Select(x => x.Unit)
                    .Distinct(),
            ];
            // Handovers wait for this lock, and most passes end here.
            if (remove && units.Length < limit)
            {
                int before = _state.UnitSavesKept.Count;
                DropOldKeptSaves();
                if (before != _state.UnitSavesKept.Count)
                    Persist();
                return new(
                    limit,
                    units.Length,
                    Encounters: 0,
                    Removable: 0,
                    kept,
                    emptied.Count,
                    EmptiedSplit: null,
                    global.Count,
                    unknown,
                    others.Count,
                    Other: null,
                    ContractGrids: null,
                    Size: null,
                    Removal: SizeOf([])
                );
            }
            int[] numbers = NpcEncounters.Number([.. spawns.Select(x => x.Spawn)]);
            ILookup<int, long> unitsOf = spawns
                .Zip(numbers)
                .ToLookup(x => x.Second, x => x.First.Unit);
            ILookup<long, int> encountersOf = spawns
                .Zip(numbers)
                .ToLookup(x => x.First.Unit, x => x.Second);
            HashSet<long> aboard =
            [
                .. _state.CharacterUnits.Values.Select(x => x.Carrier),
                LobbyUnit(),
            ];
            HashSet<long> contracts = [.. _state.NpcKeptGrids.Values.SelectMany(x => x)];
            var stay = new Dictionary<long, string>();
            // The units without a record are only looked at to describe them.
            foreach (long unit in remove ? units : units.Concat(others))
                if (StayReason(unit, aboard, contracts, held) is { } reason)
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
            List<long[]> groups = Groups(units);
            if (!remove)
                Groups(others);
            List<long[]> Groups(IReadOnlyCollection<long> from)
            {
                HashSet<long> free = [.. from.Where(unit => !stay.ContainsKey(unit))];
                var groups = new List<long[]>();
                var seen = new HashSet<long>();
                foreach (long first in from)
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
                return groups;
            }
            foreach (long unit in units.Where(stay.ContainsKey))
                kept[stay[unit]] = kept.GetValueOrDefault(stay[unit]) + 1;

            var picked = new List<long>();
            bool told = _state.NpcKeptGrids.ContainsKey(GameContracts);
            int excess = limit > 0 && (told || !remove) ? units.Length - limit + 1 : 0;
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
                units.Count(unit => !stay.ContainsKey(unit)),
                kept,
                emptied.Count,
                remove ? null : Split(emptied, stay),
                global.Count,
                unknown,
                others.Count,
                remove ? null : Split(others, stay),
                told ? contracts.Count : null,
                remove ? null : SizeOf(units),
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
    private string? StayReason(
        long unit,
        HashSet<long> aboard,
        HashSet<long> contracts,
        Func<long, bool> held
    )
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
        if (
            ledger.Npc!.Any(grid => contracts.Contains(grid.Id))
            || CurrentGridRows(unit)!.Grids.Any(grid => contracts.Contains(grid.Id))
        )
            return "contract target";
        if (
            aboard.Contains(unit)
            || save.Bodies is { Length: > 0 }
            || _state.UnitRiders.TryGetValue(unit, out double[][]? riders) && riders.Length > 0
        )
            return "body or bag aboard";
        return held(unit) ? "asked for" : null;
    }

    /// <summary>The source of the game's own contracts (Shared/Cluster/ContractTargets.cs), told even when empty.</summary>
    internal const string GameContracts = "contracts";

    /// <summary>The World Authority tells which grids contracts point at.</summary>
    internal void KeepNpcGrids(NpcKeepRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Source) || request.Grids is not { } grids)
            throw new ArgumentException("a source and its grids are needed");
        lock (_lock)
        {
            if (
                _state.NpcKeptGrids.TryGetValue(request.Source, out long[]? known)
                && known.SequenceEqual(grids)
            )
                return;
            _state.NpcKeptGrids[request.Source] = grids;
            Persist();
        }
    }

    private OfflineNpcOther Split(List<long> units, Dictionary<long, string> stay)
    {
        var kept = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (long unit in units.Where(stay.ContainsKey))
            kept[stay[unit]] = kept.GetValueOrDefault(stay[unit]) + 1;
        long now = _clock().UtcTicks;
        SortedDictionary<string, OfflineNpcShare> By(Func<long, string> key) =>
            new(
                units
                    .GroupBy(key)
                    .ToDictionary(
                        x => x.Key,
                        x => new OfflineNpcShare(
                            x.Count(),
                            x.Count(unit => !stay.ContainsKey(unit))
                        )
                    ),
                StringComparer.Ordinal
            );
        long[] free = [.. units.Where(unit => !stay.ContainsKey(unit))];
        return new(
            free.Length,
            kept,
            By(unit => CurrentGridRows(unit)?.Npc?.Faction ?? "not read yet"),
            By(unit =>
                _state.UnitSaves.GetValueOrDefault(unit) is not { WallTicks: > 0 } save
                    ? "unknown"
                    : TimeSpan.FromTicks(now - save.WallTicks).TotalDays switch
                    {
                        < 1 => "0-1 days",
                        < 3 => "1-3 days",
                        < 7 => "3-7 days",
                        < 30 => "7-30 days",
                        _ => "over 30 days",
                    }
            ),
            SizeOf(free)
        );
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
                saves += save.BodyLength() + (save.ProfilesLength() ?? 0);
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
    private static readonly TimeSpan OfflineNpcIdle = TimeSpan.FromMinutes(1);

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
        // Everything left has to stay for now, and only a full pass can tell when that changes.
        if (done.Units >= limit && done.Removal.Units == 0)
            _offlineNpcNext = now + OfflineNpcIdle;
        if (done.Removal.Units > 0)
            Console.WriteLine(
                $"Offline NPC cleanup: {done.Removal.Units} units removed ({done.Removal.Grids} grids), "
                    + $"{done.Units - done.Removal.Units} offline encounter units left, limit {limit}; kept: "
                    + string.Join(", ", done.Kept.Select(x => $"{x.Key} {x.Value}"))
                    + $"; global encounters, not counted: {done.GlobalEncounters}"
            );
    }

    /// <summary>SE-2130: POST /registry/npc-offline-cleanup/keep (NpcKeepRequest JSON).</summary>
    private void HandleKeepNpcGrids(HttpListenerContext context)
    {
        _registry!.KeepNpcGrids(ReadJson<NpcKeepRequest>(context));
        WriteJson(context, 200, new { });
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
