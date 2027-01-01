namespace ClusterRegistry;

/// <summary>SE-2940: a client's route by its character unit (CharacterUnits.cs, Models/CharacterUnits).</summary>
internal static partial class SelfTest
{
    private const ulong CharacterClient = 76561190000000001;

    private static CharacterUnitReport Body(
        long at,
        long carrier = 0,
        bool dead = false,
        bool transit = false,
        bool online = true,
        double x = 0
    ) =>
        new(
            CharacterClient,
            31,
            dead ? 0 : 41,
            carrier,
            online,
            dead,
            transit,
            at,
            x,
            0,
            0,
            0,
            false
        );

    private static void Report(
        UnitBed bed,
        string node,
        CharacterUnitReport report,
        bool built = true
    )
    {
        NodeRegistration row = bed.Nodes[node];
        // A body aboard is in a unit that is there: its owner reported a place of it before this sample.
        built =
            built
            && report is { Carrier: TestUnit, Transit: false, Dead: false }
            && bed.Row is { Offline: false } unit
            && unit.Owner == new UnitNode(row.Node, row.Epoch);
        if (built)
            bed.Registry.UnitHeartbeat(
                row.Node,
                row.Epoch,
                [Built(bed) with { Place = new UnitPlace(report.X, report.Y, report.Z, 20, true) }]
            );
        bed.Registry.ReportCharacters(row.Node, row.Epoch, [report], built ? bed.NowMs + 1 : null);
    }

    private static string? RouteNode(UnitBed bed) =>
        bed.Registry.ResolveClientRoute(CharacterClient)?.Node;

    private static bool Holds(UnitBed bed)
    {
        try
        {
            bed.Registry.ResolveClientRoute(CharacterClient);
            return false;
        }
        catch (RegistryBusyException)
        {
            return true;
        }
    }

    /// <summary>The route follows the body's reports: stale and foreign reports don't move it, a join waits while the
    /// body moves or a fresh report is due, an offline carrier is loaded for the join, and a lost node lets go late.</summary>
    private static void TestCharacterUnits()
    {
        using var bed = new UnitBed();
        bed.Pass(TimeSpan.FromSeconds(1)); // the nodes serve
        UnitAssert(
            RouteNode(bed) == null,
            "a client without a row goes by its partition (none: default)"
        );

        Report(bed, "two", Body(bed.NowMs));
        UnitAssert(RouteNode(bed) == "two", "a body alone routes to the node that reported it");
        Report(bed, "three", Body(bed.NowMs - 1));
        UnitAssert(RouteNode(bed) == "two", "an older report doesn't move the row");

        Report(bed, "two", Body(bed.NowMs, carrier: TestUnit));
        UnitAssert(
            RouteNode(bed) == "two",
            "a stale copy aboard a unit owned elsewhere doesn't move the row"
        );
        Report(bed, "one", Body(bed.NowMs, carrier: TestUnit, x: 500));
        UnitAssert(RouteNode(bed) == "one", "a body aboard a unit routes to the unit's owner");

        Report(bed, "one", Body(bed.NowMs, carrier: TestUnit, transit: true));
        UnitAssert(Holds(bed), "a join waits while the body moves with its unit (HoldMovingJoin)");
        UnitAssert(
            bed.Registry.CharacterPlaces() is [{ X: 500 }],
            "a body in transit keeps the place it had: placement saw a player at the origin and moved its unit back"
        );
        Report(bed, "one", Body(bed.NowMs + 1, carrier: TestUnit));

        Report(bed, "three", Body(bed.NowMs + 2, dead: true));
        UnitAssert(
            RouteNode(bed) == "one",
            "a dead report of a node without the body doesn't override the living body"
        );
        bed.Pass(TimeSpan.FromSeconds(6));
        Report(bed, "three", Body(bed.NowMs, dead: true));
        UnitAssert(RouteNode(bed) == "three", "a dead player rejoins where it died");
        Report(bed, "one", Body(bed.NowMs + 1, carrier: TestUnit));
        UnitAssert(RouteNode(bed) == "one", "a respawned body routes again");

        bed.Pass(TimeSpan.FromSeconds(1));
        bed.Registry.CharacterSessionEnded(CharacterClient);
        UnitAssert(
            Holds(bed),
            "a join waits for the body's report after the session ended (HoldStaleJoin)"
        );
        Report(bed, "one", Body(bed.NowMs + 1, carrier: TestUnit, online: false));
        UnitAssert(RouteNode(bed) == "one", "a newer report releases the join");

        bed.Reopen();
        bed.Pass(TimeSpan.FromSeconds(1));
        Build(bed);
        UnitAssert(RouteNode(bed) == "one", "the row outlasts a Gateway restart");

        bed.Registry.UnloadUnit(TestUnit);
        bed.Beat("one", UnitReportOf(UnitReport.Sim, 1, handled: 1));
        SaveTestUnit(bed, "one", 100);
        bed.Beat("one", Offer(1, 1, 100));
        UnitAssert(bed.Row.Offline, "the carrier is offline");
        UnitAssert(Holds(bed), "a join to a body aboard an offline unit waits");
        UnitAssert(
            !bed.Row.Offline && bed.Row.Owner.Node == "one",
            "and loads the unit where it was"
        );
        Build(bed);
        UnitAssert(RouteNode(bed) == "one", "then routes to the unit's new owner");

        Report(bed, "two", Body(bed.NowMs + 2));
        bed.Lose("two");
        UnitAssert(
            Holds(bed),
            "a body alone on a lost node holds the join while a replacement may come"
        );
        bed.Pass(GatewayRegistry.CharacterLostNodeHold);
        UnitAssert(
            RouteNode(bed) == null,
            "a node that stays lost lets the join go to the default backend"
        );
    }

