using System.Net;
using System.Reflection;
using System.Text.Json;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

/// <summary>
/// SE-2945: the units=v1 admin reads over HTTP. A Gateway without its own registry gets the unit bed's (three nodes, unit
/// 7001 on "one"), so the rows, places and saves are the ones the self-test makes.
/// </summary>
internal static partial class SelfTest
{
    private static void TestAdminUnits()
    {
        using var bed = new UnitBed();
        GatewayRegistry registry = bed.Registry;
        // A second unit, offline, parked at a known sphere; a third with a pending flip.
        const long parked = 7002,
            flipping = 7003;
        registry.CreateUnit(parked, "two");
        registry.CreateUnit(flipping, "two");
        bed.Beat(
            "one",
            new UnitReport(
                TestUnit,
                UnitReport.Sim,
                1,
                Place: new UnitPlace(100, 0, 0, 50, true, Speed: 12, LoadUs: 345)
            )
        );
        registry.SaveUnit(
            TestUnit,
            "one",
            bed.Nodes["one"].Epoch,
            5,
            DateTime.UtcNow.Ticks,
            3,
            [1, 2, 3]
        );
        registry.GrantUnit(flipping, "three");
        long unload = registry.UnloadUnit(parked);
        bed.Beat("two", new UnitReport(parked, UnitReport.Sim, 1, Handled: 1));
        registry.SaveUnit(
            parked,
            "two",
            bed.Nodes["two"].Epoch,
            9,
            DateTime.UtcNow.Ticks,
            2,
            [4],
            sphere: [5000, 0, 0, 20]
        );
        bed.Beat(
            "two",
            new UnitReport(parked, UnitReport.Parked, 1, Offer: new UnitOffer(unload, 9))
        );
        AdminUnitsAssert(registry.UnitOwner(parked)!.Offline, "the parked unit went offline");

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
        typeof(DirectGateway).GetField("_registry", flags)!.SetValue(gateway, registry);
        gateway.PinUnit(TestUnit, "one");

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
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
        };
        using var http = new HttpClient();
        (int Status, T? Data) Get<T>(string path)
        {
            using var response = http.GetAsync(
                $"http://127.0.0.1:{control}/admin/v1" + path
            ).Result;
            string body = response.Content.ReadAsStringAsync().Result;
            return (
                (int)response.StatusCode,
                response.IsSuccessStatusCode
                    ? JsonSerializer.Deserialize<Admin.AdminEnvelope<T>>(body, json)!.Data
                    : default
            );
        }
        try
        {
            var (status, units) = Get<Admin.UnitSummary[]>("/units");
            AdminUnitsAssert(status == 200 && units!.Length == 3, "three units listed");
            var one = units!.Single(u => u.Unit == TestUnit);
            AdminUnitsAssert(
                one
                    is {
                        State: Admin.UnitState.Online,
                        Owner: "one",
                        Epoch: 1,
                        Aboard: true,
                        LoadUs: 345,
                        Speed: 12,
                        Pin: "one",
                        Lobby: false,
                        Place: { X: 100, Radius: 50 },
                        Save:
                        { Stamp: 5, Entities: 3, Node: "one", Parked: false, WrittenAt: not null },
                    },
                "the online unit shows its owner, place, load, pin and save"
            );
            AdminUnitsAssert(
                units.Single(u => u.Unit == parked)
                    is {
                        State: Admin.UnitState.Offline,
                        Owner: null,
                        Place: { X: 5000, Radius: 20 },
                        Save: { Stamp: 9, Parked: true },
                    },
                "the offline unit shows its parked sphere and final save"
            );
            AdminUnitsAssert(
                units.Single(u => u.Unit == flipping)
                    is { State: Admin.UnitState.Flipping, GrantTarget: "three", GrantEpoch: 2 },
                "the flipping unit names its grant"
            );
            AdminUnitsAssert(
                Get<Admin.UnitSummary[]>("/units?state=offline").Data!.Single().Unit == parked,
                "state= filters"
            );
            AdminUnitsAssert(
                Get<Admin.UnitSummary[]>("/units?node=three").Data!.Single().Unit == flipping,
                "node= keeps the units a node owns or is granted"
            );
            AdminUnitsAssert(Get<object>("/units?state=gone").Status == 400, "bad state is 400");

            var at = Get<Admin.UnitAtPosition>("/units/at?x=110&y=0&z=0").Data!;
            AdminUnitsAssert(
                at is { Covered: true, Unit: TestUnit, Node: "one", Distance: -40 },
                "a point inside the online unit's sphere"
            );
            at = Get<Admin.UnitAtPosition>("/units/at?x=5100&y=0&z=0").Data!;
            AdminUnitsAssert(
                at
                    is {
                        Covered: false,
                        Unit: parked,
                        State: Admin.UnitState.Offline,
                        Distance: 80
                    },
                "a point outside every sphere names the nearest, offline unit"
            );

            var details = Get<Admin.UnitDetails>("/units/" + TestUnit).Data!;
            AdminUnitsAssert(
                details is { NextEpoch: 2, Probing: false, SaveBytes: 3, OfflineProfiles: false }
                    && details.Summary.Unit == TestUnit
                    && details.SaveSha256 != null,
                "details show the owner row and the save"
            );
            AdminUnitsAssert(Get<object>("/units/424242").Status == 404, "an unknown unit is 404");

            var cluster = Get<Admin.ClusterStatus>("/status").Data!;
            AdminUnitsAssert(
                cluster.Counts.Units is { Total: 3, Online: 1, Flipping: 1, Offline: 1, Pinned: 1 },
                "status counts the units"
            );
            var (controlStatus, nodeControl) = Get<Admin.NodeControlView>("/node-control");
            AdminUnitsAssert(
                controlStatus == 200
                    && nodeControl!.Nodes.All(n =>
                        n.Units
                        == units.Count(u => u.State != Admin.UnitState.Offline && u.Owner == n.Node)
                    ),
                "node control counts each node's units: " + controlStatus
            );
            var capabilities = Get<Admin.AdminCapabilities>("/capabilities").Data!;
            AdminUnitsAssert(
                capabilities.Features.GetValueOrDefault("units") == "v1"
                    && capabilities.Operations.Contains("GET /admin/v1/units/{unit}"),
                "units=v1 is advertised"
            );

            // The lobby unit reads as pinned: placement holds it on the node that simulates it. A lobby-set needs a
            // node with a control endpoint to reserve on; the bed's nodes have none.
            gateway.PinUnit(TestUnit, null);
            var four = registry.RegisterNode(
                Join("four", "ep-four", Guid.NewGuid()) with
                {
                    ControlEndpoint = "http://localhost:1",
                }
            );
            registry.Heartbeat(four.Node, four.Epoch, []);
            var lobbySet = registry.BeginAdminOperation(
                "lobby-set",
                "units",
                "admin",
                "units",
                null,
                out _
            );
            registry.ReserveLobby(lobbySet, new(0, TestUnit, Position: new(100, 0, 0)));
            AdminUnitsAssert(
                registry.AcceptLobby(
                    registry.MarkLobbyDispatched(registry.PendingLobby!),
                    bed.Nodes["one"],
                    new LobbyNodeReply(
                        "ready",
                        TestUnit,
                        0,
                        0,
                        "Hall",
                        100,
                        0,
                        0,
                        null,
                        Static: true,
                        Unit: TestUnit,
                        UnitEpoch: 1,
                        MoveStamp: 1
                    )
                ),
                "the online unit becomes the lobby"
            );
            AdminUnitsAssert(
                Get<Admin.UnitSummary[]>("/units").Data!.Single(u => u.Unit == TestUnit)
                    is { Lobby: true, Pin: "one" },
                "the lobby unit shows its lobby pin"
            );
            AdminUnitsAssert(
                Get<Admin.ClusterStatus>("/status").Data!.Counts.Units is { Pinned: 1 },
                "status counts the lobby unit as pinned"
            );
            Console.WriteLine(
                "Admin units (SE-2945): list, filters, point lookup, details, counts passed."
            );
        }
        finally
        {
            listener.Stop();
            thread.Join(2000);
        }
    }

    private static void AdminUnitsAssert(bool value, string what)
    {
        if (!value)
            throw new InvalidOperationException("admin units: " + what);
    }
}
