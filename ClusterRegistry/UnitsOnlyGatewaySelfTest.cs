using System.Collections;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace ClusterRegistry;

/// <summary>
/// SE-2943: what the Gateway reads from the unit loop on units. A real Gateway and Registry, two nodes whose
/// control routes a local listener answers, and one pass of the unit loop (UnitControlPass). Node "one" is in the home
/// region with nobody on it, node "two" in "eu" with a player who comes in through the home relay.
/// </summary>
internal static partial class SelfTest
{
    private sealed class UnitsOnlyGatewayBed : IDisposable
    {
        private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Instance;
        private readonly string m_directory = Directory
            .CreateTempSubdirectory("units-only-gateway-")
            .FullName;
        private readonly HttpListener m_listener = new();
        private readonly TextWriter m_console = Console.Out;
        public readonly DirectGateway Gateway;
        public readonly GatewayRegistry Registry;

        /// <summary>What node "one" and node "two" answer to GET /cluster/partitions: sim ratio and units' load.</summary>
        public readonly Dictionary<string, (double Ratio, double UnitsLoadUs)> Reports = new()
        {
            ["one"] = (0.99, 900_000),
            ["two"] = (1.0, 900_000),
        };

        /// <summary>What the nodes answer to a node route ("one/character-send?client=1"); null for 404.</summary>
        public Func<string, (int Status, string Body)?>? Answer;

        /// <summary>What the nodes answer to GET /cluster/keep-view; null: nothing at all, as one that stands still.</summary>
        public Func<(int Status, string Body)?> KeepView = () => (404, "{}");

        /// <summary>Runs before a node's answer to GET /cluster/partitions.</summary>
        public Action? Reporting;

        public UnitsOnlyGatewayBed(TimeSpan? lease = null)
        {
            Console.SetOut(TextWriter.Null);
            int control = FreeTcpPort();
            m_listener.Prefixes.Add($"http://127.0.0.1:{control}/");
            m_listener.Start();
            new Thread(Serve) { IsBackground = true, Name = "Units-Only-Gateway-Nodes" }.Start();
            var options = new GatewayOptions(
                new(IPAddress.Loopback, FreeUdpPort()),
                new(IPAddress.Loopback, FreeUdpPort()),
                null,
                false,
                null,
                null,
                null,
                Path.Combine(m_directory, "registry"),
                lease ?? TimeSpan.FromMinutes(10),
                Admission,
                null,
                []
            );
            Gateway = new DirectGateway(options);
            Gateway.TestNodeRegions = new() { ["one"] = GatewayOptions.HomeRegion, ["two"] = "eu" };
            Registry = (GatewayRegistry)Field("_registry")!;
            int port = 28480;
            foreach (string name in new[] { "one", "two" })
            {
                NodeRegistration node = Registry.RegisterNode(
                    Join(name, $"127.0.0.1:{port++}", Guid.NewGuid()) with
                    {
                        ControlEndpoint = $"http://127.0.0.1:{control}/{name}",
                    }
                );
                Registry.Heartbeat(node.Node, node.Epoch, serving: true);
            }
            NodeRegistration two = Registry.Nodes().Single(x => x.Node == "two");
            // A player on "two" whose body stands alone there, connected through the home relay.
            Registry.ReportCharacters(
                two.Node,
                two.Epoch,
                [new CharacterUnitReport(501, 1, 5001, 0, true, false, false, 1, 0, 0, 0, 0, false)]
            );
            Type sessionType = typeof(DirectGateway).GetNestedType("ClientSession", Flags)!;
            object session = Activator.CreateInstance(
                sessionType,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                [501UL, IPEndPoint.Parse(two.Endpoint), null],
                null
            )!;
            object clients = Field("_clients")!;
            clients.GetType().GetMethod("TryAdd")!.Invoke(clients, [501UL, session]);
            // No scale-in pass, and a pause the unit region tier reports.
            typeof(DirectGateway).GetField("_automaticSuspended", Flags)!.SetValue(Gateway, true);
        }

        public object? Field(string name) =>
            typeof(DirectGateway).GetField(name, Flags)!.GetValue(Gateway);

        public object? Call(string method, params object[] args) =>
            typeof(DirectGateway).GetMethod(method, Flags)!.Invoke(Gateway, args);

        /// <summary>Both nodes in one region, so each is the other's drain receiver.</summary>
        public void OneRegion() =>
            Gateway.TestNodeRegions = new()
            {
                ["one"] = GatewayOptions.HomeRegion,
                ["two"] = GatewayOptions.HomeRegion,
            };

