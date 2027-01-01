using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Sandbox;
using Sandbox.Engine.Voxels;
using Sandbox.Engine.Voxels.Planet;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using VRage.Game;
using VRage.Game.Voxels;
using VRage.ObjectBuilders;
using VRage.Voxels;
using VRageMath;

namespace ClusterPlugin;

internal sealed partial class VoxelJournalService
{
    private readonly object m_lock = new();
    private readonly Dictionary<string, SortedDictionary<long, VoxelJournalCodec.Entry>> m_entries =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> m_applied = new(StringComparer.Ordinal);
    private readonly HashSet<Guid> m_operations = new();

    /// <summary>
    /// #1404: bumped under <see cref="m_lock"/> whenever <see cref="m_entries"/> changes, so a replica asking for the
    /// tails with the version it last saw gets a 304 instead of the table. The process token keeps a restarted World
    /// Authority's counter, which starts again at zero, from matching a version an earlier process handed out.
    /// </summary>
    private long m_tailsVersion;
    private static readonly string s_tailsProcess = Guid.NewGuid().ToString("N").Substring(0, 12);

    /// <summary>Durable outbound queue on a regular node; null on the World Authority, which appends directly.</summary>
    private readonly VoxelOutbox m_outbox;

    /// <summary>
    /// Append-only log of every operation id the World Authority has ever accepted; null on regular nodes.
    /// Journal files also carry their ids, but truncation deletes those files, and the dedupe must outlive them: a
    /// node crashing between a successful append and its outbox acknowledgement re-sends the entry, and without a
    /// retained id a truncated ancient edit would re-append under a fresh tail sequence - an absolute write of old
    /// content over newer, which is exactly the divergence class the journal exists to prevent.
    /// </summary>
    private readonly FileStream m_operationLog;
    private readonly ConcurrentQueue<VoxelJournalCodec.Entry> m_inbound = new();

    /// <summary>SE-2013: journal entries waiting to be applied; the heartbeat reports them as recovery loads.</summary>
    internal int PendingApplies => m_inbound.Count;

    /// <summary>
    /// T-0364: storages whose entries this node skipped because it had not generated them. A stock procedural
    /// asteroid exists only on the nodes that generated it, so a replica skips its entries - and when the asteroid
    /// is generated here later it is pristine. The watermark had advanced, so nothing was ever fetched again and
    /// the damage "healed" for whoever this node served (play-test 2026-10-01, Asteroid_4_-3_3_16_1738998166).
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> m_skippedStorages = new(
        StringComparer.Ordinal
    );

    /// <summary>
    /// The voxel instance each storage's watermark was applied to; another instance is a regenerated (pristine)
    /// storage. By reference, not entity id: a regenerated procedural asteroid has the same id.
    /// </summary>
    private readonly ConcurrentDictionary<string, WeakReference<MyVoxelBase>> m_appliedInstance =
        new(StringComparer.Ordinal);

    /// <summary>Storages awaiting replay. On the World Authority the value is the last sequence queued for replay.</summary>
    private readonly ConcurrentDictionary<string, long> m_replaying = new(StringComparer.Ordinal);
    private long m_storageReplays;

    // A replacement may need a cursor rewind even while other storages keep the
    // inbound queue full. Only its fetch worker consumes the rewind.
    private const long Rewind = -1;

    // Only the game thread owns these tasks. The sync thread sees a storage as replaying
    // from discovery until its first drain after installation.
    private readonly ConcurrentDictionary<
        string,
        Task<(BaseState Basis, MyStorageBase Loaded)>
    > m_installing = new(StringComparer.Ordinal);

    /// <summary>True while the head outbox entry is failing to POST; it retries in place to preserve order.</summary>
    private volatile bool m_headRetrying;

    /// <summary>
    /// Operation ids this node produced from its own live storage this session. When such an entry is fetched back
    /// from the journal it must not be re-written: the drill has moved on, and stamping the captured snapshot over
    /// live storage reverts cells the drill already finished with, which is exactly how the owning node diverges
    /// from its replicas. The set is empty after a restart, so a genuine rebuild from a base still replays them.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, (long Watermark, string Storage)> m_liveSelfEdits =
        new();

    /// <summary>
    /// Recent writes to live storage, including a self edit restored in journal order.
    /// Any of them could have overwritten a newer local cut still in flight.
    /// </summary>
    private readonly Dictionary<
        string,
        List<(long Sequence, VRageMath.Vector3I Min, VRageMath.Vector3I Max)>
    > m_appliedRanges = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DirtyRange>> m_dirty = new(StringComparer.Ordinal);

    /// <summary>Ticks a dirty range may wait for two matching reads before it is published anyway.</summary>
    private const int MaxDirtyTicks = 8;

    /// <summary>Voxel count at which a dirty range is published without waiting, and the cap on merging two.</summary>
    private const int MaxDirtyVoxels = 262144;

    /// <summary>Disjoint dirty ranges tracked per storage before the oldest is forced out.</summary>
    private const int MaxDirtyRanges = 32;
    private readonly ConcurrentDictionary<string, byte> m_storages = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, BaseState> m_bases = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> m_pendingWatermarks = new(
        StringComparer.Ordinal
    );
    private readonly HttpClient m_http = ClusterHttp.Client(TimeSpan.FromSeconds(10));
    private readonly HttpClient m_baseHttp = ClusterHttp.Client(TimeSpan.FromSeconds(120));
    private readonly VoxelBaseDownloads m_downloads = new();
    private readonly string m_gateway;
    private readonly string m_root;
    private readonly string m_node;
    private long m_cutoutRelays;
    private long m_outboxDrops;

    // SE-2445: entries of a Dead epoch, refused (World Authority) or dropped on a refusal or a fence (regular node).
    private long m_epochFenced;
    private readonly VoxelEpochFence m_epochFence;
    private long m_truncatedEntries;
    private long m_unknownStorageSkips;

    /// <summary>
    /// SE-1893, World Authority, under <see cref="m_lock"/>: the sequence of each 64-voxel cube's newest reset entry
    /// this process wrote, per storage. A retained entry whose every cube was reset after it is superseded.
    /// </summary>
    private readonly Dictionary<string, Dictionary<long, long>> m_resetAt = new(
        StringComparer.Ordinal
    );
    private long m_supersededEntries;
    private long m_rangeWrites;
    private long m_coalesced;
    private readonly ConcurrentDictionary<string, (long Generation, long End)> m_coalescedThrough =
        new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<VoxelJournalCodec.Entry> m_stubWrites = new();
    private int m_stubWriting;

    private static bool IsSuperseded(VoxelJournalCodec.Entry entry) =>
        VoxelJournalCoverage.IsSuperseded(entry);

    private static long CoverOf(VoxelJournalCodec.Entry entry) =>
        VoxelJournalCoverage.CoverOf(entry);

    private static VoxelJournalCodec.Entry Stub(VoxelJournalCodec.Entry entry, long cover = 0) =>
        VoxelJournalCoverage.Stub(entry, cover);

    private static long PayloadBytes(VoxelJournalCodec.Entry entry) =>
        entry.StoredBytes > 0
            ? entry.PayloadBytes
            : entry.Content.LongLength + entry.Material.LongLength;

    /// <summary>
    /// The voxel maps whose RangeChanged this service observes, by INSTANCE. It was keyed by entity id, but a stock
    /// procedural asteroid gets the same id every time it is generated (GetAsteroidEntityId hashes the storage name):
    /// once an unmodified asteroid was unloaded and generated again, the new instance was never subscribed and no
    /// edit to it reached the journal (T-0364).
    /// </summary>
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<
        MyVoxelBase,
        object
    > m_subscribed = new();

    /// <summary>Applied watermarks this node has successfully reported to the registry. Sync loop only.</summary>
    private readonly ConcurrentDictionary<string, long> m_reportedApplied = new(
        StringComparer.Ordinal
    );

    /// <summary>
    /// Highest sequence fetched into <see cref="m_inbound"/> per storage, so a drain pass keeps fetching
    /// ahead of the game-thread apply instead of one entry per pass. Reset to the applied watermark
    /// whenever the queue is empty, which keeps the old self-healing property: an entry the apply
    /// rejected is fetched again rather than skipped past.
    /// </summary>
    private readonly ConcurrentDictionary<string, long> m_fetched = new(StringComparer.Ordinal);

    /// <summary>#1404: the World Authority's last tails table, its endpoint, generation and version. Sync loop only.</summary>
    private Dictionary<string, long> m_tails;
    private string m_tailsEndpoint;
    private long m_tailsGeneration;
    private string m_tailsVersionSeen;

    /// <summary>A World Authority without the tails route (older build) is polled per storage until this tick, then asked again.</summary>
    private long m_tailsRetryTick;

    /// <summary>Storages whose journal this node has drained to the World Authority's tail at least once this session.</summary>
    private readonly ConcurrentDictionary<string, byte> m_drained = new(StringComparer.Ordinal);
    private readonly DateTime m_startedUtc = DateTime.UtcNow;
    private long m_appliedSinceStart;

    /// <summary>
    /// Entries fetched per storage per sync pass and the queue depth the fetch keeps ahead of the apply.
    /// T-0053: a fresh node used to fetch ONE entry per 250 ms pass, so a 3536-entry EarthLike journal
    /// took ~15 min to replay while the node was already loading units from ~1 min after Game
    /// ready. Grids handed to it that stood on edited terrain (the platform cuts at ground3/ground4)
    /// were placed against the un-edited voxels and fell through to the planet core: all 9 w29
    /// fall-throughs crossed the surface within one census poll of a handover, 7 of 8 onto a node
    /// (re)started 1-2 min earlier, against a 6-9% base rate.
    /// </summary>
    private const int MaxFetchPerPass = 512;

    /// <summary>
    /// SE-2727: storages a sync pass fetches from the World Authority at once. Each storage stays on one
    /// worker, so its entries keep their order.
    /// </summary>
    private const int SyncParallelism = 4;

    /// <summary>SE-2326: journal fetches of this node, on the wire and inflated, and the time the byte rate held them.</summary>
    private long m_fetchResponses,
        m_fetchWireBytes,
        m_fetchRawBytes,
        m_fetchPacedMs;
    private readonly VoxelJournalWire.Pacer m_fetchPacer = new();

    /// <summary>
    /// SE-2326: this node's region host link-loss window from the Registry's heartbeat, 0 on the main host. Only a
    /// region host's node caps its journal fetches (voxel.regionFetchBytesPerSecond).
    /// </summary>
    public static double RegionHostHoldSeconds;

    /// <summary>SE-2326: how many nodes of this region host are behind, from the heartbeat (at least 1). They split
    /// voxel.regionFetchBytesPerSecond.</summary>
    public static int RegionFetchShare = 1;

    /// <summary>SE-2326: entries the World Authority holds past this node's applied watermarks, from the last tails read.</summary>
    private long m_lagEntries;

    /// <summary>SE-2326: journal entries fetched since start; with the applied count, the catch-up wait's progress.</summary>
    private long m_fetchedSinceStart;

    /// <summary>A lag up to this many entries is live traffic in flight, not a replica behind.</summary>
    private const long BehindEntries = 64;

    /// <summary>
    /// SE-2326: this replica has not drained every storage once yet, the World Authority holds more than
    /// <see cref="BehindEntries"/> entries it has not applied, or an asteroid the cluster knows is not loaded yet. Not
    /// on the World Authority itself.
    /// </summary>
    public bool Behind =>
        !ClusterRuntime.IsWorldAuthority
        && (
            Interlocked.Read(ref m_lagEntries) > BehindEntries
            || !m_storages.Keys.All(m_drained.ContainsKey)
            || !AsteroidSpawnService.Settled(m_storages.ContainsKey)
        );

    private const int MaxInboundQueue = 1024;

    /// <summary>
    /// SE-1946: the inbound queue is applied in slices of at most <c>voxel.applyMs</c> of game-thread time, one slice
    /// per frame until it is empty, and a dormant node runs at the full frame rate while it has entries left. It used
    /// to be 64 entries per 250 ms Update, a count with no time budget: one range write costs a few ms, so every new
    /// live node replayed its journal in 260-540 ms frames twice a second for 15-20 s (SE-1941).
    /// </summary>
    private bool m_applyQueued;

    /// <summary>SE-1946: the catch-up being applied, logged once the queue has stayed empty for a while.</summary>
    private CatchUpRun m_run;

    private sealed class CatchUpRun
    {
        public readonly long StartTick = Environment.TickCount64;
        public long LastTick = Environment.TickCount64;
        public int Entries;
        public double ApplyMs;
        public int Slices;
        public double MaxSliceMs;
        public readonly Dictionary<string, (int Entries, double Ms)> Storages = new(
            StringComparer.Ordinal
        );
    }

    /// <summary>A catch-up ends when the queue has been empty this long; a live edit now and then is no catch-up.</summary>
    private const long CatchUpQuietMs = 2000;

    /// <summary>Catch-ups smaller than this are not logged: steady-state edits arrive one or two at a time.</summary>
    private const int CatchUpLogEntries = 64;

    /// <summary>
    /// Set once the gateway has rejected a voxel-replica report because this node's epoch is closed.
    /// Permanent for the process: the epoch is assigned at registration and never reopens. See T-0028.
    /// </summary>
    private int m_replicaEpochClosed;

    /// <summary>Update has enumerated the voxel maps of a Ready session at least once; see CaughtUp.</summary>
    private bool m_sweptReadySession;

    // Covers every capture path: Apply runs on the game thread and both its write kinds are synchronous - range
    // entries write storage directly, and a relayed cutout only broadcasts to clients without touching storage.
    [ThreadStatic]
    private static bool m_applying;
    public static VoxelJournalService Instance { get; private set; }

    /// <summary>SE-1595, World Authority only: when each 64-voxel cube was last edited, for <see cref="VoxelResetService"/>.</summary>
    internal VoxelEditLedger Ledger { get; }

    private VoxelJournalService()
    {
        m_gateway = Environment.GetEnvironmentVariable("CLUSTER_GATEWAY_REGISTRY")?.TrimEnd('/');
        m_node = Environment.GetEnvironmentVariable("CLUSTER_NODE_ID") ?? string.Empty;
        string data = Environment.GetEnvironmentVariable("CLUSTER_DATA_ROOT");
        m_root = Path.Combine(
            string.IsNullOrWhiteSpace(data) ? AppContext.BaseDirectory : Path.GetFullPath(data),
            "cluster",
            "voxel"
        );
        ClusterRuntime.AuthorizeRegistryClient(m_http);
        ClusterRuntime.AuthorizeRegistryClient(m_baseHttp);
        m_epochFence = new VoxelEpochFence(() =>
        {
            using JsonDocument nodes = ClusterRuntime.Get(m_http, m_gateway + "/registry/nodes");
            return VoxelEpochFence.Parse(nodes.RootElement);
        });
        if (ClusterRuntime.IsWorldAuthority)
        {
            Directory.CreateDirectory(m_root);
            m_lastSuccessful = ReadRun(LastSuccessfulPath)?.ToUnixTimeSeconds() ?? 0;
            Ledger = VoxelResetService.LoadLedger(m_root);
            Load();
            m_startupEntries = m_inbound.Count;
            m_operationLog = LoadOperationLog(Path.Combine(m_root, "operations.oplog"));
            LoadCatalogBases();
            new Thread(CatalogLoop) { IsBackground = true, Name = "ClusterVoxelCatalog" }.Start();
        }
        else
        {
            m_outbox = new VoxelOutbox(Path.Combine(m_root, "outbox"));
            LoadCatalogBases();
            PrefetchBases();
            new Thread(SyncLoop) { IsBackground = true, Name = "ClusterVoxelJournal" }.Start();
        }
    }

    public static void Start()
    {
        Instance = new VoxelJournalService();
        MyPlanetSeams.ClusterStorageInit = PlanetStoragePatch.InitPrefix;
        MyVoxelMapSeams.ClusterStorageInit = AsteroidStoragePatch.InitPrefix;
        MyPlanetSeams.ClusterRangeChanged = PlanetStoragePatch.Postfix;
        MyVoxelBaseSeams.ClusterVoxelCutoutSphere =
            MyVoxelBasePatch.RequestVoxelCutoutSpherePostfix;
    }

    public bool TrySelectBase(
        MyObjectBuilder_EntityBase builder,
        out IMyStorage storage,
        out long tailSequence
    )
    {
        storage = null;
        tailSequence = -1;
        if (
            builder is not MyObjectBuilder_Planet planet
            || string.IsNullOrWhiteSpace(planet.StorageName)
            || MySession.Static?.Ready == true
            || !m_bases.TryGetValue(planet.StorageName, out BaseState basis)
        )
            return false;
        byte[] bytes = VerifiedBaseBytes(planet.StorageName, ref basis);
        MyStorageBase loaded = MyStorageBase.Load(bytes, out bool oldFormat);
        MyPlanetStorageProvider provider = loaded?.DataProvider as MyPlanetStorageProvider;
        if (
            oldFormat
            || provider == null
            || provider.Generator?.Id.SubtypeName != planet.PlanetGenerator
            || Math.Abs(provider.Radius - planet.Radius) > 0.01f
            || provider.StorageSize != loaded.Size
        )
        {
            loaded?.Close();
            throw new InvalidDataException(
                "Catalogued voxel base does not match planet " + planet.StorageName
            );
        }

        storage = loaded;
        tailSequence = basis.TailSequence;
        return true;
    }

    /// <summary>
    /// SE1-0114: the base of an asteroid saved in the world, for its world-load Init. Only a base that carries
    /// edits (tail above zero) replaces the world's file: a compaction catalogues every voxel map, and the
    /// untouched ones (the 2,000 pre-placed asteroids of Octahedron, nearly all of them) are their world file.
    /// An immutable storage is renamed per entity at Init, so its journal never keyed on the builder's name.
    /// </summary>
    public bool TrySelectAsteroidBase(
        MyObjectBuilder_EntityBase builder,
        out IMyStorage storage,
        out long tailSequence
    )
    {
        storage = null;
        tailSequence = -1;
        if (
            builder is not MyObjectBuilder_VoxelMap map
            || !map.MutableStorage
            || string.IsNullOrWhiteSpace(map.StorageName)
            || MySession.Static?.Ready == true
            || !m_bases.TryGetValue(map.StorageName, out BaseState basis)
            || basis.TailSequence <= 0
        )
            return false;
        byte[] bytes = VerifiedBaseBytes(map.StorageName, ref basis);
        MyStorageBase loaded = MyStorageBase.Load(bytes, out bool oldFormat);
        if (oldFormat || loaded == null)
        {
            loaded?.Close();
            throw new InvalidDataException(
                "Catalogued voxel base does not load for asteroid " + map.StorageName
            );
        }

        storage = loaded;
        tailSequence = basis.TailSequence;
        return true;
    }

