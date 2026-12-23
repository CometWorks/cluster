using System;
using System.Reflection;
using ClusterPlugin;
using VRage.Plugins;
using VRage.Utils;

namespace ClusterTestPlugin;

/// <summary>
/// Test utility plugin: registers the test-only control routes on the cluster plugin it was built
/// against (ClusterNode or WorldAuthority). It declares that plugin as a dependency, so the
/// control server type is loaded when <see cref="Init"/> runs; the server only starts serving
/// later, when the session is up.
/// </summary>
// ReSharper disable once UnusedType.Global
public class Plugin : IPlugin
{
    public static readonly string Name = Assembly.GetExecutingAssembly().GetName().Name;

    public Plugin()
    {
        // SE-2849: the game numbers its text ids in the order a process first asks for them. Asked for here, before the
        // definitions load, some more give this process another numbering than its peers.
        if (
            int.TryParse(Environment.GetEnvironmentVariable("CLUSTER_TEST_TEXT_IDS"), out int texts)
        )
            for (int i = 0; i < texts; i++)
                MyStringId.GetOrCompute("cluster test text " + i);
    }

    public void Init(object gameInstance)
    {
        TestRoutes.RegisterAll();
        SlowLoadHarness.Install(); // SE-2511 a world load longer than the stall kill
        ClusterControlServer.AddRouteExtension(TestRoutes.Dispatch);
        // The mod-side harness has to register where a mod would: at session init, not here - it needs
        // MyAPIUtilities.Static, which does not exist yet. ClusterRuntime raises this seam at the end
        // of its service installs and never sets it itself.
        ClusterSeams.OnServicesInstalled(ModChannelTestHarness.Install);
        Log(
            $"registered {TestRoutes.Count} test routes on the {typeof(ClusterControlServer).Assembly.GetName().Name} control server"
        );
    }

    public void Update()
    {
        FastTestHarness.Update(); // T-0292 speed drives
        OfflineTestRoutes.ObserveZoneRestore();
        OfflineTestRoutes.ObserveGasCycle();
        GameThreadLoadRoutes.Update(); // SE-1134
        WaCommandBurstRoutes.Update(); // SE-1228
        StorePaymentBurstRoutes.Update(); // SE-1883
        RemoteWorkloadRoutes.Update(); // SE-2193
        PluginStoreRoutes.Update(); // SE-2282 frame times
        GhostBenchRoutes.Update(); // SE-2849 ghost cost bench
        PenetrationProbeRoutes.Update(); // SE-2906
        TrashArrivalWatch.Update(); // SE-2961
        VoxelFlipWatch.Update(); // SE-2849 the rock at a flip
    }

    public void Dispose() { }

    internal static void Log(string message)
    {
        MyLog.Default?.WriteLineAndConsole($"[{Name}] {message}");
    }
}
