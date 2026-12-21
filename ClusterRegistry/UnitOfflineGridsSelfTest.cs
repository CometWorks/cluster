using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClusterRegistry;

/// <summary>
/// SE-2945: the grids of offline units over HTTP with partitions off, where no offline partition exists and
/// <c>/registry/partitions/offline/grids</c> is always empty. The Entity List, its PCU tab and cycling and
/// <c>!grids list</c> read <c>/registry/units/offline/grids</c>: each grid names its unit, rows hold only for the save
/// they were read from, and a unit without rows is counted unknown and listed as missing for the nodes' backfill.
/// </summary>
internal static partial class SelfTest
{
    private static void TestUnitOfflineGrids()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("unit-offline-grids: " + what);
        }
        using var bed = new UnitBed();
        GatewayRegistry registry = bed.Registry;
        registry.SetHandoverConfig(
            new Dictionary<string, string?> { [GatewayRegistry.PartitionsEnabledKey] = "false" }
        );
        Check(!registry.PartitionsEnabled(), "partitions are off");
        const long parked = 7002;
        registry.CreateUnit(parked, "two");

        int control = FreeTcpPort();
        var options = new GatewayOptions(
            new(IPAddress.Loopback, FreeUdpPort()),
            new(IPAddress.Loopback, FreeUdpPort()),
            new(IPAddress.Loopback, control),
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
        FieldInfo field = typeof(DirectGateway).GetField("_registry", flags)!;
        field.SetValue(gateway, registry);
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
        string root = $"http://127.0.0.1:{control}";
        JsonNode Get(string path)
        {
            using var response = http.GetAsync(root + path).Result;
            string body = response.Content.ReadAsStringAsync().Result;
            Check(response.IsSuccessStatusCode, $"GET {path} answered {(int)response.StatusCode}");
            return JsonNode.Parse(body)!;
        }
        bool Post(long unit, long stamp, string grids)
        {
            using var response = http.PostAsync(
                root + "/registry/units/offline/grids",
                new StringContent(
                    $$"""{"unit":{{unit}},"stamp":{{stamp}},"grids":{{grids}}}""",
                    Encoding.UTF8,
                    "application/json"
                )
            ).Result;
            Check(response.IsSuccessStatusCode, "POST answered " + (int)response.StatusCode);
            return JsonNode.Parse(response.Content.ReadAsStringAsync().Result)![
                "set"
            ]!.GetValue<bool>();
        }
        long[] Units(JsonNode answer) =>
            [.. answer["grids"]!.AsArray().Select(row => row!["unit"]!.GetValue<long>())];
        long[] Ids(JsonNode answer) =>
            [.. answer["grids"]!.AsArray().Select(row => row!["grid"]!["id"]!.GetValue<long>())];

        // The node's rows (OfflineGridRows.Rows: anonymous objects), a station and a ship docked to it.
        const string rows =
            """[{"id":7001,"n":"Base","l":true,"s":true,"b":12,"x":1.5,"y":2,"z":3,"o":[1000],"m":2500.5},"""
            + """{"id":7010,"n":"Ship","l":false,"s":false,"b":3,"x":4,"y":5,"z":6,"o":[2000]}]""";
        try
        {
            // Online: its owner's node lists it, not the Gateway.
            Check(Post(TestUnit, 1, rows) == false, "rows of a save the Registry doesn't have");
            SaveTestUnit(bed, "one", 100);
            Check(Post(TestUnit, 100, rows), "the owner's rows of its park save");
            JsonNode answer = Get("/registry/units/offline/grids");
            Check(
                Units(answer).Length == 0 && answer["unknown"]!.GetValue<int>() == 0,
                "an online unit isn't listed"
            );

            // Parked: both offline, one with rows, one without.
            long unload = registry.UnloadUnit(TestUnit);
            bed.Beat("one", UnitReportOf(UnitReport.Sim, 1, handled: 1));
            bed.Beat("one", Offer(1, unload, 100));
            long unload2 = registry.UnloadUnit(parked);
            bed.Beat("two", new UnitReport(parked, UnitReport.Sim, 1, Handled: 1));
            registry.SaveUnit(parked, "two", bed.Nodes["two"].Epoch, 9, 9, 1, [4]);
            bed.Beat(
                "two",
                new UnitReport(parked, UnitReport.Parked, 1, Offer: new UnitOffer(unload2, 9))
            );
            Check(
                registry.UnitOwner(TestUnit)!.Offline && registry.UnitOwner(parked)!.Offline,
                "both units are offline"
            );
            Check(
                Get("/registry/partitions/offline/grids")["grids"]!.AsArray().Count == 0,
                "no offline partition grid with partitions off"
            );
            answer = Get("/registry/units/offline/grids");
            Check(
                Ids(answer) is [7001, 7010] && Units(answer) is [TestUnit, TestUnit],
                "the parked unit's grids, each naming its unit: " + answer.ToJsonString()
            );
            JsonNode station = answer["grids"]![0]!["grid"]!;
            Check(
                station["n"]!.GetValue<string>() == "Base"
                    && station["b"]!.GetValue<int>() == 12
                    && station["x"]!.GetValue<double>() == 1.5
                    && station["m"]!.GetValue<double>() == 2500.5
                    && station["o"]!.AsArray().Single()!.GetValue<long>() == 1000,
                "a row keeps what the node read: " + station.ToJsonString()
            );
            Check(answer["unknown"]!.GetValue<int>() == 1, "the unit without rows is unknown");
            Check(
                Ids(Get("/registry/units/offline/grids?owner=2000")) is [7010]
                    && Ids(Get("/registry/units/offline/grids?owner=3")).Length == 0,
                "owner= keeps a big owner's grids"
            );

            // The backfill: the unit without rows is missing, rows of an older save are refused.
            JsonNode missing = Get("/registry/units/offline/grids/missing?limit=5");
            Check(
                missing.AsArray() is [{ } only]
                    && only["unit"]!.GetValue<long>() == parked
                    && only["stamp"]!.GetValue<long>() == 9,
                "the unit without rows is missing: " + missing.ToJsonString()
            );
            Check(
                Get($"/registry/units/offline/grids/missing?after={parked}&limit=5").AsArray().Count
                    == 1,
                "after= walks round"
            );
            Check(
                !Post(
                    parked,
                    8,
                    """[{"id":7002,"n":"Old","l":true,"s":false,"b":1,"x":0,"y":0,"z":0,"o":[]}]"""
                ),
                "rows of an older save are refused"
            );
            Check(
                Post(
                    parked,
                    9,
                    """[{"id":7002,"n":"Rover","l":true,"s":false,"b":1,"x":0,"y":0,"z":0,"o":[]}]"""
                ),
                "a node's backfill sets them"
            );
            answer = Get("/registry/units/offline/grids");
            Check(
                Ids(answer) is [7001, 7010, 7002]
                    && answer["unknown"]!.GetValue<int>() == 0
                    && Get("/registry/units/offline/grids/missing").AsArray().Count == 0,
                "every offline unit's grids are known"
            );

            // A restart keeps them.
            bed.Reopen();
            registry = bed.Registry;
            field.SetValue(gateway, registry);
            Check(
                Ids(Get("/registry/units/offline/grids")) is [7001, 7010, 7002],
                "the rows outlast a restart"
            );

            // Loaded, the unit leaves the list; a newer save makes its rows stale.
            registry.LoadUnit(parked, "three");
            Check(
                Ids(Get("/registry/units/offline/grids")) is [7001, 7010],
                "a loaded unit isn't listed"
            );
            registry.UnloadUnit(parked);
            NodeRegistration three = bed.Nodes["three"];
            registry.Heartbeat(three.Node, three.Epoch, []);
            UnitRow row = registry.UnitOwner(parked)!;
            registry.UnitHeartbeat(
                three.Node,
                three.Epoch,
                [new UnitReport(parked, UnitReport.Sim, row.Epoch, Handled: row.Unload)]
            );
            registry.SaveUnit(parked, "three", three.Epoch, 20, 20, 1, [5]);
            registry.UnitHeartbeat(
                three.Node,
                three.Epoch,
                [
                    new UnitReport(
                        parked,
                        UnitReport.Parked,
                        row.Epoch,
                        Offer: new UnitOffer(row.Unload, 20)
                    ),
                ]
            );
            Check(registry.UnitOwner(parked)!.Offline, "parked again");
            answer = Get("/registry/units/offline/grids");
            Check(
                Ids(answer) is [7001, 7010] && answer["unknown"]!.GetValue<int>() == 1,
                "rows of an older save don't list: " + answer.ToJsonString()
            );
        }
        finally
        {
            listener.Stop();
        }
    }
}

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2945: <c>--convert-units apply</c> writes the grid list of every unit whose grids it knows, so a converted
    /// world lists its parked ships at once instead of after the nodes' backfill (one unit per node every 10 s, hours
    /// for a big world). It knows the grids of the offline partitions (their rows at the freeze) and those a format 1
    /// unit's list held; a unit with a grid it doesn't know gets none and stays missing for the backfill.
    /// </summary>
    private static void TestConvertedUnitGridLists()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("convert-unit-grid-lists: " + what);
        }
        string root = Directory.CreateTempSubdirectory("gw-selftest-").FullName;
        TextWriter console = Console.Out;
        try
        {
            Console.SetOut(TextWriter.Null);
            string registry = Path.Combine(root, "registry");
            string output = Path.Combine(root, "out");
            Directory.CreateDirectory(output);
            new GatewayRegistry(registry, Admission).Dispose();
            GatewayRegistry.WriteConvertSource(registry);
            File.WriteAllText(
                Path.Combine(output, "result.json"),
                """{"DryRun":false,"Format":2,"Problems":[],"Saves":[{"Id":"1:1:1","Partition":1,"Entities":3},{"Id":"2:1:1","Partition":2,"Entities":1}]}"""
            );
            string body = Convert.ToBase64String("body"u8.ToArray());
            File.WriteAllLines(
                Path.Combine(output, "units.jsonl"),
                [
                    // Both grids from the offline partition: listed.
                    $$"""{"Unit":101,"Partition":1,"Grids":[101,102],"Members":[101,102],"Entities":2,"Sphere":[0,0,0,50],"Body":"{{body}}"}""",
                    // One grid of the online partition 2, whose grids no row knows: left to the backfill.
                    $$"""{"Unit":103,"Partition":1,"Grids":[103,201],"Members":[103,201],"Entities":2,"Sphere":[900,0,0,50],"Body":"{{body}}"}""",
                    // The format 1 unit took loose ore: a newer save, its grid known from its list.
                    $$"""{"Unit":300,"Partition":0,"Replace":true,"Grids":[300],"Members":[300,9001],"Entities":2,"Sphere":[5000,0,0,50],"Body":"{{body}}"}""",
                ]
            );
            File.WriteAllText(Path.Combine(output, "characters.jsonl"), "");
            Check(GatewayRegistry.ConvertUnits(["apply", registry, output]) == 0, "apply succeeds");
            using var converted = new GatewayRegistry(registry, Admission);
            OfflineUnitGridsAnswer answer = converted.OfflineUnitGrids(null);
            string seen = System.Text.Json.JsonSerializer.Serialize(answer);
            Check(
                answer
                    .Grids.Select(row => (row.Unit, row.Grid.Id))
                    .SequenceEqual([(101, 101), (101, 102), (300, 300)]),
                "the units whose grids are known list them, each naming its unit: " + seen
            );
            Check(
                answer.Grids[0].Grid.Name == "Base"
                    && answer.Grids[0].Grid.Owners.SequenceEqual([1000L])
                    && answer.Grids[0].Grid.MassKg == 2500.5
                    && answer.Grids[2].Grid.Name == "Old",
                "a listed grid keeps the row it came from: " + seen
            );
            Check(answer.Unknown == 1, "only the unit with an unknown grid is unknown: " + seen);
            Check(
                converted.OfflineUnitGridsMissing(0, 10) is [{ Unit: 103 }],
                "and only it is missing for the backfill"
            );
        }
        finally
        {
            Console.SetOut(console);
            Directory.Delete(root, true);
        }
    }
}

