using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClusterRegistry;

/// <summary>
/// The Registry half of the offline unit converter (Docs/GhostGrids.md, "Converting a world"), on a stopped cluster's
/// registry directory, never on a running Gateway's:
///
/// - <c>--convert-units plan REGISTRY_DIR PLAN_JSON</c> writes the current save of every live partition (the clean
///   shutdown's manifest and the offline partitions' Finals) for <c>MagnetarWorld to-units</c>, and on a world in unit
///   format 1 the units already converted (<c>PLAN_JSON.units.jsonl</c>, their auto-saves);
/// - <c>--convert-units apply REGISTRY_DIR OUTPUT_DIR</c> takes its output and leaves the world in unit format 2
///   (SE-2944): every grid group is an offline unit row with its auto-save, its offline profiles and its ledgers,
///   and every client whose body was found has a character unit row (SE-2940); no partition is left: their rows go, their saves move to the archive (as retention
///   archives a retired partition's), the offline rows, client routes and the shutdown manifests' entries are cleared.
///
/// Both refuse a registry without a clean shutdown (a running or crashed cluster) or one already in format 2. Take a
/// backup first: apply changes registry.db in place. The save files are left as they are.
///
/// SE-2946: <c>--convert-units apply --fresh REGISTRY_DIR SEED_DIR</c> starts a new world on units: it creates the
/// registry of a fresh cluster in unit format 2 from <c>MagnetarWorld to-units --split</c>'s output, through the same
/// steps as apply. It refuses a registry that holds anything, and writes no wall-clock time, so the same seed gives
/// the same registry.db.
/// </summary>
internal sealed partial class GatewayRegistry
{
    /// <summary>The unit format this build reads: 1, grids converted into offline units (SE-2882); 2, everything
    /// is a unit and no partition is left (SE-2944).</summary>
    internal const int UnitFormatKnown = 2;

    private sealed record ConvertPlanSave(
        string Id,
        ulong Partition,
        long Generation,
        long Sequence,
        bool Offline,
        string[] Locations,
        string Checksum,
        long CreatedMs
    );

    private sealed record ConvertedSave(string Id, ulong Partition, int Entities);

    private sealed record ConvertResult(
        bool DryRun,
        int Format,
        ConvertedSave[] Saves,
        string[] Problems,
        bool Converted = false
    );

    private sealed record ConvertedUnit(
        long Unit,
        ulong Partition,
        long[] Grids,
        long[] Members,
        int Entities,
        double[] Sphere,
        string Body,
        bool Replace = false,
        string? Profiles = null,
        string? Respawns = null,
        double[][]? Riders = null,
        double[]? Box = null,
        double[][]? GridBoxes = null,
        bool? AtRest = null,
        bool Static = false
    );

    /// <summary>SE-2943's row fields of a format 1 unit to-units left as it was (boxes.jsonl).</summary>
    private sealed record ConvertedBoxes(
        long Unit,
        double[] Box,
        double[][] GridBoxes,
        bool? AtRest,
        bool Static
    );

    /// <summary>A character body to-units found: <c>Kind</c> seated (in <c>Seat</c>), aboard (rides a grid unit), lone
    /// (no unit: <c>Body</c> is its builder's XML for CharacterSaves, saved at <c>BodyAt</c>), or stray (rides a unit
    /// as a loose entity: no home names it).</summary>
    internal sealed record ConvertedCharacter(
        long Entity,
        long Identity,
        long Unit,
        string Kind,
        long Seat,
        double[] At,
        string? Body = null,
        long BodyAt = 0
    );

    /// <summary>SE-2944: what the World Authority's ledgers need of a converted unit while it is offline, from the
    /// offline partition rows' per-grid facts (SE-2941's UnitLedger). Null fields are unknown: the owner reports them
    /// once the unit is loaded. SE-2941: Npc and Encounters are the unit's NPC census rows and the encounters of the
    /// rows they came from, known when every grid of the unit was a member of an offline row; a node reads the
    /// unknown ones from the unit's save (the census backfill).</summary>
    internal sealed record ConvertedLedger(
        long Unit,
        string? Usage,
        string? SafeZones,
        string? Antennas,
        double[][] Spheres,
        NpcGrid[]? Npc = null,
        Dictionary<long, long>? Encounters = null
    );

