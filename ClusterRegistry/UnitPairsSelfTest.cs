using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace ClusterRegistry;

/// <summary>
/// SE-3060: Delta Station's unit went back to the US with a region move and its shipyard's unit stayed in the EU, where
/// a bot's ship was parked 42 m from it, so the Shipyard Console refused everything. A unit that a plugin declares to
/// belong to another one now goes where that one is (<c>UnitPairs.cs</c>).
/// </summary>
internal static partial class SelfTest
{
    private static void TestUnitPairs()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("unit-pairs: " + what);
        }
        static UnitPlace At(double x, double radius, long keepWith, params long[] grids) =>
            new(x, 0, 0, radius, false, AtRest: true, Static: true)
            {
                Box = [x - 30, -30, -30, x + 30, 30, 30],
                ViewGrids = grids,
                KeepWith = keepWith,
            };

        // The map alone: unit 1 has the grids 11 and 12, unit 2 belongs with grid 12.
        static string Map(Dictionary<long, long> known, params (long Unit, UnitPlace? Place)[] all)
        {
            var places = all.ToDictionary(x => x.Unit, x => x.Place);
            return string.Join(
                " ",
                DirectGateway
                    .UnitLeaders(places.Keys, unit => places[unit], known)
                    .OrderBy(x => x.Key)
                    .Select(x => $"{x.Key}>{x.Value}")
            );
        }
        UnitPlace leads = At(0, 50, 0, 11, 12);
        Check(Map([], (1, leads), (2, At(100, 50, 12, 21))) == "2>1", "a pair by grid");
        Check(
            Map([], (1, leads), (2, At(100, 50, 99, 21))) == "",
            "a grid that no loaded unit has makes no pair"
        );
        Check(Map([], (1, At(0, 50, 12, 11, 12))) == "", "a unit does not belong with itself");
        Check(
            Map([], (1, At(0, 50, 21, 11)), (2, At(100, 50, 11, 21))) == "",
            "two units that name each other are on their own"
        );
        Check(
            Map([], (1, leads), (2, At(100, 50, 12, 21)), (3, At(200, 50, 21, 31))) == "2>1",
            "a follower leads nobody"
        );
        Dictionary<long, long> last = new() { [2] = 1 };
        Check(
            Map(last, (1, null), (2, At(100, 50, 12, 21))) == "2>1"
                && Map(last, (1, leads), (2, null)) == "2>1"
                && Map(last, (2, At(100, 50, 12, 21))) == ""
                && Map(last, (1, leads), (2, At(100, 50, 0, 21))) == "",
            "a pair outlasts a flip's missing place, but neither an unload nor the end of the declaration"
        );

        // The night at Delta Station. Node "one" is in the US, "two" in the EU.
        foreach (bool job in new[] { false, true })
        foreach (string setting in new[] { "undeclared", "off", "on" })
        {
            string run = $"{setting}{(job ? ", a job running" : "")}: ";
            using var bed = new UnitBed();
            GatewayRegistry registry = bed.Registry;
            bed.Pass(TimeSpan.FromSeconds(10));
            registry.SetHandoverConfig(
                new Dictionary<string, string?>
                {
                    ["unit.placement"] = "true",
                    ["unit.keepWith"] = setting == "off" ? "false" : null,
                }
            );
            const long station = 9701,
                yard = 9702,
                police = 9703,
                away = 9704,
                table = 97011;
            const ulong human = 76561198000000001,
                bot = 76561202000008010;
            var places = new Dictionary<long, UnitPlace>
            {
                [station] = At(0, 50, 0, 97010, table),
                [yard] = At(108, 50, setting == "undeclared" ? 0 : table, 97020) with
                {
                    BlockedBy = job ? "octahedron/shipyard" : null,
                },
                // A bot's ship, 42 m from the shipyard.
                [police] = new(210, 0, 0, 10, true, AtRest: true)
                {
                    Box = [204, -6, -6, 216, 6, 6],
                    ViewGrids = [97030],
                },
            };
            registry.CreateUnit(station, "one");
            registry.CreateUnit(yard, "one");
            registry.CreateUnit(police, "two");
            string NodeOf(long unit) => registry.UnitOwner(unit)!.Owner.Node;
            string? GrantOf(long unit) => registry.UnitOwner(unit)!.Grant?.Target.Node;
            long humanAt = station;
            void Report()
            {
                foreach ((long unit, UnitPlace place) in places)
                    if (registry.UnitOwner(unit) is { Offline: false } row)
                        bed.Beat(
                            row.Owner.Node,
                            new UnitReport(unit, UnitReport.Sim, row.Epoch, Place: place)
                        );
                bed.Pass(TimeSpan.FromSeconds(1));
                foreach (string node in new[] { "one", "two" })
                    registry.ReportCharacters(
                        node,
                        bed.Nodes[node].Epoch,
                        [
                            .. new[] { (Client: human, Unit: humanAt), (Client: bot, Unit: police) }
                                .Where(x => NodeOf(x.Unit) == node)
                                .Select(x => new CharacterUnitReport(
                                    x.Client,
                                    (long)(x.Client % 100000) + 1,
                                    (long)(x.Client % 100000) + 500000,
                                    x.Unit,
                                    true,
                                    false,
                                    false,
                                    bed.NowMs,
                                    places[x.Unit].X,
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
            T Field<T>(string name) =>
                (T)typeof(DirectGateway).GetField(name, flags)!.GetValue(gateway)!;
            typeof(DirectGateway).GetField("_registry", flags)!.SetValue(gateway, registry);
            gateway.TestNodeRegions = new() { ["one"] = "us", ["two"] = GatewayOptions.HomeRegion };
            // The human's world-ready session on the US relay. The bot comes in through the EU, as on live.
            Type sessionType = typeof(DirectGateway).GetNestedType("ClientSession", flags)!;
            object clients = Field<object>("_clients");
            foreach (
                (ulong client, string region) in new[]
                {
                    (human, "us"),
                    (bot, GatewayOptions.HomeRegion),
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
            Type served = typeof(DirectGateway).GetNestedType(
                "ServedNode",
                BindingFlags.NonPublic
            )!;
            Type pairType = typeof(ValueTuple<,>).MakeGenericType(served, typeof(PartitionReport));
            string[] nodes = ["one", "two"];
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
                        new PartitionReport(3000, 1000, 0)
                    ),
                    i
                );
            MethodInfo placeUnits = typeof(DirectGateway).GetMethod("PlaceUnits", flags)!;
            MethodInfo regionPass = typeof(DirectGateway).GetMethod("UnitRegionPass", flags)!;
            var asked = Field<Dictionary<long, DateTime>>("_unitAsked");
            var summons = Field<System.Collections.Concurrent.ConcurrentDictionary<
                long,
                (string Node, DateTime Until)
            >>("_unitSummons");
            CostModel model = CostModel.Deployed() with { RegionConfirmSeconds = 2 };
            DateTime clock = DateTime.UtcNow;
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
            void Flip()
            {
                foreach (long unit in places.Keys)
                    if (registry.UnitOwner(unit) is { Grant: { } grant })
                        bed.Beat(
                            grant.Target.Node,
                            new UnitReport(unit, UnitReport.Sim, grant.Epoch, Place: places[unit])
                        );
            }
            void Pass(bool tier = false)
            {
                Report();
                asked.Clear(); // the passes are seconds apart on the bed's clock only
                clock = clock.AddSeconds(2);
                Logged(() =>
                {
                    placeUnits.Invoke(gateway, [reports]);
                    if (tier)
                        regionPass.Invoke(gateway, [reports, model, clock]);
                });
            }
            string Where() => $"station {NodeOf(station)}, shipyard {NodeOf(yard)}:\n{log}";

            // 01:03: a player of the EU respawns at the station.
            Pass();
            Logged(() => gateway.SummonUnit(station, "two"));
            Pass();
            Flip();
            Check(
                NodeOf(station) == "two" && NodeOf(yard) == "two",
                run + "the respawn takes both to the EU: " + Where()
            );
            // 90 s later the summons is over. 01:05: the region tier takes the station home, a human of the US aboard.
            summons.Clear();
            for (int i = 0; i < 3; i++)
                Pass(tier: true);
            Check(
                GrantOf(station) == "one"
                    && log.ToString().Contains($"Region move: unit {station}"),
                run + "the region tier takes the station back to the US: " + Where()
            );
            Flip();
            for (int i = 0; i < 3; i++)
            {
                Pass(tier: true);
                Flip();
            }
            if (setting != "on")
            {
                Check(
                    NodeOf(station) == "one" && NodeOf(yard) == "two",
                    run + "as on live, the bot's ship keeps the shipyard in the EU: " + Where()
                );
                continue;
            }
            Check(
                NodeOf(station) == "one" && NodeOf(yard) == "one",
                run + "the shipyard follows its station: " + Where()
            );

            // Nothing takes the shipyard alone: not the bot beside it, not a summons for a remote use of it.
            for (int i = 0; i < 3; i++)
                Pass(tier: true);
            Check(
                GrantOf(station) == null && GrantOf(yard) == null,
                run + "the two stay together: " + Where()
            );
            Logged(() => gateway.SummonUnit(yard, "two", "remote use"));
            Pass();
            Check(
                GrantOf(station) == "two" && GrantOf(yard) == "two",
                run + "a remote use of the shipyard takes the station along: " + Where()
            );
            Flip();
            summons.Clear();

            // A human of the US stands on the shipyard, nobody on the station: the player counts as the station's.
            humanAt = yard;
            clock = clock.AddSeconds(700); // past the dwell of the first region move
            for (int i = 0; i < 3; i++)
                Pass(tier: true);
            Check(
                GrantOf(station) == "one",
                run + "a player aboard the shipyard takes the station home: " + Where()
            );
            Flip();
            Pass();
            Flip();
            Check(NodeOf(yard) == "one", run + "and the shipyard follows: " + Where());

            // An administrator's pin wins, and a pair apart for a minute is logged once, as is its end.
            humanAt = station;
            gateway.PinUnit(yard, "two");
            Pass();
            Flip();
            Pass();
            Check(NodeOf(yard) == "two", run + "an administrator's pin parts the two: " + Where());
            var apart = Field<Dictionary<long, (DateTime Since, bool Logged)>>("_unitApartSince");
            Check(
                apart.ContainsKey(yard) && !log.ToString().Contains("WARNING"),
                run + "no warning at once: " + Where()
            );
            apart[yard] = (DateTime.UtcNow - TimeSpan.FromSeconds(61), false);
            Pass();
            Pass();
            Check(
                log.ToString()
                    .Split($"WARNING: Unit placement: unit {yard} on two has been apart")
                    .Length == 2,
                run + "one warning after a minute: " + Where()
            );
            gateway.PinUnit(yard, null);
            Pass();
            Flip();
            Pass();
            Check(
                NodeOf(yard) == "one"
                    && log.ToString().Contains($"unit {yard} is with unit {station} on one again"),
                run + "without the pin the shipyard comes back: " + Where()
            );

            // Everybody leaves. The station of a shipyard with a job stays loaded, else its queue stops.
            registry.CreateUnit(away, "one");
            places[away] = places[police] with { X = 40000, Box = null, ViewGrids = [97040] };
            places[police] = places[police] with { X = 20000, Box = null };
            humanAt = away;
            Pass();
            var idle = Field<Dictionary<long, DateTime>>("_unitIdleSince");
            foreach (long unit in new[] { station, yard })
                if (idle.ContainsKey(unit))
                    idle[unit] = DateTime.UtcNow - TimeSpan.FromSeconds(600);
            Pass();
            Check(
                registry.UnitOwner(station)!.Unload != 0 == !job
                    && registry.UnitOwner(yard)!.Unload == 0,
                run + "only a job keeps the station loaded with nobody near: " + Where()
            );
            Pass();
            foreach (long unit in new[] { yard })
                if (idle.ContainsKey(unit))
                    idle[unit] = DateTime.UtcNow - TimeSpan.FromSeconds(600);
            Pass();
            Check(
                registry.UnitOwner(yard)!.Unload != 0 == !job,
                run + "the shipyard unloads after its station: " + Where()
            );
        }
    }
}
