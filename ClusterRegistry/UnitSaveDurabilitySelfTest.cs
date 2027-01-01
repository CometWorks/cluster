using System.Text.Json;

namespace ClusterRegistry;

/// <summary>
/// SE-2942: unit saves lose nothing when the Registry process, a node or a region's link is lost, a clean stop names
/// every unit's final save, a copy of every save goes to another host, and a registry backup restored on a fresh
/// cluster brings every unit back (Models/UnitSaves). A crash is a copy of the registry directory taken while the
/// registry is open, as in the store-recovery section.
/// </summary>
internal static partial class SelfTest
{
    private static void DurabilityAssert(bool value, string what)
    {
        if (!value)
            throw new InvalidOperationException("unit save durability: " + what);
    }

    private static byte[] UnitBody(long unit, long stamp) =>
        System.Text.Encoding.UTF8.GetBytes($"unit {unit} at {stamp}");

    private static bool SaveOf(
        GatewayRegistry registry,
        long unit,
        NodeRegistration node,
        long stamp,
        bool durable = false,
        long unitEpoch = 0
    ) =>
        registry.SaveUnit(
            unit,
            node.Node,
            node.Epoch,
            stamp,
            stamp,
            1,
            UnitBody(unit, stamp),
            durable: durable,
            unitEpoch: unitEpoch
        );

    private static string BedFolder(UnitBed bed) =>
        (string)
            typeof(UnitBed)
                .GetField(
                    "m_directory",
                    System.Reflection.BindingFlags.NonPublic
                        | System.Reflection.BindingFlags.Instance
                )!
                .GetValue(bed)!;

    /// <summary>Moves the bed's clock on.</summary>
    private static void Advance(UnitBed bed, double seconds)
    {
        System.Reflection.FieldInfo field = typeof(UnitBed).GetField(
            "m_now",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance
        )!;
        field.SetValue(bed, (DateTimeOffset)field.GetValue(bed)! + TimeSpan.FromSeconds(seconds));
    }

