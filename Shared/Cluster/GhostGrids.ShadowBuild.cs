using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using SpaceEngineers.Game.Entities.Blocks;
using SpaceEngineers.Game.Entities.Blocks.SafeZone;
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

    /// <summary>Game thread: unit -> the grant whose shadow is on its way, since when (ms), whether its builds were
    /// hurried (<see cref="Hurry"/>), and whether its rest was built at once.</summary>
    private static readonly Dictionary<
        long,
        (long Grant, long Since, bool Hurried, bool Over)
    > ShadowWaits = new();

    private static bool BuildsOverFrames =>
        KeptView.Enabled && KeepEntity && ClusterConfig.GetInt("ghost.buildMs") > 0;

    /// <summary>Game thread: the grids on their way to a full ghost for a shadow, and when (ms) one that failed is
    /// tried again.</summary>
    private static readonly Dictionary<long, long> ShadowBuilds = new();

    private const int ShadowBuildRetryMs = 1000;

    private const int BuildsPerGrant = 2;

    /// <summary>SE-3414: whether a ghost that was built for the grant and changed since is built once more. Not one that
    /// keeps changing, like a base under fire: it would have changed again by the end of that build, and the long frame
    /// at its end (3 s with 33,000 blocks) would be for nothing, as the start builds the grid anyway.</summary>
    private static bool BuildsOnceMore(Ghost ghost) =>
        ghost.Builds < BuildsPerGrant && ghost.Changes < 2;

    /// <summary>The stale mark of a ghost built anew for the grant: it shows the state it was built from.</summary>
    private const string Renewed = "renewed";

    /// <summary>How much longer than its lease a ghost stays after its shadow ended: an abandoned flip is mostly tried
    /// again, 14 s later on the live cluster.</summary>
    private const int NextGrantMs = 20000;

    /// <summary>Game thread, a shadow's state before anything of it is applied: how many of its grids have no full ghost
    /// here yet. Their builds start.</summary>
    private static int BuildsMissing(
        string source,
        ShadowMessage message,
        ShadowUnit shadow,
        ShadowAhead ahead
    )
    {
        if (!BuildsOverFrames || !UnitService.MayShadow(message.Unit, message.Grant))
            return 0;
        long now = Environment.TickCount64;
        if (!ShadowWaits.TryGetValue(message.Unit, out var wait) || wait.Grant != message.Grant)
            wait = (message.Grant, now, false, false);
        if (wait.Over)
            return 0;
        int missing = 0;
        bool under = false;
        foreach (var (grid, header, changed, removed) in message.Grids)
        {
            AheadGrid worked = ahead?.Grids.GetValueOrDefault(grid);
            if (
                HasFullGhost(grid)
                && RenewCause(message.Grant, grid, worked?.Change?.Cause) == null
            )
            {
                // Nobody may be near it here, and the others take their time.
                Ghosts[grid].LastNear = now;
                // It kept changing during its second build, which has no use any more. The first one goes on: its cause may
                // be missing here, as a state isn't compared while another grid of the unit is built.
                if (Ghosts[grid].BuiltFor == message.Grant && ShadowBuilds.ContainsKey(grid))
                    AbandonGhost(grid);
                // It was built while the handler thread compared the state with what stood here before. The owner sends
                // the state again, else the comparison would take a long frame. SE-3414: nothing is compared with a ghost
                // that lost blocks, and one that loses them all the time would never be as it was.
                if (
                    changed.Count >= AheadBlocks
                    && Ghosts[grid].State != null
                    && worked?.Revision != Ghosts[grid].Revision
                )
                {
                    missing++;
                    under = true;
                }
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
            GridState state =
                (worked?.Held == known ? worked?.Next : null)
                ?? Next(known, header ?? known?.Header, changed, removed);
            if (state.Header == null)
                return 0; // Refused below, for the header.
            ShadowBuilds[grid] = long.MaxValue;
            long unit = message.Unit;
            try
            {
                MyObjectBuilder_CubeGrid builder = ahead?.Take(state) ?? Assemble(state);
                BuildSliced(
                    builder,
                    Detail.Full,
                    keepIds: true,
                    sliced => InstallMissing(source, unit, message.Grant, grid, builder, sliced),
                    known: state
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
        // SE-3398: built at once, a ship starts again from its first block, and that frame took 8 s. What is under way
        // gets more of each frame first.
        if (now - wait.Since >= ReadyWaitMs)
        {
            bool hurries = now - wait.Since < 2 * ReadyWaitMs;
            if (hurries)
                foreach (var (grid, _, _, _) in message.Grids)
                    under |= Hurry(grid);
            if (hurries && under)
            {
                if (!wait.Hurried)
                    Log(
                        $"shadow of unit {message.Unit} (grant {message.Grant}) still lacks {missing} of {message.Grids.Count} grids after {now - wait.Since} ms: their builds are hurried"
                    );
                wait.Hurried = true;
                ShadowWaits[message.Unit] = wait;
                return missing;
            }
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

    /// <summary>
    /// SE-2848: why the start would build this grid again although it is here, null when it wouldn't. The ghost is built anew
    /// over several frames then, before the shadow counts as ready: the owner simulates the unit meanwhile, and nothing is
    /// left to build when it has stopped.
    /// </summary>
    /// <param name="change">What the unit's state has and the ghost can't take in place.</param>
    private static string RenewCause(long grant, long grid, string change)
    {
        if (
            !StartsOverFrames
            || !Ghosts.TryGetValue(grid, out Ghost ghost)
            || ghost.Entity is not { MarkedForClose: false } entity
        )
            return null;
        // SE-3414: new, lost or painted blocks since that build.
        if (ghost.BuiltFor == grant)
            return
                ghost.State == null
                && (ghost.Unit == 0 || ghost.Stale == Renewed)
                && BuildsOnceMore(ghost)
                ? "its builder is unknown"
                : null;
        return ghost.Stale
            ?? change
            // New, lost or painted blocks came since: the first state can't be compared with it.
            ?? (ghost.Unit == 0 && ghost.State == null ? "its builder is unknown" : null)
            ?? (
                ghost.Ran
                && entity
                    .GetFatBlocks()
                    .Any(block =>
                        block is MyPistonBase or MySafeZoneBlock or MyLandingGear { IsLocked: true }
                    )
                    ? "it ran here"
                    : null
            );
    }

    internal static void BuildsOnceMoreSelfTest()
    {
        static void Check(bool ok, string what)
        {
            if (!ok)
                throw new Exception("second build of a ghost: " + what);
        }
        Ghost ghost = new() { Builds = 1, State = Next(null, [1], [], []) };
        ghost.Changed();
        Check(ghost.State == null, "after a change it doesn't show its builder any more");
        Check(BuildsOnceMore(ghost), "changed once since its build: it is built once more");
        ghost.Changed();
        Check(!BuildsOnceMore(ghost), "changed again: the start builds it");
        (ghost.Builds, ghost.Changes) = (2, 1);
        Check(!BuildsOnceMore(ghost), "no third build");
    }

    /// <summary>SE-3414, game thread: a shadow is on its way for the grant this ghost was built for. Its states tell which
    /// blocks are gone.</summary>
    private static bool AwaitsShadow(Ghost ghost, long now) =>
        ghost.BuiltFor != 0
        && ShadowWaits.Values.Any(wait =>
            wait.Grant == ghost.BuiltFor && now - wait.Since < 2 * ReadyWaitMs
        );

    private static bool HasFullGhost(long grid) =>
        Ghosts.TryGetValue(grid, out Ghost ghost)
        && ghost.Built == Detail.Full
        && ghost.Entity is { MarkedForClose: false }
        && ghost.Entity.EntityId == grid;

    /// <summary>One grid of a state, worked out before the frame that applies it.</summary>
    private sealed class AheadGrid
    {
        /// <summary>The state held here, and the one the grid shows, when it was compared.</summary>
        public GridState Held,
            Shown;
        public GridState Next;

        /// <summary>SE-3377: why the grid already waits for the end marker, null when it follows.</summary>
        public string Stale;

        /// <summary>No full ghost of it is here yet, or one that is built anew, and whether its build is still to be
        /// started.</summary>
        public bool Missing,
            ToBuild;

        /// <summary>The ghost's when it was compared. With another one since then, the comparison is worth nothing.</summary>
        public int Revision;

        /// <summary>It is built anew when the ghost can't take the change.</summary>
        public bool MayRenew;

        /// <summary>Null: not compared.</summary>
        public GridChange Change;
    }

    /// <summary>What of a state touches nothing in the world: comparing thousands of blocks with what the grids show and
    /// reading them. Done in the frame that applied the state, a ship of 18,000 blocks held up its next node for 1.9 s.
    /// </summary>
    private sealed class ShadowAhead
    {
        public readonly Dictionary<long, AheadGrid> Grids = new();
        public readonly Dictionary<GridState, MyObjectBuilder_CubeGrid> Builders = new();

        /// <summary>Null when the grid's states here are others by now.</summary>
        public AheadGrid Of(long grid, GridState held, GridState shown) =>
            Grids.TryGetValue(grid, out AheadGrid done) && done.Held == held && done.Shown == shown
                ? done
                : null;

        /// <summary>The state's builder, once: whoever builds from it changes it.</summary>
        public MyObjectBuilder_CubeGrid Take(GridState state) =>
            Builders.Remove(state, out MyObjectBuilder_CubeGrid builder) ? builder : null;
    }

    /// <summary>A state with fewer blocks to look at is done in its frame.</summary>
    private const int AheadBlocks = 200;

    /// <summary>Game thread: the states to work on before the frame that applies this message, null when it isn't worth
    /// one more frame.</summary>
    private static List<AheadGrid> WorthAhead(ShadowMessage message)
    {
        if (!BuildsOverFrames)
            return null;
        Shadows.TryGetValue(message.Unit, out ShadowUnit shadow);
        ShadowUnit ended = null;
        if (shadow?.Grant != message.Grant)
            (ended, shadow) = (shadow, null);
        if (!message.Snapshot && shadow?.Stamp != message.BaseStamp)
            return null; // Refused.
        List<AheadGrid> grids = new();
        int blocks = 0;
        foreach (var (grid, _, changed, _) in message.Grids)
        {
            AheadGrid one = new()
            {
                Missing =
                    !HasFullGhost(grid)
                    || !message.End && RenewCause(message.Grant, grid, null) != null,
                MayRenew = !message.End && RenewCause(message.Grant, grid, "") != null,
            };
            one.ToBuild =
                one.Missing && !Fetching.Contains(grid) && !ShadowBuilds.ContainsKey(grid);
            shadow?.Grids.TryGetValue(grid, out one.Held);
            if (Ghosts.TryGetValue(grid, out Ghost ghost))
            {
                one.Revision = ghost.Revision;
                // A renewed one catches up with the next state (SE-2848).
                if (
                    ghost.Unit == message.Unit
                    && one.Held != null
                    && !message.End
                    && ghost.Stale != Renewed
                )
                    one.Stale = ghost.Stale;
                if (ghost.Stale != null || one.Held == null && ghost.Unit == 0 && !one.Missing)
                    one.Shown = ghost.State;
                else if (one.Held != null)
                    one.Shown = one.Held;
                // As it is once the shadow of the grant before has ended (DowngradeUnit).
                else if (ghost.Unit == message.Unit && !one.Missing)
                    ended?.Grids.TryGetValue(grid, out one.Shown);
            }
            blocks +=
                message.End || one.Shown != one.Held
                    ? changed.Count + (one.Held?.Blocks.Count ?? 0)
                    : changed.Count;
            grids.Add(one);
        }
        // While grids are missing, a state only starts their builds.
        if (!message.End && grids.Exists(one => one.Missing))
            for (int i = 0; i < grids.Count; i++)
                if (!grids[i].ToBuild)
                    grids[i] = null;
        return blocks < AheadBlocks || grids.TrueForAll(one => one == null) ? null : grids;
    }

    /// <summary>The start of this unit builds all of its grids again.</summary>
    private static bool RebuildsAtEnd(ShadowMessage message) =>
        BuildsOverFrames && !KeepParts && message.Grids.Count > 1;

    /// <summary>Handler thread.</summary>
    private static ShadowAhead WorkAhead(ShadowMessage message, List<AheadGrid> grids)
    {
        ShadowAhead ahead = new();
        for (int i = 0; i < grids.Count; i++)
        {
            if (grids[i] is not { } one)
                continue;
            var (grid, header, changed, removed) = message.Grids[i];
            try
            {
                one.Next = Next(
                    message.Snapshot ? null : one.Held,
                    header ?? one.Held?.Header,
                    changed,
                    removed
                );
                if (one.Next.Header == null)
                    continue;
                // The final state is built or started from, the first one of a grid that isn't here is built.
                if (message.End || one.ToBuild)
                    ahead.Builders[one.Next] = Assemble(one.Next);
                // A large grid that waits for the end marker is compared then, once.
                if (one.Stale != null)
                    one.Change = new() { Cause = one.Stale };
                else if (
                    one.Shown != null
                    && !one.ToBuild
                    && !(message.End && RebuildsAtEnd(message))
                )
                    one.Change = CompareSent(
                        message,
                        one.Held,
                        one.Shown,
                        one.Next,
                        header,
                        changed,
                        removed
                    );
                if (one.MayRenew && one.Change?.Cause != null)
                    ahead.Builders[one.Next] = Assemble(one.Next);
                ahead.Grids[grid] = one;
            }
            catch (Exception exception)
            {
                // The game thread does it again and deals with it.
                Log("state of grid " + grid + " can't be worked out ahead: " + exception.Message);
            }
        }
        return ahead;
    }

    private static bool InstallMissing(
        string source,
        long unit,
        long grant,
        long grid,
        MyObjectBuilder_CubeGrid builder,
        (SlicedBuild, GridState)? sliced
    )
    {
        ShadowBuilds.Remove(grid);
        bool renews = HasFullGhost(grid);
        if (
            sliced?.Item1.Abandoned == true
            || Simulated(grid)
            || renews
                && (
                    !UnitService.MayShadow(unit, grant)
                    || Ghosts[grid].BuiltFor == grant && RenewCause(grant, grid, null) == null
                )
        )
            return false;
        try
        {
            int builds =
                renews && Ghosts[grid].BuiltFor == grant ? Math.Max(1, Ghosts[grid].Builds) : 0;
            bool shadowed = renews && Ghosts[grid].Unit == unit;
            if (renews)
                Undock([builder]);
            Install(
                source,
                grid,
                true,
                Detail.Full,
                builder,
                0,
                unit: shadowed ? unit : 0,
                keepIds: true,
                sliced: sliced
            );
            // It shows the state it was built from. The unit's shadow holds an older one.
            if (shadowed)
                Ghosts[grid].Stale = Renewed;
            Ghosts[grid].BuiltFor = grant;
            Ghosts[grid].Builds = builds + 1;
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
    internal static bool Outdated(long grid, long unit, string cause)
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
