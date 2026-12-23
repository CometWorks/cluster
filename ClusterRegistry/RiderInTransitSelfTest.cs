using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace ClusterRegistry;

/// <summary>
/// SE-3026: a ship with its pilot aboard stays where it was moved. A pilot of eu is parked 450 m from a station of
/// the home region with a player on it. The region tier took the ship home, and placement gave it back 2 s later,
/// before the new node had reported the pilot; the same went on at every dwell. The tier also moved a ship that a
/// respawn's summons held, which placement took back 3 s later. Both come back with <c>unit.keepMoved</c> false.
/// </summary>
internal static partial class SelfTest
{
    private static void TestRiderInTransit()
    {
        RiderInTransit(keepMoved: true);
        RiderInTransit(keepMoved: false);
    }

    private static void RiderInTransit(bool keepMoved)
    {
        void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException(
                    $"rider-in-transit, unit.keepMoved {keepMoved}: {what}"
                );
        }
        const string home = GatewayOptions.HomeRegion;
        const long ship = 9841,
            station = 9842;
        const ulong pilot = 841,
            dweller = 842;
        using var bed = new UnitBed();
        GatewayRegistry registry = bed.Registry;
        bed.Pass(TimeSpan.FromSeconds(10));
        registry.SetHandoverConfig(
            new Dictionary<string, string?>
            {
                ["unit.placement"] = "true",
                // The default is on: the red run alone sets the key.
                ["unit.keepMoved"] = keepMoved ? null : "false",
            }
        );
        registry.CreateUnit(ship, "one");
        registry.CreateUnit(station, "one");

        void Bodies(string node, ulong client, long carrier, double x, bool transit = false) =>
            registry.ReportCharacters(
                node,
                bed.Nodes[node].Epoch,
                [
                    new CharacterUnitReport(
                        client,
                        (long)client,
                        (long)client + 50000,
                        carrier,
                        true,
                        false,
                        transit,
                        bed.NowMs,
                        x,
                        0,
                        0,
                        0,
                        false
                    ),
                ]
            );
        // What the owners report of their units and of the player on the station. The pilot is reported apart.
        void Units()
        {
            bed.Pass(TimeSpan.FromSeconds(1));
            foreach ((long unit, double x) in new[] { (ship, 450.0), (station, 0.0) })
                if (registry.UnitOwner(unit) is { } row)
                    bed.Beat(
                        row.Owner.Node,
                        new UnitReport(
                            unit,
                            UnitReport.Sim,
                            row.Epoch,
                            Place: new UnitPlace(
                                x,
                                0,
                                0,
                                10,
                                true,
                                AtRest: true,
                                Static: unit == station
                            )
                        )
                    );
            Bodies("one", dweller, station, 0);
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
        gateway.TestNodeRegions = new()
        {
            ["one"] = home,
            ["two"] = "eu",
            ["three"] = home,
        };
        Type sessionType = typeof(DirectGateway).GetNestedType("ClientSession", flags)!;
        object clients = Field("_clients");
        foreach ((ulong client, string region) in new[] { (pilot, "eu"), (dweller, home) })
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
        MethodInfo placeUnits = typeof(DirectGateway).GetMethod("PlaceUnits", flags)!;
        MethodInfo regionPass = typeof(DirectGateway).GetMethod("UnitRegionPass", flags)!;
        var unitAsked = (Dictionary<long, DateTime>)Field("_unitAsked");
        var log = new StringWriter();
        void Logged(Action act)
        {
            Console.SetOut(log);
            try
            {
                act();
            }
            finally
            {
                Console.SetOut(TextWriter.Null);
            }
        }
        void Place()
        {
            unitAsked.Clear(); // the passes of this test are seconds apart on the bed's clock only
            Logged(() => placeUnits.Invoke(gateway, [reports]));
        }
        CostModel model = CostModel.Deployed() with { RegionConfirmSeconds = 2 };
        DateTime start = DateTime.UtcNow;
        void Tier(double at) =>
            Logged(() => regionPass.Invoke(gateway, [reports, model, start.AddSeconds(at)]));
        UnitRow Ship() => registry.UnitOwner(ship)!;
        // The ship flips to the target of its grant. The old node has sent the pilot along, the new one has not
        // reported it.
        void Flip(string from)
        {
            UnitGrant grant = Ship().Grant!;
            Bodies(from, pilot, ship, 450, transit: true);
            bed.Beat(grant.Target.Node, new UnitReport(ship, UnitReport.Sim, grant.Epoch));
            Check(
                Ship().Owner.Node == grant.Target.Node
                    && registry.CharacterUnitOf(pilot) is { Transit: true },
                "the ship runs on the target while its pilot is on the way"
            );
            Units();
        }

        // A respawn at the ship's medical room summoned it to "one": the tier leaves it there while that holds.
        Units();
        Bodies("one", pilot, ship, 450);
        Logged(() => gateway.SummonUnit(ship, "one"));
        Tier(0);
        Tier(5);
        Tier(6);
        if (keepMoved)
        {
            string stays =
                $"Region move: unit {ship} stays on one, not to eu: it is pinned or summoned to one";
            Check(
                Ship().Grant == null && log.ToString().Split(stays).Length == 2,
                "the tier leaves a summoned ship where it is and says so once:\n" + log
            );
            ((ConcurrentDictionary<long, (string, DateTime)>)Field("_unitSummons")).Clear();
            Tier(7);
        }
        else
            ((ConcurrentDictionary<long, (string, DateTime)>)Field("_unitSummons")).Clear();
        Check(
            Ship().Grant is { Target.Node: "two" },
            "the tier takes the ship to its pilot's region:\n" + log
        );

        Flip("one");
        Place();
        if (!keepMoved)
        {
            Check(
                Ship().Grant is { Target.Node: "one" },
                "the player on the station wins the ship back:\n" + log
            );
            return;
        }
        Check(
            Ship() is { Owner.Node: "two", Grant: null },
            "the player on the station does not win the ship while its pilot is on the way:\n" + log
        );

        // The session takes longer to follow than the pilot's last place counts.
        var seen =
            (ConcurrentDictionary<ulong, (CharacterPlace Place, DateTime At)>)
                typeof(GatewayRegistry).GetField("_characterPlaces", flags)!.GetValue(registry)!;
        seen[pilot] = (seen[pilot].Place, DateTime.UtcNow - TimeSpan.FromSeconds(11));
        Place();
        Check(
            registry.CharacterPlaces().All(place => place.Client != pilot)
                && Ship() is { Owner.Node: "two", Grant: null },
            "nor when that takes longer than 10 s:\n" + log
        );

        // Arrived: the pilot is the nearest player.
        Bodies("two", pilot, ship, 450);
        Place();
        Check(Ship().Grant == null, "nor afterwards:\n" + log);

        // The same between two nodes of one region, where no tier is involved: any flip opens the same window.
        gateway.TestNodeRegions = new()
        {
            ["one"] = home,
            ["two"] = home,
            ["three"] = home,
        };
        registry.GrantUnit(ship, "one");
        Flip("two");
        Bodies("one", pilot, ship, 450);
        registry.GrantUnit(ship, "two");
        Flip("one");
        Place();
        Check(
            Ship() is { Owner.Node: "two", Grant: null },
            "inside a region another node's player does not win the ship either:\n" + log
        );
        registry.SetHandoverConfig(
            new Dictionary<string, string?> { ["unit.keepMoved"] = "false" }
        );
        Place();
        Check(
            Ship().Grant is { Target.Node: "one" },
            "with unit.keepMoved false it does, inside a region too:\n" + log
        );
    }
}
