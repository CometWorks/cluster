using System.Net;
using System.Reflection;

namespace ClusterRegistry;

/// <summary>
/// SE-2943 (SE-2947, a node kill on a live copy): two players stood on a station when their node was killed. While
/// both clients reconnected, placement unloaded the station ("no player within 4500 m for 120 s"), and they joined
/// dead. Now a unit with the living body of a returning player aboard (HeldCarriers) is held: no unload for idleness,
/// until unit.joinHoldSeconds after the body's last report. An offline one loads first, ahead of other loads, within
/// the pacer.
/// </summary>
internal static partial class SelfTest
{
    private static void TestHeldAboard()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("units-held-aboard: " + what);
        }
        using var bed = new UnitBed();
        GatewayRegistry registry = bed.Registry;
        bed.Pass(TimeSpan.FromSeconds(10)); // the bed's clock starts at 0, which a row's LeftAt reads as never
        registry.SetHandoverConfig(
            new Dictionary<string, string?>
            {
                ["unit.placement"] = "true",
                ["unit.idleSeconds"] = "0",
                ["unit.joinHoldSeconds"] = "60",
                ["unit.maxPendingMoves"] = "1",
            }
        );
        CharacterUnitReport Body(ulong client, long carrier, double x) =>
            new(
                client,
                (long)client,
                5000 + (long)client,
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

        // A station on "two" with a player standing on it, whose session just ended (a node link lost, a reconnect).
        const long station = 9701;
        const ulong standing = 971;
        registry.CreateUnit(station, "two");
        bed.Beat(
            "two",
            new UnitReport(
                station,
                UnitReport.Sim,
                1,
                Place: new UnitPlace(8000, 0, 0, 50, true, AtRest: true, Static: true)
            )
        );
        registry.ReportCharacters("two", bed.Nodes["two"].Epoch, [Body(standing, station, 8000)]);
        registry.CharacterSessionEnded(standing);

        // A parked ship on "one" with a player's living body aboard, the player reconnecting too, and a parked crate
        // near a player online on "one": one load a pass on "one" (unit.maxPendingMoves 1), the ship first.
        const long ship = 9702,
            crate = 9703;
        const ulong pilot = 972,
            near = 973;
        registry.CreateUnit(ship, "one");
        registry.ReportCharacters("one", bed.Nodes["one"].Epoch, [Body(pilot, ship, -20000)]);
        Park(ship, "one", [-20000, 0, 0, 10]);
        registry.CharacterSessionEnded(pilot);
        registry.CreateUnit(crate, "three");
        Park(crate, "three", [30000, 0, 0, 10]);
        registry.ReportCharacters("one", bed.Nodes["one"].Epoch, [Body(near, 0, 30020)]);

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
        var unitAsked =
            (Dictionary<long, DateTime>)
                typeof(DirectGateway).GetField("_unitAsked", flags)!.GetValue(gateway)!;
        var log = new StringWriter();
        void Pass()
        {
            unitAsked.Clear(); // the passes of this test are seconds apart on the bed's clock only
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

        Pass();
        Check(
            registry.UnitOwner(ship) is { Offline: false, Owner.Node: "one" }
                && registry.UnitOwner(crate)!.Offline,
            "the ship with the returning pilot's body aboard loads first on its node, the crate waits:\n"
                + log
        );
        Pass();
        Pass();
        Check(
            registry.UnitOwner(station) is { Offline: false, Unload: 0 },
            "the station with the returning player's body aboard is not unloaded:\n" + log
        );

        // The hold ends unit.joinHoldSeconds after the body's last report: then the idle station unloads.
        bed.Pass(TimeSpan.FromSeconds(61));
        Pass();
        Pass();
        Check(
            registry.UnitOwner(station)!.Unload != 0,
            "the hold is bounded: the station unloads once it ran out:\n" + log
        );
    }
}
