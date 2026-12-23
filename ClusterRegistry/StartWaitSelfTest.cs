namespace ClusterRegistry;

/// <summary>
/// SE-3008: after a restart the units that were loaded at the stop went to whichever node registered first. On a test
/// cluster that was the hot spare: a player who joined aboard one of two such ships was routed to the spare, and
/// placement, which runs over the serving nodes only, brought none of the station around it until the first rotation
/// promoted the spare 13 minutes later. Now such a unit waits <c>unit.startWaitSeconds</c> after the first
/// registration for a regular node of its region, and a join that loads something waits with it.
/// </summary>
internal static partial class SelfTest
{
    private static void TestStartWait()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("start-wait: " + what);
        }
        const long shipOne = 9801,
            shipTwo = 9802,
            parked = 9803;
        const ulong pilot = 981,
            sleeper = 982,
            dead = 983;
        // "three" is the hot spare; "two" is the other region's node where regions says so.
        UnitBed Stopped(bool regions, string wait)
        {
            var bed = new UnitBed();
            GatewayRegistry registry = bed.Registry;
            registry.SetHandoverConfig(
                new Dictionary<string, string?> { ["unit.startWaitSeconds"] = wait }
            );
            registry.SetNodeSpare("three", true);
            registry.CreateUnit(shipOne, "one");
            registry.CreateUnit(shipTwo, "two");
            registry.CreateUnit(parked, "one");
            CharacterUnitReport Body(ulong client, long carrier, bool isDead = false) =>
                new(
                    client,
                    1,
                    isDead ? 0 : 5000 + (long)client,
                    carrier,
                    false,
                    isDead,
                    false,
                    bed.NowMs,
                    0,
                    0,
                    0,
                    0,
                    false
                );
            registry.ReportCharacters(
                "one",
                bed.Nodes["one"].Epoch,
                [Body(pilot, shipOne), Body(sleeper, parked)]
            );
            registry.ReportCharacters("three", bed.Nodes["three"].Epoch, [Body(dead, 0, true)]);
            long unload = registry.UnloadUnit(parked);
            bed.Beat("one", new UnitReport(parked, UnitReport.Sim, 1, Handled: 1));
            registry.SaveUnit(
                parked,
                "one",
                bed.Nodes["one"].Epoch,
                9,
                DateTime.UtcNow.Ticks,
                1,
                [1],
                sphere: [0, 0, 0, 10]
            );
            bed.Beat(
                "one",
                new UnitReport(parked, UnitReport.Parked, 1, Offer: new UnitOffer(unload, 9))
            );
            Check(registry.UnitOwner(parked) is { Offline: true }, "the third ship parked");
            // The cluster stops and starts: a new Registry process, and none of the old node processes is left.
            bed.Reopen();
            bed.Nodes.Clear();
            bed.Pass(TimeSpan.FromSeconds(11));
            bed.Registry.ExpireLeases();
            if (regions)
                bed.Registry.NodeRegion = node => node == "two" ? "us" : "eu";
            return bed;
        }
        void Start(UnitBed bed, string node)
        {
            bed.Nodes[node] = Register(bed.Registry, node, "ep-" + node, Guid.NewGuid());
            bed.Pass(TimeSpan.FromSeconds(1.1));
            bed.Registry.ExpireLeases();
        }
        string OwnerOf(UnitBed bed, long unit) =>
            bed.Registry.UnitOwner(unit) is { Offline: false } row
            && bed.Nodes.TryGetValue(row.Owner.Node, out NodeRegistration? node)
            && node.Epoch == row.Owner.Epoch
                ? row.Owner.Node
                : "none";
        // The pilot's ship is there: its owner reports a place of it and samples its bodies.
        void Build(UnitBed bed)
        {
            UnitRow ship = bed.Registry.UnitOwner(shipOne)!;
            bed.Beat(
                ship.Owner.Node,
                new UnitReport(
                    shipOne,
                    UnitReport.Sim,
                    ship.Epoch,
                    Place: new UnitPlace(0, 0, 0, 20, true)
                )
            );
            bed.Registry.ReportCharacters(ship.Owner.Node, ship.Owner.Epoch, [], bed.NowMs + 1);
        }
        string RouteOf(UnitBed bed, ulong client)
        {
            try
            {
                return bed.Registry.ResolveCharacterRoute(client, out ClientRoute? route)
                    ? route?.Node ?? "default"
                    : "no row";
            }
            catch (RegistryBusyException)
            {
                return "held";
            }
        }

        // One region: the spare registers first, the regular nodes 2.4 s and more after it.
        using (UnitBed bed = Stopped(regions: false, wait: "30"))
        {
            Start(bed, "three");
            Check(
                bed.Registry.Nodes().Single(x => x.Node == "three")
                    is { Spare: true, Serving: true },
                "the hot spare registered first and serves"
            );
            Check(
                (OwnerOf(bed, shipOne), OwnerOf(bed, shipTwo)) == ("none", "none"),
                $"the ships loaded at the stop wait for a regular node, not on {OwnerOf(bed, shipOne)} and {OwnerOf(bed, shipTwo)}"
            );
            Check(
                RouteOf(bed, pilot) == "held",
                $"a join aboard a waiting ship is held, not {RouteOf(bed, pilot)}"
            );
            Check(
                RouteOf(bed, sleeper) == "held" && bed.Registry.UnitOwner(parked)!.Offline,
                $"a join aboard an offline ship is held and loads nothing on the spare ({RouteOf(bed, sleeper)}, {OwnerOf(bed, parked)})"
            );
            Check(
                RouteOf(bed, dead) == "held",
                $"a dead player of the spare is held while no regular node serves, not {RouteOf(bed, dead)}"
            );
            Start(bed, "one");
            Start(bed, "two");
            Check(
                (OwnerOf(bed, shipOne), OwnerOf(bed, shipTwo)) == ("one", "one"),
                $"both ships start on the first regular node, not {OwnerOf(bed, shipOne)} and {OwnerOf(bed, shipTwo)}"
            );
            Build(bed);
            Check(RouteOf(bed, pilot) == "one", $"the pilot joins one, not {RouteOf(bed, pilot)}");
            Check(RouteOf(bed, sleeper) == "held", "the sleeper's join loads its ship");
            Check(
                OwnerOf(bed, parked) is "one" or "two",
                $"the offline ship loads on a regular node, not {OwnerOf(bed, parked)}"
            );
            Check(
                RouteOf(bed, dead) == "default",
                $"the dead player joins a regular node, not {RouteOf(bed, dead)}"
            );
        }

        // Two regions: the spare, then the other region's node, then the unit's own.
        using (UnitBed bed = Stopped(regions: true, wait: "30"))
        {
            Start(bed, "three");
            Start(bed, "two");
            Check(
                (OwnerOf(bed, shipOne), OwnerOf(bed, shipTwo)) == ("none", "two"),
                $"a ship starts in its region only: {OwnerOf(bed, shipOne)} and {OwnerOf(bed, shipTwo)}"
            );
            Start(bed, "one");
            Check(
                (OwnerOf(bed, shipOne), OwnerOf(bed, shipTwo)) == ("one", "two"),
                $"each ship starts in its region: {OwnerOf(bed, shipOne)} and {OwnerOf(bed, shipTwo)}"
            );
            Build(bed);
            Check(RouteOf(bed, pilot) == "one", $"the pilot joins one, not {RouteOf(bed, pilot)}");
        }

        // The deadline: no regular node of the region comes. The old order decides: the region's spare first.
        using (UnitBed bed = Stopped(regions: true, wait: "5"))
        {
            Start(bed, "three");
            Start(bed, "two");
            Check(OwnerOf(bed, shipOne) == "none", "the ship waits until the deadline");
            bed.Pass(TimeSpan.FromSeconds(3));
            bed.Registry.ExpireLeases();
            Check(
                (OwnerOf(bed, shipOne), OwnerOf(bed, shipTwo)) == ("three", "two"),
                $"after the deadline the ship falls back to its region's spare: {OwnerOf(bed, shipOne)} and {OwnerOf(bed, shipTwo)}"
            );
            Build(bed);
            Check(
                RouteOf(bed, pilot) == "three",
                $"the pilot follows it, not {RouteOf(bed, pilot)}"
            );
        }
        using (UnitBed bed = Stopped(regions: true, wait: "5"))
        {
            Start(bed, "two");
            Check(
                OwnerOf(bed, shipOne) == "none",
                "the ship waits for its region until the deadline"
            );
            bed.Pass(TimeSpan.FromSeconds(4));
            bed.Registry.ExpireLeases();
            Check(
                OwnerOf(bed, shipOne) == "two",
                $"after the deadline the ship goes to the region that has a node, not {OwnerOf(bed, shipOne)}"
            );
        }
    }
}
