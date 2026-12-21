using System.Net;
using System.Reflection;

namespace ClusterRegistry;

/// <summary>
/// SE-2943 (found by SE-2947): a remote use on a retiring node summoned the station a player stood on back to that
/// node every 30 s. The summons held the station there like a pin, so placement never granted it to the drain's
/// receiver, and the node closed with the player's body after the drain's patience. Now a summons to a retiring node
/// (for a remote use or a respawn) is refused, one made before the node began retiring counts as none, and the station
/// goes to the receiver with the player aboard. An offline unit near a player of the retiring node loads on the
/// receiver, and a join aboard a parked ship whose row names the retiring node loads the ship elsewhere.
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
        // An offline player's body is aboard a ship of "two", which parks; a join of that player loads the ship.
        const long ship = 9603,
            crate = 9602;
        const ulong away = 962;
        registry.CreateUnit(ship, "two");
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
                new CharacterUnitReport(
                    away,
                    2,
                    5962,
                    ship,
                    false,
                    false,
                    false,
                    bed.NowMs,
                    -90000,
                    0,
                    0,
                    0,
                    false
                ),
            ]
        );
        void Park(long unit, string node, double[] sphere)
        {
            long unload = registry.UnloadUnit(unit);
            bed.Beat(node, new UnitReport(unit, UnitReport.Sim, 1, Handled: 1));
            registry.SaveUnit(
                unit,
                node,
                bed.Nodes[node].Epoch,
                9,
                DateTime.UtcNow.Ticks,
                1,
                [1],
                sphere: sphere
            );
            bed.Beat(
                node,
                new UnitReport(unit, UnitReport.Parked, 1, Offer: new UnitOffer(unload, 9))
            );
            Check(registry.UnitOwner(unit) is { Offline: true }, $"unit {unit} parked");
        }
        Park(ship, "two", [-90000, 0, 0, 10]);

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

            // An offline crate 200 m from the standing player, parked now: the next pass loads it near the player.
            registry.CreateUnit(crate, "three");
            Park(crate, "three", [5200, 0, 0, 10]);

            // "two" retires (a rotation); the summons made before still runs, and the node renews it. A respawn's
            // summons (no reason) is refused the same way.
            registry.BeginRetiring(["two"], "self-test rotation");
            // Retirement can begin after placement chose a target but before the Registry takes the request.
            AssertConflict(() => registry.LoadUnit(crate, "two"));
            AssertConflict(() => registry.GrantUnit(TestUnit, "two"));
            Check(
                gateway.SummonUnit(station, "two", "remote use") == null,
                "a summons to a retiring node is refused"
            );
            Check(
                gateway.SummonUnit(crate, "two") == null,
                "a respawn's summons to a retiring node is refused"
            );
            placeUnits.Invoke(gateway, [reports]);

            // The offline player joins: its ship loads on a node that stays, not on the retiring one its row names.
            try
            {
                registry.ResolveCharacterRoute(away, out _);
                Check(false, "a join aboard an offline ship waits for its load");
            }
            catch (RegistryBusyException) { }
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
        UnitRow loaded = registry.UnitOwner(crate)!;
        Check(
            !loaded.Offline && loaded.Owner.Node is "one" or "three",
            $"the crate near the retiring node's player loads on the drain's receiver, not {(loaded.Offline ? "nowhere" : loaded.Owner.Node)}:\n{text}"
        );
        UnitRow carried = registry.UnitOwner(ship)!;
        Check(
            !carried.Offline && carried.Owner.Node != "two",
            $"a join loads the ship its body is aboard on a node that stays, not {(carried.Offline ? "nowhere" : carried.Owner.Node)}"
        );
    }
}
