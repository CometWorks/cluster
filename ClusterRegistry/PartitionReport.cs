using System.Text.Json.Serialization;

namespace ClusterRegistry;

internal sealed record PartitionReport(
    [property: JsonPropertyName("syncDistance")] double SyncDistance,
    [property: JsonPropertyName("margin")] double Margin,
    [property: JsonPropertyName("partitions")] PartitionInfo[] Partitions,
    [property: JsonPropertyName("evaluatedAt")] double EvaluatedAt,
    // Partitioning.md 7.2's load metric. NOT a percentage, despite the name and despite what this
    // comment used to say. The engine computes it as the execution time SUMMED OVER EVERY WORKER
    // THREAD divided by ONE frame budget (Sandbox/Engine/Platform/Game.cs:181, over
    // PrioritizedScheduler.ReadAndClearExecutionTime which adds up the whole worker pool), so the
    // scale runs 0 .. workers*100 and w22 has observed 487 and 700 on healthy nodes. 487 means
    // roughly 4.9 worker-threads' worth of parallel work per frame budget.
    //
    // Therefore headroom is NOT 100 - ThreadLoad; on this scale that is negative most of the time.
    // Real headroom would need the worker count, which is not reported here. Do not compute headroom
    // from this field. Compare it only against another node's value, which is what ChooseBalanceMove
    // does and all it needs. (CPULoad on the adjacent engine line IS a 0-100 percentage - wall time
    // of one frame - so the two look alike and only one of them is what its name suggests.)
    //
    // Zero from a node that predates the field, which the balancer treats as "do not know" and stays
    // idle rather than moving on bad numbers.
    [property: JsonPropertyName("threadLoad")] double ThreadLoad = 0,
    [property: JsonPropertyName("simulationRatio")] double SimulationRatio = 1,
    // CLUSTER-SIM-COST: true when this node measures per-partition simulation cost and fills
    // PartitionInfo.SimLoadUs. The balancer switches its load dimension from PCU to the measured
    // cost only when EVERY node in a pass reports true - the two units are not commensurable, so a
    // mixed fleet keeps comparing in PCU.
    [property: JsonPropertyName("simLoadSupported")] bool SimLoadSupported = false,
    // SE-1921: each active global encounter id -> the unix second its removal timer runs out, 0 = no timer.
    [property: JsonPropertyName("encounters")] Dictionary<long, long>? Encounters = null
);

