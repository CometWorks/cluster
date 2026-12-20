using System.Text.Json;

namespace ClusterRegistry;

/// <summary>
/// SE-2882: the Registry half of the offline unit converter (Docs/GhostGrids.md, "Converting a world"), on a stopped
/// cluster's registry directory, never on a running Gateway's:
///
/// - <c>--convert-units plan REGISTRY_DIR PLAN_JSON</c> writes the current save of every partition (the clean
///   shutdown's manifest and the offline partitions' Finals) for <c>MagnetarWorld to-units</c>;
/// - <c>--convert-units apply REGISTRY_DIR OUTPUT_DIR</c> takes its output: every grid group becomes an offline unit
///   row with its auto-save, the rewritten partition saves replace the files at each location the catalogue names,
///   offline partitions keep only the members left, and the registry is stamped unit format 1.
///
/// Both refuse a registry without a clean shutdown (a running or crashed cluster) or one already converted. Take a
/// backup first: apply changes registry.db and the save files in place.
/// </summary>
internal sealed partial class GatewayRegistry
{
    /// <summary>The unit format this build reads: 1, grids converted into offline units (SE-2882).</summary>
    internal const int UnitFormatKnown = 1;

    private sealed record ConvertPlanSave(
        string Id,
        ulong Partition,
        long Generation,
        long Sequence,
        bool Offline,
        string[] Locations,
        string Checksum
    );

    private sealed record ConvertedSave(
        string Id,
        string File,
        string Checksum,
        long Size,
        int Entities,
        long[] Members,
        double[][] MemberSpheres
    );

    private sealed record ConvertResult(bool DryRun, ConvertedSave[] Saves, string[] Problems);

    private sealed record ConvertedUnit(
        long Unit,
        ulong Partition,
        long[] Grids,
        double[] Sphere,
        string Body,
        string? Respawns = null
    );