    /// <summary>
    /// The 0.3.108 flapping: two nodes each report a living copy of one body, here the unit's owner with the body seated
    /// and another node with an ejected copy alone. The row stays on the unit's owner, the other node is told to close
    /// its copy, and its reports are ignored until it did. A body's moves are no copies: a move's source reports the body
    /// in transit, and a send holds the guard off while it runs.
    /// </summary>
    private static void TestCharacterDuplicates()
    {
        using var bed = new UnitBed();
        bed.Pass(TimeSpan.FromSeconds(1));
        var changes = new List<string?>();
        void Both(int rounds)
        {
            for (int i = 0; i < rounds; i++)
            {
                bed.Pass(TimeSpan.FromSeconds(1));
                Report(bed, "one", Body(bed.NowMs, carrier: TestUnit));
                changes.Add(RouteNode(bed));
                Report(bed, "three", Body(bed.NowMs + 1, online: false));
                changes.Add(RouteNode(bed));
            }
        }
        Both(4);
        // The second copy's first report moves the row once; the first copy's next report finds the two.
        int flips = changes.Zip(changes.Skip(1)).Count(pair => pair.First != pair.Second);
        UnitAssert(
            flips <= 2 && changes.Skip(2).All(node => node == "one"),
            "the row doesn't flap between the two copies: " + string.Join(",", changes)
        );
        UnitAssert(RouteNode(bed) == "one", "the row stays with the copy aboard the unit's owner");
        CharacterDuplicate[] due = bed.Registry.CharacterDuplicatesDue();
        UnitAssert(
            due is [{ Keep: "one", Close: "three", Character: 41, Kept: 41 }],
            "the other node is told to close its copy"
        );
        UnitAssert(
            bed.Registry.CharacterDuplicatesDue().Length == 0,
            "and not again before the retry interval"
        );
        bed.Registry.CharacterDuplicateClosed(CharacterClient);
        Report(bed, "three", Body(bed.NowMs - 500, online: false));
        UnitAssert(
            RouteNode(bed) == "one",
            "a heartbeat the node sampled before its close doesn't move the row"
        );
        UnitAssert(
            bed.Registry.CharacterDuplicates().Length == 0,
            "the guard lets go once the node closed its copy"
        );

        // SE-2849: the player respawned on "three" while the ship with their old body was not there yet. The node of the
        // ship closes the old body and is told that another one stays, so it leaves the items in a bag.
        using var respawned = new UnitBed();
        for (int i = 0; i < 4; i++)
        {
            respawned.Pass(TimeSpan.FromSeconds(1));
            Report(
                respawned,
                "one",
                Body(respawned.NowMs, carrier: TestUnit, online: false) with
                {
                    Character = 40,
                }
            );
            Report(respawned, "three", Body(respawned.NowMs + 1));
        }
        UnitAssert(
            respawned.Registry.CharacterDuplicatesDue()
                is [{ Keep: "three", Close: "one", Character: 40, Kept: 41 }],
            "the old body closes, and its node is told which body the player has now"
        );

        // A copy alone and an online body alone: the online one is the body.
        using var alone = new UnitBed();
        alone.Pass(TimeSpan.FromSeconds(1));
        for (int i = 0; i < 3; i++)
        {
            alone.Pass(TimeSpan.FromSeconds(1));
            Report(alone, "two", Body(alone.NowMs, online: false));
            Report(alone, "three", Body(alone.NowMs + 1));
        }
        UnitAssert(
            alone.Registry.CharacterDuplicates() is [{ Keep: "three", Close: "two" }],
            "of two copies alone, the online player's stays"
        );
        UnitAssert(
            alone.Registry.ResolveClientRoute(CharacterClient)?.Node == "three",
            "and the row names it"
        );

        // An offline copy aboard the unit's owner and the online body alone: the session's body stays.
        using var session = new UnitBed();
        session.Pass(TimeSpan.FromSeconds(1));
        for (int i = 0; i < 3; i++)
        {
            session.Pass(TimeSpan.FromSeconds(1));
            Report(session, "one", Body(session.NowMs, carrier: TestUnit, online: false));
            Report(session, "two", Body(session.NowMs + 1));
        }
        UnitAssert(
            session.Registry.CharacterDuplicates() is [{ Keep: "two", Close: "one" }],
            "the copy the client's session is on stays"
        );

        // A flip's follow: the source reports the body in transit, the target aboard.
        using var follow = new UnitBed();
        follow.Pass(TimeSpan.FromSeconds(1));
        Report(follow, "one", Body(follow.NowMs, carrier: TestUnit));
        follow.Pass(TimeSpan.FromSeconds(1));
        Report(follow, "one", Body(follow.NowMs, carrier: TestUnit));
        long grant = follow.Registry.GrantUnit(TestUnit, "two");
        Report(follow, "one", Body(follow.NowMs + 1, carrier: TestUnit, transit: true));
        follow.Beat("two", UnitReportOf(UnitReport.Sim, grant));
        for (int i = 0; i < 3; i++)
        {
            follow.Pass(TimeSpan.FromSeconds(1));
            Report(follow, "one", Body(follow.NowMs, carrier: TestUnit, transit: true));
            Report(follow, "two", Body(follow.NowMs + 1, carrier: TestUnit));
        }
        UnitAssert(follow.Registry.CharacterDuplicates().Length == 0, "a follow is no second copy");

        // A region move and a pin flipped a seated pilot back before either transit heartbeat arrived.
        using var bounce = new UnitBed();
        bounce.Pass(TimeSpan.FromSeconds(1));
        Report(bounce, "one", Body(bounce.NowMs, carrier: TestUnit));
        long away = bounce.Registry.GrantUnit(TestUnit, "two");
        bounce.Beat("two", UnitReportOf(UnitReport.Sim, away));
        bounce.Pass(TimeSpan.FromSeconds(1));
        Report(bounce, "two", Body(bounce.NowMs, carrier: TestUnit));
        long back = bounce.Registry.GrantUnit(TestUnit, "one");
        bounce.Beat("one", UnitReportOf(UnitReport.Sim, back));
        bounce.Pass(TimeSpan.FromSeconds(1));
        Report(bounce, "one", Body(bounce.NowMs, carrier: TestUnit, online: false));
        UnitAssert(
            bounce.Registry.CharacterDuplicatesDue().Length == 0,
            "a stale report from a previous owner must not close the returning pilot"
        );
        UnitAssert(RouteNode(bounce) == "one", "the pilot's route follows the carrier back");

        using var failed = new UnitBed();
        failed.Pass(TimeSpan.FromSeconds(1));
        long epoch = failed.Registry.GrantUnit(TestUnit, "two");
        var transit = Body(failed.NowMs, carrier: TestUnit, transit: true);
        Report(failed, "one", transit);
        failed.Beat("two", UnitReportOf(UnitReport.Sim, epoch));
        failed.Pass(TimeSpan.FromSeconds(1));
        failed.Registry.SettleCarrierFollow(CharacterClient, TestUnit, epoch - 1, "one", "two");
        UnitAssert(Holds(failed), "a different grant must not release the join");
        failed.Registry.SettleCarrierFollow(CharacterClient, TestUnit, epoch, "one", "two");
        Report(failed, "one", transit);
        Build(failed);
        UnitAssert(
            RouteNode(failed) == "two",
            "a refused adoption leaves the join on the carrier owner even without a pilot report"
        );

        Report(failed, "two", Body(failed.NowMs, carrier: TestUnit));
        var delayed = Body(failed.NowMs + 1, carrier: TestUnit, transit: true);
        failed.Pass(TimeSpan.FromSeconds(1));
        failed.Registry.SettleCarrierFollow(CharacterClient, TestUnit, epoch, "one", "two");
        Report(failed, "one", delayed);
        UnitAssert(
            RouteNode(failed) == "two",
            "a transit sample from before cleanup must not replace the target report"
        );

        // A send of a body alone: the guard holds off while it runs.
        using var send = new UnitBed();
        send.Pass(TimeSpan.FromSeconds(1));
        Report(send, "two", Body(send.NowMs, online: false));
        send.Registry.CharacterMoveStarted(CharacterClient);
        for (int i = 0; i < 3; i++)
        {
            send.Pass(TimeSpan.FromSeconds(1));
            Report(send, "two", Body(send.NowMs, online: false));
            Report(send, "three", Body(send.NowMs + 1, online: false));
        }
        UnitAssert(send.Registry.CharacterDuplicates().Length == 0, "a send is no second copy");
    }

    /// <summary>SE-2943 (CharacterUnits SendJoinBeforeReport): a join waits while the Gateway moves the body alone and,
    /// once the body arrived, until the target reports it. The row named the source until then, and a join went to a
    /// node without the body: the respawn screen there while the body sat on the target.</summary>
    private static void TestCharacterSendJoinHold()
    {
        using var bed = new UnitBed();
        bed.Pass(TimeSpan.FromSeconds(1));
        Report(bed, "two", Body(bed.NowMs, online: false));
        UnitAssert(RouteNode(bed) == "two", "the logged-off body is on two");

        bed.Registry.CharacterMoveStarted(CharacterClient);
        UnitAssert(Holds(bed), "a join waits while the body is being sent");
        bed.Pass(TimeSpan.FromSeconds(1));
        bed.Registry.CharacterMoveEnded(CharacterClient, "three");
        UnitAssert(Holds(bed), "and after the send until the target reports the body");
        Report(bed, "two", Body(bed.NowMs, online: false));
        UnitAssert(Holds(bed), "a report from the source doesn't release it");
        bed.Pass(TimeSpan.FromSeconds(1));
        Report(bed, "three", Body(bed.NowMs, online: false));
        UnitAssert(
            RouteNode(bed) == "three",
            "the target's report does: the join goes to the body"
        );

        bed.Registry.CharacterMoveStarted(CharacterClient);
        bed.Registry.CharacterMoveEnded(CharacterClient, null);
        UnitAssert(
            RouteNode(bed) == "three",
            "a send the source refused leaves the body and the route where they were"
        );

        bed.Registry.CharacterMoveStarted(CharacterClient);
        bed.Registry.CharacterMoveEnded(CharacterClient, "one");
        bed.Pass(GatewayRegistry.CharacterLeftHold);
        UnitAssert(
            RouteNode(bed) == "three",
            "a target that never reports the body lets the join go by the row after the hold"
        );
    }

