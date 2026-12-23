using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace ClusterRegistry;

/// <summary>
/// SE-3026: the region tier and players on foot. A visitor of the home region is docked at a station of eu, so ship and
/// station are one unit with the visitor aboard, and the station's owner stands beside it. The tier took the station to
/// the home region, the owner hopped after it, and the tier sent the owner's body back alone at every dwell. With
/// <c>unit.regionOnFoot</c> false both come back.
/// </summary>
internal static partial class SelfTest
{
    private const long FootStation = 9851;
    private const ulong FootVisitor = 851,
        FootOwner = 852;

    private static void TestRegionOnFoot()
    {
        foreach (bool on in new[] { true, false })
        {
            // The station on the owner's node: it stays for the owner beside it.
            string log = RegionOnFoot(on, "two", ownerAt: 40, out string? to);
            RegionFootAssert(
                to == (on ? null : "one"),
                $"on {on}: the station with the visitor aboard and its owner beside it goes to {to}\n{log}"
            );
            // The station already on the visitor's node: the owner beside it stays with it.
            log = RegionOnFoot(on, "one", ownerAt: 40, out to);
            string sent = $"Character of client {FootOwner}: sending its body alone one -> two";
            string stays =
                $"Region move: client {FootOwner}'s body alone stays on one, not to eu: it is beside unit {FootStation}";
            RegionFootAssert(
                to == null
                    && log.Contains(sent, StringComparison.Ordinal) == !on
                    && log.Split(stays).Length == (on ? 2 : 1),
                $"on {on}: the owner's body beside a station that stays\n{log}"
            );
            // Controls, the same with the switch on and off. Nobody beside the station: the visitor takes it home.
            log = RegionOnFoot(on, "two", ownerAt: 400, out to);
            RegionFootAssert(to == "one", $"on {on}: the owner is 400 m away, to {to}\n{log}");
            // A body with no unit near goes home alone.
            log = RegionOnFoot(on, "one", ownerAt: 400, out to);
            RegionFootAssert(
                to == null && log.Contains(sent, StringComparison.Ordinal),
                $"on {on}: a body far from every unit goes to its region\n{log}"
            );
            // Two players of two regions aboard one ship: a tie, on either node.
            foreach (string node in new[] { "one", "two" })
            {
                log = RegionOnFoot(on, node, ownerAt: null, out to);
                RegionFootAssert(
                    to == null && !log.Contains("Region move", StringComparison.Ordinal),
                    $"on {on}: two players of two regions aboard stay on {node}, to {to}\n{log}"
                );
            }
        }

        // The figures of the rig: 0.19 and 0.31 from the blocks of the owner and of the visitor.
        var inputs = new RegionInputs(
            ["eu", "us"],
            client => client == FootOwner ? "eu" : "us",
            client => client == FootOwner ? "eu" : "us",
            "eu"
        );
        CostModel model = CostModel.Deployed() with { RegionConfirmSeconds = 0 };
        DirectGateway.UnitRegionMove[] Choose(params ulong[] beside) =>
            DirectGateway.ChooseUnitRegionMoves(
                [new(FootStation, FootStation, [FootVisitor], "eu-a")],
                inputs,
                node => node[..2],
                _ => [(FootOwner, 38), (FootVisitor, 62)],
                region => [region + "-a"],
                model,
                new RegionAffinityState(),
                DateTime.UtcNow,
                beside: _ => beside
            );
        RegionFootAssert(
            Choose() is [{ To: "us", Want: [> 0.18 and < 0.2, > 1.3 and < 1.32] }],
            "want eu 0.19/us 1.31 goes"
        );
        RegionFootAssert(Choose(FootOwner).Length == 0, "want eu 1.19/us 1.31 stays");
    }

    private static void RegionFootAssert(bool value, string what)
    {
        if (!value)
            throw new InvalidOperationException("region-on-foot: " + what);
    }

