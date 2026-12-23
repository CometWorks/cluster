using System.Net;
using System.Reflection;

namespace ClusterRegistry;

/// <summary>
/// SE-3020: players aboard two units of different nodes don't see each other. Placement brings two such units within
/// <c>unit.playersMeetMeters</c> onto the keeper's node (<see cref="UnitRestPlacement.MeetPairs"/>).
/// </summary>
internal static partial class SelfTest
{
    private static void TestPlayersMeet()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("players-meet: " + what);
        }

        // The rule alone.
        static (UnitRestPlacement.Body, double[], string) Manned(
            long unit,
            string node,
            double x,
            bool isStatic = false,
            string region = "eu"
        ) => (new(unit, node, [], [], true, isStatic), [x, 0, 0, 10], region);
        static string Moves(params (UnitRestPlacement.Body, double[], string)[] manned) =>
            string.Join(
                " ",
                UnitRestPlacement
                    .MeetPairs(manned, 50, unit => unit >= 90)
                    .Select(pair => $"{pair.Mover.Unit}>{pair.Keeper.Unit}")
            );
        Check(
            Moves(Manned(1, "one", 0, true), Manned(2, "two", 50)) == "2>1",
            "the ship comes to the station"
        );
        Check(Moves(Manned(1, "one", 0), Manned(2, "two", 50)) == "2>1", "else to the lower id");
        Check(Moves(Manned(1, "one", 0), Manned(2, "two", 71)) == "", "51 m apart: no pair");
        Check(
            Moves(Manned(1, "one", 0), Manned(2, "two", 50, region: "us")) == "",
            "two regions: no pair"
        );
        Check(
            Moves(Manned(1, "one", 0, true), Manned(90, "two", 50)) == "1>90",
            "a pinned ship stays and the station comes to it"
        );
        Check(Moves(Manned(91, "one", 0), Manned(90, "two", 50)) == "", "two pinned units stay");
        Check(
            Moves(Manned(1, "one", 0, true), Manned(2, "one", 50), Manned(3, "two", 100, true))
                == "",
            "a ship between two stations of two nodes stays with the one on its node"
        );

        // Through placement.
        using var bed = new UnitBed();
        GatewayRegistry registry = bed.Registry;
        bed.Pass(TimeSpan.FromSeconds(10));
        registry.SetHandoverConfig(
            new Dictionary<string, string?>
            {
                ["unit.placement"] = "true",
                ["unit.playersMeetMeters"] = "0",
                // SE-3026 brings a parked ship with its pilot aboard to a station 30 m away by itself.
                ["unit.contactAtRest"] = "false",
            }
        );
        // Three stations of "one", 10 km apart, each with a player aboard and a ship of "two" 30 m from its sphere.
        const long station = 9911,
            ship = 9912,
            fastStation = 9921,
            fastShip = 9922,
            emptyStation = 9931,
            emptyShip = 9932;
        var places = new Dictionary<long, (string Node, UnitPlace Place, ulong Client)>
        {
            [station] = ("one", new UnitPlace(0, 0, 0, 50, false) { Static = true }, 9911),
            [ship] = ("two", new UnitPlace(90, 0, 0, 10, true), 9912),
            [fastStation] = ("one", new UnitPlace(10000, 0, 0, 50, false) { Static = true }, 9921),
            [fastShip] = ("two", new UnitPlace(10090, 0, 0, 10, true, true), 9922),
            [emptyStation] = ("one", new UnitPlace(20000, 0, 0, 50, false) { Static = true }, 9931),
            [emptyShip] = ("two", new UnitPlace(20090, 0, 0, 10, false), 0),
        };
        foreach ((long unit, (string node, _, _)) in places)
            registry.CreateUnit(unit, node);
        void Report()
        {
            foreach ((long unit, (string node, UnitPlace place, _)) in places)
                if (registry.UnitOwner(unit) is { Offline: false, Epoch: var epoch })
                    bed.Beat(node, new UnitReport(unit, UnitReport.Sim, epoch, Place: place));
            bed.Pass(TimeSpan.FromSeconds(1));
            foreach (string node in new[] { "one", "two" })
                registry.ReportCharacters(
                    node,
                    bed.Nodes[node].Epoch,
                    [
                        .. places
                            .Where(x => x.Value.Node == node && x.Value.Client != 0)
                            .Select(x => new CharacterUnitReport(
                                x.Value.Client,
                                (long)x.Value.Client,
                                (long)x.Value.Client + 50000,
                                x.Key,
                                true,
                                false,
                                false,
                                bed.NowMs,
                                x.Value.Place.X,
                                0,
                                0,
                                0,
                                false
                            )),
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
        typeof(DirectGateway).GetField("_registry", flags)!.SetValue(gateway, registry);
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
        MethodInfo placeUnits = typeof(DirectGateway).GetMethod("PlaceUnits", flags)!;
        var log = new StringWriter();
        void Pass()
        {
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
        bool Met(long unit) =>
            log.ToString().Contains($"unit {unit} granted to ")
            && log.ToString()
                .Split('\n')
                .Any(line => line.Contains($"unit {unit} granted to ") && line.Contains("meets"));

        Pass();
        Check(
            !log.ToString().Contains("meets"),
            "with unit.playersMeetMeters 0 nothing meets:\n" + log
        );

        registry.SetHandoverConfig(
            new Dictionary<string, string?> { ["unit.playersMeetMeters"] = null }
        );
        Pass();
        Check(
            registry.UnitOwner(ship)!.Grant?.Target.Node == "one"
                && log.ToString()
                    .Contains(
                        $"unit {ship} granted to one at 2: its player meets the player aboard unit {station} on one (30 m)"
                    ),
            "the ship with a player aboard is granted to the node of the station with a player aboard:\n"
                + log
        );
        Check(registry.UnitOwner(station)!.Grant == null, "the station stays:\n" + log);
        Check(!Met(fastShip) && !Met(fastStation), "a fast ship meets nothing:\n" + log);
        Check(
            !Met(emptyShip) && !Met(emptyStation),
            "a ship with nobody aboard meets nothing:\n" + log
        );
    }
}
