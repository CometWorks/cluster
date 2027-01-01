using System.Text.Json.Serialization;

namespace ClusterRegistry;

/// <summary>
/// #1354: one NPC grid as a node reports it - a top-level grid whose big owners are all NPC identities - with the
/// seconds it has been online with no player within <c>npc.visitRadius</c> (the node's UnvisitedNpcSweeper). The
/// census carries that count so it survives a flip and an offline/online cycle: the node that gets the grid
/// next seeds its own count from the census.
/// #1379: Kind = the node's cleanup class, "keep" (OCT, trade stations), "npc" or "unowned" (no big owner: drops, debris);
/// null from a node that predates it, which reported NPC grids only. Offline = the row comes from an offline unit,
/// set by the Registry (a node never sends it).
/// #1443: Drop = an unopened container drop (vanilla takes the component away when a player opens it), Expires = the unix
/// second its vanilla removal was due on the node that reported it, 0 = none there. An offline row keeps both as they were
/// at the freeze. The World Authority caps the active drops cluster-wide on these rows (drops.maxActive).
/// SE-2487: CloseSeconds = an installation grid's (a static NPC grid's) seconds online with no player within
/// <c>npc.installationVisitRadius</c>, null for other grids and from older nodes.
/// SE-2130: Spawn = the MES spawn that made the grid (NpcEncounters.cs), empty for none, null from an older node.
/// Encounter = the number of that spawn in one census answer, set by the Registry in place of Spawn; -1 = none.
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
        double? CloseSeconds = null,
    [property: JsonPropertyName("m"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? Spawn = null,
    [property: JsonPropertyName("s"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        int? Encounter = null
)
{
    [JsonIgnore]
    public bool IsNpc => Kind != "unowned";
}

/// <summary>#1354: the cluster-wide NPC census every node polls (GET /registry/npc-census). Online and Offline count the NPC
/// grids (the kinds keep and npc); Grids also holds the unowned ones (#1379).</summary>
internal sealed record NpcCensus(
    // Seconds since the report pass the online rows come from. The node adds its own time since the answer.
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
    /// <summary>SE-1316: the unix second the newest stored registry backup was released, 0 = none since start.</summary>
    private long _lastBackupAt;

    /// <summary>
    /// SE-2941: the census from the units' rows (GatewayRegistry.UnitNpcCensus): the owner's unit ledger carries the
    /// unit's NPC rows and encounters, online while the unit is loaded and offline, as they were at the unload, while it
    /// isn't. The Registry holds them, so there is no pass to wait for and the age is 0.
    /// </summary>
    private NpcCensus? NpcCensusNow()
    {
        (NpcGrid[] grids, Dictionary<long, long> encounters) =
            _registry?.UnitNpcCensus() ?? ([], []);
        long backupAt = Interlocked.Read(ref _lastBackupAt);
        return new NpcCensus(
            0,
            grids.Count(x => x.IsNpc && !x.Offline),
            grids.Count(x => x.IsNpc && x.Offline),
            grids,
            backupAt == 0 ? null : backupAt,
            encounters
        );
    }

    /// <summary>The earliest removal deadline of an encounter counts; 0 = none. The grid and its sub-encounters share
    /// one encounter id; the World Authority stops counting an encounter whose deadline passed.</summary>
    internal static void MergeEncounter(Dictionary<long, long> merged, long id, long deadline) =>
        merged[id] =
            merged.TryGetValue(id, out long known)
            && known != 0
            && (deadline == 0 || known < deadline)
                ? known
                : deadline;
}
