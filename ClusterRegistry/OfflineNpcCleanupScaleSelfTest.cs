using System.Diagnostics;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2130: what the cleanup costs under the Registry's lock. Prints the times. OFFLINE_NPC_SCALE_UNITS=8000 (3,800 of
    /// them encounters) is a big world; it takes minutes to fill, so the default is 800. The checks are only about the results, since a time limit would fail on a busy test host.
    /// </summary>
    private static void TestOfflineNpcCleanupScale()
    {
        // The audit reads the whole store back after each write, which is neither quick nor what the Gateway does.
        bool verify = GatewayRegistry.VerifyStoreAfterWrite;
        GatewayRegistry.VerifyStoreAfterWrite = false;
        try
        {
            TimeOfflineNpcCleanup();
        }
        finally
        {
            GatewayRegistry.VerifyStoreAfterWrite = verify;
        }
    }

    private static void TimeOfflineNpcCleanup()
    {
        int units = int.TryParse(
                Environment.GetEnvironmentVariable("OFFLINE_NPC_SCALE_UNITS"),
                out int wanted
            )
                ? wanted
                : 800,
            encounters = units * 19 / 40;
        int limit = encounters / 4;
        TextWriter console = Console.Out;
        using var bed = new UnitBed();
        var random = new Random(11);
        NodeRegistration node = bed.Nodes["one"];
        byte[] save = new byte[12_000];
        random.NextBytes(save);
        string antenna =
            "{\"EntityId\":144115188075855873,\"Owner\":144115188075855874,\"Name\":\"Freighter Beacon 12\","
            + "\"X\":123456.789,\"Y\":-98765.4321,\"Z\":45678.9012,\"Radius\":5000,\"Broadcasting\":true,"
            + "\"Receiving\":true,\"Attached\":[144115188075855875,144115188075855876]}";
        for (int i = 0; i < units; i++)
        {
            long unit = 10_000 + i;
            bool npc = i < encounters;
            // A third around one planet, the rest over the world.
            double span = i % 3 == 0 ? 60_000 : 1_000_000;
            double x = (random.NextDouble() - 0.5) * span,
                y = (random.NextDouble() - 0.5) * span,
                z = (random.NextDouble() - 0.5) * span;
            int grids = 1 + i % 3;
            bed.Registry.CreateUnit(unit, "one");
            bed.Registry.ReportUnitLedger(
                "one",
                new UnitLedgerReport(
                    unit,
                    "[{\"Builder\":144115188075855873,\"Blocks\":321,\"Pcu\":12345}]",
                    "[]",
                    "[" + string.Join(",", Enumerable.Repeat(antenna, i % 10 == 0 ? 10 : 2)) + "]",
                    [.. Enumerable.Range(0, grids).Select(g => new[] { x + 40 * g, y, z, 30 })],
                    npc
                        ?
                        [
                            .. Enumerable
                                .Range(0, grids)
                                .Select(g => new NpcGrid(
                                    unit * 10 + g,
                                    x + 40 * g,
                                    y,
                                    z,
                                    0,
                                    "npc",
                                    Spawn: i % 2 == 0
                                        ? $"{100_000L * i}:{i}:Group{i % 40}"
                                        : "emptied"
                                )),
                        ]
                        : []
                )
            );
            UnitRow row = bed.Registry.UnitOwner(unit)!;
            bed.Registry.UnloadUnit(unit);
            long unload = bed.Registry.UnitOwner(unit)!.Unload;
            long stamp = 100 + i;
            double[][] boxes =
            [
                .. Enumerable
                    .Range(0, grids)
                    .Select(g =>
                        new[] { x + 40 * g - 20, y - 20, z - 20, x + 40 * g + 20, y + 20, z + 20 }
                    ),
            ];
            bed.Registry.SaveUnit(
                unit,
                "one",
                node.Epoch,
                stamp,
                DateTime.UtcNow.Ticks,
                grids,
                save,
                sphere: [x, y, z, 100],
                rest: new UnitRestFacts(
                    [x - 20, y - 20, z - 20, x + 40 * (grids - 1) + 20, y + 20, z + 20],
                    true,
                    false,
                    boxes
                )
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
            bed.Registry.UnitHeartbeat(
                "one",
                node.Epoch,
                [new UnitReport(unit, "ghost", 0, Handled: bed.Registry.UnitOwner(unit)!.Epoch)]
            );
            bed.Registry.SetUnitGrids(
                new UnitGridsRequest(
                    unit,
                    stamp,
                    [],
                    [],
                    new UnitKeep([], []),
                    npc ? new UnitNpcFacts("", [], "PIRT") : null
                )
            );
        }
        bed.Registry.KeepNpcGrids(
            new("contracts", [.. Enumerable.Range(0, 50).Select(i => 5L + i)])
        );
        bed.Registry.Flush();

        OfflineNpcCleanup last = null!;
        void Time(string what, int at, bool remove, int max = 10, int passes = 30)
        {
            var pass = new List<double>();
            var flush = new List<double>();
            for (int i = 0; i < passes; i++)
            {
                long began = Stopwatch.GetTimestamp();
                last = bed.Registry.CleanOfflineNpc(at, max, remove, 1, _ => false, random);
                pass.Add(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
                began = Stopwatch.GetTimestamp();
                bed.Registry.Flush();
                flush.Add(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
            }
            double first = pass[0];
            pass.Sort();
            flush.Sort();
            console.WriteLine(
                $"offline-npc-cleanup-scale: {what}: first pass {first:0.0} ms, median {pass[passes / 2]:0.0} ms, max {pass[^1]:0.0} ms; "
                    + $"flush median {flush[passes / 2]:0.0} ms, max {flush[^1]:0.0} ms; "
                    + $"{last.Units} encounter units, {last.Removal.Units} picked"
            );
        }
        Time("below the limit", encounters + 1, remove: true);
        if (last.Units != encounters || last.Removal.Units != 0)
            throw new InvalidOperationException("offline-npc-cleanup-scale: below the limit");
        Time("above the limit, 10 units a pass", limit, remove: true);
        if (units >= 8000 && (last.Units != encounters - 290 || last.Removal.Units != 10))
            throw new InvalidOperationException(
                $"offline-npc-cleanup-scale: {last.Units} units, {last.Removal.Units} picked"
            );
        Time("dry run", limit, remove: false);
    }
}
