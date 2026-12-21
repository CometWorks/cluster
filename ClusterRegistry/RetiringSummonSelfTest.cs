using System.Net;
using System.Reflection;

namespace ClusterRegistry;

/// <summary>
/// SE-2943 (found by SE-2947): a remote use on a retiring node summoned the station a player stood on back to that
/// node every 30 s. The summons held the station there like a pin, so placement never granted it to the drain's
/// receiver, and the node closed with the player's body after the drain's patience. Now a summons to a retiring node
/// is refused, one made before the node began retiring counts as none, and the station goes to the receiver with the
/// player aboard.
/// </summary>
internal static partial class SelfTest
{
    private static void TestRetiringSummon()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("retiring-summon: " + what);
        }
        using var bed = new UnitBed();
        GatewayRegistry registry = bed.Registry;
        registry.SetHandoverConfig(new Dictionary<string, string?> { ["unit.placement"] = "true" });
        const long station = 9601;
        const ulong standing = 961;
        registry.CreateUnit(station, "two");
        bed.Beat(
            "two",
            new UnitReport(
                station,
                UnitReport.Sim,
                1,
                Place: new UnitPlace(5000, 0, 0, 50, true, AtRest: true, Static: true)
            )
        );
        // A player stands (not seated) on the station, on its node.
        registry.ReportCharacters(
            "two",
            bed.Nodes["two"].Epoch,
            [
                new CharacterUnitReport(
                    standing,
                    1,
                    5961,
                    station,
                    true,
                    false,
                    false,
                    bed.NowMs,
                    5000,
                    30,
                    0,
                    0,
                    false
                ),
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
        Type served = typeof(DirectGateway).GetNestedType("ServedNode", BindingFlags.NonPublic)!;
        Type pairType = typeof(ValueTuple<,>).MakeGenericType(served, typeof(PartitionReport));
        string[] nodes = ["one", "two", "three"];
        Array reports = Array.CreateInstance(pairType, nodes.Length);
        for (int i = 0; i < nodes.Length; i++)
            reports.SetValue(
                Activator.CreateInstance(
                    pairType,
                    Activator.CreateInstance(served, nodes[i], bed.Nodes[nodes[i]].Epoch, "", null),
                    new PartitionReport(3000, 1000, [], 0)
                ),
                i
            );
        MethodInfo placeUnits = typeof(DirectGateway).GetMethod("PlaceUnits", flags)!;
        var log = new StringWriter();
        Console.SetOut(log);
        try
        {
            // A remote use on "two" summons the station there while "two" serves: placement keeps it there.
            Check(
                gateway.SummonUnit(station, "two", "remote use") != null,
                "a summons to a serving node is taken"
            );
            placeUnits.Invoke(gateway, [reports]);
            Check(registry.UnitOwner(station)!.Grant == null, "the station stays on two");

            // "two" retires (a rotation); the summons made before still runs, and the node renews it.
            registry.BeginRetiring(["two"], "self-test rotation");
            Check(
                gateway.SummonUnit(station, "two", "remote use") == null,
                "a summons to a retiring node is refused"
            );
            placeUnits.Invoke(gateway, [reports]);
        }
        finally
        {
            Console.SetOut(TextWriter.Null);
        }
        string text = log.ToString();
        string? target = registry.UnitOwner(station)!.Grant?.Target.Node;
        Check(
            target is "one" or "three",
            $"the station goes to the drain's receiver with its player aboard, not {target ?? "nowhere"}:\n{text}"
        );
        Check(
            text.Contains("its player there is") && text.Contains("to the drain's receiver"),
            "placement names the drain's receiver:\n" + text
        );
        Check(
            text.Split('\n').Count(line => line.Contains("summoned to two")) == 1,
            "only the summons before the rotation names two:\n" + text
        );
    }
}
