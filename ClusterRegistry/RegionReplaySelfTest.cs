using System.Text.Json;
using static ClusterRegistry.DirectGateway;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2195: the SE-2191 presence replay (clustering-plan tools/multi-region-affinity, grid.json from presence.py)
    /// through the real region tier with the deployed rule. Two hosts as in sim.py: "eu" (main, 6 nodes) and "far"
    /// (2 nodes). Owners are sim.py's stand-in: a partition's presence minutes per region. One pass per recorded
    /// minute; a second pass over the same minutes starts warm (ownership known). The files hold player Steam ids
    /// and stay out of the repo, so the section runs only when REGION_REPLAY names one or more grid.json files
    /// (path-separated).
    /// </summary>
    private static void TestRegionReplay()
    {
        string? files = Environment.GetEnvironmentVariable("REGION_REPLAY");
        if (string.IsNullOrEmpty(files))
        {
            Console.WriteLine(
                "self-test section region-replay: SKIPPED (REGION_REPLAY is not set)"
            );
            return;
        }
        Console.WriteLine(
            "region-replay: | input | pass | owners' cross-region min (far / eu) | visitors' cross-region min | moves/h | moves with players/h |"
        );
        Console.WriteLine("region-replay: |---|---|---|---|---|---|");
        foreach (string file in files.Split(Path.PathSeparator))
            RegionReplay(file);
    }

    private static void RegionReplay(string file)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(file));
        // minute -> player -> (region, partition or null)
        var grid = document
            .RootElement.GetProperty("grid")
            .EnumerateObject()
            .Select(m =>
                (
                    Minute: long.Parse(m.Name),
                    Players: m.Value.EnumerateObject()
                        .Select(p =>
                            (
                                Name: p.Name,
                                Region: p.Value[0].GetString()!,
                                Partition: p.Value[1].ValueKind == JsonValueKind.Null
                                    ? (ulong?)null
                                    : ulong.Parse(p.Value[1].GetString()!)
                            )
                        )
                        .ToArray()
                )
            )
            .OrderBy(m => m.Minute)
            .ToArray();

        string[] nodes = ["eu-0", "eu-1", "eu-2", "eu-3", "eu-4", "eu-5", "far-0", "far-1"];
        const ulong EuOwnerId = 1,
            FarOwnerId = 2,
            VisitorBase = 1_000_000_000;
        Dictionary<string, ulong> ids = [];
        ulong IdOf(string name) =>
            ids.TryGetValue(name, out ulong id)
                ? id
                : ids[name] =
                    name.StartsWith("visitor") ? VisitorBase + (ulong)ids.Count
                    : ulong.TryParse(name, out ulong steam) ? steam
                    : VisitorBase / 2 + (ulong)ids.Count;
        Dictionary<ulong, string> clientRegion = [];
        var inputs = new RegionInputs(
            [.. nodes.Select(n => n[..n.IndexOf('-')])],
            id => clientRegion.GetValueOrDefault(id),
            id => id == FarOwnerId ? "far" : "eu",
            "eu"
        );
        CostModel model = CostModel.Deployed();
        var state = new RegionAffinityState();
        Dictionary<ulong, string> node = [];
        Dictionary<ulong, int> index = [];
        Dictionary<ulong, Dictionary<string, long>> own = [];
        Dictionary<string, ulong> previous = [];
        DateTime start = new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        double hours = grid.Length / 60.0;

        for (int pass = 0; pass < 2; pass++)
        {
            long crossFar = 0,
                crossEu = 0,
                visitorCross = 0,
                moves = 0,
                movesWithPlayers = 0;
            foreach (var (minute, players) in grid)
            {
                DateTime now = start.AddMinutes(
                    minute - grid[0].Minute + pass * (grid.Length + 1440)
                );
                Dictionary<ulong, List<ulong>> clients = [];
                clientRegion.Clear();
                foreach (var (name, region, partition) in players)
                {
                    if (partition is not { } p)
                        continue;
                    ulong id = IdOf(name);
                    clientRegion[id] = region;
                    if (!node.ContainsKey(p))
                    {
                        // A new partition inherits the region of the player's last one, else the main host's,
                        // on that region's node with the fewest partitions.
                        string region0 =
                            previous.TryGetValue(name, out ulong last)
                            && node.TryGetValue(last, out string? at)
                                ? at[..at.IndexOf('-')]
                                : "eu";
                        node[p] = nodes
                            .Where(n => n.StartsWith(region0 + "-"))
                            .MinBy(n => node.Values.Count(v => v == n))!;
                        index[p] = index.Count;
                    }
                    previous[name] = p;
                    (clients.TryGetValue(p, out var list) ? list : clients[p] = []).Add(id);
                }
                PartitionInfo Part(ulong p) =>
                    RegionPart(
                        p,
                        1e5 * index[p],
                        1000,
                        [.. clients.GetValueOrDefault(p) ?? []],
                        own.TryGetValue(p, out var o)
                            ?
                            [
                                .. o.Select(x =>
                                    new[]
                                    {
                                        x.Key == "far" ? FarOwnerId : EuOwnerId,
                                        (ulong)x.Value,
                                    }
                                ),
                            ]
                            : null
                    );
                (PartitionReport Report, string Node)[] cluster =
                [
                    .. nodes.Select(n =>
                        (
                            new PartitionReport(
                                3000,
                                1000,
                                [.. node.Where(x => x.Value == n).Select(x => Part(x.Key))],
                                0,
                                50,
                                SimLoadSupported: true
                            ),
                            n
                        )
                    ),
                ];
                foreach (
                    RegionPlan plan in ChooseRegionPlans(
                        cluster,
                        model,
                        inputs,
                        state,
                        _ => true,
                        null,
                        null,
                        [],
                        now
                    )
                )
                {
                    state.Moved(
                        plan.Plan.Members.Select(m => m.Id),
                        plan.From,
                        plan.To,
                        plan.WithPlayers,
                        now
                    );
                    foreach (PartitionInfo member in plan.Plan.Members)
                        node[member.Id] = plan.Plan.Target;
                    moves++;
                    if (plan.WithPlayers)
                        movesWithPlayers++;
                }
                foreach (var (name, region, partition) in players)
                {
                    if (partition is not { } p)
                        continue;
                    bool visitor = name.StartsWith("visitor");
                    if (!visitor)
                    {
                        var o = own.TryGetValue(p, out var x) ? x : own[p] = [];
                        o[region] = o.GetValueOrDefault(region) + 1;
                    }
                    if (node[p].StartsWith(region + "-"))
                        continue;
                    if (visitor)
                        visitorCross++;
                    else if (region == "far")
                        crossFar++;
                    else
                        crossEu++;
                }
            }
            Console.WriteLine(
                $"region-replay: | {Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(file)))}/{Path.GetFileName(file)} | {(pass == 0 ? "cold" : "warm")}"
                    + $" | {crossFar} / {crossEu} | {visitorCross} | {moves / hours:F2} | {movesWithPlayers / hours:F2} |"
            );
        }
        Console.WriteLine(
            $"region-replay: {file}: {hours:F1} h, {ids.Count} players, {node.Count} partitions"
        );
    }
}
