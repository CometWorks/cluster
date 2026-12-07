using System;
using System.Threading;
using System.Threading.Tasks;
using PluginSdk.Clustering;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>
    /// The World Authority side of PluginSdk's UntilGlobalCommandSavedAsync, on a <see cref="GlobalSaveWaits"/> of its own
    /// (cap 2, bound 1 s) with ledger orders no save reaches, so it writes no ledger entry and touches no live wait. Waits
    /// for one order share a registration and end with a save that covers it; past the cap, past the bound and on a World
    /// Authority that stops serving they fault, one whose caller gives up is cancelled, and a cluster.global-save retry
    /// replaces the wait it retries. An id the ledger keeps nothing for is NotFound. The save ending a real wait is
    /// SUITE-SDK-13: this listener serves the save to the node that makes it recoverable, so the section cannot wait for
    /// one.
    /// </summary>
    private static void PluginCommandSaved()
    {
        void Check(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("plugin-command-saved: " + message);
        }
        Task Ended(Task wait)
        {
            Check(
                ((IAsyncResult)wait).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(5)),
                "a wait ends"
            );
            return wait;
        }
        if (
            !ClusterRuntime.IsWorldAuthority
            || !ClusterRuntime.GlobalSavesPersist
            || PluginServices.Instance == null
        )
            return;
        var waits = new GlobalSaveWaits(() => 2, () => TimeSpan.FromSeconds(1));
        const long First = long.MaxValue - 8;
        using var deadline = new CancellationTokenSource();
        Task a = waits.UntilDurable(First, deadline.Token),
            b = waits.UntilDurable(First, deadline.Token);
        Check(
            !a.IsCompleted && !b.IsCompleted && waits.Count == 1,
            "two waits for one order share a registration until a save holds it"
        );
        Check(waits.UntilDurable(First + 1).IsFaulted, "past the cap: faulted at once");
        Check(
            waits.Waiting(First - 1, First) && !waits.Waiting(First, long.MaxValue),
            "Waiting covers the registered order only"
        );
        waits.Release(First);
        Check(waits.Count == 0, "the save ends the one registration of both waits");
        Check(
            Ended(a).IsCompletedSuccessfully && Ended(b).IsCompletedSuccessfully,
            "the save ends both"
        );
        Check(Ended(waits.UntilDurable(First + 1)).IsFaulted, "past the bound: faulted");
        Check(waits.Count == 0, "a wait that timed out is no longer registered");
        using (var caller = new CancellationTokenSource())
        {
            Task given = waits.UntilDurable(First + 2, caller.Token),
                other = waits.UntilDurable(First + 2, deadline.Token);
            caller.Cancel();
            Check(
                Ended(given).IsCanceled && !other.IsCompleted && waits.Count == 1,
                "a wait whose caller gave up is cancelled; the other keeps the registration"
            );
            waits.Release(First + 2);
            Check(Ended(other).IsCompletedSuccessfully, "and the save ends it");
        }
        Task first = waits.UntilDurable(First + 3, latest: true),
            retry = waits.UntilDurable(First + 3, latest: true),
            beside = waits.UntilDurable(First + 4, deadline.Token);
        Check(
            Ended(first).IsCanceled && !retry.IsCompleted && !beside.IsCompleted,
            "a cluster.global-save retry ends the wait it retries and takes over its place under the cap"
        );
        waits.Release(First + 4);
        Check(
            Ended(retry).IsCompletedSuccessfully && Ended(beside).IsCompletedSuccessfully,
            "the save ends both"
        );
        Task stopped = waits.UntilDurable(First + 5);
        waits.Fail();
        Check(Ended(stopped).IsFaulted, "a WA that stops serving: faulted");
        Task c = waits.UntilDurable(First + 6, deadline.Token),
            d = waits.UntilDurable(First + 7, deadline.Token);
        Check(!c.IsCompleted && !d.IsCompleted, "every place under the cap came back");
        waits.Release(First + 7);
        Check(
            Ended(c).IsCompletedSuccessfully && Ended(d).IsCompletedSuccessfully,
            "and a save ends them"
        );
        IPluginDurableGlobalCommandLedger ledger = PluginServices.Instance;
        Task<PluginResultCode> unknown = ledger.UntilSavedAsync(
            "cluster.self-test",
            "saved",
            Guid.NewGuid(),
            CancellationToken.None
        );
        Check(
            Ended(unknown).IsCompletedSuccessfully && unknown.Result == PluginResultCode.NotFound,
            "an id the ledger keeps nothing for is NotFound"
        );
    }
}
