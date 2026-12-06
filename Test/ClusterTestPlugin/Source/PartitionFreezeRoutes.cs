using System;
using System.Linq;
using ClusterPlugin;
using HarmonyLib;

namespace ClusterTestPlugin;

/// <summary>SE-2330: what a node holds of one partition, read on the game thread.</summary>
internal static class PartitionFreezeRoutes
{
    private static volatile object lastLook;

    /// <summary>The partition's members on this node, how many a handover froze, and its owned generation.</summary>
    private static object Look(ulong id)
    {
        var partitions = (PartitionManager)
            AccessTools.Field(typeof(ClusterRuntime), "m_partitions").GetValue(null);
        var persistence = (PartitionPersistence)
            AccessTools.Field(typeof(ClusterRuntime), "m_persistence").GetValue(null);
        try
        {
            var members = partitions.Peek(id).Members.ToList();
            return new
            {
                known = true,
                members = members.Count,
                frozen = members.Count(ClusterRuntime.IsFrozen),
                ownedGeneration = persistence.OwnedGeneration(id),
            };
        }
        catch (InvalidOperationException)
        {
            return new
            {
                known = false,
                members = 0,
                frozen = 0,
                ownedGeneration = 0u,
            };
        }
    }

    public static void Register()
    {
        // GET /test-partition-frozen?partition=P - Look(P) on the game thread. A source that a stall kept from its
        // release must hold every member frozen until the release takes them.
        TestRoutes.Add(
            "GET",
            "/test-partition-frozen",
            context =>
            {
                ulong id = ulong.Parse(context.Request.QueryString["partition"]);
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => Look(id)));
            }
        );
        // GET /test-stall-then-look?ms=N&partition=P - one game-thread frame takes N ms, as /game-thread-stall, and
        // its last act is Look(P): what the node holds the moment it wakes, before anything queued behind the stall
        // (such as a release) runs. GET /test-stall-look returns that, null until the stall ends.
        TestRoutes.Add(
            "GET",
            "/test-stall-then-look",
            context =>
            {
                int ms = int.Parse(context.Request.QueryString["ms"]);
                ulong id = ulong.Parse(context.Request.QueryString["partition"]);
                lastLook = null;
                Sandbox.MySandboxGame.Static.Invoke(
                    () =>
                    {
                        System.Threading.Thread.Sleep(ms);
                        lastLook = Look(id);
                    },
                    "test stall then look"
                );
                TestRoutes.Json(context, 200, new { stalledMs = ms });
            }
        );
        TestRoutes.Add(
            "GET",
            "/test-stall-look",
            context => TestRoutes.Json(context, 200, new { look = lastLook })
        );
    }
}
