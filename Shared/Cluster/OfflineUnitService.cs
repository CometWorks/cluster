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
using SpaceEngineers.Game.Entities.Blocks.SafeZone;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-2941: offline units in the World Authority's ledgers: the block-limit usage, the safe zones that were on and the
/// antennas of an unloaded unit's grids stay in the PCU ledger, the safe zone ledger, the antenna graph and the jump
/// obstacles while no node has the grids.
///
/// - The node that simulates a unit reports the unit's facts to the Registry (<see cref="Report"/>,
///   <c>POST /registry/unit-ledgers?node=</c>): usage per builder, safe zones that are on, the antennas' proxies and the
///   grids' spheres. A change of usage, zones, antennas or grids goes at once, a change of only positions at most once a
///   minute, and once more when the unit is parked (<see cref="Final"/>).
/// - The World Authority reads the facts of the offline units every 5 s (<see cref="Poll"/>,
///   <c>GET /registry/unit-ledgers</c>) and merges them as it merges the offline partitions' rows. Their antennas have
///   the origin <c>unit:ID</c> and <see cref="PausedMark"/> after the grid's name; a laser or a remote terminal that
///   needs one loads the unit (<see cref="RequestLoad"/>).
/// </summary>
internal static class OfflineUnitService
{
    private const string OriginPrefix = "unit:";

    /// <summary>SE-3262: after the name of an offline unit in the players' list of remote grids: it answers no script until
    /// it is loaded, which Control and Terminal do.</summary>
    internal const string PausedMark = " (paused)";
    private const double MotionReportMilliseconds = 60000;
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

    // Node: what the Registry has of each unit this node simulates.
    private static readonly Dictionary<
        long,
        (string Shape, string Full, double At, Ledger Ledger)
    > m_reported = new();

    // World Authority: the offline units' facts from the last poll.
    private static BuilderUsage[] m_usage = Array.Empty<BuilderUsage>();
    private static SafeZoneLedgerService.Zone[] m_safeZones =
        Array.Empty<SafeZoneLedgerService.Zone>();
    private static AntennaGraphEntry[] m_antennas = Array.Empty<AntennaGraphEntry>();
    private static double[][] m_spheres = Array.Empty<double[]>();
    private static int m_units;
    private static readonly Dictionary<long, double> m_loadAsked = new();

    private static double m_next;
    private static int m_inFlight;
    private static long m_reports,
        m_polls,
        m_loads,
        m_failures;

    /// <summary>SE-2021: one builder's blocks in one offline unit, the registry's OfflineUsage.</summary>
    internal sealed record BuilderUsage(
        [property: System.Text.Json.Serialization.JsonPropertyName("i")] long Builder,
        [property: System.Text.Json.Serialization.JsonPropertyName("p")] int Pcu,
        [property: System.Text.Json.Serialization.JsonPropertyName("b")] int Blocks,
        [property: System.Text.Json.Serialization.JsonPropertyName("t")]
            Dictionary<string, int> Types
    );

    internal sealed record Ledger(
        long Unit,
        string Usage,
        string SafeZones,
        string Antennas,
        double[][] Spheres,
        string Npc = "[]",
        string Encounters = "{}"
    );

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

    internal static string OriginOf(long unit) =>
        OriginPrefix + unit.ToString(CultureInfo.InvariantCulture);

    /// <summary>An antenna graph origin that no node simulates: an offline unit.</summary>
    internal static bool IsOffline(string origin) => IsUnitOrigin(origin);

    internal static void Install() => ClusterRuntime.AuthorizeRegistryClient(Gateway);

    /// <summary>World Authority: the offline units' block-limit usage.</summary>
    internal static BuilderUsage[] Usage()
    {
        lock (Sync)
            return m_usage;
    }

    /// <summary>World Authority: the offline units' safe zones that were on.</summary>
    internal static SafeZoneLedgerService.Zone[] SafeZones()
    {
        lock (Sync)
            return m_safeZones;
    }

