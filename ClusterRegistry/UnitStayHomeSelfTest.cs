using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace ClusterRegistry;

/// <summary>
/// SE-3063: the seven stations and their shipyards went back and forth between the EU and the US with each player who
/// respawned or stood there. A unit that a plugin declares to stay home (<c>UnitStayHome.cs</c>) stays on the nodes of
/// the Gateway's region, and players and ships come to it. Each rule that moved a station runs undeclared, with
/// <c>unit.stayHome</c> false and declared; the first two are the behavior of 0.4.39.
/// </summary>
internal static partial class SelfTest
{
    /// <summary>A Gateway over the nodes one (us), two and three (home), with a human on the US relay and one on the
    /// home relay.</summary>
    private sealed class StayHomeBed : IDisposable
    {
        internal const long Station = 9801,
            Yard = 9802,
            Ship = 9803;
        internal const ulong Us = 76561198000000001,
            Eu = 76561198000000002;
        private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Instance;

        internal readonly UnitBed Bed = new();
        internal readonly Dictionary<long, UnitPlace> Places = [];

        // Where each player's body is: the unit it is aboard (0: on foot at X on Node).
        internal readonly Dictionary<ulong, (long Unit, double X, string Node, bool Dead)> Bodies =
        [];
        internal readonly HashSet<string> Down = [];
        internal readonly StringWriter Log = new();
        internal readonly DirectGateway Gateway;
        private readonly CostModel m_model = CostModel.Deployed() with { RegionConfirmSeconds = 2 };
        private DateTime m_clock = DateTime.UtcNow;

        internal StayHomeBed(bool? setting = null)
        {
            Bed.Pass(TimeSpan.FromSeconds(10));
            Bed.Registry.SetHandoverConfig(
                new Dictionary<string, string?>
                {
                    ["unit.placement"] = "true",
                    ["unit.spread"] = "false",
                    ["unit.stayHome"] = setting == false ? "false" : null,
                }
            );
            Gateway = new DirectGateway(
                new GatewayOptions(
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
                )
            );
            typeof(DirectGateway).GetField("_registry", Hidden)!.SetValue(Gateway, Bed.Registry);
            Bed.Registry.HomeFor = Gateway.HomeFor;
            Gateway.TestNodeRegions = new()
            {
                ["one"] = "us",
                ["two"] = GatewayOptions.HomeRegion,
                ["three"] = GatewayOptions.HomeRegion,
            };
            Type sessionType = typeof(DirectGateway).GetNestedType("ClientSession", Hidden)!;
            object clients = Field<object>("_clients");
            foreach (
                (ulong client, string region) in new[]
                {
                    (Us, "us"),
                    (Eu, GatewayOptions.HomeRegion),
                }
            )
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
        }

        internal T Field<T>(string name) =>
            (T)typeof(DirectGateway).GetField(name, Hidden)!.GetValue(Gateway)!;

        internal void Place(long unit, string node, double x, double radius, bool? stays)
        {
            Bed.Registry.CreateUnit(unit, node);
            bool fixedOne = radius > 15;
            Places[unit] = new UnitPlace(x, 0, 0, radius, false, AtRest: true, Static: fixedOne)
            {
                Box = [x - radius / 2, -5, -5, x + radius / 2, 5, 5],
                GridBoxes =
                [
                    [x - radius / 2, -5, -5, x + radius / 2, 5, 5],
                ],
                StayHome = stays,
            };
        }

        internal string At(long unit) =>
            Bed.Registry.UnitOwner(unit) is { Offline: false } row ? row.Owner.Node : "offline";

        internal string? Goes(long unit) => Bed.Registry.UnitOwner(unit)!.Grant?.Target.Node;

        internal string Where() =>
            string.Join(", ", Places.Keys.Select(x => $"{x} {At(x)}")) + ":\n" + Log;

        internal void Logged(Action act)
        {
            Console.SetOut(Log);
            try
            {
                act();
            }
            finally
            {
                Console.SetOut(TextWriter.Null);
            }
        }

