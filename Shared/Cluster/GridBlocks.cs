using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using HarmonyLib;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using VRage.Game;
using VRage.Game.ModAPI;
using VRage.Network;
using VRage.Utils;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-3007: the blocks of a grid as a client holds them, as a hash per block. The node that takes over a client's copy
/// of a grid (<see cref="KeptView"/>) compares it with its own grid and sends that one client the differences as the
/// game's own block events: removed, built, integrity, paint, owner, name, custom data. Bone deformation is not compared.
/// A changed screen text is only counted.
/// </summary>
internal sealed class GridBlocks
{
    /// <summary>More differences than this, and streaming the grid again is cheaper for the client.</summary>
    internal const int MaxPatches = 500;

    /// <summary>The most characters of names and custom data that go out as events in one update, to all clients. A block
    /// may have 64,000. Streaming the grid packs them off the game thread and sends them in pieces.</summary>
    private const int MaxTextLength = 1024 * 1024;
    private static long m_textLength;

    internal long Grid;
    internal int Count;

    /// <summary>Over all blocks, whatever their order.</summary>
    internal ulong Sum;
    internal ulong Texts;

    /// <summary>Per block position its hash: the upper half says what block it is, the lower half its state. Null when
    /// the view had too many blocks to list: then a difference means a new stream.</summary>
    internal List<(Vector3I At, uint Hash)> Blocks = new();

    /// <summary>Per terminal block the hash of its name (upper half) and custom data. A player who edits an old text
    /// overwrites the newer one (SE-3107). Empty from a node that doesn't say.</summary>
    internal readonly Dictionary<Vector3I, uint> Names = new();

    /// <summary>What the client was shown of this grid since the list was made (SE-3106): the block's hash and, for a
    /// block that was built, its name's. Null for a cell that is empty now. Only in the list of one client.</summary>
    private Dictionary<Vector3I, (uint Hash, uint? Name)?> m_shown;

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
    internal static void Tick()
    {
        Hashed.Clear();
        m_textLength = 0;
    }

    /// <summary>Game thread. The result is shared: nobody changes it.</summary>
    internal static GridBlocks Of(MyCubeGrid grid)
    {
        // The count: blocks built or removed since.
        if (Hashed.TryGetValue(grid, out GridBlocks known) && known.Count == grid.CubeBlocks.Count)
            return known;
        long started = Stopwatch.GetTimestamp();
        known = Hashed[grid] = Hash(grid);
        m_ticks += Stopwatch.GetTimestamp() - started;
        m_blocks += known.Count;
        return known;
    }

    private static GridBlocks Hash(MyCubeGrid grid)
    {
        GridBlocks all = new GridBlocks { Grid = grid.EntityId };
        all.Blocks.Capacity = grid.CubeBlocks.Count;
        foreach (MySlimBlock block in grid.CubeBlocks)
        {
            all.Add(block.Position, HashOf(block));
            if (block.FatBlock is not MyTerminalBlock terminal)
                continue;
            ulong text = StableNetworkIds.HashOf(terminal.CustomName?.ToString());
            all.Names[block.Position] = NameOf(terminal);
            if (terminal is Sandbox.ModAPI.Ingame.IMyTextSurface screen)
                text += StableNetworkIds.HashOf(screen.GetText());
            all.Texts += StableNetworkIds.Mix(text ^ (ulong)terminal.EntityId);
        }
        return all;
    }

    private static uint NameOf(MyTerminalBlock block) =>
        (uint)(StableNetworkIds.Mix(StableNetworkIds.HashOf(block.CustomName?.ToString())) << 16)
        | (uint)(HashOfData(block.CustomData) & 0xffff);

    /// <summary>A list for one client, from one that is shared.</summary>
    internal GridBlocks Copy() => (GridBlocks)MemberwiseClone();

    /// <summary>The client now has the block at <paramref name="at"/> as <paramref name="grid"/> has it. Only its name may
    /// be another one, unless it was <paramref name="built"/> for the client.</summary>
    internal void Show(MyCubeGrid grid, Vector3I at, bool built)
    {
        MySlimBlock block = grid.GetCubeBlock(at);
        Show(
            at,
            block?.Position == at
                ? (
                    HashOf(block),
                    built && block.FatBlock is MyTerminalBlock terminal ? NameOf(terminal) : null
                )
                : null
        );
    }

    internal void Show(Vector3I at, (uint Hash, uint? Name)? block)
    {
        m_shown ??= new();
        // The name of a block built a moment ago stays known when the block is hit.
        if (
            block is { Name: null } hit
            && m_shown.TryGetValue(at, out (uint Hash, uint? Name)? was)
            && was?.Name is { } name
        )
            block = (hit.Hash, name);
        m_shown[at] = block;
    }