internal sealed record PartitionInfo(
    [property: JsonPropertyName("id")] ulong Id,
    [property: JsonPropertyName("memberCount")] int MemberCount,
    [property: JsonPropertyName("anchored")] bool Anchored,
    [property: JsonPropertyName("sphere")] PartitionSphere Sphere,
    [property: JsonPropertyName("maxMemberSpeed")] double MaxMemberSpeed,
    [property: JsonPropertyName("clients")] ulong[] Clients,
    [property: JsonPropertyName("pcu")] int Pcu = 0,
    // The §7.5 size input, estimated by the owning node (linear in PCU and member count, so a
    // character-only partition weighs something). Zero from a node that predates the field, which
    // the cost model floors so the side still prices above nothing.
    [property: JsonPropertyName("estimatedSnapshotBytes")] long EstimatedSnapshotBytes = 0,
    // CLUSTER-SIM-COST: measured simulation cost of this partition - microseconds of game-thread
    // update time plus attributed physics-step time per wall-clock second, EMA-smoothed (~10 s) by
    // the owning node. Zero from a node that predates the field (see the report-level
    // SimLoadSupported flag) and legitimately near-zero for parked content.
    [property: JsonPropertyName("simLoadUs")] long SimLoadUs = 0,
    // Plan/EntityGapPlacement.md: per-member bounding spheres as [x,y,z,radius] rows, so placement
    // can use the true minimum entity-pair gap instead of the partition bounding sphere (which is
    // only a lower bound and reads 14 km of false adjacency on a spread-out partition). Null from a
    // node that predates the field - every consumer falls back to the bounding sphere. A partition
    // with members still pending (mid-init, no entity yet) includes its own bounding sphere as an
    // extra row, so the unknown positions stay conservatively covered.
    [property: JsonPropertyName("memberSpheres")] double[][]? MemberSpheres = null,
    // T-0292: a member moves faster than the partition machinery (the node measures position over
    // time, FastMotionTracker; > fast.enterMps, default 1000 m/s). While true the partition is alone
    // with that group and the registry keeps it out of co-location, balance migration, remote pull
    // and offline wakes: it neither merges nor triggers loads until it slows down. False from a node
    // that predates the field.
    [property: JsonPropertyName("fast")] bool Fast = false,
    [property: JsonPropertyName("fastSpeed")] double FastSpeed = 0,
    // #1354: the partition's NPC grids, for the cluster-wide NPC census (NpcCensus.cs). Null from a node
    // that predates the field.
    [property: JsonPropertyName("npc")] NpcGrid[]? Npc = null,
    [property: JsonPropertyName("remoteUsers")] ulong[]? RemoteUsers = null,
    // SE-2195: the top owners of the partition's grids as [steamId, pcu] rows (at most 4), for region
    // affinity (Plan/MultiRegion.md §6.1). Null from a node that predates the field.
    [property: JsonPropertyName("owners")] ulong[][]? Owners = null,
    // SE-2483: the partition's costliest members by measured cost (partition.costTop, default 10), costliest first.
    // Null from a node that predates the field.
    [property: JsonPropertyName("cost")] MemberCost[]? Cost = null,
    // SE-2483: for a partition over partition.oversizeMembers members or partition.bridgeLoadUs sim-us/s, the fewest
    // members whose removal lets it split. Null when it is under both, or from a node that predates the field.
    [property: JsonPropertyName("bridge")] PartitionBridge? Bridge = null,
    // The partition's grids as offline rows without the costly facts, for the grid census (GridCensus.cs): only in an
    // answer to ?grids=1, null while the partition has pending members, or from a node that predates the field.
    [property: JsonPropertyName("grids")] OfflineGrid[]? Grids = null
);

/// <summary>SE-2483: a member's measured simulation cost on its node: its own updates, its blocks' and PB scripts', and its physics
/// share, us per wall second, EMA ~10 s. Without the node's unattributed background, so the rows of a partition sum
/// to less than its <see cref="PartitionInfo.SimLoadUs"/>.</summary>
internal sealed record MemberCost(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("us")] long Us
);

/// <summary>SE-2483: the bridge of an overloaded partition (Shared/Cluster/PartitionBridges.cs). <see cref="Reason"/> is
/// "members", "load" or (SE-2484) "node"; <see cref="Members"/> the members to remove, empty when no cut of at most 8 grids
/// (an attached group counting as one) was found; <see cref="Move"/> (SE-2484) those of them that are a player's (moved,
/// never removed), empty when the cut needs none; <see cref="Cores"/> the heaviest member of the two sides it separates;
/// <see cref="Keep"/> and <see cref="Shed"/> what the split would leave on the heaviest core's side and elsewhere.
/// <see cref="AgeS"/>: seconds since it was computed (at most partition.bridgeSeconds plus a report interval);
/// <see cref="OverloadedS"/> (SE-2484): seconds the partition has been overloaded. Move and OverloadedS are null from
/// a node that predates them.</summary>
internal sealed record PartitionBridge(
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("cutDistance")] double CutDistance,
    [property: JsonPropertyName("members")] long[] Members,
    [property: JsonPropertyName("cores")] long[] Cores,
    [property: JsonPropertyName("keep")] BridgeSide Keep,
    [property: JsonPropertyName("shed")] BridgeSide Shed,
    [property: JsonPropertyName("ageS")] double AgeS,
    [property: JsonPropertyName("move")] long[]? Move = null,
    [property: JsonPropertyName("overloadedS")] double? OverloadedS = null
);

internal sealed record BridgeSide(
    [property: JsonPropertyName("members")] int Members,
    [property: JsonPropertyName("us")] long Us
);

internal sealed record PartitionSphere(
    [property: JsonPropertyName("x")] double X,
    [property: JsonPropertyName("y")] double Y,
    [property: JsonPropertyName("z")] double Z,
    [property: JsonPropertyName("radius")] double Radius
);