    private static readonly JsonSerializerOptions ConvertJson = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    internal static int ConvertUnits(string[] args)
    {
        if (args is ["apply", "--fresh", string registry, string seed])
            return ConvertFresh(registry, seed);
        if (args.Length >= 3 && args[0] == "cleanup")
            return ConvertCleanup(args[1], args[2], args[3..]);
        if (args.Length != 3 || args[0] is not ("plan" or "apply"))
        {
            Console.Error.WriteLine(
                "usage: --convert-units plan REGISTRY_DIR PLAN_JSON | apply REGISTRY_DIR OUTPUT_DIR"
                    + " | apply --fresh REGISTRY_DIR SEED_DIR"
                    + " | cleanup REGISTRY_DIR LIST_JSON [--min-hours H] [--delete]"
            );
            return 2;
        }
        try
        {
            using var store = new RegistryStore(args[1], typeof(RegistryState));
            if (!store.HasState())
                throw new InvalidOperationException("No registry in " + args[1]);
            RegistryState state = store.Load<RegistryState>();
            // Before any change: the tracked tables record what is written.
            store.Attach(state);
            if (state.CleanShutdown == null)
                throw new InvalidOperationException(
                    "The registry has no clean shutdown: stop the cluster before converting it"
                );
            if (state.UnitFormat >= 2)
                return AlreadyConverted(state, args[0], args[2]);
            return args[0] == "plan"
                ? ConvertPlan(state, args[2])
                : ConvertApply(store, state, args[2]);
        }
        catch (Exception e)
            when (args[0] == "plan" && e is InvalidOperationException or InvalidDataException)
        {
            // A refused plan still leaves a plan file that says why, for a caller that reads only the plan.
            Console.WriteLine("plan: refused: " + e.Message);
            File.WriteAllText(
                args[2],
                JsonSerializer.Serialize(
                    new
                    {
                        saves = Array.Empty<object>(),
                        problems = new[] { "refused: " + e.Message },
                    }
                )
            );
            throw;
        }
    }

    /// <summary>
    /// An update of a cluster converted before, the normal case once the world is on units: the plan says there is
    /// nothing to do (format 2, no save), to-units passes it on, and apply of that output changes nothing. Apply of any
    /// other output is refused: the world is converted already.
    /// </summary>
    private static int AlreadyConverted(RegistryState state, string step, string path)
    {
        string what =
            $"already converted (unit format {state.UnitFormat}, {state.Units.Count} units, {state.Partitions.Count} partitions): nothing to do";
        if (step == "plan")
        {
            File.WriteAllText(
                path,
                JsonSerializer.Serialize(
                    new
                    {
                        format = state.UnitFormat,
                        converted = true,
                        saves = Array.Empty<object>(),
                        problems = Array.Empty<string>(),
                    },
                    new JsonSerializerOptions { WriteIndented = true }
                )
            );
            Console.WriteLine("plan: " + what);
            return 0;
        }
        string resultPath = Path.Combine(path, "result.json");
        ConvertResult? result = File.Exists(resultPath)
            ? JsonSerializer.Deserialize<ConvertResult>(File.ReadAllText(resultPath), ConvertJson)
            : null;
        if (result is not { Converted: true })
            throw new InvalidOperationException(
                $"The registry is already in unit format {state.UnitFormat}"
            );
        Console.WriteLine("apply: " + what);
        return 0;
    }

