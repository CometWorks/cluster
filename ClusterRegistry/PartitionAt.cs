using System.Net;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

/// <summary>
/// partitionAt=v1: which partition's neighbourhood holds a world position, for a caller that wants to act there (create
/// a grid, inspect, clean up) on the node that already simulates it. A grid created anywhere belongs to its creating node
/// first and the co-location pass moves it later when it lands in another node's envelope; asking first saves that move.
/// <para>
/// An online partition covers a position when the position is within the co-location envelope D + m (sync distance plus
/// margin) of one of its member spheres: the raw gap the co-location pass measures between two partitions, with the
/// position as a point. An offline one covers it within the sync distance D, the distance at which a static grid wakes
/// it (<c>OfflineDemandThreshold</c>). A node that predates member spheres, or an offline row without them, is judged by
/// its bounding sphere; otherwise the bounding sphere is not used, as it reads kilometres of false cover on a spread-out
/// partition. The pass also adds a closing-speed lookahead, so a moving partition may join a grid from further out.
/// </para>
/// <para>
/// Online partitions come from the last complete report pass, with the envelope of their node's report; a partition the
/// pass lists while its offline row still stands is mid-load and counts as online. Among covering partitions an online
/// one wins, since it is already simulated; then the smallest distance, then the lower id. When none covers, the nearest
/// partition is returned, uncovered.
/// </para>
/// </summary>
internal static class PartitionAt
{
    internal static Admin.PartitionAtPosition Locate(
        double x,
        double y,
        double z,
        DateTime now,
        (DateTime At, (string Node, PartitionReport Report)[] Reports) pass,
        IEnumerable<OfflinePartition> offline,
        double syncDistance
    )
    {
        var online = pass
            .Reports.SelectMany(r =>
                r.Report.Partitions.Select(p => (r.Node, r.Report, Partition: p))
            )
            .ToArray();
        HashSet<ulong> listed = [.. online.Select(o => o.Partition.Id)];
        var candidates = online
            .Select(o =>
            {
                PartitionSphere s = o.Partition.Sphere;
                double envelope = o.Report.SyncDistance + o.Report.Margin;
                double gap = Gap(x, y, z, Rows(o.Partition.MemberSpheres, s.X, s.Y, s.Z, s.Radius));
                return (
                    Id: o.Partition.Id,
                    Offline: false,
                    Node: (string?)o.Node,
                    Distance: gap - envelope,
                    Envelope: envelope
                );
            })
            .Concat(
                offline
                    .Where(r => !listed.Contains(r.Partition))
                    .Select(r =>
                        (
                            Id: r.Partition,
                            Offline: true,
                            Node: (string?)null,
                            Distance: Gap(x, y, z, Rows(r.MemberSpheres, r.X, r.Y, r.Z, r.Radius))
                                - syncDistance,
                            Envelope: syncDistance
                        )
                    )
            )
            .ToArray();
        double age = Math.Round(Math.Max(0, (now - pass.At).TotalSeconds), 1);
        if (candidates.Length == 0)
            return new(false, null, false, null, null, null, age);
        // Covered online, then covered offline, then the rest; nearest within each, the lower id on a tie.
        var found = candidates.MinBy(c =>
            (c.Distance < 0 ? (c.Offline ? 1 : 0) : 2, c.Distance, c.Id)
        );
        return new(
            found.Distance < 0,
            found.Id,
            found.Offline,
            found.Node,
            found.Distance,
            found.Envelope,
            age
        );
    }

    /// <summary>The usable [x,y,z,radius,...] member rows, or the bounding sphere when there are none.</summary>
    private static double[][] Rows(
        double[][]? members,
        double x,
        double y,
        double z,
        double radius
    ) =>
        members?.Where(r => r.Length >= 4).ToArray() is { Length: > 0 } rows
            ? rows
            :
            [
                [x, y, z, radius],
            ];

    /// <summary>Metres from the point to the nearest row's surface, negative inside one; speed and velocity are ignored.</summary>
    private static double Gap(double x, double y, double z, double[][] rows) =>
        rows.Min(r => Distance(x, y, z, r[0], r[1], r[2]) - r[3]);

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
        _registry is { } registry
        && _options.Admission is { } admission
        && _lastPartitionReports is { } pass
            ? PartitionAt.Locate(
                x,
                y,
                z,
                DateTime.UtcNow,
                pass,
                registry.OfflinePartitions(0).Partitions,
                admission.SyncDistance
            )
            : null;

    /// <summary><c>GET /admin/v1/partitions/at?x=&amp;y=&amp;z=</c>: query scope, finite coordinates in metres.</summary>
    private void AdminPartitionAt(HttpListenerContext context)
    {
        double Coordinate(string key) =>
            double.TryParse(
                Required(context, key),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out double value
            ) && double.IsFinite(value)
                ? value
                : throw new ArgumentException($"Query parameter '{key}' must be a finite number");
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
