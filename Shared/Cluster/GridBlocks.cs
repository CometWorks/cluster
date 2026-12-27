using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using HarmonyLib;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using VRage;
using VRage.Game;
using VRage.Game.ModAPI;
using VRage.Network;
using VRage.Utils;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-3007: the blocks of a grid as a client holds them, as a hash per block. The node that takes over a client's copy
/// of a grid (<see cref="KeptView"/>) compares it with its own grid and sends that one client the differences as the
/// game's own block events: removed, built, integrity, paint, owner. So are the texts (<see cref="BlockTexts"/>).
/// Bone deformation is not compared.
/// </summary>
internal sealed class GridBlocks
{
    /// <summary>More blocks to build or change than this, and streaming the grid again is cheaper for the client. Blocks
    /// that are only gone don't count: one message takes off thousands.</summary>
    internal const int MaxPatches = 500;

    /// <summary>In one message, as a node sends them when a grid it has splits (<c>GhostGrids.MaxDamageCells</c>).</summary>
    private const int MaxRemoved = 5000;

    internal long Grid;
    internal int Count;

    /// <summary>Over all blocks, whatever their order.</summary>
    internal ulong Sum;

    /// <summary>Over <see cref="Names"/>.</summary>
    internal ulong Texts;

    /// <summary>Per block position its hash: the upper half says what block it is, the lower half its state. Null when
    /// the view had too many blocks to list: then a difference means a new stream.</summary>
    internal List<(Vector3I At, uint Hash)> Blocks = new();

    /// <summary>Blocks whose integrity the client may have otherwise (<see cref="LateIntegrity"/>): they go with another
    /// state, and the next node sends the client its own.</summary>
    internal HashSet<Vector3I> Unsure;

    /// <summary>The client's copy is a ghost this node showed it: a later ghost knows nothing older than that.</summary>
    internal bool OfGhost;

    /// <summary>SE-3202: when the client last got a part of what it lacks and more is to come (ms), 0: nothing is.</summary>
    internal long PartMs;

    /// <summary>What the client was shown in the meantime, over <see cref="Blocks"/>: the block's new hash, null for one
    /// that is gone. Without this a block that was taken off and built again would count as one the client has.</summary>
    private readonly Dictionary<Vector3I, uint?> m_shown = new();

    /// <summary>The new blocks that the client may have refused (<see cref="Sent"/>).</summary>
    private readonly Dictionary<Vector3I, uint> m_offered = new();

    /// <summary>Per cell of a terminal block the hash of its texts (SE-3107). Null when they are not known.</summary>
    internal Dictionary<Vector3I, uint> Names;

    /// <summary>SE-3117: when a piece last took blocks out of this copy. This node's grid is newer than the copy then,
    /// also as a ghost. 0: no piece did, or what else is gone went from the client too.</summary>
    internal long SplitMs;

    /// <summary>SE-3185: the blocks of a ghost that the client's own copy didn't have when the ghost took it over.</summary>
    internal List<Vector3I> Lacks;
    internal long LacksMs;

    /// <summary>SE-3117: all but these cells is matched with the owner's grid. The grid has lost them, the client still
    /// shows them until the pieces they are in have come. Null: nothing is matched yet.</summary>
    internal HashSet<Vector3I> Rest;

    /// <summary>What the client has where, for <see cref="Has"/>: made when first asked for.</summary>
    private Dictionary<Vector3I, uint> m_byCell;

    /// <summary>The state had no room for the names: only <see cref="Texts"/> tells whether one changed.</summary>
    internal bool NamesLeftOut;

    /// <summary>As <see cref="m_shown"/>, for the texts of blocks the client got built.</summary>
    private readonly Dictionary<Vector3I, uint> m_shownNames = new();

    /// <summary>The grids hashed since the last update: several clients often leave together.</summary>
    private static readonly Dictionary<MyCubeGrid, GridBlocks> Hashed = new();

    private static readonly Dictionary<MyDefinitionId, ulong> Definitions = new();
    private static readonly Dictionary<MyStringHash, ulong> Skins = new();

    private static long m_ticks,
        m_blocks;

    /// <summary>What hashing took on the game thread since the node started.</summary>
    internal static object Cost =>
        new { blocks = m_blocks, ms = m_ticks * 1000 / Stopwatch.Frequency };

    /// <summary>Every update.</summary>
    internal static void Tick() => Hashed.Clear();