    /// <summary>The list with what the client was shown since. Not done at each hit: a list can be long.</summary>
    internal GridBlocks Now()
    {
        if (m_shown == null)
            return this;
        // Without its blocks the list equals no grid any more: the grid is streamed again.
        if (Blocks == null)
            return new GridBlocks
            {
                Grid = Grid,
                Count = Count,
                Sum = ~Sum,
                Texts = Texts,
                Blocks = null,
            };
        GridBlocks now = new GridBlocks { Grid = Grid, Texts = Texts };
        foreach ((Vector3I at, uint hash) in Blocks)
            if (!m_shown.ContainsKey(at))
                now.Add(at, hash);
        foreach ((Vector3I at, uint name) in Names)
            if (!m_shown.TryGetValue(at, out (uint Hash, uint? Name)? shown) || shown != null)
                now.Names[at] = name;
        foreach ((Vector3I at, (uint Hash, uint? Name)? shown) in m_shown)
            if (shown is { } block)
            {
                now.Add(at, block.Hash);
                if (block.Name is { } name)
                    now.Names[at] = name;
            }
        return now;
    }

    /// <summary>Eight bytes at a time: custom data can be long.</summary>
    internal static ulong HashOfData(string text)
    {
        ulong hash = (ulong)text.Length;
        ReadOnlySpan<char> rest = text;
        foreach (ulong part in MemoryMarshal.Cast<char, ulong>(rest))
            hash = StableNetworkIds.Mix(hash ^ part);
        foreach (char left in rest[(rest.Length & ~3)..])
            hash = StableNetworkIds.Mix(hash ^ left);
        return StableNetworkIds.Mix(hash);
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

    private static uint HashOf(MySlimBlock block)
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
        return remove.Count + build.Count + change.Count <= MaxPatches;
    }

    /// <summary>The blocks whose name or custom data the client has otherwise. One it doesn't have comes with its own.</summary>
    internal static List<Vector3I> Renamed(GridBlocks had, GridBlocks now) =>
        now
            .Names.Where(one => had.Names.TryGetValue(one.Key, out uint old) && old != one.Value)
            .Select(one => one.Key)
            .ToList();

    /// <summary>The only client an event raised on this thread goes to; 0 for all.</summary>
    [field: ThreadStatic]
    internal static ulong OnlyClient { get; private set; }

    /// <summary>What a client needs to have <see cref="Grid"/> as it is here.</summary>
    internal sealed class Changes
    {
        internal MyCubeGrid Grid;
        internal bool Texts;

        /// <summary>The client's copy is as the grid here.</summary>
        internal bool Same;
        internal readonly List<Vector3I> Remove = new(),
            Build = new(),
            Change = new();
        internal List<Vector3I> Renamed;
        internal int Count => Remove.Count + Build.Count + Change.Count + Renamed.Count;

        /// <summary>From a ghost: the blocks it knows are damaged, and no names. Its own may be older than the client's.</summary>
        internal void Only(HashSet<Vector3I> cells)
        {
            Renamed.Clear();
            foreach (List<Vector3I> list in new[] { Remove, Build, Change })
                list.RemoveAll(cell => !cells.Contains(cell));
        }
    }

    /// <summary>Null when the grid has to be streamed again.</summary>
    internal static Changes Differences(GridBlocks had, MyCubeGrid grid)
    {
        GridBlocks now = Of(grid);
        Changes changes = new Changes
        {
            Grid = grid,
            Texts = had.Texts != now.Texts,
            Renamed = Renamed(had, now),
        };
        bool few =
            Compare(had, now, changes.Remove, changes.Build, changes.Change)
            && changes.Renamed.Count <= MaxPatches;
        if (few)
            foreach (Vector3I at in changes.Renamed)
                if (grid.GetCubeBlock(at)?.FatBlock is MyTerminalBlock block)
                    m_textLength += block.CustomName.Length + block.CustomData.Length;
        few &= changes.Renamed.Count == 0 || m_textLength <= MaxTextLength;
        changes.Same = few && changes.Count == 0;
        return few ? changes : null;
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
            if (changes.Remove.Count > 0)
                MyMultiplayer.RaiseEvent(grid, x => x.RazeBlocksClient, changes.Remove);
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

    /// <summary>Game thread. An event of a block reaches only a client that has the block's own replicable.</summary>
    internal static void SendNames(ulong client, Changes changes) =>
        Only(
            client,
            () =>
            {
                foreach (Vector3I at in changes.Renamed)
                    if (changes.Grid.GetCubeBlock(at)?.FatBlock is MyTerminalBlock block)
                    {
                        MyMultiplayer.RaiseEvent(
                            block,
                            x => x.SetCustomNameEvent,
                            block.CustomName.ToString()
                        );
                        MyMultiplayer.RaiseEvent(
                            block,
                            x => x.OnCustomDataChanged,
                            block.CustomData
                        );
                    }
            }
        );

    /// <summary>Raises an event for one client only.</summary>
    internal static void Only(ulong client, Action raise)
    {
        OnlyClient = client;
        try
        {
            raise();
        }
        finally
        {
            OnlyClient = 0;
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
