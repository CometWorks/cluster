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

    public void Init(object gameInstance)
    {
        TestRoutes.RegisterAll();
        SlowLoadHarness.Install(); // SE-2511 a world load longer than the stall kill
        PluginStopHarness.Install(); // SE-3353 handlers of ServerControl.Terminating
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
        DroneHubRoutes.Update(); // SE-3363
        ArrivalTestRoutes.Update(); // SE-3526 ships under way to a station
        VoxelFlipWatch.Update(); // SE-2849 the rock at a flip
        KeepViewRoutes.Update(); // SE-3007 a ship that docks as it arrives
        FlightTestRoutes.Update(); // SE-3050 where a flying ship is
        ChangesRoutes.Update(); // SE-3168
        BuildPhaseRoutes.Update(); // SE-2848
        DockWatchRoutes.Update(); // SE-3407
    }

    public void Dispose() { }

    internal static void Log(string message)
    {
        MyLog.Default?.WriteLineAndConsole($"[{Name}] {message}");
    }
}
