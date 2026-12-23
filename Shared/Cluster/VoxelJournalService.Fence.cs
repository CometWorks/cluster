using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-2263: the voxel fence of a unit load (<c>voxel.fenceSeconds</c>). Before the node builds a unit's saved grids, it
/// waits for a new World Authority journal snapshot of the voxel storages around them with no pending append, and for
/// its replica to apply the tails that snapshot reports. Without the wait the grids could land in rock whose newest
/// cuts have not reached this node yet.
/// <para>
/// A flip has its own check. A ship that digs right up to T leaves its newest cuts in the source's dirty ranges and
/// outbox, and the target has them some hundred ms later, or as late as the World Authority lags. Started before that,
/// the ship is inside rock the source had cut away. So the source names the position in the journal the cuts near the
/// unit reach (<see cref="CutsNear"/>), with the announcement and again with the end marker, and the target neither acks
/// nor starts before it applied them (<see cref="Holds"/>).
/// </para>
/// </summary>
internal sealed partial class VoxelJournalService
{
    /// <summary>A voxel map within this distance of a saved grid's sphere is in the fence.</summary>
    private const double FenceMarginMeters = 50;

    private readonly AutoResetEvent m_syncWake = new(false);
    private long m_fenceWaits;
    private long m_fenceTimeouts;

    /// <summary>Sync loop pause: 250 ms, cut short when a fence starts, a flip waits or a storage is installed.</summary>
    private void WaitForNextPass() => m_syncWake.WaitOne(250);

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
    internal RecoveryFence BeginRecoveryFence(long unit, IEnumerable<BoundingSphereD> saves)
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
        var wait = new RecoveryFence(this, unit, touched, seconds);
        m_syncWake.Set();
        return wait;
    }

    internal sealed class RecoveryFence(
        VoxelJournalService service,
        long unit,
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
                $"[ClusterPlugin] voxel_recovery_fence unit={unit} storages={touched.Count} waited_ms={waited.ElapsedMilliseconds} met={met} limit_s={seconds}"
            );
            return true;
        }
    }

    // ------------------------------------------------------------------ the flip of a unit

    private readonly VoxelCuts m_cuts = new();

    /// <summary>The last sync pass failed: waking the loop would only repeat the failure.</summary>
    private volatile bool m_syncFailing;

    /// <summary>Storages whose saved base does not fit the map this node generated: no replay can ever finish.</summary>
    private readonly ConcurrentDictionary<string, byte> m_unreplayable = new(
        StringComparer.Ordinal
    );

    private int m_uncheckedLogged;

    /// <summary><c>voxel.fenceSeconds</c> 0 is the emergency switch: units start without a look at the voxels.</summary>
    internal bool Checking
    {
        get
        {
            if (ClusterConfig.GetInt("voxel.fenceSeconds") > 0)
                return true;
            if (Interlocked.Exchange(ref m_uncheckedLogged, 1) == 0)
                Console.WriteLine(
                    "[ClusterPlugin] WARNING: voxel.fenceSeconds is 0: ships start on this node and on others before the rock cut near them is there"
                );
            return false;
        }
    }

    private void WakeSync()
    {
        if (!m_syncFailing)
            m_syncWake.Set();
    }

    /// <summary>
    /// Source, game thread: the cuts within <see cref="FenceMarginMeters"/> of these boxes, or null when there are none.
    /// The dirty ranges among them are published first, settled or not.
    /// </summary>
    internal VoxelCuts.Near CutsNear(IReadOnlyCollection<BoundingBoxD> boxes)
    {
        if (ClusterRuntime.IsWorldAuthority || MySession.Static == null)
            return null;
        HashSet<string> storages = new(m_cuts.Storages(), StringComparer.Ordinal);
        lock (m_dirty)
            storages.UnionWith(m_dirty.Keys);
        Dictionary<string, BoundingBoxI[]> near = new(StringComparer.Ordinal);
        foreach (string storage in storages)
            if (MySession.Static.VoxelMaps.TryGetVoxelMapByName(storage) is { } voxel)
                near[storage] = boxes
                    .Select(box =>
                    {
                        BoundingBoxD local = box.GetInflated(FenceMarginMeters)
                            .TransformFast(voxel.PositionComp.WorldMatrixNormalizedInv);
                        Vector3D corner = (Vector3D)voxel.SizeInMetresHalf + voxel.StorageMin;
                        return new BoundingBoxI(
                            Vector3I.Floor(local.Min + corner),
                            Vector3I.Ceiling(local.Max + corner)
                        );
                    })
                    .ToArray();
        if (near.Count == 0)
            return null;
        FlushDirty(near: near);
        VoxelCuts.Near found = m_cuts.Meeting(near);
        if (found != null && found.Position() == null)
            WakeSync();
        return found;
    }

    /// <summary>
    /// Target, game thread: this node has applied every storage up to this position, {storage: sequence}, fetched alone
    /// is not enough. If not, what is queued is applied now, and the sync loop fetches at once.
    /// </summary>
    internal bool Holds(string position)
    {
        Dictionary<string, long> wanted = VoxelCuts.Read(position);
        if (wanted.All(pair => Holds(pair.Key, pair.Value)))
            return true;
        if (!m_applyQueued)
            ApplySlice();
        if (wanted.All(pair => Holds(pair.Key, pair.Value)))
            return true;
        WakeSync();
        return false;
    }

    /// <summary>
    /// A storage this node has no voxel map of has no rock here that a unit could start in: it holds. One that has just
    /// appeared does not until its journal is replayed, unless its base can never be installed, which waiting won't
    /// change.
    /// </summary>
    private bool Holds(string storage, long sequence)
    {
        MyVoxelBase voxel = MySession.Static?.VoxelMaps.TryGetVoxelMapByName(storage);
        bool known = voxel?.Storage != null;
        return VoxelReplayPolicy.Holds(
            known,
            m_unreplayable.ContainsKey(storage),
            known
                && (
                    !m_storages.ContainsKey(storage)
                    || m_skippedStorages.ContainsKey(storage)
                    || m_installing.ContainsKey(storage)
                    || m_replaying.ContainsKey(storage)
                    || voxel is MyVoxelMap && NeedsReplay(voxel)
                    || Coalescing(storage, m_applied.GetValueOrDefault(storage))
                ),
            m_applied.GetValueOrDefault(storage),
            sequence
        );
    }

    private object FenceStatus() =>
        new
        {
            waits = Interlocked.Read(ref m_fenceWaits),
            timeouts = Interlocked.Read(ref m_fenceTimeouts),
        };
}