    /// <summary>Game thread. The result is shared: nobody changes it.</summary>
    /// <param name="names">With the names, for a client that leaves.</param>
    internal static GridBlocks Of(MyCubeGrid grid, bool names = false)
    {
        long started = Stopwatch.GetTimestamp();
        // The count: blocks built or removed since.
        if (!Hashed.TryGetValue(grid, out GridBlocks known) || known.Count != grid.CubeBlocks.Count)
        {
            known = Hashed[grid] = Hash(grid);
            m_blocks += known.Count;
        }
        if (names && known.Names == null)
        {
            known.Names = BlockTexts.HashesOf(grid);
            known.Texts = BlockTexts.SumOf(known.Names);
        }
        m_ticks += Stopwatch.GetTimestamp() - started;
        return known;
    }

    /// <summary>One client's own copy of a shared result, for <see cref="Show"/>.</summary>
    internal GridBlocks Own() =>
        new()
        {
            Grid = Grid,
            Count = Count,
            Sum = Sum,
            Texts = Texts,
            Blocks = Blocks,
            Names = Names,
            NamesLeftOut = NamesLeftOut,
        };

    /// <summary>The client was sent these cells as they are in <paramref name="grid"/> now.</summary>
    /// <param name="built">As blocks it didn't have, so nobody knows its texts of them.</param>
    internal void Show(MyCubeGrid grid, IEnumerable<Vector3I> cells, bool built = false)
    {
        foreach (Vector3I cell in cells)
            Sent(
                cell,
                grid.GetCubeBlock(cell) is { } block && block.Position == cell
                    ? HashOf(block)
                    : null,
                built && BlockTexts.At(grid, cell) != null ? BlockTexts.Unknown : null,
                built
            );
    }

    /// <summary>The client ignores the changes of a block that it doesn't have. While it still has blocks that are gone
    /// here (<see cref="SplitMs"/>), it refuses a new one in their place. So neither says that it has the block, and it
    /// gets that later (<see cref="NewSince"/>).</summary>
    internal void Sent(Vector3I cell, uint? hash, uint? name = null, bool built = false)
    {
        if (hash is not { } now || built && SplitMs == 0 || Has(cell, now))
            Show(cell, hash, name);
        else if (built)
            m_offered[cell] = now;
    }

    /// <summary>The blocks of <paramref name="now"/> that the client isn't known to have. It ignores one that it has.</summary>
    internal List<Vector3I> NewSince(GridBlocks now)
    {
        List<Vector3I> build = new();
        Compare(Current(), now, new(), build, new());
        return build;
    }

    /// <summary>After the last piece: the blocks that go once more. The client may have refused one while an old block was
    /// in its way, also when the pieces have taken all of those since.</summary>
    internal List<Vector3I> Refused(GridBlocks now) =>
        m_offered.Count == 0 && (Rest == null || RestLeft().Count == 0) ? new() : NewSince(now);

    internal void Show(Vector3I cell, uint? hash, uint? name = null)
    {
        m_shown[cell] = hash;
        m_offered.Remove(cell);
        if (hash == null)
            m_shownNames.Remove(cell);
        if (name is { } texts)
            m_shownNames[cell] = texts;
    }

    /// <summary>With what was shown since in it; this one when that is nothing.</summary>
    internal GridBlocks Current()
    {
        if (m_shown.Count == 0)
            return this;
        // Not listed: the sum matches no grid any more, and the grid is streamed again.
        if (Blocks == null)
            return new GridBlocks
            {
                Grid = Grid,
                Count = Count,
                Sum = ~Sum,
                Texts = Texts,
                Blocks = null,
            };
        GridBlocks current = new GridBlocks
        {
            Grid = Grid,
            Texts = Texts,
            NamesLeftOut = NamesLeftOut,
        };
        if (Names != null)
        {
            current.Names = new Dictionary<Vector3I, uint>(Names);
            foreach ((Vector3I at, uint? hash) in m_shown)
                if (m_shownNames.TryGetValue(at, out uint name))
                    current.Names[at] = name;
                else if (hash == null)
                    current.Names.Remove(at);
            current.Texts = BlockTexts.SumOf(current.Names);
        }
        foreach ((Vector3I at, uint hash) in Blocks)
            if (!m_shown.ContainsKey(at))
                current.Add(at, hash);
        foreach ((Vector3I at, uint? hash) in m_shown)
            if (hash is { } shown)
                current.Add(at, shown);
        return current;
    }

