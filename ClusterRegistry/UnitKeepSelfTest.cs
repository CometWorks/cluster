using System.Net;
using System.Reflection;

namespace ClusterRegistry;

/// <summary>
/// SE-2969 (found by SE-2947): placement asked about 59 units of a site to unload, the player was back 27 s later, and
/// 4 minutes after the request the units parked in front of the player all the same. Nothing withdrew a pending
/// unload: placement made no decision for a unit with one, and the owner profiles a unit for
/// <c>offline.observeSeconds</c> before it parks. Now a player within <c>unit.wakeMeters</c> of a unit whose idle
/// unload is pending keeps it loaded (the GhostFlip model's RegKeep). A retiring node's unit and an administrator's
/// unload still leave.
/// SE-2970: a pin or a summons (a respawn at the unit's medical room, a remote use) and the hold for a returning
/// player whose body is aboard keep such a unit loaded too, on the owner's node as well: the player's respawn would
/// wait for the park and a load.
/// SE-2981: the unload of a retiring node's unit is never withdrawn, but a player, a pin or a summons of another node
/// gets the unit by a grant, which drops the unload. A unit nobody wants unloads as before.
/// </summary>
internal static partial class SelfTest
{
    private static void TestUnitKeep()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("unit-keep: " + what);
        }

        // RegKeep on the row: the unload ends, the owner no longer hears it, and its late offer is refused.
        using (var rows = new UnitBed())
        {
            long unload = rows.Registry.UnloadUnit(TestUnit);
            Check(
                !rows.Registry.KeepUnit(TestUnit, unload + 1) && rows.Row.Unload == unload,
                "another unload than the pending one is not withdrawn"
            );
            Check(
                rows.Registry.KeepUnit(TestUnit, unload) && rows.Row.Unload == 0,
                "the pending unload is withdrawn"
            );
            Check(!rows.Registry.KeepUnit(TestUnit, unload), "withdrawn once");
            Check(
                rows.Beat("one", UnitReportOf(UnitReport.Sim, 1, handled: 1))
                    .All(x => x.Type != UnitMessage.UnloadType),
                "the owner no longer hears the unload, so it stops preparing the park"
            );
            // The owner parked before it heard of that: its offer is for an unload that is not pending.
            SaveTestUnit(rows, "one", 100);
            Check(
                rows.Beat("one", Offer(1, unload, 100))
                    .Any(x => x.Type == UnitMessage.Refuse && x.Number == unload)
                    && rows.Row is { Offline: false, Epoch: 1, Owner.Node: "one" },
                "an offer of the withdrawn unload is refused: the owner thaws and the unit stays loaded"
            );
            long next = rows.Registry.UnloadUnit(TestUnit);
            rows.Beat("one", Offer(1, next, 100));
            Check(
                next == unload + 1 && rows.Row.Offline,
                "a later unload has a new number and takes the unit offline"
            );
        }

        // Placement's rule: only the unload it asked for idleness, and only for a player within wakeMeters.
        var served = new HashSet<string> { "one", "two" };
        var here = new UnitPlace(0, 0, 0, 50, false);
        UnitRow pending = PlacedRow();
        pending.Unload = 1;
        DirectGateway.UnitDecision Decision(
            double playerAt,
            bool idleUnload = true,
            bool ownerRetiring = false,
            UnitPlace? place = null,
            string playerOn = "two"
        ) =>
            DirectGateway.DecideUnit(
                pending,
                place ?? here,
                null,
                [Player(playerOn, playerAt)],
                served,
                5000,
                null,
                TimeSpan.FromSeconds(120),
                ownerRetiring,
                idleUnload: idleUnload
            );
        DirectGateway.UnitMove Decide(
            double playerAt,
            bool idleUnload = true,
            bool ownerRetiring = false,
            UnitPlace? place = null
        ) => Decision(playerAt, idleUnload, ownerRetiring, place).Move;
        Check(
            Decide(3000) == DirectGateway.UnitMove.Keep,
            "a player back within wakeMeters keeps it"
        );
        Check(
            Decide(6000) == DirectGateway.UnitMove.None,
            "a player between the wake and the unload range does not: that is the hysteresis of the unload"
        );
        Check(Decide(9000) == DirectGateway.UnitMove.None, "a far player does not");
        Check(
            Decide(3000, idleUnload: false) == DirectGateway.UnitMove.None,
            "an unload placement did not ask for idleness stays (an administrator's)"
        );
        // SE-2981: a retiring node's unit is never kept there. A player of another node within wakeMeters gets it by a
        // grant; nobody near, or only a player of the retiring node itself, and the unload goes on.
        Check(
            Decision(3000, idleUnload: false, ownerRetiring: true)
                is { Move: DirectGateway.UnitMove.Grant, Node: "two" },
            "a retiring node's unit with a pending unload is granted to the node of a player within wakeMeters"
        );
        Check(
            Decide(6000, idleUnload: false, ownerRetiring: true) == DirectGateway.UnitMove.None
                && Decide(9000, idleUnload: false, ownerRetiring: true)
                    == DirectGateway.UnitMove.None,
            "with no player within wakeMeters a retiring node's unload goes on, with no second unload"
        );
        Check(
            Decision(
                3000,
                idleUnload: false,
                ownerRetiring: true,
                playerOn: pending.Owner.Node
            ).Move == DirectGateway.UnitMove.None,
            "a player of the retiring node itself does not hold the unit back"
        );
        // SE-2970: a pin or a summons keeps it too, whichever node it names; the move to another node comes later.
        DirectGateway.UnitMove Pinned(string pin, bool idleUnload = true) =>
            DirectGateway.DecidePinned(pending, pin, null, served, idleUnload).Move;
        Check(
            Pinned(pending.Owner.Node) == DirectGateway.UnitMove.Keep,
            "a unit summoned to its own node is kept"
        );
        Check(Pinned("two") == DirectGateway.UnitMove.Keep, "one summoned elsewhere is kept first");
        Check(
            Pinned("two", idleUnload: false) == DirectGateway.UnitMove.None,
            "a summons does not withdraw an unload placement did not ask for idleness"
        );
        // SE-2981: a retiring owner's unit summoned to another node goes there, the unload with it.
        Check(
            DirectGateway.DecidePinned(pending, "two", null, served, false, ownerRetiring: true)
                is { Move: DirectGateway.UnitMove.Grant, Node: "two" },
            "a retiring node's unit with a pending unload is granted to the node it is summoned to"
        );
        Check(
            DirectGateway
                .DecidePinned(pending, pending.Owner.Node, null, served, false, ownerRetiring: true)
                .Move == DirectGateway.UnitMove.None,
            "a pin to the retiring node itself keeps nothing"
        );

        // The placement pass: an idle unload, then the player comes back before the owner parks.
        using var bed = new UnitBed();
        GatewayRegistry registry = bed.Registry;
        bed.Pass(TimeSpan.FromSeconds(10));
        registry.SetHandoverConfig(
            new Dictionary<string, string?>
            {
                ["unit.placement"] = "true",
                ["unit.idleSeconds"] = "0",
                ["unit.wakeMeters"] = "3000",
            }
        );
        const long idle = 9801,
            byHand = 9802,
            leaving = 9803,
            home = 9804,
            summoned = 9805;
        const ulong player = 981,
            sleeper = 982;
        var at = new Dictionary<long, (string Node, double X)>
        {
            [idle] = ("one", 0),
            [byHand] = ("one", 100),
            [leaving] = ("three", 200),
            // Far from every place the player goes, with the body of a logged-off player aboard.
            [home] = ("one", 40000),
            // On the retiring node too, far from every player: only a summons wants it.
            [summoned] = ("three", 80000),
        };
        void Report()
        {
            foreach ((long unit, (string node, double x)) in at)
                if (registry.UnitOwner(unit) is { Offline: false, Epoch: var epoch })
                    bed.Beat(
                        node,
                        new UnitReport(
                            unit,
                            UnitReport.Sim,
                            epoch,
                            Place: new UnitPlace(x, 0, 0, 50, false)
                        )
                    );
        }
        void PlayerAt(double x)
        {
            bed.Pass(TimeSpan.FromSeconds(1));
            // On the owner's node, so that placement has no reason to grant the units anywhere.
            registry.ReportCharacters(
                "one",
                bed.Nodes["one"].Epoch,
                [
                    new CharacterUnitReport(
                        player,
                        1,
                        5981,
                        0,
                        true,
                        false,
                        false,
                        bed.NowMs,
                        x,
                        0,
                        0,
                        0,
                        false
                    ),
                    new CharacterUnitReport(
                        sleeper,
                        2,
                        5982,
                        home,
                        false,
                        false,
                        false,
                        bed.NowMs,
                        40000,
                        0,
                        0,
                        0,
                        false
                    ),
                ]
            );
        }
        foreach ((long unit, (string node, _)) in at)
            registry.CreateUnit(unit, node);
        Report();
        PlayerAt(20000);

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
        long Unload(long unit) => registry.UnitOwner(unit)!.Unload;

        // The player is far from all three: the idle unit gets placement's unload. The second one is unloaded by an
        // administrator first, the third one's node retires.
        long byHandUnload = registry.UnloadUnit(byHand);
        registry.BeginRetiring(["three"], "self-test rotation");
        // SE-3231: a unit nobody is near goes to the drain's receiver, and unloads only when that one did not take it.
        (
            (HashSet<long>)
                typeof(DirectGateway).GetField("_unitDrainFailed", flags)!.GetValue(gateway)!
        ).UnionWith([leaving, summoned]);
        Pass();
        Pass();
        long asked = Unload(idle);
        Check(
            asked != 0 && Unload(leaving) != 0 && log.ToString().Contains("for 0 s"),
            "the idle unit and the retiring node's unit are asked to unload:\n" + log
        );

        // The player is between the wake and the unload range: the unload stays.
        PlayerAt(4000);
        Pass();
        Check(
            Unload(idle) == asked && registry.UnitOwner(leaving) is { Unload: not 0, Grant: null },
            "a player beyond wakeMeters withdraws nothing and gets no unit:\n" + log
        );

        // The player is back next to them, the owners have not parked yet.
        PlayerAt(500);
        Pass();
        Check(
            Unload(idle) == 0 && registry.UnitOwner(idle) is { Offline: false, Epoch: 1 },
            "the idle unload is withdrawn once a player is back within wakeMeters:\n" + log
        );
        Check(
            log.ToString().Contains($"unit {idle} kept loaded (unload {asked} withdrawn)"),
            "placement logs the withdrawal:\n" + log
        );
        Check(
            Unload(byHand) == byHandUnload,
            "an administrator's unload is not withdrawn:\n" + log
        );
        // SE-2981: the retiring node's unit goes to the player's node instead of offline and back.
        Check(
            registry.UnitOwner(leaving) is { Unload: 0, Offline: false, Grant.Target.Node: "one" }
                && log.ToString().Contains($"unit {leaving} granted to one")
                && !log.ToString().Contains($"unit {leaving} kept loaded"),
            "the retiring node's unit with a pending unload is granted to the node of the player who is back:\n"
                + log
        );
        Check(
            registry.UnitOwner(summoned) is { Unload: not 0, Grant: null },
            "a retiring node's unit nobody wants still unloads:\n" + log
        );
        Pass();
        Pass();
        Check(
            Unload(idle) == 0,
            "with the player near, the unit is not asked to unload again:\n" + log
        );

        // The player leaves again: the unit is idle again and gets a new unload, which nothing withdraws.
        PlayerAt(20000);
        Pass();
        Pass();
        Check(
            Unload(idle) == asked + 1,
            "the unit unloads again once the player has left for good:\n" + log
        );

        // SE-2970: a summons keeps a unit whose idle unload is pending, on its own node too (a respawn at the player's
        // own station). An administrator's unload and a retiring node's stay, summons or not.
        long homeAsked = Unload(home);
        Check(
            homeAsked != 0,
            "the unit with a logged-off player's body aboard is asked to unload:\n" + log
        );
        Check(
            gateway.SummonUnit(idle, "one") != null
                && gateway.SummonUnit(byHand, "one") != null
                && gateway.SummonUnit(summoned, "two") != null,
            "the units are summoned"
        );
        // The logged-off player comes back: placement holds the unit its body is aboard (units-held-aboard).
        registry.CharacterSessionEnded(sleeper);
        Pass();
        Check(
            Unload(idle) == 0
                && log.ToString()
                    .Contains(
                        $"unit {idle} kept loaded (unload {asked + 1} withdrawn): pinned or summoned to one"
                    ),
            "a summons to the unit's own node withdraws its pending idle unload:\n" + log
        );
        Check(
            Unload(byHand) == byHandUnload,
            "a summons does not withdraw an administrator's unload:\n" + log
        );
        // SE-2981: the summons takes the retiring node's unit to the summoning node.
        Check(
            registry.UnitOwner(summoned) is { Unload: 0, Offline: false, Grant.Target.Node: "two" }
                && !log.ToString().Contains($"unit {summoned} kept loaded"),
            "a retiring node's unit with a pending unload is granted to the node that summons it:\n"
                + log
        );
        Check(
            Unload(home) == 0
                && registry.UnitOwner(home) is { Offline: false, Epoch: 1 }
                && log.ToString()
                    .Contains(
                        $"unit {home} kept loaded (unload {homeAsked} withdrawn): a living body of a returning"
                    ),
            "the hold for a returning player withdraws the pending idle unload of the unit its body is aboard:\n"
                + log
        );
    }
}
