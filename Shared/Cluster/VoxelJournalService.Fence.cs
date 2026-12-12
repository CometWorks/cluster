using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using VRage.Game.Entity;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-2263: the voxel fence of a handover. A ship that mines right up to a handover leaves its newest cuts in the
/// source's dirty ranges and outbox, and the target fetches them from the World Authority up to a few hundred ms later,
/// or as late as the World Authority lags. Until then the target simulates the ship in rock that is not cut on that node:
/// the ship is pushed out or falls through the planet (DIS-0125), and the target's own drill captures snapshot the
/// uncut rock and journal it after the source's cuts, undoing them everywhere.
/// <para>
/// At capture the source publishes the dirty ranges of the storages its grids touch and names, per storage, the
/// sequence it has applied or had acknowledged and the operation id of its last entry still in the outbox. After the
/// import, before the commit thaws the grids, the target waits until its replica has applied all of that.
/// </para>
/// </summary>
internal sealed partial class VoxelJournalService
{
    /// <summary>A voxel map within this distance of a leaving member's box is in the fence.</summary>
    private const double FenceMarginMeters = 50;

    /// <summary>How many applied operation ids a target remembers to match a fence's pending operation against.</summary>
    private const int AppliedOperationsKept = 16384;

    /// <summary>Unclaimed fences (a prepare whose import never came) are dropped after this long.</summary>
    private static readonly TimeSpan FenceLifetime = TimeSpan.FromMinutes(10);

    /// <summary>Source: the last operation each storage has in the outbox, until the World Authority acknowledges it.</summary>
    private readonly ConcurrentDictionary<string, Guid> m_lastQueued = new(StringComparer.Ordinal);

    /// <summary>Source: the highest sequence the World Authority assigned to this node's own entries, per storage.</summary>
    private readonly ConcurrentDictionary<string, long> m_ownAcknowledged = new(
        StringComparer.Ordinal
    );

    private readonly object m_appliedOperationsLock = new();
    private readonly HashSet<Guid> m_appliedOperations = new();
    private readonly Queue<Guid> m_appliedOperationsOrder = new();

    /// <summary>Target: the fence each prepared transfer brought, until its import has waited for it.</summary>
    private readonly ConcurrentDictionary<Guid, (DateTime Utc, byte[] Fence)> m_fences = new();

    private readonly AutoResetEvent m_syncWake = new(false);
    private int m_fenceWaiters;
    private long m_fencesSent;
    private long m_fenceWaits;
    private long m_fenceTimeouts;
    private long m_fenceWaitMsMax;

    private sealed class FenceEntry
    {
        public long Sequence { get; set; }
        public Guid Operation { get; set; }
    }

    /// <summary>Outbox entries left from a previous session count as queued too.</summary>
    private void LoadQueuedOperations()
    {
        foreach ((long _, long _, byte[] envelope) in m_outbox.Pending())
        {
            try
            {
                VoxelJournalCodec.Entry entry = VoxelJournalCodec.Read(envelope);
                m_lastQueued[entry.StorageName] = entry.OperationId;
            }
            catch (Exception exception)
            {
                Console.WriteLine(
                    "[ClusterPlugin] voxel_fence outbox_entry_unreadable=true error="
                        + exception.Message
                );
            }
        }
    }

    /// <summary>Sync loop: the World Authority appended an outbox entry and answered its sequence.</summary>
    private void NoteAcknowledged(VoxelJournalCodec.Entry entry, string answer)
    {
        // The sequence before the queued id goes: a fence read in between sees one or the other.
        if (
            long.TryParse(
                answer?.Trim(),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out long sequence
            )
        )
            m_ownAcknowledged.AddOrUpdate(
                entry.StorageName,
                sequence,
                (_, old) => Math.Max(old, sequence)
            );
        ((ICollection<KeyValuePair<string, Guid>>)m_lastQueued).Remove(
            new KeyValuePair<string, Guid>(entry.StorageName, entry.OperationId)
        );
    }

    /// <summary>Game thread, Apply: the entry is in this node's storage (or can never be).</summary>
    private void NoteAppliedOperation(Guid operation)
    {
        lock (m_appliedOperationsLock)
        {
            if (!m_appliedOperations.Add(operation))
                return;
            m_appliedOperationsOrder.Enqueue(operation);
            if (m_appliedOperationsOrder.Count > AppliedOperationsKept)
                m_appliedOperations.Remove(m_appliedOperationsOrder.Dequeue());
        }
    }

    private bool HasApplied(Guid operation)
    {
        lock (m_appliedOperationsLock)
            return m_appliedOperations.Contains(operation);
    }

    /// <summary>Sync loop pause: 250 ms, 25 ms while a handover waits on a fence, cut short by a capture.</summary>
    private void WaitForNextPass() =>
        m_syncWake.WaitOne(Volatile.Read(ref m_fenceWaiters) > 0 ? 25 : 250);