    private static GridBlocks Hash(MyCubeGrid grid)
    {
        GridBlocks all = new GridBlocks { Grid = grid.EntityId };
        all.Blocks.Capacity = grid.CubeBlocks.Count;
        foreach (MySlimBlock block in grid.CubeBlocks)
            all.Add(block.Position, HashOf(block));
        return all;
    }

    internal void Add(Vector3I at, uint hash)
    {
        Count++;
        Blocks.Add((at, hash));
        Sum += StableNetworkIds.Mix(
            StableNetworkIds.Mix(((ulong)(uint)at.X << 32) | (uint)at.Y)
                + (((ulong)(uint)at.Z << 32) | hash)
        );
    }

    /// <summary>SE-3117: the client's copy has this very block in this place. A piece that broke off a grid keeps the
    /// places and the entity ids of its blocks. One in 65,536 other blocks in the same place passes for it.</summary>
    /// <param name="hash"><see cref="HashOf"/> of the block, whose state may differ.</param>
    internal bool Has(Vector3I at, uint hash)
    {
        if (m_shown.TryGetValue(at, out uint? shown))
            return shown is { } now && now >> 16 == hash >> 16;
        if (m_byCell == null)
        {
            m_byCell = new Dictionary<Vector3I, uint>(Blocks?.Count ?? 0);
            foreach ((Vector3I cell, uint each) in Blocks ?? [])
                m_byCell[cell] = each;
        }
        return m_byCell.TryGetValue(at, out uint had) && had >> 16 == hash >> 16;
    }

    /// <summary>As <see cref="Has"/>, or it may have refused it.</summary>
    internal bool MayHave(Vector3I at, uint hash) =>
        Has(at, hash) || m_offered.TryGetValue(at, out uint offered) && offered >> 16 == hash >> 16;

    /// <summary>The cells of the client's blocks where <paramref name="there"/> says that there is none.</summary>
    internal List<Vector3I> Gone(Func<Vector3I, bool> there) =>
        (Current().Blocks ?? []).Select(block => block.Item1).Where(cell => !there(cell)).ToList();

    internal static uint HashOf(MySlimBlock block)
    {
        ulong what =
            Cached(Definitions, block.BlockDefinition.Id)
            ^ StableNetworkIds.Mix(
                (ulong)(block.FatBlock?.EntityId ?? 0)
                    + ((ulong)block.Orientation.Forward << 4)
                    + (ulong)block.Orientation.Up
            );
        ulong state =
            Cached(Skins, block.SkinSubtypeId)
            ^ StableNetworkIds.Mix(
                ((ulong)block.ColorMaskHSV.PackHSVToUint() << 32)
                    + ((ulong)Step(block.BuildIntegrity, block.MaxIntegrity) << 16)
                    + Step(block.Integrity, block.MaxIntegrity)
            )
            ^ StableNetworkIds.Mix(
                (ulong)(block.FatBlock?.OwnerId ?? 0)
                    + (ulong)(block.FatBlock?.IDModule?.ShareMode ?? 0)
            );
        return (uint)(StableNetworkIds.Mix(what) << 16)
            | (uint)(StableNetworkIds.Mix(state) & 0xffff);
    }

    /// <summary>The hash of a name that many blocks share. The name, as a hash code need not be the same on every node.</summary>
    private static ulong Cached<T>(Dictionary<T, ulong> names, T name)
    {
        if (!names.TryGetValue(name, out ulong hash))
            names[name] = hash = StableNetworkIds.HashOf(name.ToString());
        return hash;
    }

    /// <summary>In steps of 0.5 %: two nodes' floats differ a little. A step's edge between them costs one event that
    /// changes nothing.</summary>
    private static uint Step(float value, float max) => (uint)Math.Round(200 * value / max);

    /// <summary>What turns <paramref name="had"/> into <paramref name="now"/>; false when it is too much.</summary>
    internal static bool Compare(
        GridBlocks had,
        GridBlocks now,
        List<Vector3I> remove,
        List<Vector3I> build,
        List<Vector3I> change
    )
    {
        if (had.Sum == now.Sum && had.Count == now.Count)
            return true;
        if (had.Blocks == null || now.Blocks == null)
            return false;
        Dictionary<Vector3I, uint> old = new Dictionary<Vector3I, uint>(had.Blocks.Count);
        foreach ((Vector3I at, uint hash) in had.Blocks)
            old[at] = hash;
        foreach ((Vector3I at, uint hash) in now.Blocks)
            if (!old.Remove(at, out uint before))
                build.Add(at);
            else if (before >> 16 != hash >> 16)
            {
                remove.Add(at);
                build.Add(at);
            }
            else if (before != hash)
                change.Add(at);
        remove.AddRange(old.Keys);
        return build.Count + change.Count <= MaxPatches;
    }

