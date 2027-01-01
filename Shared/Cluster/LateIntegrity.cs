using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.Replication;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.Network;
using VRage.Replication;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-3106: a client's block can show another integrity than its node has, for good. The game sends a hit as the damage
/// and a repair as the integrity after it. A hit is lost on a client that still loads the grid, and one that arrives in the
/// same frame as a later repair is taken off after that repair, so it counts twice. Both happen around a change of node,
/// and no comparison finds them: the node takes what it sent for what the client has.
/// <para>
/// So a block that changed around the moment a client got the grid, or its node started or stopped simulating it, has its
/// integrity sent to that client once more, when the block has been left alone for <see cref="QuietMs"/>, and every
/// <see cref="LongestMs"/> while it isn't. The node the client leaves marks such blocks in the handover state
/// (<see cref="Unsure"/>).
/// </para>
/// <para>
/// A client that stands still for a moment gets what came meanwhile in one frame as well, at any time (SE-3175). Its node
/// sees that by the client's silence (<see cref="Heard"/>).
/// </para>
/// <para>
/// The paint goes with it: a client that got a new block from the node it leaves ignores the painted one of its new node.
/// </para>
/// </summary>
internal static class LateIntegrity
{
    /// <summary>How long before and after a client gets a grid a change of a block counts.</summary>
    internal const long AroundMs = 5000;
    internal const long QuietMs = 3000,
        LongestMs = 10_000;

    /// <summary>Per grid that a client leaves with. Well below <see cref="GridBlocks.MaxPatches"/>, above which the grid
    /// would be streamed again.</summary>
    internal const int MaxUnsure = 300;

    /// <summary>A client sends something every frame. One that was silent for so long gets what waited for it at once.</summary>
    internal const long SilentMs = 250;

    private const int TickEvery = 10;

    /// <summary>Per client and <see cref="TickEvery"/> updates: a battle doesn't fill the line of a far client.</summary>
    internal const int MaxSent = 50;

    /// <summary>Grid, cell and when its integrity last changed here; any thread.</summary>
    private static readonly ConcurrentDictionary<
        long,
        ConcurrentDictionary<Vector3I, long>
    > Recent = new();

    /// <summary>SE-3185, game thread: the blocks built into ghosts lately, and when. A client that still loads the grid
    /// loses these as well.</summary>
    private static readonly Dictionary<(long Grid, Vector3I Cell), long> New = new();

    /// <summary>What one client is sent again of one grid. Game thread.</summary>
    internal sealed class Watch
    {
        private readonly long m_since;
        private long m_until;
        private readonly Dictionary<Vector3I, (long First, long Last)> m_due = new();
        private readonly Dictionary<Vector3I, long> m_done = new();

        internal Watch(long now)
        {
            m_since = now - AroundMs;
            m_until = now + AroundMs;
        }

        internal IEnumerable<Vector3I> Due => m_due.Keys;

        internal void Extend(long now) => m_until = Math.Max(m_until, now + AroundMs);

        internal bool Over(long now) => now > m_until && m_due.Count == 0;

        internal void Note(Vector3I cell, long at)
        {
            if (m_due.TryGetValue(cell, out (long First, long Last) due))
                m_due[cell] = (due.First, Math.Max(due.Last, at));
            else if (
                at >= m_since
                && at <= m_until
                && !(m_done.TryGetValue(cell, out long done) && at <= done)
            )
                m_due[cell] = (at, at);
        }

        /// <summary>The cells to send now. One that still changes comes again.</summary>
        internal List<Vector3I> Take(long now, int most)
        {
            List<Vector3I> cells = m_due
                .Where(x => now - x.Value.Last >= QuietMs || now - x.Value.First >= LongestMs)
                .OrderBy(x => x.Value.Last)
                .Take(most)
                .Select(x => x.Key)
                .ToList();
            foreach (Vector3I cell in cells)
            {
                long last = m_due[cell].Last;
                if (now - last >= QuietMs)
                {
                    m_due.Remove(cell);
                    m_done[cell] = last;
                }
                else
                    m_due[cell] = (now, last);
            }
            return cells;
        }
    }

    private static readonly Dictionary<ulong, Dictionary<long, Watch>> Watches = new();
    private static readonly Dictionary<ulong, long> LastHeard = new();
    private static int m_updates;

