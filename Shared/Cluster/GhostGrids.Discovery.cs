using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Sandbox.Game.Entities;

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
                if (next.TryGetValue(id, out var view))
                {
                    ghost.Discovered = true;
                    ghost.LastNear = now;
                    if (view.Source == ghost.Source)
                        continue;
                }
                else if (
                    !ghost.Discovered
                    || now - ghost.LastNear < ClusterConfig.GetInt("ghost.leaseSeconds") * 1000L
                )
                    continue;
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
            if (
                Fetching.Contains(grid)
                || RetryAfter.TryGetValue(grid, out long after) && now < after
                || !CanDiscover(grid)
            )
                continue;
            Fetching.Add(grid);
            string source = pair.Value.Source;
            Detail detail =
                pair.Value.Gap < ClusterConfig.GetInt("ghost.weaponRangeMeters")
                    ? Detail.Full
                    : Detail.Shell;
            Task.Run(() =>
            {
                try
                {
                    byte[] snapshot = FetchSnapshot(source, grid, detail);
                    Post(() => InstallNearby(source, grid, detail, snapshot));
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
