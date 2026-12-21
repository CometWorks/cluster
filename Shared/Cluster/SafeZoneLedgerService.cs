using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using SpaceEngineers.Game.Entities.Blocks.SafeZone;

namespace ClusterPlugin;

/// <summary>
/// SE-2477: every safe zone block on the cluster whose zone is on, so a plugin can cap them per player or faction. A node
/// sees only the blocks it simulates. Regular nodes report theirs once a second, the World Authority adds the zones the
/// offline partitions held at their freeze (<see cref="OfflinePartitionService.SafeZones"/>) and replicates the merge, the
/// way the PCU ledger does for block limits.
/// <para>
/// A zone is on while its block has a zone entity (<c>MySafeZoneComponent.SafeZoneEntityId</c>), whether it is still
/// activating or waits for power. Vanilla removes the zone when the block stops working or runs out of zone chips; such a
/// block is off here too. Admin zones have no block and are not listed.
/// </para>
/// <para>
/// Each zone is listed under its block id, so a block two nodes report during a handover, or a node and an offline row
/// while a partition loads, counts once. The merge can be a report cycle behind: a zone switched on at another node in the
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

    private static readonly object Sync = new object();
    private static readonly Dictionary<string, StampedReport> Reports = new(StringComparer.Ordinal);
    private static readonly string Node =
        Environment.GetEnvironmentVariable("CLUSTER_NODE_ID") ?? string.Empty;

    private static Zone[] m_offline = Array.Empty<Zone>();
    private static Dictionary<string, Zone[]> m_merged = new(StringComparer.Ordinal);
    private static string m_snapshot;
    private static double m_nextReport;

    /// <summary>A safe zone block whose zone is on: its block id, the block's owner and its builder.</summary>
    public sealed record Zone(
        [property: JsonPropertyName("i")] long Block,
        [property: JsonPropertyName("o")] long Owner,
        [property: JsonPropertyName("b")] long Builder
    );

    public sealed record NodeZones(string Origin, Zone[] Zones)
    {
        [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        internal BlockZoneReplicas.Image[] Copies { get; init; }
    }

    public sealed record Snapshot(NodeZones[] Nodes);

    private sealed record StampedReport(
        double Received,
        Zone[] Zones,
        BlockZoneReplicas.Image[] Copies = null
    );

    internal static void Install()
    {
        BlockZoneReplicas.Install();
        GlobalStateChannel.RegisterAuthorityHandler(Subsystem, ReceiveReport);
        GlobalStateChannel.RegisterReplicaHandler(Subsystem, ApplySnapshot);
        GlobalStateChannel.RegisterSnapshot(Subsystem, CurrentSnapshot, ApplySnapshot);
    }

    public static void Update()
    {
        if (!ClusterRuntime.IsClustered || MySession.Static?.Ready != true)
            return;
        if (!ClusterRuntime.IsWorldAuthority)
            BlockZoneReplicas.Update();
        if (ClusterRuntime.LocalMilliseconds < m_nextReport && !BlockZoneReplicas.Changed)
            return;
        BlockZoneReplicas.Changed = false;
        m_nextReport = ClusterRuntime.LocalMilliseconds + 1000;
        if (ClusterRuntime.IsWorldAuthority)
        {
            // SE-2941: and the offline units'.
            Zone[] offline = OfflinePartitionService
                .SafeZones()
                .Concat(OfflineUnitService.SafeZones())
                .ToArray();
            lock (Sync)
            {
                Reports[Node] = new StampedReport(
                    ClusterRuntime.LocalMilliseconds,
                    Array.Empty<Zone>()
                );
                m_offline = offline;
            }
            PublishMerged();
        }
        else
            GlobalStateChannel.SendRequest(
                Subsystem,
                JsonSerializer.Serialize(
                    new NodeZones(Node, Local()) { Copies = BlockZoneReplicas.Capture() }
                )
            );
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
                return m_snapshot != null;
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
                zones.Add(new Zone(block.EntityId, block.OwnerId, block.BuiltBy));
        return zones.Take(MaxZonesPerReport).ToArray();
    }

    /// <summary>The zones that are on at the other nodes and in offline partitions, once per block. Any thread.</summary>
    public static (long Block, long Owner, long Builder)[] Remote()
    {
        var seen = new HashSet<long>();
        var zones = new List<(long, long, long)>();
        lock (Sync)
            foreach ((string origin, Zone[] list) in m_merged)
            {
                if (string.Equals(origin, Node, StringComparison.Ordinal))
                    continue;
                foreach (Zone zone in list)
                    if (seen.Add(zone.Block))
                        zones.Add((zone.Block, zone.Owner, zone.Builder));
            }
        return zones.ToArray();
    }

    public static object Status()
    {
        lock (Sync)
            return new
            {
                node = Node,
                known = Known,
                nodes = m_merged
                    .OrderBy(entry => entry.Key, StringComparer.Ordinal)
                    .Select(entry => new { origin = entry.Key, zones = entry.Value })
                    .ToArray(),
            };
    }

    private static void ReceiveReport(string origin, string payload)
    {
        NodeZones report = Read(payload);
        lock (Sync)
            Reports[origin] = new StampedReport(
                ClusterRuntime.LocalMilliseconds,
                report.Zones,
                report.Copies
            );
        PublishMerged();
    }

    private static void PublishMerged()
    {
        string payload;
        lock (Sync)
        {
            double now = ClusterRuntime.LocalMilliseconds;
            foreach (
                string stale in Reports
                    .Where(entry => now - entry.Value.Received >= ReportExpiryMilliseconds)
                    .Select(entry => entry.Key)
                    .ToArray()
            )
            {
                Reports.Remove(stale);
                Console.WriteLine("[ClusterPlugin] safe zone report expired origin=" + stale);
            }
            m_merged = Reports.ToDictionary(
                entry => entry.Key,
                entry => entry.Value.Zones,
                StringComparer.Ordinal
            );
            // An offline row can't change, and a failed poll keeps the last rows: never expires
            if (m_offline.Length != 0)
                m_merged[OfflineOrigin] = m_offline;
            payload = JsonSerializer.Serialize(
                new Snapshot(
                    m_merged
                        .OrderBy(entry => entry.Key, StringComparer.Ordinal)
                        .Select(entry => new NodeZones(entry.Key, entry.Value)
                        {
                            Copies = Reports.TryGetValue(entry.Key, out var report)
                                ? report.Copies
                                : null,
                        })
                        .ToArray()
                )
            );
            if (payload == m_snapshot)
                return;
            m_snapshot = payload;
        }
        GlobalStateChannel.Publish(Subsystem, payload);
    }

    private static void ApplySnapshot(string payload)
    {
        Snapshot snapshot =
            JsonSerializer.Deserialize<Snapshot>(payload)
            ?? throw new InvalidOperationException("Invalid safe zone snapshot");
        BlockZoneReplicas.Receive(
            snapshot
                .Nodes.Where(n => n.Origin != Node && n.Copies != null)
                .SelectMany(n => n.Copies)
        );
        lock (Sync)
        {
            m_merged = snapshot.Nodes.ToDictionary(
                node => node.Origin,
                node => node.Zones,
                StringComparer.Ordinal
            );
            m_snapshot = payload;
        }
    }

    internal static NodeZones Read(string payload)
    {
        // Active zones now carry their builders in addition to the ledger rows.
        if (payload == null || payload.Length > 16 * 1024 * 1024)
            throw new InvalidOperationException("Invalid safe zone report");
        NodeZones report =
            JsonSerializer.Deserialize<NodeZones>(payload)
            ?? throw new InvalidOperationException("Invalid safe zone report");
        if (
            string.IsNullOrEmpty(report.Origin)
            || report.Origin.Length > 128
            || report.Zones == null
            || report.Zones.Length > MaxZonesPerReport
            || report.Zones.Any(zone => zone == null)
            || report.Copies is { } images
                && (
                    images.Length > MaxZonesPerReport
                    || images.Any(image => image == null || string.IsNullOrEmpty(image.Xml))
                )
        )
            throw new InvalidOperationException("Invalid safe zone report");
        return report;
    }

    private static string CurrentSnapshot()
    {
        lock (Sync)
            return m_snapshot ?? JsonSerializer.Serialize(new Snapshot(Array.Empty<NodeZones>()));
    }
}