    /// <summary>A rider goes with its unit: after a flip it counts on the new owner until that node reports the body.
    /// Counted on the old node it pulled the unit back (SE-2943), counted nowhere it lost the unit to any player of
    /// another node nearby (SE-3026).</summary>
    private static void TestCharacterPlaces()
    {
        using var bed = new UnitBed();
        bed.Pass(TimeSpan.FromSeconds(1));
        Report(bed, "one", Body(bed.NowMs, carrier: TestUnit, x: 500));
        UnitAssert(
            bed.Registry.CharacterPlaces() is [{ Node: "one", X: 500 }],
            "a body aboard is placed on the unit's owner"
        );
        long grant = bed.Registry.GrantUnit(TestUnit, "two");
        bed.Beat("two", UnitReportOf(UnitReport.Sim, grant));
        UnitAssert(
            bed.Row.Owner.Node == "two"
                && bed.Registry.CharacterPlaces() is [{ Node: "two", Carrier: TestUnit, X: 500 }],
            "after the flip, the rider counts on the new owner"
        );
        bed.Beat(
            "two",
            UnitReportOf(UnitReport.Sim, grant) with
            {
                Place = new UnitPlace(560, 0, 0, 10, true),
            }
        );
        UnitAssert(
            bed.Registry.CharacterPlaces() is [{ Node: "two", X: 560 }],
            "and is where its unit is, not where the old owner last saw it"
        );
        Report(bed, "two", Body(bed.NowMs + 1, carrier: TestUnit, x: 600));
        UnitAssert(
            bed.Registry.CharacterPlaces() is [{ Node: "two", X: 600 }],
            "the new owner's report places the player again"
        );
        Report(bed, "three", Body(bed.NowMs + 2, x: 700));
        UnitAssert(
            bed.Registry.CharacterPlaces() is [{ Node: "three", X: 700 }],
            "a body alone is placed wherever it is reported"
        );
    }

    private static string HoldReason(UnitBed bed)
    {
        try
        {
            bed.Registry.ResolveClientRoute(CharacterClient);
            return "";
        }
        catch (RegistryBusyException busy)
        {
            return busy.Message;
        }
    }

    /// <summary>A body alone keeps a save in the Registry; when its node is lost, a join loads the save on a serving
    /// node once no unit is left on the lost node and every node has sent a heartbeat (WaitResumed).</summary>
    private static void TestCharacterSaves()
    {
        using var bed = new UnitBed();
        bed.Beat("one", Built(bed));
        bed.Pass(TimeSpan.FromSeconds(5));
        Report(bed, "one", Body(bed.NowMs) with { Body = "body-1" });
        UnitAssert(
            bed.Registry.CharacterSaveOf(CharacterClient)?.Body == "body-1",
            "a report of a body alone keeps its save"
        );
        Report(bed, "one", Body(bed.NowMs + 1, carrier: TestUnit));
        UnitAssert(
            bed.Registry.CharacterSaveOf(CharacterClient) != null,
            "a body aboard keeps its last save (the unit's save holds the body now)"
        );
        Report(bed, "one", Body(bed.NowMs + 2, dead: true));
        UnitAssert(
            bed.Registry.CharacterSaveOf(CharacterClient) == null,
            "a death drops the save of the body that died"
        );
        Report(bed, "one", Body(bed.NowMs + 3) with { Body = "body-2" });

        bed.Lose("one");
        bed.Pass(GatewayRegistry.CharacterLostNodeHold);
        UnitAssert(
            bed.Row.Offline || bed.Row.Owner.Node != "one",
            "the lost node's unit runs elsewhere"
        );
        UnitAssert(
            HoldReason(bed).Contains("heartbeats"),
            "then waits for a heartbeat of every node: " + HoldReason(bed)
        );
        UnitAssert(
            bed.Registry.CharacterLoadsDue().Length == 0,
            "nothing is loaded before the heartbeats"
        );
        bed.Pass(TimeSpan.FromSeconds(3));
        string reason = HoldReason(bed);
        UnitAssert(reason.Contains("loading its saved body"), "then loads the save: " + reason);
        CharacterLoad[] due = bed.Registry.CharacterLoadsDue();
        UnitAssert(
            due.Length == 1 && due[0].Body == "body-2" && due[0].Node != "one",
            "the Gateway posts the save to a serving node once"
        );
        UnitAssert(bed.Registry.CharacterLoadsDue().Length == 0, "and only once");
        Report(bed, due[0].Node, Body(bed.NowMs, online: false) with { Body = "body-3" });
        UnitAssert(RouteNode(bed) == due[0].Node, "the join goes where the body arrived");

        UnitAssert(bed.Registry.ForgetCharacter(CharacterClient), "forget-player removes the row");
        UnitAssert(
            RouteNode(bed) == null && bed.Registry.CharacterSaveOf(CharacterClient) == null,
            "and the lone body's save: the next join starts as a new player's"
        );
        UnitAssert(!bed.Registry.ForgetCharacter(CharacterClient), "a second forget finds nothing");
    }

    /// <summary>A body the row's node says it doesn't hold: the save takes its place once every node sent a heartbeat
    /// after the answer, no unit is in a flip and the row still says the same (Models/CharacterUnits OfflineSend). An
    /// offline player's death counts for the body the row names, not for the corpse of an older life.</summary>
    private static void TestCharacterLostBody()
    {
        using var bed = new UnitBed();
        bed.Pass(TimeSpan.FromSeconds(1));
        Report(bed, "one", Body(bed.NowMs, online: false) with { Body = "body-1" });
        long answered = bed.NowMs;
        CharacterSave? Lost() => bed.Registry.LostBodySave(CharacterClient, "one", answered);
        UnitAssert(Lost() == null, "no save right after the node's answer");
        bed.Pass(TimeSpan.FromSeconds(1));
        UnitAssert(Lost() == null, "nor from a heartbeat sampled before it");
        bed.Pass(TimeSpan.FromSeconds(3));
        UnitAssert(Lost()?.Body == "body-1", "the save once every node was heard from");
        UnitAssert(
            bed.Registry.LostBodySave(CharacterClient, "two", answered) == null,
            "not for a node the row does not name"
        );
        // The body reports again, on another node: it lives there.
        Report(bed, "two", Body(bed.NowMs, online: false));
        UnitAssert(Lost() == null, "not once another node holds the body");

        CharacterUnitReport Corpse(long character) =>
            Body(bed.NowMs + 1, dead: true, online: false) with
            {
                Character = character,
            };
        Report(bed, "two", Corpse(40));
        UnitAssert(
            bed.Registry.CharacterUnitOf(CharacterClient) is { Dead: false },
            "an older life's corpse does not kill the body"
        );
        Report(bed, "one", Corpse(41));
        UnitAssert(
            bed.Registry.CharacterUnitOf(CharacterClient) is { Dead: false },
            "nor does a corpse on a node the row does not name"
        );
        Report(bed, "two", Corpse(41));
        UnitAssert(
            bed.Registry.CharacterUnitOf(CharacterClient) is { Dead: true },
            "the death of the row's body does"
        );
        UnitAssert(
            bed.Registry.CharacterSaveOf(CharacterClient) == null,
            "and no save brings it back"
        );

        // A flip: the body may be aboard the unit on its way.
        using var flip = new UnitBed();
        flip.Pass(TimeSpan.FromSeconds(1));
        Report(flip, "one", Body(flip.NowMs, online: false) with { Body = "body-1" });
        flip.Registry.GrantUnit(TestUnit, "two");
        for (int i = 0; i < 3; i++)
        {
            UnitAssert(
                flip.Registry.LostBodySave(CharacterClient, "one", 0) == null,
                "not while a unit is in a flip"
            );
            flip.Pass(TimeSpan.FromSeconds(3));
        }
    }

