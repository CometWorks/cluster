using System.Net;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

/// <summary>
/// partitionAt=v1: which unit's neighborhood holds a world position, for a caller that wants to act there (create a
/// grid, inspect, clean up) on the node that already simulates it.
/// <para>
/// The occupancy is the voxel reset's (<see cref="VoxelResetOccupancy"/>): every unit where its owner last reported it,
/// or at its parked sphere while it is offline. A unit covers a position within the sync distance D of one of its
/// spheres. A fast unit is left out. Among covering units one with an owner wins, since it is already simulated; then
/// the smallest distance, then the lower unit id. When none covers, the nearest unit is returned, uncovered.
/// </para>
/// <para>
/// SE-2946: there are no partitions, so <c>Partition</c> is always null and the answer names the unit and its owner. The
/// route and the contract keep their names for Quasar and the CLI.
/// </para>
/// </summary>
internal static class PartitionAt
{
    /// <summary>The largest coordinate magnitude accepted, in meters: far beyond any world, far below a squared overflow.</summary>
    internal const double MaxCoordinate = 1e12;

    /// <summary>The unit at a position in a built occupancy, within <paramref name="syncDistance"/>.
    /// <paramref name="partial"/> is passed through as the answer's <c>Partial</c>.</summary>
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
            .Select(o => new Candidate(
                o.Unit,
                o.Offline,
                o.Node,
                o.Spheres.Min(s => Distance(x, y, z, s[0], s[1], s[2]) - s[3]) - syncDistance
            ))
            // Covered and owned, then covered and offline, then the rest; nearest within each, the lower id on a tie.
            .MinBy(c => (c.Distance < 0 ? (c.Node != null ? 0 : 1) : 2, c.Distance, c.Unit));
        return new(
            found?.Distance < 0,
            null,
            found?.Offline == true,
            found?.Node,
            found?.Distance,
            found == null ? null : syncDistance,
            occupancy.AgeSeconds,
            occupancy.Complete,
            occupancy.Reason,
            partial,
            found?.Unit
        );
    }

    private sealed record Candidate(long Unit, bool Offline, string? Node, double Distance);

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
    /// <summary>partitionAt=v1: the unit at a position now, or null without a registry.</summary>
    internal Admin.PartitionAtPosition? PartitionAtNow(double x, double y, double z) =>
        _registry is { }
            ? PartitionAt.Locate(
                x,
                y,
                z,
                VoxelResetOccupancyNow(),
                // A registry is built only with an admission (the constructor).
                _options.Admission!.SyncDistance,
                null
            )
            : null;

    /// <summary>The voxel reset occupancy now (GET /registry/voxel-reset-occupancy, partitionAt).</summary>
    private VoxelResetOccupancy VoxelResetOccupancyNow() =>
        VoxelResetOccupancy.Build(_registry!.UnitOccupants(), _registry!.LoneBodies());

    /// <summary><c>GET /admin/v1/partitions/at?x=&amp;y=&amp;z=</c>: query scope, coordinates in meters.</summary>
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
            WriteAdminError(context, 503, "registry_unavailable", "No registry.");
    }
}