    private static int ConvertPlan(RegistryState state, string planPath)
    {
        HashSet<SaveId> offline = state
            .OfflinePartitions.Values.Select(row => row.Save)
            .ToHashSet();
        var saves = new List<ConvertPlanSave>();
        var problems = new List<string>();
        int empty = 0;
        foreach (SaveId id in state.CleanShutdown!.Manifest.Concat(offline).Distinct())
        {
            string key = $"{id.Partition}:{id.Generation}:{id.Sequence}";
            if (!state.Saves.TryGetValue(key, out SaveRegistration? save))
            {
                problems.Add(key + ": not catalogued");
                continue;
            }
            // A released partition's last save holds nothing to convert.
            if (save.Entities == 0)
            {
                empty++;
                continue;
            }
            saves.Add(
                new ConvertPlanSave(
                    save.Id,
                    id.Partition,
                    id.Generation,
                    id.Sequence,
                    offline.Contains(id),
                    [.. save.Locations],
                    save.Checksum,
                    save.Created.ToUnixTimeMilliseconds()
                )
            );
        }
        // Units already there (format 1, or made at runtime) take loose entities of the partitions left: to-units needs
        // their bodies.
        string? unitsFile = null;
        if (state.Units.Count != 0)
        {
            unitsFile = Path.GetFileName(planPath) + ".units.jsonl";
            using var lines = new StreamWriter(
                Path.Combine(Path.GetDirectoryName(Path.GetFullPath(planPath))!, unitsFile)
            );
            foreach (UnitRow row in state.Units.Values.OrderBy(row => row.Unit))
            {
                if (!state.UnitSaves.TryGetValue(row.Unit, out UnitSave? save))
                {
                    problems.Add($"unit {row.Unit}: no auto-save");
                    continue;
                }
                if (!StopsClean(state, row, save))
                    problems.Add($"unit {row.Unit}: no save for the clean stop");
                lines.WriteLine(
                    JsonSerializer.Serialize(
                        new
                        {
                            row.Unit,
                            Sphere = row.Sphere ?? save.Sphere,
                            save.Body,
                            // A format 1 body holds its grids only.
                            Entities = save.Grids,
                        }
                    )
                );
            }
        }
        File.WriteAllText(
            planPath,
            JsonSerializer.Serialize(
                new
                {
                    format = state.UnitFormat,
                    unitsFile,
                    saves,
                    // SE-2939: the reach of a unit for floating objects; bags and bodies further out are far riders.
                    looseMeters = Setting(state, "unit.looseMeters", 1000),
                    // SE-2939: grids at rest this close are one unit, lock or no lock (a ship landed on a pad).
                    restJoinMeters = Setting(state, "unit.restJoinMeters", 1),
                    restSpeedCms = Setting(state, "unit.restSpeedCms", 50),
                    // SE-2940: to-units keeps a body far from every unit as its client's row only when a home names it.
                    homes = Clients(state).Values.Select(x => new { x.Identity, x.Entity }),
                    // SE-2940: the bodies alone the Registry holds go through the same carrier rule.
                    // Only the ones still alone: a body that sat down since keeps a stale save, and is in its seat.
                    bodies = state
                        .CharacterSaves.Where(x =>
                            state.CharacterUnits.GetValueOrDefault(x.Key) is not { } row
                            || row.Carrier == 0 && row.Character == x.Value.Character
                        )
                        .Select(x => new { x.Value.Body, x.Value.At }),
                    problems,
                },
                new JsonSerializerOptions { WriteIndented = true }
            )
        );
        Console.WriteLine(
            $"plan: {saves.Count} saves ({saves.Count(x => x.Offline)} offline, {empty} empty skipped), unit format {state.UnitFormat} ({state.Units.Count} units), {problems.Count} problems -> {planPath}"
        );
        foreach (string problem in problems)
            Console.Error.WriteLine("problem: " + problem);
        return problems.Count == 0 ? 0 : 1;
    }

    /// <summary>SE-2911: a converted unit's respawn points: the grid half's, each replaced by the point its offline
    /// partition captured when there is one (that one knows power and oxygen).</summary>
    private static string? UnitPoints(
        long unit,
        string? converted,
        Dictionary<long, JsonNode> captured
    )
    {
        if (converted is not { Length: > 2 } || JsonNode.Parse(converted) is not JsonArray points)
            return null;
        return new JsonArray([
            .. points.Select(point =>
            {
                JsonNode? copy = (
                    captured.TryGetValue(RespawnEntityOf(point), out var known) ? known : point
                )?.DeepClone();
                // A captured point names its old partition; a unit's points name the unit, as UnitRespawns serves them.
                if (copy is JsonObject fields)
                    fields["PartitionId"] = unit;
                return copy;
            }),
        ]).ToJsonString();
    }