    /// <summary>Takes what is only gone out of <paramref name="changes"/>: it stays as <see cref="Rest"/>.</summary>
    internal void LeaveRest(Changes changes)
    {
        Rest = changes.Remove.Except(changes.Build).ToHashSet();
        changes.Remove.RemoveAll(Rest.Contains);
    }

    /// <summary>What of <see cref="Rest"/> the client still has: no piece took it.</summary>
    internal List<(Vector3I At, uint Hash)> RestLeft() =>
        (Current().Blocks ?? []).Where(one => Rest.Contains(one.At)).ToList();

    /// <summary>The cells whose texts the client has otherwise. A block it doesn't have comes with its own.</summary>
    internal static List<Vector3I> Renamed(
        Dictionary<Vector3I, uint> had,
        Func<Vector3I, uint?> now
    ) =>
        had.Where(one => now(one.Key) is { } hash && hash != one.Value).Select(x => x.Key).ToList();

    /// <summary>The only client an event raised on this thread goes to; 0 for all.</summary>
    [field: ThreadStatic]
    internal static ulong OnlyClient { get; private set; }

    /// <summary>What a client needs to have <see cref="Grid"/> as it is here.</summary>
    internal sealed class Changes
    {
        internal MyCubeGrid Grid;

        /// <summary>The texts the client has. Null when they are not compared.</summary>
        internal Dictionary<Vector3I, uint> Names;

        /// <summary>The client's copy is as the grid here.</summary>
        internal bool Same;

        /// <summary>SE-3202: there are more, these are the first <see cref="MaxPatches"/> of them.</summary>
        internal bool More;

        /// <summary>Leaves the first <paramref name="max"/> new and changed blocks, and all that are only gone. A block in
        /// the place of another one takes its removal along.</summary>
        internal void Limit(int max)
        {
            More = Build.Count + Change.Count > max;
            if (!More)
                return;
            int built = Math.Min(Build.Count, max);
            HashSet<Vector3I> later = Build.Skip(built).ToHashSet();
            Remove.RemoveAll(later.Contains);
            Build.RemoveRange(built, Build.Count - built);
            int changed = Math.Min(Change.Count, max - built);
            Change.RemoveRange(changed, Change.Count - changed);
        }

        /// <summary>While pieces still come, the blocks <paramref name="client"/> was offered wait until the last one: only
        /// then the client surely takes them (<see cref="Sent"/>). Without this each part is the first one again.</summary>
        /// <param name="hash"><see cref="HashOf"/> of the block in a cell now.</param>
        internal void LeaveOffered(GridBlocks client, Func<Vector3I, uint?> hash)
        {
            if (client.SplitMs != 0)
                Build.RemoveAll(at => hash(at) is { } now && client.MayHave(at, now));
        }

        internal readonly List<Vector3I> Remove = new(),
            Build = new(),
            Change = new();
        internal List<Vector3I> Renamed = new();
        internal int Count => Remove.Count + Build.Count + Change.Count + Renamed.Count;

        /// <summary>From a ghost: the blocks it knows are damaged, and no texts. Its own may be older than the client's.</summary>
        internal void Only(HashSet<Vector3I> cells)
        {
            Renamed.Clear();
            Names = null;
            foreach (List<Vector3I> list in new[] { Remove, Build, Change })
                list.RemoveAll(cell => !cells.Contains(cell));
        }
    }

    /// <summary>Null when the grid has to be streamed again.</summary>
    /// <param name="parts">Too many come in parts.</param>
    internal static Changes Differences(
        GridBlocks had,
        MyCubeGrid grid,
        bool names = true,
        bool parts = false
    )
    {
        GridBlocks now = Of(grid),
            client = had;
        had = had.Current();
        Changes changes = new Changes { Grid = grid };
        bool few = Compare(had, now, changes.Remove, changes.Build, changes.Change);
        if (!few && (!parts || had.Blocks == null))
            return null;
        if (parts)
        {
            changes.LeaveOffered(
                client,
                at => grid.GetCubeBlock(at) is { } block ? HashOf(block) : null
            );
            changes.Limit(MaxPatches);
        }
        if (names && had.NamesLeftOut && Of(grid, true).Texts != had.Texts)
            return null;
        if (names && had.Names != null)
        {
            changes.Names = had.Names;
            // Not the hashes of this update: a text may have changed since they were made.
            changes.Renamed = Renamed(
                had.Names,
                at => BlockTexts.At(grid, at) is { } owner ? BlockTexts.HashOf(owner) : null
            );
        }
        changes.Same = changes.Count == 0;
        return changes;
    }

