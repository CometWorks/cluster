using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using VRage.Utils;

namespace ClusterPlugin;

/// <summary>
/// SE-2945: the grids of offline units for the lists that show parked ships (the Alt-F10 Entity List, its PCU tab and
/// cycling, <c>!grids list</c>). The owner reports the rows of a unit (<see cref="OfflineGridRows"/>) for the save it
/// parks it with; every node reads the rows of an offline unit that has none, or whose bags (SE-3227) or MES facts (SE-2130) aren't known, from its save, one unit every
/// <c>offline.gridBackfillSeconds</c> (an older build parked it, or the converter made it). The lists read them with
/// <see cref="FetchAsync"/>.
/// </summary>
internal static class OfflineUnitGrids
{
    private const string Route = "/registry/units/offline/grids";
    private static readonly string GatewayRoot = Environment
        .GetEnvironmentVariable("CLUSTER_GATEWAY_REGISTRY")
        ?.TrimEnd('/');
    private static DateTime m_next;
    private static Task m_backfill;
    private static long m_after;

    /// <summary>Any thread: the owner's rows and bags of the save it parked <paramref name="unit"/> with.</summary>
    internal static void Report(
        long unit,
        long stamp,
        object[] grids,
        double[][] bags,
        GhostGrids.UnitKeep keep,
        MesUnits.Facts npc
    )
    {
        if (GatewayRoot != null && grids != null)
            Task.Run(() => Post(unit, stamp, grids, bags, keep, npc, "parked"));
    }

    private static void Post(
        long unit,
        long stamp,
        object[] grids,
        double[][] bags,
        GhostGrids.UnitKeep keep,
        MesUnits.Facts npc,
        string how
    )
    {
        try
        {
            using HttpResponseMessage response = ClusterRuntime
                .RegistryClient.PostAsync(
                    GatewayRoot + Route,
                    new StringContent(
                        JsonSerializer.Serialize(
                            new
                            {
                                unit,
                                stamp,
                                grids,
                                bags,
                                keep,
                                npc = npc == null
                                    ? null
                                    : new
                                    {
                                        stay = npc.Stay,
                                        spawns = npc.Spawns,
                                        faction = npc.Faction,
                                    },
                            }
                        ),
                        Encoding.UTF8,
                        "application/json"
                    )
                )
                .GetAwaiter()
                .GetResult();
            response.EnsureSuccessStatusCode();
            MyLog.Default?.WriteLineAndConsole(
                $"[ClusterPlugin] offline grids of unit {unit} ({how}, save {stamp}): {grids.Length}"
            );
        }
        catch (Exception exception)
        {
            MyLog.Default?.WriteLineAndConsole(
                $"[ClusterPlugin] offline grids of unit {unit} not reported: "
                    + SecretRedactor.Redact(exception.Message)
            );
        }
    }

    /// <summary>Game thread, every frame from ClusterRuntime: starts a backfill pass when one is due.</summary>
    internal static void Update()
    {
        if (
            !ClusterRuntime.IsClustered
            || GatewayRoot == null
            || Sandbox.Game.World.MySession.Static?.Ready != true
        )
            return;
        DateTime now = DateTime.UtcNow;
        if (now < m_next || m_backfill?.IsCompleted == false)
            return;
        m_next = now.AddSeconds(ClusterConfig.GetInt("offline.gridBackfillSeconds"));
        m_backfill = Task.Run(Backfill);
    }

    /// <summary>Off the game thread: the rows of one offline unit that has none, read from its save. Two nodes reading
    /// the same unit is harmless, the Registry keeps the first answer.</summary>
    private static void Backfill()
    {
        try
        {
            string text = ClusterRuntime
                .RegistryClient.GetStringAsync(
                    GatewayRoot
                        + Route
                        + "/missing?limit=1&after="
                        + m_after.ToString(CultureInfo.InvariantCulture)
                )
                .GetAwaiter()
                .GetResult();
            using JsonDocument missing = JsonDocument.Parse(text);
            foreach (JsonElement row in missing.RootElement.EnumerateArray())
            {
                long unit = row.GetProperty("unit").GetInt64();
                m_after = unit;
                var saved = GhostGrids.FetchUnitSave(unit);
                if (saved.Builders != null && saved.Stamp == row.GetProperty("stamp").GetInt64())
                    Post(
                        unit,
                        saved.Stamp,
                        OfflineGridRows.Rows(saved.Builders),
                        OfflineGridRows.Bags(saved.Loose),
                        GhostGrids.KeepOf(saved.Builders),
                        MesUnits.Of(saved.Builders, saved.Loose),
                        "read from its save"
                    );
            }
        }
        catch (Exception exception)
        {
            MyLog.Default?.WriteLineAndConsole(
                "[ClusterPlugin] offline unit grids not read: "
                    + SecretRedactor.Redact(exception.Message)
            );
        }
    }

    /// <summary>Any thread: the grids of the offline units of one big owner or all.</summary>
    internal static async Task<AdminMenuService.OfflineGrids> FetchAsync(
        HttpClient client,
        long? owner
    )
    {
        string query = owner is { } id
            ? "?owner=" + id.ToString(CultureInfo.InvariantCulture)
            : string.Empty;
        return Parse(
            await client.GetStringAsync(GatewayRoot + Route + query).ConfigureAwait(false)
        );
    }

    /// <summary>The route's answer: <c>{unknown, grids: [{unit, grid: {id, n, l, b, x, y, z, o, m}}]}</c>.</summary>
    internal static AdminMenuService.OfflineGrids Parse(string text)
    {
        using JsonDocument document = JsonDocument.Parse(text);
        var grids = new List<AdminMenuService.OfflineGrid>();
        foreach (JsonElement row in document.RootElement.GetProperty("grids").EnumerateArray())
        {
            JsonElement grid = row.GetProperty("grid");
            grids.Add(
                new AdminMenuService.OfflineGrid(
                    grid.GetProperty("id").GetInt64(),
                    grid.GetProperty("n").GetString(),
                    grid.GetProperty("l").GetBoolean(),
                    grid.GetProperty("b").GetInt32(),
                    grid.GetProperty("x").GetDouble(),
                    grid.GetProperty("y").GetDouble(),
                    grid.GetProperty("z").GetDouble(),
                    grid.TryGetProperty("o", out JsonElement owners)
                    && owners.ValueKind == JsonValueKind.Array
                        ? owners.EnumerateArray().Select(o => o.GetInt64()).ToArray()
                        : Array.Empty<long>(),
                    grid.TryGetProperty("m", out JsonElement mass)
                    && mass.ValueKind == JsonValueKind.Number
                        ? mass.GetDouble()
                        : null,
                    row.TryGetProperty("unit", out JsonElement unit)
                    && unit.ValueKind == JsonValueKind.Number
                        ? unit.GetInt64()
                        : 0
                )
            );
        }
        return new AdminMenuService.OfflineGrids(
            grids.ToArray(),
            document.RootElement.TryGetProperty("unknown", out JsonElement unknown)
            && unknown.ValueKind == JsonValueKind.Number
                ? unknown.GetInt32()
                : 0
        );
    }
}
