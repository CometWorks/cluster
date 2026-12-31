using Microsoft.Data.Sqlite;

namespace ClusterRegistry;

internal sealed partial class GatewayRegistry
{
    /// <summary>Self-test: how many characters of save texts are in memory.</summary>
    internal long SaveTextsInMemory()
    {
        lock (_lock)
            return _state
                .UnitSaves.Values.Concat(_state.UnitSavesKept.Values.Select(kept => kept.Save))
                .Where(save => !save.TextsStored())
                .Sum(save => (long)save.BodyLength() + (save.ProfilesLength() ?? 0));
    }

    /// <summary>Self-test: an offline unit ends with its save kept aside, as the NPC cleanup ends one.</summary>
    internal void EndKeptForSelfTest(long unit)
    {
        lock (_lock)
        {
            KeepSave(_state.Units[unit], "test");
            EndUnit(_state.Units[unit], "ended by the self-test");
            PersistOwnership();
        }
    }
}

internal static partial class SelfTest
{
    /// <summary>SE-3427: the texts of an offline unit's save and of an ended unit's kept save are read from the store,
    /// and every way to them gives the bytes the node sent. The rows on disk are the ones an older build writes.</summary>
    private static void TestStoredSaveTexts()
    {
        const long Ended = TestUnit + 1;
        using var bed = new UnitBed();
        bed.Registry.CreateUnit(Ended, "one");
        var bodies = new Dictionary<long, byte[]>();
        var profiles = new byte[] { 4, 5, 6 };
        foreach (long unit in new[] { TestUnit, Ended })
        {
            new Random((int)unit).NextBytes(bodies[unit] = new byte[200_000]);
            bed.Registry.SaveUnit(unit, "one", bed.Nodes["one"].Epoch, 90, 90, 1, bodies[unit]);
        }
        long loaded = bed.Registry.SaveTextsInMemory();
        UnitAssert(loaded > 500_000, "a loaded unit's save stays in memory");
        string Row(string table, long unit)
        {
            using var db = new SqliteConnection(
                $"Data Source={bed.StorePath};Mode=ReadOnly;Pooling=False"
            );
            db.Open();
            using SqliteCommand command = db.CreateCommand();
            command.CommandText = $"SELECT v FROM \"{table}\" WHERE k = '{unit}'";
            return System.Text.Encoding.UTF8.GetString((byte[])command.ExecuteScalar()!);
        }
        void Whole(long unit, string when)
        {
            UnitSave save = bed.Registry.UnitSaveOf(unit)!;
            UnitAssert(
                Convert.FromBase64String(save.Body).SequenceEqual(bodies[unit])
                    && Convert.FromBase64String(save.Profiles!).SequenceEqual(profiles)
                    && save.BodyLength() == save.Body.Length
                    && save.ProfilesLength() == save.Profiles!.Length,
                $"unit {unit}'s save is whole {when}"
            );
            UnitAssert(bed.Registry.SaveTextsInMemory() == 0, $"no texts in memory {when}");
        }
        foreach (long unit in new[] { TestUnit, Ended })
        {
            long unload = bed.Registry.UnloadUnit(unit);
            bed.Registry.SaveUnit(
                unit,
                "one",
                bed.Nodes["one"].Epoch,
                100,
                100,
                1,
                bodies[unit],
                profiles
            );
            bed.Beat(
                "one",
                new UnitReport(unit, UnitReport.Parked, 1, Offer: new UnitOffer(unload, 100))
            );
            UnitAssert(bed.Registry.UnitOwner(unit)!.Offline, "offline from the parked save");
        }
        Whole(TestUnit, "offline");
        UnitAssert(
            Row("UnitSaves", TestUnit)
                == System.Text.Json.JsonSerializer.Serialize(bed.Registry.UnitSaveOf(TestUnit)),
            "the row is the save's plain JSON"
        );

        // The host copy's row change rewrites the whole row.
        NodeRegistration two = bed.Nodes["two"];
        UnitAssert(
            bed.Registry.UnitSaveForCopy(TestUnit, 100) is { } copy
                && Convert.FromBase64String(copy.Body).SequenceEqual(bodies[TestUnit]),
            "a host copy gets the body"
        );
        UnitAssert(
            bed.Registry.RegisterUnitCopy(TestUnit, 100, two.Node, two.Epoch, "somewhere"),
            "the copy counts"
        );
        bed.Registry.Flush();
        UnitAssert(Row("UnitSaves", TestUnit).Contains("somewhere"), "the row names the copy");
        Whole(TestUnit, "after a copy");

        bed.Registry.EndKeptForSelfTest(Ended);
        UnitAssert(
            bed.Registry.UnitSaveOf(Ended) == null && bed.Registry.SaveTextsInMemory() == 0,
            "an ended unit's save is kept in the store only"
        );
        UnitAssert(
            System
                .Text.Json.JsonSerializer.Deserialize<UnitSaveKept>(Row("UnitSavesKept", Ended))!
                .Save.Body == Convert.ToBase64String(bodies[Ended]),
            "the kept row holds the body"
        );
        bed.Reopen();
        UnitAssert(bed.Registry.SaveTextsInMemory() == 0, "a start leaves the texts in the store");
        Whole(TestUnit, "after a restart");
        bed.Registry.RestoreEndedUnit(Ended);
        Whole(Ended, "restored");
        bed.Reopen();
        Whole(Ended, "restored, after a restart");

        // An export reads one moment, also when a unit's save is replaced while it runs.
        using (IEnumerator<UnitSave> export = bed.Registry.AllUnitSaves().GetEnumerator())
        {
            UnitAssert(export.MoveNext(), "the export begins");
            var seen = new List<UnitSave> { export.Current };
            foreach (long unit in new[] { TestUnit, Ended })
            {
                bed.Registry.LoadUnit(unit, "two");
                bed.Registry.SaveUnit(unit, "two", two.Epoch, 200, 200, 1, [9]);
            }
            while (export.MoveNext())
                seen.Add(export.Current);
            UnitAssert(
                seen.Count == 2
                    && seen.All(save =>
                        save.Stamp == 100
                        && Convert.FromBase64String(save.Body).SequenceEqual(bodies[save.Unit])
                    ),
                "the export has the saves of the moment it began"
            );
        }
        UnitAssert(bed.Registry.UnitSaveOf(TestUnit)!.Body == "CQ==", "the newer save is served");
        UnitAssert(
            bed.Registry.SaveTextsInMemory() == 8,
            "a loaded unit's new save is in memory again"
        );
        UnitAssert(bed.Registry.StoreAuditRepairs == 0, "the store audit found nothing");

        // A stored save lost from the disk is logged; the registry goes on.
        bool verify = GatewayRegistry.VerifyStoreAfterWrite;
        GatewayRegistry.VerifyStoreAfterWrite = false;
        try
        {
            bed.Reopen();
            using (var db = new SqliteConnection($"Data Source={bed.StorePath};Pooling=False"))
            {
                db.Open();
                using SqliteCommand command = db.CreateCommand();
                command.CommandText = $"DELETE FROM UnitSaves WHERE k = '{Ended}'";
                UnitAssert(command.ExecuteNonQuery() == 1, "the row is gone");
            }
            long commits = bed.Registry.StoreCommits;
            for (int commit = 0; commit < 3; commit++)
            {
                bed.Registry.TestPersist();
                bed.Registry.Flush();
            }
            UnitAssert(bed.Registry.StoreCommits == commits + 3, "the registry still commits");
        }
        finally
        {
            GatewayRegistry.VerifyStoreAfterWrite = verify;
        }
    }
}
