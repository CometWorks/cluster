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
