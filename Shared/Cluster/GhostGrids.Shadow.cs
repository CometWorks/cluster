using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Definitions;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Library.Collections;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRage.Serialization;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-2851: the full-state shadow of a unit on the grant's target. Once the Registry has granted a unit to another node,
/// the owner streams the unit's grids to it: a snapshot first, then every <c>shadow.intervalMs</c> the grid headers
/// and the blocks whose state changed. The target upgrades its ghosts of those grids in place to shadows (built with the
/// source's entity ids) and applies each delta to them with the handover delta's appliers
/// (<see cref="DeltaAppliers.Apply"/>); a change no applier covers rebuilds that grid. A shadow is never
/// simulated: the ghost patches keep it out of every update, and its pose still comes from the ghost feed.
///
/// Every state carries a stamp (<see cref="NextStamp"/>): the source's wall time in ticks, raised by at least one per
/// state, so it orders the states of a unit like a sequence and still says when a state was taken.
/// </summary>
internal static partial class GhostGrids
{
    // ------------------------------------------------------------------ stamps

    private static long m_lastStamp;

    /// <summary>The stamp of a new state: wall time in ticks, at least one above every stamp this node has seen.</summary>
    internal static long NextStamp()
    {
        while (true)
        {
            long last = Interlocked.Read(ref m_lastStamp);
            long next = Math.Max(last + 1, DateTime.UtcNow.Ticks);
            if (Interlocked.CompareExchange(ref m_lastStamp, next, last) == last)
                return next;
        }
    }

    /// <summary>A state this node took over (a shadow, a save it resumed from) raises its next stamp above it.</summary>
    internal static void SeenStamp(long stamp)
    {
        while (true)
        {
            long last = Interlocked.Read(ref m_lastStamp);
            if (stamp <= last || Interlocked.CompareExchange(ref m_lastStamp, stamp, last) == last)
                return;
        }
    }

    // ------------------------------------------------------------------ wire

    private const int ShadowMagic = 0x31485355; // "USH1"

    /// <summary>One grid of a state: its header (the grid's builder without blocks) and its blocks by key.</summary>
    private sealed class GridState
    {
        public byte[] Header;
        public Dictionary<long, byte[]> Blocks = new();
    }

    /// <summary>A block's key: its entity id, or for a block without one (armor) its position, marked by the sign bit.</summary>
    internal static long BlockKey(MyObjectBuilder_CubeBlock block) =>
        block.EntityId != 0 ? block.EntityId : BlockKey((Vector3I)block.Min);

    private static long BlockKey(MySlimBlock block) =>
        block.FatBlock is { EntityId: not 0 } fat ? fat.EntityId : BlockKey(block.Min);

    private static long BlockKey(Vector3I min) =>
        long.MinValue | ((long)(ushort)min.X << 32) | ((long)(ushort)min.Y << 16) | (ushort)min.Z;

    private static byte[] Bytes(BitStream stream)
    {
        byte[] body = new byte[stream.BytePosition];
        Marshal.Copy(stream.DataPointer, body, 0, body.Length);
        // The stream leaves old bits behind its last one, and a block with those looks changed.
        int used = (int)(stream.BitPosition & 7);
        if (used != 0)
            body[^1] &= (byte)((1 << used) - 1);
        return body;
    }

    private static readonly Func<object, object> ShallowCopy =
        (Func<object, object>)
            Delegate.CreateDelegate(
                typeof(Func<object, object>),
                typeof(object).GetMethod(
                    "MemberwiseClone",
                    System.Reflection.BindingFlags.Instance
                        | System.Reflection.BindingFlags.NonPublic
                )!
            );

    /// <summary>Off the game thread: the grid's header and block bytes. Never changes <paramref name="grid"/>: other
    /// threads read the same builders (a unit save serializing them while the header was written without its blocks
    /// stored an empty grid).</summary>
    private static GridState Encode(MyObjectBuilder_CubeGrid grid)
    {
        GridState state = new GridState();
        using BitStream stream = new BitStream();
        List<MyObjectBuilder_CubeBlock> blocks = grid.CubeBlocks;
        var copy = (MyObjectBuilder_CubeGrid)ShallowCopy(grid);
        copy.CubeBlocks = new List<MyObjectBuilder_CubeBlock>();
        MyObjectBuilder_EntityBase header = copy;
        stream.ResetWrite();
        MySerializer.Write(stream, ref header, MyObjectBuilderSerializerKeen.Dynamic);
        state.Header = Bytes(stream);
        foreach (MyObjectBuilder_CubeBlock each in blocks)
        {
            MyObjectBuilder_CubeBlock block = each;
            stream.ResetWrite();
            MySerializer.Write(stream, ref block, MyObjectBuilderSerializerKeen.Dynamic);
            state.Blocks[BlockKey(block)] = Bytes(stream);
        }
        return state;
    }

    private static MyObjectBuilder_CubeGrid ReadHeader(byte[] bytes)
    {
        using BitStream stream = new BitStream();
        stream.ResetRead(bytes, 0, (long)bytes.Length * 8);
        return MySerializer.CreateAndRead<MyObjectBuilder_EntityBase>(
                stream,
                MyObjectBuilderSerializerKeen.Dynamic
            ) as MyObjectBuilder_CubeGrid
            ?? throw new InvalidDataException("a shadow header holds no grid");
    }

    private static MyObjectBuilder_CubeBlock ReadBlock(byte[] bytes)
    {
        using BitStream stream = new BitStream();
        stream.ResetRead(bytes, 0, (long)bytes.Length * 8);
        return MySerializer.CreateAndRead<MyObjectBuilder_CubeBlock>(
            stream,
            MyObjectBuilderSerializerKeen.Dynamic
        );
    }

    /// <summary>The grid's builder from its state: a fresh header with every block.</summary>
    private static MyObjectBuilder_CubeGrid Assemble(GridState state)
    {
        MyObjectBuilder_CubeGrid grid = ReadHeader(state.Header);
        grid.CubeBlocks = state.Blocks.Values.Select(ReadBlock).ToList();
        return grid;
    }

    private static long m_sumTicks;
    private static long m_sumMaxTicks;
    private static long m_sumMismatches;

    /// <summary>A checksum over all blocks and headers of a unit's state, the same on every node and in any order.</summary>
    private static string Sum(Dictionary<long, GridState> grids)
    {
        ulong sum = 0;
        foreach ((long grid, GridState state) in grids)
        {
            sum += Of(grid, state.Header);
            foreach ((long key, byte[] bytes) in state.Blocks)
                sum += Of(key, bytes);
        }
        return sum.ToString("x16", CultureInfo.InvariantCulture);

        static ulong Of(long key, byte[] bytes)
        {
            ReadOnlySpan<ulong> words = MemoryMarshal.Cast<byte, ulong>(bytes);
            uint crc = 0;
            foreach (ulong word in words)
                crc = BitOperations.Crc32C(crc, word);
            foreach (byte rest in bytes.AsSpan(words.Length * sizeof(ulong)))
                crc = BitOperations.Crc32C(crc, rest);
            // Mixed, so that the values of two blocks that changed places, or two changes, don't cancel out.
            ulong mixed =
                ((ulong)crc << 32 | (uint)bytes.Length) ^ ((ulong)key * 0x9E3779B97F4A7C15);
            mixed = (mixed ^ mixed >> 30) * 0xBF58476D1CE4E5B9;
            mixed = (mixed ^ mixed >> 27) * 0x94D049BB133111EB;
            return mixed ^ mixed >> 31;
        }
    }

    internal static void SumSelfTest()
    {
        static Dictionary<long, GridState> Unit(params (long Key, byte[] Bytes)[] blocks) =>
            new() { [7] = Next(null, [1, 2, 3], blocks.ToList(), []) };
        byte[] one = Enumerable.Range(0, 21).Select(i => (byte)i).ToArray();
        byte[] two = one.ToArray();
        two[20]++;
        string sum = Sum(Unit((1, one), (2, two)));
        (string What, Dictionary<long, GridState> Unit, bool Same)[] cases =
        [
            ("another order", Unit((2, two), (1, one)), true),
            ("two blocks that changed places", Unit((1, two), (2, one)), false),
            ("a block less", Unit((1, one)), false),
            ("a changed last byte", Unit((1, one), (2, one)), false),
            ("another id", Unit((1, one), (3, two)), false),
        ];
        foreach ((string what, Dictionary<long, GridState> unit, bool same) in cases)
            if (Sum(unit) == sum != same)
                throw new Exception("state checksum: " + what);
        if (Sum(Unit((-5, one))) != "7054c2dd6b818f78")
            throw new Exception(
                "state checksum: another value than on other hosts: " + Sum(Unit((-5, one)))
            );
    }

    private static bool Same(byte[] a, byte[] b) =>
        a != null && b != null && a.AsSpan().SequenceEqual(b);