    /// <summary>Three passes of the region tier over 10 s, with the station of 10 m radius on <paramref name="node"/>.
    /// Node "one" is in the visitor's region, "two" in the owner's. The owner is on foot, <paramref name="ownerAt"/>
    /// meters from the station's center, or aboard (null). Returns the Gateway's log and the grant's target.</summary>
    private static string RegionOnFoot(bool on, string node, double? ownerAt, out string? to)
    {
        using var bed = new UnitBed();
        GatewayRegistry registry = bed.Registry;
        bed.Pass(TimeSpan.FromSeconds(10));
        registry.SetHandoverConfig(
            new Dictionary<string, string?> { ["unit.regionOnFoot"] = on ? null : "false" }
        );
        registry.CreateUnit(FootStation, node);
        bed.Beat(
            node,
            new UnitReport(
                FootStation,
                UnitReport.Sim,
                registry.UnitOwner(FootStation)!.Epoch,
                Place: new UnitPlace(0, 0, 0, 10, true, AtRest: true, Static: true)
            )
        );
        CharacterUnitReport Body(ulong client, long carrier, double x) =>
            new(
                client,
                (long)client,
                (long)client + 50000,
                carrier,
                true,
                false,
                false,
                bed.NowMs,
                x,
                0,
                0,
                0,
                false
            );
        registry.ReportCharacters(
            node,
            bed.Nodes[node].Epoch,
            [
                Body(FootVisitor, FootStation, 0),
                Body(FootOwner, ownerAt == null ? FootStation : 0, ownerAt ?? 0),
            ]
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
        typeof(DirectGateway).GetField("_registry", flags)!.SetValue(gateway, registry);
        gateway.TestNodeRegions = new() { ["one"] = GatewayOptions.HomeRegion, ["two"] = "eu" };
        Type sessionType = typeof(DirectGateway).GetNestedType("ClientSession", flags)!;
        object clients = typeof(DirectGateway).GetField("_clients", flags)!.GetValue(gateway)!;
        foreach (
            (ulong client, string region) in new[]
            {
                (FootVisitor, GatewayOptions.HomeRegion),
                (FootOwner, "eu"),
            }
        )
        {
            object session = Activator.CreateInstance(
                sessionType,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                [client, new IPEndPoint(IPAddress.Loopback, 1), null],
                null
            )!;
            sessionType
                .GetField("Client")!
                .SetValue(
                    session,
                    RuntimeHelpers.GetUninitializedObject(typeof(DirectClientChannel))
                );
            sessionType.GetField("IngressRegion")!.SetValue(session, region);
            sessionType.GetField("WorldReady")!.SetValue(session, true);
            clients.GetType().GetMethod("TryAdd")!.Invoke(clients, [client, session]);
        }
        Type served = typeof(DirectGateway).GetNestedType("ServedNode", BindingFlags.NonPublic)!;
        Type pairType = typeof(ValueTuple<,>).MakeGenericType(served, typeof(PartitionReport));
        string[] nodes = ["one", "two"];
        Array reports = Array.CreateInstance(pairType, nodes.Length);
        for (int i = 0; i < nodes.Length; i++)
            reports.SetValue(
                Activator.CreateInstance(
                    pairType,
                    Activator.CreateInstance(served, nodes[i], bed.Nodes[nodes[i]].Epoch, "", null),
                    new PartitionReport(3000, 1000, 0)
                ),
                i
            );
        MethodInfo regionPass = typeof(DirectGateway).GetMethod("UnitRegionPass", flags)!;
        CostModel model = CostModel.Deployed() with { RegionConfirmSeconds = 2 };
        var log = new StringWriter();
        DateTime start = DateTime.UtcNow;
        Console.SetOut(TextWriter.Synchronized(log));
        try
        {
            foreach (int at in new[] { 0, 5, 10 })
                regionPass.Invoke(gateway, [reports, model, start.AddSeconds(at)]);
            lock (log)
                return log.ToString();
        }
        finally
        {
            Console.SetOut(TextWriter.Null);
            to = registry.UnitOwner(FootStation)!.Grant?.Target.Node;
        }
    }
}