    /// <summary>
    /// SE-2944: the ledgers of a unit from what the offline partition rows knew of its grids at the freeze. Usage and
    /// safe zones are null when any grid's are unknown (a row from an older node, or a grid of an online partition);
    /// antennas are the rows' entries of its grids.
    /// </summary>
    private static ConvertedLedger UnitLedgerOf(
        ConvertedUnit unit,
        Dictionary<long, (OfflineGrid? Grid, double[]? Sphere)> grids,
        Dictionary<long, List<JsonNode>> antennas,
        Dictionary<long, (NpcGrid Grid, OfflinePartition Row)> npc
    )
    {
        // SE-2941: the census rows of the unit's grids. Every grid a member of an offline row: the rows are the whole
        // truth (a unit without NPC grids has none). Otherwise unknown, and a node reads them from the save.
        NpcGrid[]? census = null;
        Dictionary<long, long>? encounters = null;
        if (unit.Grids.All(grids.ContainsKey))
        {
            var mine = unit.Grids.Where(npc.ContainsKey).Select(id => npc[id]).ToArray();
            census = [.. mine.Select(x => x.Grid with { Offline = false })];
            encounters = [];
            foreach (
                OfflinePartition row in mine.Where(x => x.Grid.IsNpc).Select(x => x.Row).Distinct()
            )
            foreach (var (id, deadline) in row.Encounters ?? [])
                DirectGateway.MergeEncounter(encounters, id, deadline);
        }
        OfflineGrid[]? known = unit.Grids.All(id => grids.GetValueOrDefault(id).Grid != null)
            ? [.. unit.Grids.Select(id => grids[id].Grid!)]
            : null;
        OfflineUsage[]? usage = OfflineUsage.Total(known);
        OfflineSafeZone[]? zones = OfflineSafeZone.All(known);
        JsonNode[] entries =
        [
            .. unit
                .Grids.SelectMany(id => antennas.GetValueOrDefault(id) ?? [])
                .Select(x => x.DeepClone()),
        ];
        return new ConvertedLedger(
            unit.Unit,
            usage == null ? null : JsonSerializer.Serialize(usage),
            zones == null ? null : JsonSerializer.Serialize(zones),
            entries.Length == 0 ? null : new JsonArray(entries).ToJsonString(),
            [
                .. unit
                    .Grids.Select(id => grids.GetValueOrDefault(id).Sphere)
                    .Where(sphere => sphere is { Length: 4 })
                    .Select(sphere => sphere!),
            ],
            census,
            encounters
        );
    }

    /// <summary>
    /// SE-2946: the registry of a new world, from a seed's unit output. Every row a conversion writes, with Stamp 1 and
    /// no wall time on the saves; no clean shutdown, so the first start is a recovery start with nothing to recover.
    /// </summary>
    private static int ConvertFresh(string directory, string seed)
    {
        Directory.CreateDirectory(directory);
        using var store = new RegistryStore(directory, typeof(RegistryState));
        RegistryState state = store.HasState() ? store.Load<RegistryState>() : new RegistryState();
        if (
            state.Units.Count != 0
            || state.Partitions.Count != 0
            || state.Saves.Count != 0
            || state.OfflinePartitions.Count != 0
            || state.Nodes.Count != 0
            || state.CharacterUnits.Count != 0
            || state.GlobalSaves.Count != 0
        )
            throw new InvalidOperationException(
                $"The registry in {directory} is not empty ({state.Units.Count} units, {state.Partitions.Count} partitions, "
                    + $"{state.Nodes.Count} nodes): --fresh only creates a new one"
            );
        // The plugin store's id is the one random value a new registry has: here it follows the seed's units.
        using (FileStream units = File.OpenRead(Path.Combine(seed, "units.jsonl")))
            state.PluginStore.StoreId = new Guid(
                System.Security.Cryptography.SHA256.HashData(units).AsSpan(0, 16)
            );
        store.Attach(state);
        return ConvertApply(store, state, seed, fresh: true);
    }