    /// <summary>
    /// The body of POST /cluster/ghost-shadow. <paramref name="baseline"/> null: a snapshot of every grid; otherwise
    /// what changed since it (a header only when it changed, changed and removed blocks, grids that left the unit).
    /// </summary>
    private static byte[] WriteShadow(
        long unit,
        long grant,
        long stamp,
        long wallTicks,
        long baseStamp,
        Dictionary<long, GridState> grids,
        Dictionary<long, GridState> baseline,
        bool end = false,
        string pluginStates = null,
        LooseState[] loose = null
    )
    {
        using MemoryStream memory = new MemoryStream();
        using (BinaryWriter writer = new BinaryWriter(memory, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(ShadowMagic);
            writer.Write(unit);
            writer.Write(grant);
            writer.Write(stamp);
            writer.Write(wallTicks);
            writer.Write(baseline == null ? 0L : baseStamp);
            writer.Write(end);
            writer.Write(grids.Count);
            foreach (KeyValuePair<long, GridState> pair in grids)
            {
                GridState old = null;
                baseline?.TryGetValue(pair.Key, out old);
                writer.Write(pair.Key);
                if (old != null && Same(old.Header, pair.Value.Header))
                    writer.Write(-1);
                else
                {
                    writer.Write(pair.Value.Header.Length);
                    writer.Write(pair.Value.Header);
                }
                List<KeyValuePair<long, byte[]>> changed = pair
                    .Value.Blocks.Where(block =>
                        old == null
                        || !old.Blocks.TryGetValue(block.Key, out byte[] was)
                        || !Same(was, block.Value)
                    )
                    .ToList();
                writer.Write(changed.Count);
                foreach (KeyValuePair<long, byte[]> block in changed)
                {
                    writer.Write(block.Key);
                    writer.Write(block.Value.Length);
                    writer.Write(block.Value);
                }
                List<long> removed =
                    old == null
                        ? new List<long>()
                        : old
                            .Blocks.Keys.Where(key => !pair.Value.Blocks.ContainsKey(key))
                            .ToList();
                writer.Write(removed.Count);
                foreach (long key in removed)
                    writer.Write(key);
            }
            List<long> gone =
                baseline == null
                    ? new List<long>()
                    : baseline.Keys.Where(grid => !grids.ContainsKey(grid)).ToList();
            writer.Write(gone.Count);
            foreach (long grid in gone)
                writer.Write(grid);
            if (end && pluginStates != null)
                writer.Write(pluginStates);
            // Only for a target that said it reads them (TakesLooseField). StopUnitNow always gives plugin states.
            if (end && pluginStates != null && loose is { Length: > 0 })
                WriteLoose(writer, loose);
        }
        return Zip(memory.ToArray());
    }

    /// <summary>A parsed shadow body. A grid's header is null when it did not change.</summary>
    private sealed class ShadowMessage
    {
        public long Unit;
        public long Grant;
        public long Stamp;
        public long WallTicks;
        public long BaseStamp;
        public List<(
            long Grid,
            byte[] Header,
            List<(long Key, byte[] Bytes)> Changed,
            List<long> Removed
        )> Grids = new();
        public List<long> Gone = new();

        /// <summary>SE-2852: the source's final state, the end marker: the target starts on it.</summary>
        public bool End;
        public string PluginStates;
        public LooseState[] Loose;
        public bool Snapshot => BaseStamp == 0;
    }

    private static ShadowMessage ReadShadow(byte[] body)
    {
        using BinaryReader reader = new BinaryReader(new MemoryStream(Unzip(body)));
        if (reader.ReadInt32() != ShadowMagic)
            throw new InvalidDataException("not a shadow body");
        ShadowMessage message = new ShadowMessage
        {
            Unit = reader.ReadInt64(),
            Grant = reader.ReadInt64(),
            Stamp = reader.ReadInt64(),
            WallTicks = reader.ReadInt64(),
            BaseStamp = reader.ReadInt64(),
            End = reader.ReadBoolean(),
        };
        int grids = reader.ReadInt32();
        for (int g = 0; g < grids; g++)
        {
            long grid = reader.ReadInt64();
            int headerLength = reader.ReadInt32();
            byte[] header = headerLength < 0 ? null : reader.ReadBytes(headerLength);
            int changedCount = reader.ReadInt32();
            List<(long, byte[])> changed = new(changedCount);
            for (int i = 0; i < changedCount; i++)
            {
                long key = reader.ReadInt64();
                changed.Add((key, reader.ReadBytes(reader.ReadInt32())));
            }
            int removedCount = reader.ReadInt32();
            List<long> removed = new(removedCount);
            for (int i = 0; i < removedCount; i++)
                removed.Add(reader.ReadInt64());
            message.Grids.Add((grid, header, changed, removed));
        }
        int gone = reader.ReadInt32();
        for (int i = 0; i < gone; i++)
            message.Gone.Add(reader.ReadInt64());
        if (message.End && reader.BaseStream.Position < reader.BaseStream.Length)
            message.PluginStates = reader.ReadString();
        if (message.End && reader.BaseStream.Position < reader.BaseStream.Length)
            message.Loose = ReadLoose(reader);
        return message;
    }

    // ------------------------------------------------------------------ source

    /// <summary>The stream of one unit's states to the grant's target.</summary>
    private sealed class ShadowStream
    {
        public long Unit;
        public long Grant;
        public string Target;
        public long DueMs;
        public int Sending;

        /// <summary>SE-3377: the last state got through quickly, or only had to say what changed since one before. After a
        /// large first one the final state would have to carry everything that changed while it was on its way.</summary>
        public bool Fresh;

        /// <summary>What the target holds, as it acknowledged it; null until a snapshot got through.</summary>
        public Dictionary<long, GridState> Acked;
        public long AckedStamp;

        /// <summary>The builders of the acknowledged state, for the gate check (GET /cluster/ghost-shadow-sent).</summary>
        public MyObjectBuilder_CubeGrid[] AckedBuilders = Array.Empty<MyObjectBuilder_CubeGrid>();
        public long States;
        public long Refusals;
        public string LastError;
    }

    /// <summary>A first state the target took within this time (ms) is fresh enough to flip from.</summary>
    private const int FreshStateMs = 1000;

    private static readonly ConcurrentDictionary<long, ShadowStream> Streams = new();

    /// <summary>Work for the game thread queued from other threads (the heartbeat's unit messages).</summary>
    private static readonly ConcurrentQueue<Action> Pending = new();

    private static long m_shadowCaptureTicks;
    private static long m_shadowCaptures;
    private static long m_shadowEncodeTicks;
    private static long m_shadowBytesOut;
    private static long m_shadowBytesIn;
    private static long m_shadowStatesIn;
    private static long m_shadowPatched;
    private static long m_shadowRebuilt;
    private static long m_shadowApplyTicks;
    private static readonly Dictionary<string, int> RebuildCauses = new();

    /// <summary>Any thread: the owner streams <paramref name="unit"/> to <paramref name="target"/> for this grant.</summary>
    internal static void StartShadow(long unit, long grant, string target)
    {
        bool added = false;
        ShadowStream stream = Streams.GetOrAdd(
            unit,
            _ =>
            {
                added = true;
                return new ShadowStream
                {
                    Unit = unit,
                    Grant = grant,
                    Target = target,
                };
            }
        );
        lock (stream)
            if (stream.Grant != grant || stream.Target != target)
            {
                stream.Grant = grant;
                stream.Target = target;
                stream.Acked = null;
                stream.AckedStamp = 0;
                stream.Fresh = false;
                added = true;
            }
        if (added)
            Log("shadow stream of unit " + unit + " to " + target + " for grant " + grant);
    }

    /// <summary>Any thread: the grant ended or the flip is done.</summary>
    internal static void StopShadow(long unit)
    {
        if (Streams.TryRemove(unit, out ShadowStream stream))
            Log("shadow stream of unit " + unit + " to " + stream.Target + " ended");
    }

    internal static bool Streaming(long unit) => Streams.ContainsKey(unit);

    /// <summary>Any thread: run <paramref name="action"/> on the game thread at the next ghost tick.</summary>
    internal static void Post(Action action) => Pending.Enqueue(action);

    /// <summary>The grids of a unit on its owner: the physical group of the unit's grid (mechanical links, connectors and
    /// landing gear), its grid first.</summary>
    internal static List<MyCubeGrid> UnitGrids(long unit)
    {
        if (
            MyEntities.GetEntityById(unit) is not MyCubeGrid root
            || root.MarkedForClose
            || IsGhost(root)
        )
            return new List<MyCubeGrid>();
        List<MyCubeGrid> grids = new List<MyCubeGrid> { root };
        // SE-2939: with the unit lifecycle a unit is the grids the node counts in it. A grid docked from another unit
        // stays that unit's until the regroup merges them, so neither unit saves or ships the other's grids.
        if (LifecycleOn)
        {
            foreach (long id in UnitService.GridIdsOf(unit))
                if (
                    id != unit
                    && MyEntities.GetEntityById(id) is MyCubeGrid grid
                    && !grid.MarkedForClose
                    && !IsGhost(grid)
                )
                    grids.Add(grid);
            return grids;
        }
        foreach (MyCubeGrid grid in MyCubeGridGroups.Static.Physical.GetGroupNodes(root))
            if (grid != root && !grid.MarkedForClose)
                grids.Add(grid);
        return grids;
    }

    /// <summary>
    /// Game thread: the builders of a unit's grids. <paramref name="save"/> false is a shadow state: the programmable
    /// blocks' Save() is not run (<see cref="ShadowCapture"/>), as vanilla runs it only when the world is saved.
    /// </summary>
    internal static MyObjectBuilder_CubeGrid[] CaptureUnit(long unit, bool save) =>
        CaptureGrids(UnitGrids(unit), save);

    private static MyObjectBuilder_CubeGrid[] CaptureGrids(List<MyCubeGrid> grids, bool save)
    {
        MyObjectBuilder_CubeGrid[] builders = new MyObjectBuilder_CubeGrid[grids.Count];
        ShadowCapture.Active = !save;
        try
        {
            for (int i = 0; i < grids.Count; i++)
                builders[i] = (MyObjectBuilder_CubeGrid)grids[i].GetObjectBuilder();
        }
        finally
        {
            ShadowCapture.Active = false;
        }
        return builders;
    }

    private static void TickShadows()
    {
        while (Pending.TryDequeue(out Action action))
            try
            {
                action();
            }
            catch (Exception exception)
            {
                Log("unit action failed: " + exception);
            }
        long nowMs = Environment.TickCount64;
        Step("unit builds", () => TickBuilds(nowMs));
        Step("unit saves", () => TickUnitSaves(nowMs));
        Step("flips", () => TickFlips(nowMs));
        if (Streams.IsEmpty)
            return;
        int interval = Math.Max(50, ClusterConfig.GetInt("shadow.intervalMs"));
        EachUnit(
            "shadow stream",
            Streams.Values,
            stream => stream.Unit,
            stream => TickStream(stream, nowMs, interval)
        );
    }

    private static void TickStream(ShadowStream stream, long nowMs, int interval)
    {
        if (nowMs < stream.DueMs || Volatile.Read(ref stream.Sending) == 1)
            return;
        // SE-3377: at T no state may be on its way. The end marker would queue behind it, with the unit standing still.
        if (Flips.TryGetValue(stream.Unit, out FlipState flip) && flip.Announced)
            return;
        stream.DueMs = nowMs + interval;
        long started = Stopwatch.GetTimestamp();
        MyObjectBuilder_CubeGrid[] builders = CaptureUnit(stream.Unit, save: false);
        Interlocked.Add(ref m_shadowCaptureTicks, Stopwatch.GetTimestamp() - started);
        Interlocked.Increment(ref m_shadowCaptures);
        if (builders.Length == 0)
        {
            Log("unit " + stream.Unit + " is not here: its shadow stream stops");
            StopShadow(stream.Unit);
            return;
        }
        long stamp = NextStamp();
        long wall = DateTime.UtcNow.Ticks;
        Interlocked.Exchange(ref stream.Sending, 1);
        Task.Run(() => SendShadow(stream, builders, stamp, wall));
    }

    // ------------------------------------------------------------------ unit auto-saves

    private static long m_nextUnitSaveMs;
    private static readonly ConcurrentDictionary<long, bool> Saving = new();
    private static long m_unitSaves;
    private static long m_unitSaveBytes;
    private static long m_unitSaveErrors;
    private static long m_unitSavesUnchanged;
    private static long m_unitSavesDeferred;

    /// <summary>SE-2893: game thread only. The periodic save state of each owned unit.</summary>
    private sealed class UnitSaveState
    {
        public long DueMs;
        public long EarliestMs;
        public long SinceMs;
        public long Epoch;
        public UnitSnapshot Saved;

        /// <summary>SE-3088: the last save at this epoch failed, so the next one needs a slow slot.</summary>
        public bool Failed;
    }

    private static readonly Dictionary<long, UnitSaveState> UnitSaveStates = new();
    private static readonly HashSet<long> ChangedCarriers = new();

    /// <summary>Game thread. Keep the request until capture, even if an older write is still in flight.</summary>
    internal static void CarrierChanged(long unit)
    {
        if (ClusterConfig.GetInt("unit.saveSeconds") > 0)
            ChangedCarriers.Add(unit);
    }

    /// <summary>SE-2893: when each unit's last kept save (periodic, stop or park) was captured, any thread.</summary>
    private static readonly ConcurrentDictionary<long, long> LastSavedMs = new();

    /// <summary>SE-3088: a kept save counts from its capture, not from the end of its upload, and one that arrives late
    /// never sets the unit's time back.</summary>
    private static void SavedAt(long unit, long capturedMs) =>
        LastSavedMs.AddOrUpdate(unit, capturedMs, (_, known) => Math.Max(known, capturedMs));

    /// <summary>Self-test section <c>unit-save-late</c> (SE-3088): a unit with a save on its way gets no second one,
    /// and a slow save that finishes late leaves the time of the last save right. Uses a unit id no world has.
    /// </summary>
    internal static void LateSaveSelfTest()
    {
        const long unit = -9_200_001;
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("unit-save-late: " + what);
        }
        UnitSaveSlots.Slot slot = SaveSlots.TryTake(true);
        try
        {
            Check(slot != null, "no free slot");
            Saving[unit] = true;
            var state = new UnitSaveState { Epoch = 1 };
            Check(
                SaveUnitNow(unit, new UnitSnapshot(), state, slot) == 0 && Saving.ContainsKey(unit),
                "a second save started beside the one on its way"
            );
            SavedAt(unit, 5_000);
            SavedAt(unit, 40_000);
            SavedAt(unit, 10_000);
            Check(LastSavedMs[unit] == 40_000, "a late save set the time of the last save back");
        }
        finally
        {
            slot?.Release();
            Saving.TryRemove(unit, out _);
            LastSavedMs.TryRemove(unit, out _);
        }
    }

