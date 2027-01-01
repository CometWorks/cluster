using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace ClusterPlugin;

/// <summary>
/// One programmable-block IGC endpoint and the node currently hosting it. Cross-node unicast needs this because
/// <c>MyIGCSystemSessionComponent.GetContextForPB</c> only resolves blocks loaded on the local node, so an
/// addressee living on another node is indistinguishable from one that does not exist.
/// </summary>
public sealed record ClusterIgcEndpoint(
    string Origin,
    long EndpointId,
    long GridEntityId,
    long OwnerIdentityId
);

public sealed record ClusterIgcSnapshot(ClusterIgcEndpoint[] Endpoints);

public static class IgcEndpointCodec
{
    public const int MaxEndpoints = 65536;

    public static string Write(IEnumerable<ClusterIgcEndpoint> endpoints) =>
        JsonSerializer.Serialize(
            new ClusterIgcSnapshot(endpoints.OrderBy(x => x.EndpointId).ToArray())
        );

    /// <summary>
    /// SE-3307: a bad endpoint is left out and the others are kept. Refusing the whole report took every programmable
    /// block of its node out of the directory. Of a block listed twice the first entry stays.
    /// <paramref name="dropped"/> gets each endpoint left out (null for an empty entry) and the check it failed.
    /// </summary>
    public static ClusterIgcSnapshot Read(
        string payload,
        Action<ClusterIgcEndpoint, string> dropped = null
    )
    {
        if (payload == null || payload.Length > 8 * 1024 * 1024)
            throw new InvalidOperationException(
                "Invalid IGC endpoint payload: length " + (payload?.Length ?? 0)
            );
        ClusterIgcEndpoint[] endpoints =
            JsonSerializer.Deserialize<ClusterIgcSnapshot>(payload)?.Endpoints
            ?? throw new InvalidOperationException("Invalid IGC endpoint payload: no endpoints");
        if (endpoints.Length > MaxEndpoints)
            throw new InvalidOperationException(
                "Invalid IGC endpoint payload: " + endpoints.Length + " endpoints"
            );
        var seen = new HashSet<long>();
        var kept = new List<ClusterIgcEndpoint>(endpoints.Length);
        foreach (ClusterIgcEndpoint endpoint in endpoints)
        {
            string failed = FailedCheck(endpoint);
            if (failed == null && !seen.Add(endpoint.EndpointId))
                failed = "duplicate-block";
            if (failed == null)
                kept.Add(endpoint);
            else
                dropped?.Invoke(endpoint, failed);
        }
        return new ClusterIgcSnapshot(kept.ToArray());
    }

    private static string FailedCheck(ClusterIgcEndpoint endpoint) =>
        endpoint == null ? "null"
        : string.IsNullOrEmpty(endpoint.Origin) ? "no-origin"
        : endpoint.Origin.Length > 128 ? "long-origin"
        : endpoint.EndpointId == 0 ? "no-block-id"
        : endpoint.GridEntityId == 0 ? "no-grid-id"
        : null;
}
