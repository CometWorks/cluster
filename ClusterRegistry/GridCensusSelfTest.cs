using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// The grid census (GET /admin/v1/grids). The rows the node's own formatter writes (GridRowJson) bind, null while
    /// members are pending; the build takes an owned partition's rows only from its owner's fresh report and counts every
    /// other owned partition as unknown; and the route, against a fake node, polls with ?grids=1, answers 503 while off or
    /// before a round, filters, pages by cursor and refuses a bad filter. The bytes the formatter writes for 4,000 grids are
    /// printed.
    /// </summary>
    private static void TestGridCensus()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("grid-census: " + what);
        }
        static string Rows(params OfflineGrid[] grids)
        {
            var rows = new StringBuilder();
            foreach (OfflineGrid grid in grids)
                ClusterPlugin.GridRowJson.Append(
                    rows,
                    grid.Id,
                    grid.Name,
                    grid.Large,
                    grid.Static,
                    grid.Blocks,
                    grid.X,
                    grid.Y,
                    grid.Z,
                    grid.Owners
                );
            return rows.ToString();
        }
        // A node report's partitions; grids null = the field written as null, absent = no grids field at all.
        static string ReportJson(params (ulong Id, string? Grids, bool Absent)[] partitions) =>
            "{\"syncDistance\":3000,\"margin\":1000,\"evaluatedAt\":1,\"partitions\":["
            + string.Join(
                ",",
                partitions.Select(x =>
                    $"{{\"id\":{x.Id},\"memberCount\":1,\"anchored\":false,\"sphere\":{{\"x\":0,\"y\":0,\"z\":0,\"radius\":10}},\"maxMemberSpeed\":0,\"clients\":[]"
                    + (
                        x.Absent ? ""
                        : x.Grids == null ? ",\"grids\":null"
                        : $",\"grids\":[{x.Grids}]"
                    )
                    + "}"
                )
            )
            + "]}";

        OfflineGrid quoted = new(
            144115188075855873,
            "Large \"Grid\" 1234",
            true,
            false,
            500,
            -1234567.4,
            1234567.6,
            -1234567,
            [144115188075855873, 7]
        );
        PartitionReport parsed = JsonSerializer.Deserialize<PartitionReport>(
            ReportJson((7, Rows(quoted), false), (8, null, false), (9, null, true))
        )!;
        Check(
            parsed.Partitions[0].Grids
                is [
                    {
                        Id: 144115188075855873,
                        Name: "Large \"Grid\" 1234",
                        Large: true,
                        Static: false,
                        Blocks: 500,
                        X: -1234567,
                        Y: 1234568,
                        Owners: [144115188075855873, 7],
                        MassKg: null,
                    },
                ]
                && parsed.Partitions[1].Grids == null
                && parsed.Partitions[2].Grids == null,
            "the node's rows bind (64-bit ids, an escaped name, whole metres), pending and absent are null"
        );

        static PartitionReport Report(params (ulong Id, OfflineGrid[]? Grids)[] partitions) =>
            new(
                3000,
                1000,
                [
                    .. partitions.Select(x => new PartitionInfo(
                        x.Id,
                        x.Grids?.Length ?? 0,
                        false,
                        new PartitionSphere(0, 0, 0, 10),
                        0,
                        [],
                        Grids: x.Grids
                    )),
                ],
                0
            );
        OfflineGrid ship = new(1, "Ship", false, false, 10, 1, 2, 3, [2000]),
            base_ = new(2, "Base", true, true, 90, 4, 5, 6, [2000, 3000]),
            parked = new(3, "Parked", true, true, 50, 7, 8, 9, [3000], 1e5, 3, true, false, false),
            late = new(4, "Late", false, false, 1, 0, 0, 0, [2000]);
        DateTimeOffset frozen = DateTimeOffset.FromUnixTimeSeconds(1761000000);
        DateTime now = DateTime.UtcNow;
        GridCensusSnapshot built = DirectGateway.BuildGridCensus(
            new GridCensusTable(
                [
                    (7, "one", 1),
                    (8, "two", 1),
                    (10, "one", 1),
                    (11, "old", 1),
                    (12, "one", 1),
                    (13, "two", 2),
                ],
                [7, 14, 15],
                [new(9, frozen, ship with { X = -1 }), new(9, frozen, parked)]
            ),
            new Dictionary<string, NodeGridReport>
            {
                ["one"] = new(1, now.AddSeconds(-5), Report((7, [ship]), (10, null))),
                ["two"] = new(
                    1,
                    now,
                    Report((8, [base_]), (7, [ship with { X = 99 }]), (13, [late]))
                ),
                ["old"] = new(1, now.AddSeconds(-60), Report((11, [late]))),
            },
            now.AddSeconds(-30),
            now
        );
        Check(
            built.Grids
                is [{ Id: 1, Node: "one", Partition: 7, X: 1 }, { Id: 2, Node: "two" }, { Id: 3 }],
            "each grid once, ordered, an owned partition's rows from its owner only, online over offline"
        );
        Check(
            built.Grids[2]
                is { Node: null, Partition: 9, Offline: true, MassKg: 1e5, Functional: true }
                && built.Grids[2].OfflineAt == frozen,
            "an offline grid is marked, with its freeze and the facts the freeze recorded"
        );
        Check(
            built.Unknown.Order().SequenceEqual<ulong>([10, 11, 12, 13, 14, 15])
                && built.OldestReport == now.AddSeconds(-5),
            "unknown: pending, a stale report, not listed by its owner, another incarnation's report, the table's own unless owned and known"
        );

        string directory = Directory.CreateTempSubdirectory("grid-census-").FullName;
        TextWriter console = Console.Out;
        try
        {
            Console.SetOut(new StringWriter());
            int control = FreeTcpPort(),
                nodePort = FreeTcpPort();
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
            NodeRegistration one = registry.RegisterNode(
                Join("one", "ep-one", Guid.NewGuid()) with
                {
                    ControlEndpoint = $"http://127.0.0.1:{nodePort}",
                }
            );
            registry.Heartbeat(one.Node, one.Epoch, []);
            registry.ClaimPartition(7, one.Node, one.Epoch, 0);
            registry.ClaimPartition(8, one.Node, one.Epoch, 0);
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

            // Partition 20: saved, then released by its owner, so nobody owns it until a node recovers it.
            long released = registry.ClaimPartition(20, one.Node, one.Epoch, 0).Generation;
            registry.RegisterSave(
                new SaveId(20, released, 1),
                one.Node,
                one.Epoch,
                SaveKind.Periodic,
                1,
                "b",
                2,
                "one/20-1",
                "http://one/control"
            );
            registry.ReleasePartition(20, one.Node, one.Epoch, released);

            // The node: partition 7 with two grids, 8 with members still loading.
            int asked = 0;
            using var node = new HttpListener();
            node.Prefixes.Add($"http://127.0.0.1:{nodePort}/");
            node.Start();
            var nodeThread = new Thread(() =>
            {
                while (node.IsListening)
                {
                    HttpListenerContext c;
                    try
                    {
                        c = node.GetContext();
                    }
                    catch (Exception e) when (e is HttpListenerException or ObjectDisposedException)
                    {
                        break;
                    }
                    if (
                        c.Request.Url!.AbsolutePath == "/cluster/partitions"
                        && c.Request.QueryString["grids"] == "1"
                        && c.Request.QueryString["encoding"] == null
                    )
                        asked++;
                    byte[] body = Encoding.UTF8.GetBytes(
                        ReportJson((7, Rows(ship, base_), false), (8, null, false))
                    );
                    c.Response.ContentType = "application/json";
                    c.Response.OutputStream.Write(body);
                    c.Response.Close();
                }
            })
            {
                IsBackground = true,
            };
            nodeThread.Start();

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
            JsonElement Data(string path) => Get(path).Json.GetProperty("data");
            long[] Ids(string path) =>
                [
                    .. Data(path)
                        .GetProperty("grids")
                        .EnumerateArray()
                        .Select(x => x.GetProperty("id").GetInt64()),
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
                    "no round yet is 503, not an empty census"
                );
                (
                    (Task)
                        typeof(DirectGateway)
                            .GetMethod("PollGridCensus", flags)!
                            .Invoke(gateway, [10.0])!
                ).Wait();
                JsonElement all = Data("/grids");
                Check(
                    asked == 1
                        && Ids("/grids") is [1, 2, 3]
                        && all.GetProperty("unknown").GetInt32() == 2
                        && !all.TryGetProperty("nextCursor", out _),
                    "one ?grids=1 poll, plain from a node in the Gateway's region: the owner's grids and the offline one (known without its usage), the pending and the unowned partition unknown: "
                        + all
                );
                JsonElement first = all.GetProperty("grids")[0];
                Check(
                    first.GetProperty("node").GetString() == "one"
                        && !first.TryGetProperty("massKg", out _)
                        && !first.TryGetProperty("offlineAt", out _)
                        && all.GetProperty("grids")[2].GetProperty("offline").GetBoolean()
                        && all.GetProperty("grids")[2].TryGetProperty("offlineAt", out _),
                    "an online row leaves its nulls out, an offline one has its freeze"
                );
                Check(
                    Ids("/grids?owner=3000") is [2, 3] && Ids("/grids?owner=2000") is [1, 2],
                    "by a big owner"
                );
                Check(
                    Ids("/grids?partition=9") is [3]
                        && Data("/grids?partition=7").GetProperty("unknown").GetInt32() == 0
                        && Data("/grids?partition=8").GetProperty("unknown").GetInt32() == 1
                        && Data("/grids?partition=20").GetProperty("unknown").GetInt32() == 1,
                    "by partition, unknown only for that partition, and no stale offline row for a grid online elsewhere"
                );
                JsonElement page = Data("/grids?limit=2");
                Check(
                    Ids("/grids?limit=2") is [1, 2]
                        && page.GetProperty("nextCursor").GetInt64() == 2
                        && Ids("/grids?limit=2&cursor=2") is [3]
                        && !Data("/grids?limit=2&cursor=2").TryGetProperty("nextCursor", out _),
                    "pages by cursor"
                );
                Check(
                    Get("/grids?partition=x").Status == 400
                        && Get("/grids?owner=-1").Status == 400
                        && Get("/grids?limit=0").Status == 400,
                    "a bad filter is refused"
                );
                registry.SetHandoverConfig(
                    new Dictionary<string, string?> { ["census.gridsSeconds"] = "Infinity" }
                );
                Check(
                    Get("/grids").Status == 200,
                    "a census.gridsSeconds out of range is the default"
                );
                FieldInfo census = typeof(DirectGateway).GetField("_gridCensus", flags)!;
                var fresh = (GridCensusSnapshot)census.GetValue(gateway)!;
                census.SetValue(gateway, fresh with { BuiltAt = DateTime.UtcNow.AddMinutes(-1) });
                Check(Get("/grids").Status == 503, "a round past the staleness bound is 503");
                census.SetValue(gateway, fresh);
                registry.SetHandoverConfig(
                    new Dictionary<string, string?> { ["census.gridsSeconds"] = "0" }
                );
                Check(Get("/grids").Status == 503, "census.gridsSeconds 0 turns it off");
            }
            finally
            {
                listener.Stop();
                thread.Join(2000);
                node.Stop();
                nodeThread.Join(2000);
            }
        }
        finally
        {
            Console.SetOut(console);
            Directory.Delete(directory, true);
        }

        // What 4,000 grids cost in the census poll's answers, as the node's formatter writes them.
        var random = new Random(2443);
        OfflineGrid[] many =
        [
            .. Enumerable
                .Range(0, 4000)
                .Select(i => new OfflineGrid(
                    0x0100_0000_0000_0000 + i,
                    $"Large Grid {random.Next(10000)}",
                    i % 2 == 0,
                    i % 3 == 0,
                    random.Next(1, 5000),
                    random.NextDouble() * 4e6 - 2e6,
                    random.NextDouble() * 4e6 - 2e6,
                    random.NextDouble() * 4e6 - 2e6,
                    [0x0100_0000_0000_0000 + random.Next(1000)]
                )),
        ];
        int bytes = Encoding.UTF8.GetByteCount(Rows(many));
        Console.WriteLine(
            $"  grid-census: 4000 grids as the node writes them: {bytes / 1024.0:F0} KiB, {bytes / 4000.0:F0} B per grid"
        );
    }
}
