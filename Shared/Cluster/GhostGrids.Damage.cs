using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.GameSystems;
using Sandbox.Game.Replication;
using VRage.Game;
using VRage.Game.ModAPI;
using VRage.Network;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-2860: a ghost shows the damage of the grid it pictures. The node that simulates a grid notes every block of it
/// that takes damage or leaves the grid (destroyed, ground off, moved to the other grid of a split) while another
/// node ghosts the grid, and every <see cref="DamageFlushFrames"/> frames sends those cells as they are then to the
/// nodes that ghost it, in the weapon batch (GhostGrids.Weapons.cs). The receiver sets the integrity on its ghost's
/// blocks and removes the ones that are gone, a destroyed one with the game's destruction effect, and the game
/// replicates that to its clients.
///
/// SE-3185: the same goes for blocks that are added, welded, painted or change their owner (GhostGrids.NewBlocks.cs).
///
/// Not carried: the bending of the armor (bones), and what a block does (switches, doors, texts). A ghost gets those when
/// it is built again.
/// </summary>
internal static partial class GhostGrids
{
    private const int DamageFlushFrames = 6;

    /// <summary>Per grid and flush. The rest waits for the next flush.</summary>
    private const int MaxDamageCells = 5000;

    /// <summary>The grids another node ghosts, as of the last flush; any thread (the damage handlers read it).</summary>
    private static readonly ConcurrentDictionary<long, byte> Fed = new();

    /// <summary>What happened to a cell besides damage or the block's removal.</summary>
    [Flags]
    private enum Touch : byte
    {
        None = 0,

        /// <summary>The block that was here is gone, shown with the destruction effect.</summary>
        Destroyed = 1,

        /// <summary>A block was added.</summary>
        Added = 2,

        /// <summary>The block was welded, painted or given to another owner.</summary>
        Look = 4,

        /// <summary>The block that was here is in the other grid of a split now, with its entity id.</summary>
        Moved = 8,
    }

    /// <summary>Grid -> cell -> what happened there; any thread.</summary>
    private static readonly ConcurrentDictionary<
        long,
        ConcurrentDictionary<Vector3I, Touch>
    > Touched = new();

    /// <summary>Game thread: the grids whose removed blocks are noted.</summary>
    private static readonly HashSet<long> DamageWatched = new();
    private static MyDamageSystem m_damageHooked;

    /// <summary>Cells put into a message: once per grid and flush, whatever the number of nodes that get it, and
    /// again each time the block is hit after a flush.</summary>
    private static long m_damageCellsSent;

    /// <summary>Cells of the messages for a ghost this node shows.</summary>
    private static long m_damageCellsReceived;

    /// <summary>Of those, the cells that changed the ghost, and the ones it already showed that way. The rest are
    /// cells the ghost has no block in: a ghost of less than full detail has no blocks inside the hull.</summary>
    private static long m_damageCellsApplied;
    private static long m_damageCellsSame;
    private static long m_damageRefused;

    private static bool DamageFeed => ClusterConfig.GetBool("ghost.damageFeed");

    // ================================================================== source