    /// <summary>World Authority: the offline units' antennas, origin <c>unit:ID</c>.</summary>
    internal static AntennaGraphEntry[] AntennaEntries()
    {
        lock (Sync)
            return m_antennas;
    }

    /// <summary>World Authority, any thread: the bounds of every offline unit grid that touches <paramref name="box"/>.</summary>
    internal static List<BoundingBoxD> MemberBoxes(BoundingBoxD box)
    {
        double[][] spheres;
        lock (Sync)
            spheres = m_spheres;
        var boxes = new List<BoundingBoxD>();
        foreach (double[] s in spheres)
        {
            var member = new BoundingBoxD(
                new Vector3D(s[0] - s[3], s[1] - s[3], s[2] - s[3]),
                new Vector3D(s[0] + s[3], s[1] + s[3], s[2] + s[3])
            );
            if (member.Intersects(box))
                boxes.Add(member);
        }
        return boxes;
    }

    /// <summary>Game thread, every frame from ClusterRuntime: the owner's report, the World Authority's poll.</summary>
    internal static void Update()
    {
        if (
            !ClusterRuntime.IsClustered
            || GatewayRoot == null
            || ClusterRuntime.LocalMilliseconds < m_next
            || Volatile.Read(ref m_inFlight) != 0
            || Sandbox.Game.World.MySession.Static?.Ready != true
        )
            return;
        m_next = ClusterRuntime.LocalMilliseconds + 5000;
        try
        {
            if (ClusterRuntime.IsWorldAuthority)
                Poll();
            else
                Report();
        }
        catch (Exception exception)
        {
            Interlocked.Increment(ref m_failures);
            Console.WriteLine(
                "[ClusterPlugin] unit ledgers failed: " + SecretRedactor.Redact(exception.Message)
            );
        }
    }

    /// <summary>Game thread: the facts of every unit this node simulates, as the offline row of a partition has them.</summary>
    internal static List<Ledger> Capture()
    {
        HashSet<long> owned = UnitService.Owned().Select(x => x.Unit).ToHashSet();
        var grids = new Dictionary<long, List<MyCubeGrid>>();
        if (owned.Count != 0)
            foreach (MyCubeGrid grid in MyEntities.GetEntities().OfType<MyCubeGrid>())
            {
                long unit = UnitService.UnitOf(grid.EntityId);
                if (unit == 0 || !owned.Contains(unit) || grid.MarkedForClose)
                    continue;
                if (!grids.TryGetValue(unit, out List<MyCubeGrid> list))
                    grids[unit] = list = new List<MyCubeGrid>();
                list.Add(grid);
            }
        ILookup<long, AntennaGraphEntry> antennas = AntennaGraphService.CaptureByGrid();
        return grids.Select(x => Of(x.Key, x.Value, antennas)).ToList();
    }

    private static Ledger Of(
        long unit,
        List<MyCubeGrid> list,
        ILookup<long, AntennaGraphEntry> antennasByGrid
    )
    {
        object[] usage = OfflineGridRows.Usage(
            list.SelectMany(grid => grid.GetBlocks())
                .Select(block =>
                    (block.BuiltBy, block.BlockDefinition, block.ComponentStack.IsFunctional)
                )
        );
        SafeZoneLedgerService.Zone[] zones = list.SelectMany(grid =>
                grid.GetFatBlocks()
                    .OfType<MySafeZoneBlock>()
                    .Where(block => block.m_safeZoneManager?.SafeZoneEntityId is { } id && id != 0)
                    .Select(SafeZoneLedgerService.Zone.Of)
            )
            .OrderBy(zone => zone.Block)
            .ToArray();
        AntennaGraphEntry[] antennas = list.SelectMany(grid => antennasByGrid[grid.EntityId])
            .OrderBy(entry => entry.AntennaEntityId)
            .ToArray();
        double[][] spheres = list.OrderBy(grid => grid.EntityId)
            .Select(grid =>
            {
                BoundingSphereD volume = grid.PositionComp.WorldVolume;
                return new[] { volume.Center.X, volume.Center.Y, volume.Center.Z, volume.Radius };
            })
            .ToArray();
        // SE-2941: the unit's NPC census rows and encounters, as an offline partition's row had them, so the census
        // counts a unit's NPC grids and keeps their unvisited seconds and drop deadlines across flips and unloads.
        return new Ledger(
            unit,
            JsonSerializer.Serialize(usage),
            JsonSerializer.Serialize(zones),
            JsonSerializer.Serialize(antennas),
            spheres,
            JsonSerializer.Serialize(NpcCensusService.Rows(list)),
            JsonSerializer.Serialize(EncounterDirectorService.DeadlinesIn(list))
        );
    }

