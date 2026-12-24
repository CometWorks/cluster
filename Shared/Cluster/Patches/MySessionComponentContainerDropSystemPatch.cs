using Sandbox.Game.SessionComponents;

namespace ClusterPlugin;

public static class MySessionComponentContainerDropSystemPatch
{
    public static void Install()
    {
        MySessionComponentContainerDropSystemSeams.ClusterSpawnerPrefix =
            UpdateContainerSpawnerPrefix;
        DropContainerRemovalService.Install(); // #1391: the removal deadline travels with the grid
        AutopilotHandover.Install(); // SE-3050: so does an autopilot's place in its route
    }

    public static bool UpdateContainerSpawnerPrefix() =>
        ClusterNodeRole.RunsAuthoritativeSystems(
            ClusterRuntime.IsClustered,
            ClusterRuntime.IsWorldAuthority
        );
}