    private static int ConvertApply(
        RegistryStore store,
        RegistryState state,
        string output,
        bool fresh = false
    )
    {
        ConvertResult result =
            JsonSerializer.Deserialize<ConvertResult>(
                File.ReadAllText(Path.Combine(output, "result.json")),
                ConvertJson
            ) ?? throw new InvalidDataException("No result.json in " + output);
        if (result.DryRun)
            throw new InvalidOperationException("The output is a dry run's");
        if (result.Format != 2)
            throw new InvalidOperationException(
                "The output is not unit format 2: run this build's MagnetarWorld to-units"
            );
        if (result.Problems.Length != 0)
            throw new InvalidOperationException(
                "The grid half reported problems; fix them first: "
                    + string.Join("; ", result.Problems)
            );
        // Every source still the one the grid half read: nothing changed the world since the plan. A seed has none.
        foreach (ConvertedSave converted in fresh ? [] : result.Saves)
            if (!state.Saves.ContainsKey(converted.Id))
                throw new InvalidOperationException(converted.Id + " is no longer catalogued");

        // What the offline rows captured at the freeze, by grid: the units their grids become take it over.
        var captured = new Dictionary<long, JsonNode>();
        var grids = new Dictionary<long, (OfflineGrid? Grid, double[]? Sphere)>();
        var antennas = new Dictionary<long, List<JsonNode>>();
        var npc = new Dictionary<long, (NpcGrid Grid, OfflinePartition Row)>();
        foreach (OfflinePartition row in state.OfflinePartitions.Values)
        {
            foreach (NpcGrid grid in row.Npc)
                npc[grid.Id] = (grid, row);
            if (
                row.RespawnPoints is { Length: > 2 }
                && JsonNode.Parse(row.RespawnPoints) is JsonArray points
            )
                foreach (JsonNode? point in points)
                    if (point != null)
                        captured[RespawnEntityOf(point)] = point;
            for (int i = 0; i < row.Members.Length; i++)
                grids[row.Members[i]] = (
                    null,
                    i < row.MemberSpheres.Length ? row.MemberSpheres[i] : null
                );
            foreach (OfflineGrid grid in row.Grids ?? [])
                grids[grid.Id] = (grid, grids.GetValueOrDefault(grid.Id).Sphere);
            if (
                row.Antennas is { Length: > 2 }
                && JsonNode.Parse(row.Antennas) is JsonArray entries
            )
                foreach (JsonNode? entry in entries)
                    if (entry?["GridEntityId"]?.GetValue<long>() is long id and not 0)
                        (antennas.TryGetValue(id, out var list) ? list : antennas[id] = []).Add(
                            entry
                        );
        }
        // SE-2945: the grid lists of the units, from these rows and the format 1 units' lists, before a save changes.
        Dictionary<long, OfflineGrid> known = KnownGridRows(state);

        long added = 0,
            replaced = 0,
            withProfiles = 0,
            ledgersKnown = 0,
            listed = 0;
        // A fresh registry's saves carry no wall time (0 is unknown) and the first stamp, so its bytes follow the seed.
        long wall = fresh ? 0 : DateTime.UtcNow.Ticks;
        long stamp = fresh ? 1 : wall;
        var ledgers = new List<ConvertedLedger>();
        foreach (string line in File.ReadLines(Path.Combine(output, "units.jsonl")))
        {
            ConvertedUnit unit =
                JsonSerializer.Deserialize<ConvertedUnit>(line, ConvertJson)
                ?? throw new InvalidDataException("Empty unit line");
            byte[] body = Convert.FromBase64String(unit.Body);
            if (unit.Riders is { Length: > 0 })
                state.UnitRiders[unit.Unit] = unit.Riders;
            string sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(body));
            if (unit.Replace)
            {
                // A format 1 unit that took loose entities: the same unit, a newer save.
                if (
                    !state.Units.TryGetValue(unit.Unit, out UnitRow? row)
                    || !state.UnitSaves.TryGetValue(unit.Unit, out UnitSave? old)
                )
                    throw new InvalidOperationException($"Unit {unit.Unit} to extend has no row");
                state.UnitSaves[unit.Unit] = new UnitSave
                {
                    Unit = unit.Unit,
                    Node = old.Node,
                    Epoch = old.Epoch,
                    Stamp = old.Stamp + 1,
                    WallTicks = wall,
                    Grids = unit.Entities,
                    Body = unit.Body,
                    Sha256 = sha256,
                    Profiles = old.Profiles,
                    // A unit owned at the stop may have no sphere yet: to-units measured its grids.
                    Sphere = old.Sphere ?? unit.Sphere,
                    Box = unit.Box,
                    GridBoxes = unit.GridBoxes,
                    AtRest = unit.AtRest,
                    Static = unit.Static,
                };
                listed += ListUnitGrids(state, unit.Unit, old.Stamp + 1, unit.Grids, known);
                row.Sphere ??= unit.Sphere;
                // SE-2943: the extended unit's boxes cover the grids it took.
                row.Box = unit.Box;
                row.GridBoxes = unit.GridBoxes;
                row.AtRest = unit.AtRest;
                row.Static = unit.Static;
                replaced++;
                continue;
            }
            if (state.Units.ContainsKey(unit.Unit))
                throw new InvalidOperationException("Unit " + unit.Unit + " exists already");
            state.Units[unit.Unit] = new UnitRow
            {
                Unit = unit.Unit,
                Owner = OfflineOwner,
                Previous = OfflineOwner,
                Epoch = 1,
                Next = 2,
                Offline = true,
                Sphere = unit.Sphere,
                // SE-2943: placement pairs units resting on each other by these; a row without grid boxes pairs with
                // nothing.
                Box = unit.Box,
                GridBoxes = unit.GridBoxes,
                AtRest = unit.AtRest,
                Static = unit.Static,
                RespawnPoints = UnitPoints(unit.Unit, unit.Respawns, captured),
            };
            // A unit's resume credits the offline interval from the profiles of an offline save (SE-2880).
            state.UnitSaves[unit.Unit] = new UnitSave
            {
                Unit = unit.Unit,
                Node = "",
                Epoch = 1,
                Stamp = stamp,
                WallTicks = wall,
                Grids = unit.Entities,
                Body = unit.Body,
                Sha256 = sha256,
                Profiles = unit.Profiles,
                Sphere = unit.Sphere,
                Box = unit.Box,
                GridBoxes = unit.GridBoxes,
                AtRest = unit.AtRest,
                Static = unit.Static,
            };
            listed += ListUnitGrids(state, unit.Unit, stamp, unit.Grids, known);
            if (unit.Profiles != null)
                withProfiles++;
            if (unit.Grids.Length != 0)
            {
                ConvertedLedger ledger = UnitLedgerOf(unit, grids, antennas, npc);
                if (ledger.Usage != null)
                    ledgersKnown++;
                ledgers.Add(ledger);
            }
            added++;
        }
        // SE-2943: the format 1 units to-units kept as they were get their boxes on the row and on the newest save.
        string boxesFile = Path.Combine(output, "boxes.jsonl");
        foreach (string line in File.Exists(boxesFile) ? File.ReadLines(boxesFile) : [])
        {
            ConvertedBoxes boxes =
                JsonSerializer.Deserialize<ConvertedBoxes>(line, ConvertJson)
                ?? throw new InvalidDataException("Empty boxes line");
            if (!state.Units.TryGetValue(boxes.Unit, out UnitRow? row))
                throw new InvalidOperationException($"Unit {boxes.Unit} to box has no row");
            row.Box = boxes.Box;
            row.GridBoxes = boxes.GridBoxes;
            row.AtRest = boxes.AtRest;
            row.Static = boxes.Static;
            if (state.UnitSaves.TryGetValue(boxes.Unit, out UnitSave? save))
            {
                save.Box = boxes.Box;
                save.GridBoxes = boxes.GridBoxes;
                save.AtRest = boxes.AtRest;
                save.Static = boxes.Static;
                state.UnitSaves.Touch(boxes.Unit);
            }
            state.Units.Touch(boxes.Unit);
        }
        KeepLedgers(state, ledgers);
        int npcPlaced = ledgers.Sum(x => x.Npc?.Length ?? 0);
        int npcUnknown = ledgers.Count(x => x.Npc == null);
        ConvertedCharacter[] characters =
        [
            .. File.ReadLines(Path.Combine(output, "characters.jsonl"))
                .Select(line =>
                    JsonSerializer.Deserialize<ConvertedCharacter>(line, ConvertJson)
                    ?? throw new InvalidDataException("Empty character line")
                ),
        ];
        (int rows, int clients, int unclaimed) = KeepCharacters(state, characters);
        // The character homes name the partitions bodies were in. Those are gone, and a home left behind routes its
        // client's join to a partition no one owns (the Gateway's "home partition ... not known to the registry") and
        // pins it as client-bearing. The character unit rows took over what the homes knew.
        int homes = state.CharacterHomes.Count;
        state.CharacterHomes.Clear();
        int parked = ParkOwnedUnits(state);
        int boxed = state.Units.Values.Count(row => row.GridBoxes is { Length: > 0 });
        (int partitions, int archived) = RetireAllPartitions(store, state);

