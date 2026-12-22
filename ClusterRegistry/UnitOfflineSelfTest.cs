namespace ClusterRegistry;

/// <summary>
/// SE-2880: offline units, the Registry actions the GhostFlip model added (RegUnload, RegOnOffer, RegLoad) on the unit
/// rows of UnitOwnership.cs, on the same three-node bed as the SE-2850 sections.
/// </summary>
internal static partial class SelfTest
{
    private static void SaveTestUnit(UnitBed bed, string node, long stamp, bool profiles = true) =>
        bed.Registry.SaveUnit(
            TestUnit,
            node,
            bed.Nodes[node].Epoch,
            stamp,
            stamp,
            1,
            [1, 2, 3],
            profiles ? [9, 9] : null,
            profiles ? [10, 20, 30, 40] : null
        );

    private static UnitReport Offer(long epoch, long unload, long stamp) =>
        new(TestUnit, UnitReport.Parked, epoch, Offer: new UnitOffer(unload, stamp));

    /// <summary>RegUnload, RegOnOffer and RegLoad: an unloaded unit goes offline only with its final state saved, no
    /// node is named for it, a lost node changes nothing, and a load names a node at a new epoch.</summary>
    private static void TestUnitOffline()
    {
        using var bed = new UnitBed();
        long unload = bed.Registry.UnloadUnit(TestUnit);
        UnitAssert(
            unload == 1 && bed.Registry.UnloadUnit(TestUnit) == 1,
            "one unload until it settles"
        );
        UnitMessage[] answer = bed.Beat("one", UnitReportOf(UnitReport.Sim, 1, handled: 1));
        UnitAssert(
            answer.Any(x => x.Type == UnitMessage.UnloadType && x.Epoch == 1 && x.Number == 1),
            "the owner hears the unload"
        );
        UnitAssert(bed.Beat("two").Length == 0, "another node hears nothing");
        // An offer of a state newer than the auto-save is refused: the save is the offline unit's whole state.
        SaveTestUnit(bed, "one", 100);
        answer = bed.Beat("one", Offer(1, 1, 101));
        UnitAssert(
            answer.Any(x => x.Type == UnitMessage.Refuse && x.Epoch == 1 && x.Number == 1)
                && !bed.Row.Offline
                && bed.Row.Unload == 0,
            "an offer ahead of the save is refused and the unload ends"
        );
        // The model's ValidatedOffline: the refused offer arrives again, from an owner simulating again.
        SaveTestUnit(bed, "one", 101);
        answer = bed.Beat("one", Offer(1, 1, 101));
        UnitAssert(
            !bed.Row.Offline && answer.Any(x => x.Type == UnitMessage.Refuse && x.Number == 1),
            "a late offer of a refused unload is refused"
        );
        UnitAssert(bed.Registry.UnloadUnit(TestUnit) == 2, "the next unload has a new number");
        UnitAssert(
            bed.Beat("one", Offer(1, 1, 101))
                .Any(x => x.Type == UnitMessage.Refuse && x.Number == 1)
                && !bed.Row.Offline
                && bed.Row.Unload == 2,
            "an offer of an older unload neither takes it offline nor ends the pending one"
        );
        SaveTestUnit(bed, "one", 102);
        answer = bed.Beat("one", Offer(1, 2, 102));
        UnitRow row = bed.Row;
        UnitAssert(
            row.Offline && row.Epoch == 2 && row.Next == 3 && row.Unload == 0 && row.Grant == null,
            "offline at a new epoch"
        );
        UnitAssert(row.Sphere is [10, 20, 30, 40], "the offline row knows where the unit is");
        UnitAssert(
            UnitHas(bed.Beat("one"), UnitMessage.Decision, 2, UnitMessage.NoOwner),
            "the parked owner hears that no node owns it"
        );
        UnitAssert(
            bed.Beat("one", Offer(1, 2, 102)).All(x => x.Type != UnitMessage.Refuse),
            "a repeated offer is answered with the decision, not a refusal"
        );
        Expect<RegistryConflictException>(
            () => bed.Registry.GrantUnit(TestUnit, "two"),
            "no grant offline"
        );
        Expect<RegistryConflictException>(
            () => bed.Registry.UnloadUnit(TestUnit),
            "no unload offline"
        );
        bed.Lose("one");
        UnitAssert(
            bed.Row.Offline && bed.Row.Owner.Node == "",
            "a lost node does not reassign an offline unit"
        );
        bed.Reopen();
        UnitAssert(bed.Row.Offline && bed.Row.Epoch == 2, "offline survives a Gateway restart");
        UnitAssert(
            bed.Registry.UnitSaveOf(TestUnit)?.Profiles != null,
            "the profiles are kept with the save"
        );
        row = bed.Registry.LoadUnit(TestUnit, "two");
        UnitAssert(
            !row.Offline && row.Owner.Node == "two" && row.Epoch == 3,
            "a load names a node"
        );
        UnitAssert(
            UnitHas(bed.Beat("two"), UnitMessage.Decision, 3, "two"),
            "the node hears it owns the unit"
        );
        Expect<RegistryConflictException>(
            () => bed.Registry.LoadUnit(TestUnit, "three"),
            "loaded once"
        );
        SaveTestUnit(bed, "two", 200, profiles: false);
        UnitAssert(
            bed.Registry.UnitSaveOf(TestUnit)?.Profiles == null,
            "a later save carries no profiles"
        );
    }

