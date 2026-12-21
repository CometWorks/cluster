namespace ClusterRegistry;

/// <summary>SE-2911: the respawn points of units (UnitRespawns.cs).</summary>
internal static partial class SelfTest
{
    private static string RespawnPoint(long room, long grid) =>
        $$"""{"Origin":"one","RespawnEntityId":{{room}},"GridEntityId":{{grid}},"PartitionId":1,"Generation":1}""";

    /// <summary>Only the unit's owner sets its points, they outlast a restart and an unload, and the list leaves out
    /// units without any.</summary>
    private static void TestUnitRespawns()
    {
        using var bed = new UnitBed();
        string points = "[" + RespawnPoint(11, 21) + "]";
        // The log names what summoned a unit: a respawn without a reason, else the node's reason, cleaned.
        UnitAssert(DirectGateway.SummonReason(null) == "a respawn", "no reason: a respawn");
        UnitAssert(DirectGateway.SummonReason("") == "a respawn", "empty reason: a respawn");
        UnitAssert(DirectGateway.SummonReason("remote use") == "remote use", "remote use kept");
        UnitAssert(
            DirectGateway.SummonReason("remote\r\nuse\nforged line") == "remote",
            "the reason is one cleaned line"
        );
        UnitAssert(bed.Registry.UnitRespawns().Length == 0, "no unit has points at first");
        UnitAssert(
            !bed.Registry.ReportUnitRespawns("two", TestUnit, points),
            "a node that doesn't own the unit can't set its points"
        );
        UnitAssert(
            bed.Registry.ReportUnitRespawns("one", TestUnit, points),
            "the owner sets the points"
        );
        UnitAssert(
            !bed.Registry.ReportUnitRespawns("one", TestUnit, points),
            "the same points again change nothing"
        );
        UnitAssert(
            !bed.Registry.ReportUnitRespawns("one", TestUnit + 1, points),
            "an unknown unit has no points"
        );
        bed.Reopen();
        UnitAssert(
            bed.Registry.UnitRespawns() is [{ Unit: TestUnit } report] && report.Points == points,
            "the points outlast a restart"
        );
        UnitAssert(
            bed.Registry.ReportUnitRespawns("one", TestUnit, "[]")
                && bed.Registry.UnitRespawns().Length == 0,
            "a unit whose rooms are gone leaves the list"
        );
        bed.Registry.ReportUnitRespawns("one", TestUnit, points);
        bed.Registry.UnloadUnit(TestUnit);
        bed.Beat("one", UnitReportOf(UnitReport.Sim, 1, handled: 1));
        SaveTestUnit(bed, "one", 100);
        bed.Beat("one", Offer(1, 1, 100));
        UnitAssert(bed.Row.Offline, "the unit is offline");
        UnitAssert(
            bed.Registry.UnitRespawns().Length == 1,
            "an offline unit keeps the points its owner last reported"
        );
        UnitAssert(
            !bed.Registry.ReportUnitRespawns("one", TestUnit, "[]"),
            "nobody reports for an offline unit"
        );
    }
}
