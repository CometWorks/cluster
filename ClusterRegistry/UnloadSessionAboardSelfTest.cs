using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace ClusterRegistry;

/// <summary>
/// SE-3019: a ship with its connected pilot aboard was unloaded by placement, twice on a two-region test cluster.
/// The players' places name a player only once its client controls the body, so for placement a pilot who rejoined
/// aboard was near nothing until then.
///
/// - A node started to retire while the client loaded aboard. The ship waited (SE-3010), and in the second the client
///   was world-ready it was ordered to unload. The node closed after the drain's patience, before the ship was
///   parked, and the client lost its link.
/// - A node started to retire seconds before the rejoin. The unload was ordered with nobody connected, was never
///   withdrawn and blocked the grant to the drain's receiver, so the ship parked under its pilot 2.5 minutes after
///   the client was ready and loaded again on another node.
///
/// Now a unit with a connected player's living body aboard is never unloaded. On a retiring node it goes to the
/// drain's receiver by a grant, which drops a pending unload; while the client still loads, a pending unload is
/// withdrawn and the unit waits.
/// </summary>
internal static partial class SelfTest
{
    private static void TestUnloadSessionAboard()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("unload-session-aboard: " + what);
        }

        // The rule. The ship is on "one", which retires; "two" is the drain's receiver. It did not take the ship without
        // a player (SE-3231), so the ship unloads.
        var served = new HashSet<string> { "one", "two" };
        var here = new UnitPlace(0, 0, 0, 50, false);
        DirectGateway.UnitDecision Placed(
            UnitRow row,
            params DirectGateway.PlayerPlace[] players
        ) =>
            DirectGateway.DecideUnit(
                row,
                here,
                null,
                players,
                served,
                5000,
                null,
                TimeSpan.FromSeconds(120),
                ownerRetiring: true,
                drainTo: "two",
                drainRefused: true
            );
        DirectGateway.UnitDecision Aboard(
            UnitRow row,
            DirectGateway.UnitDecision decision,
            bool ownerRetiring = true,
            string? drainTo = "two",
            bool idleUnload = false,
            bool loadingWaits = false
        ) =>
            DirectGateway.DecideSessionAboard(
                row,
                decision,
                ownerRetiring,
                drainTo,
                idleUnload,
                loadingWaits
            );
        UnitRow loaded = PlacedRow();
        UnitRow pending = PlacedRow();
        pending.Unload = 1;

        // Second sighting: the client is world-ready and no place names its player yet.
        DirectGateway.UnitDecision unseen = Placed(loaded);
        Check(
            unseen.Move == DirectGateway.UnitMove.Unload,
            "without a player's place, a retiring node's unit is asked to unload"
        );
        Check(
            Aboard(loaded, unseen) is { Move: DirectGateway.UnitMove.Grant, Node: "two" },
            "with a connected player aboard it is granted to the drain's receiver instead"
        );
        Check(
            Aboard(loaded, unseen, loadingWaits: true) == unseen
                && DirectGateway.LoadingKeeps(unseen, false, true),
            "while the client loads, the unload is left to the loading hold, which refuses it"
        );
        Check(
            Aboard(loaded, unseen, drainTo: null).Move == DirectGateway.UnitMove.None
                && Aboard(loaded, unseen, drainTo: "one").Move == DirectGateway.UnitMove.None,
            "with no receiver the unit stays loaded on its node"
        );

        // First sighting: the unload was ordered before the client connected.
        Check(
            Placed(pending).Move == DirectGateway.UnitMove.None,
            "a pending unload of a retiring node's unit goes on while no player is near"
        );
        Check(
            Aboard(pending, default, loadingWaits: true).Move == DirectGateway.UnitMove.Keep,
            "the pending unload is withdrawn while the client aboard loads: the owner must not park the unit"
        );
        Check(
            Aboard(pending, default) is { Move: DirectGateway.UnitMove.Grant, Node: "two" },
            "once the client is world-ready the unit is granted to the drain's receiver, unload pending or not"
        );
        Check(
            Aboard(pending, default, drainTo: null).Move == DirectGateway.UnitMove.Keep,
            "with no receiver the pending unload is withdrawn"
        );
        Check(
            Placed(pending, Player("one", 100))
                is { Move: DirectGateway.UnitMove.Grant, Node: "two" },
            "a player of the retiring node near the unit gets it to the drain's receiver, unload pending or not"
        );

        // A node that stays.
        var idleAsk = new DirectGateway.UnitDecision(DirectGateway.UnitMove.Unload, null, "idle");
        Check(
            Aboard(loaded, idleAsk, ownerRetiring: false, drainTo: null).Move
                == DirectGateway.UnitMove.None
                && Aboard(
                    loaded,
                    new DirectGateway.UnitDecision(DirectGateway.UnitMove.Idle),
                    ownerRetiring: false,
                    drainTo: null
                ).Move == DirectGateway.UnitMove.None,
            "a unit with a connected player aboard is not unloaded for idleness and does not count as idle"
        );
        Check(
            Aboard(pending, default, ownerRetiring: false, drainTo: null, idleUnload: true).Move
                == DirectGateway.UnitMove.Keep,
            "its pending idle unload is withdrawn"
        );
        Check(
            Aboard(pending, default, ownerRetiring: false, drainTo: null).Move
                == DirectGateway.UnitMove.None,
            "an administrator's unload on a node that stays is not withdrawn"
        );
        var toThree = new DirectGateway.UnitDecision(DirectGateway.UnitMove.Grant, "three", "x");
        UnitRow granted = PlacedRow();
        granted.Grant = new UnitGrant(new UnitNode("two", 1), 2);
        Check(
            Aboard(pending, toThree) == toThree && Aboard(granted, unseen) == unseen,
            "a grant already decided or in flight stands"
        );

        // The placement pass, both sightings. "three" retires with two ships on it, each with a pilot's body aboard.
        // The nodes report those bodies as not online: the clients do not control them yet, so no place names them.
        using var bed = new UnitBed();
        GatewayRegistry registry = bed.Registry;
        bed.Pass(TimeSpan.FromSeconds(10));
        registry.SetHandoverConfig(
            new Dictionary<string, string?>
            {
                ["unit.placement"] = "true",
                ["unit.wakeMeters"] = "3000",
            }
        );
        const long loading = 9901,
            early = 9902;
        const ulong loader = 991,
            returner = 992;
        var at = new Dictionary<long, (ulong Client, double X)>
        {
            [loading] = (loader, 0),
            [early] = (returner, 50000),
        };
        void Report()
        {
            bed.Pass(TimeSpan.FromSeconds(1));
            foreach ((long unit, (ulong client, double x)) in at)
            {
                if (registry.UnitOwner(unit) is not { Offline: false } row)
                    continue;
                string node = row.Owner.Node;
                bed.Beat(
                    node,
                    new UnitReport(
                        unit,
                        UnitReport.Sim,
                        row.Epoch,
                        Place: new UnitPlace(x, 0, 0, 50, false)
                    )
                );
                registry.ReportCharacters(
                    node,
                    bed.Nodes[node].Epoch,
                    [
                        new CharacterUnitReport(
                            client,
                            (long)client,
                            5000 + (long)client,
                            unit,
                            false,
                            false,
                            false,
                            bed.NowMs,
                            x,
                            0,
                            0,
                            0,
                            false
                        ),
                    ]
                );
            }
        }
        foreach (long unit in at.Keys)
            registry.CreateUnit(unit, "three");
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
        var unitAsked =
            (Dictionary<long, DateTime>)
                typeof(DirectGateway).GetField("_unitAsked", flags)!.GetValue(gateway)!;
        var log = new StringWriter();
        void Pass()
        {
            unitAsked.Clear(); // the passes of this test are not 10 s apart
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
        // A session of the client, admitted and loading the world; Ready makes it world-ready.
        Type sessionType = typeof(DirectGateway).GetNestedType("ClientSession", flags)!;
        object clients = typeof(DirectGateway).GetField("_clients", flags)!.GetValue(gateway)!;
        object Connect(ulong client)
        {
            object session = Activator.CreateInstance(
                sessionType,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                [client, new IPEndPoint(IPAddress.Loopback, 1), null],
                null
            )!;
            FieldInfo channel = sessionType.GetField("Client")!;
            channel.SetValue(
                session,
                RuntimeHelpers.GetUninitializedObject(typeof(DirectClientChannel))
            );
            sessionType.GetField("ConnectedAt")!.SetValue(session, DateTimeOffset.UtcNow);
            clients.GetType().GetMethod("TryAdd")!.Invoke(clients, [client, session]);
            return session;
        }
        void Ready(object session) => sessionType.GetField("WorldReady")!.SetValue(session, true);
        UnitRow Row(long unit) => registry.UnitOwner(unit)!;

        // The first ship's pilot is loading aboard when the node starts to retire; the second ship's pilot has not
        // connected yet.
        object loaderSession = Connect(loader);
        registry.BeginRetiring(["three"], "self-test rotation");
        // SE-3231: a unit nobody is near goes to the drain's receiver, and unloads only when that one did not take it.
        (
            (HashSet<long>)
                typeof(DirectGateway).GetField("_unitDrainFailed", flags)!.GetValue(gateway)!
        ).UnionWith(at.Keys);
        Pass();
        Pass();
        long asked = Row(early).Unload;
        Check(
            asked != 0 && log.ToString().Contains($"unit {early} unloaded (unload {asked})"),
            "with nobody connected, the retiring node's ship is asked to unload:\n" + log
        );
        Check(
            Row(loading) is { Unload: 0, Grant: null, Offline: false }
                && log.ToString()
                    .Contains(
                        $"unit {loading} stays on three while a client aboard loads the world"
                    ),
            "the ship with a loading client aboard waits (SE-3010):\n" + log
        );

        // First sighting: the pilot connects and loads aboard the ship whose unload is pending.
        object returnerSession = Connect(returner);
        Pass();
        Check(
            Row(early) is { Unload: 0, Grant: null, Offline: false }
                && log.ToString()
                    .Contains(
                        $"unit {early} kept loaded (unload {asked} withdrawn): a connected player is aboard"
                    ),
            "the pending unload is withdrawn once the client is connected aboard:\n" + log
        );
        Check(
            bed.Beat("three", new UnitReport(early, UnitReport.Sim, Row(early).Epoch))
                .All(x => x.Type != UnitMessage.UnloadType),
            "the owner no longer hears the unload, so it stops preparing the park"
        );
        Pass();
        Pass();
        Check(
            Row(early) is { Unload: 0, Grant: null, Offline: false },
            "no new unload while that client loads:\n" + log
        );

        // Second sighting: the clients are world-ready, and their nodes still report no place for them.
        Ready(loaderSession);
        Ready(returnerSession);
        Pass();
        foreach (long unit in at.Keys)
            Check(
                Row(unit) is { Unload: 0, Offline: false, Grant.Target.Node: "one" or "two" }
                    && log.ToString()
                        .Contains($"unit {unit} granted to {Row(unit).Grant!.Target.Node}")
                    && log.ToString()
                        .Contains("a connected player is aboard; to the drain's receiver"),
                $"unit {unit} is granted to the drain's receiver in the pass after world-ready, not unloaded:\n"
                    + log
            );
        Check(
            !log.ToString().Contains($"unit {loading} unloaded"),
            "the ship whose client loaded during the retirement was never asked to unload:\n" + log
        );

        // SE-3436: the grants are out when a pilot's client connects anew and loads the world. Its ship's grant goes back,
        // and the other ship's stands.
        ((System.Collections.IDictionary)clients).Remove(loader);
        loaderSession = Connect(loader);
        Pass();
        Check(
            Row(loading).Probing
                && !Row(early).Probing
                && log.ToString().Contains("withdrawn: a client aboard loads the world"),
            "the grant of a ship whose client reconnects goes back:\n" + log
        );
        long given = Row(loading).Grant!.Epoch;
        bed.Beat(
            Row(loading).Grant!.Target.Node,
            new UnitReport(
                loading,
                UnitReport.Shadow,
                given,
                Answer: new UnitAnswer(given, false, true)
            )
        );
        Pass();
        Check(
            Row(loading) is { Owner.Node: "three", Grant: null, Probing: false },
            "the ship stays with its owner while that client loads:\n" + log
        );
        Ready(loaderSession);
        Pass();
        Check(Row(loading).Grant != null, "and is granted again once it is world-ready:\n" + log);

        // An owner that had parked before the grant: its offer of the dropped unload is refused, so it thaws and the
        // grant, which it hears in every answer, moves the unit with the player aboard.
        long epoch = Row(early).Epoch;
        registry.SaveUnit(
            early,
            "three",
            bed.Nodes["three"].Epoch,
            100,
            100,
            1,
            [1, 2, 3],
            null,
            null
        );
        UnitMessage[] answer = bed.Beat(
            "three",
            new UnitReport(early, UnitReport.Parked, epoch, Offer: new UnitOffer(asked, 100))
        );
        Check(
            answer.Any(x => x.Type == UnitMessage.Refuse && x.Number == asked)
                && Row(early) is { Offline: false, Grant: not null }
                && Row(early).Epoch == epoch,
            "an offer of the dropped unload is refused: the unit is not taken offline and the grant stands"
        );
    }
}
