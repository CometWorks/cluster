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
/// SE-2941: a unit is an occupant too (its owner's last reported sphere, or its parked one), within D like an offline
/// row; the answer then names its owner as the node, or none while it is offline, and no partition.
/// </para>
/// </summary>
internal static class PartitionAt
{
    /// <summary>The largest coordinate magnitude accepted, in metres: far beyond any world, far below a squared overflow.</summary>
    internal const double MaxCoordinate = 1e12;

    /// <summary>The partition at a position in a built occupancy. <paramref name="syncDistance"/> is the envelope of an
    /// occupant without a report row; <paramref name="partial"/> is why the newest pass was partial, passed through.</summary>
    internal static Admin.PartitionAtPosition Locate(
        double x,
        double y,
        double z,
        VoxelResetOccupancy occupancy,
        double syncDistance,
        string? partial
    )
    {
        Candidate? found = occupancy
            .Occupants.Where(o => o.Spheres.Length > 0 && !o.Fast)
            .Select(o =>
            {
                double envelope = o.Envelope ?? syncDistance;
                double gap = o.Spheres.Min(s => Distance(x, y, z, s[0], s[1], s[2]) - s[3]);
                return new Candidate(o.Id, o.Offline, o.Node, gap - envelope, envelope, o.Unit);
            })
            // Covered on a node in the pass, then covered elsewhere, then the rest; nearest within each, the lower id on a tie.
            .MinBy(c => (c.Distance < 0 ? (c.Node != null ? 0 : 1) : 2, c.Distance, c.Id, c.Unit));
        // SE-2941: a unit has no partition id; the answer names its owner (null while offline).
        return new(
            found?.Distance < 0,
            found is { Unit: 0 } partition ? partition.Id : null,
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

    private sealed record Candidate(
        ulong Id,
        bool Offline,
        string? Node,
        double Distance,
        double Envelope,
        long Unit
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
    /// <summary>partitionAt=v1: the partition or unit at a position now, or null without a registry or before the
    /// first complete report pass (with partitions on).</summary>
    internal Admin.PartitionAtPosition? PartitionAtNow(double x, double y, double z) =>
        _registry is { } registry && OccupancyPass is { }
            ? PartitionAt.Locate(
                x,
                y,
                z,
                VoxelResetOccupancyNow(),
                // A registry is built only with an admission (the constructor).
                _options.Admission!.SyncDistance,
                _missingReports
            )
            : null;

    /// <summary>The voxel reset occupancy now (GET /registry/voxel-reset-occupancy, partitionAt).</summary>
    private VoxelResetOccupancy VoxelResetOccupancyNow() =>
        VoxelResetOccupancy.Build(
            DateTime.UtcNow,
            OccupancyPass,
            _registry!.OfflinePartitions(0).Partitions,
            _registry.LivePartitions(),
            _voxelResetMemory,
            _registry.UnitOccupants()
        );

    /// <summary>The report pass the occupancy reads. SE-2941: with partitions off the Gateway runs no partition report
    /// pass; there are no partitions to report, so an empty pass taken now stands in for it and the units fill the
    /// occupancy.</summary>
    private (DateTime At, (string Node, PartitionReport Report)[] Reports)? OccupancyPass =>
        PartitionsOnNow ? _lastPartitionReports : (DateTime.UtcNow, []);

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
