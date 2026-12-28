using System.Net;
using System.Reflection;

namespace ClusterRegistry;

/// <summary>
/// SE-3231: a retiring node's units that no player is near. Each was unloaded there, which profiles the unit for up to
/// 240 s first, and the drain waited for it. Now they go to the drain's receiver, at most <c>unit.maxPendingMoves</c>
/// on their way at a time, and one that the receiver does not take unloads as before.
/// </summary>
internal static partial class SelfTest
{
    private static void TestUnitDrainIdle()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("unit-drain-idle: " + what);
        }

        // The rule. The unit is on "one", which retires.
        var here = new UnitPlace(0, 0, 0, 50, false);
        DirectGateway.UnitDecision Decide(
            string? drainTo,
            bool refused = false,
            long unload = 0,
            double? playerAt = null
        )
        {
            UnitRow row = PlacedRow();
            row.Unload = unload;
            return DirectGateway.DecideUnit(
                row,
                here,
                null,
                playerAt is { } x ? [Player("two", x)] : [],
                new HashSet<string> { "one", "two", "three" },
                5000,
                null,
                TimeSpan.FromSeconds(120),
                ownerRetiring: true,
                drainTo: drainTo,
                drainRefused: refused
            );
        }
        Check(
            Decide("three") is { Move: DirectGateway.UnitMove.Grant, Node: "three" },
            "a unit with nobody near goes to the drain's receiver"
        );
        Check(
            Decide("three", playerAt: 6000)
                is { Move: DirectGateway.UnitMove.Grant, Node: "three" },
            "so does one at the edge of a player's range"
        );
        Check(
            Decide("three", unload: 1) is { Move: DirectGateway.UnitMove.Grant, Node: "three" },
            "so does one whose unload is pending"
        );
        Check(
            Decide(null).Move == DirectGateway.UnitMove.Unload
                && Decide("one").Move == DirectGateway.UnitMove.Unload
                && Decide("three", refused: true).Move == DirectGateway.UnitMove.Unload,
            "without a receiver that takes it the unit unloads"
        );
        Check(
            Decide("three", refused: true, unload: 1).Move == DirectGateway.UnitMove.None,
            "and a pending unload goes on"
        );
        Check(
            Decide("three", refused: true, playerAt: 3000)
                is { Move: DirectGateway.UnitMove.Grant, Node: "two" },
            "a player within wakeMeters still gets the unit"
        );

        // The placement pass: "three" retires with idle units, "two" holds more units than "one", the receiver.
        using var bed = new UnitBed();
        GatewayRegistry registry = bed.Registry;
        bed.Pass(TimeSpan.FromSeconds(10));
        const int cap = 4;
        registry.SetHandoverConfig(
            new Dictionary<string, string?>
            {
                ["unit.placement"] = "true",
                ["unit.maxPendingMoves"] = cap.ToString(),
            }
        );
        long[] units = [.. Enumerable.Range(9950, 10).Select(x => (long)x)];
        foreach (long unit in units)
            registry.CreateUnit(unit, "three");
        for (long unit = 9980; unit < 9999; unit++)
            registry.CreateUnit(unit, "two");
        UnitRow Row(long unit) => registry.UnitOwner(unit)!;
        void Report()
        {
            bed.Pass(TimeSpan.FromSeconds(1));
            foreach (long unit in units)
                if (Row(unit) is { Offline: false } row)
                    bed.Beat(
                        row.Owner.Node,
                        new UnitReport(
                            unit,
                            UnitReport.Sim,
                            row.Epoch,
                            Place: new UnitPlace(unit * 1000, 0, 0, 50, false)
                        )
                    );
        }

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
        T Field<T>(object of, string name) => (T)of.GetType().GetField(name, flags)!.GetValue(of)!;
        typeof(DirectGateway).GetField("_registry", flags)!.SetValue(gateway, registry);
        Type servedNode = typeof(DirectGateway).GetNestedType(
            "ServedNode",
            BindingFlags.NonPublic
        )!;
        Type pairType = typeof(ValueTuple<,>).MakeGenericType(servedNode, typeof(PartitionReport));
        string[] nodes = ["one", "two", "three"];
        Array reports = Array.CreateInstance(pairType, nodes.Length);
        for (int i = 0; i < nodes.Length; i++)
            reports.SetValue(
                Activator.CreateInstance(
                    pairType,
                    Activator.CreateInstance(
                        servedNode,
                        nodes[i],
                        bed.Nodes[nodes[i]].Epoch,
                        "",
                        null
                    ),
                    new PartitionReport(3000, 1000, 0)
                ),
                i
            );
        MethodInfo placeUnits = typeof(DirectGateway).GetMethod("PlaceUnits", flags)!;
        var log = new StringWriter();
        void Pass()
        {
            // The passes of this test are not 10 s apart.
            Field<Dictionary<long, DateTime>>(gateway, "_unitAsked").Clear();
            Report();
            Console.SetOut(log);
            try
            {
                placeUnits.Invoke(gateway, [reports]);
            }
            finally
            {
                Console.SetOut(TextWriter.Null);
            }
        }
        UnitRow[] Granted() => [.. units.Select(Row).Where(row => row.Grant != null)];
        long[] stuck = [];
        // The receiver runs the units granted to it, except the stuck ones: those it never starts.
        void Flip()
        {
            foreach (UnitRow row in Granted())
                bed.Beat(
                    row.Grant!.Target.Node,
                    stuck.Contains(row.Unit)
                        ? new UnitReport(row.Unit, UnitReport.Shadow, row.Grant.Epoch)
                        {
                            Answer = row.Probing
                                ? new UnitAnswer(row.Grant.Epoch, false, true)
                                : null,
                        }
                        : new UnitReport(row.Unit, UnitReport.Sim, row.Grant.Epoch)
                );
        }

        long pending = registry.UnloadUnit(units[0]);
        registry.BeginRetiring(["three"], "self-test rotation");
        Pass();
        Check(
            Granted().Length == cap && Granted().All(row => row.Grant!.Target.Node == "one"),
            $"{cap} idle units are on their way to the receiver, {Granted().Length} are:\n{log}"
        );
        Pass();
        Check(Granted().Length == cap, "no more until one has arrived:\n" + log);

        // The first one is not taken in time, and the receiver gives the second one back.
        stuck = [.. Granted().Take(2).Select(row => row.Unit)];
        var grantedAt = Field<System.Collections.Concurrent.ConcurrentDictionary<long, DateTime>>(
            registry,
            "_unitGrantedAt"
        );
        grantedAt[stuck[0]] = DateTime.UtcNow - TimeSpan.FromSeconds(61);
        grantedAt[stuck[1]] = DateTime.UtcNow - TimeSpan.FromSeconds(34);
        bed.Beat(
            "three",
            new UnitReport(
                stuck[1],
                UnitReport.Sim,
                Row(stuck[1]).Epoch,
                Abandoned: Row(stuck[1]).Grant!.Epoch,
                Place: new UnitPlace(stuck[1] * 1000, 0, 0, 50, false)
            )
        );
        for (int pass = 0; pass < 6; pass++)
        {
            Pass();
            Flip();
        }
        foreach (long unit in stuck)
            Check(
                Row(unit) is { Owner.Node: "three", Grant: null, Unload: not 0 },
                $"unit {unit}, which the receiver did not take, unloads:\n{log}"
            );
        Check(
            units
                .Except(stuck)
                .All(unit => Row(unit) is { Owner.Node: "one", Unload: 0, Offline: false }),
            "the others run on the receiver, none was asked to unload on the way:\n" + log
        );
        Check(
            stuck.Contains(units[0]) && Row(units[0]).Unload != pending,
            "the unload pending at the start went with the grant:\n" + log
        );
    }
}