    /// <summary>SE-2893: the periodic auto-saves being written. One POST per owned unit at once tied up a thread pool thread each and flooded the Registry's
    /// lock, so its heartbeats took seconds and leases lapsed. A few at a time keep up with hundreds of units.</summary>
    private static readonly UnitSaveSlots SaveSlots = new();

    private static double m_saveTokens;
    private static long m_saveByteTokens;
    private static long m_lastSaveTickMs;
    private static long m_nextSaveReportMs;
    private static double m_oldestSaveAgeS;
    private static double m_p95SaveAgeS;
    private static int m_ownedUnits;

    /// <summary>Game thread: SE-2893 periodic auto-saves. Each owned unit is looked at once per <c>unit.saveSeconds</c>
    /// or sooner when its passengers change, at most every <c>unit.passengerSaveSeconds</c> then. It is saved when it
    /// changed (<see cref="Changed"/>) since its last save at this epoch, or that save is <c>unit.saveMaxSeconds</c>
    /// old, within the node's budget of <c>unit.savesPerSecond</c> and <c>unit.saveBytesPerSecond</c>, a few at a time.
    /// The pass ends at the first unit over the budget. That unit has waited longest, so the next pass starts with it.
    /// </summary>
    // SE-2893: the delay of a new owner's first periodic save of a unit.
    private const long FirstSaveDelayMs = 5000;

    private static void TickUnitSaves(long nowMs)
    {
        int seconds = ClusterConfig.GetInt("unit.saveSeconds");
        if (seconds <= 0 || nowMs < m_nextUnitSaveMs)
            return;
        m_nextUnitSaveMs = nowMs + 100;
        double rate = Math.Max(0.1, ClusterConfig.GetInt("unit.savesPerSecond"));
        long byteRate = Math.Max(1, ClusterConfig.GetLong("unit.saveBytesPerSecond"));
        double elapsed = m_lastSaveTickMs == 0 ? 1 : (nowMs - m_lastSaveTickMs) / 1000.0;
        m_lastSaveTickMs = nowMs;
        m_saveTokens = Math.Min(Math.Max(1, rate), m_saveTokens + elapsed * rate);
        long bytes = Interlocked.Read(ref m_saveByteTokens);
        Interlocked.Add(
            ref m_saveByteTokens,
            Math.Min(byteRate, bytes + (long)(elapsed * byteRate)) - bytes
        );
        long maxMs = Math.Max(seconds, ClusterConfig.GetInt("unit.saveMaxSeconds")) * 1000L;
        double moveMeters = Math.Max(0.1, ClusterConfig.GetInt("unit.saveMoveMeters"));

        List<(long Unit, long Epoch)> owned = UnitService.Owned();
        if (ChangedCarriers.Count > 0)
            ChangedCarriers.IntersectWith(owned.Select(x => x.Unit));
        foreach ((long unit, long epoch) in SaveOrder(owned))
        {
            if (!UnitSaveStates.TryGetValue(unit, out UnitSaveState state))
                UnitSaveStates[unit] = state = new UnitSaveState { SinceMs = nowMs };
            if (state.Epoch != epoch)
            {
                state.Epoch = epoch;
                state.Saved = null;
                state.Failed = false;
                // A new owner just loaded the state it would save, and the Registry may not have recorded it as the
                // owner yet: a save sent at once was refused (409) after many flips on the test cluster.
                state.EarliestMs = state.DueMs =
                    nowMs + Math.Min(seconds * 1000L, FirstSaveDelayMs);
            }
            bool carrierChanged = ChangedCarriers.Contains(unit);
            if (
                nowMs < (carrierChanged ? state.EarliestMs : state.DueMs)
                || Saving.ContainsKey(unit)
            )
                continue;
            long since = LastSavedMs.TryGetValue(unit, out long saved) ? saved : state.SinceMs;
            UnitSnapshot snapshot;
            try
            {
                snapshot = TakeSnapshot(unit);
            }
            catch (Exception exception)
            {
                SaveFailed(state, unit, nowMs, exception);
                continue;
            }
            if (
                !carrierChanged
                && state.Saved != null
                && !snapshot.Dirty
                && !Changed(state.Saved, snapshot, moveMeters)
                && nowMs - since < maxMs
            )
            {
                state.DueMs = NextUnchangedDue(nowMs, since, seconds * 1000L, maxMs);
                Interlocked.Increment(ref m_unitSavesUnchanged);
                continue;
            }
            UnitSaveSlots.Slot slot =
                m_saveTokens < 1 || Interlocked.Read(ref m_saveByteTokens) <= 0
                    ? null
                    : SaveSlots.TryTake(state.Failed);
            if (slot == null)
            {
                Interlocked.Increment(ref m_unitSavesDeferred);
                if (state.Failed && m_saveTokens >= 1)
                {
                    // It waits for a slow slot and doesn't hold up the others. A look at it costs a snapshot.
                    state.EarliestMs = state.DueMs = nowMs + 500;
                    continue;
                }
                break;
            }
            long stamp = 0;
            try
            {
                stamp = SaveUnitNow(unit, snapshot, state, slot);
            }
            catch (Exception exception)
            {
                SaveFailed(state, unit, nowMs, exception);
            }
            if (stamp == 0)
            {
                slot.Release();
                continue;
            }
            // A body hopping seats or drifting along the edge of a unit's box would save it once a second.
            if (ChangedCarriers.Remove(unit))
                state.EarliestMs =
                    nowMs + ClusterConfig.GetInt("unit.passengerSaveSeconds") * 1000L;
            m_saveTokens -= 1;
            state.DueMs = nowMs + seconds * 1000L;
        }
        if (UnitSaveStates.Count > owned.Count + 64)
        {
            HashSet<long> kept = owned.Select(x => x.Unit).ToHashSet();
            foreach (long gone in UnitSaveStates.Keys.Where(x => !kept.Contains(x)).ToList())
            {
                UnitSaveStates.Remove(gone);
                LastSavedMs.TryRemove(gone, out _);
            }
        }
        if (nowMs >= m_nextSaveReportMs)
        {
            m_nextSaveReportMs = nowMs + 60_000;
            ReportSaveAges(owned, nowMs);
        }
    }

    /// <summary>Changed carriers first, then units new at their epoch (their first-save delay has to start), then the
    /// longest due. A fixed order would never reach its last units while the node is over its save budget.</summary>
    private static List<(long Unit, long Epoch)> SaveOrder(List<(long Unit, long Epoch)> owned) =>
        owned
            .OrderByDescending(x => ChangedCarriers.Contains(x.Unit))
            .ThenBy(x =>
                UnitSaveStates.TryGetValue(x.Unit, out UnitSaveState state)
                && state.Epoch == x.Epoch
                    ? state.DueMs
                    : long.MinValue
            )
            .ToList();

    /// <summary>An unchanged unit is looked at again after a period, or when its last save reaches the age limit.
    /// </summary>
    private static long NextUnchangedDue(long nowMs, long sinceMs, long periodMs, long maxMs) =>
        Math.Min(nowMs + periodMs, sinceMs + maxMs);

    /// <summary>Self-test section <c>unit-save-order</c>: with more units than the save budget covers, every unit still
    /// gets its turn, and an unchanged unit is due once its save reaches the age limit. Uses unit ids no world has.
    /// </summary>
    internal static void SaveOrderSelfTest()
    {
        const int units = 10,
            perPass = 2;
        List<(long Unit, long Epoch)> owned = Enumerable
            .Range(0, units)
            .Select(i => (Unit: -9_100_000L - i, Epoch: 1L))
            .ToList();
        try
        {
            foreach ((long unit, long epoch) in owned)
                UnitSaveStates[unit] = new UnitSaveState { Epoch = epoch };
            HashSet<long> saved = new();
            for (int pass = 1; pass <= units / perPass; pass++)
                foreach ((long unit, _) in SaveOrder(owned).Take(perPass))
                {
                    saved.Add(unit);
                    // Due again at once: the node can't keep up.
                    UnitSaveStates[unit].DueMs = pass;
                }
            if (saved.Count != units)
                throw new InvalidOperationException(
                    "unit-save-order: " + saved.Count + " of " + units + " units got a turn"
                );
            long last = owned[^1].Unit,
                moved = owned[^2].Unit;
            UnitSaveStates[last].DueMs = long.MaxValue;
            ChangedCarriers.Add(last);
            UnitSaveStates[moved].Epoch = 0;
            UnitSaveStates[moved].DueMs = long.MaxValue;
            List<(long Unit, long Epoch)> order = SaveOrder(owned);
            if (order[0].Unit != last || order[1].Unit != moved)
                throw new InvalidOperationException(
                    "unit-save-order: a changed carrier and a unit at a new epoch don't come first"
                );
            if (
                NextUnchangedDue(60_000, 0, 60_000, 100_000) != 100_000
                || NextUnchangedDue(120_000, 0, 120_000, 600_000) != 240_000
            )
                throw new InvalidOperationException(
                    "unit-save-order: an unchanged unit is due at the wrong time"
                );
        }
        finally
        {
            foreach ((long unit, _) in owned)
            {
                UnitSaveStates.Remove(unit);
                ChangedCarriers.Remove(unit);
            }
        }
    }

    /// <summary>Game thread: the node half of the admin save-all (<c>POST /cluster/trigger/save</c>). Every owned unit
    /// is saved on the next periodic passes whether it changed or not, within the periodic budget. A unit this node
    /// took in the last few seconds keeps its first-save delay and is counted as <c>pending</c>. Nothing is queued
    /// while <c>unit.saveSeconds</c> is 0 (auto-saves off).</summary>
    internal static object QueueUnitSaves()
    {
        (long[] queued, int pending) = QueueUnitSaves(
            UnitService.Owned(),
            ClusterConfig.GetInt("unit.saveSeconds")
        );
        Log("save trigger: queued=" + queued.Length + " pending=" + pending);
        return new
        {
            task = "save",
            queued,
            pending,
        };
    }

    private static (long[] Queued, int Pending) QueueUnitSaves(
        List<(long Unit, long Epoch)> owned,
        int saveSeconds
    )
    {
        if (saveSeconds <= 0)
            return ([], 0);
        List<long> queued = new();
        int pending = 0;
        foreach ((long unit, long epoch) in owned)
        {
            if (!UnitSaveStates.TryGetValue(unit, out UnitSaveState state) || state.Epoch != epoch)
            {
                pending++;
                continue;
            }
            state.Saved = null;
            state.DueMs = 0;
            queued.Add(unit);
        }
        m_nextUnitSaveMs = 0;
        return (queued.ToArray(), pending);
    }