    /// <summary>
    /// Source, game thread, at capture with the members frozen: the fence of the storages the leaving entities touch,
    /// as JSON {storage: {Sequence, Operation}}, or null when they touch none. Publishes those storages' dirty ranges
    /// first, so the fence covers the last cuts too.
    /// </summary>
    public byte[] CaptureFence(IReadOnlyCollection<MyEntity> entities)
    {
        if (ClusterRuntime.IsWorldAuthority || MySession.Static == null || entities.Count == 0)
            return null;
        BoundingBoxD[] boxes = entities
            .Select(entity => entity.PositionComp.WorldAABB.GetInflated(FenceMarginMeters))
            .ToArray();
        HashSet<string> touched = TouchedStorages(boxes);
        if (touched.Count == 0)
            return null;
        FlushDirty(touched);
        m_syncWake.Set();
        Dictionary<string, FenceEntry> fence = new(StringComparer.Ordinal);
        foreach (string storage in touched)
        {
            Guid queued = m_lastQueued.TryGetValue(storage, out Guid operation)
                ? operation
                : Guid.Empty;
            fence[storage] = new FenceEntry
            {
                Sequence = Math.Max(
                    m_applied.GetValueOrDefault(storage),
                    m_ownAcknowledged.GetValueOrDefault(storage)
                ),
                Operation = queued,
            };
        }
        Interlocked.Increment(ref m_fencesSent);
        return JsonSerializer.SerializeToUtf8Bytes(fence);
    }

    private static HashSet<string> TouchedStorages(BoundingBoxD[] boxes)
    {
        HashSet<string> touched = new(StringComparer.Ordinal);
        foreach (MyVoxelBase voxel in MySession.Static.VoxelMaps.Instances)
        {
            if (voxel != voxel.RootVoxel || string.IsNullOrWhiteSpace(voxel.StorageName))
                continue;
            bool near = voxel is MyPlanet planet
                ? boxes.Any(box =>
                    new BoundingSphereD(
                        planet.PositionComp.GetPosition(),
                        planet.MaximumRadius
                    ).Intersects(box)
                )
                : boxes.Any(box => voxel.PositionComp.WorldAABB.Intersects(box));
            if (near)
                touched.Add(voxel.StorageName);
        }
        return touched;
    }

    // The WA serializes pending storage names under the same lock as its tails. A 304
    // means the cached tails still hold and no append is pending.
    private readonly Dictionary<string, int> m_pendingAppends = new(StringComparer.Ordinal);
    private string[] m_pendingAtRead = Array.Empty<string>();
    private long m_syncPass;
    private volatile RecoverySnapshot m_recoverySnapshot;

    private sealed record RecoverySnapshot(
        long Pass,
        long Generation,
        Dictionary<string, long> Tails,
        string[] Pending
    );

    /// <summary>Game thread. Cover the saved bounds before any entity has been created.</summary>
    internal RecoveryFence BeginRecoveryFence(ulong partition, IEnumerable<BoundingSphereD> saves)
    {
        int seconds = ClusterConfig.GetInt("voxel.fenceSeconds");
        if (seconds <= 0 || ClusterRuntime.IsWorldAuthority || MySession.Static == null)
            return null;
        BoundingBoxD[] boxes = saves
            .Select(s => BoundingBoxD.CreateFromSphere(s).GetInflated(FenceMarginMeters))
            .ToArray();
        HashSet<string> touched = TouchedStorages(boxes);
        if (touched.Count == 0)
            return null;
        var wait = new RecoveryFence(this, partition, touched, seconds);
        m_syncWake.Set();
        return wait;
    }

    /// <summary>
    /// Control thread: an operator restore or repair waits for its recovery fence the way a transfer waits for its
    /// fence, with the sync loop on its short interval and a dormant node kept awake to apply.
    /// </summary>
    internal void AwaitRecoveryFence(RecoveryFence wait)
    {
        if (wait == null)
            return;
        Interlocked.Increment(ref m_fenceWaiters);
        try
        {
            m_syncWake.Set();
            while (!wait.Ready())
            {
                ClusterRuntime.Wake(5);
                Thread.Sleep(10);
            }
        }
        finally
        {
            Interlocked.Decrement(ref m_fenceWaiters);
        }
    }

    internal sealed class RecoveryFence(
        VoxelJournalService service,
        ulong partition,
        HashSet<string> touched,
        int seconds
    )
    {
        private readonly long requestedAfter = Interlocked.Read(ref service.m_syncPass);
        private readonly Stopwatch waited = Stopwatch.StartNew();
        private bool finished;

        internal bool Ready()
        {
            if (finished)
                return true;
            RecoverySnapshot sample = service.m_recoverySnapshot;
            // A fetch can be many entries ahead of Apply. Only the game thread's watermark counts.
            bool met =
                sample != null
                && sample.Pass > requestedAfter
                && sample.Generation == ClusterRuntime.AuthorityGeneration
                && touched.All(storage =>
                    service.m_storages.ContainsKey(storage)
                    && !sample.Pending.Contains(storage)
                    && !service.Coalescing(storage, service.m_applied.GetValueOrDefault(storage))
                    && !service.m_replaying.ContainsKey(storage)
                    && !service.m_skippedStorages.ContainsKey(storage)
                    && service.m_applied.GetValueOrDefault(storage)
                        >= sample.Tails.GetValueOrDefault(storage)
                );
            if (!met && waited.Elapsed.TotalSeconds < seconds)
                return false;
            finished = true;
            Interlocked.Increment(ref service.m_fenceWaits);
            if (!met)
                Interlocked.Increment(ref service.m_fenceTimeouts);
            Console.WriteLine(
                $"[ClusterPlugin] voxel_recovery_fence partition={partition} storages={touched.Count} waited_ms={waited.ElapsedMilliseconds} met={met} limit_s={seconds}"
            );
            return true;
        }
    }

