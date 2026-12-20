using System.Text.Json.Serialization;

namespace ClusterRegistry;

/// <summary>
/// SE-1595: everything the World Authority's voxel reset must keep away from, as [x,y,z,r] member spheres: the
/// members of every partition in the last complete report pass of the serving nodes, plus the members of every
/// offline partition. SE-2941: and every unit, online where its owner last reported it, offline at its parked sphere.
/// <para>
/// SE-1706: a live partition the pass does not list is judged by the member spheres it was last seen with
/// (<see cref="Memory"/>), since its saved content may come back there. One its owner left out of a complete report
/// for <see cref="MemberlessAfter"/> with no known position is memberless: its content left the node (a grid closed
/// by trash, MES or combat) and the node keeps the lease until its drain releases it (NodeScaling reads such a row the
/// same way). Live on Octahedron those rows were always there, and the reset waited for them forever. Complete is
/// false only while a partition has no known position at all: never seen and recovering, unowned, owned by a node
/// that did not report, or new since the pass.
/// </para>
/// </summary>
internal sealed record VoxelResetOccupancy(
    [property: JsonPropertyName("complete")] bool Complete,
    [property: JsonPropertyName("reason")] string? Reason,
    [property: JsonPropertyName("ageSeconds")] double AgeSeconds,
    [property: JsonPropertyName("spheres")] double[][] Spheres,
    [property: JsonPropertyName("remembered")] int Remembered = 0,
    [property: JsonPropertyName("memberless")] int Memberless = 0
)
{
    internal static readonly TimeSpan MemberlessAfter = TimeSpan.FromSeconds(60);

    internal readonly record struct LivePartition(ulong Id, string? Node, bool Recovering);

    /// <summary>partitionAt=v1: one partition's spheres as Build counts them. Node: the node that reported it, or for a
    /// remembered one its registry owner when that node is in the pass; null for an offline one. Envelope: D + m of the
    /// report that listed it, null when remembered or offline. Fast: the report marks it fast.</summary>
    internal readonly record struct Occupant(
        ulong Id,
        string? Node,
        bool Offline,
        double[][] Spheres,
        double? Envelope,
        bool Fast,
        long Unit = 0
    );

    /// <summary>SE-2941: a unit as the occupancy counts it. Sphere is [x, y, z, r]: where its owner last reported it,
    /// or its parked sphere when it is offline; null while the Gateway knows no position of it. Node is the owner, null
    /// for an offline unit.</summary>
    internal readonly record struct UnitOccupant(
        long Unit,
        string? Node,
        bool Offline,
        double[]? Sphere,
        bool Fast,
        double[][]? Riders = null
    );

    /// <summary>The radius around a far rider of a unit (a bag or a logged-off body, SE-2939) that the reset keeps out.</summary>
    internal const double RiderMeters = 10;

    /// <summary>partitionAt=v1: the partitions behind <see cref="Spheres"/>, one each.</summary>
    [JsonIgnore]
    public Occupant[] Occupants { get; init; } = [];

    /// <summary>What the Gateway has seen of each partition, across passes. Lives as long as the Gateway process.</summary>
    internal sealed class Memory
    {
        internal readonly Dictionary<ulong, double[][]> LastSpheres = [];
        internal readonly Dictionary<ulong, DateTime> UnlistedSince = [];

        /// <summary>Every complete pass, so a partition listed only briefly (a recovery whose grid trash then closes)
        /// is remembered too, not just the ones that happen to be listed when the World Authority asks.</summary>
        internal void Observe((string Node, PartitionReport Report)[] reports)
        {
            lock (this)
                foreach (PartitionInfo partition in reports.SelectMany(x => x.Report.Partitions))
                {
                    LastSpheres[partition.Id] = Rows(partition);
                    UnlistedSince.Remove(partition.Id);
                }
        }
    }

    private static double[][] Rows(PartitionInfo partition)
    {
        PartitionSphere s = partition.Sphere;
        // A node predating memberSpheres: the bounding sphere covers every member.
        return partition.MemberSpheres is { Length: > 0 } member
            ? [.. member.Where(x => x.Length >= 4)]
            :
            [
                [s.X, s.Y, s.Z, s.Radius],
            ];
    }

    /// <summary>SE-2728: the rows that keep a voxel from its reset. A loose member (a node's ninth value 1: loose ore,
    /// stone or items, a meteor, a missile) does not; the node that holds it removes the floating ones when the reset
    /// reaches it. Occupants keep every row: partitionAt places loose members too.</summary>
    internal static IEnumerable<double[]> Blocking(double[][] rows) =>
        rows.Where(x => x.Length < 9 || x[8] == 0);

    internal static VoxelResetOccupancy Build(
        DateTime now,
        (DateTime At, (string Node, PartitionReport Report)[] Reports)? pass,
        IEnumerable<OfflinePartition> offline,
        IEnumerable<LivePartition> livePartitions,
        Memory memory,
        IEnumerable<UnitOccupant>? units = null
    )
    {
        lock (memory)
            return BuildLocked(now, pass, offline, livePartitions, memory, units ?? []);
    }

    private static VoxelResetOccupancy BuildLocked(
        DateTime now,
        (DateTime At, (string Node, PartitionReport Report)[] Reports)? pass,
        IEnumerable<OfflinePartition> offline,
        IEnumerable<LivePartition> livePartitions,
        Memory memory,
        IEnumerable<UnitOccupant> units
    )
    {
        if (pass is not { } reports)
            return new(false, "no complete partition report pass yet", 0, []);
        var spheres = new List<double[]>();
        var known = new HashSet<ulong>();
        var occupants = new List<Occupant>();
        foreach ((string node, PartitionReport report) in reports.Reports)
        foreach (PartitionInfo partition in report.Partitions)
        {
            known.Add(partition.Id);
            double[][] rows = Rows(partition);
            spheres.AddRange(Blocking(rows));
            occupants.Add(
                new(
                    partition.Id,
                    node,
                    false,
                    rows,
                    report.SyncDistance + report.Margin,
                    partition.Fast
                )
            );
            memory.LastSpheres[partition.Id] = rows;
            memory.UnlistedSince.Remove(partition.Id);
        }
        foreach (OfflinePartition row in offline)
        {
            // A row the pass lists too is mid-load: its occupant is the reported one.
            bool unlisted = known.Add(row.Partition);
            double[][] rows =
                row.MemberSpheres.Length > 0
                    ? [.. row.MemberSpheres.Where(x => x.Length >= 4)]
                    :
                    [
                        [row.X, row.Y, row.Z, row.Radius],
                    ];
            spheres.AddRange(Blocking(rows));
            if (unlisted)
                occupants.Add(new(row.Partition, null, true, rows, null, false));
            memory.LastSpheres[row.Partition] = rows;
            memory.UnlistedSince.Remove(row.Partition);
        }
        // SE-2941: a unit's grids are in no partition. One whose position is unknown (made, and its owner hasn't reported
        // yet) leaves the answer incomplete, as a partition without one does.
        var unplaced = new List<long>();
        foreach (UnitOccupant unit in units)
        {
            if (unit.Sphere is not [_, _, _, _] sphere)
            {
                unplaced.Add(unit.Unit);
                continue;
            }
            double[][] riders =
            [
                .. (unit.Riders ?? [])
                    .Where(x => x is [_, _, _])
                    .Select(x => (double[])[x[0], x[1], x[2], RiderMeters]),
            ];
            spheres.Add(sphere);
            spheres.AddRange(riders);
            occupants.Add(
                new(0, unit.Node, unit.Offline, [sphere, .. riders], null, unit.Fast, unit.Unit)
            );
        }
        HashSet<string> reporters = [.. reports.Reports.Select(x => x.Node)];
        HashSet<ulong> alive = [.. known];
        var missing = new List<ulong>();
        int remembered = 0,
            memberless = 0;
        foreach (LivePartition live in livePartitions)
        {
            alive.Add(live.Id);
            if (known.Contains(live.Id))
                continue;
            if (memory.LastSpheres.TryGetValue(live.Id, out double[][]? last))
            {
                spheres.AddRange(Blocking(last));
                occupants.Add(
                    new(
                        live.Id,
                        live.Node is { } owner && reporters.Contains(owner) ? owner : null,
                        false,
                        last,
                        null,
                        false
                    )
                );
                remembered++;
                continue;
            }
            if (live.Recovering || live.Node == null || !reporters.Contains(live.Node))
            {
                missing.Add(live.Id);
                continue;
            }
            // The owner reported everything it simulates, and this one was not in it.
            if (!memory.UnlistedSince.TryGetValue(live.Id, out DateTime since))
                memory.UnlistedSince[live.Id] = since = reports.At;
            if (reports.At - since >= MemberlessAfter)
                memberless++;
            else
                missing.Add(live.Id);
        }
        // Rows that are gone (retired, reaped) are forgotten.
        foreach (ulong gone in memory.LastSpheres.Keys.Where(x => !alive.Contains(x)).ToArray())
            memory.LastSpheres.Remove(gone);
        foreach (ulong gone in memory.UnlistedSince.Keys.Where(x => !alive.Contains(x)).ToArray())
            memory.UnlistedSince.Remove(gone);
        double age = Math.Round(Math.Max(0, (now - reports.At).TotalSeconds), 1);
        string? reason =
            missing.Count == 0
                ? null
                : $"partitions without a known position: {string.Join(",", missing.Take(4))}"
                    + (missing.Count > 4 ? $" (+{missing.Count - 4})" : "");
        if (unplaced.Count > 0)
            reason =
                (reason == null ? "" : reason + "; ")
                + $"units without a known position: {string.Join(",", unplaced.Take(4))}"
                + (unplaced.Count > 4 ? $" (+{unplaced.Count - 4})" : "");
        return reason == null
            ? new(true, null, age, spheres.ToArray(), remembered, memberless)
            {
                Occupants = [.. occupants],
            }
            : new(false, reason, age, spheres.ToArray(), remembered, memberless)
            {
                Occupants = [.. occupants],
            };
    }
}

