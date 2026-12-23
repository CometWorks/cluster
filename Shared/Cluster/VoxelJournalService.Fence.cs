using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-2263: the voxel fence of a unit load (<c>voxel.fenceSeconds</c>). Before the node builds a unit from a copy, it
/// waits, however long it takes, for a new World Authority journal snapshot of the voxel storages around them with no
/// pending append, and for its replica to apply the tails that snapshot reports. Without the wait the grids could land in rock whose newest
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

    /// <summary>Game thread. Cover the saved bounds before any entity has been created. Null: nothing to wait for.</summary>
    /// <param name="own">The unit ran on this node until this copy was taken, so the edits it ran with are here. Only a
    /// voxel map that has appeared since can lack them.</param>
    internal RecoveryFence BeginRecoveryFence(
        long unit,
        IEnumerable<BoundingSphereD> saves,
        bool own
    )
    {
        if (ClusterRuntime.IsWorldAuthority || !Checking)
            return null;
        BoundingBoxD[] boxes = saves
            .Select(s => BoundingBoxD.CreateFromSphere(s).GetInflated(FenceMarginMeters))
            .ToArray();
        HashSet<string> touched = TouchedStorages(boxes);
        if (own ? touched.All(Installed) : touched.Count == 0)
            return null;
        var wait = m_waitingUnits[unit] = new RecoveryFence(this, unit, boxes);
        m_syncWake.Set();
        return wait;
    }

    /// <summary>Game thread: the unit's resume waits no more.</summary>
    internal void EndRecoveryFence(long unit) => m_waitingUnits.Remove(unit);

    /// <summary>
    /// The wait of one resume. Nothing but the edits ends it: a unit built before them sits inside rock that is gone
    /// elsewhere. While it waits, the node logs an error with the unit's id: every 10 s in the first minute, then every
    /// 5 minutes.
    /// </summary>
    internal sealed class RecoveryFence(
        VoxelJournalService service,
        long unit,
        BoundingBoxD[] boxes
    )
    {
        private readonly long requestedAfter = Interlocked.Read(ref service.m_syncPass);
        private readonly Stopwatch waited = Stopwatch.StartNew();
        private long reportMs = 10_000;

        // The tail each storage has to reach: the one of the first snapshot without a pending append. Edits made after
        // it are no reason to wait, or a planet somebody always digs on would hold the unit for good.
        private readonly Dictionary<string, long> tails = new(StringComparer.Ordinal);
        private long generation = -1;

        internal bool Touches(string storage) => TouchedStorages(boxes).Contains(storage);

        /// <summary>Game thread: this node holds the edits of every storage around the unit. The storages are looked for
        /// each time, because a voxel map can appear or leave during the wait.</summary>
        internal bool Ready()
        {
            RecoverySnapshot sample = service.m_recoverySnapshot;
            bool fresh =
                sample != null
                && sample.Pass > requestedAfter
                && sample.Generation == ClusterRuntime.AuthorityGeneration;
            bool report = waited.ElapsedMilliseconds >= reportMs;
            if (!fresh && !report)
                return false;
            HashSet<string> touched = TouchedStorages(boxes);
            if (fresh)
            {
                if (generation != sample.Generation)
                    tails.Clear();
                generation = sample.Generation;
                foreach (string storage in touched)
                    if (!sample.Pending.Contains(storage))
                        tails.TryAdd(storage, sample.Tails.GetValueOrDefault(storage));
            }
            // A fetch can be many entries ahead of Apply. Only the game thread's watermark counts.
            string[] missing = touched
                .Where(storage =>
                    !fresh
                    || !tails.TryGetValue(storage, out long tail)
                    || !service.Holds(storage, tail)
                )
                .ToArray();
            if (missing.Length == 0)
            {
                Interlocked.Increment(ref service.m_fenceWaits);
                Console.WriteLine(
                    $"[ClusterPlugin] voxel_recovery_fence unit={unit} storages={touched.Count} waited_ms={waited.ElapsedMilliseconds} met=True"
                );
                return true;
            }
            if (report)
            {
                reportMs += reportMs < 60_000 ? 10_000 : UnusableReportMs;
                Interlocked.Increment(ref service.m_fenceTimeouts);
                Console.WriteLine(
                    $"[ClusterPlugin] ERROR: voxel_recovery_fence unit={unit} waited_ms={waited.ElapsedMilliseconds} met=False missing={string.Join(',', missing)} authority={(fresh ? "answers" : "silent")}: the unit is not built before this node has the voxel edits near it (voxel.fenceSeconds 0 builds it anyway)"
                );
            }
            return false;
        }
    }

    // ------------------------------------------------------------------ the flip of a unit

    private readonly VoxelCuts m_cuts = new();

    /// <summary>The last sync pass failed: waking the loop would only repeat the failure.</summary>
    private volatile bool m_syncFailing;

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
    /// <param name="grids">Where the unit's grids are. An asteroid they are in may not have been generated here yet.</param>
    internal bool Holds(string position, Func<IEnumerable<BoundingSphereD>> grids)
    {
        Dictionary<string, long> wanted = VoxelCuts.Read(position);
        if (!wanted.Keys.All(HasMap) && !MakeAsteroids(grids()))
            return false;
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
    /// A storage this node has no voxel map of, with the asteroids around the unit made (<see cref="MakeAsteroids"/>), has
    /// no rock here that a unit could start in: it holds. One that has just appeared does not until its journal is
    /// replayed.
    /// </summary>
    private bool Holds(string storage, long sequence)
    {
        long applied = m_applied.GetValueOrDefault(storage);
        return VoxelReplayPolicy.Holds(
            HasMap(storage),
            Appearing(storage) || Coalescing(storage, applied),
            applied,
            sequence
        );
    }

    /// <summary>The storage is as it was when a unit last ran in it here: nothing is being replayed into it.</summary>
    private bool Installed(string storage) => !HasMap(storage) || !Appearing(storage);

    private static bool HasMap(string storage) =>
        MySession.Static?.VoxelMaps.TryGetVoxelMapByName(storage)?.Storage != null;

    /// <summary>The voxel map has just appeared, and its journal is not replayed yet.</summary>
    private bool Appearing(string storage) =>
        !m_storages.ContainsKey(storage)
        || m_skippedStorages.ContainsKey(storage)
        || m_installing.ContainsKey(storage)
        || m_replaying.ContainsKey(storage)
        || MySession.Static.VoxelMaps.TryGetVoxelMapByName(storage) is MyVoxelMap asteroid
            && NeedsReplay(asteroid);

    /// <summary>The base of an asteroid that can't be installed here: missing, broken or of another size than the
    /// asteroid.</summary>
    private sealed class UnusableBase
    {
        public int Failures;
        public readonly long SinceMs = Environment.TickCount64;
        public long ReportedMs;
    }

    private const int UnusableReportMs = 300_000;

    /// <summary>Game thread: until the next install that succeeds.</summary>
    private readonly Dictionary<string, UnusableBase> m_unusableBases = new(StringComparer.Ordinal);

    /// <summary>Game thread: the units whose resume waits for the edits around them.</summary>
    private readonly Dictionary<long, RecoveryFence> m_waitingUnits = new();

    /// <summary>Game thread: installing the base of an asteroid failed. It is tried until it works, however long that
    /// takes. The units near it wait, and the log names them for an admin: at the first failure and then every five
    /// minutes. A Registry that didn't answer says nothing about the base.</summary>
    private void NoteFailedInstall(string storage, Exception exception)
    {
        if (exception is System.Net.Http.HttpRequestException or OperationCanceledException)
            return;
        if (!m_unusableBases.TryGetValue(storage, out UnusableBase unusable))
            m_unusableBases[storage] = unusable = new UnusableBase();
        unusable.Failures++;
        long[] units = m_waitingUnits
            .Where(wait => wait.Value.Touches(storage))
            .Select(wait => wait.Key)
            .ToArray();
        long now = Environment.TickCount64;
        if (
            units.Length == 0
            || unusable.ReportedMs != 0 && now - unusable.ReportedMs < UnusableReportMs
        )
            return;
        unusable.ReportedMs = now;
        Console.WriteLine(
            $"[ClusterPlugin] ERROR: voxel_base_unusable storage={storage} units={string.Join(',', units)} failures={unusable.Failures} since_s={(now - unusable.SinceMs) / 1000} error={SecretRedactor.Redact(exception.Message)}: these units wait until the asteroid's saved base can be installed (voxel.fenceSeconds 0 starts them in uncut rock, which can destroy them)"
        );
        try
        {
            GhostGrids.WarnWaiting(units);
        }
        catch (Exception warning)
        {
            Console.WriteLine(
                $"[ClusterPlugin] players were not told of voxel_base_unusable: {warning}"
            );
        }
    }

    private object FenceStatus() =>
        new
        {
            waits = Interlocked.Read(ref m_fenceWaits),
            timeouts = Interlocked.Read(ref m_fenceTimeouts),
        };
}