    /// <summary>Target, prepare-import handler thread: keeps the transfer's fence for its import.</summary>
    public void ExpectFence(Guid transfer, byte[] fence)
    {
        DateTime now = DateTime.UtcNow;
        foreach (KeyValuePair<Guid, (DateTime Utc, byte[] Fence)> stale in m_fences)
            if (now - stale.Value.Utc > FenceLifetime)
                m_fences.TryRemove(stale.Key, out _);
        if (fence != null)
            m_fences[transfer] = (now, fence);
    }

    /// <summary>
    /// Target, import handler thread, after the import and before the answer that lets the Gateway commit: waits
    /// until this replica has applied the transfer's fence, at most <c>voxel.fenceSeconds</c>. Fails open: a World
    /// Authority that cannot be reached must not hold the handover, so it commits and logs what was missing.
    /// </summary>
    public void WaitForFence(Guid transfer, ulong partition)
    {
        if (ClusterRuntime.IsWorldAuthority || !m_fences.TryRemove(transfer, out var held))
            return;
        int seconds = ClusterConfig.GetInt("voxel.fenceSeconds");
        Dictionary<string, FenceEntry> fence;
        try
        {
            fence = JsonSerializer.Deserialize<Dictionary<string, FenceEntry>>(held.Fence);
        }
        catch (Exception exception)
        {
            Console.WriteLine(
                "[ClusterPlugin] voxel_fence unreadable=true transfer="
                    + transfer
                    + " error="
                    + exception.Message
            );
            return;
        }
        // A storage this node does not track (a procedural asteroid it never generated) is not fetched here at all;
        // it is replayed when it appears (ReplayAppearedStorages).
        string[] untracked = fence
            .Keys.Where(storage => !m_storages.ContainsKey(storage))
            .ToArray();
        foreach (string storage in untracked)
            fence.Remove(storage);
        Stopwatch waited = Stopwatch.StartNew();
        string[] behind = FenceBehind(fence);
        if (behind.Length > 0 && seconds > 0)
        {
            Interlocked.Increment(ref m_fenceWaits);
            Interlocked.Increment(ref m_fenceWaiters);
            try
            {
                m_syncWake.Set();
                while (behind.Length > 0 && waited.Elapsed.TotalSeconds < seconds)
                {
                    // The apply runs in Update; a dormant node would take it at 4 Hz.
                    ClusterRuntime.Wake(5);
                    Thread.Sleep(10);
                    behind = FenceBehind(fence);
                }
            }
            finally
            {
                Interlocked.Decrement(ref m_fenceWaiters);
            }
            if (behind.Length > 0)
                Interlocked.Increment(ref m_fenceTimeouts);
        }
        long ms = waited.ElapsedMilliseconds;
        long max;
        while ((max = Interlocked.Read(ref m_fenceWaitMsMax)) < ms)
            if (Interlocked.CompareExchange(ref m_fenceWaitMsMax, ms, max) == max)
                break;
        Console.WriteLine(
            string.Format(
                CultureInfo.InvariantCulture,
                "[ClusterPlugin] voxel_fence transfer={0} partition={1} storages={2} untracked={3} waited_ms={4} met={5} behind={6} limit_s={7}",
                transfer,
                partition,
                fence.Count,
                untracked.Length,
                ms,
                behind.Length == 0,
                behind.Length == 0
                    ? "-"
                    : string.Join(",", behind.Select(item => Describe(item, fence))),
                seconds
            )
        );
    }

    private string[] FenceBehind(Dictionary<string, FenceEntry> fence) =>
        fence
            .Where(item =>
                m_applied.GetValueOrDefault(item.Key) < item.Value.Sequence
                || item.Value.Operation != Guid.Empty && !HasApplied(item.Value.Operation)
                || Coalescing(item.Key, m_applied.GetValueOrDefault(item.Key))
            )
            .Select(item => item.Key)
            .ToArray();

    private string Describe(string storage, Dictionary<string, FenceEntry> fence) =>
        storage
        + ":"
        + m_applied.GetValueOrDefault(storage).ToString(CultureInfo.InvariantCulture)
        + "/"
        + fence[storage].Sequence.ToString(CultureInfo.InvariantCulture)
        + (fence[storage].Operation == Guid.Empty ? "" : "+op");

    private object FenceStatus() =>
        new
        {
            sent = Interlocked.Read(ref m_fencesSent),
            waits = Interlocked.Read(ref m_fenceWaits),
            timeouts = Interlocked.Read(ref m_fenceTimeouts),
            waitMsMax = Interlocked.Read(ref m_fenceWaitMsMax),
            queuedStorages = m_lastQueued.Count,
        };
}
