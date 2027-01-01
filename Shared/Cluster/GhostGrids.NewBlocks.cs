using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using HarmonyLib;
using Sandbox.Definitions;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using VRage.Game;
using VRage.Game.Entity;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRage.Utils;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-3185: a ghost gets the blocks that are built on the grid it pictures. Without this a player saw nothing of what
/// others built on another node's station until the ghost was built again, which could take hours.
///
/// The owner notes the added, welded and painted blocks and those with a new owner like the damaged ones
/// (GhostGrids.Damage.cs) and sends the builders of the new ones. The receiver builds them into its ghost and sends them
/// to its clients as the game does.
/// </summary>
internal static partial class GhostGrids
{
    /// <summary>New blocks per grid and flush. Each takes the receiver's game thread 0.6 to 0.8 ms, so 100 of them held up
    /// a frame for 70 ms.</summary>
    private const int MaxAddedBlocks = 20;

    /// <summary>The feed's game thread time on the owner, per frame, and on the receiver, per message.</summary>
    private static long m_feedTicks,
        m_feedMaxTicks,
        m_showTicks,
        m_showMaxTicks;
    private static long m_blocksSent;
    private static long m_blocksBuilt;
    private static long m_blocksRefused;

    // ================================================================== source: what a new ghost missed

    /// <summary>How long a change is kept for a ghost whose snapshot is older.</summary>
    private const long RecentMs = 60_000;

    /// <summary>Grid -> when (ms) its last snapshot was taken: its changes are noted before the first
    /// subscription.</summary>
    private static readonly ConcurrentDictionary<long, long> Awaited = new();

    /// <summary>Game thread: grid -> cell -> when it last changed and what happened to it.</summary>
    private static readonly Dictionary<long, Dictionary<Vector3I, (long Ms, Touch What)>> Recent =
        new();

    /// <summary>Grids a peer built a new ghost of.</summary>
    private static readonly ConcurrentQueue<long> NewGhosts = new();

    private static bool IsAwaited(long grid) =>
        Awaited.TryGetValue(grid, out long ms) && Environment.TickCount64 - ms < RecentMs;

    /// <summary>Game thread: another node is about to show the grid as it is now.</summary>
    private static void Await(long grid)
    {
        if (!DamageFeed)
            return;
        Awaited[grid] = Environment.TickCount64;
        Fed.TryAdd(grid, 0);
        if (MyEntities.GetEntityById(grid) is MyCubeGrid entity)
            WatchDamage(entity);
    }

    private static void Remember(long grid, Vector3I cell, Touch what)
    {
        if (!Recent.TryGetValue(grid, out Dictionary<Vector3I, (long Ms, Touch What)> cells))
            Recent[grid] = cells = new();
        cells.TryGetValue(cell, out (long Ms, Touch What) was);
        cells[cell] = (Environment.TickCount64, was.What | what);
    }

    /// <summary>Game thread: the changes of the last minute go out again, as they are now, for the ghosts that were
    /// built from a snapshot meanwhile.</summary>
    private static void SendRecentAgain()
    {
        while (NewGhosts.TryDequeue(out long id))
        {
            Settings.Again(id, Environment.TickCount64 - RecentMs);
            Contents.Again(id, Environment.TickCount64 - RecentMs);
            if (Recent.TryGetValue(id, out var cells))
                foreach ((Vector3I cell, (long ms, Touch what)) in cells)
                    if (Environment.TickCount64 - ms < RecentMs)
                        Note(id, cell, what);
        }
        if (m_frame % 600 != 0)
            return;
        Settings.Forget(Environment.TickCount64 - RecentMs);
        Contents.Forget(Environment.TickCount64 - RecentMs);
        foreach (long id in Awaited.Keys)
            if (!IsAwaited(id))
                Awaited.TryRemove(id, out _);
        foreach ((long id, var cells) in Recent.ToArray())
        {
            foreach ((Vector3I cell, (long ms, _)) in cells.ToArray())
                if (Environment.TickCount64 - ms >= RecentMs)
                    cells.Remove(cell);
            if (cells.Count == 0)
                Recent.Remove(id);
        }
    }

    // ================================================================== source: the messages

    private static BlockLook LookOf(MySlimBlock block) =>
        new()
        {
            X = block.Position.X,
            Y = block.Position.Y,
            Z = block.Position.Z,
            Color = block.ColorMaskHSV.PackHSVToUint(),
            Skin = block.SkinSubtypeId.String,
            Owner = block.FatBlock?.OwnerId ?? 0,
            Share = (int)(block.FatBlock?.IDModule?.ShareMode ?? 0),
        };

