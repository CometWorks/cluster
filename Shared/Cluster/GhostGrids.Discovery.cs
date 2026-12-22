using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Sandbox.Game.Entities;
using VRage.Game;

namespace ClusterPlugin;

internal static partial class GhostGrids
{
    // Only the game thread changes the view or installs snapshots. A heartbeat never waits for a peer.
    private static Dictionary<long, (string Source, double Gap)> Nearby = new();
    private static readonly HashSet<long> Fetching = new();
    private static readonly Dictionary<long, long> RetryAfter = new();
    private static long m_nextFetch;

    internal static void Discover(JsonElement views)
    {
        if (views.ValueKind != JsonValueKind.Array)
            return;
        var next = new Dictionary<long, (string Source, double Gap)>();
        foreach (var view in views.EnumerateArray())
        {
            string source = view.GetProperty("Source").GetString();
            double gap = view.GetProperty("Gap").GetDouble();
            if (string.IsNullOrEmpty(source) || source == NodeId)
                continue;
            foreach (var id in view.GetProperty("Grids").EnumerateArray())
                next[id.GetInt64()] = (source, gap);
        }
        Post(() =>
        {
            Nearby = next;
            long now = Environment.TickCount64;
            foreach (long id in RetryAfter.Keys.Where(id => !next.ContainsKey(id)).ToArray())
                RetryAfter.Remove(id);
            foreach (Ghost ghost in Ghosts.Values.ToArray())
            {
                if (ghost.Unit != 0 || !ghost.Auto || !ghost.KeepIds)
                    continue;
                long id = ghost.SourceGrid;
                bool viewed = next.TryGetValue(id, out var view);
                if (viewed)
                {
                    ghost.Discovered = true;
                    ghost.LastNear = now;
                }
                GhostViewPlanner.Step step = GhostViewPlanner.OnView(
                    ghost.Source,
                    viewed ? view.Source : null,
                    ghost.Discovered,
                    now - ghost.LastNear,
                    ClusterConfig.GetInt("ghost.leaseSeconds") * 1000L,
                    KeepOnOwnerChange,
                    ghost.Entity is { MarkedForClose: false }
                );
                if (step == GhostViewPlanner.Step.Keep)
                    continue;
                if (step == GhostViewPlanner.Step.Repoint)
                {
                    // SE-3007: the entity stays, so this node's clients see no removal. FetchNearby compares what
                    // it shows with the new owner's snapshot (Recheck).
                    Log(
                        "ghost of grid "
                            + id
                            + " follows "
                            + view.Source
                            + " (was "
                            + ghost.Source
                            + ")"
                    );
                    ghost.Source = view.Source;
                    ghost.Recheck = true;
                    Watched[id] = view.Source;
                    RetryAfter.Remove(id);
                    Interlocked.Exchange(ref m_nextSubscribeMs, 0);
                    continue;
                }
                Watched.TryRemove(id, out _);
                Ghosts.Remove(id);
                Drop(ghost.Entity);
                Interlocked.Exchange(ref m_nextSubscribeMs, 0);
            }
        });
    }

    /// <summary>
    /// Heartbeat thread (SE-2997): the Registry's grids of units that ended with no grid left. A plain ghost of one
    /// goes now: the unit's owner before a flip keeps its grids as ghosts (<see cref="AdoptGhosts"/>) with no lease
    /// running, and a discovered ghost would stay for <c>ghost.leaseSeconds</c>. A shadow or a simulated grid of that
    /// id is left alone, and so is a ghost somebody else's unit now holds (the unit pass regrouped it meanwhile): the
    /// next view brings that one back.
    /// </summary>
    internal static void DropGone(JsonElement grids)
    {
        if (grids.ValueKind != JsonValueKind.Array || grids.GetArrayLength() == 0)
            return;
        long[] gone = grids.EnumerateArray().Select(id => id.GetInt64()).ToArray();
        Post(() =>
        {
            bool dropped = false;
            foreach (long id in gone)
            {
                if (!Ghosts.TryGetValue(id, out Ghost ghost) || ghost.Unit != 0)
                    continue;
                Watched.TryRemove(id, out _);
                Ghosts.Remove(id);
                Drop(ghost.Entity);
                dropped = true;
                Log("ghost of grid " + id + " dropped: its unit ended");
            }
            if (dropped)
                Interlocked.Exchange(ref m_nextSubscribeMs, 0);
        });
    }

    private static bool CanDiscover(long grid) =>
        !Ghosts.ContainsKey(grid)
        && !UnitService.IsUnitGrid(grid)
        && MyEntities.GetEntityById(grid) == null;