    /// <summary>Game thread, every frame before the weapon batch is posted.</summary>
    private static void TickDamage()
    {
        if (m_frame % DamageFlushFrames != 0)
            return;
        if (Subscribers.IsEmpty && Awaited.IsEmpty || !DamageFeed)
        {
            Fed.Clear();
            Touched.Clear();
            Awaited.Clear();
            Recent.Clear();
            return;
        }
        // The damage system belongs to the session: hooked again after a reload.
        if (MyDamageSystem.Static is { } system && system != m_damageHooked)
        {
            m_damageHooked = system;
            system.RegisterAfterDamageHandler(
                int.MaxValue,
                (target, _) =>
                {
                    if (target is MySlimBlock block)
                        Note(block.CubeGrid.EntityId, block.Position, Touch.None);
                }
            );
        }
        foreach (long id in Fed.Keys)
            if (!PoseHistory.ContainsKey(id) && !IsAwaited(id))
                Fed.TryRemove(id, out _);
        foreach (long id in PoseHistory.Keys.Concat(Awaited.Keys))
        {
            Fed.TryAdd(id, 0);
            if (!DamageWatched.Contains(id) && MyEntities.GetEntityById(id) is MyCubeGrid grid)
                WatchDamage(grid);
        }
        SendRecentAgain();
        foreach ((long id, ConcurrentDictionary<Vector3I, Touch> cells) in Touched)
        {
            try
            {
                if (cells.IsEmpty)
                    continue;
                if (
                    !Fed.ContainsKey(id)
                    || MyEntities.GetEntityById(id) is not MyCubeGrid { MarkedForClose: false } grid
                )
                {
                    Touched.TryRemove(id, out _);
                    continue;
                }
                if (Capture(grid, cells) is not { } message)
                    continue;
                foreach (Subscriber subscriber in Subscribers.Values)
                    if (Array.IndexOf(subscriber.Grids, id) >= 0)
                        To(subscriber.Node).Damage.Add(message);
            }
            catch (Exception exception)
            {
                Failed("damage of grid", id, exception);
            }
        }
    }

    /// <summary>Game thread: a grid's removed blocks are noted from now on: destroyed, razed and moved by a split
    /// alike. The damage system tells of none of them when an explosion removes a block.</summary>
    private static void WatchDamage(MyCubeGrid grid)
    {
        long id = grid.EntityId;
        if (!DamageWatched.Add(id))
            return;
        ((VRage.ModAPI.IMyEntity)grid).OnClose += closed =>
        {
            DamageWatched.Remove(id);
            Fed.TryRemove(id, out byte _);
            Touched.TryRemove(id, out ConcurrentDictionary<Vector3I, Touch> _);
            Awaited.TryRemove(id, out long _);
            Recent.Remove(id);
        };
        ((IMyCubeGrid)grid).OnBlockRemoved += slim =>
        {
            if (slim is MySlimBlock block)
                Note(
                    id,
                    block.Position,
                    block.IsMovedBySplit
                        ? block.FatBlock == null
                            ? Touch.None
                            : Touch.Moved
                        : block.IsDestroyed
                            ? Touch.Destroyed
                            : Touch.None
                );
        };
        grid.OnBlockAdded += block =>
        {
            Note(id, block.Position, Touch.Added | Touch.Look);
            WatchOwner(block.FatBlock);
        };
        foreach (MyCubeBlock block in grid.GetFatBlocks())
            WatchOwner(block);
        grid.OnBlockIntegrityChanged += block => Note(id, block.Position, Touch.Look);
    }

    /// <summary>Game thread, SE-3437: the turrets of another node tell friend from enemy by the owners its ghost shows.
    /// Once per block, also when it comes from another grid that was watched.</summary>
    private static void WatchOwner(MyCubeBlock block)
    {
        if (block is not Sandbox.ModAPI.IMyTerminalBlock terminal)
            return;
        terminal.OwnershipChanged -= NoteOwner;
        terminal.OwnershipChanged += NoteOwner;
    }

    private static void NoteOwner(Sandbox.ModAPI.IMyTerminalBlock block) =>
        Note(block.CubeGrid.EntityId, block.Position, Touch.Look);

    private static void Note(long grid, Vector3I cell, Touch what)
    {
        if (Fed.ContainsKey(grid))
            Touched
                .GetOrAdd(grid, _ => new ConcurrentDictionary<Vector3I, Touch>())
                .AddOrUpdate(cell, what, (_, was) => was | what);
    }

