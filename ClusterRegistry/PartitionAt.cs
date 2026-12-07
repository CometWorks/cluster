using System.Net;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

/// <summary>
/// partitionAt=v1: which partition's neighbourhood holds a world position, for a caller that wants to act there (create
/// a grid, inspect, clean up) on the node that already simulates it. A grid created anywhere belongs to its creating node
/// first and the co-location pass moves it later when it lands in another node's envelope; asking first saves that move.
/// <para>
/// The occupancy is the voxel reset's (<see cref="VoxelResetOccupancy"/>): the last complete report pass, the offline
/// rows, and the spheres a live partition the pass does not list was last seen with. It is incomplete while a live
/// partition has no known position, and then an uncovered answer does not mean the space is empty.
/// </para>
/// <para>
/// A partition with a row in the pass covers a position within the co-location envelope D + m (sync distance plus
/// margin, from its node's report) of one of its member spheres: the raw gap the co-location pass measures between two
/// partitions, with the position as a point. Any other partition covers it within the sync distance D, the distance at
/// which a static grid wakes an offline one (<c>OfflineDemandThreshold</c>). A node that predates member spheres, or an
/// offline row without them, is judged by its bounding sphere. A fast partition (T-0292) is left out: it joins and wakes
/// nothing until it slows down. Among covering partitions one on a node in the pass wins, since it is already simulated;
/// then the smallest distance, then the lower id. When none covers, the nearest partition is returned, uncovered.
/// </para>
/// </summary>
internal static class PartitionAt
{
    /// <summary>The largest coordinate magnitude accepted, in metres: far beyond any world, far below a squared overflow.</summary>
    internal const double MaxCoordinate = 1e12;

    /// <summary>The partition at a position in a built occupancy. <paramref name="syncDistance"/> is the envelope of an
    /// occupant without a report row; <paramref name="partial"/> is why the newest pass was partial, passed through.
    /// <paramref name="radius"/> makes the position a sphere (PluginSdk LocatePointAsync): it covers when it touches an
    /// envelope, and Distance is from its surface.</summary>
    internal static Admin.PartitionAtPosition Locate(
        double x,
        double y,
        double z,
        VoxelResetOccupancy occupancy,
        double syncDistance,
        string? partial,
        double radius = 0
    )
    {
        Candidate? found = occupancy
            .Occupants.Where(o => o.Spheres.Length > 0 && !o.Fast)
            .Select(o => new Candidate(
                o.Id,
                o.Offline,
                o.Node,
                Gap(o, x, y, z, radius, syncDistance),
                o.Envelope ?? syncDistance
            ))
            // Covered on a node in the pass, then covered elsewhere, then the rest; nearest within each, the lower id on a tie.
            .MinBy(c => (c.Distance < 0 ? (c.Node != null ? 0 : 1) : 2, c.Distance, c.Id));
        return new(
            found?.Distance < 0,
            found?.Id,
            found?.Offline == true,
            found?.Node,
            found?.Distance,
            found?.Envelope,
            occupancy.AgeSeconds,
            occupancy.Complete,
            occupancy.Reason,
            partial
        );
    }

    /// <summary>How far a sphere of <paramref name="radius"/> at a position is outside an occupant's envelope: below 0
    /// when it touches it. The occupant has spheres.</summary>
    internal static double Gap(
        VoxelResetOccupancy.Occupant occupant,
        double x,
        double y,
        double z,
        double radius,
        double syncDistance
    ) =>
        occupant.Spheres.Min(s => Distance(x, y, z, s[0], s[1], s[2]) - s[3])
        - (occupant.Envelope ?? syncDistance)
        - radius;

    private sealed record Candidate(
        ulong Id,
        bool Offline,
        string? Node,
        double Distance,
        double Envelope
    );

    private static double Distance(double x, double y, double z, double cx, double cy, double cz)
    {
        double dx = x - cx,
            dy = y - cy,
            dz = z - cz;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }
}

internal sealed partial class DirectGateway
{
    /// <summary>partitionAt=v1: the partition at a position now, or null without a registry or before the first
    /// complete report pass.</summary>
    internal Admin.PartitionAtPosition? PartitionAtNow(double x, double y, double z) =>
        OccupancyNow() is { } occupancy
            ? PartitionAt.Locate(
                x,
                y,
                z,
                occupancy,
                // A registry is built only with an admission (the constructor).
                _options.Admission!.SyncDistance,
                _missingReports
            )
            : null;

    /// <summary>partitionAt=v1's occupancy now, or null without a registry or before the first complete report
    /// pass.</summary>
    private VoxelResetOccupancy? OccupancyNow() =>
        _registry is { } registry && _lastPartitionReports is { } pass
            ? VoxelResetOccupancy.Build(
                DateTime.UtcNow,
                pass,
                OfflineRowsNow().Partitions,
                registry.LivePartitions(),
                _voxelResetMemory
            )
            : null;

    private readonly object _offlineRowsLock = new();
    private OfflineTable _offlineRows = new(0, false, []);

    /// <summary>The offline table, copied again only when it changed: the NPC census and each plugin lookup
    /// (PluginLocate) read it without sorting and copying every row under the registry lock.</summary>
    private OfflineTable OfflineRowsNow()
    {
        lock (_offlineRowsLock)
        {
            OfflineTable offline = _registry!.OfflinePartitions(_offlineRows.Revision);
            if (!offline.Unchanged)
                _offlineRows = offline;
            return _offlineRows;
        }
    }

    /// <summary><c>GET /admin/v1/partitions/at?x=&amp;y=&amp;z=</c>: query scope, coordinates in metres.</summary>
    private void AdminPartitionAt(HttpListenerContext context)
    {
        double Coordinate(string key) =>
            double.TryParse(
                Required(context, key),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out double value
            )
            && Math.Abs(value) <= PartitionAt.MaxCoordinate
                ? value
                : throw new ArgumentException(
                    $"Query parameter '{key}' must be a number of magnitude at most {PartitionAt.MaxCoordinate:0e0}"
                );
        double x = Coordinate("x"),
            y = Coordinate("y"),
            z = Coordinate("z");
        if (PartitionAtNow(x, y, z) is { } found)
            WriteAdminEnvelope(context, found);
        else
            WriteAdminError(
                context,
                503,
                "partition_reports_unavailable",
                "No complete partition report pass yet."
            );
    }
}
