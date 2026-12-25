using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Game.Entities;
using VRage.Game;

namespace ClusterPlugin;

/// <summary>
/// SE-3168: a unit's shadow without a long frame. The first state of a unit used to build every grid of it that had no
/// usable ghost here, all in the frame that applied it, and a later state built a grid again for one changed block that
/// can't be patched. A ship of 70 grids held up its next node for seconds, so the announcements got no answer and the flip
/// was abandoned. Now the missing grids become plain ghosts over several frames (<see cref="SlicedBuild"/>), the owner sends
/// its state again until they stand, and a grid that can't be patched stays as it is until the end marker.
/// </summary>
internal static partial class GhostGrids
{
    /// <summary><c>flip.readyWaitSeconds</c> in ms, 0 with <c>flip.keepView</c> off.</summary>
    private static long ReadyWaitMs =>
        KeptView.Enabled ? Math.Max(0, ClusterConfig.GetInt("flip.readyWaitSeconds")) * 1000L : 0;

    /// <summary>Game thread: unit -> the grant whose shadow is on its way, since when (ms), and whether its rest was
    /// built at once.</summary>
    private static readonly Dictionary<long, (long Grant, long Since, bool Over)> ShadowWaits =
        new();

    private static bool BuildsOverFrames =>
        KeptView.Enabled && KeepEntity && ClusterConfig.GetInt("ghost.buildMs") > 0;

    /// <summary>Game thread: the grids on their way to a full ghost for a shadow, and when (ms) one that failed is
    /// tried again.</summary>
    private static readonly Dictionary<long, long> ShadowBuilds = new();

    private const int ShadowBuildRetryMs = 1000;

    /// <summary>How much longer than its lease a ghost stays after its shadow ended: an abandoned flip is mostly tried
    /// again, 14 s later on the live cluster.</summary>
    private const int NextGrantMs = 20000;

    /// <summary>Game thread, a shadow's state before anything of it is applied: how many of its grids have no full ghost
    /// here yet. Their builds start.</summary>
    private static int BuildsMissing(string source, ShadowMessage message, ShadowUnit shadow)
    {
        if (!BuildsOverFrames || !UnitService.MayShadow(message.Unit, message.Grant))
            return 0;
        long now = Environment.TickCount64;
        if (!ShadowWaits.TryGetValue(message.Unit, out var wait) || wait.Grant != message.Grant)
            wait = (message.Grant, now, false);
        if (wait.Over)
            return 0;
        int missing = 0;
        foreach (var (grid, header, changed, removed) in message.Grids)
        {
            if (HasFullGhost(grid))
            {
                // Nobody may be near it here, and the others take their time.
                Ghosts[grid].LastNear = now;
                continue;
            }
            missing++;
            // Discovery's own fetch may bring it, or a shell, which the next state replaces.
            if (
                Fetching.Contains(grid)
                || ShadowBuilds.TryGetValue(grid, out long retry) && now < retry
            )
                continue;
            GridState known = null;
            if (!message.Snapshot)
                shadow?.Grids.TryGetValue(grid, out known);
            GridState state = new()
            {
                Header = header ?? known?.Header,
                Blocks = known == null ? new() : new(known.Blocks),
            };
            if (state.Header == null)
                return 0; // Refused below, for the header.
            foreach ((long key, byte[] bytes) in changed)
                state.Blocks[key] = bytes;
            foreach (long key in removed)
                state.Blocks.Remove(key);
            ShadowBuilds[grid] = long.MaxValue;
            long unit = message.Unit;
            try
            {
                MyObjectBuilder_CubeGrid builder = Assemble(state);
                BuildSliced(
                    builder,
                    Detail.Full,
                    keepIds: true,
                    sliced => InstallMissing(source, unit, grid, builder, sliced)
                );
            }
            catch (Exception exception)
            {
                BuildFailed(unit, grid, exception);
            }
        }
        if (missing == 0)
        {
            ShadowWaits.Remove(message.Unit);
            return 0;
        }
        if (now - wait.Since >= ReadyWaitMs)
        {
            wait.Over = true;
            Log(
                "WARNING: shadow of unit "
                    + message.Unit
                    + " (grant "
                    + message.Grant
                    + ") still lacks "
                    + missing
                    + " of "
                    + message.Grids.Count
                    + " grids after "
                    + (now - wait.Since)
                    + " ms: they are built at once"
            );
        }
        ShadowWaits[message.Unit] = wait;
        return wait.Over ? 0 : missing;
    }

