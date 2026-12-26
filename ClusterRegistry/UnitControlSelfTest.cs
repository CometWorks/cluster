namespace ClusterRegistry;

/// <summary>
/// SE-2943: the control plane on units. The reassignment of a lost owner's units by region, save copy and host, no unit move across a link-loss
/// window, the drain of a retiring node's units to its receiver, and the region tier on character rows.
/// </summary>
internal static partial class SelfTest
{
    private static void UnitControlAssert(bool value, string what)
    {
        if (!value)
            throw new InvalidOperationException("unit control: " + what);
    }

    /// <summary>A lost owner's unit goes back to the owner before its last flip whatever its region (it may hold the
    /// flip's final state, GhostFlip AnyNodeOnLoss), else stays in its region: the region's nodes, those on a host holding
    /// a copy of the current save first.</summary>
    private static void TestUnitControlReassign()
    {
        string directory = Directory.CreateTempSubdirectory("gw-selftest-").FullName;
        TextWriter console = Console.Out;
        Console.SetOut(TextWriter.Null);
        try
        {
            DateTimeOffset now = DateTimeOffset.UnixEpoch + TimeSpan.FromDays(400);
            using var registry = new GatewayRegistry(
                directory,
                Admission,
                () => now,
                TimeSpan.FromSeconds(10)
            );
            registry.NodeRegion = node =>
                node.StartsWith("us", StringComparison.Ordinal) ? "us" : "eu";
            Dictionary<string, NodeRegistration> nodes = [];
            foreach (
                (string node, string host) in new[]
                {
                    ("eu-a", "h1"),
                    ("eu-b", "h2"),
                    ("eu-c", "h3"),
                    ("us-a", "u1"),
                    ("us-b", "u2"),
                }
            )
                nodes[node] = registry.RegisterNode(
                    Join(node, node + "-ep", Guid.NewGuid()) with
                    {
                        Host = host,
                    }
                );
            registry.ExpireLeases();
            HashSet<string> silent = [];
            void Lose(string node)
            {
                silent.Add(node);
                Elapse(
                    ref now,
                    TimeSpan.FromSeconds(11),
                    () =>
                    {
                        foreach (NodeRegistration row in nodes.Values)
                            if (!silent.Contains(row.Node))
                                registry.Heartbeat(row.Node, row.Epoch);
                    }
                );
                registry.ExpireLeases();
            }
            // A unit that flipped eu-a -> us-a: its previous owner is in another region.
            const long Moved = 7101;
            registry.CreateUnit(Moved, "eu-a");
            long grant = registry.GrantUnit(Moved, "us-a");
            registry.UnitHeartbeat(
                "us-a",
                nodes["us-a"].Epoch,
                [new UnitReport(Moved, "sim", grant)]
            );
            UnitControlAssert(registry.UnitOwner(Moved)?.Owner.Node == "us-a", "flipped to us-a");
            // A unit made on us-a, with no owner before it.
            const long Local = 7104;
            registry.CreateUnit(Local, "us-a");
            // A unit on eu-b whose current save has a copy on eu-c's host only.
            const long Copied = 7102;
            registry.CreateUnit(Copied, "eu-b");
            registry.CreateUnit(7103, "eu-c"); // eu-c has more units than eu-a
            UnitControlAssert(SaveOf(registry, Copied, nodes["eu-b"], 500), "save kept");
            UnitControlAssert(
                registry.RegisterUnitCopy(Copied, 500, "eu-c", nodes["eu-c"].Epoch, "copy-500"),
                "copy on h3"
            );
            Lose("us-a");
            UnitControlAssert(
                registry.UnitOwner(Moved)?.Owner.Node == "eu-a",
                "the flipped unit goes back to its previous owner eu-a, across regions: "
                    + registry.UnitOwner(Moved)?.Owner.Node
            );
            UnitControlAssert(
                registry.UnitOwner(Local)?.Owner.Node == "us-b",
                "a unit without a previous owner stays in its region (us-b): "
                    + registry.UnitOwner(Local)?.Owner.Node
            );
            Lose("eu-b");
            UnitControlAssert(
                registry.UnitOwner(Copied)?.Owner.Node == "eu-c",
                "the node on the host with the save's copy takes it: "
                    + registry.UnitOwner(Copied)?.Owner.Node
            );
            // The last node of the us region goes: its units leave the region.
            Lose("us-b");
            UnitControlAssert(
                registry.UnitOwner(Local)?.Owner.Node.StartsWith("eu", StringComparison.Ordinal)
                    == true,
                "a region with no live node hands its unit to another region"
            );
        }
        finally
        {
            Console.SetOut(console);
            Directory.Delete(directory, true);
        }
    }

