namespace ClusterRegistry;

/// <summary>SE-2881: placement v1's rule (<see cref="DirectGateway.DecideUnit"/>), one case per decision.</summary>
internal static partial class SelfTest
{
    private static DirectGateway.PlayerPlace Player(string node, double x, double speed = 0) =>
        new(node, x, 0, 0, speed);

    private static UnitRow PlacedRow(string owner = "one") =>
        new()
        {
            Unit = TestUnit,
            Owner = new UnitNode(owner, 1),
            Epoch = 1,
            Next = 2,
        };

    private static void TestUnitPlacement()
    {
        var served = new HashSet<string> { "one", "two" };
        var idle = TimeSpan.FromSeconds(120);
        DirectGateway.UnitDecision Decide(
            UnitRow row,
            UnitPlace? place,
            DirectGateway.PlayerPlace[] players,
            TimeSpan? idleFor = null,
            TimeSpan? grantAge = null
        ) => DirectGateway.DecideUnit(row, place, grantAge, players, served, 5000, idleFor, idle);
        var here = new UnitPlace(0, 0, 0, 50, false);

        var offline = PlacedRow();
        offline.Offline = true;
        offline.Sphere = [0, 0, 0, 50];
        UnitAssert(
            Decide(offline, null, [Player("two", 3000)])
                is { Move: DirectGateway.UnitMove.Load, Node: "two" },
            "an offline unit loads on the near player's node"
        );
        UnitAssert(
            Decide(offline, null, [Player("two", 9000)]).Move == DirectGateway.UnitMove.None,
            "a far player loads nothing"
        );
        offline.Sphere = null;
        UnitAssert(
            Decide(offline, null, [Player("two", 10)]).Move == DirectGateway.UnitMove.None,
            "an offline unit without a sphere is not placed"
        );

        UnitAssert(
            Decide(PlacedRow(), here, [Player("two", 1000)])
                is { Move: DirectGateway.UnitMove.Grant, Node: "two" },
            "granted to the node of the only near player"
        );
        UnitAssert(
            Decide(PlacedRow(), here, [Player("two", 1000), Player("one", 1100)]).Move
                == DirectGateway.UnitMove.None,
            "a player of the owner's node about as near keeps it"
        );
        UnitAssert(
            Decide(PlacedRow(), here, [Player("two", 1000), Player("one", 4000)]).Move
                == DirectGateway.UnitMove.Grant,
            "a player of the owner's node much farther does not"
        );
        UnitAssert(
            Decide(PlacedRow(), here with { Aboard = true }, [Player("two", 1000)])
                is { Move: DirectGateway.UnitMove.Grant, Node: "two" },
            "SE-2940: a unit with a player seated in it moves like any other, the player with it"
        );
        UnitAssert(
            Decide(PlacedRow(), here, [Player("two", 6000)]).Move == DirectGateway.UnitMove.None,
            "between the wake and the unload range nothing moves"
        );
        UnitAssert(
            Decide(PlacedRow("three"), here, [Player("two", 1000)]).Move
                == DirectGateway.UnitMove.None,
            "a unit of a node not reporting is not placed"
        );
        UnitAssert(
            Decide(PlacedRow(), null, [Player("two", 1000)]).Move == DirectGateway.UnitMove.None,
            "a unit whose place is unknown is not placed"
        );

        UnitAssert(
            Decide(PlacedRow(), here, [Player("two", 9000)]).Move == DirectGateway.UnitMove.Idle,
            "nobody near starts the idle time"
        );
        UnitAssert(
            Decide(PlacedRow(), here, [], idleFor: TimeSpan.FromSeconds(60)).Move
                == DirectGateway.UnitMove.Idle,
            "not idle long enough"
        );
        UnitAssert(
            Decide(PlacedRow(), here, [], idleFor: idle).Move == DirectGateway.UnitMove.Unload,
            "unloaded once idle long enough"
        );
        UnitAssert(
            Decide(PlacedRow(), here with { Aboard = true }, [], idleFor: idle).Move
                == DirectGateway.UnitMove.Unload,
            "SE-2940: a unit with only a logged-off player's body aboard unloads, the body with it"
        );
        // SE-2899: a fast player wakes nothing; SE-2940: the players are the characters on serving nodes.
        CharacterPlace Place(string node, double speed = 0, bool fast = false) =>
            new(1, node, 0, 3000, 0, 0, speed, fast);
        UnitAssert(
            DirectGateway.PlayersOf(
                [
                    Place("two"),
                    Place("two", 360),
                    Place("two", 600),
                    Place("two", 0, true),
                    Place("three"),
                ],
                served,
                500
            )
                is [{ Speed: 0 }, { Speed: 360 }],
            "fast characters (by speed or riding a fast unit) and those of nodes not serving are no players"
        );

        // SE-2913: a pinned unit goes to its pin node and stays, whoever is near.
        UnitAssert(
            DirectGateway.DecidePinned(PlacedRow(), "two", null, served)
                is { Move: DirectGateway.UnitMove.Grant, Node: "two" },
            "a pinned unit is granted to its pin node"
        );
        UnitAssert(
            DirectGateway.DecidePinned(PlacedRow("two"), "two", null, served).Move
                == DirectGateway.UnitMove.None,
            "a unit on its pin node stays (never unloaded)"
        );
        // SE-3034: a remote use summons its unit again every 30 s, also while the grant to that node is under way.
        var arriving = PlacedRow();
        arriving.Grant = new UnitGrant(new UnitNode("two", 1), 2);
        UnitAssert(
            DirectGateway.DecidePinned(arriving, "two", TimeSpan.FromHours(1), served).Move
                == DirectGateway.UnitMove.None,
            "a unit already granted to the summoning node gets no second grant, and the grant is not withdrawn"
        );
        var pinnedOffline = PlacedRow();
        pinnedOffline.Offline = true;
        UnitAssert(
            DirectGateway.DecidePinned(pinnedOffline, "two", null, served)
                is { Move: DirectGateway.UnitMove.Load, Node: "two" },
            "a pinned offline unit loads on its pin node"
        );
        UnitAssert(
            DirectGateway.DecidePinned(PlacedRow(), "gone", null, served).Move
                == DirectGateway.UnitMove.None,
            "a pin to a node that does not serve moves nothing"
        );

        // SE-2913: of the players in range, the one that may reach the unit first gets it.
        UnitAssert(
            Decide(PlacedRow(), here, [Player("one", 500), Player("two", 2000, 300)])
                is { Move: DirectGateway.UnitMove.Grant, Node: "two" },
            "a player racing in (7 s away) takes the unit from a parked one 500 m away (50 s)"
        );
        UnitAssert(
            Decide(PlacedRow(), here, [Player("one", 200), Player("two", 2000, 300)]).Move
                == DirectGateway.UnitMove.None,
            "a parked player 200 m away (20 s) keeps the unit against one 7 s away (hysteresis)"
        );
        UnitAssert(
            Decide(PlacedRow(), here, [Player("one", 2000), Player("two", 6000, 1000)]).Move
                == DirectGateway.UnitMove.None,
            "a fast player beyond wakeMeters does not take the unit"
        );

        // SE-3055: a player who passes takes no slower unit along.
        DirectGateway.UnitDecision Pass(
            UnitPlace place,
            DirectGateway.PlayerPlace[] players,
            bool retiring = false,
            double reach = 0
        ) =>
            DirectGateway.DecideUnit(
                PlacedRow(),
                place,
                null,
                players,
                served,
                5000,
                null,
                idle,
                retiring,
                passMps: 30,
                passReach: reach
            );
        DirectGateway.PlayerPlace Aboard(double gap, bool held = false) =>
            Player("two", gap, 80) with
            {
                Aboard = true,
                Held = held,
            };
        UnitAssert(
            Decide(PlacedRow(), here, [Player("two", 700, 80)]).Move
                == DirectGateway.UnitMove.Grant,
            "SE-3055: without unit.passMps a passing player takes the unit (known positive)"
        );
        UnitAssert(
            Pass(here, [Player("two", 700, 80)]).Move == DirectGateway.UnitMove.None,
            "SE-3055: a passing player takes no base, also with nobody else near"
        );
        UnitAssert(
            Pass(here, [Player("one", 400), Player("two", 700, 80)]).Move
                == DirectGateway.UnitMove.None,
            "SE-3055: a passing player takes no base from the player who is there"
        );
        // 80 m/s * 7 s = 560 m.
        UnitAssert(
            Pass(here, [Player("two", 400, 80)], reach: 7)
                is { Move: DirectGateway.UnitMove.Grant, Node: "two" },
            "SE-3055: the base comes to one on foot who may be there in 7 s"
        );
        UnitAssert(
            Pass(here, [Player("two", 700, 80)], reach: 7).Move == DirectGateway.UnitMove.None,
            "SE-3055: not from farther away"
        );
        UnitAssert(
            Pass(here, [Aboard(400)], reach: 7).Move == DirectGateway.UnitMove.None,
            "SE-3055: a ship goes to the base instead, by the contact course"
        );
        UnitAssert(
            Pass(here, [Aboard(400, held: true)], reach: 7)
                is { Move: DirectGateway.UnitMove.Grant, Node: "two" },
            "SE-3055: the base comes to a ship that is held on its node"
        );
        UnitAssert(
            Pass(here with { Speed = 8 }, [Player("two", 700, 80)]).Move
                == DirectGateway.UnitMove.None,
            "SE-3055: nor a ship at work near it"
        );
        UnitAssert(
            Pass(here with { Speed = 80 }, [Player("two", 700, 80)])
                is { Move: DirectGateway.UnitMove.Grant, Node: "two" },
            "SE-3055: a unit as fast as the player goes along"
        );
        UnitAssert(
            Pass(here, [Player("two", 700, 29)])
                is { Move: DirectGateway.UnitMove.Grant, Node: "two" },
            "SE-3055: a player who slows down gets the base"
        );
        UnitAssert(
            Pass(here, [Player("three", 300, 80), Player("two", 700, 5)])
                is { Move: DirectGateway.UnitMove.Grant, Node: "two" },
            "SE-3055: a passing player doesn't keep the base from one who stays"
        );
        UnitAssert(
            Pass(here, [Player("one", 300, 80), Player("two", 700, 5)]).Move
                == DirectGateway.UnitMove.None,
            "SE-3055: a passing player of the owner's node keeps the base there"
        );
        UnitAssert(
            Pass(here, [Player("two", 700, 80)], retiring: true)
                is { Move: DirectGateway.UnitMove.Grant, Node: "two" },
            "SE-3055: a retiring node's base goes to a passing player's node, too"
        );

        // SE-2913: a retiring node's unit leaves it.
        DirectGateway.UnitDecision Retiring(DirectGateway.PlayerPlace[] players) =>
            DirectGateway.DecideUnit(
                PlacedRow(),
                here,
                null,
                players,
                served,
                5000,
                null,
                idle,
                true
            );
        UnitAssert(
            Retiring([Player("two", 4000)]) is { Move: DirectGateway.UnitMove.Grant, Node: "two" },
            "a retiring node's unit goes to another node's player within range, without hysteresis"
        );
        UnitAssert(
            Retiring([Player("two", 6000)]).Move == DirectGateway.UnitMove.Unload,
            "a retiring node's unit at the edge of a player's range unloads"
        );
        UnitAssert(
            Retiring([]).Move == DirectGateway.UnitMove.Unload,
            "a retiring node's unit with no player near unloads at once"
        );
        UnitAssert(
            Retiring([Player("one", 100)]).Move == DirectGateway.UnitMove.None,
            "a retiring node's unit near that node's own player waits for its partition to move"
        );

        // SE-2913: units beyond a player's near range spread over the nodes of the player's host.
        var spread = new UnitSpread(
            (from, _) => from == "one" ? "two" : "one",
            (owner, player) => owner != player,
            _ => true,
            500,
            10
        );
        DirectGateway.UnitDecision Spread(UnitRow row, DirectGateway.PlayerPlace[] players) =>
            DirectGateway.DecideUnit(
                row,
                here,
                null,
                players,
                served,
                5000,
                null,
                idle,
                false,
                spread
            );
        UnitAssert(
            Spread(PlacedRow(), [Player("one", 2000)])
                is { Move: DirectGateway.UnitMove.Grant, Node: "two", Spread: true },
            "a unit beyond its player's near range moves to another node of the player's host"
        );
        UnitAssert(
            Spread(PlacedRow("two"), [Player("one", 2000)]).Move == DirectGateway.UnitMove.None,
            "a spread unit stays on its node while its player is beyond the near range"
        );
        UnitAssert(
            Spread(PlacedRow("two"), [Player("one", 300)])
                is { Move: DirectGateway.UnitMove.Grant, Node: "one" },
            "a spread unit comes to its player's node once inside the near range"
        );
        UnitAssert(
            Spread(PlacedRow(), [Player("one", 600)]).Move == DirectGateway.UnitMove.None,
            "a unit just past the near range stays (hysteresis)"
        );
        UnitAssert(
            DirectGateway
                .DecideUnit(
                    PlacedRow(),
                    here,
                    null,
                    [Player("one", 2000)],
                    served,
                    5000,
                    null,
                    idle,
                    false,
                    null
                )
                .Move == DirectGateway.UnitMove.None,
            "without the spread a unit stays on its player's node"
        );
        DirectGateway.UnitMove SpreadWith(UnitSpread with) =>
            DirectGateway
                .DecideUnit(
                    PlacedRow(),
                    here,
                    null,
                    [Player("one", 2000)],
                    served,
                    5000,
                    null,
                    idle,
                    false,
                    with
                )
                .Move;
        UnitAssert(
            SpreadWith(spread with { Overloaded = _ => false }) == DirectGateway.UnitMove.None,
            "SE-2917: a node within its load budget keeps a far unit"
        );
        UnitAssert(
            SpreadWith(spread with { Target = (_, _) => null }) == DirectGateway.UnitMove.None,
            "SE-2917: a unit whose move doesn't pay stays"
        );
        var loads = new Dictionary<string, double>
        {
            ["one"] = 700000,
            ["two"] = 300000,
            ["three"] = 100000,
            ["far"] = 0,
        };
        double Route(string from, string to) =>
            to == "three" ? 4
            : to == "far" ? double.PositiveInfinity
            : 1;
        string? Pick(double load) =>
            DirectGateway.SpreadTarget(
                "one",
                load,
                ["one", "two", "three", "far"],
                loads,
                600000,
                150000,
                120,
                Route
            );
        UnitAssert(
            Pick(5000) == "two",
            "SE-2917: the same host first, though another host is less loaded"
        );
        UnitAssert(
            Pick(1000) == null,
            "SE-2917: a unit of 1000 us/s doesn't pay for a 150 ms move in 120 s"
        );
        UnitAssert(
            Pick(250000) == "three",
            "SE-2917: a unit that would push the same-host node over 85% goes to another host"
        );
        UnitAssert(
            Pick(500000) == null,
            "SE-2917: no node has room, and another region never counts"
        );

        // SE-2913: placement's pace.
        var pacer = new UnitMovePacer(2, new HashSet<string> { "old" }, new() { ["two"] = 1 });
        DirectGateway.UnitDecision Move(DirectGateway.UnitMove move, string node) =>
            new(move, node);
        UnitAssert(
            pacer.Admit(Move(DirectGateway.UnitMove.Grant, "two"))
                && !pacer.Admit(Move(DirectGateway.UnitMove.Grant, "two")),
            "a node takes grants up to the cap, counting those in flight"
        );
        UnitAssert(
            pacer.Admit(Move(DirectGateway.UnitMove.Load, "two"))
                && pacer.Admit(Move(DirectGateway.UnitMove.Load, "two"))
                && !pacer.Admit(Move(DirectGateway.UnitMove.Load, "two")),
            "a node takes loads up to the cap per pass"
        );
        UnitAssert(
            !pacer.Admit(Move(DirectGateway.UnitMove.Grant, "old"))
                && !pacer.Admit(Move(DirectGateway.UnitMove.Load, "old")),
            "no unit goes to a retiring node"
        );
        UnitAssert(
            pacer.Admit(new DirectGateway.UnitDecision(DirectGateway.UnitMove.Unload)),
            "unloads are not paced"
        );

        var unloading = PlacedRow();
        unloading.Unload = 1;
        UnitAssert(
            Decide(unloading, here, [], idleFor: idle).Move == DirectGateway.UnitMove.None,
            "an unload pending is not asked again"
        );

        var granted = PlacedRow();
        granted.Grant = new UnitGrant(new UnitNode("two", 1), 2);
        UnitAssert(
            Decide(granted, here, [Player("two", 1000)], grantAge: TimeSpan.FromSeconds(10)).Move
                == DirectGateway.UnitMove.None,
            "a fresh grant is left to flip"
        );
        UnitAssert(
            Decide(granted, here, [Player("two", 1000)], grantAge: TimeSpan.FromSeconds(61)).Move
                == DirectGateway.UnitMove.Withdraw,
            "a grant not flipped in time is withdrawn"
        );
    }
}
