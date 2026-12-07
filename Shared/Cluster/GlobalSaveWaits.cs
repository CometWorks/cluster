using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ClusterPlugin;

/// <summary>
/// World Authority: plugins waiting for a recoverable global save that holds a ledger order (SE-865
/// <c>cluster.global-save</c>, PluginSdk <c>UntilGlobalCommandSavedAsync</c>). Each wait holds one of the WA's 128 plugin
/// request slots, so at most <c>wa.saveWaits</c> wait at once and each for at most <c>wa.saveWaitSeconds</c> or until its
/// caller gives up. Waits for the same order share one registration, removed with its last waiter. The saves they ask for
/// come no sooner than <c>wa.saveWaitSpacingSeconds</c> after the last one, so a plugin that waits after every command
/// does not make the WA save back to back.
/// </summary>
internal sealed class GlobalSaveWaits
{
    internal static readonly GlobalSaveWaits Instance = new(
        () => ClusterConfig.GetInt("wa.saveWaits"),
        () => TimeSpan.FromSeconds(ClusterConfig.GetInt("wa.saveWaitSeconds"))
    );

    private readonly object sync = new();
    private readonly Dictionary<long, Registration> registrations = new();
    private readonly Func<int> cap;
    private readonly Func<TimeSpan> bound;
    private int waiters;

    internal GlobalSaveWaits(Func<int> cap, Func<TimeSpan> bound)
    {
        this.cap = cap;
        this.bound = bound;
    }

    /// <summary>
    /// Done once a recoverable global save holds the ledger up to <paramref name="order"/>, at once when one does or this
    /// World Authority writes no saves. Faulted at the cap, after the bound, and when this WA is not serving or stops
    /// meanwhile (<see cref="Fail"/>); cancelled with <paramref name="cancellationToken"/>. The plugin's caller sees
    /// Unavailable for all of them.
    /// </summary>
    internal async Task UntilDurable(long order, CancellationToken cancellationToken = default)
    {
        if (!ClusterRuntime.GlobalSavesPersist || GlobalCommandLedger.IsDurable(order))
            return;
        Registration registration;
        lock (sync)
        {
            if (!ClusterRuntime.IsServing || ClusterRuntime.IsAuthorityFenced)
                throw new InvalidOperationException("The World Authority is not serving");
            if (waiters >= cap())
                throw new InvalidOperationException("Too many plugins wait for a global save");
            waiters++;
            if (!registrations.TryGetValue(order, out registration))
                registrations.Add(order, registration = new Registration());
            registration.Waiters++;
        }
        try
        {
            await registration
                .Done.Task.WaitAsync(bound(), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            lock (sync)
            {
                waiters--;
                if (
                    --registration.Waiters == 0
                    && registrations.TryGetValue(order, out Registration current)
                    && current == registration
                )
                    registrations.Remove(order);
            }
        }
    }

    /// <summary>World Authority game thread: ends the waits the newest recoverable save covers, and asks for a save while any remain.</summary>
    internal void Update()
    {
        if (Release(GlobalCommandLedger.DurableOrder))
            ClusterRuntime.RequestSpacedGlobalSave();
    }

    /// <summary>Ends the waits for orders up to <paramref name="durable"/> with Success; true while others remain.</summary>
    internal bool Release(long durable)
    {
        var done = new List<Registration>();
        bool waiting;
        lock (sync)
        {
            foreach (long order in registrations.Keys.Where(key => key <= durable).ToList())
            {
                done.Add(registrations[order]);
                registrations.Remove(order);
            }
            waiting = registrations.Count > 0;
        }
        foreach (Registration registration in done)
            registration.Done.TrySetResult();
        return waiting;
    }

    /// <summary>Registered waits, one per order, for the WA's /cluster/global-state status.</summary>
    internal int Count
    {
        get
        {
            lock (sync)
                return registrations.Count;
        }
    }

    /// <summary>A wait for an order up to <paramref name="order"/> is registered: a save that holds it ends that wait.</summary>
    internal bool HoldsThrough(long order)
    {
        lock (sync)
            return registrations.Keys.Any(key => key <= order);
    }

    /// <summary>This World Authority stopped serving (it is stopping, or fenced and exiting): every wait faults.</summary>
    internal void Fail()
    {
        List<Registration> failed;
        lock (sync)
        {
            failed = registrations.Values.ToList();
            registrations.Clear();
        }
        foreach (Registration registration in failed)
            registration.Done.TrySetException(
                new InvalidOperationException("The World Authority stopped serving")
            );
    }

    private sealed class Registration
    {
        public readonly TaskCompletionSource Done = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        public int Waiters;
    }
}
