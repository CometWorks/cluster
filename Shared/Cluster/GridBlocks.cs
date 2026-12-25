using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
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
/// game's own block events: removed, built, integrity, paint, owner. Bone deformation is not compared. A changed name or
/// screen text is only counted.
/// </summary>
internal sealed class GridBlocks
{
    /// <summary>More differences than this, and streaming the grid again is cheaper for the client.</summary>
    internal const int MaxPatches = 500;

    internal long Grid;
    internal int Count;

    /// <summary>Over all blocks, whatever their order.</summary>
    internal ulong Sum;
    internal ulong Texts;

    /// <summary>Per block position its hash: the upper half says what block it is, the lower half its state. Null when
    /// the view had too many blocks to list: then a difference means a new stream.</summary>
    internal List<(Vector3I At, uint Hash)> Blocks = new();

    /// <summary>The client's copy is a ghost this node showed it: a later ghost knows nothing older than that.</summary>
    internal bool OfGhost;

    /// <summary>What the client was shown in the meantime, over <see cref="Blocks"/>: the block's new hash, null for one
    /// that is gone. Without this a block that was taken off and built again would count as one the client has.</summary>
    private readonly Dictionary<Vector3I, uint?> m_shown = new();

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

    /// <summary>One client's own copy of a shared result, for <see cref="Show"/>.</summary>
    internal GridBlocks Own() =>
        new()
        {
            Grid = Grid,
            Count = Count,
            Sum = Sum,
            Texts = Texts,
            Blocks = Blocks,
        };

    /// <summary>The client was sent these cells as they are in <paramref name="grid"/> now.</summary>
    internal void Show(MyCubeGrid grid, IEnumerable<Vector3I> cells)
    {
        foreach (Vector3I cell in cells)
            Show(
                cell,
                grid.GetCubeBlock(cell) is { } block && block.Position == cell
                    ? HashOf(block)
                    : null
            );
    }

    internal void Show(Vector3I cell, uint? hash) => m_shown[cell] = hash;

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
        GridBlocks current = new GridBlocks { Grid = Grid, Texts = Texts };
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
        {
            all.Add(block.Position, HashOf(block));
            if (block.FatBlock is not MyTerminalBlock terminal)
                continue;
            ulong text = StableNetworkIds.HashOf(terminal.CustomName?.ToString());
            if (terminal is Sandbox.ModAPI.Ingame.IMyTextSurface screen)
                text += StableNetworkIds.HashOf(screen.GetText());
            all.Texts += StableNetworkIds.Mix(text ^ (ulong)terminal.EntityId);
        }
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
        internal int Count => Remove.Count + Build.Count + Change.Count;

        internal void Only(HashSet<Vector3I> cells)
        {
            foreach (List<Vector3I> list in new[] { Remove, Build, Change })
                list.RemoveAll(cell => !cells.Contains(cell));
        }
    }

    /// <summary>Null when the grid has to be streamed again.</summary>
    internal static Changes Differences(GridBlocks had, MyCubeGrid grid)
    {
        GridBlocks now = Of(grid);
        had = had.Current();
        Changes changes = new Changes
        {
            Grid = grid,
            Texts = had.Texts != now.Texts,
            Same = had.Sum == now.Sum,
        };
        return Compare(had, now, changes.Remove, changes.Build, changes.Change) ? changes : null;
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
