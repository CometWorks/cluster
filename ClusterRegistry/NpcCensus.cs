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
    /// SE-2946: the partition report pass and the offline partition rows this merged are gone, so the census holds no
    /// grids and no encounters until the unit reports feed it (SE-2941). It still carries the backup time.
    /// </summary>
    private NpcCensus? NpcCensusNow()
    {
        long backupAt = Interlocked.Read(ref _lastBackupAt);
        return new NpcCensus(0, 0, 0, [], backupAt == 0 ? null : backupAt);
    }
}