    /// <summary>Game thread: the touched cells of a grid as they are now, taken out of the set. A block's damage is
    /// applied to its integrity later in the frame it was dealt in, or in the next: such a cell waits.</summary>
    private static DamageMessage Capture(
        MyCubeGrid grid,
        ConcurrentDictionary<Vector3I, Touch> cells
    )
    {
        List<int> destroyed = new List<int>();
        List<int> removed = new List<int>();
        List<int> changed = new List<int>();
        List<float> integrity = new List<float>();
        List<MySlimBlock> added = new List<MySlimBlock>();
        List<BlockLook> looks = new List<BlockLook>();
        int count = 0;
        bool moved = false;
        foreach (Vector3I cell in cells.Keys)
        {
            if (count >= MaxDamageCells)
                break;
            MySlimBlock block = grid.GetCubeBlock(cell);
            // A bigger block that reaches into the cell of one that is gone is noted by its own.
            if (block != null && block.Position != cell)
                block = null;
            if (
                block is { AccumulatedDamage: > 0 }
                // The rest of the new blocks comes with the next flush.
                || block != null
                    && added.Count >= MaxAddedBlocks
                    && cells.TryGetValue(cell, out Touch due)
                    && due.HasFlag(Touch.Added)
                || !cells.TryRemove(cell, out Touch what)
            )
                continue;
            count++;
            Remember(grid.EntityId, cell, what);
            moved |= what.HasFlag(Touch.Moved);
            List<int> list =
                block != null ? changed
                : what.HasFlag(Touch.Destroyed) ? destroyed
                : removed;
            list.Add(cell.X);
            list.Add(cell.Y);
            list.Add(cell.Z);
            if (block == null)
                continue;
            integrity.Add(block.BuildIntegrity);
            integrity.Add(block.Integrity);
            if (what.HasFlag(Touch.Added))
                added.Add(block);
            if (what.HasFlag(Touch.Look))
                looks.Add(LookOf(block));
        }
        if (count == 0)
            return null;
        Interlocked.Add(ref m_damageCellsSent, count);
        return new DamageMessage
        {
            Grid = grid.EntityId,
            Destroyed = destroyed.ToArray(),
            Removed = removed.ToArray(),
            Changed = changed.ToArray(),
            Integrity = integrity.ToArray(),
            Looks = looks.Count == 0 ? null : looks.ToArray(),
            Built = Built(grid, added),
            Moved = moved,
        };
    }

    /// <summary>Pool thread: a batch was not delivered. Its cells are sent again as they are then.</summary>
    private static void DamageUndelivered(DamageMessage[] messages)
    {
        foreach (DamageMessage message in messages)
        {
            foreach (Vector3I cell in Cells(message.Destroyed))
                Note(message.Grid, cell, Touch.Destroyed);
            foreach (Vector3I cell in Cells(message.Removed))
                Note(message.Grid, cell, message.Moved ? Touch.Moved : Touch.None);
            // Which of them were added isn't known any more. Added again, a block the ghost has stays as it is.
            foreach (Vector3I cell in Cells(message.Changed))
                Note(
                    message.Grid,
                    cell,
                    message.Built == null ? Touch.Look : Touch.Added | Touch.Look
                );
        }
    }

    private static IEnumerable<Vector3I> Cells(int[] flat)
    {
        for (int index = 0; index + 2 < (flat?.Length ?? 0); index += 3)
            yield return new Vector3I(flat[index], flat[index + 1], flat[index + 2]);
    }

    // ================================================================== receiver