internal sealed partial class GatewayRegistry
{
    /// <summary>SE-1595: partitions that hold content and are not offline (not retired by a merge), with their owner.</summary>
    public VoxelResetOccupancy.LivePartition[] LivePartitions()
    {
        lock (_lock)
            return _state
                .Partitions.Where(x =>
                    !IsRetired(x.Key) && !_state.OfflinePartitions.ContainsKey(x.Key)
                )
                .Select(x => new VoxelResetOccupancy.LivePartition(
                    x.Key,
                    x.Value.Node,
                    x.Value.Recovering
                ))
                .ToArray();
    }
}

internal sealed partial class GatewayRegistry
{
    /// <summary>SE-2941: every unit with where it is: an online one where its owner last reported it (the newest report,
    /// however old: its grids may be there still), else its parked sphere; an offline one at its parked sphere. The
    /// sphere grows by <c>unit.looseMeters</c> (1000 m): the floating objects and bags a unit adopts ride with it that far
    /// outside its grids (SE-2939).</summary>
    public VoxelResetOccupancy.UnitOccupant[] UnitOccupants()
    {
        lock (_lock)
        {
            double loose =
                _state.HandoverConfig.TryGetValue("unit.looseMeters", out string? value)
                && double.TryParse(
                    value,
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out double parsed
                )
                    ? parsed
                    : 1000;
            double[]? Grown(double[]? sphere) =>
                sphere is { Length: >= 4 }
                    ? [sphere[0], sphere[1], sphere[2], sphere[3] + loose]
                    : sphere;
            return
            [
                .. _state.Units.Values.Select(row =>
                    row.Offline
                        ? new VoxelResetOccupancy.UnitOccupant(
                            row.Unit,
                            null,
                            true,
                            Grown(row.Sphere),
                            false,
                            _state.UnitRiders.GetValueOrDefault(row.Unit)
                        )
                    : _unitPlaces.TryGetValue(row.Unit, out var place)
                        ? new VoxelResetOccupancy.UnitOccupant(
                            row.Unit,
                            row.Owner.Node,
                            false,
                            Grown([
                                place.Place.X,
                                place.Place.Y,
                                place.Place.Z,
                                place.Place.Radius,
                            ]),
                            place.Place.Fast,
                            _state.UnitRiders.GetValueOrDefault(row.Unit)
                        )
                    : new VoxelResetOccupancy.UnitOccupant(
                        row.Unit,
                        row.Owner.Node,
                        false,
                        Grown(row.Sphere),
                        false,
                        _state.UnitRiders.GetValueOrDefault(row.Unit)
                    )
                ),
            ];
        }
    }
}
