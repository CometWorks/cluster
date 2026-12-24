using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using VRage.Game.Components;

namespace ClusterPlugin;

/// <summary>
/// SE-2911: respawning at a medical room or survival kit of a unit (Docs/GhostGrids.md, "Respawning in a unit"). A
/// unit's grids are in no partition, so the partitions' respawn lists never had them, and a converted world's offline
/// partitions still listed the rooms the converter moved into units: a respawn there waited on the respawn screen for a
/// room that no node would ever load.
///
/// - The node that simulates a unit reports the unit's points to the Registry (<see cref="Report"/>), only when they
///   change. The converter seeds them for an offline unit.
/// - The World Authority reads every unit's points from the Registry (<see cref="Poll"/>) and lists them with the offline
///   partitions' points, origin <c>unit:ID</c>, partition id the unit id, generation 1.
/// - A respawn arbitrated to <c>unit:ID</c> respawns at once when the unit is simulated on the player's node. Otherwise
///   the node summons the unit (<see cref="Summon"/>): placement loads it on the player's node or moves it there, and
///   the request stays pending until the unit is simulated here, or the player is shown the respawn screen again.
/// </summary>
internal static class UnitRespawns
{
    private const string OriginPrefix = "unit:";
    private static readonly HttpClient Gateway = ClusterHttp.Client(TimeSpan.FromSeconds(15));
    private static readonly string GatewayRoot = Environment
        .GetEnvironmentVariable("CLUSTER_GATEWAY_REGISTRY")
        ?.TrimEnd('/');
    private static readonly string Node =
        Environment.GetEnvironmentVariable("CLUSTER_NODE_ID") ?? string.Empty;
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static readonly object Sync = new();

    // Node: what the Registry has of each unit this node simulates. A change of only positions and oxygen levels (a
    // unit ship flying) is sent at most once a minute; any other change at once.
    private static readonly Dictionary<long, (string Shape, string Points, double At)> m_reported =
        new();
    private const double MotionReportMilliseconds = 60000;
    private static ClusterRespawnPoint[] m_points = Array.Empty<ClusterRespawnPoint>();
    private static readonly Dictionary<(long Unit, ulong Client), double> m_summoned = new();
    private static double m_next;
    private static int m_inFlight;
    private static long m_reports,
        m_polls,
        m_summons,
        m_failures;

    internal static bool IsUnitOrigin(string origin) =>
        origin != null && origin.StartsWith(OriginPrefix, StringComparison.Ordinal);

    internal static long UnitOfOrigin(string origin) =>
        IsUnitOrigin(origin)
        && long.TryParse(
            origin.AsSpan(OriginPrefix.Length),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out long unit
        )
            ? unit
            : 0;

    internal static void Install() => ClusterRuntime.AuthorizeRegistryClient(Gateway);

    /// <summary>World Authority: every unit's respawn points as the Registry has them.</summary>
    internal static ClusterRespawnPoint[] Points => Volatile.Read(ref m_points);

    /// <summary>The spawn block's grid is a unit grid this node doesn't simulate: a ghost, a shadow, or a stopped
    /// unit. Vanilla can't respawn a player there, so the node's own list leaves it out. Game thread.</summary>
    internal static bool NotSimulatedHere(long grid)
    {
        if (MyEntities.GetEntityById(grid) is not { } entity)
            return false;
        if (GhostGrids.IsGhost(entity))
            return true;
        long unit = UnitService.UnitOf(grid);
        return unit != 0 && !SimulatesNow(unit);
    }

    /// <summary>The unit <paramref name="respawnEntity"/> is a spawn block of when this node simulates that unit, else 0.
    /// Game thread.</summary>
    internal static long SimulatedUnitOf(long respawnEntity) =>
        MyEntities.TryGetEntityById(respawnEntity, out MyCubeBlock block)
        && block.CubeGrid != null
        && UnitService.UnitOf(block.CubeGrid.EntityId) is var unit and not 0
        && SimulatesNow(unit)
            ? unit
            : 0;

    private static bool SimulatesNow(long unit) =>
        UnitService.Owned().Exists(owned => owned.Unit == unit);

    /// <summary>Game thread, every second from <see cref="RespawnRegistryService.Update"/>.</summary>
    internal static void Update()
    {
        if (
            GatewayRoot == null
            || ClusterRuntime.LocalMilliseconds < m_next
            || Volatile.Read(ref m_inFlight) != 0
        )
            return;
        m_next = ClusterRuntime.LocalMilliseconds + 5000;
        if (ClusterRuntime.IsWorldAuthority)
            Poll();
        else
            Report();
    }

    /// <summary>
    /// Asks placement to bring <paramref name="unit"/> to this node for a respawn. At most every 5 s per unit and client; the
    /// pending respawn asks again on its retries, so a lost request costs one interval. SE-3063: a unit that stays in
    /// the home region doesn't come to another one; the Gateway then moves <paramref name="client"/>, the dead player,
    /// and its pending respawn to the unit. A preview names no client.
    /// </summary>
    internal static void Summon(long unit, ulong client = 0)
    {
        if (GatewayRoot == null)
            return;
        lock (Sync)
        {
            if (
                m_summoned.TryGetValue((unit, client), out double last)
                && ClusterRuntime.LocalMilliseconds - last < 5000
            )
                return;
            m_summoned[(unit, client)] = ClusterRuntime.LocalMilliseconds;
        }
        Interlocked.Increment(ref m_summons);
        Console.WriteLine($"[ClusterPlugin] respawn summons unit {unit} to {Node}");
        Task.Run(() =>
            Post(
                "/registry/units/summon?unit="
                    + unit.ToString(CultureInfo.InvariantCulture)
                    + "&node="
                    + Uri.EscapeDataString(Node)
                    + (
                        client == 0
                            ? ""
                            : "&client=" + client.ToString(CultureInfo.InvariantCulture)
                    ),
                null,
                "summons of unit " + unit
            )
        );
    }