        /// <summary>The pass's report of <paramref name="name"/>, serving without a partition: (ServedNode,
        /// PartitionReport)[], both private to the Gateway.</summary>
        public Array Served(string name)
        {
            Type tuple = typeof(DirectGateway)
                .GetMethod("ScaleInPass", Flags)!
                .GetParameters()[0]
                .ParameterType.GetElementType()!;
            object node = RuntimeHelpers.GetUninitializedObject(tuple.GetGenericArguments()[0]);
            node.GetType().GetField("<Node>k__BackingField", Flags)!.SetValue(node, name);
            object report = RuntimeHelpers.GetUninitializedObject(tuple.GetGenericArguments()[1]);
            Array reports = Array.CreateInstance(tuple, 1);
            reports.SetValue(Activator.CreateInstance(tuple, node, report), 0);
            return reports;
        }

        /// <summary>One pass of the unit loop.</summary>
        public void Pass() => Call("UnitControlPass", DateTime.UtcNow);

        private void Serve()
        {
            while (m_listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = m_listener.GetContext();
                }
                catch (Exception e) when (e is HttpListenerException or ObjectDisposedException)
                {
                    return;
                }
                try
                {
                    Respond(context);
                }
                // The Gateway no longer waits for the answer, or the test is over.
                catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { }
            }
        }

        private void Respond(HttpListenerContext context)
        {
            string[] path = context.Request.Url!.AbsolutePath.Trim('/').Split('/');
            if (path is [_, "cluster", "partitions"])
                Reporting?.Invoke();
            string json =
                path is [var node, "cluster", "partitions"]
                && Reports.TryGetValue(node, out var report)
                    ? JsonSerializer.Serialize(
                        new
                        {
                            syncDistance = 3000.0,
                            margin = 100.0,
                            partitions = Array.Empty<object>(),
                            evaluatedAt = 0.0,
                            simulationRatio = report.Ratio,
                            simLoadSupported = true,
                            unitsLoadUs = report.UnitsLoadUs,
                        }
                    )
                    : "{}";
            context.Response.StatusCode = json == "{}" ? 404 : 200;
            // A question that changes nothing, asked beside the calls the tests count.
            if (path is [_, "cluster", "keep-view"])
            {
                if (KeepView() is not { } keeps)
                    return;
                (context.Response.StatusCode, json) = keeps;
            }
            else if (
                path is [var asked, "cluster", var route]
                && Answer?.Invoke($"{asked}/{route}{context.Request.Url.Query}") is { } answer
            )
                (context.Response.StatusCode, json) = answer;
            byte[] body = Encoding.UTF8.GetBytes(json);
            context.Response.OutputStream.Write(body);
            context.Response.Close();
        }

