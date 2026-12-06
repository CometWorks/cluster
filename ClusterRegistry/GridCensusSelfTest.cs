using System.Net;
using System.Reflection;
using System.Text.Json;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// The grid census (GET /admin/v1/grids). The node's report rows bind (the exact JSON the node writes), the merge
    /// counts each grid once (online over offline, the first of two nodes reporting one), and the route answers 503 before
    /// a complete pass, counts a node that predates the census as unknown, filters by owner and partition after the merge,
    /// and refuses a bad filter. The report bytes per grid row are printed beside what a member already costs.
    /// </summary>
    private static void TestGridCensus()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("grid-census: " + what);
        }

        // The node's ReportJson row format (PartitionManager + OfflineGridRows.ReportJson).
        string row =
            "{\"id\":144115188075855873,\"n\":\"Large Grid 1234\",\"l\":true,\"s\":false,\"b\":500,\"x\":-1234567,\"y\":1234567,\"z\":-1234567,\"o\":[144115188075855873]}";
        PartitionReport parsed = JsonSerializer.Deserialize<PartitionReport>(
            "{\"syncDistance\":3000,\"margin\":1000,\"evaluatedAt\":1,\"partitions\":["
                + "{\"id\":7,\"memberCount\":1,\"anchored\":false,\"sphere\":{\"x\":0,\"y\":0,\"z\":0,\"radius\":10},\"maxMemberSpeed\":0,\"clients\":[],\"grids\":["
                + row
                + "]},"
                + "{\"id\":8,\"memberCount\":1,\"anchored\":false,\"sphere\":{\"x\":0,\"y\":0,\"z\":0,\"radius\":10},\"maxMemberSpeed\":0,\"clients\":[]}]}"
        )!;
        Check(
            parsed.Partitions[0].Grids
                is [
                    {
                        Id: 144115188075855873,
                        Name: "Large Grid 1234",
                        Large: true,
                        Static: false,
                        Blocks: 500,
                        X: -1234567,
                        Owners: [144115188075855873],
                        MassKg: null,
                    },
                ]
                && parsed.Partitions[1].Grids == null,
            "a report's grid row binds, the 64-bit ids exactly, and a node that predates the field"
        );

        static PartitionReport Report(ulong partition, params OfflineGrid[] grids) =>
            new(
                3000,
                1000,
                [
                    new PartitionInfo(
                        partition,
                        grids.Length,
                        false,
                        new PartitionSphere(0, 0, 0, 10),
                        0,
                        [],
                        Grids: grids
                    ),
                ],
                0
            );
        OfflineGrid ship = new(1, "Ship", false, false, 10, 1, 2, 3, [2000]),
            base_ = new(2, "Base", true, true, 90, 4, 5, 6, [2000, 3000]),
            parked = new(3, "Parked", true, true, 50, 7, 8, 9, [3000], 1e5, 3, true, false, false);
        DateTimeOffset frozen = DateTimeOffset.FromUnixTimeSeconds(1761000000);
        Admin.GridCensusRow[] merged = DirectGateway.MergeGridCensus(
            [("one", Report(7, ship)), ("two", Report(8, ship with { X = 99 }, base_))],
            [new(9, frozen, ship with { X = -1 }), new(9, frozen, parked)]
        );
        Check(merged.Length == 3, $"three grids, each once ({merged.Length} rows)");
        Check(
            merged.Single(x => x.Id == 1) is { Node: "one", Partition: 7, X: 1, Offline: false },
            "a grid two nodes and an offline row hold is the first node's online row"
        );
        Check(
            merged.Single(x => x.Id == 3)
                is { Node: null, Partition: 9, Offline: true, MassKg: 1e5, Functional: true }
                && merged.Single(x => x.Id == 3).OfflineAt == frozen,
            "an offline grid is marked, with its freeze and the facts the freeze recorded"
        );

        string directory = Directory.CreateTempSubdirectory("grid-census-").FullName;
        TextWriter console = Console.Out;
        try
        {
            Console.SetOut(new StringWriter());
            int control = FreeTcpPort();
            using var gateway = new DirectGateway(
                new GatewayOptions(
                    new(IPAddress.Loopback, FreeUdpPort()),
                    new(IPAddress.Loopback, FreeUdpPort()),
                    new(IPAddress.Loopback, control),
                    false,
                    null,
                    null,
                    null,
                    Path.Combine(directory, "registry"),
                    TimeSpan.FromMinutes(10),
                    Admission,
                    null,
                    []
                )
            );
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
            var registry = (GatewayRegistry)
                typeof(DirectGateway).GetField("_registry", flags)!.GetValue(gateway)!;
            NodeRegistration one = Register(registry, "one", "ep-one", Guid.NewGuid());
            registry.Heartbeat(one.Node, one.Epoch, []);
            long generation = registry.ClaimPartition(9, one.Node, one.Epoch, 0).Generation;
            registry.RegisterSave(
                new SaveId(9, generation, 1),
                one.Node,
                one.Epoch,
                SaveKind.Final,
                1,
                "b",
                2,
                "one/9-1",
                "http://one/control"
            );
            registry.TakeOffline(
                new OfflineRequest(
                    9,
                    one.Node,
                    one.Epoch,
                    generation,
                    1,
                    0,
                    0,
                    0,
                    10,
                    [],
                    [1, 3],
                    1,
                    "[]",
                    "[]"
                )
                {
                    Grids = [ship with { X = -1 }, parked],
                }
            );

            using var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{control}/");
            listener.Start();
            var dispatch = typeof(DirectGateway).GetMethod("HandleControl", flags)!;
            var thread = new Thread(() =>
            {
                while (listener.IsListening)
                {
                    HttpListenerContext c;
                    try
                    {
                        c = listener.GetContext();
                    }
                    catch (Exception e) when (e is HttpListenerException or ObjectDisposedException)
                    {
                        break;
                    }
                    dispatch.Invoke(gateway, [c]);
                }
            })
            {
                IsBackground = true,
            };
            thread.Start();
            using var http = new HttpClient();
            (int Status, JsonElement Json) Get(string path)
            {
                using var response = http.Send(
                    new HttpRequestMessage(
                        HttpMethod.Get,
                        $"http://127.0.0.1:{control}/admin/v1" + path
                    )
                );
                using var document = JsonDocument.Parse(response.Content.ReadAsStream());
                return ((int)response.StatusCode, document.RootElement.Clone());
            }
            long[] Ids(string path) =>
                [
                    .. Get(path)
                        .Json.GetProperty("data")
                        .GetProperty("grids")
                        .EnumerateArray()
                        .Select(x => x.GetProperty("id").GetInt64())
                        .Order(),
                ];
            try
            {
                Check(
                    Get("/capabilities")
                        .Json.GetProperty("data")
                        .GetProperty("features")
                        .GetProperty("gridCensus")
                        .GetString() == "v1",
                    "the capability is advertised"
                );
                var early = Get("/grids");
                Check(
                    early.Status == 503
                        && early.Json.GetProperty("error").GetProperty("code").GetString()
                            == "census_unavailable",
                    "no complete pass yet is 503, not an empty census"
                );
                typeof(DirectGateway)
                    .GetProperty("_lastPartitionReports", flags)!
                    .SetValue(
                        gateway,
                        (
                            DateTime.UtcNow,
                            new[]
                            {
                                ("one", Report(7, ship)),
                                ("two", Report(8, base_)),
                                ("old", parsed with { Partitions = [parsed.Partitions[1]] }),
                            }
                        )
                    );
                var all = Get("/grids");
                Check(
                    all.Status == 200
                        && all.Json.GetProperty("data").GetProperty("unknown").GetInt32() == 1
                        && Ids("/grids") is [1, 2, 3],
                    "online and offline grids, and an older node's partition unknown: " + all.Json
                );
                Check(
                    Ids("/grids?owner=3000") is [2, 3] && Ids("/grids?owner=2000") is [1, 2],
                    "by a big owner"
                );
                Check(
                    Ids("/grids?partition=9") is [3],
                    "by partition: the offline row's grid that is online elsewhere is not in it"
                );
                Check(
                    Get("/grids?partition=x").Status == 400 && Get("/grids?owner=-1").Status == 400,
                    "a bad filter is refused"
                );
            }
            finally
            {
                listener.Stop();
                thread.Join(2000);
            }
        }
        finally
        {
            Console.SetOut(console);
            Directory.Delete(directory, true);
        }

        // What a grid already costs in every report (its "members" row and its "memberSpheres" row), and what the row adds.
        int member =
            "{\"id\":144115188075855873,\"type\":\"MyCubeGrid\",\"name\":\"Large Grid 1234\",\"identityId\":0},".Length
            + "[-1234567.123456789,1234567.123456789,-1234567.123456789,25.98076211353316,0,0,0,0],".Length;
        Console.WriteLine(
            $"  grid-census: report +{row.Length + 1} B per grid, beside {member} B it already costs as a member"
        );
    }
}
