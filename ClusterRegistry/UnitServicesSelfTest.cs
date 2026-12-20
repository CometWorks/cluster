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
        // SE-2939: a bag or logged-off body further out rides the unit too (a far rider), and its place is protected.
        bed.Registry.SetUnitRiders(
            TestUnit,
            "one",
            bed.Nodes["one"].Epoch,
            [
                [9000, 0, 0],
            ]
        );
        VoxelResetOccupancy online = Occupancy();
        UnitAssert(
            Holds(online, 9000, 0, 0, VoxelResetOccupancy.RiderMeters),
            "a far rider of an online unit blocks the reset at its place"
        );
        UnitAssert(
            PartitionAt.Locate(9005, 0, 0, online, 3000, null)
                is { Covered: true, Node: "one", Partition: null },
            "partitionAt places a position at a far rider on the unit's owner"
        );
        UnitAssert(
            online.Complete && Holds(online, 5000, 0, 0, 1040),
            "an online unit blocks the reset where its owner reports it, with unit.looseMeters (1000) around it for the floating objects and bags it adopts"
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
            offline.Complete && Holds(offline, 10, 20, 30, 1040),
            "an offline unit blocks the reset at its parked sphere, with unit.looseMeters around it"
        );
        UnitAssert(
            Holds(offline, 9000, 0, 0, VoxelResetOccupancy.RiderMeters),
            "a far rider of an offline unit still blocks the reset"
        );
        UnitAssert(
            PartitionAt.Locate(100, 20, 30, offline, 3000, null)
                is { Covered: true, Node: null, Offline: true },
            "partitionAt finds an offline unit"
        );
    }

    /// <summary>Only the owner sets a unit's ledger, it outlasts a restart, the World Authority reads it once the unit is
    /// offline and not before, and it goes with the unit row.</summary>
    private static void TestUnitLedgers()
    {
        using var bed = new UnitBed();
        var report = new UnitLedgerReport(
            TestUnit,
            """[{"i":5,"p":100,"b":4}]""",
            """[{"i":11,"o":5,"b":5}]""",
            "[]",
            [
                [1, 2, 3, 4],
                [1, 2],
            ]
        );
        UnitAssert(!bed.Registry.ReportUnitLedger("two", report), "only the owner reports");
        UnitAssert(bed.Registry.ReportUnitLedger("one", report), "the owner reports");
        UnitAssert(
            !bed.Registry.ReportUnitLedger("one", report),
            "the same report changes nothing"
        );
        UnitAssert(
            bed.Registry.OfflineUnitLedgers().Length == 0,
            "an online unit's ledger is its owner's to count"
        );
        bed.Reopen();
        bed.Registry.UnloadUnit(TestUnit);
        bed.Beat("one", UnitReportOf(UnitReport.Sim, 1, handled: 1));
        SaveTestUnit(bed, "one", 100);
        bed.Beat("one", Offer(1, 1, 100));
        UnitAssert(bed.Row.Offline, "the unit is offline");
        UnitAssert(
            bed.Registry.OfflineUnitLedgers() is [var offline]
                && offline.Usage == report.Usage
                && offline.SafeZones == report.SafeZones
                && offline.Spheres is [[1, 2, 3, 4]],
            "an offline unit's ledger outlasts a restart, malformed spheres dropped"
        );
        UnitAssert(
            !bed.Registry.ReportUnitLedger("one", report with { Usage = "[]" }),
            "nobody reports for an offline unit"
        );
    }
}