    /// <summary>NodeLifecycle U-F2: the owner before the last flip takes a lost owner's unit back only while it is
    /// Active. A Closed one is draining (it may have reported Empty already): the unit goes to an Active node.</summary>
    private static void TestUnitControlClosedPrevious()
    {
        using var bed = new UnitBed();
        const long Unit = 7201;
        bed.Registry.CreateUnit(Unit, "one");
        long grant = bed.Registry.GrantUnit(Unit, "two");
        bed.Beat("two", new UnitReport(Unit, UnitReport.Sim, grant));
        UnitControlAssert(bed.Registry.UnitOwner(Unit)?.Owner.Node == "two", "flipped to two");
        NodeRegistration one = bed.Nodes["one"];
        bed.Registry.CloseNode(one.Node, one.Epoch);
        bed.Lose("two");
        UnitControlAssert(
            bed.Registry.UnitOwner(Unit)?.Owner.Node == "three",
            "the unit goes to the Active node, not back to the Closed one: "
                + bed.Registry.UnitOwner(Unit)?.Owner.Node
        );
    }

    private static void TestUnitControlRetiringTarget()
    {
        using var bed = new UnitBed();
        bed.Registry.NodeRegion = node => node == "three" ? "eu" : "us";
        bed.Beat("two");
        bed.Registry.BeginRetiring(["two"], "scale in");
        UnitControlAssert(bed.Registry.IsRetiring("two"), "two is retiring");
        bed.Lose("one");
        UnitControlAssert(
            bed.Registry.UnitOwner(TestUnit)?.Owner.Node == "three",
            "the last node in the owner's region is retiring, so the unit leaves the region"
        );
    }

    /// <summary>Inside a link-loss window the region node keeps its unit and nothing moves into or out of it; after the
    /// window the main host takes the unit over (unit-save-link-loss has the save side).</summary>
    private static void TestUnitControlLinkHold()
    {
        string directory = Directory.CreateTempSubdirectory("gw-selftest-").FullName;
        TextWriter console = Console.Out;
        Console.SetOut(TextWriter.Null);
        try
        {
            DateTimeOffset now = DateTimeOffset.UnixEpoch + TimeSpan.FromDays(400);
            using var registry = new GatewayRegistry(
                directory,
                Admission,
                () => now,
                TimeSpan.FromSeconds(10)
            );
            registry.RegionLinkHosts = GatewayRegistry.RegionLinkHostsFrom(
                null,
                name => name == "CLUSTER_REGION_LINK_HOSTS" ? "eu1=30" : null
            );
            NodeRegistration On(string node, string host) =>
                registry.RegisterNode(
                    Join(node, node + "-ep", Guid.NewGuid()) with
                    {
                        Host = host,
                    }
                );
            NodeRegistration m1 = On("m1", "main"),
                m2 = On("m2", "main"),
                r1 = On("r1", "eu1");
            registry.ExpireLeases();
            registry.CreateUnit(TestUnit, "r1");
            const long Parked = 7202;
            registry.CreateUnit(Parked, "m1");
            registry.UnloadUnit(Parked);
            registry.UnitHeartbeat(m1.Node, m1.Epoch, [new UnitReport(Parked, "offer", 1)]);
            void Advance(double seconds)
            {
                for (double left = seconds; left > 0; left -= 4)
                {
                    now += TimeSpan.FromSeconds(Math.Min(4, left));
                    registry.Heartbeat(m1.Node, m1.Epoch);
                    registry.Heartbeat(m2.Node, m2.Epoch);
                    registry.ExpireLeases();
                }
            }
            Advance(20);
            UnitControlAssert(
                registry.LapsedHeldNodes().Contains("r1"),
                "r1's lapsed lease is held by the window"
            );
            UnitControlAssert(
                registry.UnitOwner(TestUnit)?.Owner.Node == "r1",
                "the region node keeps its unit inside the window (ReconcileUnits honors the hold)"
            );
            bool grantRefused = false;
            try
            {
                registry.GrantUnit(TestUnit, "m1");
            }
            catch (RegistryConflictException)
            {
                grantRefused = true;
            }
            UnitControlAssert(grantRefused, "no grant out of a held node");
            if (registry.UnitOwner(Parked) is { Offline: true })
            {
                bool loadRefused = false;
                try
                {
                    registry.LoadUnit(Parked, "r1");
                }
                catch (RegistryConflictException)
                {
                    loadRefused = true;
                }
                UnitControlAssert(loadRefused, "no load onto a held node");
            }
            Advance(30);
            UnitControlAssert(
                registry.UnitOwner(TestUnit)?.Owner.Node is "m1" or "m2",
                "after the window the main host takes the unit over: "
                    + registry.UnitOwner(TestUnit)?.Owner.Node
            );
        }
        finally
        {
            Console.SetOut(console);
            Directory.Delete(directory, true);
        }
    }

