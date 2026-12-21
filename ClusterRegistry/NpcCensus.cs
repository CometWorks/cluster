using System.Text.Json.Serialization;

namespace ClusterRegistry;

/// <summary>
/// #1354: one NPC grid as a node reports it - a top-level grid whose big owners are all NPC identities - with the
/// seconds it has been online with no player within <c>npc.visitRadius</c> (the node's UnvisitedNpcSweeper). The
/// census carries that count so it survives a handover and an offline/online cycle: the node that gets the grid
/// next seeds its own count from the census.
/// #1379: Kind = the node's cleanup class, "keep" (OCT, trade stations), "npc" or "unowned" (no big owner: drops, debris);
/// null from a node that predates it, which reported NPC grids only. Offline = the row comes from an offline partition,
/// set by the merge (a node never sends it).
/// #1443: Drop = an unopened container drop (vanilla takes the component away when a player opens it), Expires = the unix
/// second its vanilla removal was due on the node that reported it, 0 = none there. An offline row keeps both as they were
/// at the freeze. The World Authority caps the active drops cluster-wide on these rows (drops.maxActive).
/// SE-2487: CloseSeconds = an installation grid's (a static NPC grid's) seconds online with no player within
/// <c>npc.installationVisitRadius</c>, null for other grids and from older nodes.
/// </summary>
internal sealed record NpcGrid(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("x")] double X,
    [property: JsonPropertyName("y")] double Y,
    [property: JsonPropertyName("z")] double Z,
    [property: JsonPropertyName("u")] double UnvisitedSeconds,
    [property: JsonPropertyName("k"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? Kind = null,
    [property:
        JsonPropertyName("o"),
        JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)
    ]
        bool Offline = false,
    [property:
        JsonPropertyName("d"),
        JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)
    ]
        bool Drop = false,
    [property:
        JsonPropertyName("e"),
        JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)
    ]
        long Expires = 0,
    [property:
        JsonPropertyName("f"),
        JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)
    ]
        long FrozenAt = 0,
    [property: JsonPropertyName("c"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        double? CloseSeconds = null
)
{
    [JsonIgnore]
    public bool IsNpc => Kind != "unowned";
}

/// <summary>#1354: the cluster-wide NPC census every node polls (GET /registry/npc-census). Online and Offline count the NPC
/// grids (the kinds keep and npc); Grids also holds the unowned ones (#1379).</summary>
internal sealed record NpcCensus(
    // Seconds since the partition report pass the online rows come from. The node adds its own time since the answer.
    [property: JsonPropertyName("ageSeconds")] double AgeSeconds,
    [property: JsonPropertyName("online")] int Online,
    [property: JsonPropertyName("offline")] int Offline,
    [property: JsonPropertyName("grids")] NpcGrid[] Grids,
    // SE-1316: the unix second the newest registry backup finished (its artifact released), null since the gateway started.
    // The nodes' bot ship cleanup runs on each new one and removes only ships that were already unused when it was taken.
    [property:
        JsonPropertyName("backupAt"),
        JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)
    ] long? BackupAt = null,
    [property: JsonPropertyName("encounters")] Dictionary<long, long>? Encounters = null
);

internal sealed partial class DirectGateway
{
    private readonly object _npcCensusLock = new();
    private DateTime _npcCensusReportsAt;
    private long _npcCensusOfflineRevision;
    private OfflinePartition[] _npcCensusOfflineRows = [];
    private NpcCensus? _npcCensus;

    /// <summary>SE-1316: the unix second the newest stored registry backup was released, 0 = none since start.</summary>
    private long _lastBackupAt;

    /// <summary>
    /// The NPC grids online on every serving node (the last COMPLETE report pass, as the offline admission reads it)
    /// plus those in offline partitions (the rows keep what the owner captured at the freeze). Null before the first
    /// complete pass. Rebuilt only when the pass or the offline table changed, so N nodes polling every few seconds
    /// cost one merge per pass.
    /// </summary>
    private NpcCensus? NpcCensusNow()
    {
        // SE-2941: with partitions off there is no report pass to wait for; the units are the whole census.
        bool partitionsOn = _registry!.PartitionsEnabled();
        var reports = _lastPartitionReports;
        if (partitionsOn && reports == null)
            return null;
        NpcCensus census;
        lock (_npcCensusLock)
        {
            if (partitionsOn)
            {
                OfflineTable offline = _registry.OfflinePartitions(_npcCensusOfflineRevision);
                if (!offline.Unchanged)
                {
                    _npcCensusOfflineRows = offline.Partitions;
                    _npcCensusOfflineRevision = offline.Revision;
                }
                if (
                    _npcCensus == null
                    || !offline.Unchanged
                    || _npcCensusReportsAt != reports!.Value.At
                )
                {
                    NpcGrid[] grids = MergeNpcCensus(
                        reports!.Value.Reports.Select(x => x.Report),
                        _npcCensusOfflineRows,
                        out int online,
                        out int offlineNpc
                    );
                    var encounters = MergeEncounters(
                        reports.Value.Reports.Select(x => x.Report),
                        _npcCensusOfflineRows
                    );
                    _npcCensus = new NpcCensus(
                        0,
                        online,
                        offlineNpc,
                        grids,
                        Encounters: encounters
                    );
                    _npcCensusReportsAt = reports.Value.At;
                }
                census = _npcCensus;
            }
            else
                census = new NpcCensus(0, 0, 0, [], Encounters: []);
        }
        // The units' rows are read on every poll: the Registry holds them, so there is no pass to merge.
        (NpcGrid[] unitGrids, Dictionary<long, long> unitEncounters) = _registry.UnitNpcCensus();
        census = WithUnits(census, unitGrids, unitEncounters);
        return census with
        {
            BackupAt = _lastBackupAt == 0 ? null : Interlocked.Read(ref _lastBackupAt),
            AgeSeconds =
                reports == null || !partitionsOn
                    ? 0
                    : Math.Round(Math.Max(0, (DateTime.UtcNow - reports.Value.At).TotalSeconds), 1),
        };
    }

