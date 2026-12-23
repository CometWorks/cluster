using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    private static void TestLobbyAnchor()
    {
        string dir = Directory.CreateTempSubdirectory("lobby-anchor-").FullName;
        static AdminOperationRecord Begin(GatewayRegistry r, string key) =>
            r.BeginAdminOperation("lobby-set", key, "admin", key, null, out _);
        try
        {
            string operation;
            long grid;
            using (var r = new GatewayRegistry(dir, Admission))
            {
                var node = r.RegisterNode(
                    Join("regular", "ep", Guid.NewGuid()) with
                    {
                        ControlEndpoint = "http://localhost:1",
                    }
                );
                r.Heartbeat(node.Node, node.Epoch);
                var desired = new Admin.LobbyUpdate(
                    0,
                    BlueprintXml: "<Definitions/>",
                    Position: new(1e7, 0, 0)
                );
                Assert(desired.ValidationError() == null);
                Assert((desired with { GridId = 1 }).ValidationError() != null);
                Assert(
                    (desired with { Position = new(double.NaN, 0, 0) }).ValidationError() != null
                );
                Assert(
                    (
                        desired with
                        {
                            BlueprintXml = new string('x', Admin.LobbyUpdate.MaxBlueprintBytes + 1),
                        }
                    ).ValidationError() != null
                );
                // lobbyMove=v1 form: the partition is still accepted with a position (and ignored).
                var move = new Admin.LobbyUpdate(0, 7, 21, Position: new(1e7, 0, 0));
                Assert(
                    move.ValidationError() == null && move.Moves && !move.Creates && !move.AutoSite
                );
                Assert(desired.Creates && !desired.Moves);
                // lobbyPartition=v1: a grid ID alone, or a blueprint alone, lets the cluster choose the site.
                var pick = new Admin.LobbyUpdate(0, GridId: 7);
                Assert(pick.ValidationError() == null && pick.Moves && pick.AutoSite);
                Assert(
                    new Admin.LobbyUpdate(0, BlueprintXml: "<Definitions/>")
                        is { AutoSite: true, Creates: true } auto
                        && auto.ValidationError() == null
                );
                // Adopting a station in place is gone, with or without a grid.
                Assert(
                    new Admin.LobbyUpdate(0, null, 21).ValidationError()
                        == Admin.LobbyUpdate.InPlaceUnsupported
                );
                Assert(
                    new Admin.LobbyUpdate(0, 7, 21).ValidationError()
                        == Admin.LobbyUpdate.InPlaceUnsupported
                );
                Assert(new Admin.LobbyUpdate(0).ValidationError() != null);
                Assert(new Admin.LobbyUpdate(0, 0).ValidationError() != null);
                Assert((move with { GridId = null }).ValidationError() != null);
                Assert((move with { Partition = null }).ValidationError() == null);
                Assert((desired with { Partition = 21 }).ValidationError() != null);
                Assert((desired with { BlueprintXml = " " }).ValidationError() != null);
                Assert(
                    (move with { Position = new(0, double.PositiveInfinity, 0) }).ValidationError()
                        != null
                );
                // The idempotency hash covers the wire form only.
                string wire = System.Text.Json.JsonSerializer.Serialize(move);
                Assert(!wire.Contains("Moves") && !wire.Contains("Creates"));
                Assert(r.LobbyStatus().State == "unconfigured");
                var create = Begin(r, "create");
                r.ReserveLobby(create, desired);
                var first = r.PendingLobby!;
                grid = first.Grid;
                operation = first.Operation;
                Assert(grid > 0 && operation == create.OperationId);
                var concurrent = Begin(r, "concurrent");
                r.ReserveLobby(concurrent, desired);
                Assert(concurrent.ErrorCode == "lobby_busy");
                r.MarkLobbyDispatched(first);
                r.ReserveLobby(Begin(r, "create"), desired);
                Assert(r.PendingLobby is { Dispatched: true } && r.PendingLobby.Grid == grid);
            }
            // (The partition lobby station's acceptance, status and move went with the partitions, SE-2946; the unit
            // station's are in lobby-unit.)
            TestLobbySiteCandidates();
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// <summary>
    /// lobbyUnit=v1 (SE-2945): the lobby station as a grid of a unit. A node reply that names the unit is accepted only
    /// from the node simulating it at the reply's epoch and once the unit's save is newer than the placement; the anchor
    /// then records the unit and lobby mode follows it. The status reads its owner and state from the unit row, guests
    /// route to that node, an offline lobby unit is loaded again, and placement's lobby pin keeps it on its node or
    /// moves it off a retiring one.
    /// </summary>
    private static void TestLobbyUnit()
    {
        string dir = Directory.CreateTempSubdirectory("lobby-unit-").FullName;
        TextWriter console = Console.Out;
        Console.SetOut(TextWriter.Null);
        try
        {
            const long station = 9001;
            using var r = new GatewayRegistry(dir, Admission);
            var authority = r.RegisterNode(
                Join("wa", "127.0.0.1:" + FreeUdpPort(), Guid.NewGuid()) with
                {
                    Role = NodeRole.WA,
                }
            );
            NodeRegistration Node(string name)
            {
                var node = r.RegisterNode(
                    Join(name, "127.0.0.1:" + FreeUdpPort(), Guid.NewGuid()) with
                    {
                        ControlEndpoint = "http://localhost:1",
                    }
                );
                r.Heartbeat(node.Node, node.Epoch);
                return node;
            }
            var a = Node("a");
            var b = Node("b");
            r.CreateUnit(station, a.Node);
            Assert(r.LobbyUnit() == 0);

            // A move of the station: the node reports it ready in its unit at epoch 1, placed at stamp 100.
            var op = r.BeginAdminOperation("lobby-set", "unit", "admin", "unit", null, out _);
            r.ReserveLobby(op, new(0, station, Position: new(1e7, 0, 0)));
            var moving = r.PendingLobby!;
            var ready = new LobbyNodeReply(
                "ready",
                station,
                "Hall",
                1e7,
                0,
                0,
                null,
                Static: true,
                Unit: station,
                UnitEpoch: 1,
                MoveStamp: 100
            );
            Assert(!r.AcceptLobby(moving, a, ready));
            moving = r.MarkLobbyDispatched(moving);
            // No save yet, then only a save from before the move: the station would come back at its old site.
            Assert(!r.AcceptLobby(moving, a, ready));
            r.SaveUnit(station, a.Node, a.Epoch, 50, DateTime.UtcNow.Ticks, 1, [1]);
            Assert(!r.AcceptLobby(moving, a, ready));
            r.SaveUnit(station, a.Node, a.Epoch, 150, DateTime.UtcNow.Ticks, 1, [1]);
            // The wrong unit epoch, another node, or another unit is refused.
            Assert(!r.AcceptLobby(moving, a, ready with { UnitEpoch = 2 }));
            Assert(!r.AcceptLobby(moving, b, ready));
            Assert(!r.AcceptLobby(moving, a, ready with { Unit = station + 1 }));
            Assert(r.OwnsLobbyGrid(a, ready) && !r.OwnsLobbyGrid(b, ready));
            Assert(r.AcceptLobby(moving, a, ready));
            var result = r.AdminOperationView(op.OperationId)!.Result!;
            Assert(
                result["unit"] == "9001" && result["partition"] == "0" && result["x"] == "10000000"
            );
            Assert(
                r.LobbyStatus()
                    is {
                        Owner: "a",
                        State: "assigned",
                        Anchor: { Unit: station, Partition: 0, Dedicated: true, MoveRevision: 1 },
                    }
            );
            Assert(r.LobbyUnit() == station);

            // Guests route to the node simulating the unit, without a partition.
            var report = new AccessLobbyReport(
                station,
                authority.AuthorityGeneration,
                new(1e7, 2, 0),
                MoveRevision: 1
            );
            r.Heartbeat(a.Node, a.Epoch, liveness: true, accessLobby: report);
            Assert(
                r.ResolveAccessLobby(5) is { Route: { Node: "a" } route }
                    && route.Endpoint == a.Endpoint
            );
            Assert(r.AccessLobbyLanding() is { X: 1e7, Y: 2 });

            // A handover in progress makes a unit reply unowned and the lobby unready until it settles.
            const long other = 9002;
            r.CreateUnit(other, a.Node);
            Assert(r.LiveUnitsServed());
            r.GrantUnit(other, b.Node);
            Assert(!r.OwnsLobbyGrid(a, ready with { Unit = other }) && !r.LiveUnitsServed());

            // Lobby mode follows the station into another unit (a merge or split), and back.
            Assert(!r.FollowLobbyUnit(station + 7, other) && !r.FollowLobbyUnit(station, 404));
            Assert(r.FollowLobbyUnit(station, other) && r.LobbyUnit() == other);
            Assert(r.FollowLobbyUnit(station, station) && r.LobbyUnit() == station);
            Assert(r.LobbyStatus().Revision == 1);

            // Placement's lobby pin: the owner while it serves, the first serving node once it retires.
            using var gateway = LobbyGateway(r);
            Assert(gateway.LobbyPinOf(station) == "a" && gateway.LobbyPinOf(other) == null);
            var row = r.UnitOwner(station)!;
            Assert(DirectGateway.LobbyPin(row, ["a", "b"]) == "a");
            Assert(
                DirectGateway.LobbyPin(row, ["b"]) == "b" && DirectGateway.LobbyPin(row, []) == "a"
            );
            var served = new HashSet<string> { "a", "b" };
            Assert(
                DirectGateway.DecidePinned(row, "a", null, served).Move
                    == DirectGateway.UnitMove.None
            );
            Assert(
                DirectGateway.DecidePinned(row, DirectGateway.LobbyPin(row, ["b"]), null, served)
                    is { Move: DirectGateway.UnitMove.Grant, Node: "b" }
            );
            r.BeginRetiring(["a"], "self-test");
            Assert(gateway.LobbyPinOf(station) == "b");

            // Offline: the status says so, a lookup names the unit, and the lobby worker loads it on its pin.
            long unload = r.UnloadUnit(station);
            r.SaveUnit(
                station,
                a.Node,
                a.Epoch,
                200,
                DateTime.UtcNow.Ticks,
                1,
                [1],
                sphere: [1e7, 0, 0, 50]
            );
            r.UnitHeartbeat(
                a.Node,
                a.Epoch,
                [new UnitReport(station, UnitReport.Parked, 1, Offer: new UnitOffer(unload, 200))]
            );
            Assert(r.UnitOwner(station)!.Offline);
            Assert(r.LobbyStatus() is { Owner: null, State: "offline", Spawn: null });
            Assert(r.OfflineUnitHolding(station) == station && r.OfflineUnitHolding(other) == null);
            Assert(DirectGateway.LobbyPin(r.UnitOwner(station)!, ["b"]) == "b");
            Assert(
                DirectGateway.DecidePinned(r.UnitOwner(station)!, "b", null, served)
                    is { Move: DirectGateway.UnitMove.Load, Node: "b" }
            );
            Assert(r.UnitObstacles() is null); // the other unit is online without a measured place
            r.UnitHeartbeat(
                a.Node,
                a.Epoch,
                [new UnitReport(other, UnitReport.Sim, 1, Place: new UnitPlace(5, 0, 0, 20, false))]
            );
            Assert(
                r.UnitObstacles() is { Length: 2 } spheres
                    && spheres.Any(x => x.X == 1e7 && x.Radius == 50)
                    && spheres.Any(x => x.X == 5 && x.Radius == 20)
            );
            gateway.KeepLobbyAwake();
            Assert(
                r.UnitOwner(station) is { Offline: false, Owner.Node: "b" }
                    && r.LobbyStatus() is { Owner: "b", State: "assigned" }
            );

            // A grid in an offline unit that is not named after it is found by its respawn points.
            const long hall = 9003,
                annex = 9100;
            r.CreateUnit(hall, b.Node);
            r.ReportUnitRespawns(
                b.Node,
                hall,
                $"[{{\"GridEntityId\":{annex},\"RespawnEntityId\":9101}}]"
            );
            long parked = r.UnloadUnit(hall);
            r.SaveUnit(
                hall,
                b.Node,
                b.Epoch,
                300,
                DateTime.UtcNow.Ticks,
                2,
                [1],
                sphere: [0, 0, 0, 9]
            );
            r.UnitHeartbeat(
                b.Node,
                b.Epoch,
                [new UnitReport(hall, UnitReport.Parked, 1, Offer: new UnitOffer(parked, 300))]
            );
            Assert(r.OfflineUnitHolding(annex) == hall && r.HasOfflineUnits());

            // (A station placed into a partition becoming a unit of its own went with the partitions, SE-2946.)

            // The anchor and its unit survive a restart.
            r.Dispose();
            using var reopened = new GatewayRegistry(dir, Admission);
            Assert(
                reopened.LobbyStatus().Anchor is { Unit: station, Partition: 0, Name: "Hall" }
                    && reopened.LobbyUnit() == station
            );
        }
        finally
        {
            Console.SetOut(console);
            Directory.Delete(dir, true);
        }
    }

    /// <summary>
    /// SE-2945: the lobby on units, where nothing lives outside the units. On the node
    /// (<see cref="ClusterPlugin.LobbyStationRules"/>): a grid of a unit takes the unit path. A grid without one
    /// waits for the unit pass instead of a partition that never comes. A ghost is another node's grid. The guest-home probe checks a body in a character unit,
    /// which has no partition. On the Gateway: a guest whose character unit row names a living body joins it once its
    /// node confirms it, and the probe names the unit the body is aboard. A dead or absent body sends the guest to the
    /// lobby, a moving one holds the join, and a character home left from the partitions no longer holds it.
    /// </summary>
    private static void TestLobbyUnitsOnly()
    {
        // The node's paths.
        Assert(
            ClusterPlugin.LobbyStationRules.Of(7, false)
                == ClusterPlugin.LobbyStationRules.Path.Unit
        );
        Assert(
            ClusterPlugin.LobbyStationRules.Of(0, false)
                == ClusterPlugin.LobbyStationRules.Path.WaitForUnit
        );
        Assert(
            ClusterPlugin.LobbyStationRules.Of(0, true)
                == ClusterPlugin.LobbyStationRules.Path.Foreign
        );
        // Waiting for its unit: located again, a racing move refused, a placed station inspected again.
        Assert(ClusterPlugin.LobbyStationRules.Waiting("locate").Status == "busy");
        Assert(ClusterPlugin.LobbyStationRules.Waiting("move").Status == "conflict");
        Assert(ClusterPlugin.LobbyStationRules.Waiting("inspect").Status == "pending");
        Assert(ClusterPlugin.LobbyStationRules.Waiting("create").Status == "pending");
        // The guest-home probe of a body in a character unit checks the body, alone or aboard a unit simulated here.
        Assert(ClusterPlugin.LobbyStationRules.GuestHomeHold(41, 31, 0, false) == null);
        Assert(ClusterPlugin.LobbyStationRules.GuestHomeHold(41, 31, 9002, true) == null);
        Assert(
            ClusterPlugin.LobbyStationRules.GuestHomeHold(41, 31, 9002, false)?.Status == "pending"
        );
        Assert(ClusterPlugin.LobbyStationRules.GuestHomeHold(0, 31, 0, false)?.Status == "invalid");

        string dir = Directory.CreateTempSubdirectory("lobby-units-only-").FullName;
        TextWriter console = Console.Out;
        Console.SetOut(TextWriter.Null);
        try
        {
            const long station = 9001,
                ship = 9002;
            const ulong guest = 76561190000000077;
            using var r = new GatewayRegistry(dir, Admission);
            var authority = r.RegisterNode(
                Join("wa", "127.0.0.1:" + FreeUdpPort(), Guid.NewGuid()) with
                {
                    Role = NodeRole.WA,
                }
            );
            NodeRegistration Node(string name)
            {
                var node = r.RegisterNode(
                    Join(name, "127.0.0.1:" + FreeUdpPort(), Guid.NewGuid()) with
                    {
                        ControlEndpoint = "http://localhost:1",
                    }
                );
                r.Heartbeat(node.Node, node.Epoch);
                return node;
            }
            var a = Node("a");
            var b = Node("b");
            // A character home from the partition days, left in the state: partition 22 is gone.
            const System.Reflection.BindingFlags flags =
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            object state = typeof(GatewayRegistry).GetField("_state", flags)!.GetValue(r)!;
            var homes =
                (Dictionary<ulong, CharacterHome>)
                    state.GetType().GetProperty("CharacterHomes")!.GetValue(state)!;
            homes[guest + 1] = new CharacterHome(32, 42, 22, b.Node, DateTimeOffset.UtcNow);

            // The lobby: a station alone in its unit on node a.
            r.CreateUnit(station, a.Node);
            var op = r.BeginAdminOperation("lobby-set", "units", "admin", "units", null, out _);
            r.ReserveLobby(op, new(0, station, Position: new(1e7, 0, 0)));
            var moving = r.MarkLobbyDispatched(r.PendingLobby!);
            r.SaveUnit(station, a.Node, a.Epoch, 150, DateTime.UtcNow.Ticks, 1, [1]);
            Assert(
                r.AcceptLobby(
                    moving,
                    a,
                    new(
                        "ready",
                        station,
                        "Hall",
                        1e7,
                        0,
                        0,
                        null,
                        Static: true,
                        Unit: station,
                        UnitEpoch: 1,
                        MoveStamp: 100
                    )
                )
            );
            var report = new AccessLobbyReport(
                station,
                authority.AuthorityGeneration,
                new(1e7, 2, 0),
                MoveRevision: 1
            );
            foreach (var node in new[] { a, b })
                r.Heartbeat(node.Node, node.Epoch, liveness: true, accessLobby: report);
            var lobbyRoute = r.ResolveAccessLobby(guest)!.Value.Route;
            Assert(lobbyRoute is { Node: "a" });

            // A home in a partition that is gone holds no join with partitions off: the guest goes to the lobby.
            Assert(
                r.ResolveAccessLobbyJoin(guest + 1, lobbyRoute, station, _ => throw new Exception())
                    == (lobbyRoute, false)
            );

            // The guest's living body stands alone on node b: node b checks it, and the guest joins it there.
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            CharacterUnitReport Body(
                long at,
                long carrier = 0,
                bool dead = false,
                bool transit = false
            ) =>
                new(guest, 31, dead ? 0 : 41, carrier, false, dead, transit, at, 5, 0, 0, 0, false);
            r.ReportCharacters(b.Node, b.Epoch, [Body(now)]);
            GuestHomeProbe? asked = null;
            var join = r.ResolveAccessLobbyJoin(
                guest,
                lobbyRoute,
                station,
                probe =>
                {
                    asked = probe;
                    return true;
                }
            );
            Assert(join is { AwaitCharacter: true, Route: { Node: "b" } });
            Assert(
                asked
                    is {
                        Route.Node: "b",
                        Home: { Entity: 41, Identity: 31, Partition: 0 },
                        Unit: 0,
                        UnitEpoch: 0,
                    }
            );
            Assert(asked!.Control == b.ControlEndpoint);
            // No answer yet holds the join; a body the node finds absent sends the guest to the lobby.
            Assert(r.ResolveAccessLobbyJoin(guest, lobbyRoute, station, _ => null) == null);
            Assert(
                r.ResolveAccessLobbyJoin(guest, lobbyRoute, station, _ => false)
                    == (lobbyRoute, false)
            );

            // Aboard a ship's unit node b simulates: the probe names that unit and its epoch.
            r.CreateUnit(ship, b.Node);
            r.UnitHeartbeat(
                b.Node,
                b.Epoch,
                [new(ship, UnitReport.Sim, 1, Place: new UnitPlace(0, 0, 0, 20, true))]
            );
            r.ReportCharacters(b.Node, b.Epoch, [Body(now + 1, carrier: ship)], now + 60_000);
            asked = null;
            Assert(
                r.ResolveAccessLobbyJoin(
                    guest,
                    lobbyRoute,
                    station,
                    probe =>
                    {
                        asked = probe;
                        return true;
                    }
                )
                    is { AwaitCharacter: true, Route.Node: "b" }
            );
            Assert(asked is { Unit: ship, UnitEpoch: 1 });

            // A body moving with its unit holds the join; a dead one goes to the lobby without a probe.
            r.ReportCharacters(b.Node, b.Epoch, [Body(now + 2, carrier: ship, transit: true)]);
            Assert(r.ResolveAccessLobbyJoin(guest, lobbyRoute, station, _ => true) == null);
            r.ReportCharacters(b.Node, b.Epoch, [Body(now + 3, dead: true)]);
            Assert(
                r.ResolveAccessLobbyJoin(guest, lobbyRoute, station, _ => throw new Exception())
                    == (lobbyRoute, false)
            );
        }
        finally
        {
            Console.SetOut(console);
            Directory.Delete(dir, true);
        }
    }

    /// <summary>A DirectGateway on <paramref name="registry"/>, for the lobby worker's unit passes.</summary>
    private static DirectGateway LobbyGateway(GatewayRegistry registry)
    {
        var options = new GatewayOptions(
            new(System.Net.IPAddress.Loopback, FreeUdpPort()),
            new(System.Net.IPAddress.Loopback, FreeUdpPort()),
            new(System.Net.IPAddress.Loopback, FreeTcpPort()),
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
        var gateway = new DirectGateway(options);
        typeof(DirectGateway)
            .GetField(
                "_registry",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance
            )!
            .SetValue(gateway, registry);
        return gateway;
    }

    private static void TestLobbySiteCandidates()
    {
        // Nothing to clear: the origin comes first, then the +X axis at 150 km.
        var open = DirectGateway.LobbySiteCandidates([]);
        Assert(
            open.Length == DirectGateway.MaxLobbySites
                && open[0] == new Admin.LobbyPosition(0, 0, 0)
        );
        Assert(
            open[1] == new Admin.LobbyPosition(150_000, 0, 0)
                && open[2] == new Admin.LobbyPosition(-150_000, 0, 0)
        );
        // A partition at the origin pushes the lobby out by more than 101 km of clearance.
        ObstacleSphere[] home = [new(0, 0, 0, 10_000)];
        var near = DirectGateway.LobbySiteCandidates(home);
        Assert(near[0] == new Admin.LobbyPosition(150_000, 0, 0));
        Assert(
            near.All(site =>
                Math.Sqrt(site.X * site.X + site.Y * site.Y + site.Z * site.Z) > 111_000
            )
        );
        // Deterministic for the same geometry, so retries and the preview agree.
        Assert(near.SequenceEqual(DirectGateway.LobbySiteCandidates([new(0, 0, 0, 10_000)])));
        // A crowded +X axis is skipped for the next direction in the fixed order.
        var crowded = DirectGateway.LobbySiteCandidates([.. home, new(150_000, 0, 0, 1_000)]);
        Assert(crowded[0] == new Admin.LobbyPosition(-150_000, 0, 0));
        // A world-sized blob leaves only the far rings, every one clear of it.
        ObstacleSphere[] blob = [new(0, 0, 0, 5_000_000)];
        var far = DirectGateway.LobbySiteCandidates(blob);
        Assert(
            far.Length > 0
                && far.All(site =>
                    Math.Sqrt(site.X * site.X + site.Y * site.Y + site.Z * site.Z) > 5_101_000
                )
        );
        Assert(DirectGateway.LobbySiteCandidates([new(0, 0, 0, 1e12)]).Length == 0);
    }
}