        /// <summary>A second: the owners report, placement runs, then the region tier; grants flip at once.</summary>
        internal void Pass(
            int times = 1,
            bool flip = true,
            double seconds = 2,
            string? retires = null
        )
        {
            string[] nodes = [.. new[] { "one", "two", "three" }.Where(x => !Down.Contains(x))];
            for (int i = 0; i < times; i++)
            {
                foreach ((long unit, UnitPlace place) in Places)
                    if (Bed.Registry.UnitOwner(unit) is { Offline: false } row)
                        Bed.Beat(
                            row.Owner.Node,
                            new UnitReport(unit, UnitReport.Sim, row.Epoch, Place: place)
                        );
                Bed.Pass(TimeSpan.FromSeconds(1));
                foreach (string node in nodes)
                    Bed.Registry.ReportCharacters(
                        node,
                        Bed.Nodes[node].Epoch,
                        [
                            .. Bodies
                                .Where(x =>
                                    (x.Value.Unit != 0 ? At(x.Value.Unit) : x.Value.Node) == node
                                )
                                .Select(x => new CharacterUnitReport(
                                    x.Key,
                                    (long)(x.Key % 100000) + 1,
                                    x.Value.Dead ? 0 : (long)(x.Key % 100000) + 500000,
                                    x.Value.Unit,
                                    true,
                                    x.Value.Dead,
                                    false,
                                    Bed.NowMs,
                                    x.Value.Unit != 0 ? Places[x.Value.Unit].X : x.Value.X,
                                    0,
                                    0,
                                    0,
                                    false
                                )),
                        ]
                    );
                Array reports = Reports(nodes);
                Field<Dictionary<long, DateTime>>("_unitAsked").Clear();
                m_clock = m_clock.AddSeconds(seconds);
                Logged(() =>
                {
                    Call("PlaceUnits", reports);
                    Call("UnitRegionPass", reports, m_model, m_clock);
                });
                if (flip)
                    Flip();
            }
        }

        internal void Flip()
        {
            foreach (long unit in Places.Keys)
                if (Bed.Registry.UnitOwner(unit) is { Grant: { } grant })
                    Bed.Beat(
                        grant.Target.Node,
                        new UnitReport(unit, UnitReport.Sim, grant.Epoch, Place: Places[unit])
                    );
        }

        internal void Call(string name, params object[] arguments) =>
            typeof(DirectGateway).GetMethod(name, Hidden)!.Invoke(Gateway, arguments);

        private Array Reports(string[] nodes)
        {
            Type served = typeof(DirectGateway).GetNestedType(
                "ServedNode",
                BindingFlags.NonPublic
            )!;
            Type pair = typeof(ValueTuple<,>).MakeGenericType(served, typeof(PartitionReport));
            Array reports = Array.CreateInstance(pair, nodes.Length);
            for (int i = 0; i < nodes.Length; i++)
                reports.SetValue(
                    Activator.CreateInstance(
                        pair,
                        Activator.CreateInstance(
                            served,
                            nodes[i],
                            Bed.Nodes[nodes[i]].Epoch,
                            "",
                            null
                        ),
                        new PartitionReport(3000, 1000, 0)
                    ),
                    i
                );
            return reports;
        }

        internal void Offline(long unit)
        {
            UnitRow row = Bed.Registry.UnitOwner(unit)!;
            string node = row.Owner.Node;
            UnitPlace place = Places[unit];
            long unload = Bed.Registry.UnloadUnit(unit);
            Bed.Beat(node, new UnitReport(unit, UnitReport.Sim, row.Epoch, Handled: row.Epoch));
            Bed.Registry.SaveUnit(
                unit,
                node,
                Bed.Nodes[node].Epoch,
                9,
                DateTime.UtcNow.Ticks,
                1,
                [1],
                sphere: [place.X, 0, 0, place.Radius],
                rest: new UnitRestFacts(place.Box!, true, place.Static, place.GridBoxes)
            );
            Bed.Beat(
                node,
                new UnitReport(unit, UnitReport.Parked, row.Epoch, Offer: new UnitOffer(unload, 9))
            );
        }

        public void Dispose()
        {
            Gateway.Dispose();
            Bed.Dispose();
        }
    }

