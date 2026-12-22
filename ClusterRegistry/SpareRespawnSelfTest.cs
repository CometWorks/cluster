using System.Net;
using System.Reflection;

namespace ClusterRegistry;

/// <summary>
/// SE-2967 (found by SE-2947 on a two-region cluster): a dead player who rejoined was routed to the node its row named,
/// which a rotation had restarted as the hot spare. Placement runs over the serving nodes only, so the unit of the
/// medical room it asked for never came: the respawn waited until the next rotation promoted the node. Now a dead
/// player's join leaves a hot spare out while another node serves, a summons to a spare is refused (and no longer
/// replaces a summons of the same unit to a serving node), and a join that loads an offline unit loads it on a serving
/// node when the row names a spare.
/// </summary>
internal static partial class SelfTest
{
    private static void TestSpareRespawn()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("spare-respawn: " + what);
        }
        using var bed = new UnitBed();
        GatewayRegistry registry = bed.Registry;
        registry.SetHandoverConfig(new Dictionary<string, string?> { ["unit.placement"] = "true" });
        const long station = 9701,
            ship = 9702;
        const ulong dead = 971,
            away = 972;
        // A player died on "three"; another logged off aboard a ship of "three", which parks.
        registry.CreateUnit(ship, "three");
        registry.ReportCharacters(
            "three",
            bed.Nodes["three"].Epoch,
            [
                new CharacterUnitReport(
                    dead,
                    1,
                    0,
                    0,
                    false,
                    true,
                    false,
                    bed.NowMs,
                    0,
                    0,
                    0,
                    0,
                    false
                ),
                new CharacterUnitReport(
                    away,
                    2,
                    5972,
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
        Park(ship, "three", [-90000, 0, 0, 10]);
        // The station with the medical room is offline, far from every player.
        registry.CreateUnit(station, "one");
        Park(station, "one", [50000, 0, 0, 50]);

        Check(
            registry.ResolveCharacterRoute(dead, out ClientRoute? route) && route?.Node == "three",
            "a dead player joins its last node while that one serves"
        );

        // A rotation retired "three" and restarted its slot as the hot spare, under the same name at a new epoch.
        registry.SetNodeSpare("three", true);
        long before = bed.Nodes["three"].Epoch;
        bed.Nodes["three"] = Register(registry, "three", "ep-three", Guid.NewGuid());
        bed.Pass(TimeSpan.FromSeconds(1));
        Check(
            registry.Nodes().Single(x => x.Node == "three")
                is { Spare: true, State: NodeState.Active, Serving: true } recycled
                && recycled.Epoch > before,
            "three is back as the hot spare at a new epoch"
        );

        Check(
            registry.ResolveCharacterRoute(dead, out route),
            "a dead player's row still decides its join"
        );
        Check(
            route == null,
            $"a dead player joins a serving node (the default backend), not the hot spare {route?.Node}"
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
        // The unit pass runs over the serving nodes: the spare is not among them.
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
        var log = new StringWriter();
        Console.SetOut(log);
        try
        {
            // A dead player on "one" respawns at the station; one on the spare asks for the same station after it.
            Check(
                gateway.SummonUnit(station, "one") != null,
                "a summons to a serving node is taken"
            );
            Check(
                gateway.SummonUnit(station, "three") == null,
                "a respawn's summons to a hot spare is refused"
            );
            typeof(DirectGateway).GetMethod("PlaceUnits", flags)!.Invoke(gateway, [reports]);
        }
        finally
        {
            Console.SetOut(TextWriter.Null);
        }
        UnitRow summoned = registry.UnitOwner(station)!;
        Check(
            !summoned.Offline && summoned.Owner.Node == "one",
            $"the station loads on the serving node that summoned it, not {(summoned.Offline ? "nowhere" : summoned.Owner.Node)}:\n{log}"
        );
        Check(
            log.ToString().Contains("the summons to three for a respawn refused"),
            "the Gateway's log names the refused summons:\n" + log
        );

        // The offline player joins: its ship loads on a serving node, not on the hot spare its row names.
        try
        {
            registry.ResolveCharacterRoute(away, out _);
            Check(false, "a join aboard an offline ship waits for its load");
        }
        catch (RegistryBusyException) { }
        UnitRow carried = registry.UnitOwner(ship)!;
        Check(
            !carried.Offline && carried.Owner.Node is "one" or "two",
            $"a join loads the ship its body is aboard on a serving node, not {(carried.Offline ? "nowhere" : carried.Owner.Node)}"
        );

        // With no other node serving, the hot spare is better than nothing: the join goes there, once the start wait
        // is over (SE-3008).
        registry.SetNodeSpare("one", true);
        registry.SetNodeSpare("two", true);
        try
        {
            registry.ResolveCharacterRoute(dead, out _);
            Check(false, "a dead player's join waits for a regular node during the start wait");
        }
        catch (RegistryBusyException) { }
        bed.Pass(TimeSpan.FromSeconds(60));
        Check(
            registry.ResolveCharacterRoute(dead, out route) && route?.Node == "three",
            "a dead player joins the hot spare when no other node serves"
        );
    }
}
