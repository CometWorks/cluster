using System.Text.Json;
using PluginSdk.Clustering;

namespace ClusterRegistry;

/// <summary>PluginSdk LocatePointAsync's request ("locate"): its sphere, and the budget of lookups (DirectGateway's
/// PluginRateWindow), per plugin across the cluster and in all.</summary>
internal static class PluginLocate
{
    // Each lookup scans every partition sphere and offline row: milliseconds on a large cluster.
    internal const int PerPluginPerSecond = 20;
    internal const int PerSecond = 50;

    // Passes come every few seconds; an older one means a node went silent.
    internal const double FreshSeconds = 15;

    /// <summary>What a lookup found: the covering partition (0 = none) and whether it is online, plus the offline rows
    /// within reach, which LocatedPlacement refuses when a node has claimed one.</summary>
    internal sealed record Found(ulong Partition, bool Online, ulong[] OfflineNear);

    /// <summary>
    /// The partition at the sphere in an occupancy, or null when the lookup may not answer, since a wrong answer would
    /// let the caller act where another node simulates. Covered by an online partition: from a pass of the last
    /// FreshSeconds, as the partition may have moved off and another on. Otherwise (Offline or None): only when every
    /// live partition has a known position (Complete), and no online partition, moving at <paramref name="maxSpeed"/>
    /// since its pass, could have reached the sphere; offline rows do not move, unless a node has claimed one. So an
    /// old pass, as while a node is silent, refuses only near online partitions. A fast partition never covers, as in
    /// partitionAt=v1, but counts here, from where it was reported.
    /// </summary>
    internal static Found? Answer(
        VoxelResetOccupancy occupancy,
        double x,
        double y,
        double z,
        double radius,
        double syncDistance,
        double maxSpeed
    )
    {
        var found = PartitionAt.Locate(x, y, z, occupancy, syncDistance, null, radius);
        if (found is { Covered: true, Offline: false })
            return found.AgeSeconds <= FreshSeconds ? new(found.Partition!.Value, true, []) : null;
        double reach = found.AgeSeconds * maxSpeed;
        var near = occupancy
            .Occupants.Where(o =>
                o.Spheres.Length > 0 && PartitionAt.Gap(o, x, y, z, radius, syncDistance) < reach
            )
            .ToArray();
        return found.Complete && near.All(o => o.Offline)
            ? new(found.Covered ? found.Partition!.Value : 0, false, [.. near.Select(o => o.Id)])
            : null;
    }

    private sealed record Request(double? X, double? Y, double? Z, double? Radius);

    /// <summary>The sphere in the payload, JSON {X, Y, Z, Radius}: a finite centre and a finite radius of 0 or more;
    /// null otherwise.</summary>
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
            request is { X: double x, Y: double y, Z: double z, Radius: double radius and >= 0 }
            && double.IsFinite(x)
            && double.IsFinite(y)
            && double.IsFinite(z)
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

    /// <summary>PluginSdk LocatePointAsync: the request, the budget and the geometry outside the registry lock, which
    /// then only checks the caller's node (its lookups count even when fenced) and the owners. The geometry takes the
    /// lock to copy the live partition rows, and the offline rows when they changed.</summary>
    internal PluginResult LocatePoint(PluginRequest request)
    {
        if (_registry is null)
            return PluginResult.Failure(PluginResultCode.Unavailable);
        if (
            request.Protocol != 1
            || !PluginRecordStore.ValidName(request.Plugin)
            || PluginLocate.Sphere(request.Payload) is not var (x, y, z, radius)
        )
            return PluginResult.Failure(PluginResultCode.Invalid);
        if (!_pluginLocates.Accept(request.Plugin, DateTimeOffset.UtcNow))
            return PluginResult.Failure(PluginResultCode.Capacity);
        return
            OccupancyNow() is { } occupancy
            && PluginLocate.Answer(
                occupancy,
                x,
                y,
                z,
                radius,
                // A registry is built only with an admission (the constructor).
                _options.Admission!.SyncDistance,
                LookaheadMaxSpeed
            )
                is { } found
            ? _registry.LocatePlugin(request, found)
            : PluginResult.Failure(PluginResultCode.Unavailable);
    }
}

internal sealed partial class GatewayRegistry
{
    /// <summary>
    /// PluginSdk LocatePointAsync ("locate"), once DirectGateway checked the request and found the partition at its
    /// sphere outside the lock (PluginLocate.Answer): the caller's node is checked as in PluginOperation, then the
    /// answer is JSON {Coverage: "Online"|"Offline"|"None", Partition, Node} (PluginSdk PluginPointCoverage by name),
    /// Node the owner's when Online. A covering online partition with no ready owner is Unavailable, and so is any
    /// answer near an offline row a node has claimed: the row stays until the node reports it loaded, and it is being
    /// simulated.
    /// </summary>
    internal PluginResult LocatePlugin(PluginRequest request, PluginLocate.Found found)
    {
        lock (_lock)
        {
            EnsurePersistenceHealthy();
            if (!PluginNodeReady(request.Node, request.Incarnation))
                return PluginResult.Failure(PluginResultCode.Fenced);
            return LocatedPlacement(found);
        }
    }

    private PluginResult LocatedPlacement(PluginLocate.Found found)
    {
        if (
            found.OfflineNear.Any(id =>
                _state.Partitions.TryGetValue(id, out PartitionOwnership? claimed)
                && (claimed.Node != null || claimed.Recovering)
            )
        )
            return PluginResult.Failure(PluginResultCode.Unavailable);
        if (found.Partition == 0)
            return Placement("None", 0, null);
        if (!found.Online)
            return Placement("Offline", found.Partition, null);
        var owner = ResolvePluginOwner(
            new PluginTarget { Kind = PluginTargetKind.Partition, Partition = found.Partition }
        );
        return owner.Code == PluginResultCode.Success
            ? Placement("Online", found.Partition, owner.Owner.Node)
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
