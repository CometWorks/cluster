namespace ClusterRegistry;

/// <summary>
/// SE-2943 (units-only region rig r8, node kill): client 1's ship was on the killed node. Its join fell back to the
/// default node after character.lostNodeSeconds, before the ship was reassigned, and when the client moved on, the
/// detach of its ended session went through the main relay instead of the far relay it came in by: the default node
/// kept the player in the ghost cockpit and force-reconnected the client for 10 minutes.
/// </summary>
internal static partial class SelfTest
{
    /// <summary>A join of a body aboard a unit whose owner doesn't serve waits for the unit's next owner, past
    /// character.lostNodeSeconds, and goes there; the frame of an ended session goes through its own relay.</summary>
    private static void TestNodeKillAboard()
    {
        using var bed = new UnitBed();
        bed.Pass(TimeSpan.FromSeconds(1));
        Report(bed, "one", Body(bed.NowMs, carrier: TestUnit));
        UnitAssert(RouteNode(bed) == "one", "a body aboard routes to the unit's owner");
        NodeRegistration one = bed.Nodes["one"];
        bed.Registry.CloseNode(one.Node, one.Epoch);
        bed.Pass(GatewayRegistry.CharacterLostNodeHold + TimeSpan.FromSeconds(5));
        UnitAssert(
            bed.Row.Owner.Node == "one",
            "the unit stays with its Closed owner until it is Empty"
        );
        UnitAssert(
            HoldReason(bed).Contains("next owner"),
            $"past the lost node hold the join waits for the unit's next owner: {RouteNodeOrHeld(bed)}"
        );
        bed.Registry.MarkEmpty(one.Node, one.Epoch);
        bed.Registry.ExpireLeases();
        string next = bed.Row.Owner.Node;
        UnitAssert(next != "one", "the sweep gives the unit on");
        Build(bed);
        UnitAssert(RouteNode(bed) == next, $"the join goes to its next owner {next}");

        UnitAssert(
            DirectGateway.ClientFrameRelay("far", () => "main", "main") == "far",
            "an ended session's detach goes through the relay it came in by, not the one the lookup by id finds"
        );
        UnitAssert(
            DirectGateway.ClientFrameRelay(null, () => "far", "main") == "far",
            "without a session at hand, the relay of the client's session"
        );
        UnitAssert(
            DirectGateway.ClientFrameRelay<string>(null, () => null, "main") == "main",
            "else the main relay"
        );
    }
}