    /// <summary>A retiring node's unit with its player on the same node goes to the drain's receiver; without a receiver
    /// it waits as before; a unit whose player is on another node follows that player.</summary>
    private static void TestUnitControlDrain()
    {
        var served = new HashSet<string> { "one", "two", "spare" };
        var here = new UnitPlace(0, 0, 0, 50, false);
        DirectGateway.UnitDecision Decide(DirectGateway.PlayerPlace[] players, string? drainTo) =>
            DirectGateway.DecideUnit(
                PlacedRow(),
                here,
                null,
                players,
                served,
                5000,
                null,
                TimeSpan.FromSeconds(120),
                ownerRetiring: true,
                drainTo: drainTo
            );
        UnitControlAssert(
            Decide([Player("one", 10)], "spare")
                is { Move: DirectGateway.UnitMove.Grant, Node: "spare" },
            "a unit with its player aboard on the retiring node goes to the receiver"
        );
        UnitControlAssert(
            Decide([Player("one", 10)], null).Move == DirectGateway.UnitMove.None,
            "without a receiver it waits"
        );
        UnitControlAssert(
            Decide([Player("two", 10)], "spare")
                is { Move: DirectGateway.UnitMove.Grant, Node: "two" },
            "a unit whose player is on another node follows the player"
        );
        UnitControlAssert(
            Decide([], "spare") is { Move: DirectGateway.UnitMove.Grant, Node: "spare" },
            "a unit with nobody near goes to the receiver"
        );
    }