    private static readonly JsonSerializerOptions ConvertJson = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    internal static int ConvertUnits(string[] args)
    {
        if (args.Length != 3 || args[0] is not ("plan" or "apply"))
        {
            Console.Error.WriteLine(
                "usage: --convert-units plan REGISTRY_DIR PLAN_JSON | apply REGISTRY_DIR OUTPUT_DIR"
            );
            return 2;
        }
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
        if (state.UnitFormat != 0)
            throw new InvalidOperationException(
                $"The registry is already in unit format {state.UnitFormat}"
            );
        return args[0] == "plan"
            ? ConvertPlan(state, args[2])
            : ConvertApply(store, state, args[2]);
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
                    save.Checksum
                )
            );
        }
        File.WriteAllText(
            planPath,
            JsonSerializer.Serialize(
                new { saves, problems },
                new JsonSerializerOptions { WriteIndented = true }
            )
        );
        Console.WriteLine(
            $"plan: {saves.Count} saves ({saves.Count(x => x.Offline)} offline, {empty} empty skipped), {problems.Count} problems -> {planPath}"
        );
        foreach (string problem in problems)
            Console.Error.WriteLine("problem: " + problem);
        return problems.Count == 0 ? 0 : 1;
    }

    /// <summary>SE-2911: a converted unit's respawn points: the grid half's, each replaced by the point its offline
    /// partition captured when there is one (that one knows power and oxygen).</summary>
    private static string? UnitPoints(
        string? converted,
        Dictionary<long, System.Text.Json.Nodes.JsonNode> captured
    )
    {
        if (
            converted is not { Length: > 2 }
            || System.Text.Json.Nodes.JsonNode.Parse(converted)
                is not System.Text.Json.Nodes.JsonArray points
        )
            return null;
        return new System.Text.Json.Nodes.JsonArray([
            .. points.Select(point =>
                (
                    captured.TryGetValue(RespawnEntityOf(point), out var known) ? known : point
                )?.DeepClone()
            ),
        ]).ToJsonString();
    }

    private static int ConvertApply(RegistryStore store, RegistryState state, string output)
    {
        ConvertResult result =
            JsonSerializer.Deserialize<ConvertResult>(
                File.ReadAllText(Path.Combine(output, "result.json")),
                ConvertJson
            ) ?? throw new InvalidDataException("No result.json in " + output);
        if (result.DryRun)
            throw new InvalidOperationException("The output is a dry run's");
        if (result.Problems.Length != 0)
            throw new InvalidOperationException(
                "The grid half reported problems; fix them first: "
                    + string.Join("; ", result.Problems)
            );
        // Every source still the one the grid half read: nothing changed the world since the plan.
        foreach (ConvertedSave converted in result.Saves)
            if (!state.Saves.ContainsKey(converted.Id))
                throw new InvalidOperationException(converted.Id + " is no longer catalogued");

        // SE-2911: the respawn points the offline partitions captured, by medical room: the units their grids become
        // take them over, and the rows keep only the points of the members left.
        var captured = new Dictionary<long, System.Text.Json.Nodes.JsonNode>();
        foreach (OfflinePartition row in state.OfflinePartitions.Values)
            if (
                row.RespawnPoints is { Length: > 2 }
                && System.Text.Json.Nodes.JsonNode.Parse(row.RespawnPoints)
                    is System.Text.Json.Nodes.JsonArray points
            )
                foreach (System.Text.Json.Nodes.JsonNode? point in points)
                    if (point != null)
                        captured[RespawnEntityOf(point)] = point;

        int files = 0,
            dropped = 0;
        foreach (ConvertedSave converted in result.Saves)
        {
            SaveRegistration save = state.Saves[converted.Id];
            byte[] bytes = File.ReadAllBytes(Path.Combine(output, "saves", converted.File));
            var rewritten = new HashSet<string>();
            foreach (string location in save.Locations.Where(File.Exists))
            {
                string temporary = location + ".convert-" + Guid.NewGuid().ToString("N");
                File.WriteAllBytes(temporary, bytes);
                File.Move(temporary, location, overwrite: true);
                rewritten.Add(location);
            }
            if (rewritten.Count == 0)
                throw new InvalidOperationException(
                    converted.Id + ": no location of it exists here"
                );
            files += rewritten.Count;
            // A copy this host can't reach still holds the grids: it is no longer a copy of the save.
            dropped += save.Locations.Count - rewritten.Count;
            state.Saves[converted.Id] = save with
            {
                Locations = rewritten,
                Checksum = converted.Checksum,
                SizeBytes = converted.Size,
                Entities = converted.Entities,
                // The characters' home stamps stay valid: characters keep their partitions.
                HomeStamps = save.HomeStamps,
                LocationHolders = save
                    .LocationHolders.Where(pair => rewritten.Contains(pair.Key))
                    .ToDictionary(),
            };
            if (
                state.OfflinePartitions.Values.FirstOrDefault(row =>
                    $"{row.Save.Partition}:{row.Save.Generation}:{row.Save.Sequence}"
                    == converted.Id
                ) is
                { } offline
            )
            {
                var left = converted.Members.ToHashSet();
                offline.Members = converted.Members;
                offline.MemberSpheres = converted.MemberSpheres;
                offline.Grids = offline.Grids?.Where(grid => left.Contains(grid.Id)).ToArray();
                offline.RespawnPoints = PointsOfGrids(offline.RespawnPoints, left);
            }
        }

        long units = 0;
        long wall = DateTime.UtcNow.Ticks;
        foreach (string line in File.ReadLines(Path.Combine(output, "units.jsonl")))
        {
            ConvertedUnit unit =
                JsonSerializer.Deserialize<ConvertedUnit>(line, ConvertJson)
                ?? throw new InvalidDataException("Empty unit line");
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
                RespawnPoints = UnitPoints(unit.Respawns, captured),
            };
            byte[] body = Convert.FromBase64String(unit.Body);
            state.UnitSaves[unit.Unit] = new UnitSave
            {
                Unit = unit.Unit,
                Node = "",
                Epoch = 1,
                Stamp = wall,
                WallTicks = wall,
                Grids = unit.Grids.Length,
                Body = unit.Body,
                Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(body)),
                Sphere = unit.Sphere,
            };
            units++;
        }
        // A converted world's grids are all offline units: placement loads them near players.
        state.HandoverConfig["unit.placement"] = "true";
        state.UnitFormat = 1;
        store.Write(state);
        store.Checkpoint();
        Console.WriteLine(
            $"applied: {units} offline units, {result.Saves.Length} partition saves rewritten ({files} files, {dropped} unreachable copies dropped), unit format 1, unit.placement on"
        );
        return 0;
    }
}
