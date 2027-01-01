using System.Net;

namespace ClusterRegistry;

/// <summary>
/// SE-2941: what the World Authority's ledgers need of an offline unit. An offline partition's row carries the block-limit
/// usage, the safe zones and the antennas its grids had at the freeze, and the World Authority keeps counting them while
/// no node has the grids. A unit's grids are in no partition, so an unloaded unit dropped out of the PCU ledger, the safe
/// zone ledger, the antenna graph and the jump obstacles. The node that simulates a unit reports these facts here when
/// they change (Shared/Cluster/OfflineUnitService.cs), the Registry keeps the owner's last report, and the World
/// Authority reads the ones of offline units. An online unit needs none of it: its owner's own reports count it.
/// Every field is JSON as the node wrote it, except the grid spheres.
/// </summary>
internal sealed class UnitLedger
{
    public long Unit { get; set; }

    /// <summary>The owner that reported it.</summary>
    public string Node { get; set; } = "";

    /// <summary>OfflineUnitService.BuilderUsage[] JSON: the unit's blocks per builder.</summary>
    public string? Usage { get; set; }

    /// <summary>SafeZoneLedgerService.Zone[] JSON: its safe zone blocks whose zone is on.</summary>
    public string? SafeZones { get; set; }

    /// <summary>AntennaGraphEntry[] JSON: its antennas' proxies, origin left to the reader.</summary>
    public string? Antennas { get; set; }

    /// <summary>[x, y, z, r] of each of its grids.</summary>
    public double[][] Spheres { get; set; } = [];

    /// <summary>Its NPC census rows (every top-level grid but the players'), as a partition report carried them.</summary>
    public NpcGrid[]? Npc { get; set; }

    /// <summary>Its global encounters, id -> removal deadline (unix s, 0 = none).</summary>
    public Dictionary<long, long>? Encounters { get; set; }
}

/// <summary>A node's report of one unit, and a row of the World Authority's read.</summary>
internal sealed record UnitLedgerReport(
    long Unit,
    string? Usage,
    string? SafeZones,
    string? Antennas,
    double[][]? Spheres,
    NpcGrid[]? Npc = null,
    Dictionary<long, long>? Encounters = null
);

internal sealed partial class GatewayRegistry
{
    /// <summary>The owner of <paramref name="report"/>'s unit sets its ledger; false when <paramref name="node"/> doesn't
    /// own it (a late report after a flip or an unload) or nothing changed.</summary>
    internal bool ReportUnitLedger(string node, UnitLedgerReport report)
    {
        double[][] spheres = [.. (report.Spheres ?? []).Where(x => x is { Length: 4 })];
        lock (_lock)
        {
            if (
                !_state.Units.TryGetValue(report.Unit, out UnitRow? row)
                || row.Offline
                || row.Owner.Node != node
            )
                return false;
            _state.UnitLedgers.TryGetValue(report.Unit, out UnitLedger? stored);
            NpcGrid[] npc = KeepSpawns(report.Unit, stored?.Npc, report.Npc ?? []);
            if (
                stored != null
                && stored.Node == node
                && stored.Usage == report.Usage
                && stored.SafeZones == report.SafeZones
                && stored.Antennas == report.Antennas
                && stored.Spheres.Length == spheres.Length
                && stored.Spheres.Zip(spheres).All(x => x.First.SequenceEqual(x.Second))
                && (stored.Npc ?? []).SequenceEqual(npc)
                && SameEncounters(stored.Encounters, report.Encounters)
            )
                return false;
            _state.UnitLedgers[report.Unit] = new UnitLedger
            {
                Unit = report.Unit,
                Node = node,
                Usage = report.Usage,
                SafeZones = report.SafeZones,
                Antennas = report.Antennas,
                Spheres = spheres,
                // Known, if empty: null is a unit nobody has looked at yet, which the census backfill reads.
                Npc = npc,
                Encounters = report.Encounters ?? [],
            };
            Persist();
            return true;
        }
    }

    /// <summary>
    /// SE-2130: a grid keeps the MES spawn it was first reported with. MES trusts its record on the node that spawned the
    /// grid and for grids that are there when the world loads. On any other node, or after the unit was offline over a
    /// restart, it writes an empty record over it. Under the lock.
    /// </summary>
    private NpcGrid[] KeepSpawns(long unit, NpcGrid[]? before, NpcGrid[] now)
    {
        if (before is not { Length: > 0 } || now.All(grid => NpcEncounters.IsSpawn(grid.Spawn)))
            return now;
        Dictionary<long, string?> known = before.ToDictionary(
            grid => grid.Id,
            grid => SpawnOf(unit, grid)
        );
        return
        [
            .. now.Select(grid =>
                !NpcEncounters.IsSpawn(grid.Spawn)
                && known.GetValueOrDefault(grid.Id) is { Length: > 0 } spawn
                    ? grid with
                    {
                        Spawn = spawn,
                    }
                    : grid
            ),
        ];
    }

    private static bool SameEncounters(Dictionary<long, long>? a, Dictionary<long, long>? b) =>
        (a?.Count ?? 0) == (b?.Count ?? 0)
        && (a ?? []).All(x => b!.TryGetValue(x.Key, out long deadline) && deadline == x.Value);