        public void Dispose()
        {
            m_listener.Close();
            Gateway.Dispose();
            Console.SetOut(m_console);
            try
            {
                Directory.Delete(m_directory, true);
            }
            catch (IOException) { }
        }
    }

    private static void UnitsOnlyAssert(bool value, string what)
    {
        if (!value)
            throw new InvalidOperationException("units-only gateway: " + what);
    }

    /// <summary>SE-2946 found the managed roll's sim speed gate waiting for a balancer pass that never runs on units
    /// ("no fresh partition reports"), so a roll stopped after its first step. The gate the Gateway wires into the
    /// Registry reads the unit loop's pass; a node no client is connected to and that holds no unit ticks at dormant.hz
    /// and is left out.</summary>
    private static void TestRollGateUnits()
    {
        using var bed = new UnitsOnlyGatewayBed();
        UnitsOnlyAssert(bed.Registry.SimulationRatios!() == null, "no ratios before a pass");
        bed.Pass();
        IReadOnlyDictionary<string, double>? ratios = bed.Registry.SimulationRatios!();
        UnitsOnlyAssert(
            ratios != null && ratios.Count == 2 && ratios["one"] == 0.99 && ratios["two"] == 1.0,
            "the gate reads the unit loop's sim ratios"
        );
        IReadOnlySet<string>? dormant = bed.Registry.DormantNodes!();
        UnitsOnlyAssert(
            dormant != null && dormant.SetEquals(["one"]),
            $"the node nobody plays on is dormant, not [{string.Join(",", dormant ?? new HashSet<string>())}]"
        );
        // SE-2946: a node that simulates a unit never ticks at dormant.hz, players or not.
        bed.Registry.CreateUnit(9101, "one");
        dormant = bed.Registry.DormantNodes!();
        UnitsOnlyAssert(
            dormant != null && dormant.Count == 0,
            $"a node that owns a unit and has no client is not dormant, not [{string.Join(",", dormant ?? new HashSet<string>())}]"
        );
    }

    /// <summary>The scale-in capacity warning summed the partitions' loads only, none with partitions off: a decrease
    /// onto too few nodes went without a warning. It reads the units' load from the unit loop's pass.</summary>
    private static void TestCapacityWarningUnits()
    {
        using var bed = new UnitsOnlyGatewayBed();
        bed.Pass();
        string? warning = (string?)bed.Call("CapacityWarningFor", 2);
        UnitsOnlyAssert(
            warning != null && warning.Contains("0.90 game threads", StringComparison.Ordinal),
            "1.8 game threads of units on two nodes warn: " + warning
        );
        UnitsOnlyAssert(
            bed.Call("CapacityWarningFor", 3) == null,
            "on three nodes they fit under the 0.7 share"
        );
    }

    /// <summary>GET /admin/v1/regions read crossRegionPlayers and crossRegionPairs from the partition pass and
    /// balancingPaused from the balancer, all empty with partitions off. They come from the character rows and the unit
    /// region tier's pause.</summary>
    private static void TestRegionsUnits()
    {
        using var bed = new UnitsOnlyGatewayBed();
        bed.Pass();
        using JsonDocument status = JsonDocument.Parse(
            JsonSerializer.Serialize(bed.Call("RegionsStatus"))
        );
        JsonElement root = status.RootElement;
        int Cross(string region) =>
            root.GetProperty("regions")
                .EnumerateArray()
                .Where(x => x.GetProperty("name").GetString() == region)
                .Select(x => x.GetProperty("crossRegionPlayers").GetInt32())
                .SingleOrDefault();
        UnitsOnlyAssert(
            Cross(GatewayOptions.HomeRegion) == 1,
            "the home player on an eu node plays across regions"
        );
        JsonElement pairs = root.GetProperty("crossRegionPairs");
        UnitsOnlyAssert(
            pairs.ValueKind == JsonValueKind.Object
                && pairs.GetProperty($"{GatewayOptions.HomeRegion}->eu").GetInt32() == 1,
            "its pair is counted: " + pairs
        );
        // The new nodes' rotation window, or the suspended automatic moves: whichever the tier names.
        string? paused = root.GetProperty("balancingPaused").GetString();
        UnitsOnlyAssert(
            paused != null && paused == (string?)bed.Field("_unitPauseText"),
            "the unit region tier's pause is shown: " + paused
        );
    }

    /// <summary>SE-3231: a spare activated for a retiring node while a pass collects the reports is in none of them. That
    /// pass gave the node's first units to another node. The next one gives them to the spare.</summary>
    private static void TestActivatedDuringPass()
    {
        using var bed = new UnitsOnlyGatewayBed();
        bed.OneRegion();
        GatewayRegistry registry = bed.Registry;
        NodeRegistration two = registry.Nodes().Single(x => x.Node == "two");
        registry.SetNodeSpare("spare", true);
        NodeRegistration spare = registry.RegisterNode(
            Join("spare", "127.0.0.1:28490", Guid.NewGuid()) with
            {
                ControlEndpoint = two.ControlEndpoint!.Replace("/two", "/spare"),
            }
        );
        registry.Heartbeat(spare.Node, spare.Epoch, serving: true);
        bed.Reports["spare"] = (1.0, 0);
        registry.CreateUnit(9101, "one");
        registry.UnitHeartbeat(
            "one",
            registry.Nodes().Single(x => x.Node == "one").Epoch,
            [new UnitReport(9101, UnitReport.Sim, 1, Place: new UnitPlace(90000, 0, 0, 50, false))]
        );
        bed.Reporting = () =>
        {
            bed.Reporting = null;
            registry.SetNodeSpare("spare", false);
            registry.BeginRetiring(["one"], "rotation");
        };
        string? Granted() => registry.Units().Single(x => x.Unit == 9101).Grant?.Target.Node;
        bed.Pass();
        UnitsOnlyAssert(Granted() == null, "the pass that missed the spare gives no unit away");
        bed.Pass();
        UnitsOnlyAssert(Granted() == "spare", $"the spare gets the unit, not '{Granted()}'");
    }
}
