namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2130: the encounters in a cube of space and the cleanup of offline ones. The limit counts spawns, online and
    /// offline, with the places granted a moment ago, and only inside the box. The cleanup goes down to the limit at
    /// random, takes an encounter whole, keeps every unit it must keep, waits for the facts of the save it would
    /// remove, picks up after a restart and leaves saves that restore.
    /// </summary>
    private static void TestOfflineNpcCleanup()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("offline-npc-cleanup: " + what);
        }
        int[] numbers = NpcEncounters.Number([
            "1003:5:Pirates",
            "1003:6:Pirates",
            "1003:6:Pirates",
            "1003:8:Pirates",
            "1019:7:Pirates",
            "1003:6:Miners",
            "",
            null,
            null,
        ]);
        Check(
            numbers[0] == numbers[1]
                && numbers[1] == numbers[2]
                && numbers[6] == -1
                && numbers.Where(x => x >= 0).Distinct().Count() == 6,
            "consecutive numbers of one group at one time are one spawn, a gap, the next update and another group are not, "
                + "and an unknown grid counts alone: "
                + string.Join(",", numbers)
        );

        using var bed = new UnitBed();
        long stamp = 100;
        // A unit of one grid at x, parked by node one.
        void Park(long unit, double x, string? spawn, string? stay = "", string kind = "npc")
        {
            bed.Registry.CreateUnit(unit, "one");
            Report(unit, x, spawn, kind);
            GoOffline(
                unit,
                stay == null ? null : new UnitNpcFacts(stay, Spawns(unit, spawn), "PIRT")
            );
        }
        static Dictionary<long, string> Spawns(long unit, string? spawn) =>
            string.IsNullOrEmpty(spawn) ? [] : new() { [unit * 10] = spawn };
        void Report(
            long unit,
            double x,
            string? spawn,
            string kind = "npc",
            Dictionary<long, long>? global = null
        ) =>
            bed.Registry.ReportUnitLedger(
                "one",
                new UnitLedgerReport(
                    unit,
                    "[]",
                    "[]",
                    "[{},{}]",
                    [
                        [x, 0, 0, 30],
                    ],
                    [new NpcGrid(unit * 10, x, 0, 0, 0, kind, Spawn: spawn)],
                    global
                )
            );
        void GoOffline(long unit, UnitNpcFacts? facts, long[]? bodies = null, bool letGo = true)
        {
            UnitRow row = bed.Registry.UnitOwner(unit)!;
            bed.Registry.UnloadUnit(unit);
            long unload = bed.Registry.UnitOwner(unit)!.Unload;
            NodeRegistration node = bed.Nodes["one"];
            stamp++;
            double x = bed.Registry.UnitNpcCensus().Grids.First(g => g.Id == unit * 10).X;
            double[] box = [x - 10, -10, -10, x + 10, 10, 10];
            bed.Registry.SaveUnit(
                unit,
                "one",
                node.Epoch,
                stamp,
                DateTime.UtcNow.Ticks,
                1,
                [1, 2, 3],
                sphere: [x, 0, 0, 30],
                rest: new UnitRestFacts(box, true, false, [box]),
                bodies: bodies
            );
            bed.Registry.UnitHeartbeat(
                "one",
                node.Epoch,
                [
                    new UnitReport(unit, UnitReport.Sim, row.Epoch, Handled: row.Epoch),
                    Offer(row.Epoch, unload, stamp) with
                    {
                        Unit = unit,
                    },
                ]
            );
            Check(bed.Registry.UnitOwner(unit)!.Offline, "unit " + unit + " is offline");
            if (letGo)
                LetGo(unit);
            bed.Registry.SetUnitGrids(
                new UnitGridsRequest(unit, stamp, [], [], new UnitKeep([], []), facts)
            );
        }
        // The node heard that the unit is offline and dropped its copy.
        void LetGo(long unit) =>
            bed.Registry.UnitHeartbeat(
                "one",
                bed.Nodes["one"].Epoch,
                [new UnitReport(unit, "ghost", 0, Handled: bed.Registry.UnitOwner(unit)!.Epoch)]
            );
        OfflineNpcCleanup Clean(int limit, bool remove = true, int max = 1000, long held = 0) =>
            bed.Registry.CleanOfflineNpc(
                limit,
                max,
                remove,
                1,
                unit => unit == held,
                new Random(7)
            );
        bool There(long unit) => bed.Registry.UnitOwner(unit) != null;

        // ---- the limit
        double[] cube = [0, -5000, -5000, 10000, 5000, 5000];
        double[] next = [10000, -5000, -5000, 20000, 5000, 5000];
        Check(
            bed.Registry.ReserveEncounter(new(cube, 2)) is (true, 1)
                && bed.Registry.ReserveEncounter(new(cube, 2)) is (true, 2)
                && bed.Registry.ReserveEncounter(new(cube, 2)) is (false, 2),
            "two nodes at once: the third place in a cube is refused before any grid is reported"
        );
        Check(
            bed.Registry.ReserveEncounter(new(next, 2)) is (true, 1),
            "the next cube has its own places"
        );
        bed.Pass(GatewayRegistry.EncounterReservation + TimeSpan.FromSeconds(1));
        Park(5001, 0, "5000:1:A");
        bed.Registry.CreateUnit(5002, "one");
        Report(5002, 9999, "9000:2:B");
        Check(
            bed.Registry.ReserveEncounter(new(cube, 2)) is (false, 2),
            "an offline and an online encounter fill the cube, one on its lower side"
        );
        Report(5002, 10000, "9000:2:B");
        Check(
            bed.Registry.ReserveEncounter(new(cube, 2)) is (true, 2),
            "a grid on the upper side is in the next cube"
        );
        bed.Pass(GatewayRegistry.EncounterReservation + TimeSpan.FromSeconds(1));
        Report(5002, 100, "5000:2:A");
        Check(
            bed.Registry.ReserveEncounter(new(cube, 2)) is (true, 2),
            "two units of one spawn are one encounter"
        );
        Report(5002, 100, "");
        Check(
            bed.Registry.UnitNpcCensus().Grids.Single(grid => grid.Id == 50020).Encounter
                == bed.Registry.UnitNpcCensus().Grids.Single(grid => grid.Id == 50010).Encounter,
            "a grid whose record MES emptied on another node keeps its spawn"
        );
        Report(5002, 100, "emptied");
        Check(
            bed.Registry.UnitNpcCensus().Grids.Single(grid => grid.Id == 50020).Encounter >= 0,
            "an emptied record doesn't replace a known spawn"
        );

        // ---- the cleanup: 5001 has a sister online
        var stays = new Dictionary<long, string> { [5001] = "part of an online encounter" };
        void Stays(long unit, string why) => stays[unit] = why;
        Park(6001, 30_000, "20000:1:A", "player or pilot blocks");
        Stays(6001, "player or pilot blocks");
        Park(6002, 31_000, "30000:1:A", stay: null);
        Stays(6002, "not read yet");
        Park(6003, 32_000, "40000:1:A", kind: "keep");
        Stays(6003, "kept faction or station");
        Park(6004, 33_000, "50000:1:A");
        Stays(6004, "asked for");
        bed.Registry.CreateUnit(6005, "one");
        Report(6005, 34_000, "60000:1:A");
        GoOffline(6005, new UnitNpcFacts("", Spawns(6005, "60000:1:A")), bodies: [77]);
        Stays(6005, "body or bag aboard");
        // A player's parked ship on an encounter, and the encounter's other unit far away.
        Park(6006, 35_000, "80000:1:A");
        Park(6007, 35_020, "", "player or pilot blocks", "npc");
        Park(6008, 60_000, "80000:2:A");
        Stays(6006, "tied to a unit that stays");
        Stays(6008, "tied to a unit that stays");
        bed.Registry.CreateUnit(6012, "one");
        Report(6012, 36_000, "85000:1:A");
        GoOffline(6012, new UnitNpcFacts("", Spawns(6012, "85000:1:A")), letGo: false);
        Stays(6012, "just unloaded");
        // Emptied records: each unit alone, under the same rules. One stands on a player's ship.
        Park(6015, 45_000, "emptied", "kept faction or station");
        Stays(6015, "kept faction or station");
        Park(6016, 46_000, "emptied");
        Park(6017, 46_020, "", "player or pilot blocks");
        Stays(6016, "tied to a unit that stays");
        for (int i = 0; i < 4; i++)
            Park(7200 + i, 250_000 + 1000 * i, "emptied");
        // As live's old units: no spawn in the census row, the emptied record only in the save.
        bed.Registry.CreateUnit(7204, "one");
        Report(7204, 254_000, null);
        GoOffline(7204, new UnitNpcFacts("", Spawns(7204, "emptied"), "PIRT"));
        // Not encounters: an NPC grid without a record, one nobody has read, and an ownerless wreck.
        Park(6009, 40_000, "");
        Park(6013, 43_000, "86000:1:A");
        Park(6014, 44_000, "");
        Stays(6013, "contract target");
        Park(6010, 41_000, null, stay: null);
        Park(6011, 42_000, "", kind: "unowned");
        for (int i = 0; i < 20; i++)
            Park(8000 + i, 100_000 + 1000 * i, (100_000 + 10_000 * i) + ":1:C");
        // Live global encounters, more than the limit: with a record, without one, and not read yet.
        long[] globals = [.. Enumerable.Range(0, 24).Select(i => 9000L + i)];
        foreach (long unit in globals)
        {
            string? spawn = (unit % 3) switch
            {
                0 => $"{unit}000:1:G",
                1 => "",
                _ => null,
            };
            bed.Registry.CreateUnit(unit, "one");
            Report(unit, 300_000 + 1000 * (unit - 9000), spawn, global: new() { [unit * 10] = 1 });
            GoOffline(unit, unit % 2 == 0 ? new UnitNpcFacts("", Spawns(unit, spawn)) : null);
        }
        // One encounter of two units.
        Park(7100, 200_000, "900000:1:D");
        Park(7101, 200_500, "900000:2:D");

        Check(
            Clean(20, held: 6004) is { ContractGrids: null, Removal.Units: 0 },
            "nothing goes before the World Authority has told which grids contracts point at"
        );
        bed.Registry.KeepNpcGrids(new("contracts", []));
        bed.Registry.KeepNpcGrids(new("plugin", [60130, 60140]));

        OfflineNpcCleanup dry = Clean(20, remove: false, held: 6004);
        Check(
            dry.ContractGrids == 2
                && dry.Other!.Removable == 1
                && dry.Other.Kept.GetValueOrDefault("contract target") == 1
                && dry.Other.Kept.Values.Sum() == dry.OtherNpc - 1
                && dry.Other.ByFaction["PIRT"] is { Units: 4, Removable: 1 }
                && dry.Other.ByOffline["0-1 days"] is { Units: 4, Removable: 1 },
            "the units without a record are split: "
                + System.Text.Json.JsonSerializer.Serialize(dry.Other)
        );
        Check(
            dry.Units == stays.Count + 27
                && dry.Removable == 27
                && dry.GlobalEncounters == globals.Length
                && dry.Unknown == 1
                && dry.OtherNpc == 4
                && dry.Kept.Values.Sum() == stays.Count
                && stays
                    .Values.GroupBy(x => x)
                    .All(x => dry.Kept.GetValueOrDefault(x.Key) == x.Count())
                && dry.Size!.Antennas == 2 * dry.Units
                && dry.Removal.Units - (dry.Units - 19) is 0 or 1,
            "the dry run counts: " + System.Text.Json.JsonSerializer.Serialize(dry)
        );
        Check(
            dry.Emptied == 7
                && dry.EmptiedSplit!.Removable == 5
                && dry.EmptiedSplit.Kept.Values.Sum() == 2
                && dry.EmptiedSplit.ByFaction["PIRT"] is { Units: 7, Removable: 5 }
                && dry.Encounters == dry.Units - 2,
            "the emptied ones have their own split and are an encounter each: "
                + System.Text.Json.JsonSerializer.Serialize(dry.EmptiedSplit)
        );
        Check(
            bed.Registry.UnitNpcCensus()
                .Grids.Where(grid => grid.Id is 72000 or 72040)
                .All(grid => grid.Encounter == -1),
            "an emptied record takes no place in a cube"
        );
        Check(
            Clean(20, remove: false, held: 6004).Units == dry.Units && There(8000),
            "a dry run changes nothing"
        );
        Check(Clean(0, held: 6004).Removal.Units == 0, "0 is off");
        Check(
            Clean(dry.Units + 1, held: 6004) is { Removal.Units: 0 } below
                && below.Units == dry.Units,
            "fewer than the limit: nothing goes"
        );
        Check(
            Clean(20, max: 4, held: 6004).Removal.Units is > 0 and <= 4,
            "a pass takes no more than its maximum"
        );
        bed.Reopen();
        int left = Clean(20, remove: false, held: 6004).Units;
        Check(
            left < dry.Units && left >= 20,
            "the removals of the first pass hold after a restart"
        );
        for (int i = 0; i < 20; i++)
            Clean(20, max: 4, held: 6004);
        left = Clean(20, remove: false, held: 6004).Units;
        Check(left is 19 or 18, "the cleanup stops below the limit: " + left);
        Check(There(7100) == There(7101), "an encounter goes whole");

        // A unit a node loads is no candidate from then on.
        long loaded = Enumerable.Range(8000, 20).First(unit => There(unit));
        bed.Registry.LoadUnit(loaded, "two");
        long removed = Enumerable.Range(8000, 20).First(unit => !There(unit));
        OfflineNpcCleanup all = Clean(1, held: 6004);
        Check(
            There(loaded)
                && stays
                    .Keys.Append(6007)
                    .Append(6017)
                    .Append(6009)
                    .Append(6010)
                    .Append(6011)
                    .Append(6014)
                    .Concat(globals)
                    .All(There)
                && all.Removable == all.Removal.Units
                && Clean(1, held: 6004).Units == stays.Count,
            "at a limit of 1 only what must stay is left: "
                + System.Text.Json.JsonSerializer.Serialize(all)
        );
        bool conflict = false;
        try
        {
            bed.Registry.LoadUnit(removed, "two");
        }
        catch (RegistryConflictException)
        {
            conflict = true;
        }
        Check(conflict, "a load that comes after the removal is refused");

        // The facts are those of one save: a newer save needs a new read.
        bed.Registry.RestoreEndedUnit(removed);
        Check(
            bed.Registry.UnitOwner(removed) is { Offline: true }
                && bed.Registry.OfflineUnitGridsMissing(0, 100).Any(x => x.Unit == removed)
                && Clean(1, held: 6004).Removal.Units == 0
                && There(removed),
            "a removed unit comes back from its kept save, and stays until it is read again"
        );
    }
}
