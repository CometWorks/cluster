namespace CometWorks.ClusterGateway.AdminContract.V1;

public sealed record OfflineGroupSummary(
    long Group,
    long[] Members,
    string? State,
    string? Confidence,
    string[] Unknowns,
    long? FrozenFrame,
    long? SimulatedThrough,
    OfflineObservation[] Observations
);

public sealed record OfflineObservation(
    long Block,
    int Samples,
    double[] Mean,
    double[] Minimum,
    double[] Maximum,
    double[] Variance
);

public sealed record OfflineCacheClearRequest(
    string Key,
    [property: System.Text.Json.Serialization.JsonRequired] int ExpectedEpoch
);