    /// <summary>A stop closes the nodes right after the last player left: a Closed node's living bodies still count, so
    /// the save of a body alone and a boarding since the last heartbeat are not lost (Models/UnitSaves StopBody).</summary>
    private static void TestCharacterClosedReports()
    {
        using var bed = new UnitBed();
        bed.Pass(TimeSpan.FromSeconds(1));
        Report(bed, "one", Body(bed.NowMs) with { Body = "body-1" });
        NodeRegistration one = bed.Nodes["one"];
        bed.Registry.CloseNode(one.Node, one.Epoch, TimeSpan.FromSeconds(60));
        Report(bed, "one", Body(bed.NowMs + 1, online: false) with { Body = "body-2" });
        UnitAssert(
            bed.Registry.CharacterSaveOf(CharacterClient)?.Body == "body-2",
            "a Closed node's save of a body alone is taken"
        );
        Report(bed, "one", Body(bed.NowMs + 2, dead: true));
        UnitAssert(
            bed.Registry.CharacterUnitOf(CharacterClient) is { Dead: false, Character: 41 },
            "a player without a body on a Closed node is not a death"
        );
        Report(bed, "one", Body(bed.NowMs + 3, carrier: TestUnit, online: false));
        UnitAssert(
            bed.Registry.CharacterUnitOf(CharacterClient)?.Carrier == TestUnit,
            "a body aboard a unit of the Closed node is on its row"
        );
        Report(bed, "two", Body(bed.NowMs + 4) with { Body = "body-3" });
        Report(bed, "one", Body(bed.NowMs + 5, online: false) with { Body = "body-4" });
        UnitAssert(
            bed.Registry.CharacterUnitOf(CharacterClient)?.Node == "two"
                && bed.Registry.CharacterSaveOf(CharacterClient)?.Body == "body-3",
            "a Closed node takes no row back from another node"
        );
    }

    /// <summary>SE-2943: a saved body alone of a lost node loads on a serving node in its player's region, else on any
    /// serving node. It loaded on the node with the fewest units, wherever that was.</summary>
    private static void TestCharacterLoadRegion()
    {
        using var bed = new UnitBed();
        bed.Pass(TimeSpan.FromSeconds(1));
        Report(bed, "one", Body(bed.NowMs) with { Body = "body-1" });
        bed.Lose("one");
        bed.Pass(GatewayRegistry.CharacterLostNodeHold);
        // The player's region is the node the old order passes over: the one with the unit, or the second by name.
        string home = !bed.Row.Offline ? bed.Row.Owner.Node : "two";
        bed.Registry.NodeRegion = node => node == home ? "us" : "eu";
        bed.Registry.ClientRegion = _ => "us";
        HoldReason(bed);
        bed.Pass(TimeSpan.FromSeconds(3));
        HoldReason(bed);
        CharacterLoad[] due = bed.Registry.CharacterLoadsDue();
        UnitAssert(
            due is [{ } load] && load.Node == home,
            $"the body loads in its player's region, on {home}: {string.Join(",", due.Select(x => x.Node))}"
        );
        Report(bed, home, Body(bed.NowMs, online: false));

        // No serving node in the player's region: any serving node will do.
        Report(bed, home, Body(bed.NowMs + 1) with { Body = "body-2" });
        bed.Registry.ClientRegion = _ => "au";
        bed.Lose(home);
        bed.Pass(GatewayRegistry.CharacterLostNodeHold);
        HoldReason(bed);
        bed.Pass(TimeSpan.FromSeconds(3));
        HoldReason(bed);
        due = bed.Registry.CharacterLoadsDue();
        UnitAssert(
            due is [{ } other] && other.Node != home && other.Node != "one",
            $"without a node in its region the body loads on a serving one: {string.Join(",", due.Select(x => x.Node))}"
        );
    }

    /// <summary>The model's HopStart: an online body alone near a unit another node simulates moves there after
    /// character.hopSeconds, unless it boards, leaves or the unit flips meanwhile.</summary>
    private static void TestCharacterHops()
    {
        using var bed = new UnitBed();
        bed.Pass(TimeSpan.FromSeconds(1));
        string owner = bed.Row.Owner.Node;
        string other = bed.Nodes.Keys.First(x => x != owner);
        // The unit is 1000 m out along x, 20 m in radius: 60 m from it is within hopMeters (50 m) of its sphere.
        bed.Beat(
            owner,
            UnitReportOf(UnitReport.Sim, bed.Row.Epoch, handled: bed.Row.Epoch) with
            {
                Place = new UnitPlace(1000, 0, 0, 20, false),
            }
        );
        long t0 = bed.NowMs;
        Report(bed, other, Body(t0, x: 900));
        Report(bed, other, Body(t0 + 5000, x: 900));
        UnitAssert(bed.Registry.CharacterHopsDue().Length == 0, "a body 80 m out stays");
        Report(bed, other, Body(t0 + 5100, x: 940));
        UnitAssert(bed.Registry.CharacterHopsDue().Length == 0, "a body that just came near stays");
        Report(bed, other, Body(t0 + 7100, x: 945));
        UnitAssert(bed.Registry.CharacterHopsDue().Length == 0, "still within hopSeconds");
        Report(bed, other, Body(t0 + 8600, x: 950));
        var due = bed.Registry.CharacterHopsDue();
        UnitAssert(
            due.Length == 1
                && due[0].Client == CharacterClient
                && due[0].Source == other
                && due[0].Target == owner
                && due[0].Unit == TestUnit,
            "after hopSeconds the body hops to the unit's node"
        );
        Report(bed, other, Body(t0 + 8700, online: false, x: 950));
        UnitAssert(bed.Registry.CharacterHopsDue().Length == 0, "an offline body stays");
        Report(bed, other, Body(t0 + 8800, x: 950));
        UnitAssert(
            bed.Registry.CharacterHopsDue().Length == 0,
            "coming back online restarts the wait"
        );
        Report(bed, other, Body(t0 + 20000, carrier: TestUnit + 1, x: 950));
        UnitAssert(bed.Registry.CharacterHopsDue().Length == 0, "a body aboard rides its unit");
        Report(bed, owner, Body(t0 + 20100, x: 950));
        Report(bed, owner, Body(t0 + 30000, x: 950));
        UnitAssert(
            bed.Registry.CharacterHopsDue().Length == 0,
            "a body on the unit's own node never hops"
        );
    }

