namespace ClusterRegistry;

/// <summary>SE-2941: the services that learned about grids from partitions see units too.</summary>
internal static partial class SelfTest
{
    /// <summary>
    /// A unit keeps the voxel reset away from its asteroid, online (where its owner reports it) and offline (its parked
    /// sphere); a unit whose position the Gateway doesn't know makes the occupancy incomplete.
    /// </summary>
    private static void TestUnitVoxelReset()
    {
        using var bed = new UnitBed();
        VoxelResetOccupancy Occupancy() => VoxelResetOccupancy.Build(bed.Registry.UnitOccupants());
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
        UnitAssert(
            Holds(Occupancy(), 5000, 0, 0, 1040),
            "an online unit whose owner (an older build) doesn't tell its bags keeps unit.looseMeters (1000) around it"
        );
        bed.Beat(
            "one",
            new UnitReport(
                TestUnit,
                UnitReport.Sim,
                1,
                Handled: 1,
                Place: new UnitPlace(5000, 0, 0, 40, false, BagsTold: true)
            )
        );
        UnitReport Moving(double speed) =>
            new(
                TestUnit,
                UnitReport.Sim,
                1,
                Handled: 1,
                Place: new UnitPlace(5000, 0, 0, 40, false, Speed: speed, BagsTold: true)
            );
        bed.Beat("one", Moving(20));
        UnitAssert(
            Holds(Occupancy(), 5000, 0, 0, 1040),
            "a moving unit keeps the margin: it can be nearer when the reset runs"
        );
        bed.Beat("one", Moving(0));
        // SE-2939: a bag further out rides the unit too, and its place is protected.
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
                is { Covered: true, Node: "one", Partition: null, Unit: TestUnit },
            "partitionAt places a position at a far rider on the unit's owner"
        );
        UnitAssert(
            online.Complete && Holds(online, 5000, 0, 0, 40),
            "an online unit blocks the reset where its owner reports it, at its own size (SE-3227)"
        );
        UnitAssert(
            PartitionAt.Locate(5100, 0, 0, online, 3000, null)
                is { Covered: true, Node: "one", Offline: false, Partition: null },
            "partitionAt places a position next to an online unit on its owner"
        );
        UnitAssert(
            PartitionAt.Locate(5e6, 0, 0, online, 3000, null) is { Covered: false, Node: "one" },
            "partitionAt names the nearest unit, uncovered, far from every unit"
        );

        bed.Registry.UnloadUnit(TestUnit);
        bed.Beat("one", UnitReportOf(UnitReport.Sim, 1, handled: 1));
        SaveTestUnit(bed, "one", 100);
        bed.Beat("one", Offer(1, 1, 100));
        UnitAssert(bed.Row.Offline, "the unit is offline");
        VoxelResetOccupancy offline = Occupancy();
        UnitAssert(
            offline.Complete && Holds(offline, 10, 20, 30, 1040),
            "an offline unit whose bags aren't known blocks the reset with unit.looseMeters around its parked sphere"
        );
        long stamp = bed.Registry.OfflineUnitGridsMissing(0, 1) is [{ Unit: TestUnit } missing]
            ? missing.Stamp
            : 0;
        UnitAssert(
            bed.Registry.SetUnitGrids(new(TestUnit, stamp, []))
                && Holds(Occupancy(), 10, 20, 30, 1040)
                && bed.Registry.OfflineUnitGridsMissing(0, 1).Length == 1,
            "an older build's rows leave the bags unknown: a node still reads them from the save"
        );
        UnitAssert(
            bed.Registry.SetUnitGrids(
                new(
                    TestUnit,
                    stamp,
                    [],
                    [
                        [9000, 0, 0],
                        [500, 20, 30],
                    ],
                    new UnitKeep([7], ["Drone"])
                )
            )
                && bed.Registry.OfflineUnitGridsMissing(0, 1).Length == 0,
            "a node reads the bags and the owners from the save"
        );
        UnitAssert(
            bed.Registry.OfflineKeeps() is { Count: 1 } keeps && keeps[TestUnit].Owners is [7],
            "an offline unit says whom it can be loaded for (SE-3262)"
        );
        offline = Occupancy();
        UnitAssert(
            Holds(offline, 10, 20, 30, 40)
                && Holds(offline, 500, 20, 30, VoxelResetOccupancy.RiderMeters),
            "an offline unit blocks the reset at its own size, and each of its bags does at its place (SE-3227)"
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

        string body = Convert.ToBase64String(
            System.Text.Encoding.UTF8.GetBytes(
                "<MyObjectBuilder_Character><PositionAndOrientation><Position x=\"-1.5\" y=\"2E3\" z=\"3\" /></PositionAndOrientation></MyObjectBuilder_Character>"
            )
        );
        UnitAssert(
            GatewayRegistry.BodyPosition(body) is [-1.5, 2000, 3]
                && Holds(
                    VoxelResetOccupancy.Build([], [GatewayRegistry.BodyPosition(body)!]),
                    -1.5,
                    2000,
                    3,
                    VoxelResetOccupancy.RiderMeters
                ),
            "a logged-off body that stands alone blocks the reset at its place (SE-3227)"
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
