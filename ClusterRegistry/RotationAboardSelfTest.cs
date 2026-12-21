namespace ClusterRegistry;

/// <summary>
/// SE-2943 (0.3.106 smoke deploy, 2026-12-20): a rotation of local-node-0 switched an online player standing on a station
/// to the hot spare without the station or the body. The row stayed on the Closed epoch, the recycled slot took its name,
/// and the player was force-reconnected to the main menu.
/// </summary>
internal static partial class SelfTest
{
    /// <summary>A session leaves a closing node with its body: a body aboard a unit the node simulates goes with the
    /// unit's drain, a body alone by the Gateway's send, a move under way is left to finish; a client without a living
    /// body there switches as before.</summary>
    private static void TestRotationAboardSwitch()
    {
        const string Node = "local-node-0";
        const long Epoch = 415,
            Station = 72057639202193413;
        CharacterUnitRow Row(
            long carrier = 0,
            bool dead = false,
            bool transit = false,
            string node = Node,
            long epoch = Epoch
        ) =>
            new()
            {
                Identity = 31,
                Character = dead ? 0 : 41,
                Carrier = carrier,
                Node = node,
                NodeEpoch = epoch,
                Dead = dead,
                Transit = transit,
            };
        UnitRow StationOn(string node, long epoch) =>
            new() { Unit = Station, Owner = new UnitNode(node, epoch) };
        DirectGateway.CloseSwitch Of(
            CharacterUnitRow? row,
            UnitRow? carrier = null,
            bool moving = false
        ) => DirectGateway.CloseSwitchOf(row, carrier, Node, Epoch, moving);

        UnitAssert(
            Of(Row(Station), StationOn(Node, Epoch)) == DirectGateway.CloseSwitch.Stay,
            "a player standing on a station the closing node simulates stays with it: the station's drain moves it"
        );
        UnitAssert(
            Of(Row()) == DirectGateway.CloseSwitch.SendBody,
            "a body alone on the closing node goes by the Gateway's send"
        );
        UnitAssert(
            Of(Row(Station, transit: true), StationOn(Node, Epoch))
                == DirectGateway.CloseSwitch.Stay,
            "a body in a flip's final state stays for its follow"
        );
        UnitAssert(
            Of(Row(), moving: true) == DirectGateway.CloseSwitch.Stay,
            "a follow or a send under way is left to finish"
        );
        UnitAssert(
            Of(Row(dead: true)) == DirectGateway.CloseSwitch.Switch,
            "a dead player switches"
        );
        UnitAssert(Of(null) == DirectGateway.CloseSwitch.Switch, "a client without a row switches");
        UnitAssert(
            Of(Row(node: "local-node-6", epoch: 9)) == DirectGateway.CloseSwitch.Switch,
            "a body on another node: the session switches"
        );
        UnitAssert(
            Of(Row(epoch: Epoch - 1)) == DirectGateway.CloseSwitch.Switch,
            "a row of an older epoch of the node: no body here"
        );
        UnitAssert(
            Of(Row(Station), StationOn("local-node-6", 9)) == DirectGateway.CloseSwitch.Switch,
            "a station that went elsewhere already: the session switches"
        );
    }

    /// <summary>A row on a Closed node leaves the session where it is (the drain moves the body); once the node is gone and
    /// its slot runs again under the same name, the row's epoch is a lost node: the session is not the recycled node's,
    /// and a join takes the lost node path instead of going to the recycled node, which has no body. A flip of the
    /// carrier under way holds the away check too.</summary>
    private static void TestCharacterClosedEpoch()
    {
        using var bed = new UnitBed();
        bed.Pass(TimeSpan.FromSeconds(1));
        Report(bed, "two", Body(bed.NowMs));
        UnitAssert(
            bed.Registry.CharacterSessionNode(CharacterClient) == "two",
            "a body alone: its node"
        );
        NodeRegistration two = bed.Nodes["two"];
        bed.Registry.CloseNode(two.Node, two.Epoch);
        UnitAssert(
            bed.Registry.CharacterSessionNode(CharacterClient) == null,
            "a Closed node: the session stays, the drain moves the body"
        );
        bed.Registry.MarkEmpty(two.Node, two.Epoch);
        bed.Nodes["two"] = Register(bed.Registry, "two", "ep-two", Guid.NewGuid());
        bed.Pass(TimeSpan.FromSeconds(1));
        UnitAssert(
            bed.Nodes["two"].Epoch != two.Epoch
                && bed.Registry.Nodes().Single(x => x.Node == "two").State == NodeState.Active,
            "two runs again at a new epoch"
        );
        string? session = bed.Registry.CharacterSessionNode(CharacterClient);
        UnitAssert(
            session != null && session != "two",
            $"the row's epoch is gone, not the recycled two's: {session}"
        );
        UnitAssert(
            Holds(bed),
            $"a join waits for the lost node, not the recycled two: {RouteNodeOrHeld(bed)}"
        );

        // Aboard a unit: a flip under way holds the away check.
        Report(bed, "one", Body(bed.NowMs, carrier: TestUnit));
        UnitAssert(
            bed.Registry.CharacterSessionNode(CharacterClient) == "one",
            "a body aboard: its node"
        );
        bed.Registry.GrantUnit(TestUnit, "three");
        UnitAssert(
            bed.Registry.CharacterSessionNode(CharacterClient) == null,
            "a flip of its carrier under way: the session waits for the follow"
        );
    }

    private static string RouteNodeOrHeld(UnitBed bed)
    {
        try
        {
            return RouteNode(bed) ?? "default backend";
        }
        catch (RegistryBusyException busy)
        {
            return "held: " + busy.Message;
        }
    }
}