    internal static object Status()
    {
        lock (Sync)
            return new
            {
                reported = m_reported.Count,
                points = Points.Length,
                reports = Interlocked.Read(ref m_reports),
                polls = Interlocked.Read(ref m_polls),
                summons = Interlocked.Read(ref m_summons),
                failures = Interlocked.Read(ref m_failures),
            };
    }

    private static void Report()
    {
        HashSet<long> owned = UnitService.Owned().Select(x => x.Unit).ToHashSet();
        var byUnit = owned.ToDictionary(unit => unit, _ => new List<ClusterRespawnPoint>());
        if (byUnit.Count != 0)
            foreach (MyRespawnComponent respawn in MyRespawnComponent.GetAllRespawns())
            {
                if (
                    respawn.Entity is not { Closed: false, CubeGrid: { } grid }
                    || !byUnit.TryGetValue(UnitService.UnitOf(grid.EntityId), out var points)
                )
                    continue;
                long unit = UnitService.UnitOf(grid.EntityId);
                ClusterRespawnPoint point = RespawnRegistryCodec.Sanitize(
                    RespawnRegistryService.PointOf(respawn, Node, (ulong)unit, 1),
                    out _
                );
                if (point != null)
                    points.Add(point);
            }
        double now = ClusterRuntime.LocalMilliseconds;
        var changed = new List<(long Unit, string Shape, string Points)>();
        lock (Sync)
        {
            foreach (long gone in m_reported.Keys.Where(unit => !owned.Contains(unit)).ToArray())
                m_reported.Remove(gone);
            foreach ((long unit, List<ClusterRespawnPoint> points) in byUnit)
            {
                ClusterRespawnPoint[] sorted = points
                    .OrderBy(point => point.RespawnEntityId)
                    .ToArray();
                string json = JsonSerializer.Serialize(sorted);
                string shape = JsonSerializer.Serialize(
                    sorted.Select(x => x with { OxygenLevel = 0, X = 0, Y = 0, Z = 0 })
                );
                if (
                    !m_reported.TryGetValue(unit, out var sent)
                    || sent.Shape != shape
                    || sent.Points != json && now - sent.At >= MotionReportMilliseconds
                )
                    changed.Add((unit, shape, json));
            }
        }
        if (changed.Count == 0)
            return;
        Interlocked.Exchange(ref m_inFlight, 1);
        Task.Run(() =>
        {
            try
            {
                string body = JsonSerializer.Serialize(
                    changed.Select(x => new { unit = x.Unit, points = x.Points })
                );
                if (
                    Post(
                        "/registry/units/respawns?node=" + Uri.EscapeDataString(Node),
                        body,
                        "respawn points of " + changed.Count + " units"
                    )
                )
                {
                    Interlocked.Increment(ref m_reports);
                    lock (Sync)
                        foreach ((long unit, string shape, string points) in changed)
                            m_reported[unit] = (shape, points, now);
                }
            }
            finally
            {
                Interlocked.Exchange(ref m_inFlight, 0);
            }
        });
    }

    private sealed record UnitPoints(long Unit, string Points);

    private static void Poll()
    {
        Interlocked.Exchange(ref m_inFlight, 1);
        Task.Run(() =>
        {
            try
            {
                string payload = Gateway
                    .GetStringAsync(GatewayRoot + "/registry/units/respawns")
                    .GetAwaiter()
                    .GetResult();
                var points = new List<ClusterRespawnPoint>();
                foreach (
                    UnitPoints unit in JsonSerializer.Deserialize<UnitPoints[]>(payload, Json)
                        ?? Array.Empty<UnitPoints>()
                )
                foreach (
                    ClusterRespawnPoint point in JsonSerializer.Deserialize<ClusterRespawnPoint[]>(
                        unit.Points,
                        Json
                    ) ?? Array.Empty<ClusterRespawnPoint>()
                )
                {
                    ClusterRespawnPoint sane = RespawnRegistryCodec.Sanitize(
                        point with
                        {
                            Origin =
                                OriginPrefix + unit.Unit.ToString(CultureInfo.InvariantCulture),
                            PartitionId = (ulong)unit.Unit,
                            Generation = 1,
                        },
                        out _
                    );
                    if (sane != null)
                        points.Add(sane);
                }
                Volatile.Write(ref m_points, points.ToArray());
                Interlocked.Increment(ref m_polls);
            }
            catch (Exception exception)
            {
                Interlocked.Increment(ref m_failures);
                Console.WriteLine(
                    "[ClusterPlugin] unit respawn points unreadable: "
                        + SecretRedactor.Redact(exception.Message)
                );
            }
            finally
            {
                Interlocked.Exchange(ref m_inFlight, 0);
            }
        });
    }

    private static bool Post(string path, string body, string what)
    {
        try
        {
            using HttpResponseMessage response = Gateway
                .PostAsync(
                    GatewayRoot + path,
                    new StringContent(body ?? string.Empty, Encoding.UTF8, "application/json")
                )
                .GetAwaiter()
                .GetResult();
            if (response.IsSuccessStatusCode)
                return true;
            Console.WriteLine("[ClusterPlugin] " + what + " answered " + (int)response.StatusCode);
        }
        catch (Exception exception)
        {
            Console.WriteLine(
                "[ClusterPlugin] " + what + " failed: " + SecretRedactor.Redact(exception.Message)
            );
        }
        Interlocked.Increment(ref m_failures);
        return false;
    }
}