    /// <summary>Self-test section <c>unit-save-trigger</c>: the save trigger queues the units owned at their current
    /// epoch and leaves the others to their first save. Uses unit ids no world has.</summary>
    internal static void QueueUnitSavesSelfTest()
    {
        const long current = -9_000_001,
            moved = -9_000_002,
            unseen = -9_000_003;
        UnitSaveStates[current] = new UnitSaveState
        {
            Epoch = 4,
            DueMs = long.MaxValue,
            Saved = new UnitSnapshot(),
        };
        UnitSaveStates[moved] = new UnitSaveState { Epoch = 2, DueMs = long.MaxValue };
        try
        {
            List<(long, long)> owned = [(current, 4), (moved, 3), (unseen, 1)];
            (long[] off, int offPending) = QueueUnitSaves(owned, 0);
            if (off.Length != 0 || offPending != 0 || UnitSaveStates[current].DueMs == 0)
                throw new InvalidOperationException(
                    "unit-save-trigger: queued with unit.saveSeconds 0"
                );
            (long[] queued, int pending) = QueueUnitSaves(owned, 60);
            if (queued.Length != 1 || queued[0] != current || pending != 2)
                throw new InvalidOperationException(
                    "unit-save-trigger: queued "
                        + string.Join(",", queued)
                        + " pending "
                        + pending
                        + ", want "
                        + current
                        + " and 2 pending"
                );
            UnitSaveState state = UnitSaveStates[current];
            if (state.DueMs != 0 || state.Saved != null)
                throw new InvalidOperationException(
                    "unit-save-trigger: the queued unit is not due with its last save forgotten"
                );
            if (UnitSaveStates[moved].DueMs != long.MaxValue)
                throw new InvalidOperationException(
                    "unit-save-trigger: a unit at another epoch lost its first-save delay"
                );
        }
        finally
        {
            UnitSaveStates.Remove(current);
            UnitSaveStates.Remove(moved);
        }
    }

    /// <summary>Game thread: SE-2893 how long ago each owned unit was last saved, oldest and 95th percentile.</summary>
    private static void ReportSaveAges(List<(long Unit, long Epoch)> owned, long nowMs)
    {
        double[] ages = owned
            .Select(x =>
                (
                    nowMs
                    - (
                        LastSavedMs.TryGetValue(x.Unit, out long saved) ? saved
                        : UnitSaveStates.TryGetValue(x.Unit, out UnitSaveState state)
                            ? state.SinceMs
                        : nowMs
                    )
                ) / 1000.0
            )
            .OrderBy(x => x)
            .ToArray();
        m_ownedUnits = ages.Length;
        m_oldestSaveAgeS = ages.Length == 0 ? 0 : ages[^1];
        m_p95SaveAgeS = ages.Length == 0 ? 0 : ages[(int)Math.Ceiling(ages.Length * 0.95) - 1];
        if (ages.Length > 0)
            Log(
                "unit_saves owned="
                    + ages.Length
                    + " saves="
                    + Interlocked.Read(ref m_unitSaves)
                    + " unchanged="
                    + Interlocked.Read(ref m_unitSavesUnchanged)
                    + " deferred="
                    + Interlocked.Read(ref m_unitSavesDeferred)
                    + " errors="
                    + Interlocked.Read(ref m_unitSaveErrors)
                    + " oldestS="
                    + m_oldestSaveAgeS.ToString("F0", CultureInfo.InvariantCulture)
                    + " p95S="
                    + m_p95SaveAgeS.ToString("F0", CultureInfo.InvariantCulture)
            );
    }

    /// <summary>SE-2893: what a periodic save must not miss, as the unit was at its last save.</summary>
    private sealed class UnitSnapshot
    {
        public readonly Dictionary<
            long,
            (int Blocks, long Integrity, VRageMath.Vector3D At)
        > Grids = new();
        public readonly Dictionary<MyDefinitionId, double> Items = new();
        public double Power,
            PowerCapacity,
            Gas,
            GasCapacity,
            Volume;
        public bool Dirty;
    }

    /// <summary>SE-2893: grids with a block whose settings changed since the unit's last periodic save.</summary>
    private static readonly ConcurrentDictionary<long, bool> DirtyGrids = new();

    /// <summary>SE-2893: game thread only. Grids whose blocks report setting changes to <see cref="DirtyGrids"/>.</summary>
    private static readonly HashSet<long> WatchedGrids = new();

    /// <summary>SE-2893: synced fields that carry a block's running state, not a setting: a change of only these is not
    /// worth a save. Energy and gas count through <see cref="Changed"/> instead. Others the list misses only make a unit
    /// save once per <c>unit.saveSeconds</c>.</summary>
    private static readonly HashSet<string> StateSyncs = new()
    {
        "m_storedPower",
        "m_isFull",
        "m_isRecharging",
        "m_currentProgress",
        "m_currentItemIndex",
        "m_currentState",
        "m_rotationAndElevationSync",
        "m_rotationVelocitySync",
        "m_targetSync",
        "m_viewRotation",
        "m_focusedTarget",
        "m_focusedTargetBy",
        "m_cachedAmmunitionAmount",
        "m_lateStartRandom",
        "m_initedOnServer",
        "m_cameraPosition",
        "m_cameraRotation",
        "m_oxygenFillLevel",
        "TimeOfConnection",
        "m_connectionState",
        "m_approaching",
        "m_connecting",
        "m_attachedState",
        "m_isLockActive",
        "m_active",
        "m_forceShoot",
    };

    private static readonly ConcurrentDictionary<
        Type,
        System.Reflection.FieldInfo[]
    > StateSyncFields = new();

    /// <summary>Game thread: SE-2893 a grid's blocks, now and added later, mark it dirty when a setting changes: a synced
    /// field other than <see cref="StateSyncs"/> (on/off and terminal settings), the name, custom data, owner or
    /// show on HUD. A timer's countdown is not synced, so it alone marks nothing.</summary>
    private static void WatchGrid(MyCubeGrid grid)
    {
        if (!WatchedGrids.Add(grid.EntityId))
            return;
        long id = grid.EntityId;
        ((VRage.ModAPI.IMyEntity)grid).OnClose += _ => WatchedGrids.Remove(id);
        ((VRage.Game.ModAPI.IMyCubeGrid)grid).OnBlockAdded += slim =>
        {
            if (slim.FatBlock is MyCubeBlock fat)
                WatchBlock(fat, id);
        };
        foreach (MyCubeBlock block in grid.GetFatBlocks())
            WatchBlock(block, id);
    }

    private static void WatchBlock(MyCubeBlock block, long grid)
    {
        void Mark() => DirtyGrids[grid] = true;
        if (block is Sandbox.ModAPI.IMyTerminalBlock terminal)
        {
            terminal.CustomNameChanged += _ => Mark();
            terminal.CustomDataChanged += _ => Mark();
            terminal.OwnershipChanged += _ => Mark();
            terminal.ShowOnHUDChanged += _ => Mark();
        }
        if (block is MySyncedBlock synced && synced.SyncType != null)
        {
            HashSet<object> state = StateSyncFields
                .GetOrAdd(
                    block.GetType(),
                    type =>
                    {
                        var fields = new List<System.Reflection.FieldInfo>();
                        for (Type t = type; t != null; t = t.BaseType)
                            fields.AddRange(
                                t.GetFields(
                                        System.Reflection.BindingFlags.Instance
                                            | System.Reflection.BindingFlags.Public
                                            | System.Reflection.BindingFlags.NonPublic
                                            | System.Reflection.BindingFlags.DeclaredOnly
                                    )
                                    .Where(f =>
                                        StateSyncs.Contains(f.Name)
                                        && typeof(VRage.Sync.SyncBase).IsAssignableFrom(f.FieldType)
                                    )
                            );
                        return fields.ToArray();
                    }
                )
                .Select(f => f.GetValue(block))
                .Where(x => x != null)
                .ToHashSet(ReferenceEqualityComparer.Instance);
            synced.SyncType.PropertyChanged += sync =>
            {
                if (!state.Contains(sync))
                    Mark();
            };
        }
    }

    /// <summary>Game thread: SE-2893 the unit's grids (blocks, integrity, position), stored energy and gas, and cargo
    /// per item type.</summary>
    private static UnitSnapshot TakeSnapshot(long unit)
    {
        var snapshot = new UnitSnapshot();
        foreach (MyCubeGrid grid in UnitGrids(unit))
        {
            WatchGrid(grid);
            snapshot.Dirty |= DirtyGrids.ContainsKey(grid.EntityId);
            double integrity = 0;
            foreach (MySlimBlock block in grid.GetBlocks())
                integrity += block.Integrity;
            snapshot.Grids[grid.EntityId] = (
                grid.BlocksCount,
                (long)integrity,
                grid.PositionComp.GetPosition()
            );
            foreach (MyCubeBlock block in grid.GetFatBlocks())
            {
                for (int i = 0; i < block.InventoryCount; i++)
                {
                    MyInventory inventory = block.GetInventory(i);
                    snapshot.Volume += (double)inventory.MaxVolume;
                    foreach (MyPhysicalInventoryItem item in inventory.GetItems())
                    {
                        MyDefinitionId id = item.Content.GetId();
                        snapshot.Items[id] =
                            snapshot.Items.GetValueOrDefault(id) + (double)item.Amount;
                    }
                }
                if (block is MyBatteryBlock battery)
                {
                    snapshot.Power += battery.CurrentStoredPower;
                    snapshot.PowerCapacity += battery.MaxStoredPower;
                }
                else if (block is MyGasTank tank)
                {
                    snapshot.Gas += tank.FilledRatio * tank.Capacity;
                    snapshot.GasCapacity += tank.Capacity;
                }
            }
        }
        // SE-2947: the bodies standing aboard are in the save. A body that came or went and its inventory count like a
        // grid's; its walks about the unit don't (a big station saved again at every few meters of each player).
        foreach (MyEntity entity in LooseOf(unit))
        {
            if (entity is not Sandbox.Game.Entities.Character.MyCharacter body)
                continue;
            snapshot.Grids[body.EntityId] = (0, 0, default);
            if (body.GetInventory() is MyInventory inventory)
                foreach (MyPhysicalInventoryItem item in inventory.GetItems())
                {
                    MyDefinitionId id = item.Content.GetId();
                    snapshot.Items[id] = snapshot.Items.GetValueOrDefault(id) + (double)item.Amount;
                }
        }
        return snapshot;
    }

    /// <summary>SE-2893: a change worth a save: a grid came or went, its block count or integrity (damage, building)
    /// changed or it moved more than <paramref name="moveMeters"/>; stored energy or gas changed by more than 5 % of
    /// capacity; an item type's amount changed by more than 5 % of itself or by more than 5 % of the cargo
    /// capacity.</summary>
    private static bool Changed(UnitSnapshot old, UnitSnapshot now, double moveMeters)
    {
        if (old.Grids.Count != now.Grids.Count)
            return true;
        foreach ((long id, var grid) in now.Grids)
            if (
                !old.Grids.TryGetValue(id, out var was)
                || was.Blocks != grid.Blocks
                || was.Integrity != grid.Integrity
                || VRageMath.Vector3D.DistanceSquared(was.At, grid.At) > moveMeters * moveMeters
            )
                return true;
        if (
            Math.Abs(now.Power - old.Power) > 0.05 * Math.Max(old.PowerCapacity, now.PowerCapacity)
            || Math.Abs(now.Gas - old.Gas) > 0.05 * Math.Max(old.GasCapacity, now.GasCapacity)
        )
            return true;
        foreach (MyDefinitionId id in old.Items.Keys.Union(now.Items.Keys))
        {
            double was = old.Items.GetValueOrDefault(id),
                amount = now.Items.GetValueOrDefault(id),
                delta = Math.Abs(amount - was);
            if (delta == 0)
                continue;
            float volume = MyDefinitionManager.Static.TryGetPhysicalItemDefinition(id)?.Volume ?? 0;
            if (delta > 0.05 * was || delta * volume > 0.05 * Math.Max(old.Volume, now.Volume))
                return true;
        }
        return false;
    }

    /// <summary>The capture threw (SE-3379): the unit waits as after a refused save, and the others get their turn.</summary>
    private static void SaveFailed(UnitSaveState state, long unit, long nowMs, Exception exception)
    {
        state.EarliestMs = state.DueMs = nowMs + UnitSaveLimit.RetryMs;
        Failed("save of unit", unit, exception);
    }

