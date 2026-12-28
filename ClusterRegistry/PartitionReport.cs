using System.Text.Json.Serialization;

namespace ClusterRegistry;

/// <summary>A node's load report (GET /cluster/partitions, Shared/Cluster/NodeLoad.cs). wire: nodes before SE-2946 also
/// send their partition rows as "partitions"; nothing reads them, so the deserializer skips them.</summary>
internal sealed record PartitionReport(
    [property: JsonPropertyName("syncDistance")] double SyncDistance,
    [property: JsonPropertyName("margin")] double Margin,
    [property: JsonPropertyName("evaluatedAt")] double EvaluatedAt,
    // Partitioning.md 7.2's load metric. NOT a percentage, despite the name. The engine computes it as the execution
    // time SUMMED OVER EVERY WORKER THREAD divided by ONE frame budget (Sandbox/Engine/Platform/Game.cs:181, over
    // PrioritizedScheduler.ReadAndClearExecutionTime which adds up the whole worker pool), so the scale runs
    // 0 .. workers*100 and w22 has observed 487 and 700 on healthy nodes. Headroom is therefore NOT 100 - ThreadLoad.
    // (CPULoad on the adjacent engine line IS a 0-100 percentage, wall time of one frame.) Zero from a node that
    // predates the field.
    [property: JsonPropertyName("threadLoad")] double ThreadLoad = 0,
    [property: JsonPropertyName("simulationRatio")] double SimulationRatio = 1,
    // CLUSTER-SIM-COST: true when the node measures simulation cost and fills UnitsLoadUs. The capacity warning of a
    // scale-in uses the measured load only when every node reports true.
    [property: JsonPropertyName("simLoadSupported")] bool SimLoadSupported = false,
    // SE-1921: each active global encounter id -> the unix second its removal timer runs out, 0 = no timer.
    [property: JsonPropertyName("encounters")] Dictionary<long, long>? Encounters = null,
    // SE-2939: the measured load of the units the node simulates, us/s; 0 from an older node. This is the node's load
    // for placement and the scale-in capacity warning.
    [property: JsonPropertyName("unitsLoadUs")] double UnitsLoadUs = 0,
    // SE-3262: the free memory of the node's host; 0 from an older node.
    [property: JsonPropertyName("freeMemoryMb")] double FreeMemoryMb = 0
);

/// <summary>A sphere in world coordinates: a unit's bounds or a lobby site (AdminLobby's obstacle check).</summary>
internal sealed record ObstacleSphere(
    [property: JsonPropertyName("x")] double X,
    [property: JsonPropertyName("y")] double Y,
    [property: JsonPropertyName("z")] double Z,
    [property: JsonPropertyName("radius")] double Radius
);