internal sealed partial class GatewayRegistry
{
    /// <summary>Self-test: a stopped registry in unit format 1 for <c>--convert-units apply</c>. Partition 1 is offline,
    /// its row knows grids 101, 102 and 103; partition 2 was online at the clean stop. Unit 300 is a parked format 1
    /// unit whose list a node reported for its save.</summary>
    internal static void WriteConvertSource(string directory)
    {
        using var store = new RegistryStore(directory, typeof(RegistryState));
        RegistryState state = store.Load<RegistryState>();
        store.Attach(state);
        SaveRegistration Save(ulong partition) =>
            new(
                new SaveId(partition, 1, 1),
                "one",
                1,
                SaveKind.Periodic,
                10,
                "",
                0,
                ["one"],
                DateTimeOffset.UnixEpoch
            )
            {
                Entities = 1,
            };
        state.Saves["1:1:1"] = Save(1);
        state.Saves["2:1:1"] = Save(2);
        static OfflineGrid Grid(long id, string name, long owner) =>
            new(id, name, true, true, 4, id, 0, 0, [owner]);
        state.OfflinePartitions[1] = new OfflinePartition
        {
            Partition = 1,
            Save = new SaveId(1, 1, 1),
            Members = [101, 102, 103],
            Grids =
            [
                Grid(101, "Base", 1000) with
                {
                    MassKg = 2500.5,
                },
                Grid(102, "Ship", 2000),
                Grid(103, "Rover", 2000),
            ],
        };
        state.Units[300] = new UnitRow
        {
            Unit = 300,
            Owner = OfflineOwner,
            Previous = OfflineOwner,
            Epoch = 1,
            Next = 2,
            Offline = true,
        };
        state.UnitSaves[300] = new UnitSave
        {
            Unit = 300,
            Epoch = 1,
            Stamp = 5,
            Grids = 1,
            Body = "Ym9keQ==",
        };
        state.UnitGridRows[300] = new UnitGridRows
        {
            Unit = 300,
            Stamp = 5,
            Grids = [Grid(300, "Old", 3000)],
        };
        state.UnitFormat = 1;
        state.CleanShutdown = new ShutdownMarker(
            DateTimeOffset.UnixEpoch,
            [new SaveId(2, 1, 1)],
            []
        );
        store.Write(state);
    }
}