    /// <summary>SE-3020: a body alone at a unit of another node hops there at once, even with a unit of its own node
    /// within character.hopMeters: a player walked from a shipyard of its node onto the station 2 m away, a ghost there,
    /// and fell through its floor. Between the two structures the body hops one way only.</summary>
    private static void TestCharacterHopAt()
    {
        const long yard = TestUnit + 7;
        // The station's grid box is x 990..1010, the yard's 1012..1032; both 20 m cubes around the x axis.
        void Run(
            string? reach,
            bool fromYardNode,
            double x,
            bool hops,
            string what,
            bool yardStatic = false,
            bool onGhost = false
        )
        {
            using var bed = new UnitBed();
            bed.Pass(TimeSpan.FromSeconds(1));
            if (reach != null)
                bed.Registry.SetHandoverConfig(
                    new Dictionary<string, string?> { ["character.hopAtMeters"] = reach }
                );
            string stationNode = bed.Row.Owner.Node;
            string yardNode = bed.Nodes.Keys.First(node => node != stationNode);
            bed.Registry.CreateUnit(yard, yardNode);
            bed.Beat(
                stationNode,
                UnitReportOf(UnitReport.Sim, bed.Row.Epoch, handled: bed.Row.Epoch) with
                {
                    Place = new UnitPlace(1000, 0, 0, 18, false)
                    {
                        GridBoxes =
                        [
                            [990, -10, -10, 1010, 10, 10],
                        ],
                    },
                }
            );
            bed.Beat(
                yardNode,
                new UnitReport(
                    yard,
                    UnitReport.Sim,
                    1,
                    Place: new UnitPlace(1022, 0, 0, 18, false)
                    {
                        Static = yardStatic,
                        GridBoxes =
                        [
                            [1012, -10, -10, 1032, 10, 10],
                        ],
                    }
                )
            );
            string here = fromYardNode ? yardNode : stationNode;
            Report(
                bed,
                here,
                Body(bed.NowMs, x: x) with
                {
                    FloorNode = onGhost ? (fromYardNode ? stationNode : yardNode) : null,
                }
            );
            var due = bed.Registry.CharacterHopsDue();
            UnitAssert(
                hops
                    ? due is [var hop]
                        && hop.Source == here
                        && hop.Target == (fromYardNode ? stationNode : yardNode)
                        && hop.Unit == (fromYardNode ? TestUnit : yard)
                    : due.Length == 0,
                $"hop-at: {what} ({due.Length} due)"
            );
        }
        Run(null, true, 1020, false, "a body in its own node's yard stays");
        Run(null, true, 1005, true, "a body in the other node's station hops there at once");
        // Halfway neither is 1 m nearer: the keeper of the two decides. Both the same size: the station, the lower id.
        Run(
            null,
            true,
            1011,
            true,
            "a tie goes to the keeper: from the yard's node to the station's"
        );
        Run(
            null,
            false,
            1011,
            false,
            "and the body stays there: no hop back from the station's node"
        );
        Run(null, false, 1011, true, "a static yard is the keeper: the tie goes to it", true);
        Run(null, true, 1011, false, "and the body stays on the yard's node", true);
        Run(null, false, 1020, true, "back in the yard it hops to the yard's node");
        Run(
            null,
            true,
            985,
            true,
            "a body 5 m from the station, 27 m from its yard, hops on approach"
        );
        Run(null, true, 975, false, "a body 15 m from the station stays with its yard 37 m away");
        Run("0", true, 1005, false, "with character.hopAtMeters 0 the yard keeps the body");
        // SE-3189: the node holds the body on the other node's floor. That decides, not which of the two is nearer.
        Run(null, true, 1020, true, "a body held on the station's floor hops", onGhost: true);
        Run(null, false, 1000, true, "and one held on the yard's floor", onGhost: true);
        Run(null, true, 1300, true, "also on a ship that flew on since its report", onGhost: true);
    }

    /// <summary>SE-2974 (HopReport.tla): the row names the source until the target's first report. A second hop started
    /// from that row, the source refused it and the Gateway reconnected the player.</summary>
    private static void TestCharacterHopOnce()
    {
        using var bed = new UnitBed();
        bed.Pass(TimeSpan.FromSeconds(1));
        string owner = bed.Row.Owner.Node;
        string other = bed.Nodes.Keys.First(x => x != owner);
        void Place() =>
            bed.Beat(
                owner,
                UnitReportOf(UnitReport.Sim, bed.Row.Epoch, handled: bed.Row.Epoch) with
                {
                    Place = new UnitPlace(1000, 0, 0, 20, false),
                }
            );
        int Due() => bed.Registry.CharacterHopsDue().Length;
        Place();
        Report(bed, other, Body(bed.NowMs - 4000, x: 950));
        Report(bed, other, Body(bed.NowMs, x: 950));
        UnitAssert(Due() == 1, "the body near the unit hops");

        bed.Registry.CharacterMoveStarted(CharacterClient);
        bed.Pass(TimeSpan.FromMilliseconds(200));
        bed.Registry.CharacterMoveEnded(CharacterClient, owner);
        UnitAssert(Due() == 0, "not again before the target reported the body");
        Report(bed, other, Body(bed.NowMs - 100, x: 950));
        UnitAssert(Due() == 0, "nor on a late report of the source");
        // SE-2985: the wait ends without the target's report too.
        bed.Pass(GatewayRegistry.CharacterLeftHold);
        UnitAssert(Due() == 1, "a report that never comes doesn't hold the body for good");
        bed.Registry.CharacterMoveEnded(CharacterClient, owner);
        bed.Pass(TimeSpan.FromSeconds(1));
        Report(bed, owner, Body(bed.NowMs, x: 950));
        UnitAssert(Due() == 0, "nor once it is on the unit's node");

        // A hop the source kept the body of: the next pass may try again.
        Report(bed, other, Body(bed.NowMs + 1, x: 2000));
        Report(bed, other, Body(bed.NowMs + 2, x: 950));
        Report(bed, other, Body(bed.NowMs + 4000, x: 950));
        bed.Registry.CharacterMoveStarted(CharacterClient);
        bed.Registry.CharacterMoveEnded(CharacterClient, null);
        UnitAssert(Due() == 1, "a hop that failed is due again");
    }

    /// <summary>SE-2982: a node is killed right after a player boarded a ship. The row says aboard, and the ship goes on from
    /// a save without the body. The body's own save, which came with that row, is loaded on the ship's new owner. When
    /// the ship did bring the body, the owner's report takes the row and nothing is loaded.</summary>
    private static void TestCharacterBoardedLost()
    {
        foreach (bool aboard in new[] { false, true })
        {
            using var bed = new UnitBed();
            bed.Pass(TimeSpan.FromSeconds(1));
            Report(bed, "one", Body(bed.NowMs) with { Body = "before" });
            bed.Pass(TimeSpan.FromSeconds(1));
            Report(bed, "one", Body(bed.NowMs, carrier: TestUnit) with { Body = "boarding" });
            NodeRegistration killed = bed.Nodes["one"];
            bed.Nodes["one"] = Register(bed.Registry, "one", "ep-one", Guid.NewGuid());
            bed.Registry.ExpireLeases();
            bed.Pass(TimeSpan.FromSeconds(1));
            bed.Registry.SweepLostCharacterRows();
            string owner = bed.Row.Owner.Node;
            UnitAssert(
                !bed.Row.Offline && (owner != "one" || bed.Row.Owner.Epoch != killed.Epoch),
                "the ship has a new owner"
            );
            UnitAssert(Holds(bed), "the join waits for the new owner to start the ship");
            bed.Beat(owner, UnitReportOf(UnitReport.Sim, bed.Row.Epoch));
            bed.Pass(TimeSpan.FromSeconds(4));
            UnitAssert(
                Holds(bed) && bed.Registry.CharacterLoadsDue().Length == 0,
                "an owner that is still building the ship may have the body in it"
            );
            bed.Beat(owner, Built(bed));
            UnitAssert(Holds(bed), "and for its report of the bodies");
            UnitAssert(bed.Registry.CharacterLoadsDue().Length == 0, "nothing is loaded yet");
            bed.Pass(TimeSpan.FromSeconds(4));
            if (aboard)
                Report(bed, owner, Body(bed.NowMs, carrier: TestUnit, online: false));
            else
            {
                UnitAssert(Holds(bed), "the owner has no body: the join loads its save");
                CharacterLoad load = bed.Registry.CharacterLoadsDue().Single();
                UnitAssert(
                    load.Node == owner && load.Character == 41 && load.Body == "boarding",
                    $"the save of the boarding, on the ship's owner: {load}"
                );
                Report(bed, owner, Body(bed.NowMs, online: false) with { Body = "loaded" });
            }
            UnitAssert(
                RouteNode(bed) == owner
                    && bed.Registry.CharacterUnitOf(CharacterClient)
                        is { Dead: false, Character: 41 },
                "the player joins alive"
            );
            UnitAssert(bed.Registry.CharacterLoadsDue().Length == 0, "one body");
        }
    }

