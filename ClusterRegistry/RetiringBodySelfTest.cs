namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-3095: a retiring node unloaded a ship with a logged-off player's body aboard. The body's row kept naming the
    /// node, which stayed open for the five minutes of the drain's patience with no unit and no body on it. A body goes
    /// with its unit, so the row holds the node only until the node's own samples show that it kept no body.
    /// </summary>
    private static void TestRetiringBodyAboard()
    {
        using var bed = new UnitBed();
        bed.Pass(TimeSpan.FromSeconds(1));
        void Sample(params CharacterUnitReport[] bodies)
        {
            NodeRegistration one = bed.Nodes["one"];
            bed.Registry.ReportCharacters(one.Node, one.Epoch, bodies, bed.NowMs);
        }
        void Unload()
        {
            long unload = bed.Registry.UnloadUnit(TestUnit);
            long epoch = bed.Row.Epoch;
            bed.Beat("one", UnitReportOf(UnitReport.Sim, epoch, handled: unload));
            SaveTestUnit(bed, "one", bed.NowMs);
            bed.Beat("one", Offer(epoch, unload, bed.NowMs));
            UnitAssert(bed.Row.Offline, "the ship is offline");
        }
        Report(bed, "one", Body(bed.NowMs, carrier: TestUnit, online: false));
        bed.Pass(TimeSpan.FromSeconds(10));
        Sample();
        UnitAssert(bed.Registry.Working("one"), "the node simulates the ship with the body");
        Report(bed, "one", Body(bed.NowMs, carrier: TestUnit, online: false));
        Unload();
        UnitAssert(
            bed.Registry.CharacterUnits()[CharacterClient] is { Node: "one", Dead: false },
            "the row still names the node that unloaded the ship"
        );
        bed.Pass(TimeSpan.FromSeconds(1));
        Sample();
        UnitAssert(
            bed.Registry.Working("one"),
            "the node may have kept the body: it has not sampled its bodies long enough since"
        );
        bed.Pass(GatewayRegistry.CharacterCarrierHold);
        UnitAssert(
            bed.Registry.Working("one"),
            "a node whose game thread is busy sends its old sample, which says nothing new"
        );
        Sample();
        UnitAssert(
            !bed.Registry.Working("one"),
            "the ship is offline and the body in its save: the node is free to close"
        );

        // The body stayed behind when the ship left.
        Sample(Body(bed.NowMs, online: false));
        bed.Pass(TimeSpan.FromMinutes(1));
        Sample();
        UnitAssert(bed.Registry.Working("one"), "a body alone holds its node");
    }

    /// <summary>
    /// SE-3095: a body was removed while its player was away and aboard a ship that then moved to another node. The row
    /// kept naming the old node, the join went to the ship's node, and the away check reconnected the session after its
    /// grace whenever the client took longer than that to load the world.
    /// </summary>
    private static void TestRemovedBodyAboard()
    {
        using var bed = new UnitBed();
        bed.Pass(TimeSpan.FromSeconds(1));
        Report(bed, "one", Body(bed.NowMs, carrier: TestUnit, online: false));
        bed.Registry.UnloadUnit(TestUnit);
        bed.Beat("one", UnitReportOf(UnitReport.Sim, 1, handled: 1));
        SaveTestUnit(bed, "one", 100);
        bed.Beat("one", Offer(1, 1, 100));
        UnitAssert(
            bed.Registry.CharacterSessionNode(CharacterClient) == "one",
            "an offline ship: the row's node"
        );
        bed.Registry.LoadUnit(TestUnit, "three");
        Build(bed);
        UnitAssert(
            RouteNode(bed) == "three"
                && bed.Registry.CharacterUnits()[CharacterClient].Node == "one",
            "the join goes to the ship's node, the row still names the old one"
        );
        UnitAssert(
            bed.Registry.CharacterSessionNode(CharacterClient) == "three",
            $"so does the away check: {bed.Registry.CharacterSessionNode(CharacterClient)}"
        );
        // The old node is recycled before the client has loaded the world.
        bed.Nodes["one"] = Register(bed.Registry, "one", "ep-one", Guid.NewGuid());
        bed.Pass(TimeSpan.FromSeconds(1));
        UnitAssert(
            bed.Registry.CharacterSessionNode(CharacterClient) == "three",
            $"also once the row's epoch is gone: {bed.Registry.CharacterSessionNode(CharacterClient)}"
        );
        bed.Pass(GatewayRegistry.CharacterDeadOverride);
        Build(bed);
        Report(bed, "three", Body(bed.NowMs, dead: true));
        UnitAssert(
            bed.Registry.CharacterSessionNode(CharacterClient) == null,
            "the ship's node says there is no body: the player respawns there"
        );
    }
}