    /// <summary>The ledgers of the offline units, for the World Authority. A ledger whose unit row is gone is dropped.</summary>
    internal UnitLedgerReport[] OfflineUnitLedgers()
    {
        lock (_lock)
        {
            long[] gone =
            [
                .. _state.UnitLedgers.Keys.Where(unit => !_state.Units.ContainsKey(unit)),
            ];
            foreach (long unit in gone)
                _state.UnitLedgers.Remove(unit);
            if (gone.Length > 0)
                Persist();
            return
            [
                .. _state
                    .UnitLedgers.Values.Where(ledger => _state.Units[ledger.Unit].Offline)
                    .OrderBy(ledger => ledger.Unit)
                    .Select(ledger => new UnitLedgerReport(
                        ledger.Unit,
                        ledger.Usage,
                        ledger.SafeZones,
                        ledger.Antennas,
                        ledger.Spheres
                    )),
            ];
        }
    }
}

internal sealed partial class DirectGateway
{
    /// <summary>SE-2941: POST /registry/unit-ledgers?node= (the owner's ledgers of its units, UnitLedgerReport[] JSON) and
    /// GET /registry/unit-ledgers (the ledgers of every offline unit, for the World Authority).</summary>
    private void HandleUnitLedgers(HttpListenerContext context)
    {
        GatewayRegistry registry = _registry!;
        switch (context.Request.HttpMethod)
        {
            case "GET":
                WriteJson(context, 200, registry.OfflineUnitLedgers(), redact: false);
                return;
            case "POST":
                string node = Required(context, "node");
                UnitLedgerReport[] reports = ReadJson<UnitLedgerReport[]>(context) ?? [];
                WriteJson(
                    context,
                    200,
                    new { kept = reports.Count(report => registry.ReportUnitLedger(node, report)) }
                );
                return;
            default:
                WriteJson(context, 405, new { error = "GET or POST" });
                return;
        }
    }
}

internal sealed partial class GatewayRegistry
{
    /// <summary>SE-2941: offline units whose NPC census rows are unknown (a converted unit whose grids no offline row
    /// held, or one parked by a build that predates the rows), after <paramref name="after"/>, with their newest save's
    /// stamp. A node reads the rows from that save.</summary>
    internal (long Unit, long Stamp)[] UnitsWithoutNpc(long after, int limit)
    {
        lock (_lock)
            return
            [
                .. _state
                    .Units.Values.Where(row =>
                        row.Offline
                        && row.Unit > after
                        && _state.UnitSaves.ContainsKey(row.Unit)
                        && _state.UnitLedgers.GetValueOrDefault(row.Unit)?.Npc == null
                    )
                    .OrderBy(row => row.Unit)
                    .Take(limit)
                    .Select(row => (row.Unit, _state.UnitSaves[row.Unit].Stamp)),
            ];
    }

    /// <summary>SE-2941: a node's census rows of an offline unit, read from the save of <paramref name="stamp"/>. Kept
    /// only while the unit is offline at that save and its rows are still unknown: the owner's report or an earlier
    /// read wins.</summary>
    internal bool BackfillUnitNpc(
        long unit,
        long stamp,
        NpcGrid[] npc,
        Dictionary<long, long> encounters
    )
    {
        lock (_lock)
        {
            if (
                !_state.Units.TryGetValue(unit, out UnitRow? row)
                || !row.Offline
                || _state.UnitSaves.GetValueOrDefault(unit)?.Stamp != stamp
            )
                return false;
            UnitLedger ledger =
                _state.UnitLedgers.GetValueOrDefault(unit) ?? new UnitLedger { Unit = unit };
            if (ledger.Npc != null)
                return false;
            ledger.Npc = npc;
            ledger.Encounters = encounters;
            _state.UnitLedgers[unit] = ledger;
            Persist();
            return true;
        }
    }
}

internal sealed record UnitNpcBackfill(
    long Unit,
    long Stamp,
    NpcGrid[]? Npc,
    Dictionary<long, long>? Encounters
);

internal sealed partial class DirectGateway
{
    /// <summary>SE-2941: GET /registry/unit-ledgers/npc/missing?after=&amp;limit= (offline units whose census rows are
    /// unknown, with their save stamp) and POST /registry/unit-ledgers/npc (a node's rows of one, UnitNpcBackfill
    /// JSON).</summary>
    private void HandleUnitNpcBackfill(HttpListenerContext context, string path)
    {
        GatewayRegistry registry = _registry!;
        if (
            context.Request.HttpMethod == "GET"
            && path.EndsWith("/missing", StringComparison.OrdinalIgnoreCase)
        )
        {
            long.TryParse(context.Request.QueryString["after"], out long after);
            int limit = int.TryParse(context.Request.QueryString["limit"], out int n)
                ? Math.Clamp(n, 1, 1000)
                : 100;
            WriteJson(
                context,
                200,
                registry
                    .UnitsWithoutNpc(after, limit)
                    .Select(x => new { unit = x.Unit, stamp = x.Stamp })
            );
            return;
        }
        if (context.Request.HttpMethod == "POST")
        {
            UnitNpcBackfill? request = ReadJson<UnitNpcBackfill>(context);
            if (request == null)
            {
                WriteJson(context, 400, new { error = "UnitNpcBackfill JSON" });
                return;
            }
            WriteJson(
                context,
                200,
                new
                {
                    kept = registry.BackfillUnitNpc(
                        request.Unit,
                        request.Stamp,
                        request.Npc ?? [],
                        request.Encounters ?? []
                    ),
                }
            );
            return;
        }
        WriteJson(context, 405, new { error = "GET .../missing or POST" });
    }
}