    /// <summary>The unit's save, as a node writes it, with these characters in it.</summary>
    private static void SaveAboard(UnitBed bed, string node, long wallMs, params long[] bodies) =>
        bed.Registry.SaveUnit(
            TestUnit,
            node,
            bed.Nodes[node].Epoch,
            wallMs,
            DateTimeOffset.FromUnixTimeMilliseconds(wallMs).UtcTicks,
            1,
            [1],
            bodies: bodies
        );

    /// <summary>"one" is killed and comes back as a new process; the unit's new owner.</summary>
    private static string Killed(UnitBed bed)
    {
        bed.Nodes["one"] = Register(bed.Registry, "one", "ep-one", Guid.NewGuid());
        bed.Registry.ExpireLeases();
        bed.Pass(TimeSpan.FromSeconds(1));
        bed.Registry.SweepLostCharacterRows();
        return bed.Row.Owner.Node;
    }

    /// <summary>SE-2982: the save a body boards with is only good until the unit has a save with the body in it. Loaded
    /// hours later, it brought back what the player had stowed aboard since and lost what it had taken.</summary>
    private static void TestCharacterBoardedStale()
    {
        // The boarding report can also reach the Registry after the unit's save.
        foreach (bool late in new[] { false, true })
        {
            using var bed = new UnitBed();
            bed.Pass(TimeSpan.FromSeconds(1));
            CharacterUnitReport boarding = Body(bed.NowMs, carrier: TestUnit) with
            {
                Body = "boarding",
            };
            if (!late)
            {
                Report(bed, "one", boarding);
                SaveAboard(bed, "one", bed.NowMs - 1, 41);
                UnitAssert(
                    bed.Registry.CharacterSaveOf(CharacterClient) != null,
                    "a unit save from before the boarding replaces nothing"
                );
                SaveAboard(bed, "one", bed.NowMs + 1, 40);
                UnitAssert(
                    bed.Registry.CharacterSaveOf(CharacterClient) != null,
                    "nor does one without the body"
                );
            }
            SaveAboard(bed, "one", bed.NowMs + 2, 40, 41);
            if (late)
                Report(bed, "one", boarding);
            UnitAssert(
                bed.Registry.CharacterSaveOf(CharacterClient) == null,
                "the unit's save has the body: its own is gone"
            );
            bed.Reopen();
            bed.Pass(TimeSpan.FromHours(3));
            string owner = Killed(bed);
            // The ship goes on from a state without loose entities.
            bed.Beat(owner, Built(bed));
            bed.Pass(TimeSpan.FromSeconds(5));
            UnitAssert(
                RouteNode(bed) == owner && bed.Registry.CharacterLoadsDue().Length == 0,
                "the join goes to the ship's owner and nothing old is loaded"
            );
            Report(bed, owner, Body(bed.NowMs) with { Character = 0, Dead = true });
            UnitAssert(
                bed.Registry.CharacterUnitOf(CharacterClient) is { Dead: true },
                "no body aboard: the player respawns"
            );
        }
    }

    /// <summary>SE-2982: heartbeats go on with the last sample while a node's game thread builds the ship. The join waits
    /// for a sample taken after it, from every node, however long that takes.</summary>
    private static void TestCharacterBoardedSample()
    {
        using var bed = new UnitBed();
        bed.Pass(TimeSpan.FromSeconds(1));
        Report(bed, "one", Body(bed.NowMs, carrier: TestUnit) with { Body = "boarding" });
        string owner = Killed(bed);
        long before = bed.NowMs;
        void Sample(string node, long asOf) =>
            bed.Registry.ReportCharacters(node, bed.Nodes[node].Epoch, [], asOf);
        bed.Pass(TimeSpan.FromSeconds(1));
        bed.Beat(owner, Built(bed));
        foreach (string node in bed.Nodes.Keys)
            Sample(node, before);
        UnitAssert(Holds(bed), "no node sampled its bodies since the ship is there");
        bed.Pass(TimeSpan.FromSeconds(10));
        foreach (string node in bed.Nodes.Keys)
            Sample(node, before);
        bed.Registry.ReportCharacters(
            owner,
            bed.Nodes[owner].Epoch,
            [Body(bed.NowMs) with { Character = 0, Dead = true }],
            before
        );
        UnitAssert(
            Holds(bed)
                && bed.Registry.CharacterLoadsDue().Length == 0
                && bed.Registry.CharacterUnitOf(CharacterClient) is { Dead: false },
            "a heartbeat with an old sample says nothing"
        );
        foreach (string node in bed.Nodes.Keys.Where(x => x != owner))
            Sample(node, bed.NowMs);
        UnitAssert(
            Holds(bed) && bed.Registry.CharacterLoadsDue().Length == 0,
            "the owner's sample is still the old one"
        );
        Sample(owner, bed.NowMs);
        UnitAssert(
            Holds(bed) && bed.Registry.CharacterLoadsDue().Single().Body == "boarding",
            "every node sampled since: the save is loaded"
        );
        // The node dies with the body it was sent, before it reported it.
        bed.Nodes[owner] = Register(bed.Registry, owner, "ep-" + owner, Guid.NewGuid());
        bed.Registry.ExpireLeases();
        bed.Pass(TimeSpan.FromSeconds(1));
        string next = bed.Row.Owner.Node;
        bed.Beat(next, Built(bed));
        bed.Pass(TimeSpan.FromSeconds(1));
        foreach (string node in bed.Nodes.Keys)
            Sample(node, bed.NowMs);
        UnitAssert(
            Holds(bed) && bed.Registry.CharacterLoadsDue().Single().Node == next,
            "a load on a node that is gone starts again"
        );
    }

    /// <summary>SE-2982: an owner that found no copy of the ship never builds it. The join waits
    /// character.lostNodeSeconds for it, then goes to the owner, and the player respawns there. An owner that says
    /// nothing gets character.buildWaitSeconds.</summary>
    private static void TestCharacterBoardedHeld()
    {
        BoardedHeld(true, GatewayRegistry.CharacterLostNodeHold);
        BoardedHeld(false, TimeSpan.FromSeconds(900));
    }