    private static string CrashCopy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string file in Directory.GetFiles(from, RegistryStore.FileName + "*"))
            if (!file.EndsWith("-shm", StringComparison.Ordinal))
                File.Copy(file, Path.Combine(to, Path.GetFileName(file)), true);
        return to;
    }

    /// <summary>NoAckedLoss: periodic saves sent at once share group commits, and every one answered is in registry.db
    /// when the Registry crashes right after (with a 60 s flush interval, before SE-2942 none of them was).</summary>
    private static void TestUnitSaveRegistryCrash()
    {
        using var bed = new UnitBed();
        NodeRegistration one = bed.Nodes["one"];
        long[] units = Enumerable.Range(1, 12).Select(x => 8000L + x).ToArray();
        foreach (long unit in units)
            bed.Registry.CreateUnit(unit, "one");
        long before = bed.Registry.UnitGroupCommits;
        Parallel.ForEach(
            units,
            new ParallelOptions { MaxDegreeOfParallelism = 4 },
            unit => DurabilityAssert(SaveOf(bed.Registry, unit, one, 100 + unit), "save kept")
        );
        long commits = bed.Registry.UnitGroupCommits - before;
        DurabilityAssert(
            commits >= 1 && commits < units.Length,
            $"{units.Length} saves shared {commits} commit(s)"
        );
        string crash = CrashCopy(
            BedFolder(bed),
            Path.Combine(Path.GetTempPath(), "unit-save-crash-" + Guid.NewGuid())
        );
        try
        {
            using var crashed = new GatewayRegistry(crash, Admission);
            foreach (long unit in units)
                DurabilityAssert(
                    crashed.UnitSaveOf(unit)?.Stamp == 100 + unit,
                    $"unit {unit}: the answered save survived the crash"
                );
        }
        finally
        {
            Directory.Delete(crash, true);
        }
        Console.Error.WriteLine(
            $"unit-save-registry-crash: {units.Length} periodic saves, {commits} group commit(s), all {units.Length} in the crash copy"
        );
    }

    /// <summary>A lost owner's unit goes to another node with its newest save, which the new owner resumes and saves on
    /// at its own epoch.</summary>
    private static void TestUnitSaveNodeLoss()
    {
        using var bed = new UnitBed();
        NodeRegistration one = bed.Nodes["one"];
        DurabilityAssert(SaveOf(bed.Registry, TestUnit, one, 500), "save kept");
        bed.Lose("one");
        UnitRow row = bed.Row;
        DurabilityAssert(row.Owner.Node != "one" && row.Epoch == 2, "the unit has a new owner");
        DurabilityAssert(
            bed.Registry.UnitSaveOf(TestUnit)?.Stamp == 500,
            "its save is the lost owner's newest"
        );
        NodeRegistration next = bed.Nodes[row.Owner.Node];
        DurabilityAssert(SaveOf(bed.Registry, TestUnit, next, 600), "the new owner saves on");
        DurabilityAssert(
            bed.Registry.UnitSaveOf(TestUnit) is { Stamp: 600, Epoch: 2 },
            "the new owner's save at its epoch"
        );
    }

    /// <summary>
    /// SaveCatalog's FencedWrites for units (Models/UnitSaves FencedWrites): only the row's owner, or the owner before the
    /// last flip, at a live epoch, writes a unit's save, and never over a newer stamp. A pending grant's target, an owner
    /// two flips back, a lost owner and the same node restarted under a new epoch are refused, whatever their stamp.
    /// </summary>
    private static void TestUnitSaveFenced()
    {
        using var bed = new UnitBed();
        NodeRegistration one = bed.Nodes["one"],
            two = bed.Nodes["two"],
            three = bed.Nodes["three"];
        DurabilityAssert(SaveOf(bed.Registry, TestUnit, one, 100), "the owner saves");
        long grant = bed.Registry.GrantUnit(TestUnit, "two");
        DurabilityAssert(
            UnitRefused(() => SaveOf(bed.Registry, TestUnit, two, 900)),
            "a pending grant's target writes no save"
        );
        bed.Beat("two", new UnitReport(TestUnit, UnitReport.Sim, grant));
        DurabilityAssert(bed.Row.Owner.Node == "two", "the flip to two is committed");
        DurabilityAssert(
            SaveOf(bed.Registry, TestUnit, one, 150),
            "the owner before the flip writes the final state it handed over"
        );
        DurabilityAssert(SaveOf(bed.Registry, TestUnit, two, 200), "the new owner saves on");
        DurabilityAssert(
            !SaveOf(bed.Registry, TestUnit, one, 180)
                && bed.Registry.UnitSaveOf(TestUnit) is { Stamp: 200, Node: "two" },
            "a late, older save of the owner before the flip is not kept"
        );
        long second = bed.Registry.GrantUnit(TestUnit, "three");
        bed.Beat("three", new UnitReport(TestUnit, UnitReport.Sim, second));
        DurabilityAssert(bed.Row.Owner.Node == "three", "the flip to three is committed");
        DurabilityAssert(
            UnitRefused(() => SaveOf(bed.Registry, TestUnit, one, 900)),
            "an owner two flips back writes no save"
        );
        DurabilityAssert(SaveOf(bed.Registry, TestUnit, three, 300), "three saves");
        bed.Lose("three");
        DurabilityAssert(bed.Row.Owner.Node != "three", "three's unit is taken over");
        DurabilityAssert(
            UnitRefused(() => SaveOf(bed.Registry, TestUnit, three, 900)),
            "a lost owner writes no save"
        );
        NodeRegistration again = Register(bed.Registry, "three", "ep-three", Guid.NewGuid());
        DurabilityAssert(
            UnitRefused(() => SaveOf(bed.Registry, TestUnit, again, 900)),
            "the lost owner restarted under a new epoch writes no save"
        );
        DurabilityAssert(
            bed.Registry.UnitSaveOf(TestUnit) is { Stamp: 300, Node: "three" },
            "the Registry keeps the newest save of a fenced owner's timeline"
        );
    }

    /// <summary>A region node owns the unit; the link is cut. Inside the window the owner keeps it; when the window runs
    /// out the main-host node takes it with the save the Registry (on the main host) holds.</summary>
    private static void TestUnitSaveLinkLoss()
    {
        string directory = Directory.CreateTempSubdirectory("gw-selftest-").FullName;
        TextWriter console = Console.Out;
        Console.SetOut(TextWriter.Null);
        try
        {
            DateTimeOffset now = DateTimeOffset.UnixEpoch + TimeSpan.FromDays(400);
            using var registry = new GatewayRegistry(
                directory,
                Admission,
                () => now,
                TimeSpan.FromSeconds(10)
            );
            registry.RegionLinkHosts = GatewayRegistry.RegionLinkHostsFrom(
                null,
                name => name == "CLUSTER_REGION_LINK_HOSTS" ? "eu1=30" : null
            );
            NodeRegistration On(string node, string host) =>
                registry.RegisterNode(
                    Join(node, node + "-ep", Guid.NewGuid()) with
                    {
                        Host = host,
                    }
                );
            NodeRegistration m1 = On("m1", "main"),
                r1 = On("r1", "eu1");
            registry.ExpireLeases();
            registry.CreateUnit(TestUnit, "r1");
            DurabilityAssert(SaveOf(registry, TestUnit, r1, 700), "region save kept");
            void Advance(double seconds)
            {
                for (double left = seconds; left > 0; left -= 4)
                {
                    now += TimeSpan.FromSeconds(Math.Min(4, left));
                    registry.Heartbeat(m1.Node, m1.Epoch);
                    registry.ExpireLeases();
                }
            }
            Advance(20);
            DurabilityAssert(
                registry.UnitOwner(TestUnit)?.Owner.Node == "r1",
                "inside the window the region owner keeps the unit"
            );
            Advance(30);
            UnitRow row = registry.UnitOwner(TestUnit)!;
            DurabilityAssert(
                row.Owner.Node == "m1",
                "after the window the main-host node owns the unit: " + row.Owner.Node
            );
            DurabilityAssert(
                registry.UnitSaveOf(TestUnit)?.Stamp == 700,
                "the main host resumes from the region owner's newest save"
            );
            DurabilityAssert(SaveOf(registry, TestUnit, m1, 800), "the main-host owner saves on");
        }
        finally
        {
            Console.SetOut(console);
            Directory.Delete(directory, true);
        }
    }

    /// <summary>
    /// SE-2943 (NodeLifecycle U-F1): a Closed node reports Empty only once it has saved every unit it owns at the row's
    /// epoch and no flip into it is pending. Before, a node given a unit (here by a reassignment) reported Empty while its
    /// resume ran, simulated the unit after that, and the sweep gave the unit to another node too. The refusal is "not
    /// yet" (503), so the drain asks again instead of fencing the node.
    /// </summary>
    private static void TestUnitEmptyHolds()
    {
        using var bed = new UnitBed();
        NodeRegistration one = bed.Nodes["one"];
        DurabilityAssert(SaveOf(bed.Registry, TestUnit, one, 100), "one saved its unit");
        bed.Lose("one");
        UnitRow given = bed.Registry.UnitOwner(TestUnit)!;
        NodeRegistration owner = bed.Nodes[given.Owner.Node];
        bed.Registry.CloseNode(owner.Node, owner.Epoch);
        string? Refused(NodeRegistration node)
        {
            try
            {
                bed.Registry.MarkEmpty(node.Node, node.Epoch);
                return null;
            }
            catch (RegistryBusyException busy)
            {
                return busy.Message;
            }
        }
        DurabilityAssert(
            Refused(owner)?.Contains("has not saved it") == true,
            $"{owner.Node} can't report Empty while its resume of the unit it was given runs"
        );
        DurabilityAssert(
            bed.Registry.Nodes().Single(x => x.Node == owner.Node).State == NodeState.Closed,
            "and stays Closed, not fenced"
        );
        DurabilityAssert(
            SaveOf(bed.Registry, TestUnit, owner, 200, durable: true),
            "its final save of the unit"
        );
        DurabilityAssert(Refused(owner) == null, "then it reports Empty");
        bed.Registry.ExpireLeases();
        DurabilityAssert(
            bed.Registry.UnitOwner(TestUnit)?.Owner.Node is { } next && next != owner.Node,
            "and the sweep gives the unit on"
        );
        // A flip into a node that is closed meanwhile.
        using var flip = new UnitBed();
        NodeRegistration source = flip.Nodes["one"],
            two = flip.Nodes["two"];
        DurabilityAssert(SaveOf(flip.Registry, TestUnit, source, 100), "one saved its unit");
        long grant = flip.Registry.GrantUnit(TestUnit, "two");
        flip.Registry.CloseNode(two.Node, two.Epoch);
        string? FlipRefused()
        {
            try
            {
                flip.Registry.MarkEmpty(two.Node, two.Epoch);
                return null;
            }
            catch (RegistryBusyException busy)
            {
                return busy.Message;
            }
        }
        DurabilityAssert(
            FlipRefused()?.Contains("pending flip") == true,
            "two can't report Empty while a flip into it is pending"
        );
        flip.Beat("two", new UnitReport(TestUnit, UnitReport.Sim, grant));
        DurabilityAssert(
            flip.Registry.UnitOwner(TestUnit)?.Owner.Node == "two",
            "the flip commits on two"
        );
        DurabilityAssert(
            FlipRefused()?.Contains("has not saved it") == true,
            "nor before it saved the unit it started"
        );
        DurabilityAssert(
            SaveOf(flip.Registry, TestUnit, two, 200, durable: true),
            "two's final save of the unit"
        );
        DurabilityAssert(FlipRefused() == null, "then two reports Empty");
        TestUnitFinalBeforeCommit();
    }

    /// <summary>SE-3243: a unit goes back to the node it came from during a stop, and that node's final save arrives
    /// before the flip is committed. It got the old epoch as a save of the owner before the last flip, was answered as
    /// kept and never sent again, so the stop waited for the drain's time limit.</summary>
    private static void TestUnitFinalBeforeCommit()
    {
        using var bed = new UnitBed();
        NodeRegistration one = bed.Nodes["one"];
        DurabilityAssert(SaveOf(bed.Registry, TestUnit, one, 100), "one saved its unit");
        long there = bed.Registry.GrantUnit(TestUnit, "two");
        bed.Beat("two", new UnitReport(TestUnit, UnitReport.Sim, there));
        long back = bed.Registry.GrantUnit(TestUnit, "one");
        bed.Registry.CloseNode(one.Node, one.Epoch);
        bool refused = false;
        try
        {
            SaveOf(bed.Registry, TestUnit, one, 200, durable: true, unitEpoch: back);
        }
        catch (RegistryConflictException)
        {
            refused = true;
        }
        DurabilityAssert(
            refused && bed.Registry.UnitSaveOf(TestUnit)?.Stamp == 100,
            "a final save is refused until the flip to its epoch is committed"
        );
        DurabilityAssert(
            SaveOf(bed.Registry, TestUnit, one, 150),
            "a save of the owner before the last flip is still kept"
        );
        bed.Beat("one", new UnitReport(TestUnit, UnitReport.Sim, back));
        DurabilityAssert(
            SaveOf(bed.Registry, TestUnit, one, 200, durable: true, unitEpoch: back),
            "sent again after the commit it is kept"
        );
        bed.Registry.MarkEmpty(one.Node, one.Epoch); // Throws while the unit counts as not saved.
    }

    /// <summary>CleanStopLosesNothing: a stop waits for the final save of a unit whose owner is live, names a unit whose
    /// owner died first as dirty, lists every other unit's save in the manifest and the shutdown snapshot, and the next
    /// start is warm only while every unit's save is still the one the manifest names.</summary>
    private static void TestUnitSaveCleanStop()
    {
        const long Other = 7002;
        using var bed = new UnitBed();
        NodeRegistration one = bed.Nodes["one"],
            two = bed.Nodes["two"],
            three = bed.Nodes["three"];
        bed.Registry.CreateUnit(Other, "two");
        DurabilityAssert(SaveOf(bed.Registry, TestUnit, one, 100), "periodic save");
        DurabilityAssert(SaveOf(bed.Registry, Other, two, 100), "periodic save");
        // Every unit saved: an online snapshot names both saves.
        SnapshotRegistration online = bed.Registry.CreateOnlineSnapshot("online", 1);
        DurabilityAssert(
            online.UnitRefs is { Length: 2 } && !online.Dirty.Any(x => x.StartsWith("unit:")),
            "the online snapshot names both units"
        );

        Advance(bed, 1);
        bed.Registry.BeginShutdown(false, TimeSpan.FromMinutes(5));
        Advance(bed, 1);
        bed.Registry.MarkEmpty(three.Node, three.Epoch);
        string? refused = null;
        try
        {
            bed.Registry.CompleteShutdown(false);
        }
        catch (RegistryConflictException conflict)
        {
            refused = conflict.Message;
        }
        DurabilityAssert(
            refused?.Contains("unit:" + TestUnit) == true,
            "the stop waits for the final save of a unit with a live owner: " + refused
        );
        // The final save, then the node is Empty.
        DurabilityAssert(SaveOf(bed.Registry, TestUnit, one, 200, durable: true), "final save");
        bed.Registry.MarkEmpty(one.Node, one.Epoch);
        // two dies before its final save: its unit cannot be waited for any more.
        bed.Lose("two");
        ShutdownMarker marker = bed.Registry.CompleteShutdown(false).LastShutdown!;
        DurabilityAssert(
            marker.Dirty.Contains("unit:" + Other) && !marker.Dirty.Contains("unit:" + TestUnit),
            "dirty names the unit without a final save only: " + string.Join(",", marker.Dirty)
        );
        DurabilityAssert(
            marker.Units is [{ Unit: TestUnit, Stamp: 200, Epoch: 1 }],
            "the manifest names the final save"
        );

        // A clean stop of both: the next start is warm, and warm again after a stop that nothing simulated in between.
        using var clean = new UnitBed();
        clean.Registry.CreateUnit(Other, "two");
        clean.Registry.BeginShutdown(false, TimeSpan.FromMinutes(5));
        Advance(clean, 1);
        DurabilityAssert(SaveOf(clean.Registry, TestUnit, clean.Nodes["one"], 300, true), "final");
        DurabilityAssert(SaveOf(clean.Registry, Other, clean.Nodes["two"], 300, true), "final");
        foreach (NodeRegistration node in clean.Nodes.Values)
            clean.Registry.MarkEmpty(node.Node, node.Epoch);
        ShutdownMarker stopped = clean.Registry.CompleteShutdown(false).LastShutdown!;
        DurabilityAssert(
            stopped.Dirty.Length == 0 && stopped.Units?.Length == 2,
            "a clean stop names both units"
        );
        DurabilityAssert(
            clean
                .Registry.SnapshotsForSelfTest()
                .Any(x => x.Kind == SnapshotKind.CleanShutdown && x.UnitRefs?.Length == 2),
            "the shutdown snapshot names both units"
        );
        clean.Reopen();
        DurabilityAssert(clean.Registry.Lifecycle().Startup == StartupKind.Warm, "warm start");
        // SE-2943 (ClusterPhases F4): a node registers, then the Gateway restarts without a new marker. The marker the
        // last start consumed still keeps the saves no node touched standing.
        NodeRegistration four = Register(clean.Registry, "four", "ep-four", Guid.NewGuid());
        clean.Reopen();
        DurabilityAssert(
            clean.Registry.Lifecycle().LastShutdown?.Units?.Length == 2,
            "a restart that consumes no marker keeps the standing manifest"
        );
        // Stopped again before any node took the units: their saves still stand.
        clean.Registry.BeginShutdown(false, TimeSpan.FromMinutes(5));
        clean.Registry.MarkEmpty(four.Node, four.Epoch);
        ShutdownMarker again = clean.Registry.CompleteShutdown(false).LastShutdown!;
        DurabilityAssert(
            again.Dirty.Length == 0 && again.Units?.Length == 2,
            "a stop with nothing simulated since names the standing saves: "
                + string.Join(",", again.Dirty)
        );
        // A save that is not the manifest's (a newer copy imported, a hand edit): the start is a recovery start.
        clean.Registry.ReplaceUnitSaveForSelfTest(TestUnit, 999);
        clean.Reopen();
        DurabilityAssert(
            clean.Registry.Lifecycle().Startup == StartupKind.Recovery,
            "a unit save other than the manifest's makes a recovery start"
        );
    }

    /// <summary>
    /// The copies on every host: one node of each host that runs regular nodes copies the save, another node of the same
    /// host is not handed the same copy, a node in a unit flip gets none, and readiness names unitCopiesBehind until every
    /// host holds the current save. After the Registry host is lost, an older registry backup plus the import of a
    /// host's copies brings the newest saves back.
    /// </summary>
    private static void TestUnitSaveCopies()
    {
        string root = Directory.CreateTempSubdirectory("gw-selftest-").FullName;
        TextWriter console = Console.Out;
        Console.SetOut(TextWriter.Null);
        try
        {
            string live = Path.Combine(root, "live"),
                backup = Path.Combine(root, "backup"),
                copies = Path.Combine(root, "copies");
            Directory.CreateDirectory(copies);
            DateTimeOffset now = DateTimeOffset.UnixEpoch + TimeSpan.FromDays(400);
            using (
                var registry = new GatewayRegistry(
                    live,
                    Admission,
                    () => now,
                    TimeSpan.FromSeconds(10)
                )
            )
            {
                registry.GatewayHost = "main";
                NodeRegistration On(string node, string host) =>
                    registry.RegisterNode(
                        Join(node, node + "-ep", Guid.NewGuid()) with
                        {
                            Host = host,
                        }
                    );
                NodeRegistration m1 = On("m1", "main"),
                    r1 = On("r1", "eu1"),
                    r2 = On("r2", "eu1"),
                    u1 = On("u1", "us1");
                registry.ExpireLeases();
                registry.CreateUnit(TestUnit, "m1");
                DurabilityAssert(SaveOf(registry, TestUnit, m1, 100), "save");
                bool Behind() =>
                    registry.AdminRecoveryReadiness().Risks.Contains("unitCopiesBehind");
                DurabilityAssert(Behind(), "an uncopied save is a risk");
                // The unit index goes first (UnitIndex.cs): a host takes it, then the unit copies.
                ReplicaDirective? Next(NodeRegistration node)
                {
                    ReplicaDirective? directive = registry.NextUnitCopy(node.Node, node.Epoch);
                    if (directive is not { Index: true })
                        return directive;
                    registry.RegisterUnitIndexCopy(
                        directive.SaveId.Sequence,
                        node.Node,
                        node.Epoch,
                        1000
                    );
                    return registry.NextUnitCopy(node.Node, node.Epoch);
                }
                string Copy(NodeRegistration node, long stamp)
                {
                    ReplicaDirective directive = Next(node)!;
                    DurabilityAssert(
                        directive != null
                            && directive.Unit == TestUnit
                            && directive.SaveId.Sequence == stamp,
                        node.Node + " copies the unit's save " + stamp
                    );
                    UnitSave save = registry.UnitSaveForCopy(TestUnit, stamp)!;
                    DurabilityAssert(
                        GatewayRegistry.UnitCopyIntact(save) && save.Sha256 == directive!.Checksum,
                        "the served save is intact"
                    );
                    string file = Path.Combine(copies, node.Node, $"U-{TestUnit}-{stamp}.json");
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    File.WriteAllText(file, JsonSerializer.Serialize(save));
                    DurabilityAssert(
                        registry.RegisterUnitCopy(TestUnit, stamp, node.Node, node.Epoch, file),
                        "copy registered"
                    );
                    return file;
                }
                DurabilityAssert(
                    Next(r1) is { Index: false }
                        && registry.NextUnitCopy(r2.Node, r2.Epoch) == null,
                    "a second node of a host is not handed the copy its host's first node makes"
                );
                Copy(r1, 100);
                Copy(m1, 100);
                DurabilityAssert(Behind(), "a host without the copy keeps the risk");
                Copy(u1, 100);
                DurabilityAssert(
                    !Behind()
                        && registry.NextUnitCopy(r2.Node, r2.Epoch) == null
                        && registry.NextUnitCopy(u1.Node, u1.Epoch) == null,
                    "every host holds the save: no risk and no copy left to make"
                );
                Directory.CreateDirectory(backup);
                registry.CopyStore(Path.Combine(backup, RegistryStore.FileName));
                now += TimeSpan.FromSeconds(1);
                foreach (NodeRegistration node in new[] { m1, r1, r2, u1 })
                    registry.Heartbeat(node.Node, node.Epoch);
                DurabilityAssert(SaveOf(registry, TestUnit, m1, 200), "newer save");
                DurabilityAssert(Behind(), "the newer save is not copied yet");
                File.Delete(Path.Combine(copies, "u1", $"U-{TestUnit}-100.json"));
                Copy(u1, 200);
                DurabilityAssert(
                    registry.UnitSaveForCopy(TestUnit, 100) == null,
                    "an outdated stamp is not served"
                );
                // A unit in flight to u1: u1 takes no copies while its link carries the flip.
                registry.CreateUnit(TestUnit + 1, "m1");
                DurabilityAssert(SaveOf(registry, TestUnit + 1, m1, 300), "second unit saved");
                registry.GrantUnit(TestUnit + 1, "u1");
                DurabilityAssert(
                    registry.NextUnitCopy(u1.Node, u1.Epoch) == null
                        && registry.NextUnitCopy(r1.Node, r1.Epoch) != null,
                    "a node in a unit flip copies nothing, the other hosts go on"
                );
            }
            // The Registry host is lost: the backup holds stamp 100, the copies stamp 200 among older ones.
            DurabilityAssert(
                GatewayRegistry.ImportUnitCopies([backup, copies]) == 0,
                "the import succeeds"
            );
            using (var restored = new GatewayRegistry(backup, Admission))
                DurabilityAssert(
                    restored.UnitSaveOf(TestUnit) is { Stamp: 200 } save
                        && GatewayRegistry.UnitCopyIntact(save),
                    "the restored registry has the newest copy"
                );
        }
        finally
        {
            Console.SetOut(console);
            Directory.Delete(root, true);
        }
    }

    /// <summary>Review finding 5: a merge and a split after the backup. The import follows the lineage on the copies: the
    /// unit merged away ends (its grids are in the survivor's copy), the split-off unit gets a row owned like its
    /// source's, and the other units take their newest copies. A split-off unit whose source has no copy newer than the
    /// split is left out, since the source's save still holds its grids.</summary>
    private static void TestUnitSaveImportRegroup()
    {
        using var bed = new UnitBed();
        string root = Directory.CreateTempSubdirectory("gw-selftest-").FullName;
        try
        {
            string backup = Path.Combine(root, "backup"),
                second = Path.Combine(root, "second"),
                copies = Path.Combine(root, "copies");
            Directory.CreateDirectory(backup);
            Directory.CreateDirectory(second);
            Directory.CreateDirectory(copies);
            NodeRegistration one = bed.Nodes["one"];
            const long A = 9101,
                B = 9102,
                C = 9103,
                D = 9104,
                E = 9105;
            Regroup(
                bed,
                "one",
                [
                    RegroupPart(A, 0, 100, 1),
                    RegroupPart(B, 0, 100, 1),
                    RegroupPart(C, 0, 100, 2),
                    RegroupPart(E, 0, 100, 1),
                ]
            );
            DurabilityAssert(SaveOf(bed.Registry, TestUnit, one, 50), "the bed's unit saved");
            DurabilityAssert(SaveOf(bed.Registry, A, one, 150), "A saved");
            DurabilityAssert(
                bed.Registry.UnitSaveOf(A)!.Received != default,
                "a regroup's save records when it was kept"
            );
            bed.Registry.CopyStore(Path.Combine(backup, RegistryStore.FileName));
            bed.Registry.CopyStore(Path.Combine(second, RegistryStore.FileName));
            string Copy(long unit, long stamp)
            {
                string file = Path.Combine(copies, $"U-{unit}-{stamp}.json");
                File.WriteAllText(
                    file,
                    JsonSerializer.Serialize(bed.Registry.UnitSaveForCopy(unit, stamp)!)
                );
                return file;
            }
            // After the backup: B and E move on, then B merges into A and C splits into C and D.
            DurabilityAssert(SaveOf(bed.Registry, B, one, 180), "B saved");
            Copy(B, 180);
            DurabilityAssert(SaveOf(bed.Registry, E, one, 220), "E saved");
            Copy(E, 220);
            Regroup(
                bed,
                "one",
                [RegroupPart(A, 1, 200, 2) with { From = [A, B] }],
                [new UnitRegroupEnd(B, 1)]
            );
            Copy(A, 200);
            DurabilityAssert(SaveOf(bed.Registry, A, one, 250), "A saved after the merge");
            Copy(A, 250);
            Regroup(
                bed,
                "one",
                [
                    RegroupPart(C, 1, 210, 1) with
                    {
                        From = [C],
                    },
                    RegroupPart(D, 0, 210, 1) with
                    {
                        From = [C],
                    },
                ]
            );
            string splitC = Copy(C, 210);
            Copy(D, 210);
            DurabilityAssert(
                GatewayRegistry.ImportUnitCopies([backup, copies]) == 0,
                "the import follows the merge and the split"
            );
            using (var restored = new GatewayRegistry(backup, Admission))
            {
                DurabilityAssert(
                    restored.UnitSaveOf(A)?.Stamp == 250,
                    "the survivor takes its newest copy"
                );
                DurabilityAssert(
                    restored.UnitOwner(B) == null && restored.UnitSaveOf(B) == null,
                    "the unit merged away ends"
                );
                DurabilityAssert(
                    restored.UnitSaveOf(C)?.Stamp == 210,
                    "the split source takes its copy"
                );
                DurabilityAssert(
                    restored.UnitSaveOf(D)?.Stamp == 210
                        && restored.UnitOwner(D)?.Owner == restored.UnitOwner(C)?.Owner,
                    "the split-off unit gets a row owned like its source's"
                );
                DurabilityAssert(
                    restored.UnitSaveOf(E)?.Stamp == 220,
                    "an untouched unit takes its copy"
                );
            }
            // Without C's copy from after the split, C's backup save still holds D's grids: D is left out.
            File.Delete(splitC);
            DurabilityAssert(
                GatewayRegistry.ImportUnitCopies([second, copies]) == 1,
                "the import reports the unit it left out"
            );
            using (var restored = new GatewayRegistry(second, Admission))
                DurabilityAssert(
                    restored.UnitSaveOf(C)?.Stamp == 100 && restored.UnitOwner(D) == null,
                    "the split-off unit is left out while its source's save holds its grids"
                );
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    /// <summary>
    /// The offline accounting's ChargedOnce for units, on the Registry's side: the parked save is the only one that
    /// carries the offline profiles, and a node credits the offline interval only when it resumes from a save with
    /// profiles (GhostGrids.Resume). A loader lost before its first save leaves the parked save, so the next owner
    /// credits the interval (the loader's credit died with its state); the first save of the unit's new timeline drops
    /// the profiles, a flip during the load does not bring them back, and a lost loader's late save is refused. A
    /// Registry rebuilt from the host copies brings the unit back offline at the parked save with its profiles, so its
    /// next load credits from that save's frozen frame.
    /// </summary>
    private static void TestUnitOfflineCreditOnce()
    {
        using var bed = new UnitBed();
        string root = Directory.CreateTempSubdirectory("gw-selftest-").FullName;
        try
        {
            string empty = Path.Combine(root, "empty"),
                copies = Path.Combine(root, "copies");
            Directory.CreateDirectory(empty);
            Directory.CreateDirectory(copies);
            bool Profiled(GatewayRegistry registry, long stamp) =>
                registry.UnitSaveOf(TestUnit) is { Profiles: not null } save && save.Stamp == stamp;
            bed.Registry.UnloadUnit(TestUnit);
            SaveTestUnit(bed, "one", 100);
            bed.Beat("one", Offer(1, 1, 100));
            DurabilityAssert(bed.Row.Offline && Profiled(bed.Registry, 100), "parked offline");
            File.WriteAllText(
                Path.Combine(copies, $"U-{TestUnit}-100.json"),
                JsonSerializer.Serialize(bed.Registry.UnitSaveForCopy(TestUnit, 100)!)
            );
            UnitIndex index = bed.Registry.BuildUnitIndex();
            File.WriteAllText(
                Path.Combine(copies, $"I-{index.Revision}.json"),
                JsonSerializer.Serialize(index)
            );

            bed.Registry.LoadUnit(TestUnit, "two");
            bed.Lose("two");
            UnitRow row = bed.Row;
            DurabilityAssert(
                !row.Offline && row.Owner.Node is "one" or "three",
                "a loader lost during the load: the unit is reassigned"
            );
            DurabilityAssert(
                Profiled(bed.Registry, 100),
                "the parked save keeps its profiles for the next owner"
            );
            string owner = row.Owner.Node,
                target = owner == "one" ? "three" : "one";
            long grant = bed.Registry.GrantUnit(TestUnit, target);
            bed.Beat(target, new UnitReport(TestUnit, UnitReport.Sim, grant));
            DurabilityAssert(
                bed.Row.Owner.Node == target && bed.Row.Previous.Node == owner,
                "a flip during the load is committed"
            );
            DurabilityAssert(
                Profiled(bed.Registry, 100),
                "the flip changes nothing in the save: its target resumes from it and credits once"
            );
            DurabilityAssert(
                SaveOf(bed.Registry, TestUnit, bed.Nodes[target], 200)
                    && bed.Registry.UnitSaveOf(TestUnit) is { Profiles: null, Stamp: 200 },
                "the first save of the credited timeline drops the profiles"
            );
            DurabilityAssert(
                !SaveOf(bed.Registry, TestUnit, bed.Nodes[owner], 150)
                    && bed.Registry.UnitSaveOf(TestUnit) is { Profiles: null, Stamp: 200 },
                "an older save of the owner before the flip brings no profiles back"
            );
            DurabilityAssert(
                UnitRefused(() => SaveOf(bed.Registry, TestUnit, bed.Nodes["two"], 900)),
                "the lost loader's late save is refused"
            );

            DurabilityAssert(
                GatewayRegistry.ImportUnitCopies([empty, copies]) == 0,
                "the copies rebuild an empty registry"
            );
            using var restored = new GatewayRegistry(empty, Admission);
            DurabilityAssert(
                restored.UnitOwner(TestUnit) is { Offline: true, Owner.Node: "" }
                    && Profiled(restored, 100),
                "the rebuilt unit is offline at the parked save with its profiles: its next load credits from that save"
            );
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    /// <summary>
    /// The loss of the Registry with no backup: the host's unit index and unit copies alone rebuild every unit row, ledger,
    /// respawn point list, ended unit and character row with its body alone, into an empty registry directory. A merge
    /// after the index ends the merged unit, a unit made after it gets a row owned by its node, and a copy left behind
    /// by an ended unit stays out. The index is handed out before the unit copies, once per host and interval.
    /// </summary>
    private static void TestUnitIndexRebuild()
    {
        using var bed = new UnitBed();
        string root = Directory.CreateTempSubdirectory("gw-selftest-").FullName;
        try
        {
            string empty = Path.Combine(root, "empty"),
                copies = Path.Combine(root, "copies");
            Directory.CreateDirectory(empty);
            Directory.CreateDirectory(copies);
            NodeRegistration one = bed.Nodes["one"],
                two = bed.Nodes["two"];
            const long A = 9201,
                B = 9202,
                C = 9203,
                E = 9205,
                F = 9206;
            const ulong Aboard = 77001,
                Alone = 77002;
            void Copy(long unit, long stamp) =>
                File.WriteAllText(
                    Path.Combine(copies, $"U-{unit}-{stamp}.json"),
                    JsonSerializer.Serialize(bed.Registry.UnitSaveForCopy(unit, stamp)!)
                );
            Regroup(
                bed,
                "one",
                [RegroupPart(A, 0, 100, 1), RegroupPart(B, 0, 100, 1), RegroupPart(E, 0, 100, 1)]
            );
            bed.Registry.CreateUnit(C, "two");
            DurabilityAssert(SaveOf(bed.Registry, C, two, 120), "C saved");
            DurabilityAssert(
                bed.Registry.ReportUnitLedger(
                    "one",
                    new UnitLedgerReport(
                        A,
                        "[{\"b\":1}]",
                        "[]",
                        "[{\"a\":2}]",
                        [
                            [1, 2, 3, 4],
                        ]
                    )
                ),
                "A's ledger kept"
            );
            DurabilityAssert(
                bed.Registry.ReportUnitRespawns("one", A, "[{\"Name\":\"room\"}]"),
                "A's respawn points kept"
            );
            bed.Registry.ReportCharacters(
                "one",
                one.Epoch,
                [
                    new CharacterUnitReport(
                        Aboard,
                        501,
                        601,
                        A,
                        true,
                        false,
                        false,
                        1000,
                        0,
                        0,
                        0,
                        0,
                        false
                    ),
                    new CharacterUnitReport(
                        Alone,
                        502,
                        602,
                        0,
                        true,
                        false,
                        false,
                        1000,
                        5,
                        5,
                        5,
                        0,
                        false,
                        Body: Convert.ToBase64String([9, 9, 9])
                    ),
                ]
            );
            NodeRegistration wa = bed.Registry.RegisterNode(
                Join("wa", "wa", Guid.NewGuid()) with
                {
                    Role = NodeRole.WA,
                }
            );
            string clockEpoch = Guid.NewGuid().ToString("D");
            bed.Registry.AccountingClock(
                wa.Node,
                wa.Epoch,
                new AccountingClockSample(
                    "world",
                    clockEpoch,
                    100,
                    wa.AuthorityGeneration,
                    20000000,
                    0,
                    new() { [0] = 0, [50] = 10000000 }
                )
            );
            string sun = JsonSerializer.Serialize(bed.Registry.AccountingSun(clockEpoch, 25, 75));
            Copy(E, 100);
            Regroup(bed, "one", [], [new UnitRegroupEnd(E, 1)]);
            DurabilityAssert(bed.Registry.UnitOwner(E) == null, "E ended");

            ReplicaDirective? first = bed.Registry.NextUnitCopy(one.Node, one.Epoch);
            DurabilityAssert(
                first is { Index: true },
                "the index is handed out before the unit copies"
            );
            UnitIndex index = bed.Registry.BuildUnitIndex();
            File.WriteAllText(
                Path.Combine(copies, $"I-{index.Revision}.json"),
                JsonSerializer.Serialize(index)
            );
            bed.Registry.RegisterUnitIndexCopy(index.Revision, one.Node, one.Epoch, 1000);
            DurabilityAssert(
                bed.Registry.NextUnitCopy(one.Node, one.Epoch) is { Index: false, Unit: not 0 },
                "a host that holds the index gets unit copies until the interval passes"
            );
            DurabilityAssert(SaveOf(bed.Registry, TestUnit, one, 50), "the bed's unit saved");
            foreach (long unit in new[] { A, B, C, TestUnit })
                Copy(unit, bed.Registry.UnitSaveOf(unit)!.Stamp);
            string Row(UnitIndex of, long unit) =>
                JsonSerializer.Serialize(of.Units.Single(x => x.Unit == unit));
            // After the index: B merges into A, and F is built.
            Regroup(
                bed,
                "one",
                [RegroupPart(A, 1, 300, 2) with { From = [A, B] }],
                [new UnitRegroupEnd(B, 1)]
            );
            Copy(A, 300);
            Regroup(bed, "one", [RegroupPart(F, 0, 310, 1)]);
            Copy(F, 310);

            DurabilityAssert(
                GatewayRegistry.ImportUnitCopies([empty, copies]) == 0,
                "the index and the copies rebuild an empty registry"
            );
            using var restored = new GatewayRegistry(empty, Admission);
            UnitIndex after = restored.BuildUnitIndex();
            DurabilityAssert(
                Row(after, C) == Row(index, C),
                "an untouched unit's row comes back as the index has it"
            );
            UnitIndexRow a = after.Units.Single(x => x.Unit == A);
            UnitIndexRow before = index.Units.Single(x => x.Unit == A);
            DurabilityAssert(
                a.Stamp == 300
                    && a.Owner == before.Owner
                    && a.RespawnPoints == before.RespawnPoints
                    && JsonSerializer.Serialize(a.Ledger)
                        == JsonSerializer.Serialize(before.Ledger),
                "the survivor takes its newest copy and keeps its ledger and respawn points"
            );
            DurabilityAssert(
                restored.UnitOwner(B) == null
                    && after.Ended.ContainsKey(B)
                    && after.Ended.ContainsKey(E),
                "the unit merged after the index and the one ended before it stay ended"
            );
            DurabilityAssert(
                restored.UnitOwner(F) is { } f
                    && f.Owner.Node == one.Node
                    && restored.UnitSaveOf(F)?.Stamp == 310,
                "a unit made after the index gets a row owned by the node that saved it"
            );
            DurabilityAssert(
                JsonSerializer.Serialize(after.Characters)
                    == JsonSerializer.Serialize(index.Characters)
                    && restored.CharacterSaveOf(Alone)?.Body == Convert.ToBase64String([9, 9, 9])
                    && restored.CharacterUnitOf(Aboard)?.Carrier == A,
                "every character row and the body alone come back"
            );
            DurabilityAssert(
                restored.AccountingClock("", 0, null) is { Frame: 100 } clock
                    && clock.Epoch == clockEpoch
                    && JsonSerializer.Serialize(restored.AccountingSun(clockEpoch, 25, 75)) == sun,
                "the accounting clock and its sun history come back"
            );
            // The documented recovery imports the units first and then rebuilds the global saves and the voxel
            // catalog (POST /registry/rebuild) on the Gateway, which has no node yet.
            string rebuilt = Path.Combine(root, "rebuilt");
            Directory.CreateDirectory(rebuilt);
            DurabilityAssert(
                GatewayRegistry.ImportUnitCopies([rebuilt, copies]) == 0,
                "a second import for the catalog rebuild"
            );
            using (var catalog = new GatewayRegistry(rebuilt, Admission))
                DurabilityAssert(
                    catalog.RebuildCatalog(
                        new RebuildRequest(
                            null,
                            [new(3, 2, SaveKind.Periodic, 100, "g", 7, "wa/global-3-2.mps", "wa")]
                        )
                    )
                        is { GlobalSaves: 1 }
                        && catalog.UnitOwner(F) != null,
                    "the global saves come back into the registry the unit copies rebuilt"
                );
            restored.ExpireLeases();
            NodeRegistration authority = restored.RegisterNode(
                Join("wa", "wa", Guid.NewGuid()) with
                {
                    Role = NodeRole.WA,
                }
            );
            DurabilityAssert(
                restored.AccountingClock(
                    authority.Node,
                    authority.Epoch,
                    new AccountingClockSample(
                        "world",
                        clockEpoch,
                        200,
                        authority.AuthorityGeneration,
                        30000000,
                        100,
                        new() { [100] = 10000000 }
                    )
                )
                    is { Frame: 200 },
                "the World Authority's clock goes on in the rebuilt Registry"
            );
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    /// <summary>A registry backup taken from a running cluster and opened as a fresh cluster's registry brings every unit
    /// back: each row with its newest save, and the nodes of the fresh cluster take them over.</summary>
    private static void TestUnitSaveBackupRestore()
    {
        string root = Directory.CreateTempSubdirectory("gw-selftest-").FullName;
        TextWriter console = Console.Out;
        Console.SetOut(TextWriter.Null);
        try
        {
            string fresh = Path.Combine(root, "fresh");
            var saved = new Dictionary<long, string>();
            using (var bed = new UnitBed())
            {
                NodeRegistration one = bed.Nodes["one"],
                    two = bed.Nodes["two"];
                for (long unit = 9001; unit <= 9040; unit++)
                {
                    NodeRegistration owner = unit % 2 == 0 ? one : two;
                    bed.Registry.CreateUnit(unit, owner.Node);
                    DurabilityAssert(SaveOf(bed.Registry, unit, owner, unit), "save");
                    saved[unit] = bed.Registry.UnitSaveOf(unit)!.Sha256;
                }
                Directory.CreateDirectory(fresh);
                bed.Registry.CopyStore(Path.Combine(fresh, RegistryStore.FileName));
            }
            DateTimeOffset now = DateTimeOffset.UnixEpoch + TimeSpan.FromDays(1);
            using var restored = new GatewayRegistry(
                fresh,
                Admission,
                () => now,
                TimeSpan.FromSeconds(10)
            );
            foreach ((long unit, string sha) in saved)
                DurabilityAssert(
                    restored.UnitOwner(unit) != null
                        && restored.UnitSaveOf(unit) is { } save
                        && save.Sha256 == sha
                        && save.Stamp == unit,
                    $"unit {unit} is back with its save"
                );
            // The fresh cluster's nodes register anew: every unit goes to one of them.
            NodeRegistration a = Register(restored, "one", "ep-one", Guid.NewGuid());
            NodeRegistration b = Register(restored, "four", "ep-four", Guid.NewGuid());
            // Past the start-up hold: the backup's own nodes are silent, so their leases lapse.
            for (int i = 0; i < 40; i++)
            {
                now += TimeSpan.FromSeconds(5);
                restored.Heartbeat(a.Node, a.Epoch);
                restored.Heartbeat(b.Node, b.Epoch);
                restored.ExpireLeases();
            }
            UnitRow[] rows = restored.Units();
            DurabilityAssert(
                // The bed's own unit (never saved) comes back too.
                rows.Length
                    == saved.Count + 1
                    && rows.All(x =>
                        (x.Owner.Node == a.Node && x.Owner.Epoch == a.Epoch)
                        || (x.Owner.Node == b.Node && x.Owner.Epoch == b.Epoch)
                    ),
                "every restored unit is owned by a node of the fresh cluster: "
                    + string.Join(
                        ",",
                        rows.Select(x => x.Owner.Node + "/" + x.Owner.Epoch).Distinct()
                    )
                    + " nodes "
                    + string.Join(
                        ",",
                        restored
                            .Nodes()
                            .Select(x => x.Node + "/" + x.Epoch + "/" + x.State + "/" + x.Role)
                    )
            );
            Console.Error.WriteLine(
                $"unit-save-backup-restore: {saved.Count} of {saved.Count} units back with their saves, all owned again"
            );
        }
        finally
        {
            Console.SetOut(console);
            Directory.Delete(root, true);
        }
    }
}
