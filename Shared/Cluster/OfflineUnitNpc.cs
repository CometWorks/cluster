using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.World;
using VRage.Game;
using VRage.Game.ObjectBuilders.ComponentSystem;
using VRage.Utils;

namespace ClusterPlugin;

/// <summary>
/// SE-2941: the NPC census rows of offline units nobody has reported. The owner reports a unit's rows with its ledger
/// and the converter gives every unit the rows its offline partitions held; a unit the converter could not place
/// (its grids were in no offline row) or one an older build parked has none, and the census would miss its NPC grids
/// until it loads. Every node reads one such unit from its save every <c>npc.censusBackfillSeconds</c>: the Registry
/// lists them and keeps the first answer for the save it was read from.
/// </summary>
internal static class OfflineUnitNpc
{
    private const string Route = "/registry/unit-ledgers/npc";
    private static readonly string GatewayRoot = Environment
        .GetEnvironmentVariable("CLUSTER_GATEWAY_REGISTRY")
        ?.TrimEnd('/');
    private static DateTime m_next;
    private static Task m_read;
    private static long m_after;
    private static (long Unit, long Stamp, MyObjectBuilder_CubeGrid[] Builders)? m_pending;
    private static int m_kept;

    internal static string Describe() => $"npcCensusBackfill kept={m_kept} after={m_after}";

    /// <summary>Game thread, every frame from ClusterRuntime.</summary>
    internal static void Update()
    {
        if (
            GatewayRoot == null
            || !ClusterRuntime.IsClustered
            || ClusterRuntime.IsWorldAuthority
            || MySession.Static?.Ready != true
            || m_read?.IsCompleted == false
        )
            return;
        // The read is back: the rows need the session's identities and factions.
        if (m_pending is { } read)
        {
            m_pending = null;
            object[] rows = SavedRows(read.Builders);
            Dictionary<long, long> encounters = SavedEncounters(read.Builders);
            m_read = Task.Run(() => Post(read.Unit, read.Stamp, rows, encounters));
            return;
        }
        int seconds = ClusterConfig.GetInt("npc.censusBackfillSeconds");
        DateTime now = DateTime.UtcNow;
        if (seconds <= 0 || now < m_next)
            return;
        m_next = now.AddSeconds(seconds);
        m_read = Task.Run(Read);
    }

    /// <summary>Off the game thread: the save of the next unit without rows.</summary>
    private static void Read()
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
            if (missing.RootElement.GetArrayLength() == 0)
            {
                m_after = 0; // from the start again: a unit skipped for a newer save is listed again
                return;
            }
            JsonElement row = missing.RootElement[0];
            long unit = row.GetProperty("unit").GetInt64();
            m_after = unit;
            var saved = GhostGrids.FetchUnitSave(unit);
            if (saved.Builders != null && saved.Stamp == row.GetProperty("stamp").GetInt64())
                m_pending = (unit, saved.Stamp, saved.Builders);
        }
        catch (Exception exception)
        {
            MyLog.Default?.WriteLineAndConsole(
                "[ClusterPlugin] NPC census backfill: not read: "
                    + SecretRedactor.Redact(exception.Message)
            );
        }
    }

    private static void Post(long unit, long stamp, object[] npc, Dictionary<long, long> encounters)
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
                                npc,
                                encounters,
                            }
                        ),
                        Encoding.UTF8,
                        "application/json"
                    )
                )
                .GetAwaiter()
                .GetResult();
            response.EnsureSuccessStatusCode();
            m_kept++;
            MyLog.Default?.WriteLineAndConsole(
                $"[ClusterPlugin] NPC census backfill: unit {unit} (save {stamp}): {npc.Length} rows, {encounters.Count} encounters"
            );
        }
        catch (Exception exception)
        {
            MyLog.Default?.WriteLineAndConsole(
                $"[ClusterPlugin] NPC census backfill: unit {unit} not reported: "
                    + SecretRedactor.Redact(exception.Message)
            );
        }
    }

    /// <summary>
    /// Game thread: the census rows of a unit's saved grids, as <see cref="NpcCensusService.Rows"/> gives them for
    /// loaded ones. The big owners are counted from the blocks' owners as vanilla counts them; a grid holding the top
    /// part of a rotor, piston or hinge of another of the unit's grids is a subgrid and left out. The unvisited count
    /// is unknown, so 0 (a removal waits longer, never comes early); a drop has no deadline yet.
    /// </summary>
    internal static object[] SavedRows(IReadOnlyList<MyObjectBuilder_CubeGrid> grids)
    {
        var rows = new List<object>();
        // SE-2130: the record of a spawn may be on a subgrid. The rows with a big owner take it over.
        var spawns = grids.ToDictionary(grid => grid.EntityId, MesUnits.SpawnOf);
        string any = spawns.Values.FirstOrDefault(spawn => spawn != "") ?? "";
        foreach (MyObjectBuilder_CubeGrid grid in grids)
        {
            if (
                grids.Count > 1
                && grid.CubeBlocks.Any(block => block is MyObjectBuilder_AttachableTopBlockBase)
            )
                continue;
            var counts = new Dictionary<long, int>();
            foreach (MyObjectBuilder_CubeBlock block in grid.CubeBlocks)
                if (block.Owner != 0)
                    counts[block.Owner] = counts.GetValueOrDefault(block.Owner) + 1;
            int most = counts.Count == 0 ? 0 : counts.Values.Max();
            List<long> owners = counts.Where(x => x.Value == most).Select(x => x.Key).ToList();
            NpcCensusService.GridKind kind = NpcCensusService.KindOf(grid.EntityId, owners);
            if (kind == NpcCensusService.GridKind.Player)
                continue;
            var at = grid.PositionAndOrientation?.Position ?? default;
            bool drop =
                kind == NpcCensusService.GridKind.Unowned
                && grid.IsNpcSpawnedGrid
                && grid.CubeBlocks.Any(block =>
                    block.ComponentContainer?.Components?.Any(x =>
                        x.Component is MyObjectBuilder_ContainerDropComponent
                    ) == true
                );
            rows.Add(
                new
                {
                    id = grid.EntityId,
                    x = Math.Round(at.X),
                    y = Math.Round(at.Y),
                    z = Math.Round(at.Z),
                    u = 0.0,
                    k = NpcCensusService.Name(kind),
                    d = drop,
                    e = 0L,
                    m = kind == NpcCensusService.GridKind.Unowned ? ""
                    : spawns[grid.EntityId] != "" ? spawns[grid.EntityId]
                    : any,
                }
            );
        }
        return rows.ToArray();
    }

    /// <summary>The global encounters of a unit's saved grids; the deadline is unknown (0) until one loads.</summary>
    internal static Dictionary<long, long> SavedEncounters(
        IEnumerable<MyObjectBuilder_CubeGrid> grids
    )
    {
        var encounters = new Dictionary<long, long>();
        foreach (MyObjectBuilder_CubeGrid grid in grids)
        foreach (var data in grid.ComponentContainer?.Components ?? [])
            if (data.Component is MyObjectBuilder_GlobalEncounterComponent encounter)
                encounters[encounter.EncounterId] = 0;
        return encounters;
    }
}