    /// <summary>SE-2982: the ship's owner needs 300 s to build it, and the ship brings the body. A join that gave up after
    /// 120 s made the player dead and left the body aboard as an orphan with a copy of its items.</summary>
    private static void TestCharacterBoardedSlowBuild()
    {
        using var bed = new UnitBed();
        bed.Pass(TimeSpan.FromSeconds(1));
        Report(bed, "one", Body(bed.NowMs, carrier: TestUnit) with { Body = "boarding" });
        string owner = Killed(bed);
        for (int second = 0; second < 300; second += 5)
        {
            bed.Beat(owner, UnitReportOf(UnitReport.Sim, bed.Row.Epoch));
            Report(bed, owner, Body(bed.NowMs) with { Character = 0, Dead = true });
            UnitAssert(
                Holds(bed)
                    && bed.Registry.CharacterLoadsDue().Length == 0
                    && bed.Registry.CharacterUnitOf(CharacterClient)
                        is { Dead: false, Character: 41 },
                $"the owner is still building the ship after {second} s"
            );
            bed.Pass(TimeSpan.FromSeconds(5));
        }
        bed.Beat(owner, Built(bed));
        Report(bed, owner, Body(bed.NowMs) with { Character = 0, Dead = true });
        UnitAssert(Holds(bed), "built, and no sample of the bodies since");
        bed.Pass(TimeSpan.FromSeconds(1));
        Report(bed, owner, Body(bed.NowMs, carrier: TestUnit, online: false));
        UnitAssert(
            RouteNode(bed) == owner
                && bed.Registry.CharacterLoadsDue().Length == 0
                && bed.Registry.CharacterUnitOf(CharacterClient)
                    is { Dead: false, Character: 41, Carrier: TestUnit },
            "the join gets the body that came with the ship"
        );
    }

    private static void BoardedHeld(bool noCopy, TimeSpan hold)
    {
        using var bed = new UnitBed();
        bed.Pass(TimeSpan.FromSeconds(1));
        Report(bed, "one", Body(bed.NowMs, carrier: TestUnit) with { Body = "boarding" });
        string owner = Killed(bed);
        bed.Beat(owner, UnitReportOf(UnitReport.Sim, bed.Row.Epoch) with { NoCopy = noCopy });
        CharacterUnitReport Bodyless() => Body(bed.NowMs) with { Character = 0, Dead = true };
        UnitAssert(Holds(bed), "the join waits for the ship");
        Report(bed, owner, Bodyless());
        bed.Pass(hold - TimeSpan.FromSeconds(1));
        Report(bed, owner, Bodyless());
        UnitAssert(
            Holds(bed) && bed.Registry.CharacterUnitOf(CharacterClient) is { Dead: false },
            $"all of {hold.TotalSeconds} s"
        );
        bed.Pass(TimeSpan.FromSeconds(1));
        UnitAssert(
            RouteNode(bed) == owner && bed.Registry.CharacterLoadsDue().Length == 0,
            "then the join goes to the owner"
        );
        Report(bed, owner, Bodyless());
        UnitAssert(
            bed.Registry.CharacterUnitOf(CharacterClient) is { Dead: true }
                && bed.Registry.CharacterSaveOf(CharacterClient) == null,
            "where the player respawns"
        );
    }

    /// <summary>SE-2849: a join with no save of its body waits character.joinBuildSeconds at most until the ship's owner
    /// has built the ship and sampled its bodies: without that the player got the respawn screen before its body came
    /// with the ship. A client that is still connected doesn't wait.</summary>
    private static void TestCharacterJoinUnbuilt()
    {
        string? Connected(UnitBed bed) =>
            bed.Registry.ResolveClientRoute(CharacterClient, connected: true)?.Node;

        // The ship of a lost node, built 40 s later.
        using (var bed = new UnitBed())
        {
            bed.Pass(TimeSpan.FromSeconds(1));
            Report(bed, "one", Body(bed.NowMs, carrier: TestUnit));
            UnitAssert(RouteNode(bed) == "one", "the ship is there: no wait");
            string owner = Killed(bed);
            bed.Beat(owner, UnitReportOf(UnitReport.Sim, bed.Row.Epoch));
            UnitAssert(Holds(bed), "the join waits for the ship of the lost node");
            UnitAssert(Connected(bed) == owner, "a connected client doesn't");
            bed.Pass(TimeSpan.FromSeconds(40));
            UnitAssert(Holds(bed), "40 s later as well");
            bed.Beat(owner, Built(bed));
            UnitAssert(Holds(bed), "the ship is there, and no sample of the bodies since");
            Report(bed, owner, Body(bed.NowMs, carrier: TestUnit, online: false));
            UnitAssert(RouteNode(bed) == owner, "the body came with the ship");
        }

        // The ship isn't there in time, or its owner has no copy of it.
        foreach (bool noCopy in new[] { false, true })
            using (var bed = new UnitBed())
            {
                bed.Pass(TimeSpan.FromSeconds(1));
                Report(bed, "one", Body(bed.NowMs, carrier: TestUnit));
                string owner = Killed(bed);
                bed.Beat(
                    owner,
                    UnitReportOf(UnitReport.Sim, bed.Row.Epoch) with
                    {
                        NoCopy = noCopy,
                    }
                );
                UnitAssert(Holds(bed), "the join waits");
                bed.Pass(TimeSpan.FromSeconds(59));
                UnitAssert(Holds(bed), "for 60 s");
                bed.Pass(TimeSpan.FromSeconds(1));
                UnitAssert(RouteNode(bed) == owner, "and no longer");
                bed.Pass(TimeSpan.FromSeconds(1));
                UnitAssert(RouteNode(bed) == owner, "the wait doesn't start again");
            }

        // Off.
        using (var bed = new UnitBed())
        {
            bed.Registry.SetHandoverConfig(
                new Dictionary<string, string?> { ["character.joinBuildSeconds"] = "0" }
            );
            bed.Pass(TimeSpan.FromSeconds(1));
            Report(bed, "one", Body(bed.NowMs, carrier: TestUnit));
            string owner = Killed(bed);
            UnitAssert(RouteNode(bed) == owner, "0 is off");
        }

        // A Gateway restart: the owner's next report and sample are enough.
        using (var bed = new UnitBed())
        {
            bed.Pass(TimeSpan.FromSeconds(1));
            Report(bed, "one", Body(bed.NowMs, carrier: TestUnit));
            bed.Reopen();
            bed.Pass(TimeSpan.FromSeconds(1));
            UnitAssert(Holds(bed), "a new Registry hasn't heard of the ship yet");
            Report(bed, "one", Body(bed.NowMs, carrier: TestUnit));
            UnitAssert(RouteNode(bed) == "one", "one report later the join goes on");
        }

        // An offline ship: the join loads it and waits until it is there.
        using (var bed = new UnitBed())
        {
            bed.Pass(TimeSpan.FromSeconds(1));
            Report(bed, "one", Body(bed.NowMs, carrier: TestUnit));
            bed.Registry.UnloadUnit(TestUnit);
            bed.Beat("one", UnitReportOf(UnitReport.Sim, 1, handled: 1));
            SaveTestUnit(bed, "one", 100);
            bed.Beat("one", Offer(1, 1, 100));
            UnitAssert(Holds(bed) && !bed.Row.Offline, "the join loads the ship");
            UnitAssert(Holds(bed), "and waits until it is there");
            bed.Pass(TimeSpan.FromSeconds(1));
            Report(bed, "one", Body(bed.NowMs, carrier: TestUnit, online: false));
            UnitAssert(RouteNode(bed) == "one", "then it goes to the ship");
        }

        // A flip: the wait ends with the new owner's first place and sample.
        using (var bed = new UnitBed())
        {
            bed.Pass(TimeSpan.FromSeconds(1));
            Report(bed, "one", Body(bed.NowMs, carrier: TestUnit, online: false));
            long grant = bed.Registry.GrantUnit(TestUnit, "two");
            bed.Beat("two", UnitReportOf(UnitReport.Sim, grant));
            UnitAssert(Holds(bed), "a join right after the flip waits for the ship");
            bed.Pass(TimeSpan.FromSeconds(1));
            Report(bed, "two", Body(bed.NowMs, carrier: TestUnit, online: false));
            UnitAssert(RouteNode(bed) == "two", "a second later it goes to the new owner");
        }
    }

    /// <summary>The unit's owner has built it and sampled its bodies.</summary>
    private static void Build(UnitBed bed)
    {
        UnitNode owner = bed.Row.Owner;
        bed.Beat(owner.Node, Built(bed));
        bed.Registry.ReportCharacters(owner.Node, owner.Epoch, [], bed.NowMs + 1);
    }