    /// <summary>Any thread: a block's integrity changed here.</summary>
    internal static void Changed(MySlimBlock block)
    {
        // Not while a grid is built from its builder.
        if (KeptView.Enabled && block.CubeGrid is { InScene: true } grid)
            Recent.GetOrAdd(grid.EntityId, _ => new())[block.Position] = Environment.TickCount64;
    }

    /// <summary>Game thread: a ghost got these blocks.</summary>
    internal static void Built(MyCubeGrid grid, List<Vector3I> cells)
    {
        if (!KeptView.Enabled)
            return;
        long now = Environment.TickCount64;
        ConcurrentDictionary<Vector3I, long> recent = Recent.GetOrAdd(grid.EntityId, _ => new());
        foreach (Vector3I cell in cells)
            recent[cell] = New[(grid.EntityId, cell)] = now;
    }

    /// <summary>Game thread: the client gets this grid, as a new one or by keeping its copy.</summary>
    internal static void Got(ulong client, MyCubeGrid grid)
    {
        long now = Environment.TickCount64;
        if (!Watches.TryGetValue(client, out Dictionary<long, Watch> grids))
            Watches[client] = grids = new();
        if (grids.TryGetValue(grid.EntityId, out Watch watch))
            watch.Extend(now);
        else
            grids[grid.EntityId] = new Watch(now);
    }

    /// <summary>Game thread: this node stops simulating the grid and keeps it as a ghost. The last hits sent from here and
    /// what the new node tells about the same blocks can reach a client in one frame.</summary>
    internal static void Stopped(MyCubeGrid grid)
    {
        // Dealt, and never taken off here: a ghost isn't updated.
        foreach (MySlimBlock block in grid.m_blocksForDamageApplication)
            Changed(block);
        WatchAll(grid);
    }

    /// <summary>Game thread, SE-3250: this node starts to simulate the ghost in place. A ghost is indestructible, for its
    /// clients too, and they ignore a hit that arrives before the synced setting that ends this.</summary>
    internal static void Started(MyCubeGrid grid) => WatchAll(grid);

    /// <summary>Game thread: the client's update came. After a silence, all grids it has that changed lately are
    /// watched.</summary>
    internal static void Heard(MyClient client, long now)
    {
        ulong id = client.State.EndpointId.Id.Value;
        bool silent = LastHeard.TryGetValue(id, out long last) && now - last >= SilentMs;
        LastHeard[id] = now;
        if (!silent)
            return;
        foreach (long grid in Recent.Keys)
            if (
                MyEntities.TryGetEntityById(grid, out MyEntity entity)
                && MyExternalReplicable.FindByObject(entity) is IMyReplicable root
                && client.Replicables.ContainsKey(root)
            )
                Got(id, (MyCubeGrid)entity);
    }

    private static void WatchAll(MyCubeGrid grid)
    {
        if (
            !KeptView.Enabled
            || MyMultiplayer.Static?.ReplicationLayer is not MyReplicationServer server
            || MyExternalReplicable.FindByObject(grid) is not IMyReplicable root
        )
            return;
        foreach (MyClient client in server.m_clientStates.Values)
            if (client.Replicables.ContainsKey(root))
                Got(client.State.EndpointId.Id.Value, grid);
    }

    /// <summary>Game thread: the client was just sent these cells, and events from before may reach it in the same
    /// frame.</summary>
    internal static void Patched(ulong client, long grid, List<Vector3I> cells)
    {
        if (
            Watches.TryGetValue(client, out Dictionary<long, Watch> grids)
            && grids.TryGetValue(grid, out Watch watch)
        )
            foreach (Vector3I cell in cells)
                watch.Note(cell, Environment.TickCount64);
    }

    /// <summary>Game thread: the cells whose integrity the leaving client may have otherwise than this node, the latest
    /// first; null for none.</summary>
    internal static HashSet<Vector3I> Unsure(ulong client, MyCubeGrid grid)
    {
        long now = Environment.TickCount64;
        // Dealt, but not taken off yet.
        IEnumerable<Vector3I> cells = grid.m_blocksForDamageApplication.Select(x => x.Position);
        if (
            Watches.TryGetValue(client, out Dictionary<long, Watch> grids)
            && grids.TryGetValue(grid.EntityId, out Watch watch)
        )
            cells = cells.Concat(watch.Due);
        if (Recent.TryGetValue(grid.EntityId, out ConcurrentDictionary<Vector3I, long> recent))
            cells = cells.Concat(
                recent
                    .Where(x => now - x.Value <= AroundMs)
                    .OrderByDescending(x => x.Value)
                    .Select(x => x.Key)
            );
        HashSet<Vector3I> unsure = cells.Distinct().Take(MaxUnsure).ToHashSet();
        return unsure.Count == 0 ? null : unsure;
    }

