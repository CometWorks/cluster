using System;
using System.Threading.Tasks;
using PluginSdk.Clustering;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>
    /// A plugin global command registered with <c>durable: true</c>, through the calls the PluginSdk makes: the answer
    /// waits for a recoverable global save that holds the result, a replay too, a Conflict does not wait, a wait without
    /// its Execute faults, and <see cref="GlobalStateChannel.FailDurableWaits"/>, which a World Authority that stops
    /// serving calls, faults the waits (the caller sees Unavailable). That faults every plugin wait on this WA; their
    /// callers retry with the same id. The save ending the wait is SUITE-SDK-13: this listener serves the save to the
    /// node that makes it recoverable, so the section cannot wait for it.
    /// </summary>
    private static void PluginDurableCommand()
    {
        void Check(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("plugin-durable-command: " + message);
        }
        if (
            !ClusterRuntime.IsWorldAuthority
            || !ClusterRuntime.GlobalSavesPersist
            || PluginServices.Instance == null
        )
            return;
        IPluginDurableGlobalCommandLedger ledger = PluginServices.Instance;
        const string Plugin = "cluster.self-test",
            Command = "durable";
        Guid operation = Guid.NewGuid();
        int runs = 0;
        byte[] Handler(byte[] payload)
        {
            runs++;
            return payload;
        }
        PluginGlobalCommandResult Run(byte value, out Task saved)
        {
            var result = ledger.Execute(Plugin, Command, operation, new[] { value }, Handler);
            saved = ledger.UntilSavedAsync(Plugin, Command, operation);
            return result;
        }

        var first = Run(1, out Task firstSaved);
        Check(
            first.Code == PluginResultCode.Success && runs == 1,
            "the command ran: " + first.Code
        );
        Check(!firstSaved.IsCompleted, "the answer waits for a global save that holds it");
        var replay = Run(1, out Task replaySaved);
        Check(replay.Code == PluginResultCode.Success && runs == 1, "a replay: " + replay.Code);
        Check(!replaySaved.IsCompleted, "a replay waits for the same save");
        var conflict = Run(2, out Task conflictSaved);
        Check(
            conflict.Code == PluginResultCode.Conflict && runs == 1,
            "another payload under the same id: " + conflict.Code
        );
        Check(conflictSaved.IsCompleted, "a Conflict answers at once");
        Check(
            ledger.UntilSavedAsync(Plugin, Command, operation).IsFaulted,
            "a wait without its Execute faults"
        );
        GlobalStateChannel.FailDurableWaits();
        Check(
            firstSaved.IsFaulted && replaySaved.IsFaulted,
            "the waits fault when the World Authority stops serving"
        );
    }
}