    /// <summary>Game thread: the damage of a grid the sending node simulates, shown on this node's ghost of it; null
    /// when done, else why not. Removed directly and not razed: a raze asks the safe zones, and a destroyed block
    /// has its own message to the clients. The ghost is never tested for a split (nothing of it is updated): the
    /// cells of the part that split off come as removed, and that part comes as a ghost of its own.</summary>
    private static string ShowDamage(string source, DamageMessage message)
    {
        if (!DamageFeed)
            return "ghost.damageFeed is off";
        int cells =
            (message.Destroyed?.Length ?? 0)
            + (message.Removed?.Length ?? 0)
            + (message.Changed?.Length ?? 0);
        if (
            cells > MaxDamageCells * 3
            || cells % 3 != 0
            || (message.Integrity?.Length ?? 0) != (message.Changed?.Length ?? 0) / 3 * 2
        )
            return "malformed";
        if (
            !Ghosts.TryGetValue(message.Grid, out Ghost ghost)
            || ghost.Entity is not { MarkedForClose: false } grid
        )
            return null; // The ghost went away meanwhile; the next one is built from the grid as it is.
        if (ghost.Source != source)
            return "grid " + message.Grid + " is not simulated on " + source;
        if (KeptView.Enabled)
        {
            long now = Environment.TickCount64;
            ghost.Damaged.RemoveAll(x => now - x.At >= DamagedKeepMs);
            foreach (int[] flat in new[] { message.Changed, message.Destroyed, message.Removed })
                ghost.Damaged.AddRange(Cells(flat).Select(cell => (now, cell)));
        }
        // A message that comes again finds none of them: a client that loads the ghost by now loads it without them.
        bool moved = false;
        List<Vector3I> shown = new List<Vector3I>();
        int same = 0;
        Vector3I min = Vector3I.MaxValue;
        Vector3I max = Vector3I.MinValue;
        foreach (
            (int[] flat, bool effect) in new[]
            {
                (message.Destroyed, true),
                (message.Removed, false),
            }
        )
        foreach (Vector3I cell in Cells(flat))
        {
            if (grid.GetCubeBlock(cell) is not { } block || block.Position != cell)
                continue;
            min = Vector3I.Min(min, block.Min);
            max = Vector3I.Max(max, block.Max);
            moved |= message.Moved && block.FatBlock != null;
            if (effect)
                grid.EnqueueDestroyedBlock(block.Position);
            else
                grid.EnqueueRemovedBlock(block.Position);
            grid.RemoveBlockInternal(block, close: true, markDirtyDisconnects: false);
            shown.Add(block.Position);
        }
        if (moved)
            LoadAgain(grid);
        if (min != Vector3I.MaxValue)
        {
            // The grid's own send is a scheduled update, and a ghost has none.
            grid.SendRemovedBlocks();
            grid.Physics?.AddDirtyArea(min, max);
        }
        bool gone = shown.Count > 0;
        bool built = ShowBuilt(ghost, grid, message.Built);
        // By now the ghost has the new blocks as well, with the state of their builders.
        int index = 0;
        foreach (Vector3I cell in Cells(message.Changed))
        {
            float build = message.Integrity[index++];
            float integrity = message.Integrity[index++];
            if (
                grid.GetCubeBlock(cell) is not { } block
                || float.IsNaN(build)
                || float.IsNaN(integrity)
            )
                continue;
            if (block.BuildIntegrity == build && block.Integrity == integrity)
            {
                same++;
                continue;
            }
            ShowIntegrity(block, build, integrity);
            ghost.Hit.Add(block.Position);
            shown.Add(block.Position);
        }
        KeptView.Shown(grid, shown);
        List<Vector3I> looks = ShowLooks(grid, message.Looks);
        KeptView.Shown(grid, looks);
        // SE-2916: the ghost no longer shows the builder it remembers. A repeated message changes nothing. SE-3414: with
        // other integrity alone it still does, but for those cells.
        if (built || gone || looks.Count > 0)
        {
            ghost.State = null;
            ghost.Revision++;
        }
        Interlocked.Add(ref m_damageCellsReceived, cells / 3);
        Interlocked.Add(ref m_damageCellsApplied, shown.Count);
        Interlocked.Add(ref m_damageCellsSame, same);
        return null;
    }

    /// <summary>Game thread: the integrity of a ghost's block, which the game sends to the clients.</summary>
    private static void ShowIntegrity(MySlimBlock block, float build, float integrity)
    {
        // The owner: a block that becomes functional would get another one.
        if (integrity < block.Integrity)
            block.SetIntegrity_Server(build, integrity, MyIntegrityChangeEnum.Damage, 0);
        else
            block.SetIntegrity_Server(
                build,
                integrity,
                MyIntegrityChangeEnum.Repair,
                block.OwnerId
            );
    }