    /// <summary>Game thread: a player painted the block.</summary>
    internal static void Painted(MySlimBlock block)
    {
        if (!Fed.IsEmpty)
            Note(block.CubeGrid.EntityId, block.Position, Touch.Look);
    }

    private static BuiltBlocks Built(MyCubeGrid grid, List<MySlimBlock> blocks)
    {
        if (blocks.Count == 0)
            return null;
        bool was = ShadowCapture.Active;
        ShadowCapture.Active = true;
        try
        {
            Interlocked.Add(ref m_blocksSent, blocks.Count);
            MyObjectBuilder_CubeGrid builder =
                MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeGrid>();
            builder.GridSizeEnum = grid.GridSizeEnum;
            builder.CubeBlocks = blocks.Select(block => block.GetObjectBuilder()).ToList();
            return new BuiltBlocks(builder);
        }
        finally
        {
            ShadowCapture.Active = was;
        }
    }

    // ================================================================== receiver

    /// <summary>The grids whose ghost was built since the last subscription: their owner sends again what changed
    /// lately. The snapshot may be older than the first messages, which had no ghost to go to.</summary>
    internal static readonly ConcurrentDictionary<long, byte> BuiltAnew = new();

    /// <summary>Game thread: the new blocks go into the ghost and to the clients that have it. A shadow gets its blocks
    /// from its unit's state. True when the ghost isn't what it was, or not what it should be.</summary>
    private static bool ShowBuilt(Ghost ghost, MyCubeGrid grid, BuiltBlocks built)
    {
        if (built?.Builder is not { } builder)
            return false;
        if (ghost.Unit != 0)
        {
            Lacks(ghost);
            return true;
        }
        List<MyObjectBuilder_CubeBlock> blocks = builder
            .CubeBlocks.Where(block => !Has(grid, block, ghost.KeepIds))
            .ToList();
        if (blocks.Count == 0)
            return false;
        builder.CubeBlocks = blocks;
        KeptView.Shown(grid, MakeRoom(grid, blocks));
        if (ghost.KeepIds)
            FreeIds(
                "new blocks of grid " + ghost.SourceGrid,
                Ids(builder),
                [grid.EntityId],
                Yields
            );
        Prepare(builder, ghost.KeepIds);
        GridBlocks.Changes changes = new GridBlocks.Changes { Grid = grid };
        foreach (MyObjectBuilder_CubeBlock block in blocks)
        {
            // Something simulated here has the id: the block is missing until the ghost is built again.
            if (
                block.EntityId != 0 && MyEntities.EntityExists(block.EntityId)
                || grid.AddBlock(block, testMerge: false) is not { } added
            )
            {
                Interlocked.Increment(ref m_blocksRefused);
                Lacks(ghost);
                continue;
            }
            changes.Build.Add(added.Position);
            if (added.FatBlock is { } fat)
                DisableBodies(ghost, fat);
        }
        grid.UpdateGridAABB();
        ghost.Blocks = grid.BlocksCount;
        Interlocked.Add(ref m_blocksBuilt, changes.Build.Count);
        GridBlocks.Send(0, changes);
        KeptView.Shown(grid, changes.Build, built: true);
        LateIntegrity.Built(grid, changes.Build);
        return true;
    }

    /// <summary>The ghost is compared with its grid's block count and built again when it has fewer.</summary>
    private static void Lacks(Ghost ghost)
    {
        ghost.Lacking = true;
        ghost.CompareMs = Environment.TickCount64 + 5000;
    }

    private static bool Has(MyCubeGrid grid, MyObjectBuilder_CubeBlock block, bool ids) =>
        grid.GetCubeBlock(block.Min) is { } here
        && here.Min == (Vector3I)block.Min
        && here.BlockDefinition.Id == block.GetId()
        && here.Orientation == (MyBlockOrientation)block.BlockOrientation
        && (!ids || (here.FatBlock?.EntityId ?? 0) == block.EntityId);