    /// <summary>Game thread, every update.</summary>
    internal static void Tick()
    {
        if (++m_updates % TickEvery != 0)
            return;
        long now = Environment.TickCount64;
        if (MyMultiplayer.Static?.ReplicationLayer is MyReplicationServer server)
            foreach ((ulong id, Dictionary<long, Watch> grids) in Watches.ToArray())
            {
                if (
                    !server.m_clientStates.TryGetValue(
                        new Endpoint(new EndpointId(id), 0),
                        out MyClient client
                    )
                )
                {
                    Watches.Remove(id);
                    continue;
                }
                int left = MaxSent;
                foreach ((long grid, Watch watch) in grids.ToArray())
                {
                    left -= Send(id, client, grid, watch, now, left);
                    if (watch.Over(now))
                        grids.Remove(grid);
                }
                if (grids.Count == 0)
                    Watches.Remove(id);
            }
        foreach ((ulong id, long last) in LastHeard)
            if (now - last > LongestMs)
                LastHeard.Remove(id);
        if (New.Count > 0)
            foreach (var old in New.Where(x => now - x.Value > 3 * LongestMs).ToArray())
                New.Remove(old.Key);
        foreach ((long grid, ConcurrentDictionary<Vector3I, long> cells) in Recent)
        {
            foreach ((Vector3I cell, long at) in cells)
                if (now - at > AroundMs + QuietMs)
                    cells.TryRemove(cell, out _);
            // A change noted in between is lost with it: one block's second sending, in a window of a few microseconds.
            if (cells.IsEmpty)
                Recent.TryRemove(grid, out _);
        }
    }

    private static int Send(ulong id, MyClient client, long gridId, Watch watch, long now, int most)
    {
        if (Recent.TryGetValue(gridId, out ConcurrentDictionary<Vector3I, long> recent))
            foreach ((Vector3I cell, long at) in recent)
                watch.Note(cell, at);
        MyReplicableClientData data = null;
        MyCubeGrid grid = MyEntities.TryGetEntityById(gridId, out MyEntity entity)
            ? entity as MyCubeGrid
            : null;
        if (
            grid is not { MarkedForClose: false }
            || MyExternalReplicable.FindByObject(grid) is not IMyReplicable root
            || !client.Replicables.TryGetValue(root, out data)
        )
        {
            // The client gets it anew.
            watch.Take(now, int.MaxValue);
            return 0;
        }
        if (data.IsPending || data.IsStreaming)
        {
            watch.Extend(now);
            return 0;
        }
        List<Vector3I> cells = watch.Take(now, most);
        // A client that has a new block ignores it, and has its paint and owner from the change.
        GridBlocks.Changes changes = new() { Grid = grid };
        changes.Build.AddRange(cells.Where(cell => New.ContainsKey((gridId, cell))));
        changes.Change.AddRange(cells.Where(cell => grid.GetCubeBlock(cell) != null));
        if (changes.Change.Count == 0)
            return 0;
        GridBlocks.Send(id, changes);
        KeptView.Count("integrityAgain", changes.Change.Count);
        return changes.Change.Count;
    }
}

[HarmonyPatch(typeof(MySlimBlock), "OnIntegrityChanged")]
internal static class LateIntegrityChangedPatch
{
    [HarmonyPostfix]
    private static void Postfix(MySlimBlock __instance) => LateIntegrity.Changed(__instance);
}

[HarmonyPatch(typeof(MyClient), nameof(MyClient.OnClientUpdate))]
internal static class LateIntegrityHeardPatch
{
    [HarmonyPrefix]
    private static void Prefix(MyClient __instance)
    {
        if (KeptView.Enabled)
            LateIntegrity.Heard(__instance, Environment.TickCount64);
    }
}

[HarmonyPatch(typeof(MyReplicationServer), "AddClientReplicable")]
internal static class LateIntegrityGotPatch
{
    [HarmonyPostfix]
    private static void Postfix(IMyReplicable replicable, MyClient client)
    {
        if (KeptView.Enabled && replicable is MyCubeGridReplicable { Instance: { } grid })
            LateIntegrity.Got(client.State.EndpointId.Id.Value, grid);
    }
}
