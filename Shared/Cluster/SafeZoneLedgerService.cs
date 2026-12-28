using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using SpaceEngineers.Game.Entities.Blocks.SafeZone;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-2477: every safe zone block on the cluster whose zone is on, so a plugin can cap them per player or faction. A node
/// sees only the blocks it simulates. Regular nodes report theirs once a second, the World Authority adds the zones the
/// offline units held when they were unloaded (<see cref="OfflineUnitService.SafeZones"/>) and replicates the merge, the
/// way the PCU ledger does for block limits. A report and a publish carry only what changed
/// (<see cref="NodeZones"/>).
/// <para>
/// A zone is on while its block has a zone entity (<c>MySafeZoneComponent.SafeZoneEntityId</c>), whether it is still
/// activating or waits for power. Vanilla removes the zone when the block stops working or runs out of zone chips; such a
/// block is off here too. Admin zones have no block and are not listed.
/// </para>
/// <para>
/// Each zone is listed under its block id, so a block two nodes report during a unit flip, or a node and an offline
/// unit's row while the unit loads, counts once. The merge can be a report cycle behind: a zone switched on at another node in the
/// last second or two may be missing. A plugin counts its own node's zones live (<see cref="Local"/>), so the window is
/// only between nodes. A node that has not received a merge yet answers <see cref="Known"/> false.
/// </para>
/// </summary>
public static class SafeZoneLedgerService
{
    private const string Subsystem = "safezones";
    private const int MaxZonesPerReport = 4096;

    /// <summary>As the PCU ledger's: a dead node's last report drops out of the merge after this.</summary>
    private const double ReportExpiryMilliseconds = 30000;

    internal const string OfflineOrigin = "offline:partitions";

    /// <summary>The zone settings one report may carry; what is over goes in the next one.</summary>
    internal const int MaxReportXml = 128 * 1024;

    /// <summary>Room for the rows of every zone and the settings above, escaped.</summary>
    internal const int MaxReportLength = 2 * 1024 * 1024;

    /// <summary>The settings of one zone. In JSON a character can take six, and a report has to stay under
    /// <see cref="MaxReportLength"/>, or the World Authority refuses it again and again.</summary>
    internal const int MaxZoneXml = MaxReportLength / 8;

    /// <summary>A burst of zone changes makes one report per this many milliseconds.</summary>
    private const double MinReportGap = 100;

    private static readonly object Sync = new object();

    /// <summary>What each node has on, and the offline units under <see cref="OfflineOrigin"/>.</summary>
    private static Dictionary<string, OriginState> m_origins = new(StringComparer.Ordinal);
    private static readonly string Node =
        Environment.GetEnvironmentVariable("CLUSTER_NODE_ID") ?? string.Empty;

    private static readonly ReportSource Source = new();
    private static readonly ReportSource OfflineSource = new();
    private static bool m_known;
    private static volatile bool m_full = true;
    private static long m_reportedGeneration;
    private static double m_lastReport;

