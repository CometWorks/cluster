namespace ClusterRegistry;

/// <summary>SE-2941: the services that learned about grids from partitions see units too.</summary>
internal static partial class SelfTest
{
    /// <summary>
    /// A unit keeps the voxel reset away from its asteroid, online (where its owner reports it) and offline (its parked
    /// sphere), and partitionAt places a position next to it on its owner; a unit whose position the Gateway doesn't
    /// know makes the occupancy incomplete, as a partition without one does.
    /// </summary>
    private static void TestUnitVoxelReset()
    {
        using var bed = new UnitBed();
        DateTime now = DateTime.UtcNow;
        (DateTime, (string, PartitionReport)[]) pass = (now, [("one", new(3000, 1000, [], 0))]);
        VoxelResetOccupancy Occupancy() =>
            VoxelResetOccupancy.Build(now, pass, [], [], new(), bed.Registry.UnitOccupants());
        static bool Holds(VoxelResetOccupancy occupancy, params double[] sphere) =>
            occupancy.Spheres.Any(x => x.Take(4).SequenceEqual(sphere));

        UnitAssert(
            Occupancy() is { Complete: false, Reason: { } reason } && reason.Contains("unit"),
            "a unit at an unknown place makes the occupancy incomplete"
        );
        bed.Beat(
            "one",
            new UnitReport(
                TestUnit,
                UnitReport.Sim,
                1,
                Handled: 1,
                Place: new UnitPlace(5000, 0, 0, 40, false)
            )
        );
        VoxelResetOccupancy online = Occupancy();
        UnitAssert(
            online.Complete && Holds(online, 5000, 0, 0, 40),
            "an online unit blocks the reset where its owner reports it"
        );
        UnitAssert(
            PartitionAt.Locate(5100, 0, 0, online, 3000, null)
                is { Covered: true, Node: "one", Offline: false, Partition: null },
            "partitionAt places a position next to an online unit on its owner"
        );

        bed.Registry.UnloadUnit(TestUnit);
        bed.Beat("one", UnitReportOf(UnitReport.Sim, 1, handled: 1));
        SaveTestUnit(bed, "one", 100);
        bed.Beat("one", Offer(1, 1, 100));
        UnitAssert(bed.Row.Offline, "the unit is offline");
        VoxelResetOccupancy offline = Occupancy();
        UnitAssert(
            offline.Complete && Holds(offline, 10, 20, 30, 40),
            "an offline unit blocks the reset at its parked sphere"
        );
        UnitAssert(
            PartitionAt.Locate(100, 20, 30, offline, 3000, null)
                is { Covered: true, Node: null, Offline: true },
            "partitionAt finds an offline unit"
        );
    }
}