    private static void FetchNearby(long now)
    {
        if (Nearby.Count == 0 || Fetching.Count >= 4 || now < m_nextFetch)
            return;
        m_nextFetch = now + 50;
        foreach (var pair in Nearby)
        {
            long grid = pair.Key;
            string source = pair.Value.Source;
            if (
                Fetching.Contains(grid)
                || RetryAfter.TryGetValue(grid, out long after) && now < after
            )
                continue;
            // SE-3007: a ghost that changed its source is compared with the new owner's snapshot.
            Ghost recheck =
                Ghosts.TryGetValue(grid, out Ghost shown)
                && shown.Recheck
                && shown.Unit == 0
                && shown.Source == source
                    ? shown
                    : null;
            if (recheck == null && !CanDiscover(grid))
                continue;
            Fetching.Add(grid);
            Detail detail =
                recheck?.Built
                ?? (
                    pair.Value.Gap < ClusterConfig.GetInt("ghost.weaponRangeMeters")
                        ? Detail.Full
                        : Detail.Shell
                );
            int revision = recheck?.Revision ?? 0;
            Task.Run(() =>
            {
                try
                {
                    byte[] snapshot = FetchSnapshot(source, grid, detail);
                    if (recheck == null)
                    {
                        Post(() => InstallNearby(source, grid, detail, snapshot));
                        return;
                    }
                    MyObjectBuilder_CubeGrid builder = ReadSnapshot(grid, snapshot);
                    GridState state = detail == Detail.Full ? Encode(builder) : null;
                    Post(() =>
                    {
                        Fetching.Remove(grid);
                        Recheck(recheck, revision, source, detail, builder, state, snapshot.Length);
                    });
                }
                catch (Exception error)
                {
                    Post(() =>
                    {
                        Fetching.Remove(grid);
                        RetryAfter[grid] = Environment.TickCount64 + 3000;
                        Log("nearby grid " + grid + " from " + source + ": " + error.Message);
                    });
                }
            });
            break;
        }
    }

    /// <summary>
    /// Game thread (SE-3007): the ghost followed <paramref name="source"/> after an owner change and kept its entity.
    /// It stays when it shows what the new owner's snapshot holds: a full ghost takes the differences the shadow
    /// appliers cover in place, a shell has to show the same blocks. Anything else builds it again, as every owner
    /// change did before. Dropped when the ghost changed meanwhile: a still pending one is fetched again.
    /// </summary>
    private static void Recheck(
        Ghost ghost,
        int revision,
        string source,
        Detail detail,
        MyObjectBuilder_CubeGrid builder,
        GridState state,
        int snapshotBytes
    )
    {
        long grid = ghost.SourceGrid;
        if (
            !Ghosts.TryGetValue(grid, out Ghost current)
            || current != ghost
            || !ghost.Recheck
            || ghost.Unit != 0
            || ghost.Source != source
            || ghost.Revision != revision
            || ghost.Built != detail
            || ghost.Entity is not { MarkedForClose: false } entity
        )
            return;
        string cause;
        if (detail == Detail.Shell)
            cause = GhostViewPlanner.ShellCause(
                entity
                    .GetBlocks()
                    .ToDictionary(
                        block => ShellKey(block.Min),
                        block => new GhostViewPlanner.ShellBlock(
                            ShellKey(block.Min),
                            block.BlockDefinition.Id.ToString(),
                            block.MaxIntegrity > 0 ? block.Integrity / block.MaxIntegrity : 0,
                            block.BuildLevelRatio
                        )
                    ),
                builder
                    .CubeBlocks.Select(block => new GhostViewPlanner.ShellBlock(
                        ShellKey(block.Min),
                        block.GetId().ToString(),
                        block.IntegrityPercent,
                        block.BuildPercent
                    ))
                    .ToList()
            );
        else if (ghost.State is not { } old)
            cause = "its builder is unknown";
        else
            cause = PatchCause(
                grid,
                old,
                state,
                !Same(old.Header, state.Header),
                state
                    .Blocks.Where(block =>
                        !old.Blocks.TryGetValue(block.Key, out byte[] was)
                        || !Same(was, block.Value)
                    )
                    .Select(block => (block.Key, block.Value))
                    .ToList(),
                old.Blocks.Keys.Where(key => !state.Blocks.ContainsKey(key)).ToList(),
                plain: true
            );
        if (cause == null)
        {
            ghost.Recheck = false;
            ghost.Revision++;
            if (state != null)
                ghost.State = state;
            Interlocked.Increment(ref m_keptOwnerChanges);
            return;
        }
        Log("ghost of grid " + grid + " is built again from " + source + ": " + cause);
        Interlocked.Increment(ref m_rebuiltOwnerChanges);
        Install(source, grid, ghost.Auto, detail, builder, snapshotBytes, 0, keepIds: true);
    }

    private static long ShellKey(VRageMath.Vector3I min) =>
        ((long)(ushort)min.X << 32) | ((long)(ushort)min.Y << 16) | (ushort)min.Z;

    private static void InstallNearby(string source, long grid, Detail detail, byte[] snapshot)
    {
        Fetching.Remove(grid);
        if (!Nearby.TryGetValue(grid, out var view) || view.Source != source || !CanDiscover(grid))
            return;
        try
        {
            Install(source, grid, true, detail, snapshot, keepIds: true);
            Ghosts[grid].Discovered = true;
            Ghosts[grid].LastNear = Environment.TickCount64;
            Watched[grid] = source;
            RetryAfter.Remove(grid);
            Interlocked.Exchange(ref m_nextSubscribeMs, 0);
        }
        catch
        {
            if (Ghosts.TryGetValue(grid, out Ghost ghost) && ghost.Entity == null)
                Ghosts.Remove(grid);
            RetryAfter[grid] = Environment.TickCount64 + 3000;
            throw;
        }
    }
}