    private static bool HasFullGhost(long grid) =>
        Ghosts.TryGetValue(grid, out Ghost ghost)
        && ghost.Built == Detail.Full
        && ghost.Entity is { MarkedForClose: false }
        && ghost.Entity.EntityId == grid;

    private static bool InstallMissing(
        string source,
        long unit,
        long grid,
        MyObjectBuilder_CubeGrid builder,
        (SlicedBuild, GridState)? sliced
    )
    {
        ShadowBuilds.Remove(grid);
        if (HasFullGhost(grid) || Simulated(grid))
            return false;
        try
        {
            Install(source, grid, true, Detail.Full, builder, 0, keepIds: true, sliced: sliced);
            Ghosts[grid].Discovered = true;
            Ghosts[grid].LastNear = Environment.TickCount64;
            Watched[grid] = source;
            return true;
        }
        catch (Exception exception)
        {
            if (Ghosts.TryGetValue(grid, out Ghost ghost) && ghost.Entity == null)
                Ghosts.Remove(grid);
            BuildFailed(unit, grid, exception);
            return false;
        }
    }

    /// <summary>A grid of that id is in the world and is no ghost: the unit came here another way meanwhile.</summary>
    private static bool Simulated(long grid) =>
        MyEntities.GetEntityById(grid) is { MarkedForClose: false } entity && !IsGhost(entity);

    private static void BuildFailed(long unit, long grid, Exception exception)
    {
        ShadowBuilds[grid] = Environment.TickCount64 + ShadowBuildRetryMs;
        Log("grid " + grid + " for the shadow of unit " + unit + ": " + exception.Message);
    }

    /// <summary>Game thread: the ghost can't follow the unit's state in place. False when there is none to keep: the grid
    /// is built now.</summary>
    private static bool Outdated(long grid, long unit, string cause)
    {
        if (
            !Ghosts.TryGetValue(grid, out Ghost ghost)
            || ghost.Unit != unit
            || ghost.Entity is not { MarkedForClose: false }
        )
            return false;
        if (ghost.Stale == null)
            Log("shadow of grid " + grid + " waits for the end marker: " + cause);
        ghost.Stale = cause;
        ghost.Revision++;
        return true;
    }

    /// <summary>Two states after a shadow stopped following: the unit's state has both, and the entity catches up on both.</summary>
    internal static void OutdatedShadowSelfTest()
    {
        static List<(long, byte[])> Blocks(params (long Key, byte Value)[] blocks) =>
            blocks.Select(block => (block.Key, new[] { block.Value })).ToList();
        static void Check(bool ok, string what)
        {
            if (!ok)
                throw new Exception("outdated shadow: " + what);
        }
        GridState shown = Next(null, [1], Blocks((1, 1), (2, 1), (3, 1)), []);
        GridState first = Next(shown, [2], Blocks((1, 2)), []);
        GridState second = Next(first, first.Header, Blocks((2, 2)), []);
        Check(second.Blocks.Count == 3, "a state without a block's change keeps the block");
        Check(second.Blocks[1][0] == 2, "the change of the state before stays in the unit's state");
        var (header, changed, removed) = Difference(shown, second);
        Check(header, "the entity still shows the first header");
        Check(removed.Count == 0, "a block that wasn't sent again isn't gone");
        Check(
            changed.Select(block => block.Key).OrderBy(key => key).SequenceEqual([1L, 2L]),
            "the entity follows both changes"
        );
        GridState back = Next(second, [1], Blocks((1, 1), (2, 1)), [3]);
        (header, changed, removed) = Difference(shown, back);
        Check(
            !header && changed.Count == 0 && removed.SequenceEqual([3L]),
            "what is as it was needs no change, and a removed block is gone"
        );
    }

    private static void CountRebuild(string cause)
    {
        lock (RebuildCauses)
            RebuildCauses[cause] = RebuildCauses.TryGetValue(cause, out int n) ? n + 1 : 1;
    }
}