    private static UnitReport Built(UnitBed bed) =>
        UnitReportOf(UnitReport.Sim, bed.Row.Epoch) with
        {
            Place = new UnitPlace(0, 0, 0, 20, true),
        };

    /// <summary>SE-2982: a player rejoins its unloaded ship and is online on the ship's node before the ship is built. The
    /// node reports it without a body for a moment, which is no death: the row and the body's save stay. Without a
    /// body once the ship is there, it is one.</summary>
    private static void TestCharacterRejoinUnbuilt()
    {
        using var bed = new UnitBed();
        bed.Pass(TimeSpan.FromSeconds(1));
        Report(
            bed,
            "one",
            Body(bed.NowMs, carrier: TestUnit) with
            {
                Body = "boarding",
            },
            built: false
        );
        bed.Pass(TimeSpan.FromSeconds(90));
        CharacterUnitReport bodyless = Body(bed.NowMs) with { Character = 0, Dead = true };
        Report(bed, "one", bodyless);
        UnitAssert(
            bed.Registry.CharacterUnitOf(CharacterClient)
                is { Dead: false, Character: 41, Carrier: TestUnit },
            "the ship isn't built: the row stays"
        );
        UnitAssert(
            bed.Registry.CharacterSaveOf(CharacterClient) != null,
            "and so does the body's save"
        );
        bed.Beat("one", Built(bed));
        Report(bed, "one", bodyless with { At = bed.NowMs + 1 });
        UnitAssert(
            bed.Registry.CharacterUnitOf(CharacterClient) is { Dead: false },
            "no sample of the bodies since it was built"
        );
        bed.Pass(TimeSpan.FromSeconds(5));
        Report(bed, "one", bodyless with { At = bed.NowMs });
        UnitAssert(
            bed.Registry.CharacterUnitOf(CharacterClient) is { Dead: true }
                && bed.Registry.CharacterSaveOf(CharacterClient) == null,
            "the ship is there and has no body of the player"
        );
    }

    /// <summary>A body that dies on the target before its first living report there: the row still names the source, which
    /// reported it as sent or no more at all. The death takes the row. Without a report from either side the row lets go
    /// after character.lostNodeSeconds.</summary>
    private static void TestCharacterDeadOnArrival()
    {
        CharacterUnitReport Sent(long at, long since) =>
            Body(at, carrier: TestUnit, transit: true, online: false) with
            {
                SentAt = since,
            };
        CharacterUnitReport Corpse(long at) =>
            Body(at, dead: true, online: false) with
            {
                Character = 41,
            };
        UnitBed Flipped(out long sent)
        {
            var bed = new UnitBed();
            bed.Pass(TimeSpan.FromSeconds(1));
            Report(bed, "one", Body(bed.NowMs, carrier: TestUnit, online: false));
            long grant = bed.Registry.GrantUnit(TestUnit, "two");
            sent = bed.NowMs + 1;
            Report(bed, "one", Sent(sent, sent));
            bed.Beat("two", UnitReportOf(UnitReport.Sim, grant));
            bed.Pass(TimeSpan.FromSeconds(1));
            return bed;
        }

        using (UnitBed bed = Flipped(out long sent))
        {
            Report(bed, "two", Corpse(bed.NowMs));
            UnitAssert(
                bed.Registry.CharacterUnitOf(CharacterClient) is { Dead: true, Node: "two" },
                "the death on the target takes the row in transit"
            );
            Report(bed, "one", Sent(bed.NowMs + 1, sent));
            UnitAssert(
                bed.Registry.CharacterUnitOf(CharacterClient) is { Dead: true },
                "the source's copy does not take it back"
            );
            UnitAssert(RouteNode(bed) == "two", "the join gets the respawn screen");
        }

        // The source's report of the body as sent never came: the row names it as the living body's node.
        using (var bed = new UnitBed())
        {
            bed.Pass(TimeSpan.FromSeconds(1));
            Report(bed, "one", Body(bed.NowMs, online: false));
            bed.Pass(TimeSpan.FromSeconds(1));
            Report(bed, "two", Corpse(bed.NowMs) with { Character = 40 });
            bed.Pass(GatewayRegistry.CharacterDeadOverride);
            Report(bed, "two", Corpse(bed.NowMs) with { Character = 40 });
            UnitAssert(
                bed.Registry.CharacterUnitOf(CharacterClient) is { Dead: false },
                "an older life's corpse is not the body's death"
            );
            Report(bed, "two", Corpse(bed.NowMs));
            UnitAssert(
                bed.Registry.CharacterUnitOf(CharacterClient) is { Dead: true, Node: "two" },
                "the corpse of the row's body is, once its node no longer reports it"
            );
        }

        // Dropped by the source, never reported by the target.
        using (UnitBed bed = Flipped(out _))
        {
            bed.Registry.SweepLostCharacterRows();
            UnitAssert(Holds(bed), "a join waits for the body");
            bed.Pass(GatewayRegistry.CharacterLostNodeHold);
            bed.Pass(TimeSpan.FromSeconds(1));
            bed.Registry.SweepLostCharacterRows();
            Build(bed);
            UnitAssert(RouteNode(bed) == "two", "then it goes to the unit's node");
        }
    }

    /// <summary>A body save is on disk before the heartbeat's answer (SE-2942's group commit): a Registry that crashes
    /// right after the answer still has it, and so does one that crashes after a death dropped it. A crash before the
    /// answer leaves the node without an acknowledgment, so it sends the save again and the new Registry takes it.</summary>
    private static void TestCharacterSaveRegistryCrash()
    {
        using var bed = new UnitBed();
        bed.Pass(TimeSpan.FromSeconds(1));
        long before = bed.Registry.UnitGroupCommits;
        Report(bed, "two", Body(bed.NowMs) with { Body = "body-1" });
        UnitAssert(
            bed.Registry.UnitGroupCommits > before,
            "the heartbeat with a body save waited for a group commit"
        );
        string CrashCopyNow() =>
            CrashCopy(
                BedFolder(bed),
                Path.Combine(Path.GetTempPath(), "character-save-crash-" + Guid.NewGuid())
            );
        string crash = CrashCopyNow();
        try
        {
            using var crashed = new GatewayRegistry(crash, Admission);
            UnitAssert(
                crashed.CharacterSaveOf(CharacterClient)?.Body == "body-1",
                "the answered body save survived the crash"
            );
            // The node never heard an answer from a Registry that crashed first: it sends the save again.
            NodeRegistration two = bed.Nodes["two"];
            crashed.ReportCharacters(
                two.Node,
                two.Epoch,
                [Body(bed.NowMs + 1) with { Body = "body-2" }]
            );
        }
        finally
        {
            Directory.Delete(crash, true);
        }
        long beforeDeath = bed.Registry.UnitGroupCommits;
        Report(bed, "two", Body(bed.NowMs + 2, dead: true));
        UnitAssert(
            bed.Registry.UnitGroupCommits > beforeDeath,
            "a death's drop of the save waited for a group commit"
        );
        crash = CrashCopyNow();
        try
        {
            using var crashed = new GatewayRegistry(crash, Admission);
            UnitAssert(
                crashed.CharacterSaveOf(CharacterClient) == null,
                "the answered drop survived the crash: no save of a dead body comes back"
            );
        }
        finally
        {
            Directory.Delete(crash, true);
        }
        long beforeRow = bed.Registry.UnitGroupCommits;
        Report(bed, "two", Body(bed.NowMs + 3, x: 5));
        UnitAssert(
            bed.Registry.UnitGroupCommits == beforeRow,
            "a report without a save doesn't wait for a commit"
        );
    }
}