    /// <summary>
    /// SE-3263, game thread: the unit's facts at the moment it is parked, before its grids close. The regular report is
    /// up to a minute old, and a drone in flight is kilometers further by then. The returned call sends them from any
    /// thread; it has to end before the unit is offered, since the Registry takes no report of an offline unit.
    /// </summary>
    internal static Action Final(long unit, List<MyCubeGrid> grids)
    {
        if (GatewayRoot == null)
            return () => { };
        Ledger ledger = Of(unit, grids, AntennaGraphService.CaptureByGrid());
        // What Report keeps in the graph until the World Authority has the offline unit's antennas.
        lock (Sync)
            m_reported[unit] = ("", "", ClusterRuntime.LocalMilliseconds, ledger);
        return () => Post([ledger]);
    }

    /// <summary>What of the NPC rows doesn't change while the grids only move or wait: the ids, kinds, drop deadlines and MES spawns.
    /// Unvisited seconds and positions go with the motion reports.</summary>
    internal static string NpcShape(string npc)
    {
        using JsonDocument rows = JsonDocument.Parse(npc);
        return string.Join(
            ",",
            rows.RootElement.EnumerateArray()
                .Select(row =>
                    row.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture)
                    + ":"
                    + row.GetProperty("k").GetString()
                    + ":"
                    + row.GetProperty("e").GetInt64().ToString(CultureInfo.InvariantCulture)
                    // MES writes its record a moment after the grid is there.
                    + ":"
                    + (row.TryGetProperty("m", out JsonElement spawn) ? spawn.GetString() : "")
                )
        );
    }

    private static void Report()
    {
        foreach (long unit in RemoteUse.CaptureUnits())
            Summon(unit, Node, "remote use");
        List<Ledger> ledgers = Capture();
        double now = ClusterRuntime.LocalMilliseconds;
        var changed = new List<(Ledger Ledger, string Shape, string Full)>();
        lock (Sync)
        {
            HashSet<long> current = ledgers.Select(x => x.Unit).ToHashSet();
            foreach (long gone in m_reported.Keys.Where(unit => !current.Contains(unit)).ToArray())
            {
                // An unloaded unit's antennas stay in this node's report until the World Authority has read them from
                // the Registry, so the graph doesn't blink. A flip's new owner reports them itself.
                if (UnitService.StateOf(gone).Role == UnitNodeState.Parked)
                    AntennaGraphService.RetainOffline(
                        JsonSerializer.Deserialize<AntennaGraphEntry[]>(
                            m_reported[gone].Ledger.Antennas
                        )
                    );
                m_reported.Remove(gone);
            }
            foreach (Ledger ledger in ledgers)
            {
                // Shape: what doesn't change when the unit only moves (the antennas by id, the grids by count).
                string shape =
                    ledger.Usage
                    + "|"
                    + ledger.SafeZones
                    + "|"
                    + string.Join(
                        ",",
                        (
                            JsonSerializer.Deserialize<AntennaGraphEntry[]>(ledger.Antennas)
                            ?? Array.Empty<AntennaGraphEntry>()
                        ).Select(x => x.AntennaEntityId)
                    )
                    + "|"
                    + ledger.Spheres.Length
                    + "|"
                    + ledger.Encounters
                    + "|"
                    + NpcShape(ledger.Npc);
                string full =
                    shape
                    + "|"
                    + ledger.Antennas
                    + "|"
                    + JsonSerializer.Serialize(ledger.Spheres)
                    + "|"
                    + ledger.Npc;
                if (
                    !m_reported.TryGetValue(ledger.Unit, out var sent)
                    || sent.Shape != shape
                    || sent.Full != full && now - sent.At >= MotionReportMilliseconds
                )
                    changed.Add((ledger, shape, full));
            }
        }
        if (changed.Count == 0)
            return;
        Interlocked.Exchange(ref m_inFlight, 1);
        Task.Run(() =>
        {
            try
            {
                if (!Post(changed.Select(x => x.Ledger)))
                    return;
                lock (Sync)
                    foreach ((Ledger ledger, string shape, string full) in changed)
                        m_reported[ledger.Unit] = (shape, full, now, ledger);
            }
            finally
            {
                Interlocked.Exchange(ref m_inFlight, 0);
            }
        });
    }

    /// <summary>Any thread: sends the ledgers to the Registry; false when it didn't take them.</summary>
    private static bool Post(IEnumerable<Ledger> ledgers)
    {
        try
        {
            string body = JsonSerializer.Serialize(
                ledgers.Select(x => new
                {
                    unit = x.Unit,
                    usage = x.Usage,
                    safeZones = x.SafeZones,
                    antennas = x.Antennas,
                    spheres = x.Spheres,
                    npc = JsonSerializer.Deserialize<JsonElement>(x.Npc),
                    encounters = JsonSerializer.Deserialize<JsonElement>(x.Encounters),
                })
            );
            using HttpResponseMessage response = Gateway
                .PostAsync(
                    GatewayRoot + "/registry/unit-ledgers?node=" + Uri.EscapeDataString(Node),
                    new StringContent(body, Encoding.UTF8, "application/json")
                )
                .GetAwaiter()
                .GetResult();
            if (response.IsSuccessStatusCode)
            {
                Interlocked.Increment(ref m_reports);
                return true;
            }
            Interlocked.Increment(ref m_failures);
            Console.WriteLine(
                "[ClusterPlugin] unit ledgers report answered " + (int)response.StatusCode
            );
        }
        catch (Exception exception)
        {
            Interlocked.Increment(ref m_failures);
            Console.WriteLine(
                "[ClusterPlugin] unit ledgers report failed: "
                    + SecretRedactor.Redact(exception.Message)
            );
        }
        return false;
    }

    private sealed record Row(
        long Unit,
        string Usage,
        string SafeZones,
        string Antennas,
        double[][] Spheres
    );

    /// <summary>The unit's zones. A row from before SE-3048 has no zone centers and stays as it is until the unit loads,
    /// so the center of the unit's largest grid stands in: a station's zone is off by the size of the station.</summary>
    internal static SafeZoneLedgerService.Zone[] ReadZones(string json, double[][] spheres)
    {
        double[] largest = (spheres ?? Array.Empty<double[]>())
            .Where(x => x is { Length: 4 })
            .MaxBy(x => x[3]);
        return (
            JsonSerializer.Deserialize<SafeZoneLedgerService.Zone[]>(json)
            ?? Array.Empty<SafeZoneLedgerService.Zone>()
        )
            .Select(zone =>
                zone.Center == null && largest != null
                    ? zone.At(new Vector3D(largest[0], largest[1], largest[2]))
                    : zone
            )
            .ToArray();
    }

    private static void Poll()
    {
        Interlocked.Exchange(ref m_inFlight, 1);
        Task.Run(() =>
        {
            try
            {
                string payload = Gateway
                    .GetStringAsync(GatewayRoot + "/registry/unit-ledgers")
                    .GetAwaiter()
                    .GetResult();
                Row[] rows = JsonSerializer.Deserialize<Row[]>(payload, Json) ?? Array.Empty<Row>();
                var usage = new List<BuilderUsage>();
                var zones = new List<SafeZoneLedgerService.Zone>();
                var antennas = new List<AntennaGraphEntry>();
                var spheres = new List<double[]>();
                foreach (Row row in rows)
                {
                    // One unreadable row loses only its own facts.
                    try
                    {
                        if (row.Usage is { Length: > 2 })
                            usage.AddRange(
                                JsonSerializer.Deserialize<BuilderUsage[]>(row.Usage)
                                    ?? Array.Empty<BuilderUsage>()
                            );
                        if (row.SafeZones is { Length: > 2 })
                            zones.AddRange(ReadZones(row.SafeZones, row.Spheres));
                        if (row.Antennas is { Length: > 2 })
                            foreach (
                                AntennaGraphEntry entry in JsonSerializer.Deserialize<AntennaGraphEntry[]>(
                                    row.Antennas
                                ) ?? Array.Empty<AntennaGraphEntry>()
                            )
                            {
                                AntennaGraphEntry paused = entry with
                                {
                                    Origin = OriginOf(row.Unit),
                                    Builder = AntennaGraphCodec.MarkName(entry.Builder, PausedMark),
                                };
                                AntennaGraphCodec.ReadBuilderShared(paused);
                                antennas.Add(paused);
                            }
                        spheres.AddRange(
                            (row.Spheres ?? Array.Empty<double[]>()).Where(x => x is { Length: 4 })
                        );
                    }
                    catch (Exception exception)
                    {
                        Interlocked.Increment(ref m_failures);
                        Console.WriteLine(
                            "[ClusterPlugin] offline unit "
                                + row.Unit
                                + " ledger unreadable: "
                                + SecretRedactor.Redact(exception.Message)
                        );
                    }
                }
                bool antennasChanged;
                lock (Sync)
                {
                    if (rows.Length != m_units)
                        Console.WriteLine(
                            "[ClusterPlugin] unit ledgers: "
                                + rows.Length
                                + " offline unit(s), "
                                + antennas.Count
                                + " retained antenna(s), "
                                + zones.Count
                                + " safe zone(s)"
                        );
                    AntennaGraphEntry[] next = antennas
                        .GroupBy(x => x.AntennaEntityId)
                        .Select(x => x.First())
                        .OrderBy(x => x.AntennaEntityId)
                        .ToArray();
                    antennasChanged = !next.SequenceEqual(m_antennas);
                    m_units = rows.Length;
                    m_usage = usage.ToArray();
                    m_safeZones = zones.ToArray();
                    m_antennas = next;
                    m_spheres = spheres.ToArray();
                }
                Interlocked.Increment(ref m_polls);
                if (antennasChanged)
                    AntennaGraphService.RequestPublish();
            }
            catch (Exception exception)
            {
                Interlocked.Increment(ref m_failures);
                Console.WriteLine(
                    "[ClusterPlugin] unit ledgers unreadable: "
                        + SecretRedactor.Redact(exception.Message)
                );
            }
            finally
            {
                Interlocked.Exchange(ref m_inFlight, 0);
            }
        });
    }

    /// <summary>
    /// Asks placement to load the offline unit of <paramref name="origin"/> on <paramref name="node"/> (a laser or a
    /// remote terminal reaching one of its antennas). At most every 15 s per unit; whoever still needs it asks again.
    /// </summary>
    internal static void RequestLoad(string origin, string node, string reason)
    {
        long unit = UnitOfOrigin(origin);
        if (GatewayRoot == null || unit == 0)
            return;
        lock (Sync)
        {
            double now = ClusterRuntime.LocalMilliseconds;
            if (m_loadAsked.TryGetValue(unit, out double last) && now - last < 15000)
                return;
            m_loadAsked[unit] = now;
        }
        Interlocked.Increment(ref m_loads);
        Console.WriteLine($"[ClusterPlugin] offline unit {unit} load on {node} for {reason}");
        GhostGrids.RegistryWrite(() =>
        {
            try
            {
                using HttpResponseMessage response = Gateway
                    .PostAsync(
                        GatewayRoot
                            + "/registry/units/load?unit="
                            + unit.ToString(CultureInfo.InvariantCulture)
                            + "&node="
                            + Uri.EscapeDataString(node ?? string.Empty),
                        new StringContent(reason)
                    )
                    .GetAwaiter()
                    .GetResult();
                if (!response.IsSuccessStatusCode)
                    Console.WriteLine(
                        "[ClusterPlugin] offline unit "
                            + unit
                            + " load answered "
                            + (int)response.StatusCode
                    );
            }
            catch (Exception exception)
            {
                Interlocked.Increment(ref m_failures);
                Console.WriteLine(
                    "[ClusterPlugin] offline unit "
                        + unit
                        + " load failed: "
                        + SecretRedactor.Redact(exception.Message)
                );
            }
        });
    }

    /// <summary>
    /// Asks placement to bring <paramref name="unit"/> to <paramref name="node"/> and hold it there for
    /// <c>unit.summonSeconds</c>: a remote pull of one of its grids, or a remote use that still lasts. At most every 30 s
    /// per unit, a third of the default hold.
    /// </summary>
    /// <returns>The node the unit goes to, which is another one for a unit that stays in the home region (SE-3063);
    /// null when that isn't known.</returns>
    internal static Task<string> Summon(long unit, string node, string reason)
    {
        if (GatewayRoot == null || unit == 0)
            return Task.FromResult<string>(null);
        lock (Sync)
        {
            double now = ClusterRuntime.LocalMilliseconds;
            if (m_summoned.TryGetValue(unit, out var last) && now - last.At < 30000)
                return last.To;
            Task<string> to = Task.Run(() => PostSummons(unit, node, reason));
            m_summoned[unit] = (now, to);
            foreach (
                long old in m_summoned
                    .Where(x => now - x.Value.At > 120000)
                    .Select(x => x.Key)
                    .ToArray()
            )
                m_summoned.Remove(old);
            Interlocked.Increment(ref m_summons);
            Console.WriteLine($"[ClusterPlugin] unit {unit} summoned to {node} for {reason}");
            return to;
        }
    }

    private static string PostSummons(long unit, string node, string reason)
    {
        try
        {
            using HttpResponseMessage response = Gateway
                .PostAsync(
                    GatewayRoot
                        + "/registry/units/summon?unit="
                        + unit.ToString(CultureInfo.InvariantCulture)
                        + "&node="
                        + Uri.EscapeDataString(node ?? string.Empty),
                    new StringContent(reason)
                )
                .GetAwaiter()
                .GetResult();
            if (!response.IsSuccessStatusCode)
                Console.WriteLine(
                    "[ClusterPlugin] unit " + unit + " summons answered " + (int)response.StatusCode
                );
            else
                return JsonSerializer
                    .Deserialize<JsonElement>(
                        response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                    )
                    .GetProperty("node")
                    .GetString();
        }
        catch (Exception exception)
        {
            Interlocked.Increment(ref m_failures);
            Console.WriteLine(
                "[ClusterPlugin] unit "
                    + unit
                    + " summons failed: "
                    + SecretRedactor.Redact(exception.Message)
            );
        }
        return null;
    }

    private static readonly Dictionary<long, (double At, Task<string> To)> m_summoned = new();
    private static long m_summons;

    internal static object Status()
    {
        lock (Sync)
            return new
            {
                offlineUnits = m_units,
                usage = m_usage.Length,
                safeZones = m_safeZones.Length,
                antennas = m_antennas.Length,
                spheres = m_spheres.Length,
                reported = m_reported.Count,
                reports = Interlocked.Read(ref m_reports),
                polls = Interlocked.Read(ref m_polls),
                loads = Interlocked.Read(ref m_loads),
                summons = Interlocked.Read(ref m_summons),
                failures = Interlocked.Read(ref m_failures),
            };
    }
}
