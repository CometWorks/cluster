namespace ClusterRegistry;

/// <summary>
/// SE-2939: the Registry's side of the UnitLifecycle model's Regroup (Models/GhostFlip/UnitLifecycle.tla): a node's new,
/// merged, split and ended units in one request, written whole or not at all.
/// </summary>
internal static partial class SelfTest
{
    private static UnitRegroupPart RegroupPart(long unit, long epoch, long stamp, int grids) =>
        new(unit, epoch, stamp, stamp, grids, Convert.ToBase64String([1, 2, 3, (byte)grids]));

    private static UnitRegroupResult Regroup(
        UnitBed bed,
        string node,
        UnitRegroupPart[] units,
        UnitRegroupEnd[]? ends = null
    ) =>
        bed.Registry.RegroupUnits(node, bed.Nodes[node].Epoch, new UnitRegroup(units, ends ?? []));

    /// <summary>Create: a new grid's unit gets a row owned by the node at epoch 1 with its save; the same request
    /// again (a lost answer) is answered as before.</summary>
    private static void TestUnitRegroupCreate()
    {
        using var bed = new UnitBed();
        UnitRegroupPart part = RegroupPart(9001, 0, 100, 1);
        UnitRegroupResult result = Regroup(bed, "one", [part]);
        UnitRow row = bed.Registry.UnitOwner(9001)!;
        UnitAssert(
            result.Created.Single() == new UnitRegroupRow(9001, 1)
                && row.Owner.Node == "one"
                && row.Epoch == 1
                && bed.Registry.UnitSaveOf(9001)?.Stamp == 100,
            "unit created with its save"
        );
        UnitAssert(
            Regroup(bed, "one", [part]).Created.Single() == new UnitRegroupRow(9001, 1),
            "a repeated request is answered as before"
        );
        UnitAssert(
            UnitRefused(() => Regroup(bed, "two", [RegroupPart(9001, 0, 101, 1)])),
            "another node can't create it again"
        );
        bed.Reopen();
        UnitAssert(
            bed.Registry.UnitOwner(9001)?.Owner.Node == "one"
                && bed.Registry.UnitSaveOf(9001)?.Stamp == 100,
            "row and save survive a Gateway restart"
        );
    }

    /// <summary>Merge: two docked units of one node become one. The kept unit's save holds both, the other row and its
    /// save go in the same write, and a late save of the ended unit is answered "ended".</summary>
    private static void TestUnitRegroupMerge()
    {
        using var bed = new UnitBed();
        Regroup(bed, "one", [RegroupPart(9001, 0, 100, 1), RegroupPart(9002, 0, 100, 2)]);
        UnitRegroupResult result = Regroup(
            bed,
            "one",
            [RegroupPart(9001, 1, 200, 3)],
            [new UnitRegroupEnd(9002, 1)]
        );
        UnitAssert(
            result.Kept.Single().Unit == 9001 && result.Ended.Single() == 9002,
            "merge answered"
        );
        UnitAssert(
            bed.Registry.UnitOwner(9002) == null
                && bed.Registry.UnitSaveOf(9002) == null
                && bed.Registry.UnitEnded(9002),
            "the merged unit's row and save are gone"
        );
        UnitAssert(bed.Registry.UnitSaveOf(9001)?.Grids == 3, "the kept unit saves both");
        bool ended = false;
        try
        {
            NodeRegistration one = bed.Nodes["one"];
            bed.Registry.SaveUnit(9002, one.Node, one.Epoch, 300, 300, 2, [9]);
        }
        catch (UnitEndedException)
        {
            ended = true;
        }
        UnitAssert(ended, "a save of the ended unit is answered ended");
        UnitAssert(
            Regroup(bed, "one", [RegroupPart(9001, 1, 200, 3)], [new UnitRegroupEnd(9002, 1)])
                .Ended.Single() == 9002,
            "a repeated merge is answered as before"
        );
    }

    /// <summary>Split: a part of a unit comes apart and becomes a new unit; both saves are written together.</summary>
    private static void TestUnitRegroupSplit()
    {
        using var bed = new UnitBed();
        Regroup(bed, "one", [RegroupPart(9001, 0, 100, 3)]);
        UnitRegroupResult result = Regroup(
            bed,
            "one",
            [RegroupPart(9001, 1, 200, 2), RegroupPart(9003, 0, 200, 1)]
        );
        UnitAssert(
            result.Created.Single().Unit == 9003 && result.Kept.Single().Unit == 9001,
            "split answered"
        );
        UnitAssert(
            bed.Registry.UnitSaveOf(9001)?.Grids == 2
                && bed.Registry.UnitSaveOf(9003)?.Grids == 1
                && bed.Registry.UnitOwner(9003)?.Owner.Node == "one",
            "both saves written"
        );
    }

    /// <summary>Guards: a unit with a grant pending, owned by another node, at another epoch, or offline is refused,
    /// and nothing of the request is written (a new unit in it neither).</summary>
    private static void TestUnitRegroupRefused()
    {
        using var bed = new UnitBed();
        Regroup(bed, "one", [RegroupPart(9001, 0, 100, 1), RegroupPart(9002, 0, 100, 1)]);
        bed.Registry.GrantUnit(9002, "two");
        UnitAssert(
            UnitRefused(() =>
                Regroup(
                    bed,
                    "one",
                    [RegroupPart(9001, 1, 200, 2), RegroupPart(9004, 0, 200, 1)],
                    [new UnitRegroupEnd(9002, 1)]
                )
            ),
            "a unit with a grant pending is refused"
        );
        UnitAssert(
            bed.Registry.UnitOwner(9002) != null
                && bed.Registry.UnitOwner(9004) == null
                && bed.Registry.UnitSaveOf(9001)?.Stamp == 100,
            "nothing of a refused request is written"
        );
        UnitAssert(
            UnitRefused(() => Regroup(bed, "two", [RegroupPart(9001, 1, 200, 2)])),
            "another node's unit is refused"
        );
        UnitAssert(
            UnitRefused(() => Regroup(bed, "one", [RegroupPart(9001, 2, 200, 2)])),
            "another epoch is refused"
        );
        UnitAssert(
            UnitRefused(() => Regroup(bed, "one", [], [new UnitRegroupEnd(9005, 1)])),
            "an end of a unit that never had a row is refused"
        );
    }

    /// <summary>End and a new row of the same id: a unit whose last grid is gone ends; a grid with that id that
    /// becomes a unit again (it split off the unit it was merged into) starts above the old epochs, also after a
    /// Gateway restart.</summary>
    private static void TestUnitRegroupEnd()
    {
        using var bed = new UnitBed();
        Regroup(bed, "one", [RegroupPart(9001, 0, 100, 1)]);
        long grant = bed.Registry.GrantUnit(9001, "two");
        bed.Beat("one", new UnitReport(9001, UnitReport.Sim, 1, Abandoned: grant));
        Regroup(bed, "one", [], [new UnitRegroupEnd(9001, 1)]);
        UnitAssert(bed.Registry.UnitOwner(9001) == null, "the unit ended");
        bed.Reopen();
        UnitAssert(bed.Registry.UnitEnded(9001), "the end survives a Gateway restart");
        UnitRegroupResult again = Regroup(bed, "one", [RegroupPart(9001, 0, 300, 1)]);
        UnitAssert(
            again.Created.Single().Epoch == 3 && bed.Registry.UnitOwner(9001)?.Next == 4,
            "a new row of the id starts above its old epochs"
        );
        UnitAssert(!bed.Registry.UnitEnded(9001), "and is no longer ended");
    }
}