    /// <summary>Game thread: captures <paramref name="unit"/> as a save (the scripts' Save() runs) and writes it to the
    /// Registry off the game thread as a periodic save. Returns the stamp, 0 when the unit is not here or a save of it
    /// is still out.</summary>
    private static long SaveUnitNow(
        long unit,
        UnitSnapshot snapshot,
        UnitSaveState state,
        UnitSaveSlots.Slot slot
    )
    {
        // SE-2939: a regroup of the unit is on its way with a newer save of it.
        if (Regrouping.ContainsKey(unit) || !Saving.TryAdd(unit, true))
            return 0;
        MyObjectBuilder_CubeGrid[] builders;
        VRage.ObjectBuilders.MyObjectBuilder_EntityBase[] loose;
        string pluginStates;
        try
        {
            builders = CaptureUnit(unit, save: true);
            if (builders.Length == 0)
            {
                Saving.TryRemove(unit, out _);
                return 0;
            }
            loose = CaptureLoose(unit);
            pluginStates = PluginHandoverService.Checkpoint(builders.Select(grid => grid.EntityId));
        }
        catch
        {
            // SE-3379: it stayed marked as being saved, and was never saved again.
            Saving.TryRemove(unit, out _);
            throw;
        }
        foreach (long grid in snapshot.Grids.Keys)
            DirtyGrids.TryRemove(grid, out _);
        long stamp = NextStamp();
        long epoch = state.Epoch;
        bool carrierChanged = ChangedCarriers.Contains(unit);
        WriteUnitSave(
            unit,
            builders,
            stamp,
            DateTime.UtcNow.Ticks,
            kept =>
            {
                // A failed save is written again on the next pass: its setting changes were taken off DirtyGrids.
                Pending.Enqueue(() =>
                {
                    if (
                        UnitSaveStates.TryGetValue(unit, out UnitSaveState now)
                        && now.Epoch == epoch
                    )
                    {
                        now.Saved = kept ? snapshot : null;
                        now.Failed = !kept;
                        if (!kept)
                            // Never at once, so the units waiting for a slow slot get it first.
                            now.DueMs = Environment.TickCount64 + UnitSaveLimit.RetryMs;
                        if (!kept && carrierChanged)
                        {
                            now.EarliestMs = Environment.TickCount64 + 1000;
                            CarrierChanged(unit);
                        }
                    }
                });
            },
            periodicEpoch: epoch,
            slot: slot,
            loose: loose,
            pluginStates: pluginStates
        );
        return stamp;
    }

    /// <summary>SE-2982: the entity ids of the characters in a save, seated or loose.</summary>
    private static IEnumerable<long> BodiesIn(
        MyObjectBuilder_CubeGrid[] builders,
        MyObjectBuilder_EntityBase[] loose
    ) =>
        builders
            .SelectMany(grid => grid.CubeBlocks)
            .OfType<Sandbox.Common.ObjectBuilders.MyObjectBuilder_Cockpit>()
            .Select(seat => (MyObjectBuilder_EntityBase)seat.Pilot)
            .Concat(loose ?? [])
            .OfType<MyObjectBuilder_Character>()
            .Select(body => body.EntityId);

    /// <summary>Any thread: writes <paramref name="builders"/> as the unit's auto-save off the game thread. The caller
    /// holds the unit's <see cref="Saving"/> entry, released when the write ends. SE-2880: a parked unit's save also
    /// carries its offline profiles (appended to the body, their length in <c>profiles</c>) and its bounding sphere, for
    /// the offline row. SE-2893: a periodic save (<paramref name="periodicEpoch"/> set, the epoch the node simulates the
    /// unit at) is dropped once the node no longer simulates the unit at that epoch, the Registry commits it with its
    /// next flush instead of before answering, and its bytes count against <c>unit.saveBytesPerSecond</c>. The stop
    /// and park saves, which the node acts on, stay durable on return. SE-3243: a final save names the unit's epoch
    /// (<paramref name="finalEpoch"/>); the Registry refuses it until the flip to that epoch is committed.</summary>
    private static void WriteUnitSave(
        long unit,
        MyObjectBuilder_CubeGrid[] builders,
        long stamp,
        long wall,
        Action<bool> done,
        byte[] profiles = null,
        VRageMath.BoundingSphereD? sphere = null,
        long periodicEpoch = 0,
        UnitSaveSlots.Slot slot = null,
        MyObjectBuilder_EntityBase[] loose = null,
        UnitRest? rest = null,
        string pluginStates = null,
        long finalEpoch = 0
    )
    {
        bool periodic = periodicEpoch != 0;
        // SE-2939: the loose entities the unit adopted follow its grids in the body; grids= counts every entity.
        int entities = builders.Length + (loose?.Length ?? 0);
        long capturedMs = Environment.TickCount64;
        RegistryWrite(() =>
        {
            bool kept = false;
            byte[] body = null;
            try
            {
                body = Zip(
                    PartitionSaveFile.SerializeEntities(
                        builders
                            .Cast<MyObjectBuilder_EntityBase>()
                            .Concat(loose ?? Array.Empty<MyObjectBuilder_EntityBase>())
                            .ToList(),
                        pluginStates
                    )
                );
                if (periodic)
                    Interlocked.Add(ref m_saveByteTokens, -body.Length);
                string offline = "";
                if (sphere is { } s)
                    offline =
                        "&x="
                        + s.Center.X.ToString("R", CultureInfo.InvariantCulture)
                        + "&y="
                        + s.Center.Y.ToString("R", CultureInfo.InvariantCulture)
                        + "&z="
                        + s.Center.Z.ToString("R", CultureInfo.InvariantCulture)
                        + "&r="
                        + s.Radius.ToString("R", CultureInfo.InvariantCulture);
                // SE-2943: a parked unit's box and rest flags, for placement's rest neighbors of the offline row.
                if (rest is { Box: { } box } r)
                    offline +=
                        "&box="
                        + string.Join(
                            ",",
                            box.Select(v => v.ToString("R", CultureInfo.InvariantCulture))
                        )
                        + "&rest="
                        + (r.AtRest ? "1" : "0")
                        + "&static="
                        + (r.Static ? "1" : "0");
                if (profiles is { Length: > 0 })
                {
                    offline +=
                        "&profiles=" + profiles.Length.ToString(CultureInfo.InvariantCulture);
                    body = body.Concat(profiles).ToArray();
                }
                // SE-2943: the grid boxes follow the profiles, JSON, their length in boxes=: a unit of many grids would
                // not fit in the URL.
                if (rest is { GridBoxes: { Length: > 0 } gridBoxes })
                {
                    byte[] boxes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(gridBoxes);
                    offline += "&boxes=" + boxes.Length.ToString(CultureInfo.InvariantCulture);
                    body = body.Concat(boxes).ToArray();
                }
                // SE-2893: a periodic save of a unit that flipped away meanwhile is not sent; the Registry would refuse it.
                if (periodic && !UnitService.Simulates(unit, periodicEpoch))
                    return;
                string gateway = Environment
                    .GetEnvironmentVariable("CLUSTER_GATEWAY_REGISTRY")
                    ?.TrimEnd('/');
                using HttpResponseMessage response = PostSave(
                    gateway
                        + "/registry/units/save?unit="
                        + unit.ToString(CultureInfo.InvariantCulture)
                        + "&node="
                        + Uri.EscapeDataString(NodeId)
                        + "&epoch="
                        + Interlocked
                            .Read(ref ClusterRuntime.RegistryNodeEpoch)
                            .ToString(CultureInfo.InvariantCulture)
                        + "&stamp="
                        + stamp.ToString(CultureInfo.InvariantCulture)
                        + "&wall="
                        + wall.ToString(CultureInfo.InvariantCulture)
                        + "&grids="
                        + entities.ToString(CultureInfo.InvariantCulture)
                        + "&bodies="
                        + string.Join(",", BodiesIn(builders, loose))
                        + (periodic ? "&durable=0" : "")
                        + (
                            finalEpoch != 0
                                ? "&unitEpoch=" + finalEpoch.ToString(CultureInfo.InvariantCulture)
                                : ""
                        )
                        + offline,
                    body,
                    unit,
                    periodicEpoch,
                    slot
                );
                string answer = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                // SE-2939: the unit's row ended (merged into another unit, or its last grid gone): nothing to keep,
                // and a final state waiting for this save may go.
                if ((int)response.StatusCode == 410)
                {
                    kept = true;
                    Log("auto-save of unit " + unit + " not needed: the unit has ended");
                    return;
                }
                if (!response.IsSuccessStatusCode)
                    throw new InvalidOperationException((int)response.StatusCode + " " + answer);
                RequireStored(answer);
                kept = true;
                LostUnseen.TryRemove(unit, out _);
                SavedAt(unit, capturedMs);
                Interlocked.Increment(ref m_unitSaves);
                Interlocked.Add(ref m_unitSaveBytes, body.Length);
            }
            catch (Exception exception)
            {
                Interlocked.Increment(ref m_unitSaveErrors);
                Log(
                    "auto-save of unit "
                        + unit
                        + " failed ("
                        + (body?.Length ?? 0)
                        + " bytes): "
                        + exception.Message
                );
            }
            finally
            {
                Saving.TryRemove(unit, out _);
                slot?.Release();
                done?.Invoke(kept);
            }
        });
    }

    /// <summary>SE-3453: a save counts as stored only when the Registry says so: {"kept":true}, or false when it holds this
    /// stamp or a newer one. Any other answer throws, and the save is sent again.</summary>
    internal static void RequireStored(string answer)
    {
        using var json = System.Text.Json.JsonDocument.Parse(answer);
        json.RootElement.GetProperty("kept").GetBoolean();
    }

    // The limit of an upload is UnitSaveLimit's; the client's own only backs it up.
    private static readonly HttpClient SaveClient = UnitSaveClient();

    private static HttpClient UnitSaveClient()
    {
        HttpClient client = ClusterHttp.Client(
            TimeSpan.FromMilliseconds(2 * UnitSaveLimit.UploadMs)
        );
        ClusterRuntime.AuthorizeRegistryClient(client);
        return client;
    }

    /// <summary>Uploads a unit's save within <see cref="UnitSaveLimit"/>; blocks the calling write thread.</summary>
    private static HttpResponseMessage PostSave(
        string url,
        byte[] body,
        long unit,
        long periodicEpoch,
        UnitSaveSlots.Slot slot
    )
    {
        using var cancel = new CancellationTokenSource();
        long started = Environment.TickCount64;
        Task<HttpResponseMessage> post = SaveClient.PostAsync(
            url,
            new ByteArrayContent(body),
            cancel.Token
        );
        while (Task.WaitAny([post], 250) < 0)
        {
            long elapsed = Environment.TickCount64 - started;
            if (
                !UnitSaveLimit.Over(
                    elapsed,
                    ClusterRuntime.PauseRequested,
                    periodicEpoch != 0,
                    FinalPassStarted,
                    periodicEpoch == 0 || UnitService.Simulates(unit, periodicEpoch),
                    elapsed < UnitSaveLimit.SlowMs || slot == null || slot.Slow()
                )
            )
                continue;
            cancel.Cancel();
            // The call has to be over before the write counts as settled.
            Task.WaitAny([post]);
            if (post.IsCompletedSuccessfully)
                break;
            throw new TimeoutException(
                "not stored within " + elapsed / 1000 + " s",
                post.Exception
            );
        }
        return post.GetAwaiter().GetResult();
    }

    private static int m_registryWrites;

    /// <summary>SE-2943: no unit save, regroup, far riders report or load of this node is on its way to the Registry. A
    /// maintenance pause is acknowledged only then (MaintenancePause.Acknowledgment): one sent just before the game
    /// thread held would land in the Registry after the node reported the pause.</summary>
    internal static bool RegistryWritesSettled => Volatile.Read(ref m_registryWrites) == 0;

