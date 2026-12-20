using System;
using System.Linq;
using System.Reflection;
using ClusterPlugin;
using Sandbox.Game.World;
using SpaceEngineers.Game.World;

namespace ClusterTestPlugin;

/// <summary>
/// SE-2911 rig (Test/unit_respawn_scenario.py): a player without a client who respawns at a unit's medical room.
/// <c>POST /unit-respawn-test-bind?steamId=&amp;identityId=</c> (World Authority) binds the player to the identity, as a
/// join does; <c>POST /unit-respawn-test-player?steamId=&amp;identityId=</c> (node) makes the player, bodiless, as the
/// cross-node respawn makes one, with a network client of that Steam ID but no connection. The identity comes from <c>/bot-ship-test-identity</c> on each role.
/// <c>GET /unit-respawn-test-local?identityId=</c> lists the medical rooms vanilla offers on this node (after the
/// cluster's filter), <c>GET /unit-respawn-test-pending?steamId=</c> says whether a respawn of the player is pending.
/// </summary>
internal static class UnitRespawnTestRoutes
{
    public static void Register()
    {
        TestRoutes.Add(
            "POST",
            "/unit-respawn-test-bind",
            context =>
            {
                ulong steamId = ulong.Parse(TestRoutes.Query(context, "steamId"));
                long identityId = TestRoutes.Long(context, "identityId");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
                        object sync = typeof(MyPlayerCollectionPatch)
                            .GetField("SnapshotSync", flags)
                            .GetValue(null);
                        MethodInfo bind = typeof(MyPlayerCollectionPatch).GetMethod(
                            "SetBinding",
                            flags
                        );
                        lock (sync)
                            bind.Invoke(
                                null,
                                new object[] { new MyPlayer.PlayerId(steamId, 0), identityId }
                            );
                        return new
                        {
                            bound = MyPlayerCollectionPatch.IsCanonicalBinding(
                                steamId,
                                0,
                                identityId
                            ),
                        };
                    })
                );
            }
        );
        TestRoutes.Add(
            "POST",
            "/unit-respawn-test-player",
            context =>
            {
                ulong steamId = ulong.Parse(TestRoutes.Query(context, "steamId"));
                long identityId = TestRoutes.Long(context, "identityId");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var players = MySession.Static.Players;
                        var id = new MyPlayer.PlayerId(steamId, 0);
                        // Vanilla makes a player only for a known network client.
                        if (!Sandbox.Game.Multiplayer.Sync.Clients.HasClient(steamId))
                            Sandbox.Game.Multiplayer.Sync.Clients.AddClient(
                                steamId,
                                "SE-2911 respawner"
                            );
                        MyPlayer player =
                            players.GetPlayerById(id)
                            ?? players.CreateNewPlayer(
                                players.TryGetIdentity(identityId)
                                    ?? throw new InvalidOperationException(
                                        $"Identity {identityId} is not on this node"
                                    ),
                                id,
                                "SE-2911 respawner",
                                realPlayer: true,
                                initialPlayer: false,
                                newIdentity: false
                            );
                        return new
                        {
                            identityId = player.Identity?.IdentityId ?? 0,
                            character = player.Character?.EntityId ?? 0,
                        };
                    })
                );
            }
        );
        TestRoutes.Add(
            "GET",
            "/unit-respawn-test-local",
            context =>
            {
                long identityId = TestRoutes.Long(context, "identityId");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        using var points = MySpaceRespawnComponent.GetAvailableRespawnPoints(
                            identityId,
                            includePublicSpawns: false
                        );
                        return points
                            .List.Select(point => new
                            {
                                room = point.MedicalRoomId,
                                grid = point.MedicalRoomGridId,
                            })
                            .ToArray();
                    })
                );
            }
        );
        TestRoutes.Add(
            "GET",
            "/unit-respawn-test-pending",
            context =>
            {
                ulong steamId = ulong.Parse(TestRoutes.Query(context, "steamId"));
                bool pending = (bool)
                    typeof(RespawnRegistryService)
                        .GetMethod(
                            "HasPendingRespawn",
                            BindingFlags.Static | BindingFlags.NonPublic
                        )
                        .Invoke(null, new object[] { steamId });
                TestRoutes.Json(context, 200, new { pending });
            }
        );
    }
}
