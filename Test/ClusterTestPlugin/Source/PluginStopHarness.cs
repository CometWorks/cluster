using System;
using System.Globalization;
using System.Threading;
using PluginSdk;

namespace ClusterTestPlugin;

/// <summary>SE-3353: stands in for two plugins with work to finish when their node stops. CLUSTER_TEST_PLUGIN_STOP_MS is
/// how long the first one takes; the second returns at once. Without the variable neither listens.</summary>
internal static class PluginStopHarness
{
    internal static void Install()
    {
        if (
            !int.TryParse(
                Environment.GetEnvironmentVariable("CLUSTER_TEST_PLUGIN_STOP_MS"),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out int ms
            )
        )
            return;
        ServerControl.Terminating += kind =>
        {
            Plugin.Log($"plugin-stop: slow begins, {kind}, {ms} ms");
            Thread.Sleep(ms);
            Plugin.Log("plugin-stop: slow ends");
        };
        ServerControl.Terminating += _ => Plugin.Log("plugin-stop: quick");
    }
}
