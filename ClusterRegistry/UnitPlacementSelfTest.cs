namespace ClusterRegistry;

/// <summary>SE-2881: placement v1's rule (<see cref="DirectGateway.DecideUnit"/>), one case per decision.</summary>
internal static partial class SelfTest
{
    private static DirectGateway.PlayerPlace Player(string node, double x) =>
        new(
            node,
            new PartitionInfo(
                (ulong)(1000 + x),
                1,
                false,
                new PartitionSphere(x, 0, 0, 1),
                0,
                [76561198000000001UL]
            )
        );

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
            Decide(PlacedRow(), here with { Aboard = true }, [Player("two", 1000)]).Move
                == DirectGateway.UnitMove.None,
            "a unit with a seated player stays (SE-2861)"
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
                == DirectGateway.UnitMove.None,
            "a unit with a seated player is never unloaded"
        );
        // SE-2899: a fast player wakes nothing.
        var ride = new UnitPlace(3000, 0, 0, 40, true, true);
        UnitAssert(
            DirectGateway.FastPlayer(Player("two", 3000), [ride]),
            "a player inside a fast unit with a player aboard is fast"
        );
        UnitAssert(
            !DirectGateway.FastPlayer(Player("two", 3100), [ride]),
            "a player outside it is not"
        );
        UnitAssert(
            DirectGateway.FastPlayer(
                Player("two", 3000) with
                {
                    Partition = Player("two", 3000).Partition with { Fast = true },
                },
                []
            ),
            "a player of a fast partition is fast"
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
