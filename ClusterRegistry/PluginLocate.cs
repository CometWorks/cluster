using System.Text.Json;
using PluginSdk.Clustering;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

/// <summary>PluginSdk LocatePointAsync's request ("locate"): its sphere, and the budget of lookups (DirectGateway's
/// PluginRateWindow), per plugin across the cluster and in all.</summary>
internal static class PluginLocate
{
    // Each lookup scans every partition sphere and offline row: milliseconds on a large cluster.
    internal const int PerPluginPerSecond = 20;
    internal const int PerSecond = 50;

    // As IsFastPartition: within a few report intervals a partition moves too little to matter.
    internal const double FreshSeconds = 15;

    /// <summary>
    /// Whether a lookup may answer, since a wrong answer would let the caller act where another node simulates. Covered by
    /// an offline partition: always, as offline rows are the registry's own. Covered by an online one: from a pass of the
    /// last FreshSeconds, as the partition may have moved off and another on. Uncovered: only when every live partition
    /// has a known position (Complete), and no partition, moving at <paramref name="maxSpeed"/> since its pass (beyond
    /// FreshSeconds), could have reached the sphere. So an old pass, as while a node is silent, refuses only near
    /// partitions. Fast partitions are left out as partitionAt=v1 leaves them out.
    /// </summary>
    internal static bool Answers(Admin.PartitionAtPosition found, double maxSpeed) =>
        found.Covered
            ? found.Offline || found.AgeSeconds <= FreshSeconds
            : found.Complete
                && (found.Distance ?? double.PositiveInfinity)
                    >= Math.Max(0, found.AgeSeconds - FreshSeconds) * maxSpeed;

    private sealed record Request(double? X, double? Y, double? Z, double? Radius);

    /// <summary>The sphere in the payload, JSON {X, Y, Z, Radius}: a finite centre and a finite radius of 0 or more,
    /// 0 when absent (a node from before the radius); null otherwise.</summary>
    internal static (double X, double Y, double Z, double Radius)? Sphere(byte[]? payload)
    {
        Request? request;
        try
        {
            request = JsonSerializer.Deserialize<Request>(payload ?? []);
        }
        catch (JsonException)
        {
            return null;
        }
        return
            request is { X: double x, Y: double y, Z: double z }
            && double.IsFinite(x)
            && double.IsFinite(y)
            && double.IsFinite(z)
            && request.Radius.GetValueOrDefault() is var radius and >= 0
            && double.IsFinite(radius)
            ? (x, y, z, radius)
            : null;
    }
}

internal sealed partial class DirectGateway
{
    private readonly PluginRateWindow _pluginLocates = new(
        PluginLocate.PerPluginPerSecond,
        PluginLocate.PerSecond
    );

    /// <summary>PluginSdk LocatePointAsync: the budget, the sphere and the geometry outside the registry lock, which
    /// then only checks the caller and resolves the covering partition's owner. The geometry takes the lock only for
    /// the offline snapshot; the caller is checked last, rarely refused, since the node checks itself before asking.</summary>
    private PluginResult LocateOutsideLock(PluginRequest request)
    {
        if (_registry is null)
            return PluginResult.Failure(PluginResultCode.Unavailable);
        if (!PluginRecordStore.ValidName(request.Plugin))
            return PluginResult.Failure(PluginResultCode.Invalid);
        if (PluginLocate.Sphere(request.Payload) is not var (x, y, z, radius))
            return PluginResult.Failure(PluginResultCode.Invalid);
        if (!_pluginLocates.Accept(request.Plugin, DateTimeOffset.UtcNow))
            return PluginResult.Failure(PluginResultCode.Capacity);
        return
            PartitionAtNow(x, y, z, radius) is { } found
            && PluginLocate.Answers(found, LookaheadMaxSpeed)
            ? _registry.LocatePlugin(request, found)
            : PluginResult.Failure(PluginResultCode.Unavailable);
    }
}

internal sealed partial class GatewayRegistry
{
    /// <summary>
    /// PluginSdk LocatePointAsync ("locate"), once DirectGateway found the partition at the requested sphere outside the
    /// lock and judged that it may answer (PluginLocate.Answers): the caller is checked as in PluginOperation, then the
    /// answer is JSON {Coverage: "Online"|"Offline"|"None", Partition, Node} (PluginSdk PluginPointCoverage by name),
    /// Node the owner's when Online. A covering online partition with no ready owner is Unavailable, since a None would
    /// let the caller act where another node simulates.
    /// </summary>
    internal PluginResult LocatePlugin(PluginRequest request, Admin.PartitionAtPosition found)
    {
        lock (_lock)
        {
            EnsurePersistenceHealthy();
            if (request.Protocol != 1 || !PluginRecordStore.ValidName(request.Plugin))
                return PluginResult.Failure(PluginResultCode.Invalid);
            if (!PluginNodeReady(request.Node, request.Incarnation))
                return PluginResult.Failure(PluginResultCode.Fenced);
            return LocatedPlacement(found);
        }
    }

    private PluginResult LocatedPlacement(Admin.PartitionAtPosition found)
    {
        if (found is not { Covered: true, Partition: ulong covering })
            return Placement("None", 0, null);
        if (found.Offline)
            return Placement("Offline", covering, null);
        var owner = ResolvePluginOwner(
            new PluginTarget { Kind = PluginTargetKind.Partition, Partition = covering }
        );
        return owner.Code == PluginResultCode.Success
            ? Placement("Online", covering, owner.Owner.Node)
            : PluginResult.Failure(PluginResultCode.Unavailable);

        static PluginResult Placement(string coverage, ulong partition, string? node) =>
            new()
            {
                Code = PluginResultCode.Success,
                Payload = JsonSerializer.SerializeToUtf8Bytes(
                    new
                    {
                        Coverage = coverage,
                        Partition = partition,
                        Node = node,
                    }
                ),
            };
    }
}
