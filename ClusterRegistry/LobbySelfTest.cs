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
                r.Heartbeat(node.Node, node.Epoch, []);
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
            using (var r = new GatewayRegistry(dir, Admission))
            {
                var intent = r.PendingLobby!;
                Assert(intent.Operation == operation && intent.Grid == grid && intent.Dispatched);
                var node = r.Nodes().Single();
                r.Heartbeat(node.Node, node.Epoch, []);
                var owner = r.ClaimPartition(21, node.Node, node.Epoch, 0);
                var result = new LobbyNodeReply(
                    "ready",
                    grid,
                    21,
                    owner.Generation,
                    "Faction Hall",
                    1e7,
                    0,
                    0,
                    null
                );
                Assert(
                    !r.AcceptLobby(intent, node, result with { Generation = owner.Generation + 1 })
                );
                Assert(!r.AcceptLobby(intent, node, result with { GridEntityId = grid + 1 }));
                // lobbySpawn=v1: the node's spawn report rides on the reply; a warning never refuses the lobby.
                var spawn = new Admin.LobbySpawn(
                    "none",
                    null,
                    0,
                    0,
                    ClusterPlugin.LobbySpawnPolicy.NoBlockWarning
                );
                Assert(r.AcceptLobby(intent, node, result with { Spawn = spawn }));
                var created = r.AdminOperationView(operation)!;
                Assert(
                    created.State == Admin.AdminOperationState.Succeeded
                        && created.Result!["x"] == "10000000"
                        && created.Result["partition"] == "21"
                        && created.Result["converted"] == "false"
                );
                Assert(
                    Admin.LobbySpawn.FromOperationResult(created.Result)
                        is { Selection: "none", Block: null } read
                        && read.Warning == spawn.Warning
                );
                // The status shows the owner's latest report for this station, and nothing for another station.
                Assert(r.LobbyStatus().Spawn == null);
                r.Heartbeat(
                    node.Node,
                    node.Epoch,
                    [],
                    liveness: true,
                    lobbySpawn: new(grid, 0, spawn)
                );
                Assert(r.LobbyStatus() is { Owner: not null, Spawn.Selection: "none" });
                r.Heartbeat(
                    node.Node,
                    node.Epoch,
                    [],
                    liveness: true,
                    lobbySpawn: new(grid + 1, 0, spawn)
                );
                Assert(r.LobbyStatus().Spawn == null);
                r.Heartbeat(node.Node, node.Epoch, [], liveness: true);
                Assert(r.LobbyStatus().Spawn == null);
                // Lobby mode follows the dedicated station's partition.
                Assert(r.LobbyStatus().Anchor!.Dedicated && r.LobbyPartition() == 21);
                Assert(r.AdminPartitions().Single(p => p.Lobby).Partition == 21);
                var stale = Begin(r, "stale");
                r.ReserveLobby(stale, new(0, grid));
                Assert(stale.ErrorCode == "revision_mismatch" && r.PendingLobby == null);
                // Moving the bound station goes to its owner and rebinds it at the new site.
                var relocate = Begin(r, "relocate");
                r.ReserveLobby(relocate, new(1, grid, Position: new(2e7, 0, 0)));
                var moving = r.PendingLobby!;
                Assert(moving.Grid == grid && moving.Node == node.Node && moving.Update.Moves);
                Assert(!r.AcceptLobby(moving, node, result with { X = 2e7 }));
                moving = r.MarkLobbyDispatched(moving);
                Assert(
                    !r.AcceptLobby(moving, node, result with { GridEntityId = grid + 1, X = 2e7 })
                );
                Assert(!r.AcceptLobby(moving, node, result));
                Assert(!r.AcceptLobby(moving, node, result with { X = 2e7, Status = "pending" }));
                Assert(r.AcceptLobby(moving, node, result with { X = 2e7 }));
                Assert(
                    r.LobbyStatus()
                        is { Revision: 2, Anchor.Position.X: 2e7, Anchor.MoveRevision: 2 }
                        && r.PendingLobby == null
                );
                ulong piece = r.AllocatePartitionIds(node.Node, node.Epoch, 1).Single();
                r.ApplyLineage(
                    "split-with-lobby",
                    LineageKind.Split,
                    node.Node,
                    node.Epoch,
                    [new(21, owner.Generation)],
                    [21, piece],
                    new() { [21] = [42], [piece] = [grid] },
                    100
                );
                Assert(r.LobbyStatus().Anchor!.Partition == piece);
                Assert(
                    r.LobbyPartition() == piece
                        && r.AdminPartitions().Single(p => p.Lobby).Partition == piece
                );
                var replace = Begin(r, "replace");
                r.ReserveLobby(replace, new(2, grid + 7));
                r.RejectLobby(r.PendingLobby!, "grid_not_found", "Unknown grid");
                Assert(r.LobbyStatus().Anchor?.GridId == grid && r.LobbyStatus().Revision == 2);
                Assert(r.LivePartitionsServed() && r.OfflinePartitionHolding(grid) == null);
                var holder = r.GetPartitionOwner(piece);
                r.RegisterSave(
                    new SaveId(piece, holder.Generation, 1),
                    node.Node,
                    node.Epoch,
                    SaveKind.Final,
                    1,
                    "a",
                    1,
                    "lobby/1",
                    "http://localhost:1"
                );
                r.TakeOffline(
                    new OfflineRequest(
                        piece,
                        node.Node,
                        node.Epoch,
                        holder.Generation,
                        1,
                        1e7,
                        0,
                        0,
                        10,
                        [
                            [1e7, 0, 0, 10],
                        ],
                        [grid],
                        100,
                        "[]",
                        "[]"
                    )
                );
                Assert(
                    r.IsOffline(piece)
                        && r.LobbyStatus().Anchor?.GridId == grid
                        && r.LobbyStatus() is { Owner: null, State: "offline" }
                );
                Assert(r.OfflineRow(piece)?.LoadRequestedNode == null);
                // A grid asleep in an offline partition is named by its row.
                Assert(r.OfflinePartitionHolding(grid) == piece && r.LobbyPartition() == piece);
                // An automatic placement matches its reply against the candidates persisted at dispatch.
                var pick = Begin(r, "auto-pick");
                r.ReserveLobby(pick, new(2, 99));
                var auto = r.PendingLobby!;
                Admin.LobbyPosition[] sites = [new(3e7, 0, 0), new(0, 3e7, 0)];
                auto = r.MarkLobbyDispatched(auto, sites, converts: true);
                Assert(auto.Sites == sites && auto.Converts);
                var peer = r.ClaimPartition(77, node.Node, node.Epoch, 0);
                var ship = new LobbyNodeReply(
                    "ready",
                    99,
                    77,
                    peer.Generation,
                    "Ship",
                    0,
                    3e7,
                    0,
                    null
                );
                Assert(!r.AcceptLobby(auto, node, ship with { Y = 2e7 }));
                Assert(r.AcceptLobby(auto, node, ship));
                var converted = r.AdminOperationView(pick.OperationId)!.Result!;
                Assert(converted["converted"] == "true" && converted["y"] == "30000000");
                Assert(
                    r.LobbyStatus().Anchor is { GridId: 99, Dedicated: true, MoveRevision: 3 }
                        && r.LobbyPartition() == 77
                );
                // The former lobby partition is ordinary again.
                Assert(
                    r.AdminPartitions()
                        .Where(p => p.Lobby)
                        .Select(p => p.Partition)
                        .SequenceEqual([77ul])
                );
            }
            using var reopened = new GatewayRegistry(dir, Admission);
            Assert(
                reopened.LobbyStatus().Anchor is { Name: "Ship", MoveRevision: 3, Dedicated: true }
                    && reopened.PendingLobby == null
            );
            TestLobbySiteCandidates();
        }
        finally
        {
            Directory.Delete(dir, true);
        }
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
        PartitionSphere[] home = [new(0, 0, 0, 10_000)];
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
        PartitionSphere[] blob = [new(0, 0, 0, 5_000_000)];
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