    /// <summary>SE-3005: an offline unit whose save holds no entity (parked empty by a build before the fix) ends at
    /// the next start with its ledger; an offline unit with a grid stays.</summary>
    private static void TestUnitOfflineEmpty()
    {
        const long full = TestUnit + 1;
        using var bed = new UnitBed();
        bed.Registry.CreateUnit(full, "one");
        bed.Beat("one", UnitReportOf(UnitReport.Sim, 1, handled: 1));
        foreach (long unit in new[] { TestUnit, full })
        {
            UnitAssert(
                bed.Registry.ReportUnitLedger(
                    "one",
                    new UnitLedgerReport(unit, "[1]", null, null, null)
                ),
                "the owner's ledger is kept"
            );
            long unload = bed.Registry.UnloadUnit(unit);
            bed.Registry.SaveUnit(
                unit,
                "one",
                bed.Nodes["one"].Epoch,
                100,
                100,
                unit == full ? 1 : 0,
                [1, 2, 3]
            );
            bed.Beat(
                "one",
                new UnitReport(unit, UnitReport.Parked, 1, Offer: new UnitOffer(unload, 100))
            );
            UnitAssert(bed.Registry.UnitOwner(unit)!.Offline, "offline from the parked save");
        }
        UnitAssert(
            bed.Registry.OfflineUnitLedgers().Select(x => x.Unit).SequenceEqual([TestUnit, full]),
            "both offline units are charged before the restart"
        );
        bed.Reopen();
        UnitAssert(
            bed.Registry.UnitOwner(TestUnit) == null && bed.Registry.UnitEnded(TestUnit),
            "the offline unit with an empty save ends at the start"
        );
        UnitAssert(
            bed.Registry.UnitOwner(full) is { Offline: true }
                && bed.Registry.UnitSaveOf(full)?.Grids == 1,
            "the offline unit with a grid stays"
        );
        UnitAssert(
            bed.Registry.OfflineUnitLedgers().Select(x => x.Unit).SequenceEqual([full]),
            "only the unit with a grid is still charged"
        );
        bed.Reopen();
        UnitAssert(
            bed.Registry.UnitEnded(TestUnit) && bed.Registry.UnitOwner(full) is { Offline: true },
            "the end survives another restart"
        );
    }

    /// <summary>RegOnOffer refuses its owner while a grant is pending; a grant drops an unload not acted on.</summary>
    private static void TestUnitOfflineRefused()
    {
        using var bed = new UnitBed();
        bed.Registry.UnloadUnit(TestUnit);
        SaveTestUnit(bed, "one", 100);
        long grant = bed.Registry.GrantUnit(TestUnit, "two");
        UnitAssert(bed.Row.Unload == 0, "the grant drops the unload");
        UnitMessage[] answer = bed.Beat("one", Offer(1, 1, 100));
        UnitAssert(
            answer.Any(x => x.Type == UnitMessage.Refuse && x.Number == 1)
                && !bed.Row.Offline
                && bed.Row.Grant?.Epoch == grant,
            "refused while a grant is pending"
        );
        UnitAssert(
            answer.All(x => x.Type != UnitMessage.UnloadType),
            "no unload is sent while a grant is pending"
        );
    }

    /// <summary>RegOnOffer from a node that is not the owner at the row's epoch: it hears who owns the unit now.</summary>
    private static void TestUnitOfflineStaleOffer()
    {
        using var bed = new UnitBed();
        bed.Registry.UnloadUnit(TestUnit);
        SaveTestUnit(bed, "one", 100);
        UnitMessage[] answer = bed.Beat("two", Offer(1, 1, 100));
        UnitAssert(!bed.Row.Offline, "another node cannot take it offline");
        UnitAssert(
            UnitHas(answer, UnitMessage.Decision, 1, "one")
                && answer.All(x => x.Type != UnitMessage.Refuse),
            "another node hears the owner"
        );
        answer = bed.Beat("one", Offer(0, 1, 100));
        UnitAssert(!bed.Row.Offline, "an offer of an older epoch is not taken");
    }

    /// <summary>A parked owner lost before its offer: the unit is reassigned like any lost owner's (it is not offline).</summary>
    private static void TestUnitOfflineLostOwner()
    {
        using var bed = new UnitBed();
        bed.Registry.UnloadUnit(TestUnit);
        SaveTestUnit(bed, "one", 100);
        bed.Lose("one");
        UnitRow row = bed.Row;
        UnitAssert(!row.Offline && row.Owner.Node != "one" && row.Epoch == 2, "reassigned");
        UnitAssert(row.Unload == 0, "the unload ends with the owner");
    }

    private static void Expect<T>(Action action, string what)
        where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }
        throw new InvalidOperationException(
            "unit ownership: " + what + " (no " + typeof(T).Name + ")"
        );
    }
}