    /// <summary>SE-3414, game thread: the integrity of the blocks that changed from the state the ghost shows to the next
    /// one, and of those the feed changed meanwhile.</summary>
    private static void FollowIntegrity(
        Ghost ghost,
        GridState next,
        List<MyObjectBuilder_CubeBlock> changed
    )
    {
        MyCubeGrid grid = ghost.Entity;
        List<Vector3I> shown = new();
        void Follow(MySlimBlock block, MyObjectBuilder_CubeBlock saved)
        {
            // As MyComponentStack takes them from a builder.
            float build = block.MaxIntegrity * saved.BuildPercent;
            float integrity = block.MaxIntegrity * saved.IntegrityPercent;
            if (block.BuildIntegrity == build && block.Integrity == integrity)
                return;
            ShowIntegrity(block, build, integrity);
            shown.Add(block.Position);
        }
        foreach (MyObjectBuilder_CubeBlock saved in changed)
            if (grid.GetCubeBlock(saved.Min) is { } block)
                Follow(block, saved);
        foreach (Vector3I cell in ghost.Hit)
            if (
                grid.GetCubeBlock(cell) is { } block
                && next.Blocks.TryGetValue(BlockKey(block), out byte[] bytes)
            )
                Follow(block, ReadBlock(bytes));
        ghost.Hit.Clear();
        KeptView.Shown(grid, shown);
    }

    /// <summary>
    /// Game thread: blocks of the ghost are in another grid now. A client that is still being sent the ghost with
    /// them can get the other grid first. It would then refuse the whole ghost, for one entity id that is taken, and say
    /// all the same that it has it: the player would never see it. So it starts over with the ghost as it is then, as the
    /// game does after a split on the owner's node (MyMultiplayer.RemoveForClientIfIncomplete). Not one whose data is
    /// out: it builds the ghost before the other grid, and the removal waits there until then.
    /// </summary>
    private static void LoadAgain(MyCubeGrid grid)
    {
        if (
            MyMultiplayer.Static?.ReplicationLayer is not MyReplicationServer server
            || MyExternalReplicable.FindByObject(grid) is not MyCubeGridReplicable replicable
        )
            return;
        int clients = 0;
        server.RemoveForClients(
            replicable,
            client =>
            {
                // Not ready: on its way to or from another node, which looks after what is under way.
                if (
                    !client.IsReady
                    || !client.IsReplicablePending(replicable)
                    || !ReplicationClientViewPatch.StreamUnderWay(
                        replicable.GetStreamingStateGroup(),
                        client.State.EndpointId
                    )
                )
                    return false;
                clients++;
                return true;
            },
            sendDestroyToClient: true
        );
        if (clients == 0)
            return;
        KeptView.Count("loadsAgain", clients);
        Log($"grid {grid.EntityId} fell apart: {clients} clients load it again");
    }

    /// <summary>The blocks of one grid that changed, as flat x, y, z triples of their cells.</summary>
    internal sealed class DamageMessage
    {
        public long Grid { get; set; }

        /// <summary>Gone, shown with the destruction effect.</summary>
        public int[] Destroyed { get; set; }

        /// <summary>Gone without one: ground off, or moved to the other grid of a split.</summary>
        public int[] Removed { get; set; }
        public int[] Changed { get; set; }

        /// <summary>Build integrity and integrity of each changed cell.</summary>
        public float[] Integrity { get; set; }

        /// <summary>SE-3185: paint and owner of the changed cells that were built, welded, painted or given to
        /// another owner.</summary>
        public BlockLook[] Looks { get; set; }

        /// <summary>SE-3185: the builders of the changed cells that are new.</summary>
        public BuiltBlocks Built { get; set; }

        /// <summary>Some of the blocks are in another grid now, with their entity ids.</summary>
        public bool Moved { get; set; }
    }
}
