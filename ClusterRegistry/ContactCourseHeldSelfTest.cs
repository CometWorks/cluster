using System.Collections.Concurrent;
using System.Net;
using System.Reflection;

namespace ClusterRegistry;

/// <summary>
/// SE-3026: a ship that a summons holds on its node (a player steers it by remote control, or uses it from afar while
/// its pilot docks) approaches a station of another node slowly: the station comes to it
/// (<c>DirectGateway.ContactPairs</c>, <c>unit.contactHeld</c>).
/// </summary>
internal static partial class SelfTest
{
    private static void TestContactCourseHeld()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("contact-course-held: " + what);
        }

        using var bed = new UnitBed();
        GatewayRegistry registry = bed.Registry;
        bed.Pass(TimeSpan.FromSeconds(10));
        registry.SetHandoverConfig(
            new Dictionary<string, string?>
            {
                ["unit.placement"] = "true",
                ["unit.contactHeld"] = "false",
                // Not the defaults, so that a setting nobody reads is noticed.
                ["unit.contactQuietSeconds"] = "20",
                ["unit.contactHeldSeconds"] = "60",
                ["unit.summonSeconds"] = "3600", // summonses end by the real clock, the passes run on the test's
            }
        );
        const long station = 9811,
            ship = 9812,
            second = 9813;
        const ulong visitor = 9811;
        var places = new Dictionary<long, UnitPlace>();
        // The station of "one" at 0, its sphere 50 m; the ship's sphere is 10 m. `gap` is between the two.
        void Fly(double gap, double speed, long unit = ship) =>
            places[unit] = new(
                unit == ship ? 60 + gap : -60 - gap,
                0,
                0,
                10,
                true,
                Speed: speed,
                AtRest: speed < 0.5
            );
        places[station] = new(0, 0, 0, 50, false, AtRest: true, Static: true, LoadUs: 30000);
        Fly(48, 3);
        registry.CreateUnit(station, "one");
        registry.CreateUnit(ship, "two");
        // A player of "one" beside the station, who stays behind: the nearest-player rule wants the station there.
        void Report()
        {
            foreach ((long unit, UnitPlace place) in places)
                if (registry.UnitOwner(unit) is { Offline: false, Epoch: var epoch } row)
                    bed.Beat(
                        row.Owner.Node,
                        new UnitReport(unit, UnitReport.Sim, epoch, Place: place)
                    );
            bed.Pass(TimeSpan.FromSeconds(1));
            registry.ReportCharacters(
                "one",
                bed.Nodes["one"].Epoch,
                [
                    new CharacterUnitReport(
                        visitor,
                        (long)visitor,
                        (long)visitor + 50000,
                        0,
                        true,
                        false,
                        false,
                        bed.NowMs,
                        0,
                        400,
                        0,
                        0,
                        false
                    ),
                ]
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
        object Field(string name) =>
            typeof(DirectGateway).GetField(name, flags)!.GetValue(gateway)!;
        typeof(DirectGateway).GetField("_registry", flags)!.SetValue(gateway, registry);
        Type served = typeof(DirectGateway).GetNestedType("ServedNode", BindingFlags.NonPublic)!;
        Type pairType = typeof(ValueTuple<,>).MakeGenericType(served, typeof(PartitionReport));
        string[] nodes = ["one", "two"];
        Array Reports(double loadOfTwo)
        {
            Array reports = Array.CreateInstance(pairType, nodes.Length);
            for (int i = 0; i < nodes.Length; i++)
                reports.SetValue(
                    Activator.CreateInstance(
                        pairType,
                        Activator.CreateInstance(
                            served,
                            nodes[i],
                            bed.Nodes[nodes[i]].Epoch,
                            "",
                            null
                        ),
                        new PartitionReport(3000, 1000, 0, UnitsLoadUs: i == 1 ? loadOfTwo : 0)
                    ),
                    i
                );
            return reports;
        }
        Array reports = Reports(0);
        MethodInfo placeUnits = typeof(DirectGateway).GetMethod("PlaceUnits", flags)!;
        var unitAsked = (Dictionary<long, DateTime>)Field("_unitAsked");
        var summons =
            (ConcurrentDictionary<long, (string Node, DateTime Until)>)Field("_unitSummons");
        string Logged(Action action)
        {
            var log = new StringWriter();
            Console.SetOut(log);
            try
            {
                action();
            }
            finally
            {
                Console.SetOut(TextWriter.Null);
            }
            return log.ToString();
        }
        DateTime clock = DateTime.UtcNow;
        string Pass()
        {
            Report();
            gateway.TestPlacementNow = clock += TimeSpan.FromSeconds(1);
            unitAsked.Clear(); // a grant that was asked for is asked for again in the next pass
            return Logged(() => placeUnits.Invoke(gateway, [reports]));
        }
        // The ship comes from 49 to 45 m at 3 m/s: the motion that brings the station when nothing speaks against it.
        string Approach(double speed = 3)
        {
            string log = "";
            foreach (double gap in new[] { 49, 47, 45 })
            {
                Fly(gap, speed);
                log += Pass();
            }
            return log;
        }
        void Stays(string what, string? log = null)
        {
            log ??= Approach();
            Check(
                !log.Contains(" granted to one at ") && !log.Contains(" granted to two at "),
                what + ":\n" + log
            );
        }

        Logged(() => gateway.SummonUnit(ship, "two", "remote use"));
        Stays("with unit.contactHeld false the held ship and the station stay on two nodes");
        registry.SetHandoverConfig(new Dictionary<string, string?> { ["unit.contactHeld"] = null });

        // The cases in which the station stays where it is.
        Stays("a ship closing in at 20 m/s does not dock", Approach(20));
        Fly(80, 3);
        string far = Pass();
        Fly(77, 3);
        Stays("a ship outside the contact range has not arrived", far + Pass());
        Fly(48, 0);
        Stays("a held ship at rest brings no station over", Pass() + Pass());
        Fly(49, 3);
        Stays("a ship that leaves does not take the station along", Pass());
        reports = Reports(580000);
        Stays("the station does not take the ship's node over its load budget");
        reports = Reports(0);
        gateway.TestNodeRegions = new() { ["one"] = GatewayOptions.HomeRegion, ["two"] = "eu" };
        Stays("the station does not go to another region");
        gateway.TestNodeRegions = null;
        gateway.PinUnit(station, "one");
        Stays("a pinned station stays");
        gateway.PinUnit(station, null);
        summons.Clear();
        gateway.PinUnit(ship, "two");
        Stays("the station does not come to a ship an administrator pinned");
        gateway.PinUnit(ship, null);
        Logged(() => gateway.SummonUnit(ship, "two", "remote use"));
        Logged(() => gateway.SummonUnit(station, "one", "remote use"));
        Stays("two held units stay");
        summons.TryRemove(station, out _);
        // A second held ship, on the station's own node and in contact range of it: the station is taken.
        Fly(30, 3, second);
        registry.CreateUnit(second, "one");
        Logged(() => gateway.SummonUnit(second, "one", "remote use"));
        Stays("the station stays with a held ship of its own node");
        Fly(3000, 0, second);

        // The station comes, and not the ship.
        string log = Approach();
        long grant = registry.UnitOwner(station)!.Grant?.Epoch ?? 0;
        Check(
            registry.UnitOwner(station)!.Grant?.Target.Node == "two"
                && registry.UnitOwner(ship)!.Grant == null
                && log.Contains(
                    $"unit {station} granted to two at {grant}: on a contact course with unit {ship} on two (gap 47 m, "
                ),
            "the station comes to the held ship that approaches it:\n" + log
        );
        bed.Beat("two", new UnitReport(station, UnitReport.Sim, grant));
        Check(
            registry.UnitOwner(station) is { Owner.Node: "two", Grant: null },
            "the station runs on the ship's node"
        );

        // The pilot stops 20 m out. The station's nearest player is on "one": it stays for as long as the ship is held
        // there, also after the quiet time (20 s), and a held ship of its old node does not fetch it either.
        TimeSpan quiet = TimeSpan.FromSeconds(21);
        Fly(20, 0);
        Pass();
        clock += quiet;
        Stays("the station stays while the ship beside it is held", Pass() + Pass());
        Fly(30, 3, second);
        Stays(
            "a held ship of the old node does not take the station from the first one",
            Pass() + Pass()
        );
        Fly(3000, 0, second);
        summons.TryRemove(ship, out _);
        Fly(5000, 0); // out of reach of the player, who would get the ship too
        Stays("the station stays in the quiet time after the ship has left", Pass() + Pass());
        clock += quiet;
        log = Pass() + Pass();
        Check(
            log.Contains($"unit {station} granted to one at "),
            "after the ship has left and the quiet time the station follows its nearest player:\n"
                + log
        );

        // Back on "one", the station does not come to the held ship again before unit.contactHeldSeconds are over.
        bed.Beat(
            "one",
            new UnitReport(
                station,
                UnitReport.Sim,
                registry.UnitOwner(station)!.Grant?.Epoch
                    ?? throw new InvalidOperationException("contact-course-held: no grant")
            )
        );
        Logged(() => gateway.SummonUnit(ship, "two", "remote use"));
        Stays("the station does not come to a held ship twice in a short time");
        clock += TimeSpan.FromSeconds(60);
        log = Approach();
        Check(
            log.Contains($"unit {station} granted to two at "),
            "after unit.contactHeldSeconds it comes again:\n" + log
        );
    }
}
