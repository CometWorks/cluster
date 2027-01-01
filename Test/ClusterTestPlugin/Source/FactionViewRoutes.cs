using System.Linq;
using System.Reflection;
using ClusterPlugin;
using Sandbox.Game.World;

namespace ClusterTestPlugin;

/// <summary>SE-3297 bench routes: a faction change that reaches the nodes only with the World Authority's full snapshot.</summary>
internal static class FactionViewRoutes
{
    public static void Register()
    {
        // POST /faction-view-move?identityId=&tag= on the World Authority: the player joins that faction without the event
        // a node would get, then the factions are published in full.
        TestRoutes.Add(
            "POST",
            "/faction-view-move",
            context =>
            {
                long identity = TestRoutes.Long(context, "identityId");
                string tag = TestRoutes.Query(context, "tag", "");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var factions = MySession.Static.Factions;
                        ((MyFaction)factions.TryGetFactionByTag(tag)).AcceptJoin(identity, true);
                        Publish();
                        return new { faction = factions.TryGetPlayerFaction(identity)?.Tag };
                    })
                );
            }
        );
        // POST /faction-view-relation?tag=&with=&reputation= on the World Authority: the same for the relation of two factions.
        TestRoutes.Add(
            "POST",
            "/faction-view-relation",
            context =>
            {
                string tag = TestRoutes.Query(context, "tag", "");
                string with = TestRoutes.Query(context, "with", "");
                int reputation = (int)TestRoutes.Long(context, "reputation");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        var factions = MySession.Static.Factions;
                        long first = factions.TryGetFactionByTag(tag).FactionId;
                        long second = factions.TryGetFactionByTag(with).FactionId;
                        factions.ChangeReputationBetweenFactions(first, second, reputation);
                        Publish();
                        return new
                        {
                            relation = factions
                                .GetRelationBetweenFactions(first, second)
                                .Item1.ToString(),
                        };
                    })
                );
            }
        );
        // GET /faction-view-people -> the identities of players, and their factions.
        TestRoutes.Add(
            "GET",
            "/faction-view-people",
            context =>
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        MySession
                            .Static.Players.GetAllIdentities()
                            .Where(one => !MySession.Static.Players.IdentityIsNpc(one.IdentityId))
                            .Select(one => new
                            {
                                identity = one.IdentityId,
                                faction = MySession
                                    .Static.Factions.TryGetPlayerFaction(one.IdentityId)
                                    ?.Tag,
                            })
                            .ToArray()
                    )
                )
        );
    }

    private static void Publish() =>
        typeof(MyFactionCollectionPatch)
            .GetMethod("CaptureSnapshot", BindingFlags.NonPublic | BindingFlags.Static)
            .Invoke(null, new object[] { true });
}