    /// <summary>A safe zone block whose zone is on: its block id, the block's owner, its builder and the zone's center,
    /// rounded to a meter so a station that settles doesn't report again and again. The center is null in a row from a
    /// build before SE-3048.</summary>
    public sealed record Zone(
        [property: JsonPropertyName("i")] long Block,
        [property: JsonPropertyName("o")] long Owner,
        [property: JsonPropertyName("b")] long Builder,
        [property:
            JsonPropertyName("x"),
            JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)
        ]
            double? X = null,
        [property:
            JsonPropertyName("y"),
            JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)
        ]
            double? Y = null,
        [property:
            JsonPropertyName("z"),
            JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)
        ]
            double? Z = null
    )
    {
        [JsonIgnore]
        internal Vector3D? Center => X is { } x && Y is { } y && Z is { } z ? new(x, y, z) : null;

        internal Zone At(Vector3D center) =>
            center.IsValid()
                ? this with
                {
                    X = Math.Round(center.X),
                    Y = Math.Round(center.Y),
                    Z = Math.Round(center.Z),
                }
                : this;

        /// <summary>The row of a block whose zone is on. The game centers the zone on the block.</summary>
        internal static Zone Of(MySafeZoneBlock block) =>
            new Zone(block.EntityId, block.OwnerId, block.BuiltBy).At(
                block.PositionComp.GetPosition()
            );
    }

    /// <summary>
    /// One origin's zones, from a node to the World Authority and on to every node. It holds what changed since the
    /// sender's report <see cref="Base"/> (0: everything), so a receiver that missed one notices and asks for a full
    /// report. <paramref name="Zones"/> null means nothing changed.
    /// </summary>
    public sealed record NodeZones(string Origin, Zone[] Zones)
    {
        [JsonInclude]
        internal long Revision { get; init; }

        [JsonInclude]
        internal long Base { get; init; }

        /// <summary>Every block with an enabled zone, so the others are gone. A block without settings in
        /// <see cref="Copies"/> keeps those the receiver has. In a full report that means they follow.</summary>
        [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        internal long[] Blocks { get; init; }

        /// <summary>The settings that are new or changed.</summary>
        [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        internal BlockZoneReplicas.Image[] Copies { get; init; }
    }

    public sealed record Snapshot(NodeZones[] Nodes)
    {
        /// <summary>The nodes whose next report has to be a full one: the World Authority missed one of theirs.</summary>
        [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        internal string[] Want { get; init; }

        /// <summary><see cref="Nodes"/> is everything the World Authority has, so other origins are gone.</summary>
        [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        internal bool All { get; init; }
    }

    /// <summary>The sending end: remembers what the receiver has and makes the next report from the difference.</summary>
    internal sealed class ReportSource
    {
        // A restarted process never continues at a revision of the one before.
        private long revision = DateTime.UtcNow.Ticks;
        private Zone[] zones;
        private readonly Dictionary<long, BlockZoneReplicas.Image> sent = new();
        private readonly HashSet<long> refused = new();

        /// <summary><paramref name="more"/>: settings were left out for the size, so report again soon.</summary>
        internal NodeZones Next(
            string origin,
            Zone[] rows,
            BlockZoneReplicas.Image[] images,
            bool full,
            out bool more
        )
        {
            if (full)
            {
                sent.Clear();
                zones = null;
            }
            foreach (var image in images.Where(image => image.Xml.Length > MaxZoneXml))
                if (refused.Add(image.Block))
                    Console.WriteLine(
                        $"[ClusterPlugin] safe zone of block {image.Block} is not enforced on other nodes: "
                            + $"{image.Xml.Length} characters of settings, at most {MaxZoneXml}"
                    );
            images = images.Where(image => image.Xml.Length <= MaxZoneXml).ToArray();
            BlockZoneReplicas.Image[] changed = images
                .Where(image => !sent.TryGetValue(image.Block, out var had) || had != image)
                .ToArray();
            var blocks = images.Select(image => image.Block).ToHashSet();
            long[] gone = sent.Keys.Where(block => !blocks.Contains(block)).ToArray();
            more = false;
            if (
                changed.Length == 0
                && gone.Length == 0
                && zones != null
                && zones.SequenceEqual(rows)
            )
                return new NodeZones(origin, null) { Revision = revision, Base = revision };
            int size = 0,
                count = 0;
            while (
                count < changed.Length
                && (count == 0 || size + changed[count].Xml.Length <= MaxReportXml)
            )
                size += changed[count++].Xml.Length;
            more = count < changed.Length;
            foreach (long block in gone)
                sent.Remove(block);
            foreach (var image in changed.Take(count))
                sent[image.Block] = image;
            zones = rows;
            long before = revision++;
            return new NodeZones(origin, rows)
            {
                Revision = revision,
                Base = full ? 0 : before,
                Blocks = blocks.ToArray(),
                Copies = changed.Take(count).ToArray(),
            };
        }
    }

    /// <summary>The receiving end: one origin's zones as its reports built them up.</summary>
    internal sealed class OriginState
    {
        internal double Received;
        internal Zone[] Zones = Array.Empty<Zone>();
        internal Dictionary<long, BlockZoneReplicas.Image> Copies = new();
        private long[] blocks = Array.Empty<long>();
        private long revision;

        /// <summary>False when a report before this one is missing: only a full one helps.</summary>
        internal bool Apply(NodeZones report)
        {
            if (report.Base != 0 && report.Revision == revision)
                return true;
            if (report.Base != 0 && report.Base != revision)
                return false;
            var copies = new Dictionary<long, BlockZoneReplicas.Image>();
            foreach (long block in report.Blocks)
                if (Copies.TryGetValue(block, out var kept))
                    copies[block] = kept;
            foreach (BlockZoneReplicas.Image image in report.Copies)
                copies[image.Block] = image;
            Copies = copies;
            blocks = report.Blocks;
            Zones = report.Zones;
            revision = report.Revision;
            return true;
        }

        internal NodeZones Full(string origin) =>
            new(origin, Zones)
            {
                Revision = revision,
                Blocks = blocks,
                Copies = Copies.Values.ToArray(),
            };
    }

    internal static void Install()
    {
        BlockZoneReplicas.Install();
        GlobalStateChannel.RegisterAuthorityHandler(Subsystem, ReceiveReport);
        GlobalStateChannel.RegisterReplicaHandler(Subsystem, Apply);
        GlobalStateChannel.RegisterSnapshot(Subsystem, CurrentSnapshot, Apply);
    }

    public static void Update()
    {
        if (!ClusterRuntime.IsClustered || MySession.Static?.Ready != true)
            return;
        if (!ClusterRuntime.IsWorldAuthority)
            BlockZoneReplicas.Update();
        double now = ClusterRuntime.LocalMilliseconds;
        if (now < m_lastReport + (BlockZoneReplicas.Changed ? MinReportGap : 1000))
            return;
        BlockZoneReplicas.Changed = false;
        m_lastReport = now;
        if (ClusterRuntime.IsWorldAuthority)
        {
            // SE-2941: the offline units'. An offline row can't change, and a failed poll keeps the last rows.
            PublishOffline(OfflineUnitService.SafeZones());
            DropExpired(now);
            return;
        }
        // A new World Authority has none of this node's reports.
        long generation = ClusterRuntime.AuthorityGeneration;
        bool full = m_full || generation != m_reportedGeneration;
        m_full = false;
        m_reportedGeneration = generation;
        NodeZones report = Source.Next(
            Node,
            Local(),
            BlockZoneReplicas.Capture(MaxZonesPerReport),
            full,
            out bool more
        );
        if (!GlobalStateChannel.SendRequest(Subsystem, JsonSerializer.Serialize(report)))
            m_full = true;
        else if (more)
            BlockZoneReplicas.Changed = true;
    }

    /// <summary>True once this node has a merge to answer from: always on the World Authority, on a node after its first
    /// snapshot. Not clustered, there is nothing remote to know.</summary>
    public static bool Known
    {
        get
        {
            if (!ClusterRuntime.IsClustered || ClusterRuntime.IsWorldAuthority)
                return true;
            lock (Sync)
                return m_known;
        }
    }

    /// <summary>Game thread: the zones that are on among the blocks this node simulates.</summary>
    public static Zone[] Local()
    {
        var zones = new List<Zone>();
        foreach (MySafeZone zone in MySessionComponentSafeZones.SafeZones)
            if (
                zone.SafeZoneBlockId != 0
                && MyEntities.TryGetEntityById(zone.SafeZoneBlockId, out MySafeZoneBlock block)
                && !GhostGrids.IsGhost(block.CubeGrid)
                && block.m_safeZoneManager?.SafeZoneEntityId == zone.EntityId
            )
                zones.Add(Zone.Of(block));
        return zones.Take(MaxZonesPerReport).ToArray();
    }

    /// <summary>The zones that are on at the other nodes and in offline units, once per block. Any thread.</summary>
    public static (long Block, long Owner, long Builder)[] Remote() =>
        RemoteZones().Select(zone => (zone.Block, zone.Owner, zone.Builder)).ToArray();

    /// <summary>SE-3048: as <see cref="Remote"/>, with each zone's center, null where it isn't known.</summary>
    public static (long Block, long Owner, long Builder, Vector3D? Center)[] RemoteCenters() =>
        RemoteZones().Select(zone => (zone.Block, zone.Owner, zone.Builder, zone.Center)).ToArray();

    private static List<Zone> RemoteZones()
    {
        var seen = new HashSet<long>();
        var zones = new List<Zone>();
        lock (Sync)
            foreach ((string origin, OriginState state) in m_origins)
            {
                if (string.Equals(origin, Node, StringComparison.Ordinal))
                    continue;
                foreach (Zone zone in state.Zones)
                    if (seen.Add(zone.Block))
                        zones.Add(zone);
            }
        return zones;
    }

    public static object Status()
    {
        lock (Sync)
            return new
            {
                node = Node,
                known = Known,
                nodes = m_origins
                    .OrderBy(entry => entry.Key, StringComparer.Ordinal)
                    .Select(entry => new { origin = entry.Key, zones = entry.Value.Zones })
                    .ToArray(),
            };
    }

    private static void ReceiveReport(string origin, string payload)
    {
        NodeZones report = Read(payload) with { Origin = origin };
        lock (Sync)
        {
            bool known = m_origins.TryGetValue(origin, out OriginState state);
            state ??= new OriginState();
            if ((!known && report.Base != 0) || !state.Apply(report))
            {
                Publish(new Snapshot(Array.Empty<NodeZones>()) { Want = new[] { origin } });
                return;
            }
            state.Received = ClusterRuntime.LocalMilliseconds;
            m_origins[origin] = state;
            if (report.Zones != null)
                Publish(new Snapshot(new[] { report }));
        }
    }

    private static void PublishOffline(Zone[] zones)
    {
        lock (Sync)
        {
            if (!m_origins.TryGetValue(OfflineOrigin, out OriginState state))
            {
                if (zones.Length == 0)
                    return;
                m_origins[OfflineOrigin] = state = new OriginState { Received = double.MaxValue };
            }
            NodeZones report = OfflineSource.Next(
                OfflineOrigin,
                zones,
                Array.Empty<BlockZoneReplicas.Image>(),
                full: false,
                out _
            );
            if (report.Zones == null)
                return;
            report = report with { Base = 0 };
            state.Apply(report);
            Publish(new Snapshot(new[] { report }));
        }
    }

    private static void DropExpired(double now)
    {
        lock (Sync)
            foreach (
                string stale in m_origins
                    .Where(entry => now - entry.Value.Received >= ReportExpiryMilliseconds)
                    .Select(entry => entry.Key)
                    .ToArray()
            )
            {
                m_origins.Remove(stale);
                Console.WriteLine("[ClusterPlugin] safe zone report expired origin=" + stale);
                Publish(new Snapshot(new[] { new OriginState().Full(stale) }));
            }
    }

    /// <summary>Under <see cref="Sync"/>, so the nodes get an origin's reports in the order they were applied here.</summary>
    private static void Publish(Snapshot snapshot)
    {
        if (GlobalStateChannel.PublishWaits(Subsystem))
            snapshot = Everything() with { Want = snapshot.Want };
        GlobalStateChannel.Publish(Subsystem, JsonSerializer.Serialize(snapshot));
    }

    private static Snapshot Everything() =>
        new(m_origins.Select(entry => entry.Value.Full(entry.Key)).ToArray()) { All = true };

    private static void Apply(string payload)
    {
        Snapshot snapshot =
            JsonSerializer.Deserialize<Snapshot>(payload)
            ?? throw new InvalidOperationException("Invalid safe zone snapshot");
        if (snapshot.Want?.Contains(Node) == true)
        {
            m_full = true;
            BlockZoneReplicas.Changed = true;
        }
        bool missed = false;
        BlockZoneReplicas.Image[] copies;
        lock (Sync)
        {
            Dictionary<string, OriginState> before = m_origins;
            if (snapshot.All)
            {
                m_origins = new Dictionary<string, OriginState>(StringComparer.Ordinal);
                m_known = true;
            }
            foreach (NodeZones report in snapshot.Nodes)
            {
                // The state before, also under a snapshot: it may list zones whose settings are still on their way.
                if (!before.TryGetValue(report.Origin, out OriginState state))
                    state = new OriginState();
                m_origins[report.Origin] = state;
                missed |= !state.Apply(report);
            }
            copies = m_origins
                .Where(entry => entry.Key != Node)
                .SelectMany(entry => entry.Value.Copies.Values)
                .ToArray();
        }
        BlockZoneReplicas.Receive(copies);
        if (missed)
            GlobalStateChannel.RequestResync(Subsystem);
    }

    internal static NodeZones Read(string payload)
    {
        if (payload == null || payload.Length > MaxReportLength)
            throw new InvalidOperationException("Invalid safe zone report");
        NodeZones report =
            JsonSerializer.Deserialize<NodeZones>(payload)
            ?? throw new InvalidOperationException("Invalid safe zone report");
        if (
            string.IsNullOrEmpty(report.Origin)
            || report.Origin.Length > 128
            || (
                report.Zones == null
                    ? report.Base == 0 || report.Base != report.Revision
                    : report.Zones.Length > MaxZonesPerReport
                        || report.Zones.Any(zone => zone == null)
                        || report.Blocks == null
                        || report.Blocks.Length > MaxZonesPerReport
                        || report.Copies == null
                        || report.Copies.Length > report.Blocks.Length
                        || report.Copies.Any(image =>
                            image == null || string.IsNullOrEmpty(image.Xml)
                        )
            )
        )
            throw new InvalidOperationException("Invalid safe zone report");
        return report;
    }

    private static string CurrentSnapshot()
    {
        lock (Sync)
            return JsonSerializer.Serialize(Everything());
    }
}
