using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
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
/// The same limit bounds the wait of a flip. A ship that digs right up to T leaves its newest cuts in the source's dirty
/// ranges and outbox, and the target has them some hundred ms later, or as late as the World Authority lags. Started
/// before that, the ship is inside rock the source had cut away. So the source publishes the dirty ranges near the unit
/// at its stop (<see cref="CutsNear"/>), and holds the end marker back until the target says it has applied them
/// (<see cref="Applied"/>). A unit with no recent cut near it waits for nothing.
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

    /// <summary>
    /// Source, game thread: the recent cuts within <see cref="FenceMarginMeters"/> of these boxes, or null when there
    /// are none. The dirty ranges among them are published first, settled or not.
    /// </summary>
    internal VoxelCuts.Near CutsNear(IReadOnlyCollection<BoundingBoxD> boxes)
    {
        if (ClusterRuntime.IsWorldAuthority || MySession.Static == null)
            return null;
        HashSet<string> storages = new(
            m_cuts.Storages(Environment.TickCount64),
            StringComparer.Ordinal
        );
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
        VoxelCuts.Near found = m_cuts.Meeting(near, Environment.TickCount64);
        if (found != null)
            m_syncWake.Set();
        return found;
    }

    /// <summary>
    /// Target, any thread: this node has applied every storage up to the sequence given, {storage: sequence}. If not, the
    /// sync loop fetches at once. A storage this node has no voxel map of holds no rock here to start in.
    /// </summary>
    internal bool Applied(string sequences)
    {
        bool applied = JsonSerializer
            .Deserialize<Dictionary<string, long>>(sequences)
            .All(pair =>
            {
                if (!m_storages.ContainsKey(pair.Key) || m_skippedStorages.ContainsKey(pair.Key))
                    return true;
                long here = m_applied.GetValueOrDefault(pair.Key);
                return here >= pair.Value
                    && !Coalescing(pair.Key, here)
                    && !m_replaying.ContainsKey(pair.Key);
            });
        if (!applied)
            m_syncWake.Set();
        return applied;
    }

    private object FenceStatus() =>
        new
        {
            waits = Interlocked.Read(ref m_fenceWaits),
            timeouts = Interlocked.Read(ref m_fenceTimeouts),
        };
}