    /// <summary>Game thread: what the ghost still has in the place of the new blocks goes, with the ids.</summary>
    private static List<Vector3I> MakeRoom(MyCubeGrid grid, List<MyObjectBuilder_CubeBlock> blocks)
    {
        HashSet<MySlimBlock> old = new();
        foreach (MyObjectBuilder_CubeBlock block in blocks)
        {
            if (
                !MyDefinitionManager.Static.TryGetCubeBlockDefinition(
                    block.GetId(),
                    out MyCubeBlockDefinition definition
                )
            )
                continue;
            Vector3I min = block.Min;
            MySlimBlock.ComputeMax(definition, block.BlockOrientation, ref min, out Vector3I max);
            for (Vector3I_RangeIterator at = new(ref min, ref max); at.IsValid(); at.MoveNext())
                if (grid.GetCubeBlock(at.Current) is { } here)
                    old.Add(here);
        }
        foreach (MySlimBlock block in old)
        {
            grid.EnqueueRemovedBlock(block.Position);
            grid.RemoveBlockInternal(block, close: true, markDirtyDisconnects: false);
        }
        if (old.Count > 0)
        {
            grid.SendRemovedBlocks();
            MyEntities.DeleteRememberedEntities();
        }
        return old.Select(block => block.Position).ToList();
    }

    /// <summary>As for a new ghost: nothing of it is in the Havok world.</summary>
    private static void DisableBodies(Ghost ghost, MyCubeBlock block)
    {
        HashSet<VRage.ModAPI.IMyEntity> parts = new() { block };
        block.Hierarchy?.GetChildrenRecursive(parts);
        foreach (MyEntity part in parts.OfType<MyEntity>())
            if (part.Physics is { Enabled: true } body)
            {
                body.Enabled = false;
                (ghost.Disabled ??= new()).Add(part);
            }
    }

    /// <summary>Game thread: paint and owner. The clients get them as the game sends them.</summary>
    private static List<Vector3I> ShowLooks(MyCubeGrid grid, BlockLook[] looks)
    {
        List<Vector3I> shown = new();
        foreach (BlockLook look in looks ?? Array.Empty<BlockLook>())
        {
            Vector3I cell = new Vector3I(look.X, look.Y, look.Z);
            if (grid.GetCubeBlock(cell) is not { } block || block.Position != cell)
                continue;
            MyStringHash skin = MyStringHash.GetOrCompute(look.Skin);
            if (block.ColorMaskHSV.PackHSVToUint() != look.Color || block.SkinSubtypeId != skin)
            {
                grid.ChangeColorAndSkin(block, ColorExtensions.UnpackHSVFromUint(look.Color), skin);
                MyMultiplayer.RaiseEvent(
                    grid,
                    x => x.OnSkinBlock,
                    cell,
                    cell,
                    new MyCubeGrid.MyBlockVisuals(look.Color, skin),
                    false
                );
                shown.Add(cell);
            }
            MyOwnershipShareModeEnum share = (MyOwnershipShareModeEnum)look.Share;
            if (
                block.FatBlock is { IDModule: { } module } fat
                && (module.Owner != look.Owner || module.ShareMode != share)
            )
            {
                fat.ChangeOwner(look.Owner, share);
                MyMultiplayer.RaiseEvent(
                    grid,
                    x => x.OnChangeOwner,
                    fat.EntityId,
                    look.Owner,
                    share
                );
                shown.Add(cell);
            }
        }
        return shown;
    }

    // ================================================================== wire

    internal sealed class BlockLook
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Z { get; set; }
        public uint Color { get; set; }
        public string Skin { get; set; }
        public long Owner { get; set; }
        public int Share { get; set; }
    }

    /// <summary>New blocks of one grid. Written and read off the game thread.</summary>
    internal sealed class BuiltBlocks
    {
        private readonly Lazy<byte[]> m_written;

        /// <summary>For the reader. The builders are in a grid builder that holds nothing else.</summary>
        [JsonIgnore]
        internal readonly MyObjectBuilder_CubeGrid Builder;

        /// <summary>The builders, as in a snapshot.</summary>
        public byte[] Data => m_written.Value;

        internal BuiltBlocks(MyObjectBuilder_CubeGrid builder) =>
            m_written = new(() => Zip(PartitionSaveFile.SerializeEntities([builder])));

        [JsonConstructor]
        public BuiltBlocks(byte[] data)
        {
            m_written = new(data);
            try
            {
                Builder = ReadSnapshot(0, data);
            }
            catch (Exception exception)
            {
                // The missiles of the batch count more.
                Log("new blocks not readable: " + exception.Message);
            }
        }
    }
}

/// <summary>SE-3185: the game tells nobody that a block was painted.</summary>
[HarmonyPatch(typeof(MyCubeGrid), nameof(MyCubeGrid.ChangeColorAndSkin))]
internal static class GhostPaintPatch
{
    private static void Postfix(MySlimBlock block, bool __result)
    {
        if (!__result)
            return;
        GhostGrids.Painted(block);
        LateIntegrity.Changed(block);
    }
}
