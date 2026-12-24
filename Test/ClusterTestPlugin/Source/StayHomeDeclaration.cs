using System;
using Sandbox.Game.Entities;

namespace ClusterTestPlugin;

/// <summary>
/// SE-3063 (Test/stay_home_scenario.py): declares every grid whose name starts with "stay-home" as one that stays in
/// the home region, as a server plugin does. The name is in the save, so it holds after a restart on any node.
/// </summary>
internal static class StayHomeDeclaration
{
    public static void Register() =>
        AppDomain.CurrentDomain.SetData(
            "CometWorks.Cluster.StayHome.v1",
            (Func<long, bool>)(
                id =>
                    MyEntities.TryGetEntityById(id, out MyCubeGrid grid)
                    && grid.DisplayName?.StartsWith("stay-home", StringComparison.Ordinal) == true
            )
        );
}
