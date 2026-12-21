using System.Net;
using System.Reflection;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2941: the NPC census with partitions off. The census came from partition reports and offline partitions only,
    /// so a world on units answered 503 and the nodes' mod-mes slots answered -1 (no spawns) and the bot ship cleanup
    /// never saw a backup time. Now the owner's unit ledger carries the unit's NPC rows and encounters: an online unit
    /// counts as online, an offline one as offline with its rows as they were at the unload, across a reopen.
    /// </summary>
    private static void TestUnitNpcCensus()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("unit-npc-census: " + what);
        }
        using var bed = new UnitBed();
        bed.Registry.SetHandoverConfig(
            new Dictionary<string, string?> { [GatewayRegistry.PartitionsEnabledKey] = "false" }
        );
        var options = new GatewayOptions(
            new(IPAddress.Loopback, FreeUdpPort()),
            new(IPAddress.Loopback, FreeUdpPort()),
            new(IPAddress.Loopback, FreeTcpPort()),
            false,
            null,
            null,
            null,
            null,
            TimeSpan.FromMinutes(10),
            Admission,
            null,
            []
        );
        using var gateway = new DirectGateway(options);
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        typeof(DirectGateway).GetField("_registry", flags)!.SetValue(gateway, bed.Registry);
        MethodInfo now = typeof(DirectGateway).GetMethod("NpcCensusNow", flags)!;
        NpcCensus? Census() => (NpcCensus?)now.Invoke(gateway, null);

        Check(
            Census() is { Online: 0, Offline: 0, Grids: [], BackupAt: null },
            "a world on units has a census before any unit reports NPC grids"
        );
        typeof(DirectGateway).GetField("_lastBackupAt", flags)!.SetValue(gateway, 1_700_000_000L);
        Check(
            Census()?.BackupAt == 1_700_000_000L,
            "the census carries the backup time the bot ship cleanup runs on"
        );

        // The body the node writes (OfflineUnitService.Report, NpcCensusService.Rows, EncounterDirectorService.DeadlinesIn).
        UnitLedgerReport[] bound = System.Text.Json.JsonSerializer.Deserialize<UnitLedgerReport[]>(
            """
            [{"unit":7001,"usage":"[]","safeZones":"[]","antennas":"[]","spheres":[[1,2,3,4]],
              "npc":[{"id":144115188075855873,"x":100,"y":-200,"z":300,"u":40,"k":"npc","c":null,"d":false,"e":0},
                     {"id":5,"x":1,"y":2,"z":3,"u":4,"k":"unowned","c":12,"d":true,"e":1700000500}],
              "encounters":{"77":1700000900}}]
            """,
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true }
        )!;
        Check(
            bound
                is [
                    {
                        Npc: [
                            {
                                Id: 144115188075855873,
                                UnvisitedSeconds: 40,
                                Kind: "npc",
                                CloseSeconds: null
                            },
                            { Id: 5, Drop: true, Expires: 1_700_000_500, CloseSeconds: 12 },
                        ],
                    },
                ]
                && bound[0].Encounters![77] == 1_700_000_900,
            "the node's ledger body binds, NPC rows and encounters"
        );

        var report = new UnitLedgerReport(
            TestUnit,
            "[]",
            "[]",
            "[]",
            [
                [100, 0, 0, 30],
            ],
            [
                new NpcGrid(900, 100, -200, 300, 40, "npc", CloseSeconds: 12),
                new NpcGrid(901, 1, 2, 3, 7, "unowned", Drop: true, Expires: 1_700_000_500),
            ],
            new Dictionary<long, long> { [77] = 1_700_000_900 }
        );
        Check(bed.Registry.ReportUnitLedger("one", report), "the owner reports its NPC rows");
        Check(!bed.Registry.ReportUnitLedger("one", report), "the same NPC rows change nothing");
        Check(
            bed.Registry.ReportUnitLedger(
                "one",
                report with
                {
                    Npc = [report.Npc![0] with { UnvisitedSeconds = 45 }, report.Npc[1]],
                }
            ),
            "a new unvisited count is a change"
        );
        NpcCensus online = Census()!;
        Check(
            online
                is {
                    Online: 1,
                    Offline: 0,
                    Grids: [
                        { Id: 900, UnvisitedSeconds: 45, CloseSeconds: 12, Offline: false },
                        { Id: 901, Drop: true, Expires: 1_700_000_500, Offline: false },
                    ],
                }
                && online.Encounters is { Count: 1 } encounters
                && encounters[77] == 1_700_000_900,
            "an online unit's NPC grids and encounters count as online"
        );

        bed.Reopen();
        typeof(DirectGateway).GetField("_registry", flags)!.SetValue(gateway, bed.Registry);
        bed.Registry.UnloadUnit(TestUnit);
        bed.Beat("one", UnitReportOf(UnitReport.Sim, 1, handled: 1));
        SaveTestUnit(bed, "one", 100);
        bed.Beat("one", Offer(1, 1, 100));
        Check(bed.Row.Offline, "the unit is offline");
        Check(
            Census()
                is {
                    Online: 0,
                    Offline: 1,
                    Grids: [
                        { Id: 900, UnvisitedSeconds: 45, Offline: true },
                        { Id: 901, Expires: 1_700_000_500, Offline: true },
                    ],
                    Encounters.Count: 1,
                },
            "an offline unit's NPC grids count as offline, as they were at the unload, across a reopen"
        );
        Check(
            !bed.Registry.ReportUnitLedger("one", report),
            "nobody reports NPC rows for an offline unit"
        );
    }

    /// <summary>
    /// SE-2941: with partitions off the Gateway runs no partition report pass, so the voxel reset occupancy answered
    /// "no complete partition report pass yet" (no reset ever ran) and partitionAt answered nothing. Now an empty pass
    /// stands in for it and the units fill the occupancy.
    /// </summary>
    private static void TestUnitsOnlyOccupancy()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("units-only-occupancy: " + what);
        }
        using var bed = new UnitBed();
        bed.Registry.SetHandoverConfig(
            new Dictionary<string, string?> { [GatewayRegistry.PartitionsEnabledKey] = "false" }
        );
        bed.Beat(
            "one",
            new UnitReport(TestUnit, UnitReport.Sim, 1, Place: new UnitPlace(5000, 0, 0, 40, false))
        );
        var options = new GatewayOptions(
            new(IPAddress.Loopback, FreeUdpPort()),
            new(IPAddress.Loopback, FreeUdpPort()),
            new(IPAddress.Loopback, FreeTcpPort()),
            false,
            null,
            null,
            null,
            null,
            TimeSpan.FromMinutes(10),
            Admission,
            null,
            []
        );
        using var gateway = new DirectGateway(options);
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        typeof(DirectGateway).GetField("_registry", flags)!.SetValue(gateway, bed.Registry);
        var occupancy = (VoxelResetOccupancy)
            typeof(DirectGateway)
                .GetMethod("VoxelResetOccupancyNow", flags)!
                .Invoke(gateway, null)!;
        Check(
            occupancy.Complete && occupancy.Spheres.Any(x => x[0] == 5000),
            "the occupancy is complete with partitions off and holds the unit: " + occupancy.Reason
        );
        Check(
            gateway.PartitionAtNow(5000, 0, 0) is { Node: "one", Partition: null },
            "partitionAt answers with the unit's node with partitions off"
        );
    }
}
