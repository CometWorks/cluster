using ClusterProtocol;
using PluginSdk.Clustering;

namespace ClusterRegistry;

/// <summary>PluginSdk LocatePointAsync's "locate" (PluginLocateWire) on the Gateway: when a lookup may answer, and the
/// budget of lookups (DirectGateway's PluginRateWindow), per plugin across the cluster and in all.</summary>
internal static class PluginLocate
{
    // Each lookup scans every partition sphere and offline row: milliseconds on a large cluster.
    internal const int PerPluginPerSecond = 20;
    internal const int PerSecond = 50;

    // Passes come every few seconds; an older one means they stalled: a silent node, a pause, a long handover.
    internal const double FreshSeconds = 15;

    /// <summary>What a lookup found: the covering partition (0 = none) and whether it is online, plus the offline rows
    /// within reach, which LocateReply refuses when a node has claimed one.</summary>
    internal sealed record Found(ulong Partition, bool Online, ulong[] OfflineNear);

    /// <summary>
    /// The partition at the sphere in an occupancy, or null when the lookup may not answer, since a wrong answer would
    /// let the caller act where another node simulates.
    /// <para>Online: a partition the pass lists covers the sphere, and the pass is of the last FreshSeconds, as the
    /// partition may have moved off and another on.</para>
    /// <para>Offline or None: every live partition has a known position (Complete), and no online partition could
    /// have reached the sphere since the pass, moving at <paramref name="maxSpeed"/> (a fast one at its own speed).
    /// Offline rows do not move, unless a node has claimed one. A partition the pass does not list (remembered, or an
    /// offline row a node may have claimed) is near within <paramref name="simulated"/>, the D + m its node simulates
    /// it with, not just D. A fast partition never covers, as in partitionAt=v1.</para>
    /// <para>The pass is the last complete one, so while any node is silent it ages for all, and the refused space
    /// grows around every online partition.</para>
    /// </summary>
    internal static Found? Answer(
        VoxelResetOccupancy occupancy,
        double x,
        double y,
        double z,
        double radius,
        double syncDistance,
        double simulated,
        double maxSpeed
    )
    {
        PartitionAt.Measured[] measured = PartitionAt.Measure(occupancy, x, y, z, radius);
        // Picked among the partitions the pass lists (Envelope) and the offline rows: one only remembered where it was
        // last seen names no simulated space, but still counts as near below.
        PartitionAt.Measured? best = PartitionAt.Best(
            [.. measured.Where(m => m.Occupant.Envelope != null || m.Occupant.Offline)],
            syncDistance
        );
        bool covered = best?.Outside(syncDistance) < 0;
        if (covered && !best!.Occupant.Offline)
            return occupancy.AgeSeconds <= FreshSeconds ? new(best.Occupant.Id, true, []) : null;
        var near = measured
            .Where(m =>
                m.Outside(simulated)
                < occupancy.AgeSeconds * Math.Max(maxSpeed, m.Occupant.FastSpeed)
            )
            .Select(m => m.Occupant)
            .ToArray();
        return occupancy.Complete && near.All(o => o.Offline)
            ? new(covered ? best!.Occupant.Id : 0, false, [.. near.Select(o => o.Id)])
            : null;
    }
}

internal sealed partial class DirectGateway
{
    private readonly PluginRateWindow _pluginLocates = new(
        PluginLocate.PerPluginPerSecond,
        PluginLocate.PerSecond
    );

    /// <summary>PluginSdk LocatePointAsync: the request, the caller's node (before the budget, so a fenced node costs
    /// neither budget nor geometry), the budget and the geometry outside the registry lock, which then checks the
    /// caller's node again and the owners. The geometry takes the lock to copy the live partition rows, and the offline
    /// rows when they changed.</summary>
    internal PluginResult LocatePoint(PluginRequest request)
    {
        if (_registry is null)
            return PluginResult.Failure(PluginResultCode.Unavailable);
        if (
            request.Protocol != 1
            || !PluginRecordStore.ValidName(request.Plugin)
            || PluginLocateWire.ReadRequest(request.Payload) is not var (x, y, z, radius)
        )
            return PluginResult.Failure(PluginResultCode.Invalid);
        if (!_registry.LocateCallerReady(request))
            return PluginResult.Failure(PluginResultCode.Fenced);
        if (!_pluginLocates.Accept(request.Plugin, DateTimeOffset.UtcNow))
            return PluginResult.Failure(PluginResultCode.Capacity);
        // A registry is built only with an admission (the constructor).
        double syncDistance = _options.Admission!.SyncDistance;
        // D + m, configuration: any recent pass's reports carry it.
        double simulated =
            _lastPartitionReports
                ?.Reports.Select(r => r.Report.SyncDistance + r.Report.Margin)
                .DefaultIfEmpty(syncDistance)
                .Max()
            ?? syncDistance;
        return
            OccupancyNow() is { } occupancy
            && PluginLocate.Answer(
                occupancy,
                x,
                y,
                z,
                radius,
                syncDistance,
                simulated,
                LookaheadMaxSpeed
            )
                is { } found
            ? _registry.LocatePlugin(request, found)
            : PluginResult.Failure(PluginResultCode.Unavailable);
    }
}

internal sealed partial class GatewayRegistry
{
    /// <summary>Whether the caller's node may ask: checked before the budget, and again by LocatePlugin.</summary>
    internal bool LocateCallerReady(PluginRequest request)
    {
        lock (_lock)
        {
            EnsurePersistenceHealthy();
            return PluginNodeReady(request.Node, request.Incarnation);
        }
    }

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
            return LocateReply(found);
        }
    }

    private PluginResult LocateReply(PluginLocate.Found found)
    {
        if (
            found.OfflineNear.Any(id =>
                _state.Partitions.TryGetValue(id, out PartitionOwnership? claimed)
                && (claimed.Node != null || claimed.Recovering)
            )
        )
            return PluginResult.Failure(PluginResultCode.Unavailable);
        if (found.Partition == 0)
            return Placement(PluginLocateWire.None());
        if (!found.Online)
            return Placement(PluginLocateWire.Offline(found.Partition));
        var owner = ResolvePluginOwner(
            new PluginTarget { Kind = PluginTargetKind.Partition, Partition = found.Partition }
        );
        return owner.Code == PluginResultCode.Success
            ? Placement(PluginLocateWire.Online(found.Partition, owner.Owner.Node))
            : PluginResult.Failure(PluginResultCode.Unavailable);

        static PluginResult Placement(byte[] payload) =>
            new() { Code = PluginResultCode.Success, Payload = payload };
    }
}