    /// <summary>Game thread: sends <paramref name="client"/> the changes.</summary>
    internal static void Send(ulong client, Changes changes)
    {
        if (changes.Count == 0)
            return;
        MyCubeGrid grid = changes.Grid;
        OnlyClient = client;
        try
        {
            foreach (Vector3I[] some in changes.Remove.Chunk(MaxRemoved))
                MyMultiplayer.RaiseEvent(grid, x => x.RazeBlocksClient, some.ToList());
            foreach (
                MySlimBlock block in changes.Build.Select(grid.GetCubeBlock).Where(b => b != null)
            )
            {
                block.Orientation.GetQuaternion(out Quaternion orientation);
                long owner = block.FatBlock?.OwnerId ?? 0;
                MyMultiplayer.RaiseEvent(
                    grid,
                    x => x.BuildBlockSucess,
                    new MyCubeGrid.MyBlockVisuals(
                        block.ColorMaskHSV.PackHSVToUint(),
                        block.SkinSubtypeId
                    ),
                    new MyCubeGrid.MyBlockLocation(
                        block.BlockDefinition.Id,
                        block.Min,
                        block.Max,
                        block.Position,
                        orientation,
                        block.FatBlock?.EntityId ?? 0,
                        owner
                    ),
                    block.GetObjectBuilder(),
                    0L,
                    true,
                    owner
                );
                Owner(block);
            }
            foreach (
                MySlimBlock block in changes.Change.Select(grid.GetCubeBlock).Where(b => b != null)
            )
            {
                MyMultiplayer.RaiseEvent(
                    grid,
                    x => x.BlockIntegrityChanged,
                    block.Position,
                    block.BuildIntegrity,
                    block.Integrity,
                    MyIntegrityChangeEnum.Repair,
                    0L
                );
                MyMultiplayer.RaiseEvent(
                    grid,
                    x => x.OnSkinBlock,
                    block.Position,
                    block.Position,
                    new MyCubeGrid.MyBlockVisuals(
                        block.ColorMaskHSV.PackHSVToUint(),
                        block.SkinSubtypeId
                    ),
                    false
                );
                Owner(block);
            }
        }
        finally
        {
            OnlyClient = 0;
        }

        void Owner(MySlimBlock block)
        {
            if (block.FatBlock?.IDModule is { } module)
                MyMultiplayer.RaiseEvent(
                    grid,
                    x => x.OnChangeOwner,
                    block.FatBlock.EntityId,
                    module.Owner,
                    module.ShareMode
                );
        }
    }

    /// <summary>The events raised on this thread go to clients and are not run here (<see cref="Only"/>).</summary>
    [field: ThreadStatic]
    internal static bool ClientsOnly { get; private set; }

    /// <summary>Raises events for one client only, 0 for all, and doesn't run them here: a program that comes as an event
    /// would be compiled and started again.</summary>
    internal static void Only(ulong client, Action raise)
    {
        (ulong client, bool only) before = (OnlyClient, ClientsOnly);
        OnlyClient = client;
        ClientsOnly = true;
        try
        {
            raise();
        }
        finally
        {
            (OnlyClient, ClientsOnly) = before;
        }
    }
}

[HarmonyPatch(typeof(MyReplicationServer), "ShouldSendEvent")]
internal static class OnlyClientEventPatch
{
    [HarmonyPrefix]
    private static bool Prefix(MyClient client, ref bool __result)
    {
        if (GridBlocks.OnlyClient == 0 || GridBlocks.OnlyClient == client.State.EndpointId.Id.Value)
            return true;
        __result = false;
        return false;
    }
}

[HarmonyPatch(
    typeof(MyReplicationServer),
    "DispatchEvent",
    typeof(IPacketData),
    typeof(CallSite),
    typeof(EndpointId),
    typeof(IMyNetObject),
    typeof(Vector3D?)
)]
internal static class ClientsOnlyEventPatch
{
    /// <summary>The result says whether the caller runs the event here as well.</summary>
    [HarmonyPostfix]
    private static void Postfix(ref bool __result) => __result &= !GridBlocks.ClientsOnly;
}
