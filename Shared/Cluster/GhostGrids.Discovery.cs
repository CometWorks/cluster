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
    private static Dictionary<long, (string Source, double Gap, bool Silent)> Nearby = new();
    private static readonly HashSet<long> Fetching = new();
    private static readonly Dictionary<long, long> RetryAfter = new();
    private static long m_nextFetch;

    /// <summary>When the last list came (SE-3007), and the silent nodes in it.</summary>
    private static long m_listedMs;
    private static string m_silentNodes = "";

    /// <summary>SE-3398: the grids of the last list that aren't here yet, and the Registry's time of that list. A player
    /// who is about to come waits for those around them.</summary>
    internal sealed record LackedGrids(long AsOf, long[] Grids);

    private const int MaxLacked = 500;
    private static LackedGrids m_lacked;

    /// <summary>Any thread; null before the first list, and with a Registry that doesn't date its lists.</summary>
    internal static LackedGrids Lacked => Volatile.Read(ref m_lacked);

    /// <param name="asOf">The Registry's time of the list, 0 from one that doesn't say.</param>
    internal static void Discover(JsonElement views, long asOf)
    {
        if (views.ValueKind != JsonValueKind.Array)
            return;
        var next = new Dictionary<long, (string Source, double Gap, bool Silent)>();
        foreach (var view in views.EnumerateArray())
        {
            string source = view.GetProperty("Source").GetString();
            double gap = view.GetProperty("Gap").GetDouble();
            bool silent =
                view.TryGetProperty("Silent", out JsonElement quiet)
                && quiet.ValueKind == JsonValueKind.True;
            if (string.IsNullOrEmpty(source) || source == NodeId)
                continue;
            foreach (var id in view.GetProperty("Grids").EnumerateArray())
                next[id.GetInt64()] = (source, gap, silent);
        }
        Post(() =>
        {
            Nearby = next;
            if (asOf != 0)
                Volatile.Write(
                    ref m_lacked,
                    new LackedGrids(
                        asOf,
                        next.OrderBy(view => view.Value.Gap)
                            .Select(view => view.Key)
                            .Where(id => MyEntities.GetEntityById(id) == null)
                            .Take(MaxLacked)
                            .ToArray()
                    )
                );
            long now = Environment.TickCount64;
            foreach (long id in RetryAfter.Keys.Where(id => !next.ContainsKey(id)).ToArray())
                RetryAfter.Remove(id);
            AskSilent(now);
            long unheard = now - m_listedMs;
            // SE-3007: this node stood still, or the Gateway was away. That time is off no ghost's lease.
            if (m_listedMs != 0 && unheard > UnheardMs)
                foreach (Ghost ghost in Ghosts.Values)
                {
                    ghost.LastNear = Math.Min(now, ghost.LastNear + unheard);
                    ghost.OwnedMs = Math.Min(now, ghost.OwnedMs + unheard);
                }
            m_listedMs = now;
            NoteSilent(next);
            KeptView.StillThere(
                next.Where(x => MyEntities.GetEntityById(x.Key) == null)
                    .Select(x => (x.Key, x.Value.Silent))
            );
            int over = 0,
                blocks = 0,
                wait = 0;
            HashSet<Ghost> ended = LeasesEnded(now, next);
            foreach (Ghost ghost in Ghosts.Values.ToArray())
            {
                if (ghost.Unit != 0 || !ghost.Auto || !ghost.KeepIds)
                    continue;
                long id = ghost.SourceGrid;
                bool listed = next.TryGetValue(id, out var view);
                // SE-3007: the grid's node only stands still. The ghost stays as it is until the node is heard again, or
                // is dead for the Registry: then the lease has run since it was last heard.
                if (listed && view.Silent)
                    continue;
                if (listed)
                {
                    ghost.Discovered = true;
                    ghost.LastNear = now;
                    if (view.Source == ghost.Source)
                        continue;
                }
                else if (!ended.Contains(ghost))
                    continue;
                // SE-3116: a player leaves from it: at the next view.
                if (Occupied(ghost.Entity))
                    continue;
                if (!listed && !LeaseEndFits(ref blocks, ghost.Entity?.BlocksCount ?? 0))
                {
                    wait++;
                    continue;
                }
                Watched.TryRemove(id, out _);
                Ghosts.Remove(id);
                // Another node has it now: its ghost comes with the next fetch.
                Drop(ghost.Entity, returns: listed);
                Interlocked.Exchange(ref m_nextSubscribeMs, 0);
                if (!listed)
                    over++;
            }
            if (over != 0)
                Log(
                    "ghosts dropped at the end of their lease: "
                        + over
                        + (wait == 0 ? "" : " wait=" + wait)
                );
        });
    }

    private static long LeaseMs => ClusterConfig.GetInt("ghost.leaseSeconds") * 1000L;

    /// <summary>SE-3252: the ghosts that stay although nobody was near for <c>ghost.leaseSeconds</c>.</summary>
    private static int m_waitingGhosts;
    private static int m_waitingBlocks;
    private static long m_nearbyBuilt;

    /// <param name="LastNear">When a player was last near, in ms.</param>
    /// <param name="OwnedMs">When its source last said that it simulates the grid and feeds its changes.</param>
    /// <param name="Still">A static grid that doesn't move.</param>
    internal readonly record struct Lease(long LastNear, long OwnedMs, bool Still, int Blocks);

    /// <summary>Game thread: the discovered ghosts that no player is near and whose lease is over.</summary>
    private static HashSet<Ghost> LeasesEnded(
        long now,
        Dictionary<long, (string Source, double Gap, bool Silent)> near
    )
    {
        Ghost[] away = Ghosts
            .Values.Where(ghost =>
                ghost.Unit == 0
                && ghost.Auto
                && ghost.KeepIds
                && ghost.Discovered
                && !near.ContainsKey(ghost.SourceGrid)
            )
            .ToArray();
        bool[] over = LeaseOver(
            now,
            Array.ConvertAll(
                away,
                ghost => new Lease(
                    ghost.LastNear,
                    ghost.OwnedMs,
                    ghost.Entity is { IsStatic: true } && (!ghost.HasPose || ghost.Pose.AtRest),
                    ghost.Entity?.BlocksCount ?? 0
                )
            ),
            LeaseMs,
            ClusterConfig.GetInt("ghost.staticLeaseSeconds") * 1000L,
            ClusterConfig.GetInt("ghost.staticLeaseBlocks")
        );
        int waiting = 0,
            blocks = 0;
        for (int i = 0; i < away.Length; i++)
            if (!over[i] && now - away[i].LastNear >= LeaseMs)
            {
                waiting++;
                blocks += away[i].Entity?.BlocksCount ?? 0;
            }
        (m_waitingGhosts, m_waitingBlocks) = (waiting, blocks);
        return away.Where((_, i) => over[i]).ToHashSet();
    }

    /// <summary>
    /// SE-3252: a node with a trader near a station dropped the station's ghost 10 s after the trader was gone and built
    /// it again for the next one, 3,900 blocks every few minutes. So the ghost of a static grid stays longer, as long as
    /// its source answers for it: a ghost whose source is dead or silent or no longer has the grid gets no changes any
    /// more. All of those have <paramref name="maxBlocks"/> together, and the ones nobody was near for the longest time
    /// go first. One that doesn't fit makes no room for itself: the smaller ones stay.
    /// </summary>
    internal static bool[] LeaseOver(
        long now,
        Lease[] away,
        long leaseMs,
        long staticMs,
        int maxBlocks
    )
    {
        bool[] over = new bool[away.Length];
        long blocks = 0;
        foreach (int i in Enumerable.Range(0, away.Length).OrderByDescending(i => away[i].LastNear))
        {
            Lease one = away[i];
            if (now - one.LastNear < leaseMs)
                continue;
            over[i] =
                !one.Still
                || now - one.LastNear >= staticMs
                || now - one.OwnedMs >= leaseMs
                || blocks + one.Blocks > maxBlocks;
            if (!over[i])
                blocks += one.Blocks;
        }
        return over;
    }

    /// <summary>Game thread: the source simulates these grids and feeds their changes here.</summary>
    private static void NoteOwned(string source, IEnumerable<long> grids)
    {
        long now = Environment.TickCount64;
        foreach (long id in grids)
            if (Ghosts.TryGetValue(id, out Ghost ghost) && ghost.Source == source)
                ghost.OwnedMs = now;
    }

    /// <summary>SE-3161: a player leaves for another node, and all the ghosts it had around it run out at once. The game
    /// closes them in one frame, 0.03 ms a block: 54 stations took 2.5 s, for everyone who stayed. So each list drops one
    /// ghost, and more only up to this many blocks; the others go with the next lists, a second apart.</summary>
    private const int LeaseEndBlocks = 2000;

    internal static bool LeaseEndFits(ref int blocks, int more)
    {
        if (blocks != 0 && blocks + more > LeaseEndBlocks)
            return false;
        blocks += Math.Max(1, more);
        return true;
    }

    /// <summary>A list comes with each heartbeat, every second.</summary>
    private const long UnheardMs = 3000;

    private static void NoteSilent(Dictionary<long, (string Source, double Gap, bool Silent)> next)
    {
        string nodes = string.Join(
            ",",
            next.Values.Where(view => view.Silent)
                .Select(view => view.Source)
                .Distinct()
                .OrderBy(x => x)
        );
        if (nodes == m_silentNodes)
            return;
        m_silentNodes = nodes;
        Log(
            nodes == ""
                ? "no node with ghosts here is silent any more"
                : "silent: "
                    + nodes
                    + ", its ghosts stay: "
                    + Ghosts.Keys.Count(id => next.TryGetValue(id, out var view) && view.Silent)
        );
    }

    /// <summary>Game thread (SE-3007): a client arrived. While it was on its way nobody was near the ghosts here for the
    /// Registry, so their leases may run out before its next view names them again. Not those that wait for a player
    /// (SE-3252): with someone arriving all the time they would never go.</summary>
    internal static void RenewLeases()
    {
        long now = Environment.TickCount64;
        foreach (Ghost ghost in Ghosts.Values)
            ghost.LastNear = LeaseRenewed(ghost.LastNear, now, LeaseMs);
    }

    internal static long LeaseRenewed(long lastNear, long now, long leaseMs) =>
        now - lastNear < leaseMs ? now : lastNear;

    private static long[] m_silent;
    private static long m_silentAsked;

    /// <summary>Heartbeat thread: the grids to ask the Registry about, once each; null with none.</summary>
    internal static long[] TakeSilent() => Interlocked.Exchange(ref m_silent, null);

    /// <summary>
    /// Game thread (SE-2849): the plain ghosts that got no pose for 5 s, in view or not. A source sends one at least
    /// every <c>ghost.feedMaxMs</c> (2 s), so its grid is gone or the source is silent, and only the Registry can tell
    /// which: it names the grids no unit has in <c>GridsGone</c> (<see cref="DropGone"/>). Without an answer the ghost
    /// stays. Each ghost is asked about every 3 s, 200 at a time.
    /// </summary>
    private static void AskSilent(long now)
    {
        Ghost[] silent = Ghosts
            .Values.Where(ghost =>
                ghost.Unit == 0
                && ghost.Auto
                && ghost.KeepIds
                && now - ghost.FedMs >= 5000
                && now - ghost.AskedMs >= 3000
            )
            .OrderBy(ghost => ghost.AskedMs)
            .Take(200)
            .ToArray();
        if (silent.Length == 0)
            return;
        foreach (Ghost ghost in silent)
            ghost.AskedMs = now;
        Interlocked.Add(ref m_silentAsked, silent.Length);
        Volatile.Write(ref m_silent, silent.Select(ghost => ghost.SourceGrid).ToArray());
    }

    /// <summary>
    /// Heartbeat thread (SE-2997): the Registry's grids of units that ended with no grid left, and those of
    /// <see cref="AskSilent"/> that are in no unit. A plain ghost of one
    /// goes now: the unit's owner before a flip keeps its grids as ghosts (<see cref="AdoptGhosts"/>) with no lease
    /// running, and a discovered ghost would stay until its lease is over. A shadow or a simulated grid of that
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
                KeptView.Gone(id);
                if (
                    !Ghosts.TryGetValue(id, out Ghost ghost)
                    || ghost.Unit != 0
                    // It gets no pose any more, so the Registry is asked about it again (AskSilent).
                    || Occupied(ghost.Entity)
                )
                    continue;
                Watched.TryRemove(id, out _);
                Ghosts.Remove(id);
                Drop(ghost.Entity);
                dropped = true;
                Log("ghost of grid " + id + " dropped: its unit ended or no unit has it");
            }
            if (dropped)
                Interlocked.Exchange(ref m_nextSubscribeMs, 0);
        });
    }

    /// <summary>
    /// Heartbeat thread (SE-3336): the Registry's answer to <see cref="AskSilent"/>, the nodes that have those grids. A ghost
    /// that a unit's stop left here follows the flip's target. When the unit goes on from there, the ghost follows it to
    /// its next owner; it asked the old one for its shell every second. The ghosts in this node's view are left to
    /// <see cref="Discover"/>.
    /// </summary>
    internal static void TakeSources(JsonElement sources)
    {
        if (sources.ValueKind != JsonValueKind.Array)
            return;
        (string Source, long Grid)[] owned =
        [
            .. sources
                .EnumerateArray()
                .SelectMany(x =>
                    x.GetProperty("Grids")
                        .EnumerateArray()
                        .Select(id => (x.GetProperty("Source").GetString(), id.GetInt64()))
                ),
        ];
        Post(() =>
        {
            foreach ((string source, long grid) in owned)
                if (
                    source != NodeId
                    && Ghosts.TryGetValue(grid, out Ghost ghost)
                    && ghost.Unit == 0
                    && ghost.Auto
                    && ghost.Source != source
                    && !Nearby.ContainsKey(grid)
                )
                {
                    Log($"ghost of grid {grid} follows {source}, no longer {ghost.Source}");
                    Follow(ghost, source);
                    Interlocked.Exchange(ref m_nextSubscribeMs, 0);
                }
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
        // SE-3161: the builds take their time, so what is next to a player comes first.
        foreach (var pair in Nearby.OrderBy(pair => pair.Value.Gap))
        {
            long grid = pair.Key;
            if (
                // It would answer only after its silence, and hold up the fetches from the others.
                pair.Value.Silent
                || Fetching.Contains(grid)
                || RetryAfter.TryGetValue(grid, out long after) && now < after
                || !CanDiscover(grid)
            )
                continue;
            Fetching.Add(grid);
            string source = pair.Value.Source;
            Detail detail = pair.Value.Gap < FullRange() ? Detail.Full : Detail.Shell;
            Task.Run(() =>
            {
                try
                {
                    byte[] snapshot = FetchSnapshot(source, grid, detail);
                    MyObjectBuilder_CubeGrid builder = ReadSnapshot(grid, snapshot);
                    Post(() =>
                    {
                        if (IsWanted(source, grid))
                            BuildSliced(
                                builder,
                                detail,
                                keepIds: true,
                                sliced =>
                                    InstallNearby(
                                        source,
                                        grid,
                                        detail,
                                        builder,
                                        snapshot.Length,
                                        sliced
                                    )
                            );
                        else
                            Fetching.Remove(grid);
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

    private static bool IsWanted(string source, long grid) =>
        Nearby.TryGetValue(grid, out var view) && view.Source == source && CanDiscover(grid);

    private static bool InstallNearby(
        string source,
        long grid,
        Detail detail,
        MyObjectBuilder_CubeGrid builder,
        int bytes,
        (SlicedBuild, GridState)? sliced
    )
    {
        Fetching.Remove(grid);
        if (sliced?.Item1.Abandoned == true || !IsWanted(source, grid))
            return false;
        try
        {
            Install(source, grid, true, detail, builder, bytes, keepIds: true, sliced: sliced);
            Ghosts[grid].Discovered = true;
            Ghosts[grid].LastNear = Environment.TickCount64;
            Watched[grid] = source;
            RetryAfter.Remove(grid);
            Interlocked.Increment(ref m_nearbyBuilt);
            Interlocked.Exchange(ref m_nextSubscribeMs, 0);
            return true;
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
