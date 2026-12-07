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
    internal const double MaxCoordinate = ClusterProtocol.PluginLocateWire.MaxCoordinate;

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
        Measured? found = Best(Measure(occupancy, x, y, z, 0), syncDistance);
        double? distance = found?.Outside(syncDistance);
        return new(
            distance < 0,
            found?.Occupant.Id,
            found?.Occupant.Offline == true,
            found?.Occupant.Node,
            distance,
            found is null ? null : found.Occupant.Envelope ?? syncDistance,
            Math.Round(occupancy.AgeSeconds, 1),
            occupancy.Complete,
            occupancy.Reason,
            partial
        );
    }

    /// <summary>Each occupant with spheres and how far a sphere of <paramref name="radius"/> at a position is from its
    /// nearest member sphere. The query's position is a point; PluginSdk LocatePointAsync asks for a sphere and reads
    /// the measures again (PluginLocate.Answer).</summary>
    internal static Measured[] Measure(
        VoxelResetOccupancy occupancy,
        double x,
        double y,
        double z,
        double radius
    ) =>
        [
            .. occupancy
                .Occupants.Where(o => o.Spheres.Length > 0)
                .Select(o => new Measured(
                    o,
                    o.Spheres.Min(s => Distance(x, y, z, s[0], s[1], s[2]) - s[3]) - radius
                )),
        ];

    /// <summary>The occupant the rule picks: covered on a node in the pass, then covered elsewhere, then the rest;
    /// nearest within each, the lower id on a tie. A fast one never.</summary>
    internal static Measured? Best(Measured[] measured, double syncDistance) =>
        measured
            .Where(m => !m.Occupant.Fast)
            .MinBy(m =>
            {
                double distance = m.Outside(syncDistance);
                return (
                    distance < 0 ? (m.Occupant.Node != null ? 0 : 1) : 2,
                    distance,
                    m.Occupant.Id
                );
            });

    internal sealed record Measured(VoxelResetOccupancy.Occupant Occupant, double Gap)
    {
        /// <summary>How far outside the occupant's envelope, below 0 when it touches it: the D + m of the report that
        /// lists it, or <paramref name="unlisted"/>.</summary>
        internal double Outside(double unlisted) => Gap - (Occupant.Envelope ?? unlisted);
    }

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
        OccupancyNow() is var (occupancy, _)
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

    private readonly object _occupancyLock = new();
    private (
        DateTime At,
        long Revision,
        VoxelResetOccupancy.LivePartition[] Live,
        VoxelResetOccupancy Occupancy
    )? _occupancy;

    /// <summary>partitionAt=v1's occupancy now, or null without a registry or before the first complete report pass,
    /// with the envelope its pass's nodes simulate a partition with, D + m. Built again only when the pass, the offline
    /// table or the live partitions changed: with the same inputs a build differs only in its age.</summary>
    private (VoxelResetOccupancy Occupancy, double Simulated)? OccupancyNow()
    {
        if (_registry is not { } registry)
            return null;
        lock (_occupancyLock)
        {
            // Its inputs are read under the lock, so a slower lookup never replaces a newer build with an older.
            if (_lastPartitionReports is not { } pass)
                return null;
            // The offline rows before the live ones: a partition loading in between is in both (its row stays until
            // the load is reported), never in neither. One unloading in between is in neither, for this lookup only:
            // the next sees the new revision and builds again.
            OfflineTable offline = OfflineRowsNow();
            VoxelResetOccupancy.LivePartition[] live = registry.LivePartitions();
            DateTime now = DateTime.UtcNow;
            if (
                _occupancy is not { } built
                || built.At != pass.At
                || built.Revision != offline.Revision
                || !built.Live.SequenceEqual(live)
            )
                _occupancy = built = (
                    pass.At,
                    offline.Revision,
                    live,
                    VoxelResetOccupancy.Build(
                        now,
                        pass,
                        offline.Partitions,
                        live,
                        _voxelResetMemory
                    )
                );
            // Unrounded: the lookup's reach reads it; the admin query rounds it (Locate).
            return (
                built.Occupancy with
                {
                    AgeSeconds = Math.Max(0, (now - built.At).TotalSeconds),
                },
                pass.Reports.Select(r => r.Report.SyncDistance + r.Report.Margin)
                    .DefaultIfEmpty(_options.Admission!.SyncDistance)
                    .Max()
            );
        }
    }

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
