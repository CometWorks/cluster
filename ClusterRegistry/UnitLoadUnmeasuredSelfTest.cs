using System.Net;
using System.Reflection;

namespace ClusterRegistry;

/// <summary>SE-3363: a node measures a unit from 5 s after its start. A node with only such units reports the load 0, and the
/// spread took it for an empty one.</summary>
internal static partial class SelfTest
{
    private static void TestUnitLoadUnmeasured()
    {
        const double cost = 352040;
        using var bed = new UnitBed();
        GatewayRegistry registry = bed.Registry;
        registry.SetHandoverConfig(new Dictionary<string, string?> { ["unit.placement"] = "true" });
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
        Type pair = typeof(ValueTuple<,>).MakeGenericType(served, typeof(PartitionReport));
        MethodInfo placeUnits = typeof(DirectGateway).GetMethod("PlaceUnits", flags)!;
        var loads =
            (Dictionary<string, double>)
                typeof(DirectGateway).GetField("_spreadLoad", flags)!.GetValue(gateway)!;
        DateTime start = DateTime.UtcNow;

        // One pass at this second with the unit's reported cost and what "two" reports; returns what "two" counts with.
        double Pass(int second, double measured, double two)
        {
            UnitRow row = registry.UnitOwner(TestUnit)!;
            bed.Beat(
                row.Owner.Node,
                new UnitReport(
                    TestUnit,
                    UnitReport.Sim,
                    row.Epoch,
                    Place: new(10, 20, 30, 40, false, AtRest: true, Static: true, LoadUs: measured)
                )
            );
            string[] nodes = ["one", "two", "three"];
            Array reports = Array.CreateInstance(pair, nodes.Length);
            for (int i = 0; i < nodes.Length; i++)
                reports.SetValue(
                    Activator.CreateInstance(
                        pair,
                        Activator.CreateInstance(
                            served,
                            nodes[i],
                            bed.Nodes[nodes[i]].Epoch,
                            "",
                            null
                        ),
                        new PartitionReport(3000, 1000, 0, UnitsLoadUs: i == 1 ? two : 0)
                    ),
                    i
                );
            gateway.TestPlacementNow = start.AddSeconds(second);
            placeUnits.Invoke(gateway, [reports]);
            return loads["two"];
        }

        void Check(double value, double expected, string what)
        {
            if (value != expected)
                throw new InvalidOperationException(
                    $"unit-load-unmeasured: {what}: {value} instead of {expected}"
                );
        }

        Check(Pass(0, cost, 0), 0, "an empty node");
        long epoch = registry.GrantUnit(TestUnit, "two");
        bed.Beat("two", new UnitReport(TestUnit, UnitReport.Sim, epoch));
        if (registry.UnitOwner(TestUnit) is not { Owner.Node: "two", Grant: null })
            throw new InvalidOperationException("unit-load-unmeasured: the unit moved");
        Check(Pass(1, 0, 0), cost, "a unit that just came counts with its last load");
        Check(Pass(2, 0, 9000), 9000, "a node that measures something reports its whole load");
        Check(Pass(6, cost, cost), cost, "a measured unit counts once");
        Check(Pass(12, 0, 0), 0, "a settled unit without a load costs nothing");
    }
}