    /// <summary>
    /// The bytes of a storage's catalogued base, fetched into this node's root when another node holds it,
    /// checked against the catalogued size and checksum.
    /// </summary>
    private byte[] VerifiedBaseBytes(string storageName, ref BaseState basis)
    {
        // A node only trusts base paths under its own data root. A catalogued path on another
        // node's root is fetched from the holder's control endpoint into this root instead of
        // being read through a shared filesystem that production topologies do not have.
        if (!IsUnderRoot(basis.Path))
        {
            string fetched = FetchBase(
                storageName,
                basis,
                canFallback: Path.IsPathFullyQualified(basis.Path) && File.Exists(basis.Path)
            );
            if (fetched != null)
                m_bases[storageName] = basis = basis with { Path = fetched };
            else if (Path.IsPathFullyQualified(basis.Path) && File.Exists(basis.Path))
                Console.WriteLine(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "[ClusterPlugin] voxel_base foreign_path_fallback=true storage={0} version={1} path={2}",
                        storageName,
                        basis.BaseVersion,
                        basis.Path
                    )
                );
        }
        if (!Path.IsPathFullyQualified(basis.Path) || !File.Exists(basis.Path))
            throw new InvalidDataException("Catalogued voxel base is unavailable: " + basis.Path);

        byte[] bytes = File.ReadAllBytes(basis.Path);
        if (
            bytes.LongLength != basis.SizeBytes
            || !Convert
                .ToHexString(SHA256.HashData(bytes))
                .Equals(basis.Checksum, StringComparison.OrdinalIgnoreCase)
        )
            throw new InvalidDataException("Catalogued voxel base is corrupt: " + basis.Path);
        return bytes;
    }

    public void CommitBase(string storageName, long tailSequence, MyVoxelMap asteroid = null)
    {
        if (tailSequence < 0)
            return;
        m_applied[storageName] = tailSequence;
        if (asteroid != null)
        {
            m_appliedInstance[storageName] = new WeakReference<MyVoxelBase>(asteroid);
            m_cuts.AddBase(storageName, tailSequence);
        }
        BaseState basis = m_bases[storageName];
        Console.WriteLine(
            string.Format(
                CultureInfo.InvariantCulture,
                "[ClusterPlugin] voxel_catalog base_installed=true storage={0} version={1} tail={2}",
                storageName,
                basis.BaseVersion,
                tailSequence
            )
        );
    }

    /// <summary>
    /// Records that a range changed, to be captured once it stops changing.
    /// <para>
    /// Reading the range here, from the notification, is a race: a hand drill cuts through
    /// <c>CutOutShapeWithPropertiesAsync</c>, so the write is still in flight when the range-changed notification
    /// arrives. A read taken then can catch a partly-written range, and because the notification for that range has
    /// already fired, nothing re-covers the remainder - the replicas are handed a snapshot the owning node never
    /// held, and diverge from it permanently. Ranges are therefore unioned here and captured in
    /// <see cref="FlushDirty"/> once two consecutive reads agree.
    /// </para>
    /// </summary>
    public void Observe(
        MyVoxelBase planet,
        Vector3I min,
        Vector3I max,
        MyStorageDataTypeFlags flags
    )
    {
        if (m_applying || planet?.Storage == null || string.IsNullOrWhiteSpace(planet.StorageName))
            return;
        // The notification understates the write by one voxel on every side.
        // MyVoxelGenerator.CutOutShapeWithProperties caches and writes the range [minCorner-1, maxCorner+1] with
        // notify:false and later raises NotifyChanged(minCorner, maxCorner) - the inner box only - while
        // RemoveSmallVoxelsUsingChachedVoxels zeroes isolated small voxels across the whole cached window,
        // including that outer shell. A shell cell it clears is written to this node's storage but never notified,
        // so an unpadded capture publishes a journal that replays to different content than the origin holds:
        // the exact stable site1 divergence, node2 and the WA agreeing with each other against the owning node.
        min -= 1;
        max += 1;
        // Clamped here rather than only in FlushDirty: the flush retires a range only when the stored bounds equal
        // the clamped bounds it read, so an out-of-bounds range would republish forever instead of settling.
        planet.Storage.ClampVoxelCoord(ref min);
        planet.Storage.ClampVoxelCoord(ref max);
        m_storages.TryAdd(planet.StorageName, 0);
        lock (m_dirty)
        {
            if (!m_dirty.TryGetValue(planet.StorageName, out List<DirtyRange> ranges))
                m_dirty[planet.StorageName] = ranges = new List<DirtyRange>();
            // Merge only into a range this one is genuinely near. A planet sees changes far from any drill - world
            // generation, physics prefetch - and folding those into one box would grow it to planet scale, which
            // both blows up the read buffer and publishes megabytes of untouched voxels.
            foreach (DirtyRange candidate in ranges)
            {
                Vector3I mergedMin = Vector3I.Min(candidate.Min, min);
                Vector3I mergedMax = Vector3I.Max(candidate.Max, max);
                if (Volume(mergedMin, mergedMax) > MaxDirtyVoxels)
                    continue;
                if (candidate.Min != mergedMin || candidate.Max != mergedMax)
                    candidate.PublishedHash = null;
                candidate.Min = mergedMin;
                candidate.Max = mergedMax;
                candidate.Flags |= flags;
                candidate.Hash = null;
                return;
            }
            ranges.Add(
                new DirtyRange
                {
                    Min = min,
                    Max = max,
                    Flags = flags,
                }
            );
            // Too many disjoint ranges to track: force the oldest out rather than growing without bound.
            if (ranges.Count > MaxDirtyRanges)
                ranges[0].Ticks = MaxDirtyTicks;
        }
    }

    private static long Volume(Vector3I min, Vector3I max) =>
        (long)(max.X - min.X + 1) * (max.Y - min.Y + 1) * (max.Z - min.Z + 1);

    /// <summary>
    /// Captures every range that has settled, and any that has waited too long. Runs on the game thread.
    /// <para>
    /// "Settled" is two consecutive reads with the same content, which is what makes the published snapshot one the
    /// owning node actually held. Continuous drilling never settles, so a range is also published once it has waited
    /// <see cref="MaxDirtyTicks"/> - that snapshot may be mid-write, but the range stays dirty and the *last* entry
    /// for it normally settles. An incoming overlap ends that wait early. Its write
    /// would destroy the local snapshot before the next read. So does the flip of a unit: with <paramref name="near"/>,
    /// voxel boxes per storage, only the ranges that meet them are captured, and published settled or not.
    /// </para>
    /// </summary>
    private void FlushDirty(
        VoxelJournalCodec.Entry overwrite = null,
        IReadOnlyDictionary<string, BoundingBoxI[]> near = null
    )
    {
        (string Storage, DirtyRange Range)[] pending;
        lock (m_dirty)
        {
            if (overwrite != null)
            {
                if (!m_dirty.TryGetValue(overwrite.StorageName, out var ranges))
                    return;
                pending = ranges
                    .Where(range => VoxelJournalCoverage.Overlaps(overwrite, range.Min, range.Max))
                    .Select(range => (overwrite.StorageName, range))
                    .ToArray();
            }
            else
                pending = m_dirty
                    .SelectMany(entry =>
                        entry
                            .Value.Where(range =>
                                near == null
                                || near.TryGetValue(entry.Key, out BoundingBoxI[] boxes)
                                    && boxes.Any(box =>
                                        VoxelCuts.Overlap(box, range.Min, range.Max)
                                    )
                            )
                            .Select(range => (entry.Key, range))
                    )
                    .ToArray();
        }
        foreach ((string storage, DirtyRange dirty) in pending)
        {
            MyVoxelBase voxel = MySession.Static?.VoxelMaps.TryGetVoxelMapByName(storage);
            if (voxel?.Storage == null)
                continue;
            if (ClusterRuntime.IsWorldAuthority && voxel is MyVoxelMap && !IsCompactable(voxel))
                continue;
            Vector3I min,
                max;
            MyStorageDataTypeFlags flags;
            string expected,
                published;
            int ticks;
            // The notification can arrive on a worker thread, so read the range's identity under the lock and
            // verify it is still the same afterwards: a union that lands mid-read must not be retired away.
            lock (m_dirty)
            {
                min = dirty.Min;
                max = dirty.Max;
                flags = dirty.Flags;
                expected = dirty.Hash;
                published = dirty.PublishedHash;
                ticks = dirty.Ticks;
            }
            voxel.Storage.ClampVoxelCoord(ref min);
            voxel.Storage.ClampVoxelCoord(ref max);
            MyStorageData data = new(MyStorageDataTypeFlags.ContentAndMaterial);
            data.Resize(min, max);
            voxel.Storage.ReadRange(data, MyStorageDataTypeFlags.ContentAndMaterial, 0, min, max);
            int count = data.Size3D.Size;
            byte[] content = data[MyStorageDataTypeEnum.Content].AsSpan(0, count).ToArray();
            byte[] material = data[MyStorageDataTypeEnum.Material].AsSpan(0, count).ToArray();
            string hash =
                Convert.ToHexString(SHA256.HashData(content))
                + Convert.ToHexString(SHA256.HashData(material));
            bool settled = expected != null && hash == expected;
            // The capture is published after the foreign write. Merged, it keeps both cuts instead of undoing
            // the foreign one across the whole range.
            if (overwrite != null)
                VoxelJournalCoverage.KeepBothCuts(min, max, content, material, overwrite);
            bool due =
                settled
                || ticks >= MaxDirtyTicks
                || count >= MaxDirtyVoxels
                || overwrite != null
                || near != null;
            // An unsettled snapshot published early may already have won a sequence. Repeating it under
            // another id could overwrite a later edit from a different node.
            if (due && hash != published)
            {
                var entry = new VoxelJournalCodec.Entry(
                    Guid.NewGuid(),
                    ClusterRuntime.AuthorityGeneration,
                    0,
                    storage,
                    min,
                    max,
                    flags,
                    content,
                    material
                );
                if (ClusterRuntime.IsWorldAuthority)
                {
                    Append(entry, apply: false);
                    if (voxel is MyVoxelMap)
                        m_appliedInstance[storage] = new WeakReference<MyVoxelBase>(voxel);
                }
                else
                    EnqueueLive(entry, "planet edit");
            }
            lock (m_dirty)
            {
                bool tracked =
                    m_dirty.TryGetValue(storage, out List<DirtyRange> ranges)
                    && ranges.Contains(dirty);
                bool intact =
                    tracked && dirty.Min == min && dirty.Max == max && dirty.Hash == expected;
                // The next read after an overlapping apply would capture the incoming
                // write as our own. Retire this snapshot before replacing its content.
                if ((settled || overwrite != null) && intact)
                {
                    ranges.Remove(dirty);
                    if (ranges.Count == 0)
                        m_dirty.Remove(storage);
                }
                // Published early: keep the range and let it settle before it retires.
                else if (due && intact)
                {
                    dirty.Hash = hash;
                    dirty.PublishedHash = hash;
                    dirty.Ticks = 0;
                }
                else if (intact)
                {
                    dirty.Hash = hash;
                    dirty.Ticks = ticks + 1;
                }
            }
        }
    }

    private sealed class DirtyRange
    {
        public Vector3I Min;
        public Vector3I Max;
        public MyStorageDataTypeFlags Flags;
        public string Hash;
        public string PublishedHash;
        public int Ticks;
    }

    public void ObserveCutoutSphere(
        MyVoxelBase voxel,
        Vector3D center,
        float radius,
        bool createDebris,
        bool damage
    )
    {
        if (
            m_applying
            || voxel?.RootVoxel is not MyPlanet planet
            || string.IsNullOrWhiteSpace(planet.StorageName)
        )
            return;
        var entry = new VoxelJournalCodec.Entry(
            Guid.NewGuid(),
            ClusterRuntime.AuthorityGeneration,
            0,
            planet.StorageName,
            default,
            default,
            default,
            Array.Empty<byte>(),
            Array.Empty<byte>(),
            VoxelJournalCodec.EntryKind.CutoutSphere,
            m_node,
            center,
            radius,
            createDebris,
            damage
        );
        m_storages.TryAdd(planet.StorageName, 0);
        if (ClusterRuntime.IsWorldAuthority)
            Append(entry, apply: false);
        else
            Enqueue(entry, "cutout broadcast");
    }

    /// <summary>
    /// Enqueues an entry produced from this node's own live storage, recording its operation id so the fetch-back
    /// does not re-write it. Recorded before the send and rolled back if the send is refused, so a lost edit never
    /// leaves a phantom entry in the set.
    /// </summary>
    private void EnqueueLive(VoxelJournalCodec.Entry entry, string what)
    {
        m_liveSelfEdits[entry.OperationId] = (
            m_applied.GetValueOrDefault(entry.StorageName),
            entry.StorageName
        );
        m_cuts.Add(entry, 0);
        try
        {
            Enqueue(entry, what);
        }
        catch
        {
            m_cuts.Answer(entry, -1);
            m_liveSelfEdits.TryRemove(entry.OperationId, out _);
            throw;
        }
    }

    /// <summary>
    /// SE-2445: the Registry fenced this node's epoch. The voxel outbox is dropped like the World Authority commands
    /// (SE-2366): sent, its edits would reach the world after the takeover rolled the grids back.
    /// </summary>
    public void FenceOutbox(string reason)
    {
        if (m_outbox == null || m_outbox.Fenced)
            return;
        int dropped = m_outbox.Fence();
        Interlocked.Add(ref m_epochFenced, dropped);
        Console.WriteLine(
            "[ClusterPlugin] voxel_outbox fenced: dropped "
                + dropped
                + " entr"
                + (dropped == 1 ? "y" : "ies")
                + " ("
                + SecretRedactor.Redact(reason)
                + ")"
        );
    }

    /// <summary>
    /// Persists an entry to the durable outbox. This runs <em>after</em> the storage has already been written - the
    /// vanilla seam is a range-changed notification - so a lost entry is not a refused edit, it is a local edit
    /// the replicas will never see, and the owning node diverges permanently and silently. The disk write is what
    /// makes the edit survive a crash before the sync loop delivers it; only a storage failure loses it, loudly.
    /// </summary>
    private void Enqueue(VoxelJournalCodec.Entry entry, string what)
    {
        try
        {
            m_outbox.Add(
                VoxelJournalCodec.Write(entry),
                Interlocked.Read(ref ClusterRuntime.RegistryNodeEpoch)
            );
        }
        catch (Exception exception)
        {
            Interlocked.Increment(ref m_outboxDrops);
            throw new InvalidOperationException(
                "Voxel journal outbox could not persist an applied "
                    + what
                    + " and this node has diverged",
                exception
            );
        }
    }

    public void Update()
    {
        if (MySession.Static?.Ready != true)
            return;
        foreach (MyVoxelBase voxel in MySession.Static.VoxelMaps.Instances)
        {
            if (string.IsNullOrWhiteSpace(voxel.StorageName) || voxel != voxel.RootVoxel)
                continue;
            if (voxel is MyPlanet)
            {
                m_storages.TryAdd(voxel.StorageName, 0);
                continue;
            }
            // Asteroids have no vanilla seam; the public RangeChanged event carries the same
            // notification, and the m_applying guard in Observe suppresses journal replays.
            if (voxel is MyVoxelMap && !m_subscribed.TryGetValue(voxel, out object _))
            {
                m_subscribed.Add(voxel, null);
                voxel.RangeChanged += AsteroidRangeChanged;
                if (NeedsReplay(voxel))
                {
                    m_installing.TryAdd(voxel.StorageName, null);
                    m_replaying[voxel.StorageName] = Rewind;
                }
                m_storages.TryAdd(voxel.StorageName, 0);
            }
        }
        Volatile.Write(ref m_sweptReadySession, true);
        MaterializeCataloguedAsteroids();
        ReplayAppearedStorages();
        // A queued slice is already due next frame; one slice per frame.
        if (!m_applyQueued)
            ApplySlice();
        LogCatchUp();
        // After the inbound applies, so a captured snapshot reflects the newest local state.
        FlushDirty();
        if (ClusterRuntime.IsWorldAuthority)
        {
            VoxelResetService.Update(this, m_root);
            CompactionTick();
        }
    }

    /// <summary>
    /// SE-1946, game thread: applies queued entries until the slice has used its budget (at least one entry), then,
    /// while entries are left, queues the next slice for the next frame. A dormant node (dormant.hz, 4 Hz) would
    /// get four slices a second, so the catch-up keeps it awake: a fresh node replays its journal before it serves
    /// (WaitForCatchUp), and that wait is bounded.
    /// </summary>
    private void ApplySlice()
    {
        if (m_inbound.IsEmpty)
            return;
        // SE-2326: before it serves nothing plays on this node, so a catch-up applies in larger slices.
        double budgetMs = ClusterConfig.GetInt(
            ClusterRuntime.IsServing ? "voxel.applyMs" : "voxel.applyCatchUpMs"
        );
        long start = Stopwatch.GetTimestamp();
        long limit = start + (long)(budgetMs * Stopwatch.Frequency / 1000);
        long last = start;
        CatchUpRun run = m_run ??= new CatchUpRun();
        while (m_inbound.TryDequeue(out VoxelJournalCodec.Entry entry))
        {
            Apply(entry);
            Interlocked.Increment(ref m_appliedSinceStart);
            long now = Stopwatch.GetTimestamp();
            double ms = (now - last) * 1000.0 / Stopwatch.Frequency;
            last = now;
            run.Entries++;
            run.Storages[entry.StorageName] = run.Storages.TryGetValue(
                entry.StorageName,
                out (int Entries, double Ms) storage
            )
                ? (storage.Entries + 1, storage.Ms + ms)
                : (1, ms);
            if (now >= limit)
                break;
        }
        HitchRecorder.Add(HitchRecorder.Bucket.VoxelJournal, start);
        double sliceMs = (last - start) * 1000.0 / Stopwatch.Frequency;
        run.ApplyMs += sliceMs;
        run.Slices++;
        run.MaxSliceMs = Math.Max(run.MaxSliceMs, sliceMs);
        run.LastTick = Environment.TickCount64;
        if (m_inbound.IsEmpty)
            return;
        ClusterRuntime.Wake(5);
        m_applyQueued = true;
        MySandboxGame.Static.Invoke(
            () =>
            {
                m_applyQueued = false;
                if (MySession.Static?.Ready == true)
                    ApplySlice();
            },
            "VoxelJournalApply"
        );
    }

    /// <summary>
    /// SE-1946, game thread: one line per catch-up of at least <see cref="CatchUpLogEntries"/> entries, once the queue
    /// has stayed empty for <see cref="CatchUpQuietMs"/>: entries, apply time, slices, and the storages that took the
    /// most time. The old count-paced replay printed nothing, so its frame trains could not be told apart.
    /// </summary>
    private void LogCatchUp()
    {
        CatchUpRun run = m_run;
        if (
            run == null
            || m_applyQueued
            || !m_inbound.IsEmpty
            || Environment.TickCount64 - run.LastTick < CatchUpQuietMs
        )
            return;
        m_run = null;
        if (run.Entries < CatchUpLogEntries)
            return;
        Console.WriteLine(
            string.Format(
                CultureInfo.InvariantCulture,
                "[ClusterPlugin] voxel_journal catch_up entries={0} apply_ms={1:F0} slices={2} max_slice_ms={3:F1} wall_s={4:F1} storages={5} top={6}",
                run.Entries,
                run.ApplyMs,
                run.Slices,
                run.MaxSliceMs,
                (run.LastTick - run.StartTick) / 1000.0,
                run.Storages.Count,
                string.Join(
                    ",",
                    run.Storages.OrderByDescending(item => item.Value.Ms)
                        .Take(5)
                        .Select(item =>
                            string.Format(
                                CultureInfo.InvariantCulture,
                                "{0}:{1}:{2:F0}ms",
                                item.Key,
                                item.Value.Entries,
                                item.Value.Ms
                            )
                        )
                )
            )
        );
    }

    private bool NeedsReplay(MyVoxelBase voxel)
    {
        string storage = voxel.StorageName;
        bool? same = m_appliedInstance.TryGetValue(storage, out var reference)
            ? reference.TryGetTarget(out var applied) && ReferenceEquals(applied, voxel)
            : null;
        return VoxelReplayPolicy.NeedsReplay(m_skippedStorages.ContainsKey(storage), same)
            || (
                same == null
                && m_bases.TryGetValue(storage, out var basis)
                && basis.TailSequence > 0
            );
    }

    private BaseState LatestBase(string storage)
    {
        using JsonDocument catalog = ClusterRuntime.Get(
            m_http,
            m_gateway + "/registry/voxel-bases"
        );
        return catalog
            .RootElement.EnumerateArray()
            .Where(item => item.GetProperty("StorageName").GetString() == storage)
            .Select(ParseBase)
            .OrderByDescending(b => b.BaseVersion)
            .FirstOrDefault();
    }

    // Compaction can advance the catalog after startup. Fetch and verify off the game thread.
    private (BaseState, MyStorageBase) PrepareReplay(string storage)
    {
        BaseState basis = LatestBase(storage);
        if (
            m_bases.TryGetValue(storage, out var known)
            && (basis == null || basis.BaseVersion < known.BaseVersion)
        )
            throw new InvalidDataException("Catalog lost a known asteroid base");
        if (basis == null || basis.TailSequence == 0)
            return (basis, null);
        string local =
            FetchBase(storage, basis, canFallback: false)
            ?? throw new InvalidDataException("Asteroid base unavailable");
        var loaded =
            LoadBase(storage, basis with { Path = local })
            ?? throw new InvalidDataException("Invalid asteroid base");
        try
        {
            if (LatestBase(storage) != basis)
                throw new InvalidDataException("Asteroid base changed during load");
            return (basis with { Path = local }, loaded);
        }
        catch
        {
            loaded.Close();
            throw;
        }
    }

    // A replica refetches from the new watermark. The authority owns the durable
    // journal, so put its retained suffix back through the normal frame budget.
    private long QueueAuthorityReplay(string storage, long from, long was)
    {
        lock (m_lock)
        {
            m_entries.TryGetValue(storage, out var journal);
            var suffix = VoxelReplayPolicy.Retained(
                from,
                was,
                journal?.Values.AsEnumerable() ?? []
            );
            foreach (var entry in suffix)
                m_inbound.Enqueue(entry);
            return suffix.Length == 0 ? from : suffix[^1].Sequence;
        }
    }

    private const int MaxInstalls = 8;

    private void ReplayAppearedStorages()
    {
        if (m_installing.IsEmpty)
            return;
        // Each install blocks its thread; a node that takes over many units has many asteroids to install. The bases that
        // failed go last: their holder is down and they would keep the slots from the others.
        var installs = m_installing.ToArray();
        int running = installs.Count(x => x.Value is { IsCompleted: false });
        foreach (
            var (storage, task) in installs.OrderBy(x =>
                m_baseFetchFailed.TryGetValue(x.Key, out long at) ? at : long.MinValue
            )
        )
        {
            if (task == null)
            {
                if (MySession.Static.VoxelMaps.TryGetVoxelMapByName(storage)?.Storage == null)
                {
                    m_installing.TryRemove(storage, out _);
                    m_replaying.TryRemove(storage, out _);
                    continue;
                }
                if (
                    running < MaxInstalls
                    && (
                        !m_baseFetchFailed.TryGetValue(storage, out long failed)
                        || Environment.TickCount64 - failed
                            >= VoxelReplayPolicy.RetryMs(
                                m_unusableBases.GetValueOrDefault(storage)?.Failures ?? 0
                            )
                    )
                )
                {
                    running++;
                    m_installing[storage] = Task.Factory.StartNew(
                        () => PrepareReplay(storage),
                        CancellationToken.None,
                        TaskCreationOptions.LongRunning,
                        TaskScheduler.Default
                    );
                }
                continue;
            }
            if (!task.IsCompleted)
                continue;
            var voxel = MySession.Static.VoxelMaps.TryGetVoxelMapByName(storage) as MyVoxelMap;
            MyStorageBase loaded = null;
            try
            {
                var result = task.GetAwaiter().GetResult();
                loaded = result.Loaded;
                if (voxel?.Storage == null || !NeedsReplay(voxel))
                {
                    m_installing.TryRemove(storage, out _);
                    m_replaying.TryRemove(storage, out _);
                    continue;
                }
                long from = VoxelReplayPolicy.ReplayFrom(result.Basis?.TailSequence);
                long was = m_applied.GetValueOrDefault(storage);
                if (m_bases.TryGetValue(storage, out var current) && current.TailSequence > from)
                    throw new InvalidDataException("Asteroid base changed during install");
                if (loaded != null)
                {
                    IMyStorage previous = voxel.Storage;
                    if (previous.Size != loaded.Size)
                        throw new InvalidDataException(
                            "Regenerated asteroid and base have different sizes"
                        );
                    m_applying = true;
                    try
                    {
                        voxel.Storage = loaded;
                        loaded = null;
                        voxel.ContentChanged = true;
                        ReplicationClientViewPatch.MarkVoxelStale(voxel);
                    }
                    finally
                    {
                        m_applying = false;
                    }
                    if (!previous.Shared)
                        previous.Close();
                    m_bases[storage] = result.Basis;
                    m_cuts.AddBase(storage, from);
                }
                if (ClusterRuntime.IsWorldAuthority)
                    m_replaying[storage] = QueueAuthorityReplay(storage, from, was);
                m_unusableBases.Remove(storage);
                bool skipped = m_skippedStorages.TryRemove(storage, out _);
                m_appliedInstance[storage] = new WeakReference<MyVoxelBase>(voxel);
                m_applied[storage] = from;
                if (!ClusterRuntime.IsWorldAuthority)
                    m_replaying[storage] = Rewind;
                m_installing.TryRemove(storage, out _);
                if (!ClusterRuntime.IsWorldAuthority)
                    m_syncWake.Set();
                else if (m_replaying[storage] == from)
                    m_replaying.TryRemove(storage, out _);
                Interlocked.Increment(ref m_storageReplays);
                string reason = skipped ? "generated_after_skip" : "regenerated";
                Console.WriteLine(
                    $"[ClusterPlugin] voxel_journal storage_replay=true storage={storage} reason={reason} from={from} was={was}"
                );
            }
            catch (Exception exception)
            {
                m_installing[storage] = null;
                m_baseFetchFailed[storage] = Environment.TickCount64;
                NoteFailedInstall(storage, exception);
                Console.WriteLine(
                    $"[ClusterPlugin] voxel_journal replay_failed=true storage={storage} error={SecretRedactor.Redact(exception.Message)}"
                );
            }
            finally
            {
                loaded?.Close();
            }
        }
    }

    public string Status()
    {
        int retainedCutouts,
            retainedEntries,
            retainedStubs;
        long retainedBytes,
            retainedDiskBytes;
        lock (m_lock)
        {
            VoxelJournalCodec.Entry[] all = m_entries
                .Values.SelectMany(entries => entries.Values)
                .ToArray();
            retainedCutouts = all.Count(entry =>
                entry.Kind == VoxelJournalCodec.EntryKind.CutoutSphere && !IsSuperseded(entry)
            );
            retainedEntries = all.Length;
            retainedStubs = all.Count(IsSuperseded);
            retainedBytes = all.Sum(PayloadBytes);
            retainedDiskBytes = all.Sum(entry => (long)entry.StoredBytes);
        }
        return JsonSerializer.Serialize(
            new
            {
                cutoutRelays = Interlocked.Read(ref m_cutoutRelays),
                // SE-2326: what this node's journal fetches cost: responses, bytes on the wire and inflated, and the
                // milliseconds voxel.fetchBytesPerSecond held them back.
                fetchResponses = Interlocked.Read(ref m_fetchResponses),
                fetchWireBytes = Interlocked.Read(ref m_fetchWireBytes),
                fetchRawBytes = Interlocked.Read(ref m_fetchRawBytes),
                fetchPacedMs = Interlocked.Read(ref m_fetchPacedMs),
                // SE-2326: how far this replica is behind the World Authority, and whether that holds it back.
                lagEntries = Interlocked.Read(ref m_lagEntries),
                behind = Behind,
                // SE-1893, World Authority: the retained journal (stubs included), its payload bytes, and the
                // superseded stubs among the entries.
                retainedEntries,
                retainedBytes,
                retainedDiskBytes,
                lastCompactionAgeSeconds = LastCompactionAge(),
                retainedStubs,
                supersededEntries = Interlocked.Read(ref m_supersededEntries),
                rangeWrites = Interlocked.Read(ref m_rangeWrites),
                coalesced = Interlocked.Read(ref m_coalesced),
                compaction = CompactionStatus(),
                retainedCutouts,
                // A lane asserting convergence needs to tell "not replicated yet" from "never will be": anything but
                // zero drops means this node holds an edit the cluster will never see.
                outboundQueued = m_outbox?.Count ?? 0,
                outboundRetrying = m_headRetrying ? 1 : 0,
                outboxDrops = Interlocked.Read(ref m_outboxDrops),
                epochFenced = Interlocked.Read(ref m_epochFenced),
                truncatedEntries = Interlocked.Read(ref m_truncatedEntries),
                unknownStorageSkips = Interlocked.Read(ref m_unknownStorageSkips),
                storageReplays = Interlocked.Read(ref m_storageReplays),
                replaying = m_replaying.Count,
                // Own live edits not yet fetched back. Should settle to zero once the journal round-trips; a stuck
                // non-zero means this node's own edits are not returning and it will not fold them into its base.
                liveSelfPending = m_liveSelfEdits.Count,
                dirtyRanges = DirtyCount(),
                fence = FenceStatus(),
                applied = m_applied
                    .OrderBy(item => item.Key, StringComparer.Ordinal)
                    .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal),
            }
        );
    }

    private int DirtyCount()
    {
        lock (m_dirty)
            return m_dirty.Values.Sum(ranges => ranges.Count);
    }

    public VoxelJournalCodec.Entry Accept(byte[] bytes, string node = null, long epoch = 0)
    {
        if (!ClusterRuntime.IsWorldAuthority)
            throw new InvalidOperationException("This node is not the World Authority");
        VoxelJournalCodec.Entry entry = VoxelJournalCodec.Read(bytes);
        if (entry.IsReset)
            throw new InvalidDataException("Only the World Authority may reset voxels");
        if (!ClusterRuntime.AcceptAuthorityMessage(entry.AuthorityGeneration))
            throw new InvalidOperationException("Voxel journal authority generation is fenced");
        // SE-2445: an entry of an epoch the Registry has as Dead belongs to a timeline the takeover rolled back.
        if (m_epochFence.Refuses(node, epoch))
        {
            Interlocked.Increment(ref m_epochFenced);
            throw new VoxelEpochFencedException(node, epoch);
        }
        // A recovery tail sampled while this append is outstanding must wait for its result.
        lock (m_lock)
            m_pendingAppends[entry.StorageName] =
                m_pendingAppends.GetValueOrDefault(entry.StorageName) + 1;
        try
        {
            // Chaos-test knob: hold the append in flight BEFORE the durable write so a lane can kill the
            // WA mid-mutation deterministically. Zero in production traffic.
            int testDelay = Volatile.Read(ref m_testDelayMilliseconds);
            if (testDelay > 0)
            {
                Interlocked.Increment(ref m_testHeldCount);
                Thread.Sleep(testDelay);
            }
            return Append(entry, apply: true);
        }
        finally
        {
            lock (m_lock)
                if (--m_pendingAppends[entry.StorageName] == 0)
                    m_pendingAppends.Remove(entry.StorageName);
        }
    }

    public static object ConfigureTestDelay(int milliseconds)
    {
        if (!ClusterRuntime.IsWorldAuthority)
            throw new InvalidOperationException(
                "The voxel append delay is a World Authority chaos knob"
            );
        if (milliseconds is < 0 or > 60000)
            throw new ArgumentOutOfRangeException(nameof(milliseconds));
        Interlocked.Exchange(ref m_testDelayMilliseconds, milliseconds);
        return TestDelayStatus();
    }

    public static object TestDelayStatus() =>
        new
        {
            delayMs = Volatile.Read(ref m_testDelayMilliseconds),
            held = Volatile.Read(ref m_testHeldCount),
        };

    private static int m_testDelayMilliseconds;
    private static int m_testHeldCount;

    /// <summary>
    /// Test knob, World Authority: waits between writing a compacted base and registering it, so a test can land
    /// journal reports inside that window. 0 turns it off.
    /// </summary>
    public static object ConfigureTestRegisterDelay(int milliseconds)
    {
        if (!ClusterRuntime.IsWorldAuthority)
            throw new InvalidOperationException(
                "The voxel base register delay is a World Authority chaos knob"
            );
        if (milliseconds is < 0 or > 10000)
            throw new ArgumentOutOfRangeException(nameof(milliseconds));
        Interlocked.Exchange(ref m_testRegisterDelayMilliseconds, milliseconds);
        return new { delayMs = milliseconds };
    }

    private static int m_testRegisterDelayMilliseconds;

    /// <summary>
    /// WA-5 total-order evidence: every retained journal entry for a storage, in sequence order.
    /// Works on any role - a replica's retained window must list the shared operation ids in the
    /// SAME sequence order the WA assigned, which is what makes the order total.
    /// </summary>
    public string EntriesFor(string storage)
    {
        VoxelJournalCodec.Entry[] snapshot;
        lock (m_lock)
        {
            if (
                !m_entries.TryGetValue(
                    storage,
                    out SortedDictionary<long, VoxelJournalCodec.Entry> entries
                )
            )
                return "[]";
            snapshot = entries.Values.ToArray();
        }
        return JsonSerializer.Serialize(
            snapshot
                .Select(Hydrate)
                .Select(entry => new
                {
                    sequence = entry.Sequence,
                    operationId = entry.OperationId,
                    kind = entry.Kind.ToString(),
                    reset = entry.IsReset,
                    payloadBytes = PayloadBytes(entry),
                    min = new[] { entry.Min.X, entry.Min.Y, entry.Min.Z },
                    max = new[] { entry.Max.X, entry.Max.Y, entry.Max.Z },
                    hash = entry.Kind == VoxelJournalCodec.EntryKind.Range
                        ? Convert.ToHexString(
                            SHA256.HashData([.. entry.Content, .. entry.Material])
                        )
                        : null,
                })
                .ToList()
        );
    }

    public byte[] Next(string storage, long after)
    {
        if (!ClusterRuntime.IsWorldAuthority)
            throw new InvalidOperationException("This node is not the World Authority");
        lock (m_lock)
        {
            if (
                !m_entries.TryGetValue(
                    storage,
                    out SortedDictionary<long, VoxelJournalCodec.Entry> entries
                )
            )
                return null;
            VoxelJournalCodec.Entry entry = entries.Values.FirstOrDefault(value =>
                value.Sequence > after
            );
            return entry == null
                ? null
                : VoxelJournalCodec.Write(
                    Hydrate(entry) with
                    {
                        AuthorityGeneration = ClusterRuntime.AuthorityGeneration,
                    }
                );
        }
    }

    /// <summary>First four bytes of a batched journal fetch (<see cref="NextBatch"/>), unlike any entry's magic.</summary>
    private const uint BatchMagic = 0x3142_4A56; // "VJB1"

    /// <summary>Bytes a batched fetch answers with at most (one entry always fits, however large).</summary>
    private const int MaxBatchBytes = 8 * 1024 * 1024;

    /// <summary>
    /// SE-1946: up to <paramref name="max"/> entries after <paramref name="after"/>: <see cref="BatchMagic"/>, then
    /// each entry as a little-endian int32 length and the encoded entry; null when there is none. A node fetched one entry per GET, so replaying a
    /// journal of thousands of entries took thousands of round trips, and each one scanned the storage's entries
    /// under the lock. A World Authority from before this answers the same GET (it ignores max) with one entry.
    /// </summary>
    public byte[] NextBatch(string storage, long after, int max, bool compressedRanges = false)
    {
        if (!ClusterRuntime.IsWorldAuthority)
            throw new InvalidOperationException("This node is not the World Authority");
        VoxelJournalCodec.Entry[] batch;
        long generation;
        lock (m_lock)
        {
            if (
                !m_entries.TryGetValue(
                    storage,
                    out SortedDictionary<long, VoxelJournalCodec.Entry> entries
                )
            )
                return null;
            batch = entries
                .Values.SkipWhile(value => value.Sequence <= after)
                .Take(Math.Max(1, max))
                .ToArray();
            generation = ClusterRuntime.AuthorityGeneration;
        }
        if (batch.Length == 0)
            return null;
        using MemoryStream body = new();
        using BinaryWriter writer = new(body);
        writer.Write(BatchMagic);
        long raw = 4;
        foreach (VoxelJournalCodec.Entry entry in batch)
        {
            // Bound the *decoded* batch too. An 8 MiB batch of compressed, uniform ranges
            // could otherwise allocate more than a gigabyte on every fetching node.
            if (raw > 4 && raw + 4 + entry.StoredBytes + entry.SavedBytes > MaxBatchBytes)
                break;
            byte[] encoded;
            if (compressedRanges && entry.SavedBytes > 0)
            {
                encoded = ReadFile(entry);
                VoxelJournalCodec.StampGeneration(encoded, generation);
                raw += 4 + encoded.Length + entry.SavedBytes;
            }
            else
            {
                encoded = VoxelJournalCodec.Write(
                    Hydrate(entry) with
                    {
                        AuthorityGeneration = generation,
                    },
                    compressedRanges,
                    out int plainBytes
                );
                raw += 4 + plainBytes;
            }
            writer.Write(encoded.Length);
            writer.Write(encoded);
        }
        writer.Flush();
        return body.ToArray();
    }

    /// <summary>The entries of a batched fetch body, or the single entry a World Authority without batches sends.</summary>
    internal static List<VoxelJournalCodec.Entry> ReadFetched(byte[] body)
    {
        List<VoxelJournalCodec.Entry> entries = new();
        if (body.Length < 4 || BitConverter.ToUInt32(body, 0) != BatchMagic)
        {
            entries.Add(VoxelJournalCodec.Read(body));
            return entries;
        }
        int offset = 4;
        while (offset < body.Length)
        {
            if (body.Length - offset < 4)
                throw new InvalidDataException("Truncated voxel journal batch");
            int length = BitConverter.ToInt32(body, offset);
            offset += 4;
            if (length <= 0 || length > body.Length - offset)
                throw new InvalidDataException("Truncated voxel journal batch");
            entries.Add(VoxelJournalCodec.Read(body.AsSpan(offset, length).ToArray()));
            offset += length;
        }
        return entries;
    }

    /// <summary>
    /// #1404: the highest held sequence of every storage with retained entries, and the version of that table; null
    /// when <paramref name="version"/> is still current. One request per replica pass replaces one GET per tracked
    /// storage: on Octahedron that was ~2,008 storages per node, 4 of them with entries, 32.7k requests/s into the
    /// World Authority. A storage missing from the table has nothing to fetch, which is what the per-storage 204 said.
    /// </summary>
    public string Tails(string version)
    {
        if (!ClusterRuntime.IsWorldAuthority)
            throw new InvalidOperationException("This node is not the World Authority");
        lock (m_lock)
        {
            long generation = ClusterRuntime.AuthorityGeneration;
            string current =
                s_tailsProcess
                + "."
                + generation.ToString(CultureInfo.InvariantCulture)
                + "."
                + m_tailsVersion.ToString(CultureInfo.InvariantCulture);
            if (current == version && m_pendingAppends.Count == 0)
                return null;
            return JsonSerializer.Serialize(
                new
                {
                    version = current,
                    pending = m_pendingAppends.Keys,
                    generation,
                    tails = m_entries
                        .Where(item => item.Value.Count > 0)
                        .ToDictionary(
                            item => item.Key,
                            item => item.Value.Keys.Max(),
                            StringComparer.Ordinal
                        ),
                }
            );
        }
    }

    /// <summary>
    /// The admin trigger: compacts every voxel map of the session at once, on the game thread, and answers each
    /// storage's base and how many entries it cut. The nightly run (<see cref="CompactionTick"/>) does the same work
    /// one storage per frame, with the file writes and registry calls off the game thread.
    /// </summary>
    public string Compact()
    {
        if (!ClusterRuntime.IsWorldAuthority)
            throw new InvalidOperationException("This node is not the World Authority");
        if (m_compaction != null)
            throw new InvalidOperationException("A scheduled voxel compaction is running");
        NoteRun(DateTimeOffset.UtcNow);
        List<(Snapshot Snapshot, BaseState Basis)> persisted = MySession
            .Static.VoxelMaps.Instances.Where(IsCompactable)
            .GroupBy(voxel => voxel.StorageName, StringComparer.Ordinal)
            .Select(group => TakeSnapshot(group.First()))
            .Select(snapshot => (snapshot, Persist(snapshot)))
            .ToList();
        // After every base is catalogued: see FinishCompaction.
        Watermarks watermarks = FetchWatermarks();
        string result = JsonSerializer.Serialize(
            persisted.Select(item => new
            {
                storage = item.Snapshot.Storage,
                baseVersion = item.Basis.BaseVersion,
                tailSequence = item.Snapshot.Sequence,
                path = item.Basis.Path,
                bytes = item.Basis.SizeBytes,
                checksum = item.Basis.Checksum,
                truncated = TruncateJournal(
                    item.Snapshot.Storage,
                    item.Snapshot.Sequence,
                    watermarks
                ).Removed,
            })
        );
        if (watermarks != null)
            NoteSuccess();
        return result;
    }

    private bool IsCompactable(MyVoxelBase voxel) =>
        (voxel is MyPlanet || voxel is MyVoxelMap)
        && voxel == voxel.RootVoxel
        && !string.IsNullOrWhiteSpace(voxel.StorageName)
        && (voxel is not MyVoxelMap || !NeedsReplay(voxel))
        && CanSnapshot(voxel.StorageName);

    private bool CanSnapshot(string name) =>
        VoxelCompactionPolicy.CanSnapshot(
            m_skippedStorages.ContainsKey(name),
            m_replaying.ContainsKey(name)
        );

    /// <summary>A storage's tail on the World Authority and its saved content at that tail, or the base that already holds it.</summary>
    private sealed record Snapshot(
        string Storage,
        long Sequence,
        byte[] Bytes,
        BaseState Reused,
        double SaveMs
    );

    /// <summary>Game thread: the storage's applied tail and its content there. A base at that tail is reused, without a save.</summary>
    private Snapshot TakeSnapshot(MyVoxelBase voxel)
    {
        long start = Stopwatch.GetTimestamp();
        lock (m_lock)
        {
            long sequence = m_applied.GetValueOrDefault(voxel.StorageName);
            if (
                m_bases.TryGetValue(voxel.StorageName, out BaseState current)
                && current.TailSequence == sequence
            )
            {
                m_pendingWatermarks[voxel.StorageName] = 0;
                return new Snapshot(voxel.StorageName, sequence, null, current, 0);
            }
            voxel.Storage.Save(out byte[] bytes);
            return new Snapshot(
                voxel.StorageName,
                sequence,
                bytes,
                null,
                (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency
            );
        }
    }

    /// <summary>
    /// Any thread: writes a snapshot as the storage's newest base and registers it in the catalog. The base before it
    /// stays, for a node that started before this one was catalogued; older ones are deleted, as nothing selects them.
    /// </summary>
    private BaseState Persist(Snapshot snapshot)
    {
        if (snapshot.Reused != null)
            return snapshot.Reused;
        string storage = snapshot.Storage;
        long sequence = snapshot.Sequence;
        byte[] bytes = snapshot.Bytes;
        string directory = Path.Combine(m_root, "base", StorageMap(storage));
        Directory.CreateDirectory(directory);
        // The directory name is a hash, so a catalog rebuild scanning surviving roots cannot recover
        // the storage name from the path alone; the manifest is its only name source.
        string manifest = Path.Combine(directory, "storage-name.txt");
        if (!File.Exists(manifest))
            File.WriteAllText(manifest, storage);
        string path = Path.Combine(
            directory,
            "base-" + sequence.ToString("D20", CultureInfo.InvariantCulture) + ".vx2"
        );
        string temporary = path + ".tmp";
        using (
            FileStream stream = new(temporary, FileMode.Create, FileAccess.Write, FileShare.None)
        )
        {
            stream.Write(bytes);
            stream.Flush(true);
        }
        File.Move(temporary, path, overwrite: true);
        string checksum = Convert.ToHexString(SHA256.HashData(bytes));
        int registerDelay = Volatile.Read(ref m_testRegisterDelayMilliseconds);
        if (registerDelay > 0)
            Thread.Sleep(registerDelay);
        RegisterBase(storage, sequence, sequence, path, bytes.Length, checksum);
        BaseState basis = new(sequence, sequence, path, bytes.Length, checksum);
        m_bases[storage] = basis;
        foreach (
            string old in Directory
                .EnumerateFiles(directory, "base-*.vx2")
                .OrderByDescending(value => value, StringComparer.Ordinal)
                .Skip(2)
        )
            try
            {
                File.Delete(old);
            }
            catch (Exception exception)
            {
                Console.WriteLine(
                    "[ClusterPlugin] voxel_compact old_base_delete_failed=true path="
                        + old
                        + " error="
                        + exception.Message
                );
            }
        return basis;
    }

    private static string StorageMap(string storage) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(storage)));

    /// <summary>The Gateway's nodes and the voxel watermarks they reported in their current epoch, at one moment.</summary>
    private sealed record Watermarks(
        List<VoxelCompactionPolicy.Consumer> Nodes,
        Dictionary<string, Dictionary<string, (long Epoch, long Applied)>> Reported
    );

    /// <summary>Off the game thread; null when the Gateway can't be read, and then nothing is truncated.</summary>
    private Watermarks FetchWatermarks()
    {
        try
        {
            using JsonDocument nodes = ClusterRuntime.Get(m_http, m_gateway + "/registry/nodes");
            using JsonDocument replicas = ClusterRuntime.Get(
                m_http,
                m_gateway + "/registry/voxel-replicas"
            );
            Dictionary<string, Dictionary<string, (long, long)>> reported = new(
                StringComparer.Ordinal
            );
            foreach (JsonElement row in replicas.RootElement.EnumerateArray())
            {
                string storage = row.GetProperty("StorageName").GetString();
                if (!reported.TryGetValue(storage, out Dictionary<string, (long, long)> rows))
                    reported[storage] = rows = new(StringComparer.Ordinal);
                rows[row.GetProperty("Node").GetString()] = (
                    row.GetProperty("Epoch").GetInt64(),
                    row.GetProperty("Applied").GetInt64()
                );
            }
            // The registry serializes enums as numbers: Role 0 is Regular, State 0 is Active.
            List<VoxelCompactionPolicy.Consumer> consumers = nodes
                .RootElement.EnumerateArray()
                .Select(node => new VoxelCompactionPolicy.Consumer(
                    node.GetProperty("Node").GetString(),
                    node.GetProperty("Epoch").GetInt64(),
                    node.GetProperty("Role").GetInt32() == 0,
                    node.GetProperty("State").GetInt32() == 0
                ))
                .ToList();
            return new Watermarks(consumers, reported);
        }
        catch (Exception exception)
        {
            // Truncating too little is always safe; truncating on guesswork is not. Keep everything this round.
            Console.WriteLine(
                "[ClusterPlugin] voxel_journal truncation_skipped=true error="
                    + SecretRedactor.Redact(exception.Message)
            );
            return null;
        }
    }

    /// <summary>
    /// Deletes journal entries no consumer can still need after a compaction catalogued a base at
    /// <paramref name="tail"/>: up to the minimum of the tail and every active regular node's reported applied
    /// watermark, with a node that has not reported counting as zero (<see cref="VoxelCompactionPolicy.Cut"/>).
    /// New consumers always start from the newest catalogued base, whose tail is at or above any cut taken here.
    /// Operation ids of truncated entries stay in the durable operation log, so a re-sent ancient edit still
    /// deduplicates instead of re-appending old content under a fresh sequence.
    /// </summary>
    private (int Removed, long Bytes, long Cut, string[] Blockers) TruncateJournal(
        string storage,
        long tail,
        Watermarks watermarks
    )
    {
        if (watermarks == null)
            return (0, 0, 0, Array.Empty<string>());
        (long cut, string[] blockers) = VoxelCompactionPolicy.Cut(
            tail,
            watermarks.Nodes,
            watermarks.Reported.TryGetValue(
                storage,
                out Dictionary<string, (long Epoch, long Applied)> rows
            )
                ? rows
                : new Dictionary<string, (long Epoch, long Applied)>()
        );
        List<VoxelJournalCodec.Entry> removed = new();
        lock (m_lock)
        {
            if (
                cut <= 0
                || !m_entries.TryGetValue(
                    storage,
                    out SortedDictionary<long, VoxelJournalCodec.Entry> entries
                )
            )
                return (0, 0, cut, blockers);
            foreach (VoxelJournalCodec.Entry entry in entries.Values)
            {
                if (entry.Sequence > cut)
                    break;
                removed.Add(entry);
            }
            foreach (VoxelJournalCodec.Entry entry in removed)
                entries.Remove(entry.Sequence);
            if (removed.Count > 0)
                m_tailsVersion++;
        }
        foreach (VoxelJournalCodec.Entry entry in removed)
            DeleteFile(entry);
        long bytes = removed.Sum(PayloadBytes);
        if (removed.Count > 0)
        {
            Interlocked.Add(ref m_truncatedEntries, removed.Count);
            Console.WriteLine(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "[ClusterPlugin] voxel_journal truncated={0} storage={1} cut={2} bytes={3}",
                    removed.Count,
                    storage,
                    cut,
                    bytes
                )
            );
        }
        return (removed.Count, bytes, cut, blockers);
    }

    /// <summary>
    /// SE-1893: one nightly compaction. The game thread saves its storages one per frame (<see cref="Pending"/>); the
    /// compaction thread writes and registers each base and cuts its journal (<see cref="Saved"/>). Counters are
    /// written by the compaction thread only, except <see cref="SaveMs"/> and <see cref="MaxSaveMs"/>.
    /// </summary>
    private sealed class CompactionRun
    {
        public readonly long StartTick = Environment.TickCount64;
        public readonly DateTimeOffset Started = DateTimeOffset.UtcNow;
        public readonly Queue<string> Pending;
        public readonly int Storages;
        public bool BySize;
        public readonly int EntriesBefore;
        public readonly long BytesBefore;
        public readonly BlockingCollection<Snapshot> Saved = new();
        public double SaveMs;
        public double MaxSaveMs;
        public string MaxSaveStorage;
        public int Bases;
        public int Truncated;
        public long TruncatedBytes;
        public int Failed;
        public readonly Dictionary<string, long> Blocked = new(StringComparer.Ordinal);
        public readonly Dictionary<string, int> Blockers = new(StringComparer.Ordinal);

        public CompactionRun(Queue<string> pending, int entries, long bytes)
        {
            Pending = pending;
            Storages = pending.Count;
            EntriesBefore = entries;
            BytesBefore = bytes;
        }
    }

    // Keep the run until the worker has registered the bases. A size check must not
    // start a second save while the first one is still writing the same base.
    private volatile CompactionRun m_compaction;
    private readonly int m_startupEntries;
    private long m_nextSizeCheck;
    private readonly ConcurrentDictionary<string, long> m_retry = new(StringComparer.Ordinal);
    private int m_retrying;

    // From the save until RegisterBase returns. The Registry refuses a base whose tail is behind the journal tail
    // the catalog already reported, so the catalog holds a storage's report until its new base is registered.
    private readonly ConcurrentDictionary<string, byte> m_persisting = new(StringComparer.Ordinal);

    // A storage whose base failed to persist waits voxel.compactRetrySeconds before the next size run saves it.
    private readonly ConcurrentDictionary<string, long> m_persistBackoff = new(
        StringComparer.Ordinal
    );
    private DateTimeOffset m_nextCompaction = DateTimeOffset.MaxValue;
    private string m_compactionConfig;
    private DateTimeOffset m_lastCompactionStart = DateTimeOffset.MinValue;
    private string m_lastCompaction;
    private long m_compactionRuns;

    private object CompactionStatus() =>
        ClusterRuntime.IsWorldAuthority
            ? new
            {
                running = m_compaction != null,
                runs = Interlocked.Read(ref m_compactionRuns),
                next = m_nextCompaction == DateTimeOffset.MaxValue
                    ? null
                    : m_nextCompaction.ToString("O", CultureInfo.InvariantCulture),
                retrying = m_retry.Count,
                last = m_lastCompaction,
            }
            : null;

    /// <summary>
    /// World Authority, game thread, every update: starts the nightly compaction when it is due and saves the next
    /// storage of a running one. The schedule is read again whenever its config changes.
    /// </summary>
    private void CompactionTick()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string at = ClusterConfig.Get("voxel.compactAt");
        string zone = ClusterConfig.Get("voxel.compactTimeZone");
        int every = ClusterConfig.GetInt("voxel.compactEverySeconds");
        int catchUp = ClusterConfig.GetInt("voxel.compactCatchUpSeconds");
        string config =
            at
            + "|"
            + zone
            + "|"
            + every.ToString(CultureInfo.InvariantCulture)
            + "|"
            + catchUp.ToString(CultureInfo.InvariantCulture);
        if (config != m_compactionConfig)
        {
            m_compactionConfig = config;
            m_nextCompaction = NextCompaction(now, at, zone, every, catchUp);
        }
        // The size limit can already be exceeded on disk at startup. Wait for the loaded
        // prefix or replay alone could trigger repeated partial saves of the same planet.
        if (Interlocked.Read(ref m_appliedSinceStart) < m_startupEntries)
            return;
        CompactionRun run = m_compaction;
        if (run != null)
        {
            if (!run.Saved.IsAddingCompleted)
                SaveNextStorage(run);
            return;
        }
        if (now >= m_nextCompaction)
        {
            m_lastCompactionStart = now;
            NoteRun(now);
            m_nextCompaction = NextCompaction(now, at, zone, every, catchUp);
            StartCompaction();
        }
        else if (Environment.TickCount64 >= m_nextSizeCheck)
        {
            m_nextSizeCheck = Environment.TickCount64 + 1000;
            CheckJournalSize();
        }
    }

    private void CheckJournalSize()
    {
        int maxBytes = ClusterConfig.GetInt("voxel.compactBytes");
        int maxEntries = ClusterConfig.GetInt("voxel.compactEntries");
        if (maxBytes == 0 && maxEntries == 0)
            return;
        HashSet<string> due = new(StringComparer.Ordinal);
        lock (m_lock)
        {
            foreach (var (name, journal) in m_entries)
            {
                if (
                    journal.Count == 0
                    || !CanSnapshot(name)
                    || m_persistBackoff.TryGetValue(name, out long until)
                        && Environment.TickCount64 < until
                )
                    continue;
                // A slow replica can hold a cut indefinitely. Count only new entries past
                // that base or the same blocked planet would be saved every second.
                long held = m_retry.GetValueOrDefault(name);
                long applied = m_applied.GetValueOrDefault(name);
                int count = 0;
                long bytes = 0;
                foreach (var entry in journal.Values)
                {
                    if (entry.Sequence > applied)
                        break;
                    if (entry.Sequence <= held)
                        continue;
                    bytes += entry.StoredBytes;
                    if (VoxelCompactionPolicy.DueBySize(bytes, ++count, maxBytes, maxEntries))
                    {
                        due.Add(name);
                        break;
                    }
                }
            }
        }
        if (due.Count > 0)
            StartCompaction(due);
    }

    private DateTimeOffset NextCompaction(
        DateTimeOffset now,
        string at,
        string zone,
        int every,
        int catchUp
    )
    {
        try
        {
            DateTimeOffset? last = LastRun();
            DateTimeOffset next =
                every > 0
                    ? (
                        m_lastCompactionStart == DateTimeOffset.MinValue
                            ? now
                            : m_lastCompactionStart
                    ).AddSeconds(every)
                : VoxelCompactionPolicy.ParseTimeOfDay(at) is TimeSpan time
                    ? VoxelCompactionPolicy.NextDailyOrMissed(
                        now,
                        time,
                        VoxelCompactionPolicy.Zone(zone),
                        last,
                        catchUp > 0 ? TimeSpan.FromSeconds(catchUp) : null
                    )
                : DateTimeOffset.MaxValue;
            Console.WriteLine(
                "[ClusterPlugin] voxel_compact next="
                    + (
                        next == DateTimeOffset.MaxValue
                            ? "never"
                            : next.ToString("O", CultureInfo.InvariantCulture)
                    )
                    + " at="
                    + at
                    + " zone="
                    + zone
                    + " every_s="
                    + every.ToString(CultureInfo.InvariantCulture)
                    + " last="
                    + (last?.ToString("O", CultureInfo.InvariantCulture) ?? "-")
                    + " catch_up_s="
                    + catchUp.ToString(CultureInfo.InvariantCulture)
            );
            return next;
        }
        catch (Exception exception)
        {
            Console.WriteLine(
                "[ClusterPlugin] voxel_compact schedule_invalid=true at="
                    + at
                    + " zone="
                    + zone
                    + " error="
                    + exception.Message
            );
            return DateTimeOffset.MaxValue;
        }
    }

    /// <summary>SE-2726: when the last compaction started, kept over restarts so a run missed while the WA was down is caught up.</summary>
    private string LastRunPath => Path.Combine(m_root, "last-compaction");

    private DateTimeOffset? m_lastRun;
    private bool m_lastRunRead;

    private DateTimeOffset? LastRun()
    {
        if (!m_lastRunRead)
        {
            m_lastRunRead = true;
            m_lastRun = ReadRun(LastRunPath);
        }
        return m_lastRun;
    }

    private static DateTimeOffset? ReadRun(string path)
    {
        try
        {
            if (
                File.Exists(path)
                && DateTimeOffset.TryParse(
                    File.ReadAllText(path).Trim(),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal,
                    out DateTimeOffset read
                )
            )
                return read;
        }
        catch (Exception exception)
        {
            Console.WriteLine(
                "[ClusterPlugin] voxel_compact last_read_failed=true error="
                    + SecretRedactor.Redact(exception.Message)
            );
        }
        return null;
    }

    private long m_lastSuccessful;
    private string LastSuccessfulPath => Path.Combine(m_root, "last-successful-compaction");

    private long? LastCompactionAge()
    {
        long last = Interlocked.Read(ref m_lastSuccessful);
        return last == 0 ? null : Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - last);
    }

    private void NoteSuccess()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (WriteRun(LastSuccessfulPath, now))
            Interlocked.Exchange(ref m_lastSuccessful, now.ToUnixTimeSeconds());
    }

    private void NoteRun(DateTimeOffset now)
    {
        m_lastRun = now;
        m_lastRunRead = true;
        WriteRun(LastRunPath, now);
    }

    private static bool WriteRun(string path, DateTimeOffset now)
    {
        try
        {
            string temp = path + ".tmp";
            using (FileStream stream = new(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(
                    System.Text.Encoding.UTF8.GetBytes(
                        now.ToString("O", CultureInfo.InvariantCulture)
                    )
                );
                stream.Flush(true);
            }
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception exception)
        {
            Console.WriteLine(
                "[ClusterPlugin] voxel_compact last_write_failed=true error="
                    + SecretRedactor.Redact(exception.Message)
            );
            return false;
        }
    }

    /// <summary>Game thread: queues every storage of the session that has journal entries, and starts its compaction thread.</summary>
    private void StartCompaction(HashSet<string> due = null)
    {
        HashSet<string> held = new(
            MySession
                .Static.VoxelMaps.Instances.Where(IsCompactable)
                .Select(voxel => voxel.StorageName),
            StringComparer.Ordinal
        );
        Queue<string> pending = new();
        int entries = 0;
        long bytes = 0;
        lock (m_lock)
            foreach (
                KeyValuePair<
                    string,
                    SortedDictionary<long, VoxelJournalCodec.Entry>
                > storage in m_entries.OrderBy(item => item.Key, StringComparer.Ordinal)
            )
            {
                if (
                    storage.Value.Count == 0
                    || !held.Contains(storage.Key)
                    || (due != null && !due.Contains(storage.Key))
                )
                    continue;
                pending.Enqueue(storage.Key);
                entries += storage.Value.Count;
                bytes += storage.Value.Values.Sum(PayloadBytes);
            }
        if (due != null && pending.Count == 0)
            return;
        CompactionRun run = new(pending, entries, bytes) { BySize = due != null };
        Interlocked.Increment(ref m_compactionRuns);
        Console.WriteLine(
            string.Format(
                CultureInfo.InvariantCulture,
                "[ClusterPlugin] voxel_compact start=true storages={0} entries={1} bytes={2} trigger={3}",
                run.Storages,
                entries,
                bytes,
                run.BySize ? "size" : "schedule"
            )
        );
        m_compaction = run;
        new Thread(() => FinishCompaction(run))
        {
            IsBackground = true,
            Name = "ClusterVoxelCompact",
        }.Start();
    }

    /// <summary>Game thread: saves the next queued storage, one per frame, and hands it to the compaction thread.</summary>
    private void SaveNextStorage(CompactionRun run)
    {
        if (run.Pending.Count == 0)
        {
            run.Saved.CompleteAdding();
            return;
        }
        string storage = run.Pending.Dequeue();
        MyVoxelBase voxel = MySession.Static.VoxelMaps.TryGetVoxelMapByName(storage);
        if (voxel == null || !IsCompactable(voxel) || voxel.Storage == null)
            return;
        long start = Stopwatch.GetTimestamp();
        m_persisting[storage] = 0;
        Snapshot snapshot;
        try
        {
            snapshot = TakeSnapshot(voxel);
        }
        catch
        {
            m_persisting.TryRemove(storage, out _);
            throw;
        }
        HitchRecorder.Add(HitchRecorder.Bucket.VoxelCompact, start);
        if (voxel is MyPlanet)
            Console.WriteLine(
                FormattableString.Invariant(
                    $"[ClusterPlugin] voxel_compact storage={storage} save_ms={snapshot.SaveMs:F1} reused={snapshot.Reused != null}"
                )
            );
        run.SaveMs += snapshot.SaveMs;
        if (snapshot.SaveMs > run.MaxSaveMs)
            (run.MaxSaveMs, run.MaxSaveStorage) = (snapshot.SaveMs, storage);
        run.Saved.Add(snapshot);
    }

    /// <summary>
    /// Compaction thread: writes, registers and truncates each storage the game thread saved, then logs the run. The
    /// storages an active node held back are cut again every <c>voxel.compactRetrySeconds</c> until their journal
    /// reaches the base or the next run starts.
    /// </summary>
    private void FinishCompaction(CompactionRun run)
    {
        List<(string Storage, long Tail)> persisted = new();
        foreach (Snapshot snapshot in run.Saved.GetConsumingEnumerable())
        {
            try
            {
                BaseState basis = Persist(snapshot);
                if (snapshot.Reused == null)
                    run.Bases++;
                persisted.Add((snapshot.Storage, basis.TailSequence));
                m_persistBackoff.TryRemove(snapshot.Storage, out _);
            }
            catch (Exception exception)
            {
                run.Failed++;
                // Without a pause the next size check saves the same storage a second later, a multi-second
                // game thread hitch each time on a planet, for as long as the cause lasts.
                m_persistBackoff[snapshot.Storage] =
                    Environment.TickCount64
                    + 1000L * Math.Max(1, ClusterConfig.GetInt("voxel.compactRetrySeconds"));
                Console.WriteLine(
                    "[ClusterPlugin] voxel_compact storage_failed=true storage="
                        + snapshot.Storage
                        + " error="
                        + SecretRedactor.Redact(exception.Message)
                );
            }
            finally
            {
                m_persisting.TryRemove(snapshot.Storage, out _);
            }
        }
        // Read the watermarks only once every base of the run is catalogued. A node registers before it reads the
        // catalog, so a node missing from this read starts from these bases, and one in it blocks until it reports.
        // Watermarks read before a base was catalogued could cut entries that a node registering in between still
        // needs, as it would start from the older base.
        Watermarks watermarks = FetchWatermarks();
        foreach ((string storage, long tail) in persisted)
        {
            (int removed, long bytes, long cut, string[] blockers) = TruncateJournal(
                storage,
                tail,
                watermarks
            );
            run.Truncated += removed;
            run.TruncatedBytes += bytes;
            if (cut >= tail)
            {
                m_retry.TryRemove(storage, out _);
                continue;
            }
            m_retry[storage] = tail;
            run.Blocked[storage] = cut;
            foreach (string blocker in blockers)
                run.Blockers[blocker.Split(':')[0]] =
                    run.Blockers.GetValueOrDefault(blocker.Split(':')[0]) + 1;
        }
        int entriesAfter;
        long bytesAfter;
        lock (m_lock)
        {
            entriesAfter = m_entries.Values.Sum(entries => entries.Count);
            bytesAfter = m_entries.Values.Sum(entries => entries.Values.Sum(PayloadBytes));
        }
        m_lastCompaction = string.Format(
            CultureInfo.InvariantCulture,
            "storages={0} bases={1} failed={2} entries_before={3} entries_after={4} bytes_before={5} bytes_after={6} truncated={7} truncated_bytes={8} save_ms={9:F0} max_save_ms={10:F1} max_save_storage={11} wall_s={12:F1} blocked={13} blockers={14} started={15}",
            run.Storages,
            run.Bases,
            run.Failed,
            run.EntriesBefore,
            entriesAfter,
            run.BytesBefore,
            bytesAfter,
            run.Truncated,
            run.TruncatedBytes,
            run.SaveMs,
            run.MaxSaveMs,
            run.MaxSaveStorage ?? "-",
            (Environment.TickCount64 - run.StartTick) / 1000.0,
            run.Blocked.Count,
            run.Blockers.Count == 0
                ? "-"
                : string.Join(
                    ",",
                    run.Blockers.OrderByDescending(item => item.Value)
                        .Select(item => item.Key + ":" + item.Value)
                ),
            run.Started.ToString("O", CultureInfo.InvariantCulture)
        );
        Console.WriteLine("[ClusterPlugin] voxel_compact done=true " + m_lastCompaction);
        if (!run.BySize && persisted.Count == run.Storages && watermarks != null)
            NoteSuccess();
        m_compaction = null;
        // A later size run can add blocked storages while this thread waits. Keep
        // their retry deadlines independent of new compactions on other storages.
        while (!m_retry.IsEmpty && Interlocked.Exchange(ref m_retrying, 1) == 0)
        {
            RetryTruncation();
            Volatile.Write(ref m_retrying, 0);
        }
    }

    /// <summary>Compaction thread: cuts the held-back storages again until each reaches its base.</summary>
    private void RetryTruncation()
    {
        while (!m_retry.IsEmpty)
        {
            Thread.Sleep(1000 * Math.Max(1, ClusterConfig.GetInt("voxel.compactRetrySeconds")));
            // Snapshot the targets before polling. A newer base registered during the poll
            // may have new consumers that these watermarks know nothing about.
            var targets = m_retry.ToArray();
            Watermarks watermarks = FetchWatermarks();
            int truncated = 0;
            Dictionary<string, int> blockers = new(StringComparer.Ordinal);
            foreach (KeyValuePair<string, long> storage in targets)
            {
                long tail = storage.Value;
                (int removed, _, long cut, string[] held) = TruncateJournal(
                    storage.Key,
                    tail,
                    watermarks
                );
                truncated += removed;
                if (watermarks != null && cut >= tail)
                    m_retry.TryRemove(storage);
                foreach (string blocker in held)
                    blockers[blocker.Split(':')[0]] =
                        blockers.GetValueOrDefault(blocker.Split(':')[0]) + 1;
            }
            Console.WriteLine(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "[ClusterPlugin] voxel_compact retry=true truncated={0} still_blocked={1} blockers={2}",
                    truncated,
                    m_retry.Count,
                    blockers.Count == 0
                        ? "-"
                        : string.Join(",", blockers.Select(item => item.Key + ":" + item.Value))
                )
            );
        }
    }

    /// <summary>
    /// SE-3067: from here on this World Authority writes and deletes no journal entry: a swap closed it, and its
    /// successor copies the journal. A node whose append is refused keeps it in its outbox and sends it to the successor.
    /// </summary>
    internal void Seal()
    {
        lock (m_lock)
            m_sealed = true;
    }

    // Written under m_lock.
    private volatile bool m_sealed;

    private VoxelJournalCodec.Entry Append(
        VoxelJournalCodec.Entry proposed,
        bool apply,
        bool trackEdit = true
    )
    {
        VoxelJournalCodec.Entry entry,
            index;
        lock (m_lock)
        {
            if (m_sealed)
                throw new InvalidOperationException(
                    "The voxel journal is sealed for the next World Authority"
                );
            if (m_operations.Contains(proposed.OperationId))
                // A re-sent operation whose entry was already truncated is fully applied everywhere - that is what
                // made the truncation safe - so acknowledging it with the proposal itself loses nothing.
                return m_entries
                        .Values.SelectMany(value => value.Values)
                        .SingleOrDefault(value => value.OperationId == proposed.OperationId)
                    ?? proposed;
            if (
                !m_entries.TryGetValue(
                    proposed.StorageName,
                    out SortedDictionary<long, VoxelJournalCodec.Entry> entries
                )
            )
                m_entries[proposed.StorageName] = entries = new();
            long sequence = VoxelJournalCodec.NextSequence(
                entries.Keys.DefaultIfEmpty(0).Max(),
                // A compacted procedural asteroid may still be absent on this authority.
                Math.Max(
                    m_applied.GetValueOrDefault(proposed.StorageName),
                    m_bases.GetValueOrDefault(proposed.StorageName)?.TailSequence ?? 0
                )
            );
            entry = proposed with
            {
                AuthorityGeneration = ClusterRuntime.AuthorityGeneration,
                Sequence = sequence,
            };
            entries[sequence] = index = WriteFile(entry);
            m_tailsVersion++;
            m_operations.Add(entry.OperationId);
            m_operationLog.Write(entry.OperationId.ToByteArray());
            m_operationLog.Flush();
            if (trackEdit)
                TrackEdit(entry, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), seeding: false);
            if (entry.Kind == VoxelJournalCodec.EntryKind.Range && !entry.IsReset)
                SupersedeCovered(entries, entry);
        }
        if (apply)
            m_inbound.Enqueue(index);
        else
        {
            m_applied[entry.StorageName] = entry.Sequence;
            ReportWatermark(entry.StorageName);
        }
        return entry;
    }

    private void Apply(VoxelJournalCodec.Entry entry)
    {
        if (
            !ClusterRuntime.IsWorldAuthority
            && !ClusterRuntime.AcceptAuthorityMessage(entry.AuthorityGeneration)
        )
            return;
        bool installing = m_installing.ContainsKey(entry.StorageName);
        if (installing && !ClusterRuntime.IsWorldAuthority)
            return;
        long previous = m_applied.GetValueOrDefault(entry.StorageName);
        if (
            ClusterRuntime.IsWorldAuthority && m_bases.TryGetValue(entry.StorageName, out var basis)
        )
            previous = Math.Max(previous, basis.TailSequence);
        long expected = previous + 1;
        if (entry.Sequence < expected)
            return;
        // T-0364: fetched before the replay reset the watermark; the sync loop fetches it again in order.
        if (entry.Sequence != expected && m_replaying.ContainsKey(entry.StorageName))
            return;
        MyVoxelBase voxel = MySession.Static.VoxelMaps.TryGetVoxelMapByName(entry.StorageName);
        // An apply slice can see a new map before Update subscribes to it.
        if (!installing && voxel is MyVoxelMap && voxel.Storage != null && NeedsReplay(voxel))
        {
            m_installing.TryAdd(entry.StorageName, null);
            m_replaying[entry.StorageName] = Rewind;
            if (!ClusterRuntime.IsWorldAuthority)
                return;
            installing = true;
        }
        if (entry.Sequence != expected)
            throw new InvalidDataException(
                $"Voxel journal gap for {entry.StorageName}: expected {expected}, got {entry.Sequence}"
            );
        if (installing || voxel?.Storage == null)
        {
            // A storage this node never loaded (a runtime asteroid materialized elsewhere) must not
            // kill the sync loop; the skip is counted so divergence stays visible, and the applied
            // watermark still advances. Late generation will verify and replay the entire suffix.
            Interlocked.Increment(ref m_unknownStorageSkips);
            Console.WriteLine(
                "[ClusterPlugin] voxel_journal unknown_storage_skipped=true storage="
                    + entry.StorageName
                    + " sequence="
                    + entry.Sequence.ToString(CultureInfo.InvariantCulture)
            );
            m_skippedStorages[entry.StorageName] = 0;
            m_applied[entry.StorageName] = entry.Sequence;
            if (ClusterRuntime.IsWorldAuthority && !installing)
                m_replaying.TryRemove(entry.StorageName, out _);
            return;
        }
        // Replay queues the index only. Ranges already in the installed base never need a second disk read.
        entry = Hydrate(entry);
        // T-0364: a replay rebuilds a pristine storage, so this node's own entries are written too, and the
        // client-only cutout relay is not repeated (the range entries carry the content).
        bool replaying = m_replaying.ContainsKey(entry.StorageName);
        m_applying = true;
        try
        {
            if (entry.Kind == VoxelJournalCodec.EntryKind.CutoutSphere)
            {
                // SE-1893: the stub of this node's own edit returns in its place; the edit is settled.
                if (IsSuperseded(entry))
                    m_liveSelfEdits.TryRemove(entry.OperationId, out _);
                if (
                    !replaying
                    && !IsSuperseded(entry)
                    && !string.Equals(entry.OriginNode, m_node, StringComparison.Ordinal)
                )
                {
                    // Clients attached to this node carve the sphere themselves, exactly as the origin's own clients
                    // did. This server's storage is NOT touched: re-executing the carve here would land its write
                    // asynchronously, outside journal order, over range entries that already carried the origin's true
                    // content - which is precisely the replica divergence this relay used to cause. The range entries
                    // that follow the cutout in the journal are the content authority; the relay is client-only.
                    voxel.RootVoxel.ClusterBroadcastVoxelCutoutSphere(
                        entry.Center,
                        entry.Radius,
                        entry.CreateDebris,
                        entry.Damage
                    );
                    Interlocked.Increment(ref m_cutoutRelays);
                }
            }
            else if (ShouldApplyRange(entry, replaying))
            {
                // An overlapping write can arrive between a local notification and its
                // second stable read. Preserve the cut at the preceding watermark.
                if (!replaying && !ClusterRuntime.IsWorldAuthority)
                    FlushDirty(overwrite: entry);
                if (entry.IsReset)
                {
                    DeleteEdits(voxel, entry.Min, entry.Max);
                    if (!replaying && !ClusterRuntime.IsWorldAuthority)
                    {
                        voxel.ClusterBroadcastReset(entry.Min, entry.Max);
                        int size = VoxelResetPolicy.CubeSize;
                        VoxelResetService.RemoveLoose(
                            voxel,
                            VoxelResetPolicy.CubeKey(
                                entry.Min.X / size,
                                entry.Min.Y / size,
                                entry.Min.Z / size
                            )
                        );
                    }
                }
                else
                {
                    MyStorageData data = new(
                        entry.Max - entry.Min + 1,
                        entry.Content,
                        entry.Material
                    );
                    voxel.Storage.WriteRange(
                        data,
                        MyStorageDataTypeFlags.ContentAndMaterial,
                        entry.Min,
                        entry.Max
                    );
                    Interlocked.Increment(ref m_rangeWrites);
                }
                ReplicationClientViewPatch.MarkVoxelStale(voxel);
                lock (m_lock)
                {
                    if (
                        !m_appliedRanges.TryGetValue(
                            entry.StorageName,
                            out List<(long, VRageMath.Vector3I, VRageMath.Vector3I)> boxes
                        )
                    )
                        m_appliedRanges[entry.StorageName] = boxes = new();
                    boxes.Add((entry.Sequence, entry.Min, entry.Max));
                    if (boxes.Count > 256)
                        boxes.RemoveAt(0);
                }
                if (!ClusterRuntime.IsWorldAuthority)
                    m_cuts.Add(entry, entry.Sequence);
            }
        }
        finally
        {
            m_applying = false;
        }
        m_applied[entry.StorageName] = entry.Sequence;
        if (
            ClusterRuntime.IsWorldAuthority
            && m_replaying.TryGetValue(entry.StorageName, out long target)
            && entry.Sequence >= target
        )
            m_replaying.TryRemove(entry.StorageName, out _);
        if (
            !m_appliedInstance.TryGetValue(entry.StorageName, out WeakReference<MyVoxelBase> known)
            || !known.TryGetTarget(out MyVoxelBase knownVoxel)
            || !ReferenceEquals(knownVoxel, voxel)
        )
            m_appliedInstance[entry.StorageName] = new WeakReference<MyVoxelBase>(voxel);
        ReportWatermark(entry.StorageName);
    }

    private bool ShouldApplyRange(VoxelJournalCodec.Entry entry, bool replaying)
    {
        if (!m_liveSelfEdits.TryRemove(entry.OperationId, out var captured) || replaying)
            return true;
        // The drill may have moved on. Only restore a returning snapshot if an
        // earlier journal write has overwritten its box since capture.
        lock (m_lock)
        {
            if (
                !m_appliedRanges.TryGetValue(entry.StorageName, out var boxes)
                || !boxes.Any(box =>
                    box.Sequence > captured.Watermark
                    && box.Sequence < entry.Sequence
                    && VoxelJournalCoverage.Overlaps(entry, box.Min, box.Max)
                )
            )
                return false;
        }
        Console.WriteLine(
            "[ClusterPlugin] voxel self entry re-applied out-of-order operation="
                + entry.OperationId
                + " sequence="
                + entry.Sequence
                + " storage="
                + entry.StorageName
        );
        return true;
    }

    public bool HasBase(string storage) => m_bases.ContainsKey(storage);

    /// <summary>
    /// T-0368, game thread: what a handover needs to know about a storage to carry its replica (VoxelCarryPolicy).
    /// Applied: the journal watermark. Unsettled: the watermark overstates the storage - entries were skipped, or
    /// are being replayed (T-0364). OwnEdits: this node's storage holds an edit that has no journal sequence yet,
    /// so no watermark covers it - a range still dirty, or an entry sent and not fetched back.
    /// </summary>
    public (long Applied, bool Unsettled, bool OwnEdits) CarryState(string storage)
    {
        bool dirty;
        lock (m_dirty)
            dirty = m_dirty.ContainsKey(storage);
        return (
            m_applied.GetValueOrDefault(storage),
            m_skippedStorages.ContainsKey(storage) || m_replaying.ContainsKey(storage),
            dirty || m_liveSelfEdits.Values.Any(edit => edit.Storage == storage)
        );
    }

    /// <summary>
    /// Game thread. A catalogued base whose spec-encoding storage name is absent from the session is
    /// a runtime asteroid this process never saw spawn (restart, replacement WA): re-materialize it
    /// from the base content at its name-encoded position and start the journal at the base tail.
    /// Runs synchronously, so a foreign-held base uses a readable path directly rather than the
    /// blocking fetch; an unreachable base is skipped and retried next update.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> m_baseFetches = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> m_baseFetchFailed = new(
        StringComparer.Ordinal
    );

    private void FetchBaseInBackground(string storage, BaseState basis)
    {
        if (
            m_root == null
            || IsUnderRoot(basis.Path)
            || m_baseFetchFailed.TryGetValue(storage, out long failed)
                && Environment.TickCount64 - failed < 60_000
            || m_baseFetches.Count >= VoxelBaseDownloads.Limit
            || !m_baseFetches.TryAdd(storage, 0)
        )
            return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                string fetched = FetchBase(storage, basis, canFallback: false);
                if (fetched == null)
                    m_baseFetchFailed[storage] = Environment.TickCount64;
                else if (m_bases.TryUpdate(storage, basis with { Path = fetched }, basis))
                    Console.WriteLine(
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "[ClusterPlugin] voxel_base fetched_for_install=true storage={0} version={1}",
                            storage,
                            basis.BaseVersion
                        )
                    );
            }
            catch (Exception exception)
            {
                m_baseFetchFailed[storage] = Environment.TickCount64;
                Console.WriteLine(
                    "[ClusterPlugin] voxel_base fetch_for_install failed storage="
                        + storage
                        + ": "
                        + SecretRedactor.Redact(exception.Message)
                );
            }
            finally
            {
                m_baseFetches.TryRemove(storage, out byte _);
            }
        });
    }

    /// <summary>
    /// Installs each catalogued asteroid base this session lacks. SE-1952: the base is read, verified and loaded off
    /// the game thread (<see cref="StorageBuilds"/>); the frame only adds the entity, and only if the catalog still
    /// names the base that was loaded. Game thread.
    /// </summary>
    private void MaterializeCataloguedAsteroids()
    {
        foreach (KeyValuePair<string, BaseState> pair in m_bases)
        {
            (int Seed, int Radius, VRageMath.Vector3D Position)? spec =
                AsteroidSpawnService.TryParse(pair.Key);
            if (spec == null || MySession.Static.VoxelMaps.TryGetVoxelMapByName(pair.Key) != null)
                continue;
            BaseState basis = pair.Value;
            if (!m_baseBuilds.IsBuilding(pair.Key))
            {
                if (!Path.IsPathFullyQualified(basis.Path) || !File.Exists(basis.Path))
                {
                    // T-0321: a base held on another HOST has no readable path here, ever - retrying the path every
                    // update never installed the asteroid on a remote node. Fetch it into this root off the game
                    // thread; the next update finds it local.
                    FetchBaseInBackground(pair.Key, basis);
                    continue;
                }
                m_baseLoading[pair.Key] = basis;
            }
            MyStorageBase loaded = m_baseBuilds.Poll(pair.Key, () => LoadBase(pair.Key, basis));
            if (loaded == null)
                continue;
            m_baseLoading.TryGetValue(pair.Key, out BaseState from);
            m_baseLoading.Remove(pair.Key);
            if (from != basis)
            {
                // The catalog moved on while it loaded; the next update loads the newer base.
                loaded.Close();
                continue;
            }
            if (!IsUnderRoot(basis.Path))
                Console.WriteLine(
                    "[ClusterPlugin] voxel_base foreign_path_fallback=true storage="
                        + pair.Key
                        + " version="
                        + basis.BaseVersion
                        + " path="
                        + basis.Path
                );
            VRageMath.Vector3D corner =
                spec.Value.Position
                - new VRageMath.Vector3D(loaded.Size.X, loaded.Size.Y, loaded.Size.Z) * 0.5;
            var map = Sandbox.Game.World.MyWorldGenerator.AddVoxelMap(pair.Key, loaded, corner);
            m_appliedInstance.TryAdd(pair.Key, new WeakReference<MyVoxelBase>(map));
            m_applied[pair.Key] = basis.TailSequence;
            Console.WriteLine(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "[ClusterPlugin] voxel_catalog asteroid_installed=true storage={0} version={1} tail={2}",
                    pair.Key,
                    basis.BaseVersion,
                    basis.TailSequence
                )
            );
        }
    }

    private readonly StorageBuilds m_baseBuilds = new StorageBuilds("asteroid base");

    /// <summary>The base each running base build loads (game thread).</summary>
    private readonly Dictionary<string, BaseState> m_baseLoading = new(StringComparer.Ordinal);

    /// <summary>A catalogued base read, verified and loaded; null when it is unreadable, corrupt or old. Any thread.</summary>
    private static MyStorageBase LoadBase(string storage, BaseState basis)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(basis.Path);
        }
        catch (Exception)
        {
            return null;
        }
        if (
            bytes.LongLength != basis.SizeBytes
            || !Convert
                .ToHexString(SHA256.HashData(bytes))
                .Equals(basis.Checksum, StringComparison.OrdinalIgnoreCase)
        )
        {
            Console.WriteLine(
                "[ClusterPlugin] voxel_catalog asteroid_base_corrupt=true storage=" + storage
            );
            return null;
        }
        MyStorageBase loaded = MyStorageBase.Load(bytes, out bool oldFormat);
        if (oldFormat || loaded == null)
        {
            loaded?.Close();
            return null;
        }
        return loaded;
    }

    private void AsteroidRangeChanged(
        MyVoxelBase voxel,
        Vector3I min,
        Vector3I max,
        MyStorageDataTypeFlags flags
    )
    {
        if (voxel is MyPlanet)
            return;
        Observe(voxel, min, max, flags);
    }

    private bool IsUnderRoot(string path) =>
        Path.IsPathFullyQualified(path)
        && Path.GetFullPath(path)
            .StartsWith(m_root + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    /// <summary>
    /// Serves this node's copy of a catalogued voxel base to a peer that does not hold it. Only the
    /// newest base per storage is retained, which is the only one a fresh consumer ever selects.
    /// </summary>
    public byte[] ReadBaseFile(string storage, long version)
    {
        if (
            !m_bases.TryGetValue(storage, out BaseState basis)
            || basis.BaseVersion != version
            || !IsUnderRoot(basis.Path)
            || !File.Exists(basis.Path)
        )
            throw new InvalidOperationException(
                "This node does not hold voxel base " + storage + "/" + version
            );
        return File.ReadAllBytes(basis.Path);
    }

    // A replica loads the world's stored maps synchronously. Stage only the edited
    // catalog heads in parallel while the game loads, with one attempt per file.
    private void PrefetchBases()
    {
        var pending = m_bases
            .Where(pair =>
                pair.Value.TailSequence > 0
                && pair.Value.HolderEndpoint != null
                && !IsUnderRoot(pair.Value.Path)
            )
            .OrderByDescending(pair => pair.Value.SizeBytes);
        var queue = new ConcurrentQueue<KeyValuePair<string, BaseState>>(pending);
        for (int i = 0; i < Math.Min(queue.Count, VoxelBaseDownloads.Limit); i++)
            Task.Run(() =>
            {
                while (queue.TryDequeue(out var pair))
                {
                    if (!m_bases.TryGetValue(pair.Key, out var current) || current != pair.Value)
                        continue;
                    string path = FetchBase(pair.Key, current, canFallback: false, prefetch: true);
                    if (path != null)
                        m_bases.TryUpdate(pair.Key, current with { Path = path }, current);
                }
            });
    }

    private static string HolderEndpoint(JsonElement item) =>
        item.TryGetProperty("HolderEndpoint", out var value)
        && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;

    private string RefreshHolder(string storage, long version)
    {
        using JsonDocument catalog = ClusterRuntime.Get(
            m_http,
            m_gateway + "/registry/voxel-bases"
        );
        foreach (var item in catalog.RootElement.EnumerateArray())
            if (
                item.GetProperty("StorageName").GetString() == storage
                && item.GetProperty("BaseVersion").GetInt64() == version
            )
                return HolderEndpoint(item);
        return null;
    }

    /// <summary>Use the endpoint advertised alongside this exact version once.
    /// On failure recheck the holder, which may have changed during startup.</summary>
    private string FetchBase(
        string storage,
        BaseState basis,
        bool canFallback,
        bool prefetch = false
    )
    {
        string local = LocalBasePath(storage, basis.BaseVersion);
        string endpoint = basis.HolderEndpoint;
        DateTime deadline = DateTime.UtcNow.AddSeconds(45);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                if (
                    m_downloads.Install(
                        local,
                        basis.Checksum,
                        () => InstallBase(storage, basis, local, endpoint)
                    )
                )
                    return local;
                if (canFallback)
                {
                    Console.WriteLine(
                        $"[ClusterPlugin] voxel_base holder_unavailable=true storage={storage} version={basis.BaseVersion}"
                    );
                    return null;
                }
            }
            catch (Exception exception)
            {
                Console.WriteLine(
                    "[ClusterPlugin] voxel_base fetch_failed=true error="
                        + SecretRedactor.Redact(exception.Message)
                );
            }
            if (prefetch)
                break;
            if (endpoint == null)
                Thread.Sleep(2000);
            endpoint = null;
        }
        return null;
    }

    private bool InstallBase(string storage, BaseState basis, string local, string endpoint)
    {
        string directory = Path.GetDirectoryName(local);
        if (VoxelBaseCache.Read(local, basis.SizeBytes, basis.Checksum) != null)
            return true;
        string shared = VoxelBaseCache.FileName(
            Environment.GetEnvironmentVariable("CLUSTER_VOXEL_BASE_CACHE"),
            StorageMap(storage),
            basis.BaseVersion,
            basis.Checksum
        );
        void Install(byte[] bytes)
        {
            Directory.CreateDirectory(directory);
            string manifest = Path.Combine(directory, "storage-name.txt");
            if (!File.Exists(manifest))
                File.WriteAllText(manifest, storage);
            string temporary = local + "." + Guid.NewGuid().ToString("N");
            using (
                FileStream stream = new(
                    temporary,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None
                )
            )
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            File.Move(temporary, local, overwrite: true);
        }
        byte[] hit = VoxelBaseCache.Read(shared, basis.SizeBytes, basis.Checksum);
        if (hit != null)
        {
            Install(hit);
            Console.WriteLine("[ClusterPlugin] voxel_base cache_hit=true storage=" + storage);
            return true;
        }
        endpoint ??= RefreshHolder(storage, basis.BaseVersion);
        if (endpoint == null)
            return false;
        using HttpResponseMessage response = m_baseHttp
            .PostAsync(
                endpoint.TrimEnd('/')
                    + "/cluster/voxel-base-file?version="
                    + basis.BaseVersion.ToString(CultureInfo.InvariantCulture),
                new StringContent(storage)
            )
            .GetAwaiter()
            .GetResult();
        response.EnsureSuccessStatusCode();
        byte[] bytes = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
        if (
            bytes.LongLength != basis.SizeBytes
            || !Convert
                .ToHexString(SHA256.HashData(bytes))
                .Equals(basis.Checksum, StringComparison.OrdinalIgnoreCase)
        )
            throw new InvalidDataException("Fetched voxel base does not match the catalog");
        Install(bytes);
        VoxelBaseCache.Store(shared, bytes);
        Console.WriteLine(
            $"[ClusterPlugin] voxel_base fetched=true storage={storage} version={basis.BaseVersion} bytes={bytes.Length} from={endpoint}"
        );
        return true;
    }

    private string LocalBasePath(string storage, long version) =>
        Path.Combine(
            m_root,
            "base",
            StorageMap(storage),
            "base-" + version.ToString("D20", CultureInfo.InvariantCulture) + ".vx2"
        );

    private void RegisterBase(
        string storage,
        long baseVersion,
        long tailSequence,
        string path,
        long size,
        string checksum
    )
    {
        using JsonDocument ignored = Post(
            BaseRegistrationQuery(storage, baseVersion, tailSequence, path, size, checksum)
        );
        ReportWatermark(storage, baseVersion, tailSequence);
    }

    private static string BaseRegistrationQuery(
        string storage,
        long baseVersion,
        long tailSequence,
        string path,
        long size,
        string checksum
    ) =>
        "/registry/voxel-bases?storage="
        + Uri.EscapeDataString(storage)
        + "&baseVersion="
        + baseVersion.ToString(CultureInfo.InvariantCulture)
        + "&tailSeq="
        + tailSequence.ToString(CultureInfo.InvariantCulture)
        + "&node="
        + Uri.EscapeDataString(
            Environment.GetEnvironmentVariable("CLUSTER_NODE_ID") ?? string.Empty
        )
        + "&epoch="
        + ClusterRuntime.RegistryNodeEpoch.ToString(CultureInfo.InvariantCulture)
        + "&generation="
        + ClusterRuntime.AuthorityGeneration.ToString(CultureInfo.InvariantCulture)
        + "&size="
        + size.ToString(CultureInfo.InvariantCulture)
        + "&checksum="
        + Uri.EscapeDataString(checksum)
        + "&location="
        + Uri.EscapeDataString(path);

    private void ReportWatermark(string storage)
    {
        if (m_bases.ContainsKey(storage))
            m_pendingWatermarks[storage] = 0;
    }

    private void ReportWatermark(string storage, long baseVersion, long tailSequence)
    {
        using JsonDocument ignored = Post(
            "/registry/voxel-journals?storage="
                + Uri.EscapeDataString(storage)
                + "&baseVersion="
                + baseVersion.ToString(CultureInfo.InvariantCulture)
                + "&tailSeq="
                + tailSequence.ToString(CultureInfo.InvariantCulture)
                + "&node="
                + Uri.EscapeDataString(
                    Environment.GetEnvironmentVariable("CLUSTER_NODE_ID") ?? string.Empty
                )
                + "&epoch="
                + ClusterRuntime.RegistryNodeEpoch.ToString(CultureInfo.InvariantCulture)
                + "&generation="
                + ClusterRuntime.AuthorityGeneration.ToString(CultureInfo.InvariantCulture)
        );
    }

    private JsonDocument Post(string path)
    {
        using HttpResponseMessage response = ClusterProtocol
            .ControlBody.PostMetadataAsync(m_http, m_gateway + path)
            .GetAwaiter()
            .GetResult();
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(response.Content.ReadAsStream());
    }

    /// <summary>SE-2393: per storage, the failures in a row and when the report may be tried again.</summary>
    private readonly Dictionary<string, (int Failures, long NextTick)> m_catalogRetry = new(
        StringComparer.Ordinal
    );

    /// <summary>SE-2393: the watermark the Registry refused per storage; the same one is not sent again.</summary>
    private readonly Dictionary<string, (long BaseVersion, long Tail)> m_catalogRefused = new(
        StringComparer.Ordinal
    );

    private void CatalogLoop()
    {
        long adoptAfter = 0;
        while (true)
        {
            if (!m_orphanBases.IsEmpty && Environment.TickCount64 >= adoptAfter)
            {
                AdoptOrphanBases();
                adoptAfter = Environment.TickCount64 + 2000;
            }
            foreach (string storage in m_pendingWatermarks.Keys)
            {
                long now = Environment.TickCount64;
                if (
                    m_catalogRetry.TryGetValue(storage, out var retry) && now < retry.NextTick
                    || !m_pendingWatermarks.TryRemove(storage, out _)
                    || !m_bases.TryGetValue(storage, out BaseState basis)
                )
                    continue;
                long tail = m_applied.GetValueOrDefault(storage);
                long retained;
                lock (m_lock)
                    retained = m_entries.TryGetValue(
                        storage,
                        out SortedDictionary<long, VoxelJournalCodec.Entry> entries
                    )
                        ? entries.Keys.DefaultIfEmpty(0).Max()
                        : 0;
                if (
                    m_persisting.ContainsKey(storage)
                    || m_skippedStorages.ContainsKey(storage)
                    || m_replaying.ContainsKey(storage)
                    || !VoxelCatalogReportPolicy.Ready(tail, basis.TailSequence, retained)
                )
                {
                    // SE-2123: still applying the base or its own journal; asked again on the next pass, without a request.
                    m_pendingWatermarks.TryAdd(storage, 0);
                    continue;
                }
                if (
                    m_catalogRefused.TryGetValue(storage, out var refused)
                    && refused == (basis.BaseVersion, tail)
                )
                    continue;
                try
                {
                    ReportWatermark(storage, basis.BaseVersion, tail);
                    m_catalogRetry.Remove(storage);
                    m_catalogRefused.Remove(storage);
                }
                catch (Exception exception)
                {
                    int? status = (int?)(exception as HttpRequestException)?.StatusCode;
                    string error = SecretRedactor.Redact(exception.Message);
                    if (VoxelCatalogReportPolicy.Retries(status))
                    {
                        int failures = m_catalogRetry.GetValueOrDefault(storage).Failures + 1;
                        m_catalogRetry[storage] = (
                            failures,
                            now + (long)VoxelCatalogReportPolicy.Backoff(failures).TotalMilliseconds
                        );
                        m_pendingWatermarks.TryAdd(storage, 0);
                        if (failures == 1 || failures % 20 == 0)
                            Console.WriteLine(
                                "[ClusterPlugin] voxel_catalog report_failed=true retry=true storage="
                                    + storage
                                    + " failures="
                                    + failures.ToString(CultureInfo.InvariantCulture)
                                    + " error="
                                    + error
                            );
                    }
                    else
                    {
                        // SE-2393: the Registry answers the same until the watermark changes.
                        m_catalogRetry.Remove(storage);
                        m_catalogRefused[storage] = (basis.BaseVersion, tail);
                        Console.WriteLine(
                            "[ClusterPlugin] voxel_catalog report_refused=true storage="
                                + storage
                                + " base="
                                + basis.BaseVersion.ToString(CultureInfo.InvariantCulture)
                                + " tail="
                                + tail.ToString(CultureInfo.InvariantCulture)
                                + " status="
                                + status?.ToString(CultureInfo.InvariantCulture)
                                + " error="
                                + error
                        );
                    }
                }
            }
            Thread.Sleep(250);
        }
    }

    // The game thread may split a batch across frames. No fence or replica
    // report can rely on a skipped write before its replacement is applied.
    private bool Coalescing(string storage, long applied) =>
        m_coalescedThrough.TryGetValue(storage, out var batch)
        && batch.Generation == ClusterRuntime.AuthorityGeneration
        && applied < batch.End;

    private void HoldUntil(string storage, long generation, long end) =>
        m_coalescedThrough.AddOrUpdate(
            storage,
            (generation, end),
            (_, held) => held.Generation == generation && held.End >= end ? held : (generation, end)
        );

    private void PrepareBatch(
        List<VoxelJournalCodec.Entry> entries,
        string storage,
        long generation,
        long cursor
    )
    {
        long cover = 0;
        foreach (var entry in entries)
        {
            if (
                entry.AuthorityGeneration != generation
                || entry.StorageName != storage
                || entry.Sequence != ++cursor
            )
                throw new InvalidDataException("Stale or noncontiguous voxel journal batch");
            cover = Math.Max(cover, CoverOf(entry));
        }
        // A stub the WA made is applied as nothing. Its content arrives with the covering write, which can be in a
        // later batch: hold fences and reports until that write is applied, as for a stub made here.
        if (cover > 0)
            HoldUntil(storage, generation, cover);
        // Only a new replica has no live drill edits to reconcile. In particular
        // a returning self edit can depend on an earlier foreign write.
        if (
            entries.Count < 2
            || ClusterRuntime.IsServing
            || m_drained.ContainsKey(storage)
            || m_replaying.ContainsKey(storage)
            || m_skippedStorages.ContainsKey(storage)
            || !m_liveSelfEdits.IsEmpty
        )
            return;
        int skipped = 0;
        foreach (int i in VoxelJournalCoverage.CoveredOffsets(entries))
        {
            entries[i] = Stub(entries[i]);
            skipped++;
        }
        if (skipped > 0)
        {
            HoldUntil(storage, generation, cursor);
            Interlocked.Add(ref m_coalesced, skipped);
        }
    }

    private void SyncLoop()
    {
        while (true)
        {
            try
            {
                (string endpoint, long generation) = Authority();
                // The node-to-WA chaos partition severs this HTTP path too - packet loss does not
                // pick transports. The enclosing catch treats it like any WA outage: the outbox head
                // stays until acknowledged and everything retries in order after the window.
                if (GlobalStateChannel.IsTestPartitionActive)
                    throw new InvalidOperationException(
                        "Chaos partition active: the World Authority is unreachable"
                    );
                // Journal entries are absolute range writes, so two edits that overlap produce a different result
                // in a different order. A failed POST therefore retries in place - the head file stays until it is
                // acknowledged, and nothing behind it is attempted - so this node's own edits can never reorder
                // against the replicas. Entries left from a previous session sort first and drain the same way;
                // the WA deduplicates by operation id, so a crash between append and acknowledge is harmless.
                foreach ((long id, long epoch, byte[] envelope) in m_outbox.Pending())
                {
                    if (m_outbox.Fenced)
                        break;
                    VoxelJournalCodec.Entry outbound = VoxelJournalCodec.Read(envelope);
                    try
                    {
                        using ByteArrayContent content = new(
                            VoxelJournalCodec.Write(
                                outbound with
                                {
                                    AuthorityGeneration = generation,
                                }
                            )
                        );
                        // SE-2445: who wrote the entry, so the World Authority can refuse a Dead epoch's. An older
                        // World Authority ignores the query.
                        using HttpResponseMessage response = m_http
                            .PostAsync(
                                endpoint
                                    + "/cluster/voxel-journal/append"
                                    + (
                                        epoch > 0
                                            ? "?node="
                                                + Uri.EscapeDataString(m_node)
                                                + "&epoch="
                                                + epoch.ToString(CultureInfo.InvariantCulture)
                                            : ""
                                    ),
                                content
                            )
                            .GetAwaiter()
                            .GetResult();
                        if (response.StatusCode == HttpStatusCode.Conflict)
                        {
                            string refusal = response
                                .Content.ReadAsStringAsync()
                                .GetAwaiter()
                                .GetResult();
                            if (refusal.StartsWith("voxel-epoch-fenced", StringComparison.Ordinal))
                            {
                                // Never accepted, now or later: dropped, so it does not hold up the entries behind it.
                                Interlocked.Increment(ref m_epochFenced);
                                Console.WriteLine(
                                    "[ClusterPlugin] voxel_outbox dropped operation="
                                        + outbound.OperationId
                                        + " storage="
                                        + outbound.StorageName
                                        + ": "
                                        + refusal.Trim()
                                );
                                m_outbox.Acknowledge(id);
                                m_cuts.Answer(outbound, -1);
                                m_liveSelfEdits.TryRemove(outbound.OperationId, out _);
                                continue;
                            }
                        }
                        response.EnsureSuccessStatusCode();
                        m_cuts.Answer(
                            outbound,
                            long.Parse(
                                response
                                    .Content.ReadAsStringAsync()
                                    .GetAwaiter()
                                    .GetResult()
                                    .Trim(),
                                CultureInfo.InvariantCulture
                            )
                        );
                    }
                    catch
                    {
                        m_headRetrying = true;
                        throw;
                    }
                    m_outbox.Acknowledge(id);
                    m_headRetrying = false;
                }
                m_headRetrying = false;
                m_syncFailing = false;
                long pass = Interlocked.Increment(ref m_syncPass);
                Dictionary<string, long> tails = Tails(endpoint, generation);
                if (tails != null)
                    m_recoverySnapshot = new RecoverySnapshot(
                        pass,
                        generation,
                        tails,
                        m_pendingAtRead
                    );
                if (tails != null)
                    Interlocked.Exchange(
                        ref m_lagEntries,
                        m_storages
                            .Keys.Select(storage =>
                                tails.TryGetValue(storage, out long tail)
                                    ? Math.Max(0, tail - m_applied.GetValueOrDefault(storage))
                                    : 0
                            )
                            .Sum()
                    );
                // SE-2727: the storages in parallel, each one in sequence order on one worker. One request per storage after
                // the other costs a round trip each: the first pass of a fresh US region node (200 storages behind, 150-190
                // ms RTT) took about 100 s.
                Parallel.ForEach(
                    m_storages.Keys,
                    new ParallelOptions { MaxDegreeOfParallelism = SyncParallelism },
                    storage => FetchStorage(endpoint, generation, tails, storage)
                );
                // Report how far this node has applied each journal. The WA truncates only below the slowest
                // live replica's report, so a failed report never risks anything - it just delays truncation.
                //
                // T-0028: STOP once the gateway says this node's epoch is closed. A failure here does not
                // advance m_reportedApplied, which is right for a transient error - the next pass retries -
                // but a CLOSED EPOCH is permanent: RegistryNodeEpoch is set once per process at registration
                // and the gateway never reopens it, so every later POST returns 409 for the life of the
                // process and the retry can only spin. This loop wakes every 250 ms, so a retired node that
                // lingers after its drain hammers the gateway at ~3-4 rejected POSTs a second until it exits:
                // measured 1999 rejections over 10m45s (node-2, epoch 19, 2026-09-03 18:43-18:54) and 780
                // over 5m22s (node-5, 06:50), together 97% of every control-request failure the gateway
                // logged that day. Dropping the report is safe for exactly the reason stated above - it only
                // delays truncation, and a node whose epoch is closed is not a live replica holding it back.
                if (Volatile.Read(ref m_replicaEpochClosed) == 0)
                {
                    var changes = new Dictionary<string, long>(StringComparer.Ordinal);
                    foreach (var (name, value) in m_applied)
                    {
                        if (
                            m_reportedApplied.TryGetValue(name, out long reported)
                            && reported >= value
                        )
                            continue;
                        // Neither a skipped write nor a replay can authorize truncation.
                        if (
                            !m_skippedStorages.ContainsKey(name)
                            && !m_replaying.ContainsKey(name)
                            && !Coalescing(name, value)
                        )
                            changes.Add(name, value);
                    }
                    if (changes.Count > 0)
                    {
                        try
                        {
                            using var body = new StringContent(
                                JsonSerializer.Serialize(changes),
                                System.Text.Encoding.UTF8,
                                "application/json"
                            );
                            using var response = m_http
                                .PostAsync(
                                    m_gateway
                                        + "/registry/voxel-replicas?node="
                                        + Uri.EscapeDataString(m_node)
                                        + "&epoch="
                                        + ClusterRuntime.RegistryNodeEpoch.ToString(
                                            CultureInfo.InvariantCulture
                                        ),
                                    body
                                )
                                .GetAwaiter()
                                .GetResult();
                            response.EnsureSuccessStatusCode();
                            foreach (var (name, value) in changes)
                                m_reportedApplied[name] = value;
                        }
                        catch (HttpRequestException exception)
                            when (exception.StatusCode == HttpStatusCode.Conflict)
                        {
                            // Log ONCE, not four times a second: the whole point of the storm was that the
                            // node kept saying the same thing. Everything else still retries as before.
                            if (Interlocked.Exchange(ref m_replicaEpochClosed, 1) == 1)
                                return;
                            Console.WriteLine(
                                "[ClusterPlugin] voxel_replica reporting_stopped=true reason=epoch_closed"
                                    + " node="
                                    + m_node
                                    + " epoch="
                                    + ClusterRuntime.RegistryNodeEpoch.ToString(
                                        CultureInfo.InvariantCulture
                                    )
                                    + " error="
                                    + SecretRedactor.Redact(exception.Message)
                            );
                        }
                        catch (Exception exception)
                        {
                            Console.WriteLine(
                                "[ClusterPlugin] voxel_replica report_failed=true error="
                                    + SecretRedactor.Redact(exception.Message)
                            );
                        }
                    }
                }
            }
            catch (Exception exception)
            {
                m_syncFailing = true;
                Console.WriteLine(
                    "[ClusterPlugin] voxel_journal sync_failed=true error="
                        + SecretRedactor.Redact(exception.Message)
                );
            }
            WaitForNextPass();
        }
    }

    /// <summary>One storage's share of a sync pass (any thread): drain it from the World Authority into the queue.</summary>
    private void FetchStorage(
        string endpoint,
        long generation,
        Dictionary<string, long> tails,
        string storage
    )
    {
        // Drain: keep fetching until the World Authority answers 204 (caught up) or the queue
        // is full. With the queue empty the fetch cursor restarts at the applied watermark.
        if (m_installing.ContainsKey(storage))
            return;
        bool rewind =
            m_replaying.GetValueOrDefault(storage) == Rewind
            && m_replaying.TryUpdate(storage, 0, Rewind);
        long applied = m_applied.GetValueOrDefault(storage);
        if (
            rewind
            || m_inbound.IsEmpty
            || !m_fetched.TryGetValue(storage, out long cursor)
            || cursor < applied
        )
            m_fetched[storage] = cursor = applied;
        // #1404: the tails table already says the World Authority holds nothing past the cursor - the
        // 204 a GET would get - so only storages with something new cost a request.
        if (tails != null && (!tails.TryGetValue(storage, out long tail) || tail <= cursor))
        {
            NoteDrained(storage, cursor);
            return;
        }
        int fetched = 0;
        while (fetched < MaxFetchPerPass && m_inbound.Count < MaxInboundQueue)
        {
            // SE-1946: many entries per request; an older World Authority ignores max and sends one.
            int max = Math.Min(MaxFetchPerPass - fetched, MaxInboundQueue - m_inbound.Count);
            if (max <= 0)
                break; // the other storages' workers filled the queue meanwhile
            using HttpResponseMessage response = m_http
                .PostAsync(
                    endpoint
                        + "/cluster/voxel-journal?after="
                        + cursor.ToString(CultureInfo.InvariantCulture)
                        + "&max="
                        + max.ToString(CultureInfo.InvariantCulture)
                        + "&z=1&vjr=3",
                    new StringContent(storage)
                )
                .GetAwaiter()
                .GetResult();
            if (response.StatusCode == HttpStatusCode.NoContent)
            {
                NoteDrained(storage, cursor);
                break;
            }
            response.EnsureSuccessStatusCode();
            byte[] wire = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            byte[] raw = VoxelJournalWire.Inflate(wire);
            Interlocked.Increment(ref m_fetchResponses);
            Interlocked.Add(ref m_fetchWireBytes, wire.Length);
            List<VoxelJournalCodec.Entry> entries = ReadFetched(raw);
            Interlocked.Add(ref m_fetchRawBytes, raw.Length + entries.Sum(e => (long)e.SavedBytes));
            // SE-2326: a catch-up across a region link stays under the node's journal byte rate.
            int wait;
            lock (m_fetchPacer)
                wait = m_fetchPacer.Spend(
                    wire.Length,
                    RegionHostHoldSeconds <= 0
                        ? 0
                        : ClusterConfig.GetInt("voxel.regionFetchBytesPerSecond")
                            / Math.Max(1, Volatile.Read(ref RegionFetchShare))
                );
            if (wait > 0)
            {
                Interlocked.Add(ref m_fetchPacedMs, wait);
                Thread.Sleep(wait);
            }
            PrepareBatch(entries, storage, generation, cursor);
            foreach (VoxelJournalCodec.Entry entry in entries)
            {
                m_inbound.Enqueue(entry);
                m_fetched[storage] = cursor = entry.Sequence;
                fetched++;
                Interlocked.Increment(ref m_fetchedSinceStart);
            }
        }
    }

    /// <summary>
    /// #1404: the World Authority's tails table (storage to highest held sequence), from the cache while it answers 304;
    /// null when it has no tails route, and the sync pass then asks per storage as before.
    /// </summary>
    private Dictionary<string, long> Tails(string endpoint, long generation)
    {
        if (m_tailsEndpoint == endpoint && Environment.TickCount64 < m_tailsRetryTick)
            return null;
        bool known =
            m_tails != null && m_tailsEndpoint == endpoint && m_tailsGeneration == generation;
        using HttpResponseMessage response = m_http
            .GetAsync(
                endpoint
                    + "/cluster/voxel-journal-tails"
                    + (
                        known
                            ? "?version=" + Uri.EscapeDataString(m_tailsVersionSeen)
                            : string.Empty
                    )
            )
            .GetAwaiter()
            .GetResult();
        m_pendingAtRead = Array.Empty<string>();
        if (known && response.StatusCode == HttpStatusCode.NotModified)
            return m_tails;
        m_tails = null;
        m_tailsEndpoint = endpoint;
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            if (m_tailsRetryTick == 0)
                Console.WriteLine(
                    "[ClusterPlugin] voxel_journal tails_route=false endpoint="
                        + endpoint
                        + " (per-storage polling)"
                );
            m_tailsRetryTick = Environment.TickCount64 + 60_000;
            return null;
        }
        response.EnsureSuccessStatusCode();
        using JsonDocument document = JsonDocument.Parse(response.Content.ReadAsStream());
        JsonElement root = document.RootElement;
        // Mid-failover the registry and the WA may name different generations for a moment: poll per storage this pass,
        // where an entry of the wrong generation fails the pass exactly as it always did.
        if (root.GetProperty("generation").GetInt64() != generation)
            return null;
        Dictionary<string, long> tails = new(StringComparer.Ordinal);
        foreach (JsonProperty item in root.GetProperty("tails").EnumerateObject())
            tails[item.Name] = item.Value.GetInt64();
        if (root.TryGetProperty("pending", out JsonElement pending))
            m_pendingAtRead = pending.EnumerateArray().Select(v => v.GetString()).ToArray();
        m_tailsGeneration = generation;
        m_tailsVersionSeen = root.GetProperty("version").GetString();
        m_tailsRetryTick = 0;
        return m_tails = tails;
    }

    /// <summary>The World Authority has no entry beyond <paramref name="tail"/> for this storage: this replica is at the tail.</summary>
    private void NoteDrained(string storage, long tail)
    {
        if (m_installing.ContainsKey(storage))
            return;
        // T-0364: a replay ends when the applied watermark has reached the World Authority's tail.
        if (m_replaying.ContainsKey(storage) && m_applied.GetValueOrDefault(storage) >= tail)
            m_replaying.TryRemove(new KeyValuePair<string, long>(storage, 0));
        if (!m_drained.TryAdd(storage, 0))
            return;
        // A summary at most once a minute, not a line per storage: a busy node catches up on thousands
        // of distinct storages (node-5: 3,416 lines in two hours, w32 2026-09-23) and nothing reads them.
        // catch_up_done still reports the state CaughtUp is gated on.
        DateTime now = DateTime.UtcNow;
        lock (m_drained)
        {
            m_drainedSinceLine++;
            if (now - m_drainedLineUtc < TimeSpan.FromMinutes(1))
                return;
            Console.WriteLine(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "[ClusterPlugin] voxel_replica caught_up=true storages={0} (+{1} since the last line) last={2} tail={3} applied_since_start={4} after_s={5:F1}",
                    m_drained.Count,
                    m_drainedSinceLine,
                    storage,
                    tail,
                    Interlocked.Read(ref m_appliedSinceStart),
                    (now - m_startedUtc).TotalSeconds
                )
            );
            m_drainedLineUtc = now;
            m_drainedSinceLine = 0;
        }
    }

    private DateTime m_drainedLineUtc = DateTime.MinValue;
    private int m_drainedSinceLine;

    /// <summary>
    /// True once every planet storage this node has loaded has been fetched to the World Authority's tail
    /// at least once, every asteroid the cluster knows is loaded, and nothing fetched is still waiting to be applied. True on the World Authority
    /// itself, which has no replica to catch up, and on a world with no voxel storage at all; false
    /// while the first sweep of the ready session has not run yet.
    /// </summary>
    public bool CaughtUp
    {
        get
        {
            if (ClusterRuntime.IsWorldAuthority)
                return true;
            if (
                !m_inbound.IsEmpty
                || !m_replaying.IsEmpty
                || m_coalescedThrough.Keys.Any(storage =>
                    Coalescing(storage, m_applied.GetValueOrDefault(storage))
                )
            )
                return false;
            // SE-2326: a storage the cluster has but this session has not loaded yet (a dispatched asteroid, a
            // catalogued base still being installed) is behind too. Without this a node on an empty data root saw no
            // storage, called itself caught up and served, then replayed the asteroid's whole journal while serving.
            if (
                !AsteroidSpawnService.Settled(m_storages.ContainsKey)
                || m_bases.Keys.Any(storage =>
                    AsteroidSpawnService.TryParse(storage) != null
                    && !m_storages.ContainsKey(storage)
                )
            )
                return false;
            // No storage after a full sweep of a ready session: the world has no planet and no
            // asteroid, so there is no replica to catch up (the packaged Cluster-Simple world).
            // Before that first sweep an empty set only means nothing is known yet.
            if (m_storages.IsEmpty)
                return Volatile.Read(ref m_sweptReadySession);
            return m_storages.Keys.All(m_drained.ContainsKey);
        }
    }

    /// <summary>
    /// Blocks (off the game thread) until <see cref="CaughtUp"/> or the deadline; logs either outcome.
    /// T-0053: a node that starts serving units before its voxel replica holds the edits under
    /// them places arriving grids against un-edited terrain, and they fall through to the core. The
    /// wait is bounded and fails open - a node that cannot reach the World Authority still serves.
    /// </summary>
    public void WaitForCatchUp(TimeSpan stall, TimeSpan max)
    {
        if (ClusterRuntime.IsWorldAuthority)
            return;
        DateTime now = DateTime.UtcNow;
        DateTime stallAt = now + stall;
        DateTime hardAt = now + max;
        long progress = -1;
        Console.WriteLine(
            string.Format(
                CultureInfo.InvariantCulture,
                "[ClusterPlugin] voxel_replica catch_up_wait=true stall_s={0:F0} max_s={1:F0}",
                stall.TotalSeconds,
                max.TotalSeconds
            )
        );
        // SE-2326: the stall timeout restarts on every fetched or applied entry. A capped replay across a region link
        // takes minutes and is not a reason to serve on stale terrain; a World Authority that answers nothing is.
        while (!CaughtUp && now < stallAt && now < hardAt)
        {
            Thread.Sleep(250);
            now = DateTime.UtcNow;
            long seen =
                Interlocked.Read(ref m_fetchedSinceStart)
                + Interlocked.Read(ref m_appliedSinceStart);
            // A known asteroid still loading is local work, not a silent World Authority: no entry can be fetched
            // for it before it is loaded, so the stall clock waits too (the max still bounds it).
            if (seen != progress || AsteroidSpawnService.Loading(m_storages.ContainsKey))
            {
                progress = seen;
                stallAt = now + stall;
            }
        }
        string behind = string.Join(
            ",",
            m_storages.Keys.Where(storage => !m_drained.ContainsKey(storage))
        );
        Console.WriteLine(
            string.Format(
                CultureInfo.InvariantCulture,
                "[ClusterPlugin] voxel_replica catch_up_done=true caught_up={0} queued={1} behind={2} applied_since_start={3} after_s={4:F1} fetch_wire_bytes={5} ended={6}",
                CaughtUp,
                m_inbound.Count,
                behind.Length == 0 ? "-" : behind,
                Interlocked.Read(ref m_appliedSinceStart),
                (DateTime.UtcNow - m_startedUtc).TotalSeconds,
                Interlocked.Read(ref m_fetchWireBytes),
                CaughtUp ? "caught_up"
                    : now >= hardAt ? "max"
                    : "stalled"
            )
        );
    }

    private (string Endpoint, long Generation) Authority()
    {
        using JsonDocument authority = ClusterRuntime.Get(
            m_http,
            m_gateway + "/registry/world-authority"
        );
        JsonElement root = authority.RootElement;
        string endpoint = root.GetProperty("ControlEndpoint").GetString();
        long generation = root.GetProperty("Generation").GetInt64();
        if (string.IsNullOrWhiteSpace(endpoint) || generation <= 0)
            throw new InvalidOperationException("World Authority is unavailable");
        ClusterRuntime.SetAuthorityGeneration(generation);
        return (endpoint.TrimEnd('/'), generation);
    }

    private void TrackEdit(VoxelJournalCodec.Entry entry, long unix, bool seeding)
    {
        if (Ledger == null || entry.Kind != VoxelJournalCodec.EntryKind.Range)
            return;
        Vector3I min = entry.Min,
            max = entry.Max;
        if (seeding)
            Ledger.Seed(entry.StorageName, min.X, min.Y, min.Z, max.X, max.Y, max.Z, unix);
        else
            Ledger.Touch(entry.StorageName, min.X, min.Y, min.Z, max.X, max.Y, max.Z, unix);
    }

    private static void DeleteEdits(MyVoxelBase voxel, Vector3I min, Vector3I max)
    {
        var storage = (MyStorageBase)voxel.Storage;
        if (!storage.DeleteSupported)
            throw new InvalidDataException("No voxel generator for " + voxel.StorageName);

        // DeleteRangeOps compares 16-voxel leaf coordinates with an exclusive upper
        // bound. The cache includes that bound, so flush writes already pending
        // in the neighboring chunk. The flush and delete are separate operations.
        Vector3I end = max + 1;
        BoundingBoxI box = new(min, end);
        storage.FlushCache(ref box, 0);
        const MyStorageDataTypeFlags channels = MyStorageDataTypeFlags.ContentAndMaterial;
        storage.DeleteRange(channels, min, end, notify: false);
        storage.NotifyChanged(min, max, channels);
    }

    /// <summary>
    /// SE-1595, World Authority, game thread: puts one 64-voxel cube of <paramref name="voxel"/> back to its
    /// generated shape and ore, and journals the reset for every replica. Under the append lock,
    /// so no node edit can be accepted for the cube in between: <paramref name="stillDue"/> sees every edit the
    /// journal has taken. Returns false, changing nothing, when the cube was edited since the plan or this
    /// World Authority has not applied every accepted entry of the storage yet (the reset's sequence would
    /// make it skip them).
    /// </summary>
    internal bool ResetCube(MyVoxelBase voxel, long cube, Func<bool> stillDue, out int superseded)
    {
        superseded = 0;
        string storage = voxel.StorageName;
        lock (m_lock)
        {
            long tail = m_entries.TryGetValue(
                storage,
                out SortedDictionary<long, VoxelJournalCodec.Entry> entries
            )
                ? entries.Keys.DefaultIfEmpty(0).Max()
                : 0;
            if (!IsCompactable(voxel) || tail > m_applied.GetValueOrDefault(storage) || !stillDue())
                return false;
            (int cx, int cy, int cz) = VoxelResetPolicy.CubeOf(cube);
            int size = VoxelResetPolicy.CubeSize;
            Vector3I min = new(cx * size, cy * size, cz * size);
            Vector3I max = min + (size - 1);
            voxel.Storage.ClampVoxelCoord(ref min);
            voxel.Storage.ClampVoxelCoord(ref max);
            m_applying = true;
            try
            {
                DeleteEdits(voxel, min, max);
            }
            finally
            {
                m_applying = false;
            }
            var flags = MyStorageDataTypeFlags.ContentAndMaterial | VoxelJournalCodec.Reset;
            VoxelJournalCodec.Entry reset = Append(
                new VoxelJournalCodec.Entry(
                    Guid.NewGuid(),
                    ClusterRuntime.AuthorityGeneration,
                    0,
                    storage,
                    min,
                    max,
                    flags,
                    Array.Empty<byte>(),
                    Array.Empty<byte>()
                ),
                apply: false,
                trackEdit: false
            );
            if (voxel is MyVoxelMap)
                m_appliedInstance[storage] = new WeakReference<MyVoxelBase>(voxel);
            Ledger.MarkReset(storage, cube, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            superseded = Supersede(storage, cube, reset.Sequence);
            return true;
        }
    }

    /// <summary>
    /// SE-1893, World Authority, under <see cref="m_lock"/>: after the reset entry <paramref name="sequence"/> wrote
    /// cube <paramref name="cube"/>, every earlier range entry of the storage whose cubes have all been reset since is
    /// overwritten for everyone and becomes a <see cref="Stub"/>. For a planet that is an entry inside the cube; an
    /// asteroid resets all its edited cubes in a row, so by its last cube no entry before the first reset is left. The
    /// operation ids stay in the operation log, so a re-sent old edit is still recognized. Returns the entries stubbed.
    /// </summary>
    private int Supersede(string storage, long cube, long sequence)
    {
        if (!m_resetAt.TryGetValue(storage, out Dictionary<long, long> resets))
            m_resetAt[storage] = resets = new();
        resets[cube] = sequence;
        if (
            !m_entries.TryGetValue(
                storage,
                out SortedDictionary<long, VoxelJournalCodec.Entry> entries
            )
        )
            return 0;
        (int cx, int cy, int cz) = VoxelResetPolicy.CubeOf(cube);
        int size = VoxelResetPolicy.CubeSize;
        Vector3I min = new(cx * size, cy * size, cz * size);
        Vector3I max = min + (size - 1);
        long? ResetAt(long key) => resets.TryGetValue(key, out long at) ? at : null;
        List<VoxelJournalCodec.Entry> stubs = new();
        foreach (VoxelJournalCodec.Entry entry in entries.Values)
        {
            if (entry.Sequence >= sequence)
                break;
            if (
                entry.Kind != VoxelJournalCodec.EntryKind.Range
                || entry.Max.X < min.X
                || entry.Min.X > max.X
                || entry.Max.Y < min.Y
                || entry.Min.Y > max.Y
                || entry.Max.Z < min.Z
                || entry.Min.Z > max.Z
                || !VoxelCompactionPolicy.Superseded(
                    entry.Min.X,
                    entry.Min.Y,
                    entry.Min.Z,
                    entry.Max.X,
                    entry.Max.Y,
                    entry.Max.Z,
                    entry.Sequence,
                    ResetAt
                )
            )
                continue;
            stubs.Add(Stub(entry, sequence));
        }
        ReplaceWithStubs(entries, stubs);
        return stubs.Count;
    }

    // Append holds m_lock and has already persisted the covering write. A
    // bounded lookback avoids rescanning a planet's entire journal per edit.
    private void SupersedeCovered(
        SortedDictionary<long, VoxelJournalCodec.Entry> entries,
        VoxelJournalCodec.Entry later
    )
    {
        List<VoxelJournalCodec.Entry> stubs = null;
        long first = Math.Max(1, later.Sequence - 256);
        for (long i = later.Sequence - 1; i >= first; i--)
        {
            if (!entries.TryGetValue(i, out var earlier))
                break;
            if (VoxelJournalCoverage.CoveredBy(earlier, later))
                (stubs ??= new()).Add(Stub(earlier, later.Sequence));
        }
        if (stubs != null)
            ReplaceWithStubs(entries, stubs);
    }

    private void ReplaceWithStubs(
        SortedDictionary<long, VoxelJournalCodec.Entry> entries,
        List<VoxelJournalCodec.Entry> stubs
    )
    {
        foreach (VoxelJournalCodec.Entry stub in stubs)
        {
            entries[stub.Sequence] = stub;
            m_stubWrites.Enqueue(stub);
        }
        if (stubs.Count > 0)
        {
            m_tailsVersion++;
            Interlocked.Add(ref m_supersededEntries, stubs.Count);
            if (Interlocked.Exchange(ref m_stubWriting, 1) == 0)
                ThreadPool.QueueUserWorkItem(_ => WriteStubs());
        }
    }

    /// <summary>
    /// Off the game thread: replaces the files of superseded entries with their stubs, without an fsync. A stub lost in
    /// a crash leaves the full entry on disk, which is still correct. An entry truncated meanwhile keeps no file.
    /// </summary>
    private void WriteStubs()
    {
        while (true)
        {
            while (m_stubWrites.TryDequeue(out VoxelJournalCodec.Entry stub))
            {
                try
                {
                    if (!Holds(stub))
                        continue;
                    WriteFile(stub, durable: false);
                    if (!Holds(stub))
                        DeleteFile(stub);
                }
                catch (Exception exception)
                {
                    Console.WriteLine(
                        "[ClusterPlugin] voxel_journal stub_write_failed=true storage="
                            + stub.StorageName
                            + " sequence="
                            + stub.Sequence.ToString(CultureInfo.InvariantCulture)
                            + " error="
                            + exception.Message
                    );
                }
            }
            Volatile.Write(ref m_stubWriting, 0);
            if (m_stubWrites.IsEmpty || Interlocked.Exchange(ref m_stubWriting, 1) != 0)
                return;
        }
    }

    private bool Holds(VoxelJournalCodec.Entry entry)
    {
        lock (m_lock)
            return m_entries.TryGetValue(
                    entry.StorageName,
                    out SortedDictionary<long, VoxelJournalCodec.Entry> entries
                )
                && entries.TryGetValue(entry.Sequence, out VoxelJournalCodec.Entry held)
                && ReferenceEquals(held, entry);
    }

    private string JournalPath(VoxelJournalCodec.Entry entry)
    {
        string directory = Path.Combine(m_root, StorageMap(entry.StorageName));
        return Path.Combine(
            directory,
            entry.Sequence.ToString("D20", CultureInfo.InvariantCulture) + ".vjr"
        );
    }

    private byte[] ReadFile(VoxelJournalCodec.Entry entry)
    {
        // A concurrent stub replacement or cut may unlink this file after open.
        using FileStream file = new(
            JournalPath(entry),
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read | FileShare.Delete
        );
        byte[] bytes = new byte[checked((int)file.Length)];
        file.ReadExactly(bytes);
        return bytes;
    }

    private VoxelJournalCodec.Entry Hydrate(VoxelJournalCodec.Entry entry) =>
        entry.StoredBytes == 0 || entry.PayloadBytes == 0
            ? entry
            : VoxelJournalCodec.Read(ReadFile(entry));

    private VoxelJournalCodec.Entry WriteFile(VoxelJournalCodec.Entry entry, bool durable = true)
    {
        string path = JournalPath(entry);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        byte[] bytes = VoxelJournalCodec.Write(entry, true, out int plainBytes);
        string temporary = path + ".tmp";
        using (
            FileStream stream = new(temporary, FileMode.Create, FileAccess.Write, FileShare.None)
        )
        {
            stream.Write(bytes);
            stream.Flush(durable);
        }
        File.Move(temporary, path, overwrite: true);
        return entry.Index(bytes.Length, plainBytes);
    }

    private void DeleteFile(VoxelJournalCodec.Entry entry) => File.Delete(JournalPath(entry));

    /// <summary>
    /// Restores the durable operation-id set and returns the open append stream. Runs after <see cref="Load"/>:
    /// the retained journal files re-add their own ids there, and the log then contributes the truncated ones.
    /// A torn 16-byte tail is ignored - if the append it belonged to completed, its journal file already carries
    /// the id; if not, the operation was never acknowledged and will be re-sent and re-recorded.
    /// </summary>
    private FileStream LoadOperationLog(string path)
    {
        if (File.Exists(path))
        {
            byte[] bytes = File.ReadAllBytes(path);
            for (int offset = 0; offset + 16 <= bytes.Length; offset += 16)
                m_operations.Add(new Guid(bytes.AsSpan(offset, 16)));
        }
        return new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
    }

    private void Load()
    {
        foreach (
            string path in Directory
                .EnumerateFiles(m_root, "*.vjr", SearchOption.AllDirectories)
                .OrderBy(value => value, StringComparer.Ordinal)
        )
        {
            VoxelJournalCodec.Entry entry = VoxelJournalCodec.Read(
                File.ReadAllBytes(path),
                indexOnly: true
            );
            if (
                !m_entries.TryGetValue(
                    entry.StorageName,
                    out SortedDictionary<long, VoxelJournalCodec.Entry> entries
                )
            )
                m_entries[entry.StorageName] = entries = new();
            if (!string.Equals(path, JournalPath(entry), StringComparison.Ordinal))
                throw new InvalidDataException("Voxel journal path does not match its entry");
            if (!entries.TryAdd(entry.Sequence, entry))
                throw new InvalidDataException("Duplicate voxel journal sequence");
            if (!m_operations.Add(entry.OperationId))
                throw new InvalidDataException("Duplicate voxel journal operation");
            TrackEdit(
                entry,
                new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeSeconds(),
                seeding: true
            );
        }
        foreach (
            VoxelJournalCodec.Entry entry in m_entries
                .OrderBy(value => value.Key, StringComparer.Ordinal)
                .SelectMany(value => value.Value.Values)
        )
            m_inbound.Enqueue(entry);
    }

    private static BaseState ParseBase(JsonElement item) =>
        new(
            item.GetProperty("BaseVersion").GetInt64(),
            item.GetProperty("TailSequence").GetInt64(),
            item.GetProperty("Location").GetString(),
            item.GetProperty("SizeBytes").GetInt64(),
            item.GetProperty("Checksum").GetString(),
            HolderEndpoint(item)
        );

    private void LoadCatalogBases()
    {
        using JsonDocument catalog = ClusterRuntime.Get(
            m_http,
            m_gateway + "/registry/voxel-bases"
        );
        foreach (
            JsonElement item in catalog
                .RootElement.EnumerateArray()
                .GroupBy(
                    value => value.GetProperty("StorageName").GetString(),
                    StringComparer.Ordinal
                )
                .Select(group =>
                    group
                        .OrderByDescending(value => value.GetProperty("BaseVersion").GetInt64())
                        .First()
                )
        )
        {
            string storage = item.GetProperty("StorageName").GetString();
            m_bases[storage] = ParseBase(item);
            if (ClusterRuntime.IsWorldAuthority)
            {
                m_pendingWatermarks[storage] = 0;
                if (item.GetProperty("Node").GetString() != m_node)
                    m_orphanBases[storage] = 0;
            }
        }
    }

    /// <summary>
    /// SE-2308, World Authority only: catalogued bases held by an earlier World Authority identity, as after a
    /// restore. That holder no longer runs, so nodes on other hosts can't read the old path and have nowhere to
    /// fetch the base from. The World Authority copies each one it can read into its own root and registers itself
    /// as the holder.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> m_orphanBases = new(StringComparer.Ordinal);

    private void AdoptOrphanBases()
    {
        foreach (string storage in m_orphanBases.Keys)
        {
            if (!m_bases.TryGetValue(storage, out BaseState basis) || IsUnderRoot(basis.Path))
            {
                m_orphanBases.TryRemove(storage, out _);
                continue;
            }
            try
            {
                byte[] bytes =
                    Path.IsPathFullyQualified(basis.Path) && File.Exists(basis.Path)
                        ? File.ReadAllBytes(basis.Path)
                        : null;
                if (
                    bytes == null
                    || bytes.LongLength != basis.SizeBytes
                    || !Convert
                        .ToHexString(SHA256.HashData(bytes))
                        .Equals(basis.Checksum, StringComparison.OrdinalIgnoreCase)
                )
                {
                    m_orphanBases.TryRemove(storage, out _);
                    Console.WriteLine(
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "[ClusterPlugin] voxel_base adopt_skipped=true storage={0} version={1} path={2}",
                            storage,
                            basis.BaseVersion,
                            basis.Path
                        )
                    );
                    continue;
                }
                string local = LocalBasePath(storage, basis.BaseVersion);
                Directory.CreateDirectory(Path.GetDirectoryName(local));
                string manifest = Path.Combine(Path.GetDirectoryName(local), "storage-name.txt");
                if (!File.Exists(manifest))
                    File.WriteAllText(manifest, storage);
                File.WriteAllBytes(local + ".tmp", bytes);
                File.Move(local + ".tmp", local, overwrite: true);
                using (
                    JsonDocument ignored = Post(
                        BaseRegistrationQuery(
                            storage,
                            basis.BaseVersion,
                            basis.TailSequence,
                            local,
                            basis.SizeBytes,
                            basis.Checksum
                        )
                    )
                ) { }
                m_bases.TryUpdate(storage, basis with { Path = local }, basis);
                m_orphanBases.TryRemove(storage, out _);
                Console.WriteLine(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "[ClusterPlugin] voxel_base adopted=true storage={0} version={1} from={2}",
                        storage,
                        basis.BaseVersion,
                        basis.Path
                    )
                );
            }
            catch (Exception exception)
            {
                // Left in m_orphanBases: retried on the next pass (the registry may not know this node yet).
                Console.WriteLine(
                    "[ClusterPlugin] voxel_base adopt_failed=true storage="
                        + storage
                        + " error="
                        + SecretRedactor.Redact(exception.Message)
                );
                return;
            }
        }
    }

    private sealed record BaseState(
        long BaseVersion,
        long TailSequence,
        string Path,
        long SizeBytes,
        string Checksum,
        string HolderEndpoint = null
    );
}
