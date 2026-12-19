using System.Text.Json;
using ClusterPlugin;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// lobbySpawn=v1: the selection rules the lobby owner applies to its station's respawn blocks
    /// (Shared/Cluster/LobbySpawnPolicy.cs), the operation-result form, and both wire paths into the Gateway: the
    /// node's lobby reply (web JSON) and its liveness heartbeat (default JSON). Registry integration is in
    /// <see cref="TestLobbyAnchor"/>.
    /// </summary>
    private static void TestLobbySpawn()
    {
        static LobbySpawnBlockState Block(
            long id,
            bool working = true,
            bool marked = false,
            string? fault = null
        ) =>
            new(
                id,
                "Medical " + id,
                "MedicalRoom/LargeMedicalRoom",
                working,
                marked,
                working ? null : fault ?? "unpowered"
            );

        var requests = new GuestRespawnRequests();
        Assert(!requests.Ready(9, worldReady: true));
        requests.Request(9);
        requests.Request(9);
        Assert(!requests.Ready(9, worldReady: false));
        Assert(!requests.Ready(10, worldReady: true));
        Assert(requests.Ready(9, worldReady: true));
        requests.Clear(9); // body supplied, approval, or detach
        Assert(!requests.Ready(9, worldReady: true));
        requests.Request(9); // next death or reconnect
        Assert(requests.Ready(9, worldReady: true));

        // The marker is one whole line of Custom Data, any case, surrounding whitespace ignored.
        Assert(LobbySpawnPolicy.IsMarked("[lobby-spawn]"));
        Assert(LobbySpawnPolicy.IsMarked("notes\r\n  [LOBBY-Spawn]  \r\nmore"));
        Assert(!LobbySpawnPolicy.IsMarked("x [lobby-spawn]"));
        Assert(!LobbySpawnPolicy.IsMarked("[lobby-spawn-2]"));
        Assert(!LobbySpawnPolicy.IsMarked(null) && !LobbySpawnPolicy.IsMarked(""));
        Assert(LobbySpawnPolicy.Marker == Admin.LobbySpawn.Marker);
        Assert(
            LobbySpawnPolicy.ByMarker == Admin.LobbySpawn.ByMarker
                && LobbySpawnPolicy.OnlyBlock == Admin.LobbySpawn.OnlyBlock
                && LobbySpawnPolicy.ByDefault == Admin.LobbySpawn.ByDefault
                && LobbySpawnPolicy.NoBlock == Admin.LobbySpawn.NoBlock
                && LobbySpawnPolicy.MaxBlocks == Admin.LobbySpawn.MaxBlocks
        );

        // One working block: used, no marker needed, no warning.
        var one = LobbySpawnPolicy.Select([Block(30)]);
        Assert(
            one
                is {
                    Selection: "only",
                    Block.EntityId: 30,
                    Candidates: 1,
                    Marked: 0,
                    Warning: null
                }
        );
        // A broken block beside it changes nothing.
        Assert(
            LobbySpawnPolicy.Select([Block(10, working: false), Block(30)])
                is { Selection: "only", Block.EntityId: 30, Warning: null }
        );

        // Several, one marked: the marked one, whatever its entity ID or the enumeration order.
        var marked = LobbySpawnPolicy.Select([Block(10), Block(50, marked: true), Block(20)]);
        Assert(
            marked
                is {
                    Selection: "marker",
                    Block.EntityId: 50,
                    Candidates: 3,
                    Marked: 1,
                    Warning: null
                }
        );
        Assert(marked.Blocks!.Select(b => b.EntityId).SequenceEqual([10L, 20, 50]));

        // Several, none marked: the lowest entity ID, independent of order, with the warning naming it.
        var unmarked = LobbySpawnPolicy.Select([Block(50), Block(20), Block(40)]);
        Assert(unmarked is { Selection: "default", Block.EntityId: 20, Candidates: 3, Marked: 0 });
        Assert(
            unmarked.Warning
                == "The lobby station has 3 working respawn blocks and none is marked. Mark the primary spawn point with [lobby-spawn] in its Custom Data; otherwise \"Medical 20\" (MedicalRoom/LargeMedicalRoom, 20) is used."
        );
        Assert(LobbySpawnPolicy.Select([Block(40), Block(20), Block(50)]).Block!.EntityId == 20);

        // Several marked: the lowest entity ID among the marked ones, with a warning.
        var several = LobbySpawnPolicy.Select([
            Block(10),
            Block(40, marked: true),
            Block(30, marked: true),
        ]);
        Assert(several is { Selection: "default", Block.EntityId: 30, Candidates: 3, Marked: 2 });
        Assert(
            several.Warning!.StartsWith(
                "2 working respawn blocks are marked [lobby-spawn]. Keep the marker on one;"
            )
        );

        // A marked block that is not working: the working ones decide, and the warning names the broken marker.
        var broken = LobbySpawnPolicy.Select([
            Block(10),
            Block(20, working: false, marked: true, fault: "damaged"),
            Block(30),
        ]);
        Assert(broken is { Selection: "default", Block.EntityId: 10, Candidates: 2, Marked: 0 });
        Assert(broken.Warning!.Contains("none is marked"));
        Assert(
            broken.Warning.EndsWith(
                "Marked spawn point \"Medical 20\" (MedicalRoom/LargeMedicalRoom, 20) is not working (damaged). \"Medical 10\" (MedicalRoom/LargeMedicalRoom, 10) is used instead."
            )
        );
        var brokenOnly = LobbySpawnPolicy.Select([
            Block(20, working: false, marked: true),
            Block(30),
        ]);
        Assert(
            brokenOnly is { Selection: "only", Block.EntityId: 30 }
                && brokenOnly.Warning!.Contains("is not working (unpowered)")
        );
        // A broken marker and a working one: the working marker is used, the broken one still reported.
        var mixed = LobbySpawnPolicy.Select([
            Block(10),
            Block(20, working: false, marked: true),
            Block(30, marked: true),
        ]);
        Assert(
            mixed is { Selection: "marker", Block.EntityId: 30, Marked: 1 }
                && mixed.Warning!.StartsWith("Marked spawn point \"Medical 20\"")
        );

        // No block: no landing, and the warning says why. A broken marked block is named too, without a replacement.
        var none = LobbySpawnPolicy.Select([]);
        Assert(
            none is { Selection: "none", Block: null, Candidates: 0, Marked: 0 }
                && none.Warning == LobbySpawnPolicy.NoBlockWarning
        );
        var dead = LobbySpawnPolicy.Select([Block(20, working: false, marked: true, fault: "off")]);
        Assert(
            dead is { Selection: "none", Block: null }
                && dead.Warning!.EndsWith("is not working (off).")
        );
        Assert(dead.Blocks!.Single() is { EntityId: 20, Working: false, Fault: "off" });

        // The station list is bounded and duplicates collapse.
        var many = LobbySpawnPolicy.Select(
            Enumerable.Range(1, 100).Select(i => Block(i)).Append(Block(1))
        );
        Assert(
            many.Blocks!.Length == LobbySpawnPolicy.MaxBlocks
                && many.Candidates == 100
                && many.Block!.EntityId == 1
        );

        // The node's lobby reply (web JSON) reaches LobbyNodeReply and the contract DTO unchanged.
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var reply = JsonSerializer.Deserialize<LobbyNodeReply>(
            JsonSerializer.Serialize(
                new
                {
                    status = "ready",
                    gridEntityId = 7,
                    spawn = unmarked,
                },
                web
            ),
            web
        )!;
        Assert(
            reply.Spawn
                is {
                    Selection: "default",
                    Block: { EntityId: 20, BlockType: "MedicalRoom/LargeMedicalRoom" },
                    Candidates: 3
                }
        );
        Assert(reply.Spawn.Warning == unmarked.Warning && reply.Spawn.Blocks!.Length == 3);
        Assert(
            JsonSerializer.Deserialize<LobbyNodeReply>("{\"status\":\"ready\"}", web)!.Spawn == null
        );

        // The liveness heartbeat (default JSON, read case-insensitively) carries the report.
        var report = JsonSerializer.Deserialize<LobbySpawnReport>(
            JsonSerializer.Serialize(
                new
                {
                    GridId = 7L,
                    MoveRevision = 2L,
                    Spawn = broken,
                }
            ),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }
        )!;
        Assert(
            report
                is {
                    GridId: 7,
                    MoveRevision: 2,
                    Spawn: { Selection: "default", Block.EntityId: 10 }
                }
        );
        Assert(
            report.Spawn.Blocks!.Single(b => b.EntityId == 20)
                is { Working: false, Marked: true, Fault: "damaged" }
        );

        // The flat operation-result form round-trips everything but the block list.
        var result = new Dictionary<string, string>();
        reply.Spawn.WriteTo(result);
        Assert(
            result["spawnSelection"] == "default"
                && result["spawnBlockId"] == "20"
                && result["spawnCandidates"] == "3"
        );
        var back = Admin.LobbySpawn.FromOperationResult(result)!;
        Assert(
            back
                is {
                    Selection: "default",
                    Block: { EntityId: 20, Name: "Medical 20", Working: true, Marked: false },
                    Candidates: 3,
                    Marked: 0,
                    Blocks: null
                }
        );
        Assert(back.Warning == unmarked.Warning);
        var noneResult = new Dictionary<string, string>();
        new Admin.LobbySpawn("none", null, 0, 0, LobbySpawnPolicy.NoBlockWarning).WriteTo(
            noneResult
        );
        Assert(
            !noneResult.ContainsKey("spawnBlockId")
                && Admin.LobbySpawn.FromOperationResult(noneResult)
                    is { Selection: "none", Block: null }
        );
        Assert(
            Admin.LobbySpawn.FromOperationResult(
                new Dictionary<string, string> { ["gridId"] = "7" }
            ) == null
        );
        Assert(Admin.LobbySpawn.FromOperationResult(null) == null);

        // LobbyStatus stays readable without the field (older Gateway) and writes it camelCase.
        var status = JsonSerializer.Deserialize<Admin.LobbyStatus>(
            "{\"revision\":1,\"state\":\"assigned\"}",
            web
        )!;
        Assert(status.Spawn == null);
        Assert(
            JsonSerializer
                .Serialize(status with { Spawn = back }, web)
                .Contains("\"spawn\":{\"selection\":\"default\"")
        );
    }
}