    private static void TestUnitStayHome()
    {
        DateTime now = DateTime.UtcNow;
        var done = new DirectGateway.BodylessTry("one", 1, now.AddSeconds(-2), Task.CompletedTask);
        DirectGateway.BodylessTry running = done with { Task = new TaskCompletionSource().Task };
        if (
            DirectGateway.MovedJustNow(null, "one", now)
            // The move off the same node 2 s ago failed. Off another one it is the player's next choice.
            || !DirectGateway.MovedJustNow(done, "one", now)
            || DirectGateway.MovedJustNow(done, "one", now.AddSeconds(4))
            || DirectGateway.MovedJustNow(done, "two", now)
            || !DirectGateway.MovedJustNow(running, "two", now.AddSeconds(60))
        )
            throw new InvalidOperationException(
                "stay-home: when a dead player's session moves again"
            );
        const long station = StayHomeBed.Station,
            yard = StayHomeBed.Yard,
            ship = StayHomeBed.Ship;
        const ulong us = StayHomeBed.Us,
            eu = StayHomeBed.Eu;
        foreach (string setting in new[] { "undeclared", "off", "on" })
        {
            bool on = setting == "on";
            bool? stays = setting == "undeclared" ? null : true;
            string run = "";
            StayHomeBed Bed(string name)
            {
                run = $"{setting}, {name}: ";
                return new StayHomeBed(setting == "off" ? false : null);
            }
            void Check(bool value, StayHomeBed bed, string what)
            {
                if (!value)
                    throw new InvalidOperationException($"stay-home: {run}{what}: {bed.Where()}");
            }

            using (StayHomeBed bed = Bed("a US player respawns at the station"))
            {
                bed.Place(station, "two", 0, 50, stays);
                bed.Place(yard, "two", 108, 50, stays);
                bed.Pass();
                (string node, DateTime? until) = ("", null);
                bed.Logged(() => (node, until) = bed.Gateway.SummonHome(station, "one", null));
                Check(
                    node == (on ? "two" : "one") && until != null,
                    bed,
                    "the summons goes to " + node
                );
                bed.Pass();
                Check(bed.At(station) == (on ? "two" : "one"), bed, "the station");
                Check(
                    bed.At(yard) == (on ? "two" : "one"),
                    bed,
                    "its shipyard, a respawn neighbor"
                );
                // A remote use from the US asks for the shipyard alone.
                bed.Logged(() => bed.Gateway.SummonHome(yard, "one", "remote use"));
                bed.Pass();
                Check(bed.At(yard) == (on ? "two" : "one"), bed, "a remote use of the shipyard");
            }

            using (StayHomeBed bed = Bed("a player of the other home node respawns at the station"))
            {
                bed.Place(station, "two", 0, 50, stays);
                bed.Place(yard, "two", 108, 50, stays);
                bed.Bodies[us] = (station, 0, "", false);
                bed.Pass();
                (string node, DateTime? until) = ("", null);
                bed.Logged(() => (node, until) = bed.Gateway.SummonHome(station, "three", ""));
                Check(
                    node == (on ? "two" : "three") && until != null,
                    bed,
                    "the summons goes to " + node
                );
                bed.Pass();
                Check(
                    bed.At(station) == (on ? "two" : "three")
                        && bed.At(yard) == (on ? "two" : "three"),
                    bed,
                    "the station and its shipyard"
                );
                // A remote use still brings it inside the region.
                bed.Logged(() => bed.Gateway.SummonHome(yard, "three", "remote use"));
                bed.Pass();
                Check(bed.At(yard) == "three", bed, "a remote use of the shipyard");
            }

            // SE-3098: any unit in the player's own region, declared or not. The rule has the switch of the others.
            bool goes = setting != "off";
            foreach (
                (
                    string what,
                    bool stay,
                    ulong player,
                    string asking,
                    Action<StayHomeBed> before
                ) in new (string, bool, ulong, string, Action<StayHomeBed>)[]
                {
                    ("its base in the US", goes, us, "two", _ => { }),
                    (
                        "its base in the US, whose node retires",
                        false,
                        us,
                        "two",
                        bed => bed.Bed.Registry.BeginRetiring(["one"], "test")
                    ),
                    (
                        "its base in the US, whose node serves no units",
                        false,
                        us,
                        "two",
                        bed =>
                        {
                            bed.Down.Add("one");
                            bed.Pass();
                            bed.Down.Clear();
                        }
                    ),
                    (
                        "its base in the US, whose node is held in a link loss",
                        false,
                        us,
                        "two",
                        bed =>
                            bed.Call(
                                "FindHomeNodes",
                                bed.Bed.Registry.Units(),
                                new HashSet<string> { "one", "two", "three" },
                                new HashSet<string>(),
                                new HashSet<string> { "one" }
                            )
                    ),
                    ("a base in the US as a player of the EU", false, eu, "two", _ => { }),
                    // SE-3377: someone else is there.
                    (
                        "a base in the US with a player aboard as a player of the EU",
                        goes,
                        eu,
                        "two",
                        bed =>
                        {
                            bed.Bodies[us] = (ship, 0, "", false);
                            bed.Pass();
                        }
                    ),
                    (
                        "a base in the US with a dead player aboard as a player of the EU",
                        false,
                        eu,
                        "two",
                        bed =>
                        {
                            bed.Bodies[us] = (ship, 0, "", true);
                            bed.Pass();
                        }
                    ),
                }
            )
                using (StayHomeBed bed = Bed("a dead player in the EU selects " + what))
                {
                    bed.Place(ship, "one", 0, 50, null);
                    // 8 m from it, a respawn neighbor.
                    bed.Place(yard, "one", 108, 50, null);
                    // Alive for the Gateway, so it starts no session move: the nodes of this bed have no control port.
                    bed.Bodies[player] = (0, 90000, asking, false);
                    bed.Pass();
                    before(bed);
                    (string node, DateTime? until) = ("", null);
                    bed.Logged(() =>
                        (node, until) = bed.Gateway.SummonHome(ship, asking, null, player)
                    );
                    Check(
                        node == (stay ? "one" : asking) && until != null,
                        bed,
                        "the summons goes to " + node
                    );
                    bed.Pass();
                    Check(bed.At(ship) == node, bed, "the base");
                    Check(bed.At(yard) == node, bed, "its neighbor");
                }

            using (StayHomeBed bed = Bed("other requests for a base in the US"))
            {
                bed.Place(ship, "one", 0, 50, null);
                bed.Pass();
                (string node, DateTime? _) = bed.Gateway.SummonHome(ship, "two", "remote use", us);
                Check(node == "two", bed, "a remote use brings it");
                (node, _) = bed.Gateway.SummonHome(ship, "two", null);
                Check(node == "two", bed, "a respawn of an unknown player brings it");
                bed.Place(yard, "two", 9000, 50, null);
                (node, _) = bed.Gateway.SummonHome(yard, "three", null, eu);
                Check(node == "three", bed, "inside the region it comes");
                (node, _) = bed.Gateway.SummonHome(yard, "one", null, us);
                Check(node == "one", bed, "a base of the other region comes");
                bed.Offline(ship);
                (node, _) = bed.Gateway.SummonHome(ship, "two", null, us);
                Check(node == "two", bed, "an offline base loads at the player");
            }

            using (StayHomeBed bed = Bed("a US player is aboard longer than confirm and dwell"))
            {
                bed.Place(station, "two", 0, 50, stays);
                bed.Bodies[us] = (station, 0, "", false);
                bed.Pass(5);
                Check(bed.At(station) == (on ? "two" : "one"), bed, "the region tier");
                Check(
                    bed.Log.ToString().Contains("it stays in the home region") == on,
                    bed,
                    "the log says why"
                );
            }

            using (StayHomeBed bed = Bed("a US player nears the offline station"))
            {
                bed.Place(station, "two", 0, 50, stays);
                // A ship that rests on the station.
                bed.Place(ship, "two", 31, 10, null);
                bed.Bodies[eu] = (0, 90000, "two", false);
                bed.Pass();
                bed.Offline(station);
                bed.Offline(ship);
                Check(
                    bed.At(station) == "offline" && bed.At(ship) == "offline",
                    bed,
                    "both are parked"
                );
                bed.Bodies[us] = (0, 900, "one", false);
                bed.Pass();
                Check(bed.At(station) == "one" != on, bed, "the station loads");
                Check(bed.At(ship) == bed.At(station), bed, "the ship on it loads there too");
                bed.Pass(5);
                Check(bed.At(station) == "one" != on, bed, "the US player pulls it");
                if (on)
                    Check(
                        bed.Bed.Registry.UnitOwner(station)!.Unload == 0
                            && !bed.Field<Dictionary<long, DateTime>>("_unitIdleSince")
                                .ContainsKey(station),
                        bed,
                        "the US player keeps it loaded"
                    );
            }

            using (StayHomeBed bed = Bed("the station is abroad"))
            {
                bed.Place(station, "one", 0, 50, stays);
                bed.Bodies[us] = (station, 0, "", false);
                bed.Pass();
                bed.Pass(3);
                Check(bed.At(station) == "one" != on, bed, "it goes home once");
                bed.Pass(10);
                Check(
                    bed.Log.ToString().Split($"unit {station} granted to").Length == (on ? 2 : 1),
                    bed,
                    "and stays"
                );
            }

            using (StayHomeBed bed = Bed("a US ship docks"))
            {
                bed.Place(station, "two", 0, 50, stays);
                bed.Place(ship, "one", 80, 10, null);
                bed.Bodies[us] = (ship, 0, "", false);
                bed.Pass();
                // Both at rest 35 m apart: the ship comes over before it moves.
                bed.Pass(3);
                Check(
                    bed.At(ship) == (on ? "two" : "one") && bed.At(station) == (on ? "two" : "one"),
                    bed,
                    "both on one node"
                );
                // Past the dwell the region tier wants the ship back: not while it is there.
                bed.Pass(5, seconds: 300);
                Check(bed.At(ship) == (on ? "two" : "one"), bed, "it stays while it is there");
                bed.Places[ship] = bed.Places[ship] with
                {
                    X = 20000,
                    Box = [19995, -5, -5, 20005, 5, 5],
                    GridBoxes =
                    [
                        [19995, -5, -5, 20005, 5, 5],
                    ],
                };
                bed.Field<System.Collections.IDictionary>("_unitContacts").Clear();
                bed.Pass(5, seconds: 300);
                Check(bed.At(ship) == "one", bed, "after leaving it goes home");
                Check(bed.At(station) == (on ? "two" : "one"), bed, "without the station");
            }

            using (StayHomeBed bed = Bed("a ship lands on it, held in the US by a summons"))
            {
                bed.Place(station, "two", 0, 50, stays);
                bed.Place(ship, "one", 30, 10, null);
                bed.Bodies[us] = (ship, 0, "", false);
                bed.Pass();
                bed.Logged(() => bed.Gateway.SummonHome(ship, "one", "remote use"));
                bed.Pass(3);
                Check(bed.At(ship) == "one", bed, "the ship is held");
                Check(bed.At(station) == (on ? "two" : "one"), bed, "the station");
            }

            using (StayHomeBed bed = Bed("no home node serves"))
            {
                bed.Place(station, "two", 0, 50, stays);
                bed.Bodies[eu] = (0, 90000, "one", false);
                bed.Pass();
                bed.Offline(station);
                bed.Down.UnionWith(["two", "three"]);
                bed.Bodies[us] = (0, 900, "one", false);
                bed.Pass(2);
                Check(bed.At(station) == "one", bed, "a US node takes it");
                bed.Down.Clear();
                bed.Pass(2);
                Check(bed.At(station) == "one" != on, bed, "home again once a node serves");
            }

            using (StayHomeBed bed = Bed("its node is swapped"))
            {
                bed.Place(station, "two", 0, 50, stays);
                bed.Bodies[us] = (0, 900, "one", false);
                bed.Pass(flip: false);
                bed.Bed.Registry.BeginRetiring(["two"], "test");
                Check(bed.Bed.Registry.IsRetiring("two"), bed, "the node retires");
                bed.Pass(3);
                Check(bed.At(station) == (on ? "three" : "one"), bed, "where it goes");
            }

            using (StayHomeBed bed = Bed("a pin"))
            {
                bed.Place(station, "two", 0, 50, stays);
                bed.Pass();
                bed.Gateway.PinUnit(station, "one");
                bed.Pass(2);
                Check(bed.At(station) == "one", bed, "an administrator's pin wins");
                bed.Gateway.PinUnit(station, null);
                bed.Pass(2);
                Check(bed.At(station) == "one" != on, bed, "without it");
            }

            using (StayHomeBed bed = Bed("a US player left aboard it in the US and joins"))
            {
                bed.Place(station, "one", 0, 50, stays);
                bed.Bodies[us] = (station, 0, "", false);
                bed.Down.UnionWith(["two", "three"]);
                bed.Pass();
                bed.Offline(station);
                bed.Down.Clear();
                bed.Places.Remove(station);
                bed.Bodies.Clear();
                typeof(DirectGateway)
                    .GetField("_homeNodes", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .SetValue(bed.Gateway, on ? new[] { "two" } : []);
                try
                {
                    bed.Bed.Registry.ResolveClientRoute(us);
                }
                catch (RegistryBusyException) { }
                Check(bed.At(station) == (on ? "two" : "one"), bed, "the join loads it");
            }

            using (StayHomeBed bed = Bed("a restart"))
            {
                bed.Place(station, "two", 0, 50, stays);
                bed.Pass();
                bed.Places[station] = bed.Places[station] with { StayHome = null };
                bed.Pass();
                bed.Bed.Reopen();
                Check(
                    bed.Bed.Registry.UnitOwner(station)!.StayHome == (stays == true),
                    bed,
                    "the row keeps the declaration"
                );
            }
        }
    }
}
