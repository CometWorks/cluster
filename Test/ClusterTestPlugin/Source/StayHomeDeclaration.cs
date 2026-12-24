using System;
using Sandbox.Game.Entities;
using VRage.Network;

namespace ClusterTestPlugin;

/// <summary>
/// SE-3063 (Test/stay_home_scenario.py): declares every grid whose name starts with "stay-home" as one that stays in
/// the home region, as a server plugin does. The name is in the save, so it holds after a restart on any node. A
/// declaration that a plugin under test made before still counts.
/// </summary>
internal static class StayHomeDeclaration
{
    private const string Slot = "CometWorks.Cluster.StayHome.v1";

    public static void Register()
    {
        var other = AppDomain.CurrentDomain.GetData(Slot) as Func<long, bool>;
        AppDomain.CurrentDomain.SetData(
            Slot,
            (Func<long, bool>)(
                id =>
                    other?.Invoke(id) == true
                    || MyEntities.TryGetEntityById(id, out MyCubeGrid grid)
                        && grid.DisplayName?.StartsWith("stay-home", StringComparison.Ordinal)
                            == true
            )
        );
        // POST /stay-home-demand?userId=&grid=: what this node does when the client's terminal asks for a grid that another
        // node simulates.
        TestRoutes.Add(
            "POST",
            "/stay-home-demand",
            context =>
            {
                var client = new Endpoint(
                    new EndpointId((ulong)TestRoutes.Long(context, "userId")),
                    0
                );
                long grid = TestRoutes.Long(context, "grid");
                TestRoutes.OnGameThread(() =>
                {
                    ClusterReplicationDemand.Request(client, grid, true, 0, 0, 0);
                    return 0;
                });
                TestRoutes.Json(context, 200, new { grid });
            }
        );
    }
}