    /// <summary>SE-2943: runs a Registry write off the calling thread, counted in <see cref="RegistryWritesSettled"/>
    /// from the call on. A node that stops writes all its units at once, so the writes are off the pool and limited like
    /// the reads of <see cref="ReadUnitSave"/>.</summary>
    internal static void RegistryWrite(Action write)
    {
        Interlocked.Increment(ref m_registryWrites);
        _ = Run();
        async Task Run()
        {
            await WriteSlots.WaitAsync();
            try
            {
                await OnOwnThread(() =>
                {
                    write();
                    return true;
                });
            }
            finally
            {
                WriteSlots.Release();
                Interlocked.Decrement(ref m_registryWrites);
            }
        }
    }

    private static readonly SemaphoreSlim WriteSlots = new(16);

    /// <summary>Runs a call that blocks for long on a thread outside the pool.</summary>
    private static Task<T> OnOwnThread<T>(Func<T> call) =>
        Task.Factory.StartNew(
            call,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        );

    private static void SendShadow(
        ShadowStream stream,
        MyObjectBuilder_CubeGrid[] builders,
        long stamp,
        long wall
    )
    {
        try
        {
            long started = Stopwatch.GetTimestamp();
            Dictionary<long, GridState> grids = builders.ToDictionary(
                grid => grid.EntityId,
                Encode
            );
            Dictionary<long, GridState> baseline;
            long baseStamp,
                grant;
            string target;
            lock (stream)
            {
                baseline = stream.Acked;
                baseStamp = stream.AckedStamp;
                grant = stream.Grant;
                target = stream.Target;
            }
            byte[] body = WriteShadow(stream.Unit, grant, stamp, wall, baseStamp, grids, baseline);
            long sentMs = Environment.TickCount64;
            Interlocked.Add(ref m_shadowEncodeTicks, Stopwatch.GetTimestamp() - started);
            UnitFaults.LinkDelay();
            string control = SpawnDirectorService.ResolveNodeControl(target).Control;
            using HttpResponseMessage response = Http.PostAsync(
                    control.TrimEnd('/')
                        + "/cluster/ghost-shadow?source="
                        + Uri.EscapeDataString(NodeId)
                        + "&unit="
                        + stream.Unit.ToString(CultureInfo.InvariantCulture),
                    new ByteArrayContent(body)
                )
                .GetAwaiter()
                .GetResult();
            UnitFaults.LinkDelay();
            Interlocked.Add(ref m_shadowBytesOut, body.Length);
            string answer = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            lock (stream)
            {
                if (stream.Grant != grant || stream.Target != target)
                    return;
                if (response.IsSuccessStatusCode)
                {
                    stream.Acked = grids;
                    stream.AckedStamp = stamp;
                    stream.AckedBuilders = builders;
                    stream.States++;
                    stream.Fresh =
                        baseline != null || Environment.TickCount64 - sentMs < FreshStateMs;
                    stream.LastError = null;
                    // What changed meanwhile goes at once, and the flip after it.
                    if (!stream.Fresh)
                        stream.DueMs = 0;
                }
                else if (
                    (int)response.StatusCode == 409
                    && answer.Contains("\"players\"", StringComparison.Ordinal)
                )
                    // It waits for a player there and has applied nothing: what it holds is still the baseline.
                    stream.LastError = "409 " + answer;
                else
                {
                    // The target holds another baseline or refuses this grant: the next state is a snapshot.
                    stream.Acked = null;
                    stream.AckedStamp = 0;
                    stream.Refusals++;
                    stream.LastError = (int)response.StatusCode + " " + answer;
                }
            }
        }
        catch (Exception exception)
        {
            lock (stream)
            {
                stream.Acked = null;
                stream.AckedStamp = 0;
                stream.LastError = exception.Message;
            }
        }
        finally
        {
            Interlocked.Exchange(ref stream.Sending, 0);
        }
    }

    /// <summary>Handler thread: GET /cluster/ghost-shadow-sent?unit= -> the builders the target acknowledged last, for
    /// the gate check, as a partition-save entity body (gzip) with the stamp in <c>X-Shadow-Stamp</c>.</summary>
    internal static (byte[] Body, long Stamp, int Grids) ShadowSent(long unit)
    {
        if (!Streams.TryGetValue(unit, out ShadowStream stream))
            throw new InvalidOperationException("no shadow stream of unit " + unit);
        MyObjectBuilder_CubeGrid[] builders;
        long stamp;
        lock (stream)
        {
            builders = stream.AckedBuilders;
            stamp = stream.AckedStamp;
        }
        return (
            Zip(
                PartitionSaveFile.SerializeEntities(
                    builders.Cast<MyObjectBuilder_EntityBase>().ToList()
                )
            ),
            stamp,
            builders.Length
        );
    }

    // ------------------------------------------------------------------ target

    /// <summary>The shadow of one unit on the target: the source's state as last applied.</summary>
    private sealed class ShadowUnit
    {
        public long Unit;
        public string Source;
        public long Grant;
        public long Stamp;
        public long WallTicks;
        public Dictionary<long, GridState> Grids = new();
        public long States;
        public string PluginStates;

        /// <summary>SE-3072: what came along with the end marker; null before it.</summary>
        public LooseState[] Loose;
        public long Patched;
        public long Rebuilt;

        /// <summary>SE-3168: how long the final state took to read at the start.</summary>
        public double DecodeMs;

        /// <summary>SE-2852: when the last state arrived, and the announced T this node acked (local ms).</summary>
        public long LastStateMs;
        public long AckedTMs;
    }

    /// <summary>Game thread.</summary>
    private static readonly Dictionary<long, ShadowUnit> Shadows = new();

    /// <summary>Handler thread: POST /cluster/ghost-shadow?source= with a shadow body. 409 when the unit's state refuses
    /// it (<see cref="UnitNodeState.OnDelta"/>) or a delta does not follow the state this node holds.</summary>
    internal static (int Status, object Answer) OnShadow(
        string source,
        byte[] body,
        string position = null,
        string sum = null
    )
    {
        if (Volatile.Read(ref UnitFaults.Cut) == 1)
            return (503, new { applied = false, reason = "test: cut" });
        ShadowMessage message = ReadShadow(body);
        Interlocked.Add(ref m_shadowBytesIn, body.Length);
        List<AheadGrid> compare = MySandboxGameInvoke(() => WorthAhead(message));
        ShadowAhead ahead = compare == null ? null : WorkAhead(message, compare);
        (int status, object answer) = MySandboxGameInvoke(() =>
            ApplyShadow(source, message, position, sum, ahead)
        );
        if (message.End && status == 200 && UnitFaults.Take(ref UnitFaults.DropStarted))
            return (
                503,
                new { applied = true, reason = "test: the answer to the end marker is dropped" }
            );
        return (status, answer);
    }