    /// <summary>SE-2941: the units' rows added to a census; a grid the partitions already have counts once.</summary>
    internal static NpcCensus WithUnits(
        NpcCensus census,
        NpcGrid[] unitGrids,
        Dictionary<long, long> unitEncounters
    )
    {
        if (unitGrids.Length == 0 && unitEncounters.Count == 0)
            return census;
        HashSet<long> seen = [.. census.Grids.Select(x => x.Id)];
        NpcGrid[] added = [.. unitGrids.Where(x => seen.Add(x.Id))];
        Dictionary<long, long>? encounters = census.Encounters;
        if (encounters != null)
        {
            encounters = new Dictionary<long, long>(encounters);
            foreach ((long id, long deadline) in unitEncounters)
                MergeEncounter(encounters, id, deadline);
        }
        return census with
        {
            Online = census.Online + added.Count(x => x.IsNpc && !x.Offline),
            Offline = census.Offline + added.Count(x => x.IsNpc && x.Offline),
            Grids = [.. census.Grids, .. added],
            Encounters = encounters,
        };
    }

    /// <summary>The earliest removal deadline of an encounter counts; 0 = none.</summary>
    internal static void MergeEncounter(Dictionary<long, long> merged, long id, long deadline) =>
        merged[id] =
            merged.TryGetValue(id, out long known)
            && known != 0
            && (deadline == 0 || known < deadline)
                ? known
                : deadline;

    // The grid and its sub-encounters share one encounter id. It can appear on several nodes or in a frozen partition,
    // each with the removal deadline its timer had there; the earliest one counts (0 = no removal timer). The World
    // Authority stops counting an encounter whose deadline passed, so one frozen at a cluster stop frees its slot.
    // An older node cannot report its encounters yet.
    internal static Dictionary<long, long>? MergeEncounters(
        IEnumerable<PartitionReport> reports,
        IEnumerable<OfflinePartition> offline
    )
    {
        var merged = new Dictionary<long, long>();
        void Add(Dictionary<long, long> encounters)
        {
            foreach ((long id, long deadline) in encounters)
                MergeEncounter(merged, id, deadline);
        }
        foreach (PartitionReport report in reports)
        {
            if (report.Encounters == null)
                return null;
            Add(report.Encounters);
        }
        foreach (OfflinePartition partition in offline)
            if (partition.Encounters != null)
                Add(partition.Encounters);
        return merged;
    }

    /// <summary>
    /// One row per NPC grid id, online rows first. A grid two nodes report at once (a handover between their passes)
    /// keeps the smaller unvisited count, so a race can only delay a removal. An offline row's grid that is also
    /// online (a load the table has not caught up with) counts once, as the online row. The counts are of NPC grids.
    /// </summary>
    internal static NpcGrid[] MergeNpcCensus(
        IEnumerable<PartitionReport> reports,
        IEnumerable<OfflinePartition> offline,
        out int online,
        out int offlineNpc
    )
    {
        var grids = new Dictionary<long, NpcGrid>();
        foreach (PartitionReport report in reports)
        foreach (PartitionInfo partition in report.Partitions)
        foreach (NpcGrid grid in partition.Npc ?? [])
            if (
                !grids.TryGetValue(grid.Id, out NpcGrid? seen)
                || grid.UnvisitedSeconds < seen.UnvisitedSeconds
            )
                grids[grid.Id] = grid;
        online = grids.Values.Count(x => x.IsNpc);
        offlineNpc = 0;
        foreach (OfflinePartition row in offline)
        foreach (NpcGrid grid in row.Npc)
            if (!grids.ContainsKey(grid.Id))
            {
                grids[grid.Id] = grid with
                {
                    Offline = true,
                    // Older offline saves can hold a drop that froze before its timer was registered.
                    FrozenAt =
                        grid.Drop && grid.Expires == 0 && row.OfflineAt != default
                            ? row.OfflineAt.ToUnixTimeSeconds()
                            : 0,
                };
                if (grid.IsNpc)
                    offlineNpc++;
            }
        return [.. grids.Values];
    }
}
