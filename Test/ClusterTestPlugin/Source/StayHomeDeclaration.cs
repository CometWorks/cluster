using System;
using Sandbox.Game.Entities;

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
    }
}