    private static (int, object) ApplyShadow(
        string source,
        ShadowMessage message,
        string position,
        string sum,
        ShadowAhead ahead
    )
    {
        long started = Stopwatch.GetTimestamp();
        // SE-2852: an end marker repeated after this node started at its grant is answered again.
        if (message.End && UnitService.StateOf(message.Unit) == (UnitNodeState.Sim, message.Grant))
            return (
                200,
                new
                {
                    applied = true,
                    started = true,
                    repeated = true,
                }
            );
        Shadows.TryGetValue(message.Unit, out ShadowUnit shadow);
        if (
            !message.Snapshot
            && (
                shadow == null || shadow.Stamp != message.BaseStamp || shadow.Grant != message.Grant
            )
        )
            return (
                409,
                new
                {
                    applied = false,
                    reason = "base",
                    held = shadow?.Stamp ?? 0,
                }
            );
        if (!message.End && WaitsForPlayers(message))
            return (409, new { applied = false, reason = "players" });
        // SE-3168: nothing of it is applied until all of its grids stand here, each built over several frames.
        if (!message.End && BuildsMissing(source, message, shadow, ahead) is > 0 and var missing)
        {
            // SE-3407: the owner isn't silent (AskIfSilent), however long a build takes that a later state brought.
            if (shadow?.Grant == message.Grant)
                shadow.LastStateMs = Environment.TickCount64;
            return (
                409,
                new
                {
                    applied = false,
                    reason = "building",
                    missing,
                }
            );
        }
        if (
            !UnitService.OnShadowState(
                message.Unit,
                message.Grant,
                message.Stamp,
                shadow?.Stamp ?? 0
            )
        )
            return (409, new { applied = false, reason = "refused" });
        // A snapshot after a lost or refused state still patches what this node holds of the same grant.
        Dictionary<long, GridState> previous =
            message.Snapshot && shadow != null && shadow.Grant == message.Grant
                ? shadow.Grids
                : null;
        // Its grids are plain ghosts again, which take this grant's first state in place.
        if (shadow != null && shadow.Grant != message.Grant)
            DowngradeUnit(message.Unit);
        if (shadow == null || message.Snapshot || shadow.Grant != message.Grant)
            shadow = Shadows[message.Unit] = new ShadowUnit
            {
                Unit = message.Unit,
                Source = source,
                Grant = message.Grant,
            };
        HashSet<long> steady = message.End ? new() : null;
        int patched = 0,
            rebuilt = 0;
        foreach (
            (
                long grid,
                byte[] header,
                List<(long Key, byte[] Bytes)> sentChanged,
                List<long> sentRemoved
            ) in message.Grids
        )
        {
            // held: the unit's last state here, which a state goes on from. old: what the entity shows, which is
            // another one for a plain ghost and for an outdated shadow.
            if (!shadow.Grids.TryGetValue(grid, out GridState held))
                previous?.TryGetValue(grid, out held);
            GridState old = held;
            // SE-2916: a full ghost of the unit that knows what it shows takes the first state in place.
            bool fromGhost = false;
            string stale = null;
            if (
                old == null
                && message.Snapshot | BuildsOverFrames
                && Ghosts.TryGetValue(grid, out Ghost plain)
                && plain.Unit == 0
                && (plain.State != null || BuildsOverFrames)
                && plain.Built == Detail.Full
                && plain.Entity is { MarkedForClose: false }
            )
            {
                old = plain.State;
                if (old == null)
                    stale = "its builder is unknown";
                plain.Unit = message.Unit;
                plain.Source = source;
                fromGhost = true;
            }
            // SE-3168: it doesn't show the last state, but an older one or one nobody knows.
            else if (old != null && Ghosts.TryGetValue(grid, out Ghost kept) && kept.Stale != null)
            {
                stale = kept.Stale;
                old = kept.State;
            }
            AheadGrid done = ahead?.Of(grid, held, old);
            GridState next =
                done?.Next
                ?? Next(
                    message.Snapshot ? null : held,
                    header ?? held?.Header,
                    sentChanged,
                    sentRemoved
                );
            if (next.Header == null)
                return (
                    409,
                    new
                    {
                        applied = false,
                        reason = "header",
                        grid,
                    }
                );
            // The previous shadow and the end marker agree on pose and velocities.
            // A plain ghost can be stale and is not evidence that the ship was resting.
            if (message.End && held != null && Same(held.Header, next.Header))
                steady.Add(grid);
            shadow.Grids[grid] = next;
            // SE-3168: the start builds the whole unit again from this state, whatever its grids show.
            if (
                message.End
                && RebuildsAtEnd(message)
                && Ghosts.TryGetValue(grid, out Ghost last)
                && last.Unit == message.Unit
            )
            {
                last.State = old;
                last.Stale ??= "subgrids";
                last.Revision++;
                Watched[grid] = source;
                continue;
            }
            bool partly = false;
            string cause =
                old == null
                    ? stale
                    : PatchCause(
                        grid,
                        next,
                        () =>
                            done?.Change
                            ?? CompareSent(
                                message,
                                held,
                                old,
                                next,
                                header,
                                sentChanged,
                                sentRemoved
                            ),
                        out partly
                    );
            // SE-3168: the ghost keeps what it shows. The end marker builds the grid from the unit's state, once.
            if (cause != null && BuildsOverFrames && Outdated(grid, message.Unit, cause))
            {
                Ghosts[grid].State = partly ? null : old;
                Watched[grid] = source;
                CountRebuild(cause);
                continue;
            }
            if (old != null && cause == null)
            {
                patched++;
                Ghosts[grid].Stale = null;
                Ghosts[grid].State = null;
                if (fromGhost)
                {
                    Watched[grid] = source;
                    Interlocked.Increment(ref m_keptUpgrades);
                }
                continue;
            }
            if (fromGhost)
                Log("ghost of grid " + grid + " is built again as a shadow: " + cause);
            else if (old == null && Ghosts.TryGetValue(grid, out Ghost shown) && shown.Unit == 0)
                Log(
                    "ghost of grid "
                        + grid
                        + " is built again as a shadow: "
                        + (shown.State == null ? "its builder is unknown" : shown.Built + " detail")
                );
            if (cause != null)
                CountRebuild(cause);
            Install(source, grid, auto: true, Detail.Full, Assemble(next), 0, message.Unit);
            // Its build over several frames, when one is under way, has no use any more.
            Ghosts[grid].BuiltFor = message.Grant;
            Watched[grid] = source;
            if (old != null)
                rebuilt++;
        }
        foreach (
            long grid in message.Gone.Concat(
                previous?.Keys.Where(key => !shadow.Grids.ContainsKey(key)) ?? []
            )
        )
        {
            shadow.Grids.Remove(grid);
            Downgrade(grid, message.Unit);
        }
        shadow.Stamp = message.Stamp;
        shadow.WallTicks = message.WallTicks;
        shadow.PluginStates = message.PluginStates;
        shadow.Loose = message.Loose;
        shadow.LastStateMs = Environment.TickCount64;
        shadow.States++;
        shadow.Patched += patched;
        shadow.Rebuilt += rebuilt;
        SeenStamp(message.Stamp);
        Interlocked.Increment(ref m_shadowStatesIn);
        Interlocked.Add(ref m_shadowPatched, patched);
        Interlocked.Add(ref m_shadowRebuilt, rebuilt);
        Interlocked.Add(ref m_shadowApplyTicks, Stopwatch.GetTimestamp() - started);
        Interlocked.Exchange(ref m_nextSubscribeMs, 0);
        // SE-3168: the unit would start from another state than its owner stopped with. The owner sends the whole of it.
        if (message.End && !message.Snapshot && sum != null)
        {
            if (UnitFaults.Take(ref UnitFaults.LoseBlock))
                shadow
                    .Grids[message.Unit]
                    .Blocks.Remove(shadow.Grids[message.Unit].Blocks.Keys.Last());
            long summed = Stopwatch.GetTimestamp();
            string mine = Sum(shadow.Grids);
            AddCost(ref m_sumTicks, ref m_sumMaxTicks, summed);
            if (mine != sum)
            {
                shadow.Stamp = 0;
                Interlocked.Increment(ref m_sumMismatches);
                Log(
                    "unit "
                        + message.Unit
                        + " is not started at the end marker of grant "
                        + message.Grant
                        + ": its state here is not the one "
                        + source
                        + " stopped with; it sends the whole state"
                );
                return (
                    409,
                    new
                    {
                        applied = false,
                        reason = "base",
                        held = 0L,
                    }
                );
            }
        }
        // RefuseEnd too: rock cut near the unit is not here yet. The owner asked before it sent the end marker, so this
        // is a World Authority or a link that is silent.
        if (
            message.End
            && UnitService.MayStart(message.Unit, message.Grant)
            && !HoldsCuts(message.Unit, position)
        )
        {
            Interlocked.Increment(ref m_cutRefusals);
            Log(
                "unit "
                    + message.Unit
                    + " is not started at the end marker of grant "
                    + message.Grant
                    + ": this node lacks rock cut near it ("
                    + position
                    + "); "
                    + source
                    + " resumes it"
            );
            ClusterRuntime.HastenHeartbeats();
            return (
                409,
                new
                {
                    applied = true,
                    started = false,
                    reason = "voxels",
                }
            );
        }
        // SE-3029 RefuseEnd: the final state is inside a grid simulated here. No start; the owner asks the Registry,
        // whose probe binds this node, and resumes the unit.
        if (
            message.End
            && UnitService.MayStart(message.Unit, message.Grant)
            && OverlapAtEnd(shadow) is { } inside
        )
        {
            Interlocked.Increment(ref m_overlapRefusals);
            Log(
                "unit "
                    + message.Unit
                    + " is not started at the end marker of grant "
                    + message.Grant
                    + ": "
                    + inside
                    + "; "
                    + source
                    + " resumes it"
            );
            ClusterRuntime.HastenHeartbeats();
            return (
                409,
                new
                {
                    applied = true,
                    started = false,
                    reason = "overlap",
                }
            );
        }
        // RefuseEnd once more, SE-3116: a grid simulated here has blocks of the unit, which could not be built again.
        if (
            message.End
            && UnitService.MayStart(message.Unit, message.Grant)
            && HeldHere(shadow) is { } blocker
        )
        {
            Interlocked.Increment(ref m_idRefusals);
            Log(
                "unit "
                    + message.Unit
                    + " is not started at the end marker of grant "
                    + message.Grant
                    + ": "
                    + blocker
                    + "; "
                    + source
                    + " resumes it"
            );
            ClusterRuntime.HastenHeartbeats();
            return (
                409,
                new
                {
                    applied = true,
                    started = false,
                    reason = "ids",
                }
            );
        }
        // SE-2852 OnEnd: the end marker starts this node from the shadow it just completed.
        bool startedHere = message.End && UnitService.OnEnd(message.Unit, message.Grant);
        if (startedHere)
        {
            StartFromShadow(shadow, steady, ahead);
            // SE-3074: the Gateway moves the players aboard once it hears of the start. At the usual pace that took
            // up to a second, in which they stood still.
            ClusterRuntime.WakeHeartbeat();
        }
        return (
            200,
            new
            {
                applied = true,
                stamp = message.Stamp,
                snapshot = message.Snapshot,
                patched,
                rebuilt,
                started = startedHere,
            }
        );
    }

    /// <summary>The state after a message: what was sent on top of <paramref name="held"/>, null for a whole grid.</summary>
    private static GridState Next(
        GridState held,
        byte[] header,
        List<(long Key, byte[] Bytes)> sent,
        List<long> gone
    )
    {
        GridState next = new() { Header = header };
        if (held != null)
            next.Blocks = new(held.Blocks);
        foreach ((long key, byte[] bytes) in sent)
            next.Blocks[key] = bytes;
        foreach (long key in gone)
            next.Blocks.Remove(key);
        return next;
    }

    /// <summary>What a grid that shows <paramref name="old"/> has to change to show <paramref name="next"/>.</summary>
    private static (
        bool Header,
        List<(long Key, byte[] Bytes)> Changed,
        List<long> Removed
    ) Difference(GridState old, GridState next) =>
        (
            !Same(old.Header, next.Header),
            next.Blocks.Where(block =>
                    !old.Blocks.TryGetValue(block.Key, out byte[] was) || !Same(was, block.Value)
                )
                .Select(block => (block.Key, block.Value))
                .ToList(),
            old.Blocks.Keys.Where(key => !next.Blocks.ContainsKey(key)).ToList()
        );

    /// <summary>
    /// Game thread: applies the change of one grid to its shadow in place. Null when it was applied, else why the grid
    /// has to be rebuilt. The pose is left to the ghost feed: a shadow is placed where the source's movement predicts.
    /// </summary>
    /// <param name="partly">Some of the change may have been applied.</param>
    private static string PatchCause(
        long grid,
        GridState next,
        Func<GridChange> compare,
        out bool partly
    )
    {
        partly = false;
        if (!Ghosts.TryGetValue(grid, out Ghost ghost) || ghost.Entity == null || ghost.Unit == 0)
            return "no shadow";
        GridChange change = compare();
        if (change.Cause != null)
            return change.Cause;
        if (change.LiveStorage)
            SetStorage(ghost.Entity, change.Right);
        FollowIntegrity(ghost, next, change.Integrity);
        if (change.Paths.Count == 0)
            return null;
        try
        {
            DeltaAppliers.Apply(ghost.Entity, change.Left, change.Right, change.Paths, null);
            return null;
        }
        catch (Exception exception)
        {
            partly = true;
            return "applier: " + Shorten(exception.Message, 400);
        }
    }

    /// <summary>The change from one state of a grid to another: why the grid has to be built again, or what the appliers
    /// take.</summary>
    private sealed class GridChange
    {
        public string Cause;
        public MyObjectBuilder_CubeGrid Left,
            Right;
        public List<string> Paths = new();

        /// <summary>SE-3414: the blocks, as they are in the new state, whose integrity or build level changed. In no path.</summary>
        public List<MyObjectBuilder_CubeBlock> Integrity = new();

        /// <summary>A value of <c>flip.liveStorageKeys</c> changed, which is in no path.</summary>
        public bool LiveStorage;
    }

    /// <summary>Any thread: what was sent is the difference to the state held here. The entity follows from what it shows.
    /// </summary>
    private static GridChange CompareSent(
        ShadowMessage message,
        GridState held,
        GridState shown,
        GridState next,
        byte[] header,
        List<(long Key, byte[] Bytes)> changed,
        List<long> removed
    )
    {
        bool headerChanged = header != null;
        if (message.Snapshot || shown != held)
            (headerChanged, changed, removed) = Difference(shown, next);
        return Compare(shown, next, headerChanged, changed, removed);
    }

    private static GridChange Compare(
        GridState old,
        GridState next,
        bool headerChanged,
        List<(long Key, byte[] Bytes)> changed,
        List<long> removed
    )
    {
        if (removed.Count > 0)
            return new() { Cause = "block removed" };
        List<MyObjectBuilder_CubeBlock> before = new(),
            after = new(),
            armorBefore = new(),
            armorAfter = new(),
            integrity = new();
        foreach ((long key, byte[] bytes) in changed)
        {
            if (!old.Blocks.TryGetValue(key, out byte[] was))
                return new() { Cause = "block added" };
            MyObjectBuilder_CubeBlock one = ReadBlock(was),
                other = ReadBlock(bytes);
            // Armor has no id for a path to name, so this goes beside the paths for all of them.
            if (
                one.IntegrityPercent != other.IntegrityPercent
                || one.BuildPercent != other.BuildPercent
            )
            {
                integrity.Add(other);
                one.IntegrityPercent = other.IntegrityPercent;
                one.BuildPercent = other.BuildPercent;
            }
            (key < 0 ? armorBefore : before).Add(one);
            (key < 0 ? armorAfter : after).Add(other);
        }
        MyObjectBuilder_CubeGrid left = ReadHeader(old.Header),
            right = ReadHeader(next.Header);
        // SE-2916: an armor block's bytes can differ with nothing changed (a grid built from its builder writes some
        // defaults the loaded one left out); only a real difference needs the rebuild.
        if (armorBefore.Count > 0)
        {
            MyObjectBuilder_CubeGrid armorLeft = ReadHeader(old.Header),
                armorRight = ReadHeader(old.Header);
            armorLeft.CubeBlocks = armorBefore;
            armorRight.CubeBlocks = armorAfter;
            if (ImportRoundTrip.DiffPaths(armorLeft, armorRight).Count > 0)
                return new() { Cause = "armor block" };
        }
        if (!headerChanged && before.Count == 0)
            return new() { Integrity = integrity };
        left.CubeBlocks = before;
        right.CubeBlocks = after;
        // SE-3377: the blueprints are looked at only when nothing else decides.
        List<BlueprintPair> blueprints = TakeBlueprints(before, after);
        bool keepParts = KeepParts;
        bool liveStorage = keepParts && FollowLiveStorage(left, right);
        string storage = keepParts ? StorageChange(left, right) : null;
        WithoutPilots(left);
        WithoutPilots(right);
        List<string> paths = DeltaClassifier
            .WithoutCounts(ImportRoundTrip.DiffPaths(left, right))
            .Where(path => DeltaClassifier.Classify(path) != DeltaClassifier.Tier.Pose)
            .ToList();
        string[] causes = paths
            .Where(path =>
                DeltaClassifier.Classify(path) == DeltaClassifier.Tier.Rebuild
                || !keepParts && DeltaClassifier.NeedsParts(path)
            )
            .Select(DeltaClassifier.Where)
            .Concat(
                DeltaAppliers.WithoutApplier(left, right).Select(type => "no applier for " + type)
            )
            .Distinct()
            .Take(12)
            .ToArray();
        // SE-3358: all of them, not only the first one.
        if (storage != null)
            causes = [.. causes.Prepend("mod storage " + storage)];
        if (causes.Length > 0)
            return new() { Cause = string.Join(" + ", causes) };
        if (BlueprintChanged(blueprints))
            return new() { Cause = "blueprint" };
        return new()
        {
            Left = left,
            Right = right,
            Paths = paths,
            Integrity = integrity,
            LiveStorage = liveStorage,
        };
    }

