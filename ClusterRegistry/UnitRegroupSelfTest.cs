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
    ) => bed.Registry.RegroupUnits(node, bed.Nodes[node].Epoch, new UnitRegroup(units, ends ?? []));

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
        // SE-3102: also when placement granted the kept unit before the repeat arrived.
        bed.Registry.GrantUnit(9001, "two");
        UnitAssert(
            Regroup(bed, "one", [RegroupPart(9001, 1, 200, 3)], [new UnitRegroupEnd(9002, 1)])
                .Kept.Single()
                .Unit == 9001,
            "a repeated merge is answered as before with a grant pending"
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

        bed.Registry.CloseNode("one", bed.Nodes["one"].Epoch);
        // SE-2968: a grid split off right before the final pass gets its unit from the Closed owner, with its save.
        Regroup(bed, "one", [RegroupPart(9002, 0, 400, 1)]);
        UnitAssert(
            bed.Registry.UnitOwner(9002)?.Owner.Node == "one"
                && bed.Registry.UnitSaveOf(9002)?.Stamp == 400,
            "a Closed owner creates the unit of a grid that has none"
        );
        UnitAssert(
            UnitRefused(() => Regroup(bed, "one", [], [new UnitRegroupEnd(9001, 1)])),
            "a stale end is still refused"
        );
        Regroup(bed, "one", [], [new UnitRegroupEnd(9001, 3)]);
        bed.Registry.MarkEmpty("one", bed.Nodes["one"].Epoch);
        bed.Reopen();
        UnitAssert(
            bed.Registry.UnitEnded(9001) && bed.Registry.UnitSaveOf(9001) == null,
            "last grid removed before shutdown stays gone"
        );
        UnitAssert(
            bed.Registry.UnitSaveOf(9002)?.Stamp == 400,
            "the unit made before shutdown keeps its save"
        );
        UnitAssert(
            UnitRefused(() => Regroup(bed, "one", [RegroupPart(9004, 0, 500, 1)])),
            "an Empty node cannot create a unit"
        );
    }

    /// <summary>
    /// SE-2943, the end guard: a node that got a unit by a flip and never saved it reports it ended (in the rig its stale
    /// reconcile role closed the ship's grids). The Registry refuses the whole request and takes the unit offline from
    /// the final save its owner before the flip wrote, at its last place; nothing else of the request is written. An end
    /// within a merge, and an end of a unit the node saved at its epoch, still go through.
    /// </summary>
    private static void TestUnitEndGuard()
    {
        using var bed = new UnitBed();
        NodeRegistration one = bed.Nodes["one"];
        Regroup(bed, "one", [RegroupPart(9001, 0, 100, 1), RegroupPart(9003, 0, 100, 1)]);
        void Flip(long unit)
        {
            long grant = bed.Registry.GrantUnit(unit, "two");
            bed.Beat(
                "two",
                new UnitReport(
                    unit,
                    UnitReport.Sim,
                    grant,
                    Place: new UnitPlace(10, 20, 30, 40, false)
                )
            );
            UnitAssert(bed.Registry.UnitOwner(unit)?.Owner.Node == "two", $"{unit} flipped to two");
            // The source's final state, saved after the commit (it owned the unit before the last flip).
            bed.Registry.SaveUnit(unit, one.Node, one.Epoch, 200, 200, 1, [7]);
        }
        Flip(9001);
        long epoch = bed.Registry.UnitOwner(9001)!.Epoch;
        UnitAssert(
            UnitRefused(() =>
                Regroup(
                    bed,
                    "two",
                    [RegroupPart(9002, 0, 300, 1)],
                    [new UnitRegroupEnd(9001, epoch)]
                )
            ),
            "the end of a unit two never saved is refused"
        );
        UnitRow parked = bed.Registry.UnitOwner(9001)!;
        UnitAssert(
            parked.Offline
                && parked.Epoch > epoch
                && !bed.Registry.UnitEnded(9001)
                && bed.Registry.UnitSaveOf(9001)?.Stamp == 200
                && parked.Sphere is [10, 20, 30, 40],
            "the unit is offline from the source's final save, at its last place"
        );
        UnitAssert(
            bed.Registry.UnitOwner(9002) == null,
            "all or none: the new unit of the same request is not written"
        );
        UnitAssert(
            bed.Beat("two")
                .Any(x =>
                    x.Unit == 9001 && x.Node == UnitMessage.NoOwner && x.Epoch == parked.Epoch
                ),
            "two hears that nobody owns it now"
        );
        UnitAssert(
            Regroup(bed, "two", [RegroupPart(9002, 0, 300, 1)]).Created.Single().Unit == 9002,
            "the pass planned again without it goes through"
        );
        bed.Reopen();
        UnitAssert(
            bed.Registry.UnitOwner(9001)?.Offline == true,
            "the offline row survives a Gateway restart"
        );
        // A merge: the flipped unit's grids go into two's unit, which saves them. Its end is part of the merge.
        Flip(9003);
        long merged = bed.Registry.UnitOwner(9003)!.Epoch;
        UnitAssert(
            Regroup(
                bed,
                "two",
                [RegroupPart(9002, 1, 400, 2) with { From = [9002, 9003] }],
                [new UnitRegroupEnd(9003, merged)]
            )
                .Ended.Single() == 9003,
            "an end within a merge goes through"
        );
        // A unit two saved at its epoch ends when its last grid is gone.
        NodeRegistration two = bed.Nodes["two"];
        UnitAssert(
            bed.Registry.SaveUnit(9002, two.Node, two.Epoch, 500, 500, 2, [8]),
            "two saved its unit"
        );
        UnitAssert(
            Regroup(bed, "two", [], [new UnitRegroupEnd(9002, 1)]).Ended.Single() == 9002,
            "the end of a unit two saved at its epoch goes through"
        );
        // SE-2994: two never saved the unit, but it saw the game close every grid of it (a delete, a grinder, a
        // store into the hangar right after the flip): the end is real, and nothing is left to load.
        Regroup(bed, "one", [RegroupPart(9004, 0, 100, 1)]);
        Flip(9004);
        long closed = bed.Registry.UnitOwner(9004)!.Epoch;
        UnitAssert(
            Regroup(bed, "two", [], [new UnitRegroupEnd(9004, closed, Closed: true)]).Ended.Single()
                == 9004,
            "the end of a unit two never saved goes through when the game closed its grids"
        );
        UnitAssert(
            bed.Registry.UnitEnded(9004)
                && bed.Registry.UnitOwner(9004) == null
                && bed.Registry.UnitSaveOf(9004) == null,
            "the unit ended: no row and no save a load could bring back"
        );
        // A node that doesn't say so (an end found without the closes seen) is refused as before.
        UnitRegroup? plain = System.Text.Json.JsonSerializer.Deserialize<UnitRegroup>(
            "{\"ends\":[{\"unit\":1,\"epoch\":2}]}",
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
        );
        UnitAssert(
            plain?.Ends is [{ Unit: 1, Epoch: 2, Closed: false }],
            "an end without the closed field reads as not closed"
        );
        // The save the guard would have gone back to is kept aside, survives a Gateway restart and restores the unit
        // offline above its old epochs; a second restore finds nothing.
        bed.Reopen();
        UnitAssert(
            UnitRefused(() => bed.Registry.RestoreEndedUnit(9003)),
            "an end the guard took keeps no save aside"
        );
        UnitRow back = bed.Registry.RestoreEndedUnit(9004);
        UnitAssert(
            back.Offline
                && back.Epoch > closed
                && !bed.Registry.UnitEnded(9004)
                && bed.Registry.UnitSaveOf(9004)?.Node == "one",
            "the kept save restores the unit offline"
        );
        UnitAssert(
            UnitRefused(() => bed.Registry.RestoreEndedUnit(9004)),
            "a restored unit is not restored twice"
        );
        // SE-2997: the grids of a unit that ended with no grid left go to every node, so a ghost of one is dropped.
        // A unit merged into another keeps its grids there: they are not named.
        Regroup(
            bed,
            "one",
            [
                RegroupPart(9005, 0, 100, 2),
                RegroupPart(9006, 0, 100, 1),
                RegroupPart(9007, 0, 100, 1),
            ]
        );
        foreach (
            (long unit, long[] grids) in new[] { (9005L, new long[] { 9005, 77 }), (9007L, [9007]) }
        )
            bed.Beat(
                "one",
                new UnitReport(
                    unit,
                    UnitReport.Sim,
                    1,
                    Place: new UnitPlace(1, 2, 3, 4, false, ViewGrids: grids)
                )
            );
        UnitAssert(bed.Registry.GridsGone().Length == 0, "no grid is gone yet");
        Regroup(
            bed,
            "one",
            [RegroupPart(9006, 1, 200, 2) with { From = [9006, 9007] }],
            [new UnitRegroupEnd(9005, 1, Closed: true), new UnitRegroupEnd(9007, 1)]
        );
        UnitAssert(
            bed.Registry.GridsGone().Order().SequenceEqual([77L, 9005L]),
            "the ended unit's grids are named gone, the merged unit's are not"
        );
    }

    /// <summary>SE-2849: a node asks about grids whose ghosts get no feed. Only one that no unit has is named, and only
    /// when it is still in none 2 s later.</summary>
    private static void TestUnitMissingGrids()
    {
        using var bed = new UnitBed();
        void Tell(long unit, params long[] grids) =>
            bed.Beat(
                "one",
                new UnitReport(
                    unit,
                    UnitReport.Sim,
                    1,
                    Place: new UnitPlace(1, 2, 3, 4, false, ViewGrids: grids)
                )
            );
        // Asked once, after a pause that ends what was asked before; the other nodes' heartbeats look again.
        long[] Ask(params long[] grids)
        {
            bed.Wait(7);
            bed.Registry.GridsGone(grids);
            bed.Wait(1.5);
            bed.Registry.GridsGone();
            bed.Wait(1.5);
            return bed.Registry.GridsGone();
        }
        Regroup(bed, "one", [RegroupPart(9101, 0, 100, 2), RegroupPart(9102, 0, 100, 1)]);
        Tell(9101, 9101, 91);
        Tell(TestUnit, TestUnit);
        UnitAssert(Ask(91, 92).Length == 0, "a unit has not told its grids: no answer");
        Tell(9102, 9102);
        UnitAssert(bed.Registry.GridsGone([92]).Length == 0, "not at the first ask");
        UnitAssert(Ask(91, 92, 9102).SequenceEqual([92L]), "only the grid in no unit is gone");
        // Merge 9102 into 9101. The owner has not told the new list yet, and may hang before it does.
        Regroup(
            bed,
            "one",
            [RegroupPart(9101, 1, 200, 3) with { From = [9101, 9102] }],
            [new UnitRegroupEnd(9102, 1)]
        );
        UnitAssert(Ask(9102).Length == 0, "a merged unit's grid is not gone");
        // SE-3336: who has a grid now. The unit's own node, an unknown grid and an empty question get no answer.
        UnitAssert(
            bed.Registry.SourcesOf([91, 92], "two") is [{ Source: "one", Grids: [91L] }],
            "the owner of a silent grid is named"
        );
        UnitAssert(
            bed.Registry.SourcesOf([91], "one") == null
                && bed.Registry.SourcesOf([92], "two") == null
                && bed.Registry.SourcesOf(null, "two") == null,
            "nobody else has it"
        );
        // One of its grids is deleted; the unit lives on.
        Tell(9101, 9101, 91);
        UnitAssert(Ask(9101, 91, 9102).SequenceEqual([9102L]), "a deleted grid of a unit is gone");
        // Missing at two single looks only: once with the grid back in between, once with nobody looking in between.
        bed.Wait(7);
        bed.Registry.GridsGone([91, 92]);
        bed.Wait(1.5);
        Tell(9101, 9101, 91, 92);
        bed.Registry.GridsGone();
        Tell(9101, 9101, 91);
        UnitAssert(bed.Registry.GridsGone([92]).Length == 0, "a grid that was back starts anew");
        bed.Wait(1.5);
        UnitAssert(bed.Registry.GridsGone([92]).Length == 0, "and is not gone 1.5 s later");
        bed.Wait(7);
        UnitAssert(bed.Registry.GridsGone([92]).Length == 0, "nobody looked for 7 s: starts anew");
        bed.Wait(3);
        UnitAssert(bed.Registry.GridsGone().SequenceEqual([92L]), "named 3 s after that");
        // A loaded unit without a list blocks the answer, unless its owner has no copy of it.
        bed.Wait(7);
        bed.Registry.CreateUnit(9110, "one");
        UnitAssert(Ask(92).Length == 0, "a unit has not told its grids: no answer");
        bed.Beat("one", new UnitReport(9110, UnitReport.Sim, 1, NoCopy: true));
        UnitAssert(Ask(92, 9110).SequenceEqual([92L]), "a unit without a copy doesn't block");
        // The merge's owner still reports the ended unit: its game thread has not taken the answer yet.
        bed.Wait(7);
        Tell(9102, 9102);
        UnitAssert(
            Ask(92, 9102).SequenceEqual([92L]),
            "the merged grid stays while its owner stalls"
        );
        Tell(9101, 9101, 91);
        // A node simulates a unit whose row the Registry lost.
        Tell(9109, 9109, 99);
        UnitAssert(Ask(99, 9109).Length == 0, "a grid some node simulates is not gone");
        // An ended unit's shadow hears that it is over; the row is gone.
        UnitAssert(
            bed.Beat("two", new UnitReport(9102, UnitReport.Shadow, 5))
                .Any(x => x.Unit == 9102 && x.Type == UnitMessage.Over && x.Epoch == 5),
            "the shadow of an ended unit hears that it is over"
        );
        // SE-3169: the ghosts of a unit that stays offline go; not while its owner still parks it, not in the first
        // minute, and not once it is loaded.
        Tell(TestUnit, TestUnit, 71);
        long unload = bed.Registry.UnloadUnit(TestUnit);
        UnitAssert(Ask(TestUnit, 71).Length == 0, "a unit about to go offline keeps its ghosts");
        SaveTestUnit(bed, "one", 100);
        bed.Beat("one", Offer(1, unload, 100));
        UnitAssert(bed.Row.Offline, "the unit is offline");
        UnitAssert(Ask(TestUnit, 71).Length == 0, "a unit just gone offline keeps its ghosts");
        for (int i = 0; i < 5; i++) // 10 s each
            UnitAssert(Ask(TestUnit, 71).Length == 0, "nor in the first minute");
        UnitAssert(
            Ask(TestUnit, 71, 91).Order().SequenceEqual([71L, TestUnit]),
            "a minute later the offline unit's grids are gone, a loaded unit's are not"
        );
        bed.Registry.LoadUnit(TestUnit, "one");
        UnitAssert(Ask(TestUnit, 71).Length == 0, "a loaded unit's grids are not gone");
        // Offline again: the minute starts anew.
        unload = bed.Registry.UnloadUnit(TestUnit);
        SaveTestUnit(bed, "one", 200);
        bed.Beat("one", Offer(bed.Row.Epoch, unload, 200));
        UnitAssert(
            bed.Row.Offline && Ask(TestUnit, 71).Length == 0,
            "a unit offline again keeps its ghosts"
        );
    }

    /// <summary>Review finding 2: a save newer than the regroup (the final save of the old grouping at a clean stop)
    /// wins. The whole regroup is refused and nothing of it is written, so neither grids are lost nor duplicated.</summary>
    private static void TestUnitRegroupNewerSave()
    {
        using var bed = new UnitBed();
        Regroup(bed, "one", [RegroupPart(9001, 0, 100, 1), RegroupPart(9002, 0, 100, 1)]);
        NodeRegistration one = bed.Nodes["one"];
        bed.Registry.SaveUnit(9001, one.Node, one.Epoch, 300, 300, 1, [7]);
        UnitAssert(
            UnitRefused(() =>
                Regroup(bed, "one", [RegroupPart(9001, 1, 200, 2)], [new UnitRegroupEnd(9002, 1)])
            ),
            "a merge older than the unit's save is refused"
        );
        UnitAssert(
            bed.Registry.UnitSaveOf(9001)?.Stamp == 300 && bed.Registry.UnitOwner(9002) != null,
            "the newer save and the other row stay"
        );
        UnitAssert(
            Regroup(bed, "one", [RegroupPart(9001, 1, 400, 2)], [new UnitRegroupEnd(9002, 1)])
                .Ended.Single() == 9002,
            "the pass planned again, newer, merges"
        );
    }

    /// <summary>Review finding 5: every regroup records what it did to each unit, the source units' save stamps
    /// included, so an import of host copies can follow merges and splits; the record survives a restart.</summary>
    private static void TestUnitRegroupLineage()
    {
        using var bed = new UnitBed();
        Regroup(bed, "one", [RegroupPart(9001, 0, 100, 1), RegroupPart(9002, 0, 110, 1)]);
        Regroup(
            bed,
            "one",
            [RegroupPart(9001, 1, 200, 2) with { From = [9001, 9002] }],
            [new UnitRegroupEnd(9002, 1)]
        );
        Regroup(
            bed,
            "one",
            [
                RegroupPart(9001, 1, 300, 1) with
                {
                    From = [9001],
                },
                RegroupPart(9003, 0, 300, 1) with
                {
                    From = [9001],
                },
            ]
        );
        bed.Reopen();
        UnitLineage[] all = bed.Registry.UnitLineageSince(0);
        string Show(UnitLineage x) =>
            $"{x.Unit}@{x.Stamp}{(x.Ended ? " ended" : "")} from "
            + string.Join(",", x.From.Select(f => $"{f.Unit}@{f.Stamp}"));
        string[] shown = [.. all.Select(Show)];
        string[] expected =
        [
            "9001@100 from ",
            "9002@110 from ",
            "9001@200 from 9001@100,9002@110",
            "9002@200 ended from ",
            "9001@300 from 9001@200",
            "9003@300 from 9001@200",
        ];
        UnitAssert(
            shown.SequenceEqual(expected),
            "lineage of create, merge and split: " + string.Join(" | ", shown)
        );
        UnitAssert(
            bed.Registry.UnitLineageSince(all[3].Seq).Length == 2,
            "read from a sequence number on"
        );
        // SE-2942: the newest regroup entry travels on the unit's save, and every later save carries it on, so an
        // import of host copies after a restored backup can follow the regroups the backup missed.
        UnitAssert(
            bed.Registry.UnitSaveOf(9003)?.Lineage is { Unit: 9003, Stamp: 300 } made
                && made.From.Single() == new UnitLineageSource(9001, 200),
            "the split-off unit's save names where it came from"
        );
        NodeRegistration one = bed.Nodes["one"];
        bed.Registry.SaveUnit(9001, one.Node, one.Epoch, 400, 400, 1, [7]);
        bed.Reopen();
        UnitAssert(
            bed.Registry.UnitSaveOf(9001) is { Stamp: 400, Lineage: { Stamp: 300 } carried }
                && carried.From.Single().Unit == 9001,
            "a later save carries the lineage on, across a restart"
        );
    }

    /// <summary>Review finding 8, with no partition in the Registry at all (the bed claims none): a unit's riders,
    /// the bags it saves outside its sphere, are kept by position from its
    /// owner only, survive a restart, an empty report clears them, and they go with the row.
    /// </summary>
    private static void TestUnitRegroupFarRiders()
    {
        using var bed = new UnitBed();
        Regroup(bed, "one", [RegroupPart(9001, 0, 100, 2)]);
        NodeRegistration one = bed.Nodes["one"];
        double[][] riders =
        [
            [5000, 0, 0],
            [-3000, 10, 2.5],
        ];
        // SE-2940 found the node reporting with the unit's epoch, refused every time: the check is by node epoch.
        long unitEpoch = bed.Registry.UnitOwner(9001)!.Epoch;
        long wrongEpoch = unitEpoch != one.Epoch ? unitEpoch : one.Epoch + 1;
        UnitAssert(
            UnitRefused(() => bed.Registry.SetUnitRiders(9001, one.Node, wrongEpoch, riders)),
            "a report with the unit's epoch, not the node's, is refused"
        );
        bed.Registry.SetUnitRiders(9001, one.Node, one.Epoch, riders);
        UnitAssert(
            UnitRefused(() =>
                bed.Registry.SetUnitRiders(
                    9001,
                    "two",
                    bed.Nodes["two"].Epoch,
                    [
                        [1, 2, 3],
                    ]
                )
            ),
            "another node can't report them"
        );
        bed.Reopen();
        double[][]? kept = bed.Registry.UnitRiders().GetValueOrDefault(9001);
        UnitAssert(
            kept is { Length: 2 }
                && kept[0].SequenceEqual(riders[0])
                && kept[1].SequenceEqual(riders[1]),
            "far riders kept by position across a restart"
        );
        bed.Registry.SetUnitRiders(9001, one.Node, one.Epoch, []);
        UnitAssert(!bed.Registry.UnitRiders().ContainsKey(9001), "an empty report clears them");
        bed.Registry.SetUnitRiders(9001, one.Node, one.Epoch, riders);
        Regroup(bed, "one", [], [new UnitRegroupEnd(9001, 1)]);
        UnitAssert(!bed.Registry.UnitRiders().ContainsKey(9001), "they go with the unit's row");
    }
}