    /// <summary>The region tier on units: a group moves to its players' region only after the confirmation, never back
    /// within the dwell, never on a tie; the owners' PCU share counts for a carrier.</summary>
    private static void TestUnitControlRegion()
    {
        const ulong Eu = 76561198000000001,
            Us = 76561198000000002,
            Us2 = 76561198000000003;
        CostModel model = CostModel.Deployed();
        Dictionary<ulong, string> ingress = new()
        {
            [Eu] = "eu",
            [Us] = "us",
            [Us2] = "us",
        };
        Dictionary<ulong, string> home = new()
        {
            [Eu] = "eu",
            [Us] = "us",
            [Us2] = "us",
        };
        var inputs = new RegionInputs(
            ["eu", "us"],
            client => ingress.GetValueOrDefault(client),
            client => home.GetValueOrDefault(client, "eu"),
            "eu"
        );
        string RegionOf(string node) =>
            node.StartsWith("us", StringComparison.Ordinal) ? "us" : "eu";
        IReadOnlyList<string> NodesOf(string region) => region == "us" ? ["us-a"] : ["eu-a"];
        Dictionary<long, (ulong, int)[]> owners = [];
        var state = new RegionAffinityState();
        DateTime t0 = new(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);
        DirectGateway.UnitRegionMove[] Choose(
            DateTime at,
            params DirectGateway.UnitRegionGroup[] groups
        ) =>
            DirectGateway.ChooseUnitRegionMoves(
                groups,
                inputs,
                RegionOf,
                carrier => owners.GetValueOrDefault(carrier, []),
                NodesOf,
                model,
                state,
                at
            );
        var alone = new DirectGateway.UnitRegionGroup(Us, 0, [Us], "eu-a");
        UnitControlAssert(Choose(t0, alone).Length == 0, "no move before the confirmation");
        UnitControlAssert(Choose(t0.AddSeconds(60), alone).Length == 0, "still confirming at 60 s");
        DirectGateway.UnitRegionMove[] moved = Choose(t0.AddSeconds(121), alone);
        UnitControlAssert(
            moved is [{ To: "us", Target: "us-a", From: "eu" }],
            "the us player's body goes to us after 120 s"
        );
        state.Moved([Us], "eu", "us", true, t0.AddSeconds(121));
        // The player now comes in through eu (moved, say): no move back within the dwell.
        ingress[Us] = "eu";
        var back = new DirectGateway.UnitRegionGroup(Us, 0, [Us], "us-a");
        for (int s = 130; s <= 700; s += 30)
            UnitControlAssert(
                Choose(t0.AddSeconds(s), back).Length == 0 || s >= 121 + 600,
                $"no move back within the dwell ({s} s)"
            );
        UnitControlAssert(
            Choose(t0.AddSeconds(900), back) is [{ To: "eu" }],
            "back to eu once the dwell and a confirmation passed"
        );
        ingress[Us] = "us";
        // A carrier with one eu and one us player: a tie never moves.
        state = new RegionAffinityState();
        var tie = new DirectGateway.UnitRegionGroup(4001, 4001, [Eu, Us], "eu-a");
        UnitControlAssert(
            Choose(t0, tie).Length == 0 && Choose(t0.AddSeconds(200), tie).Length == 0,
            "a tie stays"
        );
        // A us player in a carrier built by an eu player: want us 1, eu 0.5: below the hysteresis of 0.5? 1 - 0.5 = 0.5,
        // just enough. Built by the us player: want us 1.5, it moves.
        owners[4002] = [(Eu, 100)];
        var mixed = new DirectGateway.UnitRegionGroup(4002, 4002, [Us], "eu-a");
        Choose(t0, mixed);
        UnitControlAssert(
            Choose(t0.AddSeconds(121), mixed) is [{ To: "us" }],
            "a us player aboard an eu-built carrier still moves it at the hysteresis"
        );
        owners[4003] = [(Eu, 100)];
        var two = new DirectGateway.UnitRegionGroup(4003, 4003, [Us, Eu], "eu-a");
        Choose(t0, two);
        UnitControlAssert(
            Choose(t0.AddSeconds(121), two).Length == 0,
            "one player of each region and eu builders: stays in eu"
        );
        // One move per region pair and pass.
        state = new RegionAffinityState();
        var a = new DirectGateway.UnitRegionGroup(Us, 0, [Us], "eu-a");
        var b = new DirectGateway.UnitRegionGroup(Us2, 0, [Us2], "eu-a");
        Choose(t0, a, b);
        UnitControlAssert(
            Choose(t0.AddSeconds(121), a, b).Length == 1,
            "one move per region pair and pass"
        );

        // SE-3010: a carrier whose player is still loading the world stays; its confirmation runs on, so it moves on
        // the first pass after the client is world-ready.
        state = new RegionAffinityState();
        HashSet<ulong> loadingClients = [Us];
        var ship = new DirectGateway.UnitRegionGroup(4005, 4005, [Us], "eu-a");
        DirectGateway.UnitRegionMove[] ChooseLoading(
            DateTime at,
            params DirectGateway.UnitRegionGroup[] groups
        ) =>
            DirectGateway.ChooseUnitRegionMoves(
                groups,
                inputs,
                RegionOf,
                carrier => owners.GetValueOrDefault(carrier, []),
                NodesOf,
                model,
                state,
                at,
                loadingClients.Contains
            );
        for (int s = 0; s <= 300; s += 30)
            UnitControlAssert(
                ChooseLoading(t0.AddSeconds(s), ship).Length == 0,
                $"no region move of a carrier whose player is loading ({s} s)"
            );
        loadingClients.Clear();
        UnitControlAssert(
            ChooseLoading(t0.AddSeconds(301), ship)
                is [{ To: "us", Target: "us-a", ConfirmedSeconds: > 300 }],
            "the carrier moves on the first pass after its player is world-ready"
        );
        // One loading player of two aboard holds the carrier; the waiting group takes no node or region pair from
        // another group's move.
        state = new RegionAffinityState();
        loadingClients.Add(Us2);
        var crew = new DirectGateway.UnitRegionGroup(4006, 4006, [Us, Us2], "eu-a");
        var other = new DirectGateway.UnitRegionGroup(4007, 4007, [Us], "eu-b");
        ChooseLoading(t0, crew, other);
        UnitControlAssert(
            ChooseLoading(t0.AddSeconds(121), crew, other) is [{ Group.Carrier: 4007 }],
            "a carrier with one loading player of two stays, and blocks no other group's move"
        );
        // The bound: the wait ends once the session is as old as the loading silence limit.
        TimeSpan bound = DirectGateway.LoadingSilenceLimit;
        UnitControlAssert(
            DirectGateway.LoadingHolds(true, false, TimeSpan.Zero, bound)
                && DirectGateway.LoadingHolds(true, false, bound - TimeSpan.FromSeconds(1), bound)
                && !DirectGateway.LoadingHolds(true, false, bound, bound)
                && !DirectGateway.LoadingHolds(true, true, TimeSpan.Zero, bound)
                && !DirectGateway.LoadingHolds(false, false, TimeSpan.Zero, bound),
            "a client holds its unit while connected and loading, for the loading silence limit at most"
        );
        // Placement: a grant or an unload waits for a loading client aboard; on a retiring node until the drain's
        // patience for its units is over.
        TimeSpan patience = TimeSpan.FromMinutes(5);
        UnitControlAssert(
            !DirectGateway.DrainOverdue(false, null, patience)
                && !DirectGateway.DrainOverdue(false, TimeSpan.FromMinutes(6), patience)
                && !DirectGateway.DrainOverdue(true, null, patience)
                && !DirectGateway.DrainOverdue(true, TimeSpan.FromSeconds(299), patience)
                && !DirectGateway.DrainOverdue(true, patience, patience)
                && DirectGateway.DrainOverdue(true, TimeSpan.FromSeconds(301), patience),
            "a drain is overdue once the retiring node held units for longer than the patience"
        );
        var grant = new DirectGateway.UnitDecision(DirectGateway.UnitMove.Grant, "us-a");
        var unload = new DirectGateway.UnitDecision(DirectGateway.UnitMove.Unload);
        UnitControlAssert(
            DirectGateway.LoadingKeeps(grant, false, true)
                && DirectGateway.LoadingKeeps(unload, false, true)
                && !DirectGateway.LoadingKeeps(grant, true, true)
                && !DirectGateway.LoadingKeeps(unload, true, true)
                && !DirectGateway.LoadingKeeps(grant, false, false)
                && !DirectGateway.LoadingKeeps(
                    new DirectGateway.UnitDecision(DirectGateway.UnitMove.Keep),
                    false,
                    true
                )
                && !DirectGateway.LoadingKeeps(
                    new DirectGateway.UnitDecision(DirectGateway.UnitMove.Withdraw, "us-a"),
                    false,
                    true
                ),
            "placement keeps a unit for a loading client aboard, except once a drain is overdue"
        );

        // The groups: a dead player, a body on its way and a carrier in a flip take no part.
        var rows = new Dictionary<ulong, CharacterUnitRow>
        {
            [Eu] = new() { Character = 1, Node = "eu-a" },
            [Us] = new()
            {
                Character = 2,
                Node = "eu-a",
                Carrier = 4004,
            },
            [Us2] = new()
            {
                Character = 3,
                Node = "eu-a",
                Transit = true,
            },
            [76561198000000004] = new() { Node = "eu-a", Dead = true },
        };
        var units = new Dictionary<long, UnitRow>
        {
            [4004] = new()
            {
                Unit = 4004,
                Owner = new UnitNode("eu-a", 1),
                Epoch = 1,
            },
        };
        DirectGateway.UnitRegionGroup[] groups = DirectGateway.UnitRegionGroups(
            rows,
            units,
            _ => true,
            new HashSet<string>()
        );
        UnitControlAssert(
            groups.Length == 2
                && groups.Any(x => x.Carrier == 0 && x.Clients.SequenceEqual([Eu]))
                && groups.Any(x => x.Carrier == 4004 && x.Clients.SequenceEqual([Us])),
            "a body alone and a carrier with its player"
        );
        units[4004].Grant = new UnitGrant(new UnitNode("us-a", 1), 2);
        UnitControlAssert(
            DirectGateway.UnitRegionGroups(rows, units, _ => true, new HashSet<string>()).Length
                == 1,
            "a carrier in a flip waits"
        );
        UnitControlAssert(
            DirectGateway
                .UnitRegionGroups(rows, units, _ => true, new HashSet<string> { "eu-a" })
                .Length == 0,
            "nothing on a node cut off by a link-loss window"
        );
    }
}