        // A converted world's grids are all offline units: placement loads them near players.
        state.HandoverConfig["unit.placement"] = "true";
        int from = state.UnitFormat;
        state.UnitFormat = 2;
        // The cleanup of the archived partition save files waits for a later run (UnitConverterCleanup.cs). A fresh
        // registry archived none, and its bytes follow the seed alone.
        if (!fresh)
            state.UnitConversion = new UnitConversionRecord(DateTimeOffset.UtcNow);
        store.Write(state);
        store.Checkpoint();
        Console.WriteLine(
            $"applied (unit format {from} -> 2): {added} offline units added ({withProfiles} with offline profiles, "
                + $"{ledgersKnown}/{ledgers.Count} grid units with known usage; NPC census rows: {npcPlaced} of {npc.Count} placed, {npcUnknown} units left to the backfill), {replaced} format 1 units extended, {listed}/{added + replaced} with grid lists, {parked} owned units parked, {boxed}/{state.Units.Count} units with grid boxes, "
                + $"{characters.Length} bodies, {rows} character rows of {clients} clients ({state.CharacterSaves.Count} bodies alone; {unclaimed} bodies no client names), {homes} character homes cleared, {partitions} partition rows removed, "
                + $"{archived} partition saves archived, unit.placement on"
                + (fresh ? ", fresh registry" : "")
        );
        return 0;
    }

    /// <summary>
    /// SE-2944: no partition is left. Every partition row goes, with its weight and handover block; every catalogued
    /// partition save moves to the archive with a stamp (its files stay); the offline rows, the client routes and the
    /// shutdown manifests' entries are cleared, so the next start is warm with no partition to load. Returns the rows and saves.
    /// </summary>
    private static (int Partitions, int Saves) RetireAllPartitions(
        RegistryStore store,
        RegistryState state
    )
    {
        int partitions = state.Partitions.Count;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        int archived = 0;
        foreach (
            IGrouping<ulong, KeyValuePair<string, SaveRegistration>> partition in state
                .Saves.ToArray()
                .GroupBy(pair => pair.Value.SaveId.Partition)
        )
        {
            foreach ((string key, SaveRegistration save) in partition)
            {
                store.Archive(
                    partition.Key,
                    key,
                    save.SaveId.Generation,
                    save.Locations.Count != 0,
                    save,
                    typeof(SaveRegistration)
                );
                state.Saves.Remove(key);
                archived++;
            }
            store.Stamp(partition.Key, now);
        }
        state.Partitions.Clear();
        state.PartitionWeights.Clear();
        state.HandoverBlocks.Clear();
        state.OfflinePartitions.Clear();
        // SE-2942's warm-start check: the markers name every unit's save, as a clean stop of the converted world would.
        UnitRef[] units =
        [
            .. state
                .Units.Values.OrderBy(row => row.Unit)
                .Select(row => new UnitRef(row.Unit, row.Epoch, state.UnitSaves[row.Unit].Stamp)),
        ];
        if (state.CleanShutdown != null)
            state.CleanShutdown = state.CleanShutdown with { Manifest = [], Units = units };
        if (state.LastShutdown != null)
            state.LastShutdown = state.LastShutdown with { Manifest = [], Units = units };
        return (partitions, archived);
    }

    /// <summary>
    /// SE-2942's <c>UnitStopsClean</c> on a stopped registry: an offline unit's parked save, a final save its owner wrote
    /// at the row's epoch after the stop began, or the save the stop before named, unchanged since.
    /// </summary>
    private static double Setting(RegistryState state, string key, double fallback) =>
        double.TryParse(
            state.HandoverConfig.GetValueOrDefault(key),
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out double value
        )
            ? value
            : fallback;

    private static bool StopsClean(RegistryState state, UnitRow row, UnitSave save) =>
        row.Offline
        || (
            state.ShutdownStarted is { } started
            && save.Received > started
            && save.Epoch == row.Epoch
        )
        || (
            state.LastShutdown?.Units?.FirstOrDefault(x => x.Unit == row.Unit) is { } named
            && named.Stamp == save.Stamp
            && named.Epoch == row.Epoch
        );

    /// <summary>
    /// SE-2944: a unit its owner held at the clean stop (SE-2942 saved it) is parked, as an unload parks it: no node
    /// holds anything after the conversion, and placement loads it near a player.
    /// </summary>
    private static int ParkOwnedUnits(RegistryState state)
    {
        int parked = 0;
        foreach (UnitRow row in state.Units.Values.Where(row => !row.Offline))
        {
            UnitSave save = state.UnitSaves[row.Unit];
            row.Offline = true;
            row.Owner = OfflineOwner;
            row.Epoch = row.Next;
            row.Next++;
            row.Grant = null;
            row.Unload = 0;
            row.Probing = false;
            row.Tell.Clear();
            row.Sphere = save.Sphere ?? row.Sphere;
            state.Units.Touch(row.Unit);
            parked++;
        }
        return parked;
    }

    /// <summary>SE-2944: the converted units' ledgers, as their owner would report them (SE-2941's UnitLedgers): the World
    /// Authority counts them while the units are offline.</summary>
    private static void KeepLedgers(RegistryState state, List<ConvertedLedger> ledgers)
    {
        foreach (ConvertedLedger ledger in ledgers)
            state.UnitLedgers[ledger.Unit] = new UnitLedger
            {
                Unit = ledger.Unit,
                Usage = ledger.Usage,
                SafeZones = ledger.SafeZones,
                Antennas = ledger.Antennas,
                Spheres = ledger.Spheres,
                Npc = ledger.Npc,
                Encounters = ledger.Encounters,
            };
    }

    /// <summary>SE-2944: every client with a body to look for: its character home, or the row a running SE-2940 build
    /// reported, which is newer.</summary>
    private static Dictionary<ulong, (long Identity, long Entity)> Clients(RegistryState state)
    {
        var clients = state.CharacterHomes.ToDictionary(
            x => x.Key,
            x => (x.Value.Identity, x.Value.Entity)
        );
        // A row is newer than the home a partition kept.
        foreach ((ulong client, CharacterUnitRow row) in state.CharacterUnits)
            if (row.Character != 0)
                clients[client] = (row.Identity, row.Character);
        return clients;
    }

    /// <summary>
    /// SE-2944: a character unit row (SE-2940) for every client whose living body was found (<see cref="Clients"/>),
    /// by its entity, else by its identity: the unit that carries it (the cockpit's or the grid's), or Carrier 0 and a
    /// CharacterSaves entry with the body's builder for a body alone. A client whose body is in no save gets no row: it
    /// takes the default route and the node restores a parked body (SE-854) or offers a respawn, as before. The game
    /// saves no dead body, so no row is dead. Returns the rows, the clients and the bodies no client names.
    /// </summary>
    private static (int Rows, int Clients, int Unclaimed) KeepCharacters(
        RegistryState state,
        ConvertedCharacter[] characters
    )
    {
        Dictionary<long, ConvertedCharacter> byEntity = characters
            .GroupBy(x => x.Entity)
            .ToDictionary(x => x.Key, x => x.First());
        Dictionary<long, ConvertedCharacter> byIdentity = characters
            .Where(x => x.Identity != 0)
            .GroupBy(x => x.Identity)
            .ToDictionary(x => x.Key, x => x.First());
        var claimed = new HashSet<long>();
        int kept = 0;
        Dictionary<ulong, (long Identity, long Entity)> clients = Clients(state);
        // The rows a running SE-2940 build reported name nodes and carriers of the partition world: all are written anew.
        // Since SE-2940 no partition holds a body: a body alone is only in its save here, and a body aboard a format 1
        // unit only in that unit's save. Those are kept as they are.
        Dictionary<ulong, CharacterUnitRow> oldRows = state.CharacterUnits.ToDictionary(
            x => x.Key,
            x => x.Value
        );
        Dictionary<ulong, CharacterSave> oldSaves = state.CharacterSaves.ToDictionary(
            x => x.Key,
            x => x.Value
        );
        state.CharacterUnits.Clear();
        state.CharacterSaves.Clear();
        foreach ((ulong client, (long Identity, long Entity) home) in clients)
        {
            ConvertedCharacter? body =
                byEntity.GetValueOrDefault(home.Entity)
                ?? byIdentity.GetValueOrDefault(home.Identity);
            if (body == null)
            {
                if (oldSaves.GetValueOrDefault(client) is { } save && save.Character == home.Entity)
                {
                    state.CharacterUnits[client] = new CharacterUnitRow
                    {
                        Identity = home.Identity,
                        Character = save.Character,
                    };
                    state.CharacterSaves[client] = save;
                    kept++;
                }
                else if (
                    oldRows.GetValueOrDefault(client) is { Carrier: not 0 } aboard
                    && aboard.Character == home.Entity
                    && state.Units.ContainsKey(aboard.Carrier)
                )
                {
                    state.CharacterUnits[client] = new CharacterUnitRow
                    {
                        Identity = home.Identity,
                        Character = aboard.Character,
                        Carrier = aboard.Carrier,
                    };
                    kept++;
                }
                continue;
            }
            claimed.Add(body.Entity);
            state.CharacterUnits[client] = new CharacterUnitRow
            {
                Identity = home.Identity,
                Character = body.Entity,
                Carrier = body.Unit,
            };
            // A body alone: a join with no node holding it loads it from here.
            if (body.Body != null)
                state.CharacterSaves[client] = new CharacterSave
                {
                    Character = body.Entity,
                    Body = body.Body,
                    At = body.BodyAt,
                };
        }
        return (
            claimed.Count + kept,
            clients.Count,
            characters.Count(x => !claimed.Contains(x.Entity))
        );
    }
}
