using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using ClusterPlugin;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;

namespace ClusterTestPlugin;

/// <summary>DIS-255 bench routes: which factions a player has discovered, in this process.</summary>
internal static class FactionDiscoveryRoutes
{
    public static void Register()
    {
        // GET /faction-test-discovered?identityId= - the NPC factions a player has to find, and whether it knows them here.
        TestRoutes.Add(
            "GET",
            "/faction-test-discovered",
            context =>
            {
                long identity = TestRoutes.Long(context, "identityId");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Status(identity)));
            }
        );
        // POST /faction-test-discover?identityId=&tag=&stale=0|1 - the player meets the faction here, as
        // MyCharacterDiscoveryComponent reports it. stale=1 applies a faction snapshot from before it in the same frame, as one that
        // the World Authority took before it heard of the discovery.
        TestRoutes.Add(
            "POST",
            "/faction-test-discover",
            context =>
            {
                long identity = TestRoutes.Long(context, "identityId");
                string tag = TestRoutes.Query(context, "tag", "");
                bool stale = TestRoutes.Query(context, "stale", "0") == "1";
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        MyFactionCollection factions = MySession.Static.Factions;
                        MySession.Static.Players.TryGetPlayerId(identity, out var player);
                        // A node keeps no snapshot of its own, so this takes one the way the World Authority does.
                        if (stale)
                            Call("CaptureSnapshot", false);
                        var watch = Stopwatch.StartNew();
                        factions.AddDiscoveredFaction(
                            player,
                            factions.TryGetFactionByTag(tag).FactionId
                        );
                        double elapsedMs = watch.Elapsed.TotalMilliseconds;
                        if (stale)
                            Call("ApplyReplicaPayload", Field("m_snapshot"));
                        return new { elapsedMs, known = Status(identity) };
                    })
                );
            }
        );
        // POST /faction-test-snapshot - the World Authority publishes its factions in full, as it does after many commands.
        TestRoutes.Add(
            "POST",
            "/faction-test-snapshot",
            context =>
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        string before = (string)Field("m_snapshot");
                        Call("CaptureSnapshot", true);
                        return new { published = before != (string)Field("m_snapshot") };
                    })
                )
        );
    }

    private static object Status(long identity)
    {
        MyFactionCollection factions = MySession.Static.Factions;
        bool bound = MySession.Static.Players.TryGetPlayerId(identity, out var player);
        return factions
            .Select(entry => entry.Value)
            .Where(faction =>
                factions.IsNpcFaction(faction.Tag) && !factions.IsDiscoveredByDefault(faction.Tag)
            )
            .OrderBy(faction => faction.Tag, StringComparer.Ordinal)
            .ToDictionary(
                faction => faction.Tag,
                faction =>
                    bound
                    && factions.m_playerToFactionsVis.TryGetValue(player, out var known)
                    && known.Contains(faction.FactionId)
            );
    }

    private static object Field(string name) =>
        typeof(MyFactionCollectionPatch)
            .GetField(name, BindingFlags.NonPublic | BindingFlags.Static)
            .GetValue(null);

    private static void Call(string name, object argument) =>
        typeof(MyFactionCollectionPatch)
            .GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)
            .Invoke(null, new[] { argument });
}
