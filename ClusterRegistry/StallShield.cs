using System.Diagnostics;

namespace ClusterRegistry;

/// <summary>
/// SE-2298: a long pass under the registry lock must not kill the nodes it kept waiting. On the first load after a
/// restore of the live backup, PlanRetention brought about 99,000 archived partitions back into memory and held the
/// lock for 16 s. The World Authority's heartbeat waited behind it, the lease sweep got the lock first, found the
/// 10 s lease lapsed and declared the WA Dead, and the heartbeat that followed was answered 409 ("epoch 2 is dead"):
/// the WA exited and the cluster never got past startup.
///
/// The sweep runs about once a second. When it runs late by half a lease TTL or more, by the monotonic clock and by
/// the registry clock both, the registry could not answer in that time. Every lease that was still live at the
/// previous sweep then gets one full TTL from now, as a restarted Gateway gives every lease (_expiryHoldUntil), so
/// the heartbeats queued behind the stall renew them before anyone is declared Dead. A lease that had lapsed before
/// the stall expires as usual, and a node that really died during the stall is declared Dead one TTL later.
/// </summary>
internal sealed partial class GatewayRegistry
{
    private long _lastSweepTimestamp;
    private DateTimeOffset _lastSweepAt;

    /// <summary>Stalls renewed by <see cref="ShieldLeasesAfterStall"/>, for the self-test.</summary>
    internal long LeaseStallShields;

    /// <summary>ExpireLeases, first thing under _lock.</summary>
    private void ShieldLeasesAfterStall(DateTimeOffset now)
    {
        long previous = _lastSweepTimestamp;
        DateTimeOffset since = _lastSweepAt;
        _lastSweepTimestamp = Stopwatch.GetTimestamp();
        _lastSweepAt = now;
        if (previous == 0)
            return;
        TimeSpan gap = Stopwatch.GetElapsedTime(previous);
        // Both clocks: a self-test that moves the registry clock on between two sweeps is not a stall.
        TimeSpan threshold = _leaseTtl / 2;
        if (gap < threshold || now - since < threshold)
            return;
        DateTimeOffset expires = now + _leaseTtl;
        int nodes = 0,
            partitions = 0;
        foreach (NodeRegistration node in _state.Nodes.Values)
            if (
                node.State is NodeState.Active or NodeState.Closed
                && node.LeaseExpires > since
                && node.LeaseExpires < expires
            )
            {
                node.LeaseExpires = expires;
                nodes++;
            }
        WorldAuthority authority = _state.WorldAuthority;
        if (
            authority.Node != null
            && authority.LeaseExpires > since
            && authority.LeaseExpires < expires
        )
            authority.LeaseExpires = expires;
        foreach (PartitionOwnership owner in _state.Partitions.Values)
            if (owner.Node != null && owner.LeaseExpires > since && owner.LeaseExpires < expires)
            {
                owner.LeaseExpires = expires;
                Touch(owner);
                partitions++;
            }
        LeaseStallShields++;
        Console.WriteLine(
            $"registry: the lease sweep ran {gap.TotalSeconds:F1} s after the previous one (the registry was busy): "
                + $"{nodes} node and {partitions} partition lease(s) renewed for one TTL"
        );
    }

    /// <summary>
    /// SE-2343: the next sweep would shield the leases first (the same test as <see cref="ShieldLeasesAfterStall"/>),
    /// or no sweep has run yet. A lapse is then not final: a heartbeat that waited behind a long pass renews it.
    /// </summary>
    private bool SweepWillShield(DateTimeOffset now)
    {
        if (_lastSweepTimestamp == 0)
            return true;
        TimeSpan threshold = _leaseTtl / 2;
        return Stopwatch.GetElapsedTime(_lastSweepTimestamp) >= threshold
            && now - _lastSweepAt >= threshold;
    }

    /// <summary>The self-test's stand-in for a long pass under the lock.</summary>
    internal void HoldLockForSelfTest(TimeSpan duration)
    {
        lock (_lock)
            Thread.Sleep(duration);
    }

    /// <summary>
    /// What PlanRetention's live-cover walk brought back from the archive, summed into one log line instead of one
    /// per partition and one per save whose files archive retention deleted (about 165,000 lines in 16 s on the
    /// restored live catalogue).
    /// </summary>
    private sealed class RehydrateTally
    {
        public int Partitions,
            Saves,
            Unrecoverable,
            PartlyDeleted;
    }

    /// <summary>Set while PlanRetention walks the live covers: Rehydrate and NoteArchiveRetention count into it.</summary>
    private RehydrateTally? _rehydrateTally;
}
