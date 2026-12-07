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
/// caller gives up; a <c>cluster.global-save</c> retry replaces the wait it retries. Waits for the same order share one
/// registration, removed with its last waiter. <see cref="WorldAuthorityPersistence"/> gets the saves: when the newest
/// registered save nobody waited for holds a waited order, it checks that save for recoverability, with no new save;
/// otherwise the saves come no sooner than <c>wa.saveWaitSpacingSeconds</c> after the last one, so a plugin that waits
/// after every command does not make the WA save back to back.
/// </summary>
internal sealed class GlobalSaveWaits
{
    internal static readonly GlobalSaveWaits Instance = new(
        () => ClusterConfig.GetInt("wa.saveWaits"),
        () => TimeSpan.FromSeconds(Math.Clamp(ClusterConfig.GetInt("wa.saveWaitSeconds"), 1, 3600))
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
    /// meanwhile (<see cref="Fail"/>); cancelled with <paramref name="cancellationToken"/>, when the caller gives up.
    /// The plugin's caller sees Unavailable for all of them.
    /// </summary>
    internal Task UntilDurable(long order, CancellationToken cancellationToken = default) =>
        Wait(order, cancellationToken, latest: false);

    /// <summary>
    /// As <see cref="UntilDurable"/> for <c>cluster.global-save</c>, whose caller's deadline the WA does not know: only the
    /// latest such wait for the order counts. A retry has the same order, so it cancels the wait its caller gave up on
    /// and takes over its place under the cap.
    /// </summary>
    internal Task UntilDurableLatest(long order) => Wait(order, default, latest: true);

    private async Task Wait(long order, CancellationToken cancellationToken, bool latest)
    {
        if (!ClusterRuntime.GlobalSavesPersist || GlobalCommandLedger.IsDurable(order))
            return;
        Registration registration;
        CancellationTokenSource mine = null,
            superseded = null;
        lock (sync)
        {
            if (!ClusterRuntime.IsServing || ClusterRuntime.IsAuthorityFenced)
                throw new InvalidOperationException("The World Authority is not serving");
            if (registrations.TryGetValue(order, out registration) && latest)
                superseded = registration.Latest;
            if (superseded == null && waiters >= cap())
                throw new InvalidOperationException("Too many plugins wait for a global save");
            if (superseded == null)
                waiters++;
            if (registration == null)
                registrations.Add(order, registration = new Registration());
            if (latest)
                cancellationToken = (
                    registration.Latest = mine = new CancellationTokenSource()
                ).Token;
            registration.Waiters++;
        }
        superseded?.Cancel();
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
                // A superseded wait's place under the cap went to the wait that superseded it.
                if (mine == null)
                    waiters--;
                else if (registration.Latest == mine)
                {
                    registration.Latest = null;
                    waiters--;
                }
                if (
                    --registration.Waiters == 0
                    && registrations.TryGetValue(order, out Registration current)
                    && current == registration
                )
                    registrations.Remove(order);
            }
        }
    }

    /// <summary>World Authority game thread: ends the waits the newest recoverable save covers. WorldAuthorityPersistence asks for a save for the rest.</summary>
    internal void Update() => Release(GlobalCommandLedger.DurableOrder);

    /// <summary>Ends the waits for orders up to <paramref name="durable"/>.</summary>
    internal void Release(long durable)
    {
        List<Registration> done;
        lock (sync)
        {
            if (registrations.Count == 0)
                return;
            done = new List<Registration>();
            foreach (long order in registrations.Keys.Where(key => key <= durable).ToList())
            {
                done.Add(registrations[order]);
                registrations.Remove(order);
            }
        }
        foreach (Registration registration in done)
            registration.Done.TrySetResult();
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

    /// <summary>A wait is registered for an order above <paramref name="after"/> and up to <paramref name="through"/>.</summary>
    internal bool Waiting(long after, long through)
    {
        lock (sync)
            return registrations.Count > 0
                && registrations.Keys.Any(key => key > after && key <= through);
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
        public CancellationTokenSource Latest;
    }
}