    /// <summary>SE-3168: the seats as a ghost has them: a shadow has no pilot (<see cref="EmptySeats"/>), and what the
    /// pilot changes in the seat comes with it at the start (<see cref="Seat"/>).</summary>
    private static void WithoutPilots(MyObjectBuilder_CubeGrid builder)
    {
        EmptySeats(builder);
        foreach (
            MyObjectBuilder_Cockpit seat in builder.CubeBlocks.OfType<MyObjectBuilder_Cockpit>()
        )
        {
            seat.PilotRelativeWorld = null;
            seat.PilotGunDefinition = null;
            seat.PilotJetpackEnabled = null;
            seat.IsInFirstPersonView = false;
            seat.SitAnimation = 0;
            seat.ComponentContainer?.Components?.RemoveAll(data =>
                data.Component
                    is VRage.Game.ObjectBuilders.Components.MyObjectBuilder_HierarchyComponentBase
                    {
                        Children: null or { Count: 0 }
                    }
            );
            if (seat.ComponentContainer?.Components is { Count: 0 })
                seat.ComponentContainer = null;
        }
    }

    private static string Shorten(string text, int length = 80) =>
        text.Length <= length ? text : text.Substring(0, length);

    /// <summary>Game thread: the grid's shadow becomes a plain ghost again: it keeps its entity and the source's ids and
    /// stops following the unit's state. A grid that a merge or split took into another unit's shadow meanwhile stays in
    /// that one (SE-2849). Returns the downgraded ghost.</summary>
    private static Ghost Downgrade(long grid, long unit)
    {
        if (!Ghosts.TryGetValue(grid, out Ghost ghost) || ghost.Unit != unit)
            return null;
        ghost.Unit = 0;
        // SE-3185: a shadow took no new blocks from the feed.
        if (ghost.Lacking)
            Lacks(ghost);
        if (BuildsOverFrames)
            ghost.LastNear = Environment.TickCount64 + NextGrantMs;
        return ghost;
    }

    /// <summary>Game thread: the unit's shadow ends (the grant ended): every grid of it goes back to a plain ghost.</summary>
    internal static void DowngradeUnit(long unit)
    {
        if (!Shadows.Remove(unit, out ShadowUnit shadow))
            return;
        foreach (long grid in shadow.Grids.Keys)
        {
            // SE-2916: the ghost shows the shadow's last state, the base of its next upgrade in place.
            if (Downgrade(grid, unit) is { Built: Detail.Full } ghost && KeepEntity)
            {
                if (ghost.Stale == null)
                    ghost.State = shadow.Grids[grid];
                ghost.Stale = null;
                ghost.Revision++;
            }
        }
        Log("shadow of unit " + unit + " is a ghost again (stamp " + shadow.Stamp + ")");
    }

    /// <summary>
    /// Handler thread: GET /cluster/ghost-shadow-check?unit= - the handover gate between this node's shadow and the
    /// state the source last had acknowledged. Both sides are compared as ghosts (not editable, nothing destructible,
    /// no pilot), the only way they are meant to differ.
    /// </summary>
    internal static object ShadowCheck(long unit)
    {
        string source = MySandboxGameInvoke(() =>
            Shadows.TryGetValue(unit, out ShadowUnit shadow)
                ? shadow.Source
                : throw new InvalidOperationException("no shadow of unit " + unit)
        );
        for (int attempt = 0; ; attempt++)
        {
            string control = SpawnDirectorService.ResolveNodeControl(source).Control;
            using HttpResponseMessage response = Http.GetAsync(
                    control.TrimEnd('/')
                        + "/cluster/ghost-shadow-sent?unit="
                        + unit.ToString(CultureInfo.InvariantCulture)
                )
                .GetAwaiter()
                .GetResult();
            byte[] body = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(
                    source
                        + " has no sent state of unit "
                        + unit
                        + ": "
                        + Encoding.UTF8.GetString(body)
                );
            long stamp = long.Parse(
                response.Headers.GetValues("X-Shadow-Stamp").First(),
                CultureInfo.InvariantCulture
            );
            int count = int.Parse(
                response.Headers.GetValues("X-Shadow-Grids").First(),
                CultureInfo.InvariantCulture
            );
            MyObjectBuilder_EntityBase[] sourceBuilders = PartitionSaveFile.DeserializeEntities(
                Unzip(body),
                count
            );
            object result = MySandboxGameInvoke<object>(() =>
            {
                ShadowUnit shadow = Shadows[unit];
                if (shadow.Stamp != stamp)
                    return null;
                List<MyObjectBuilder_EntityBase> mine = new();
                foreach (MyObjectBuilder_EntityBase builder in sourceBuilders)
                {
                    Prepare((MyObjectBuilder_CubeGrid)builder, keepIds: true);
                    if (
                        Ghosts.TryGetValue(builder.EntityId, out Ghost ghost)
                        && ghost.Entity != null
                    )
                        mine.Add(ghost.Entity.GetObjectBuilder());
                }
                List<string> residuals = ImportRoundTrip.Residuals(
                    sourceBuilders.OrderBy(b => b.EntityId).ToArray(),
                    mine.OrderBy(b => b.EntityId).ToArray()
                );
                return new
                {
                    unit,
                    stamp,
                    grids = sourceBuilders.Length,
                    shadowGrids = mine.Count,
                    blocks = mine.OfType<MyObjectBuilder_CubeGrid>().Sum(g => g.CubeBlocks.Count),
                    equal = residuals.Count == 0 && mine.Count == sourceBuilders.Length,
                    residuals = residuals.Take(20).ToArray(),
                    states = shadow.States,
                    patched = shadow.Patched,
                    rebuilt = shadow.Rebuilt,
                };
            });
            if (result != null)
                return result;
            if (attempt >= 20)
                throw new TimeoutException(
                    "the shadow of unit " + unit + " never matched the sent stamp"
                );
            Thread.Sleep(100);
        }
    }

    /// <summary>The shadow part of GET /cluster/ghosts.</summary>
    private static object ShadowStatus(bool reset)
    {
        object result = new
        {
            streams = Streams
                .Values.Select(stream =>
                {
                    lock (stream)
                        return (object)
                            new
                            {
                                unit = stream.Unit,
                                grant = stream.Grant,
                                target = stream.Target,
                                stamp = stream.AckedStamp,
                                states = stream.States,
                                refusals = stream.Refusals,
                                error = stream.LastError,
                            };
                })
                .ToArray(),
            shadows = Shadows
                .Values.Select(shadow =>
                    (object)
                        new
                        {
                            unit = shadow.Unit,
                            source = shadow.Source,
                            grant = shadow.Grant,
                            stamp = shadow.Stamp,
                            ageMs = (DateTime.UtcNow.Ticks - shadow.WallTicks)
                                / TimeSpan.TicksPerMillisecond,
                            grids = shadow.Grids.Count,
                            states = shadow.States,
                            patched = shadow.Patched,
                            rebuilt = shadow.Rebuilt,
                        }
                )
                .ToArray(),
            captureUs = Ticks(Interlocked.Read(ref m_shadowCaptureTicks)),
            captures = Interlocked.Read(ref m_shadowCaptures),
            encodeUs = Ticks(Interlocked.Read(ref m_shadowEncodeTicks)),
            bytesOut = Interlocked.Read(ref m_shadowBytesOut),
            bytesIn = Interlocked.Read(ref m_shadowBytesIn),
            statesIn = Interlocked.Read(ref m_shadowStatesIn),
            patched = Interlocked.Read(ref m_shadowPatched),
            rebuilt = Interlocked.Read(ref m_shadowRebuilt),
            applyUs = Ticks(Interlocked.Read(ref m_shadowApplyTicks)),
            rebuildCauses = RebuildCausesCopy(),
            unitSaves = Interlocked.Read(ref m_unitSaves),
            unitSaveBytes = Interlocked.Read(ref m_unitSaveBytes),
            unitSaveErrors = Interlocked.Read(ref m_unitSaveErrors),
            unitSavesUnchanged = Interlocked.Read(ref m_unitSavesUnchanged),
            unitSavesDeferred = Interlocked.Read(ref m_unitSavesDeferred),
            unitNeighborsWoken = Interlocked.Read(ref m_neighborsWoken),
            physicsWorldsStepped = Interlocked.Read(
                ref Shared.Patches.MyPhysicsIdleWorldsPatch.SteppedWorlds
            ),
            physicsWorldsSkipped = Interlocked.Read(
                ref Shared.Patches.MyPhysicsIdleWorldsPatch.SkippedWorlds
            ),
            physicsStepUs = Ticks(MyPhysicsSeams.StepWallTicks),
            unitSavesInFlight = SaveSlots.InFlight,
            ownedUnits = m_ownedUnits,
            oldestUnitSaveAgeS = m_oldestSaveAgeS,
            p95UnitSaveAgeS = m_p95SaveAgeS,
        };
        if (reset)
        {
            Interlocked.Exchange(ref m_shadowCaptureTicks, 0);
            Interlocked.Exchange(ref m_shadowCaptures, 0);
            Interlocked.Exchange(ref m_shadowEncodeTicks, 0);
            Interlocked.Exchange(ref m_shadowBytesOut, 0);
            Interlocked.Exchange(ref m_shadowBytesIn, 0);
            Interlocked.Exchange(ref m_shadowStatesIn, 0);
            Interlocked.Exchange(ref m_shadowPatched, 0);
            Interlocked.Exchange(ref m_shadowRebuilt, 0);
            Interlocked.Exchange(ref m_shadowApplyTicks, 0);
            lock (RebuildCauses)
                RebuildCauses.Clear();
        }
        return result;
    }

    private static Dictionary<string, int> RebuildCausesCopy()
    {
        lock (RebuildCauses)
            return new Dictionary<string, int>(RebuildCauses);
    }
}

/// <summary>SE-2851: set on the game thread while a shadow state is captured. The programmable block patch then leaves
/// the script's Save() out of GetObjectBuilder.</summary>
internal static class ShadowCapture
{
    [ThreadStatic]
    internal static bool Active;
}
