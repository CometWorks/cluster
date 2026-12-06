using System;
using System.Linq;
using ClusterPlugin;
using HarmonyLib;

namespace ClusterTestPlugin;

/// <summary>SE-2330: what a node holds of one partition, read on the game thread.</summary>
internal static class PartitionFreezeRoutes
{
    public static void Register()
    {
        // GET /test-partition-frozen?partition=P - the partition's members on this node, how many of them are frozen
        // by a handover, and the generation this node owns it under. A source that a stall kept from its release
        // must hold every member frozen until the release takes them.
        TestRoutes.Add(
            "GET",
            "/test-partition-frozen",
            context =>
            {
                ulong id = ulong.Parse(context.Request.QueryString["partition"]);
                object answer = TestRoutes.OnGameThread<object>(() =>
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
                        return new { known = false, members = 0, frozen = 0, ownedGeneration = 0u };
                    }
                });
                TestRoutes.Json(context, 200, answer);
            }
        );
    }
}
