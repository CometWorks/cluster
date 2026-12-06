using System;
using System.Threading.Tasks;
using PluginSdk.Clustering;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>
    /// The World Authority side of PluginSdk's UntilGlobalCommandSavedAsync: a global command is answered at once, and
    /// the wait for its save lasts until a recoverable global save holds the ledger entry. An id the ledger keeps nothing
    /// for is NotFound. <see cref="GlobalStateChannel.FailDurableWaits"/>, which a World Authority that stops serving
    /// calls, faults the wait (the caller sees Unavailable); that faults every plugin wait on this WA, and their callers
    /// retry. The save ending the wait is SUITE-SDK-13: this listener serves the save to the node that makes it
    /// recoverable, so the section cannot wait for it.
    /// </summary>
    private static void PluginCommandSaved()
    {
        void Check(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("plugin-command-saved: " + message);
        }
        if (
            !ClusterRuntime.IsWorldAuthority
            || !ClusterRuntime.GlobalSavesPersist
            || PluginServices.Instance == null
        )
            return;
        IPluginDurableGlobalCommandLedger ledger = PluginServices.Instance;
        const string Plugin = "cluster.self-test",
            Command = "saved";
        Guid operation = Guid.NewGuid();
        var answer = ledger.Execute(
            Plugin,
            Command,
            operation,
            new byte[] { 1 },
            payload => payload
        );
        Check(
            answer.Code == PluginResultCode.Success,
            "the command is answered at once: " + answer.Code
        );
        Task<PluginResultCode> saved = ledger.UntilSavedAsync(Plugin, Command, operation);
        Check(!saved.IsCompleted, "the wait lasts until a global save holds the outcome");
        Task<PluginResultCode> unknown = ledger.UntilSavedAsync(Plugin, Command, Guid.NewGuid());
        Check(
            unknown.IsCompleted && unknown.Result == PluginResultCode.NotFound,
            "an id the ledger keeps nothing for is NotFound"
        );
        GlobalStateChannel.FailDurableWaits();
        // The fault reaches the async wait through a pool-thread continuation.
        Task.WhenAny(saved, Task.Delay(5000)).Wait();
        Check(saved.IsFaulted, "the wait faults when the World Authority stops serving");
    }
}
