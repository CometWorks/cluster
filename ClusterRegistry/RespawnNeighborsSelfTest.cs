using System.Net;
using System.Reflection;

namespace ClusterRegistry;

/// <summary>
/// SE-3020: a player hovered beside a station whose node also simulated the shipyard 8 m away. Another player respawned
/// at the station from another node, and the summons took the station there alone. The hoverer stayed on the old node,
/// because a body alone hops only when no unit of its own node is within <c>character.hopMeters</c>, and the two
/// players never saw each other. A respawn's summons now takes the loaded neighbors within
/// <c>unit.respawnNeighborMeters</c> along.
/// </summary>
internal static partial class SelfTest
{
    private static void TestRespawnNeighbors()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("respawn-neighbors: " + what);
        }
        static UnitPlace At(double x, double radius = 50, bool aboard = false, bool fast = false) =>
            new(x, 0, 0, radius, aboard, fast);

        // The rule alone: gaps between spheres, the nearest first, a cap.
        double[] center = [0, 0, 0, 50];
        (long[] near, int dropped) = DirectGateway.RespawnNeighbors(
            center,
            [(1, At(108)), (2, At(150)), (3, At(151)), (4, At(-101))],
            50,
            16
        );
        Check(
            near.SequenceEqual([4L, 1, 2]) && dropped == 0,
            $"the units within 50 m come, the nearest first, and the one 51 m away stays: {string.Join(",", near)}"
        );
        (near, dropped) = DirectGateway.RespawnNeighbors(
            center,
            Enumerable.Range(1, 20).Select(i => ((long)i, At(100 + i))),
            50,
            DirectGateway.RespawnNeighborMax
        );
        Check(
            near.SequenceEqual(Enumerable.Range(1, 16).Select(i => (long)i)) && dropped == 4,
            $"past the cap the 16 nearest come and the rest are counted: {near.Length} and {dropped}"
        );

        using var bed = new UnitBed();
        GatewayRegistry registry = bed.Registry;
        bed.Pass(TimeSpan.FromSeconds(10));
        registry.SetHandoverConfig(new Dictionary<string, string?> { ["unit.placement"] = "true" });
        void NeighborMeters(string? value) =>
            registry.SetHandoverConfig(
                new Dictionary<string, string?> { ["unit.respawnNeighborMeters"] = value }
            );
        const long station = 9901,
            yard = 9902,
            far = 9903,
            manned = 9904,
            pinned = 9905,
            fast = 9906;
        const ulong hoverer = 991,
            pilot = 992,
            flyer = 993;
        // All on "one". The yard's sphere is 8 m from the station's, the manned ship's 10 m, the far one's 400 m.
        var places = new Dictionary<long, UnitPlace>
        {
            [station] = At(0),
            [yard] = At(108),
            [far] = At(500),
            [manned] = At(0, 10) with { Y = 70 },
            [pinned] = At(0, 10) with { Y = -70 },
            [fast] = At(0, 10, aboard: true, fast: true) with { Z = 70 },
        };
        foreach (long unit in places.Keys)
            registry.CreateUnit(unit, "one");
        void Report()
        {
            foreach ((long unit, UnitPlace place) in places)
                if (registry.UnitOwner(unit) is { Offline: false, Epoch: var epoch })
                    bed.Beat("one", new UnitReport(unit, UnitReport.Sim, epoch, Place: place));
            bed.Pass(TimeSpan.FromSeconds(1));
            // The hoverer floats between the station and the yard; the pilot stands on the manned ship and the flyer
            // sits in the fast one.
            registry.ReportCharacters(
                "one",
                bed.Nodes["one"].Epoch,
                [
                    new CharacterUnitReport(
                        hoverer,
                        1,
                        5991,
                        0,
                        true,
                        false,
                        false,
                        bed.NowMs,
                        54,
                        0,
                        0,
                        0,
                        false
                    ),
                    new CharacterUnitReport(
                        pilot,
                        2,
                        5992,
                        manned,
                        true,
                        false,
                        false,
                        bed.NowMs,
                        0,
                        70,
                        0,
                        0,
                        false
                    ),
                    new CharacterUnitReport(
                        flyer,
                        3,
                        5993,
                        fast,
                        true,
                        false,
                        false,
                        bed.NowMs,
                        0,
                        0,
                        70,
                        0,
                        false
                    ),
                ]
            );
        }
        Report();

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
        void Summon(string? reason = null)
        {
            Report();
            Console.SetOut(log);
            try
            {
                Check(gateway.SummonUnit(station, "two", reason) != null, "the summons is taken");
                placeUnits.Invoke(gateway, [reports]);
            }
            finally
            {
                Console.SetOut(TextWriter.Null);
            }
        }
        string? GrantOf(long unit) => registry.UnitOwner(unit)!.Grant?.Target.Node;
        gateway.PinUnit(pinned, "one");

        // A remote use brings the one unit it works on.
        Summon("remote use");
        Check(
            GrantOf(station) == "two" && GrantOf(yard) == null,
            "a remote use summons the station alone:\n" + log
        );

        // unit.respawnNeighborMeters 0: a respawn summons the station alone too, as before SE-3020.
        NeighborMeters("0");
        Summon();
        Check(GrantOf(yard) == null, "with the key at 0 a respawn takes no neighbor:\n" + log);

        // The default, 50 m: the respawn's next request (it asks every 5 s while it waits) takes the yard.
        NeighborMeters(null);
        Summon();
        Check(GrantOf(yard) == "two", "the yard 8 m from the station is granted with it:\n" + log);
        Check(GrantOf(far) == null, "the unit 400 m away stays:\n" + log);
        Check(
            GrantOf(manned) == "two",
            "the neighbor with a living body standing on it is granted too:\n" + log
        );
        Check(GrantOf(pinned) == null, "the pinned neighbor stays:\n" + log);
        Check(GrantOf(fast) == null, "the fast neighbor with its pilot aboard stays:\n" + log);
        Check(
            log.ToString()
                .Contains(
                    $"unit {station}'s respawn summons takes its neighbors within 50 m to two: {yard},{manned}\n"
                ),
            "the Gateway's log names the neighbors taken:\n" + log
        );
    }
}
