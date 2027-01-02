using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Shared.Tools;
using VRage.Game;
using VRage.Game.Entity;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-2852: the flip of a unit from its owner to the grant's target, as the GhostFlip model validated it
/// (Models/GhostFlip). The owner announces a release at wall time T (<c>flip.leadMs</c> ahead) and simulates on; the
/// target's shadow acks that T. At T the owner stops only with the ack for that T: it takes the final state, closes its
/// grids, sends the final state with the end marker and writes it as the unit's auto-save. Without the ack it announces
/// again, and after <c>flip.attempts</c> it gives the grant back. The target starts on the end marker and turns its shadow
/// into the simulated grids; the owner drops its final state once the target started and the state is saved.
///
/// A unit left frozen (a stopped owner without "started", a shadow whose stream went silent) is resolved by the
/// Registry: the node asks (<see cref="UnitService.SetQuery"/>), the Registry probes the grant's target, and a node it
/// names owner resumes from the newest of its stopped copy, its shadow and the Registry's auto-save
/// (<see cref="ReconcileUnit"/>).
///
/// SE-3029: the target makes no unit physical inside a grid it simulates (<see cref="StartOverlap"/>). While the unit
/// will be inside one at T it answers "overlap" in place of the ack, so the owner simulates on, the unit passes through
/// as a ghost and is announced again at once (<see cref="HeldAnnouncement"/>); a final state that is inside one all
/// the same is not started, and the frozen unit goes back to its owner, in place where it can
/// (<see cref="ResumeInPlace"/>). In the same two places the target answers "voxels" while it lacks rock cut near the
/// unit (<see cref="HoldsCuts"/>).
/// </summary>
internal static partial class GhostGrids
{
    /// <summary>The owner's side of one flip. Game thread, except <see cref="Acked"/>.</summary>
    private sealed class FlipState
    {
        public long Unit;
        public long Grant;
        public string Target;
        public int Attempt;
        public bool Announced;
        public long TWallMs;
        public long NotBeforeMs;

        /// <summary>The attempt the target acked; written by the announcement's answer.</summary>
        public int Acked;

        /// <summary>SE-3029: the attempt the target answered "overlap" to (the unit would start inside a grid it
        /// simulates); written by the announcement's answer.</summary>
        public int Held;

        /// <summary>SE-3029: the announcements answered "overlap" that are not counted among
        /// <c>flip.attempts</c>, and when the first of them was answered.</summary>
        public int Holds;
        public long HoldSinceMs;

        /// <summary>The cuts near the unit before the first announcement, null when there are none. The announcement
        /// names their position, and it stays the same until the target has applied it: a ship that digs all the time
        /// makes new ones faster than that. The ones since then are the end marker's (<see cref="StoppedUnit.Cuts"/>).</summary>
        public VoxelCuts.Near Cuts;

        /// <summary>The attempt that was held because the target lacks these cuts, and the attempt whose ack says that
        /// it looked; written by the announcement's answer.</summary>
        public int HeldForCuts;

        /// <summary>SE-3484: the attempt whose "overlap" came with the word that this unit is to slide out.</summary>
        public int GivesWay;
        public int Looked;

        /// <summary>SE-3168: the attempt whose request has ended, with an answer or without; written by it. Then how long
        /// (ms) the last answered one took, the first T without an answer, and how many of them were not counted.</summary>
        public int Ended;
        public int AnswerMs;
        public long SilentSinceMs;
        public int Silent;

        /// <summary>SE-3072: the attempt whose ack says that the target builds the loose entities that come along.</summary>
        public int TakesLoose;
    }

    /// <summary>A stopped owner's final state, held until the target started and the state is saved.</summary>
    private sealed class StoppedUnit
    {
        public long Unit;
        public long Grant;
        public string Target;
        public MyObjectBuilder_CubeGrid[] Builders;
        public long Stamp;
        public long WallTicks;
        public long StoppedMs;
        public Dictionary<long, GridState> Baseline;
        public long BaseStamp;
        public string PluginStates;

        /// <summary>SE-3072: the floating objects and bags that went with it; closed here.</summary>
        public LooseState[] Loose = [];
        public int Saved;
        public int Started;

        /// <summary>Game thread: <see cref="IgcDeliveryService"/> was told that the unit runs again.</summary>
        public bool Released;

        /// <summary>Game thread: client requests refused since the last log line about them, and that line's time.</summary>
        public int RefusedUnlogged;
        public double RefusedLoggedMs;
        public int EndAnswered;

        /// <summary>SE-3029: the target answered the end marker that it will not start the unit inside a grid it
        /// simulates. The query goes out at once.</summary>
        public int Refused;

        /// <summary>SE-3029: the unit's grids kept as ghosts at the stop (<see cref="ToGhosts"/>), each with its
        /// ghost's revision then: what a resume in place needs untouched. Null when the stop closed the grids.</summary>
        public List<(MyCubeGrid Grid, int Revision)> Kept;
        public int Sending;
        public long NextEndMs;

        /// <summary>The cuts near the unit at the stop until the end marker may go, and where they are looked for; null
        /// when there are none since the ones the target confirmed with its ack.</summary>
        public VoxelCuts.Near Cuts;
        public BoundingBoxD[] CutsAt;
        public bool CutsClosed;
        public int CutsAsking;
        public long NextCutsMs;

        /// <summary>The position the target said it has applied.</summary>
        public string CutsThere;

        /// <summary>The position the end marker names: the target does not start the unit before it applied it. Null
        /// when there are no cuts near the unit.</summary>
        public string Position;
    }

    private static readonly Dictionary<long, FlipState> Flips = new();
    private static readonly ConcurrentDictionary<long, StoppedUnit> StoppedUnits = new();

    // SE-2964: the stopped units by grid, and their number. The client request guard reads them on every client event
    // of the server, so the usual case (nothing stopped) costs one volatile read and a stopped unit one lookup.
    private static readonly ConcurrentDictionary<long, StoppedUnit> StoppedGrids = new();
    private static int m_stoppedCount;

    /// <summary>Game thread: this node holds the final state of a unit it stopped.</summary>
    private static void HoldStopped(StoppedUnit stopped)
    {
        TakeStopped(stopped.Unit, out _);
        StoppedUnits[stopped.Unit] = stopped;
        foreach (MyObjectBuilder_CubeGrid grid in stopped.Builders)
            StoppedGrids[grid.EntityId] = stopped;
        Volatile.Write(ref m_stoppedCount, StoppedUnits.Count);
    }

    /// <summary>Game thread: the stopped unit leaves this node's hands. False when it holds none.</summary>
    private static bool TakeStopped(long unit, out StoppedUnit stopped)
    {
        if (!StoppedUnits.TryRemove(unit, out stopped))
            return false;
        foreach (MyObjectBuilder_CubeGrid grid in stopped.Builders)
            StoppedGrids.TryRemove(new KeyValuePair<long, StoppedUnit>(grid.EntityId, stopped));
        Volatile.Write(ref m_stoppedCount, StoppedUnits.Count);
        if (stopped.RefusedUnlogged > 0)
            Log("unit " + unit + ": " + stopped.RefusedUnlogged + " more requests refused");
        return true;
    }

    /// <summary>Units this node is resuming: fetching the Registry's auto-save, or read and waiting for their build
    /// (<see cref="Builds"/>, SE-3016). Game thread.</summary>
    private static readonly HashSet<long> Resuming = new();

    /// <summary>The resuming units that wait for the voxel edits around them, which can take as long as an asteroid's
    /// base is missing, each with its epoch and its state as the final save of a node that closes. Game thread.</summary>
    private static readonly Dictionary<long, (long Epoch, Func<FinalSave> Final)> FenceWaits =
        new();

    private static bool HeldAt(long unit, long epoch) =>
        Held.TryGetValue(unit, out long held) && held == epoch;

    private static long m_nextResumeCheckMs;

    /// <summary>Unit -> the epoch this node last held its grids live at. A unit whose grids went away after that (a
    /// player deleted them) is not brought back from a copy.</summary>
    private static readonly Dictionary<long, long> Held = new();

    /// <summary>SE-2982: the epoch at which this node owns a unit there is no copy of, so it will not build it.</summary>
    private static readonly ConcurrentDictionary<long, long> NoCopies = new();

    /// <summary>Any thread: no grids of the unit will be built here at <paramref name="epoch"/>.</summary>
    internal static bool NoCopy(long unit, long epoch) =>
        NoCopies.TryGetValue(unit, out long at) && at == epoch;

    private static long m_flipAttempts;
    private static long m_flipStops;
    private static long m_flipAbandons;
    private static long m_flipStarts;
    private static long m_unitResumes;

    /// <summary>Any thread: the stopped owner's final state of <paramref name="unit"/> is saved (decision 2).</summary>
    internal static bool StoppedSaved(long unit) =>
        StoppedUnits.TryGetValue(unit, out StoppedUnit stopped)
        && Volatile.Read(ref stopped.Saved) == 1;

    private static StoppedUnit StoppedOf(long grid) =>
        AnyStopped && StoppedGrids.TryGetValue(grid, out StoppedUnit stopped) ? stopped : null;

    /// <summary>Any thread: this node holds a stopped unit.</summary>
    internal static bool AnyStopped => Volatile.Read(ref m_stoppedCount) != 0;

    /// <summary>
    /// Any thread: this node stopped the grid's unit for a flip and still holds its final state. No node simulates the
    /// unit until the target starts it or the flip is given back, and the copy here is the final state's leftover:
    /// what a client request changed on it would be lost with it (SE-2964).
    /// </summary>
    internal static bool StoppedHere(long grid) => StoppedOf(grid) != null;

    /// <summary>
    /// A ghost whose unit another node answers for. The node that stopped a unit answers for it until the target
    /// started it: other nodes still find its antennas and programmable block addresses here, and what they send
    /// waits for the unit (SE-2963, <see cref="IgcDeliveryService"/>).
    /// </summary>
    internal static bool OwnedElsewhere(MyEntity entity) =>
        IsGhost(entity)
        && !(
            StoppedOf((entity.GetTopMostParent() ?? entity).EntityId) is { } stopped
            && Volatile.Read(ref stopped.Started) == 0
        );

    private static long m_stoppedRequests;

    /// <summary>
    /// Game thread: a client request on a grid of a stopped unit was refused (SE-2964). The log gets one line per unit
    /// and second, with the number of refusals since the last one: a client can send requests every frame.
    /// </summary>
    internal static void RequestRefused(long grid, object request, string outcome, ulong client = 0)
    {
        Interlocked.Increment(ref m_stoppedRequests);
        StoppedUnit stopped = StoppedOf(grid);
        if (stopped == null)
            return;
        stopped.RefusedUnlogged++;
        double now = ClusterRuntime.LocalMilliseconds;
        if (stopped.RefusedLoggedMs != 0 && now - stopped.RefusedLoggedMs < 1000)
            return;
        Log(
            "unit "
                + stopped.Unit
                + " is stopped for a flip: "
                + stopped.RefusedUnlogged
                + " requests refused, the latest on grid "
                + grid
                + ": "
                + request
                + (client == 0 ? "" : " of client " + client)
                + ", "
                + outcome
        );
        stopped.RefusedUnlogged = 0;
        stopped.RefusedLoggedMs = now;
    }

    private static long m_deletesRefused;

    /// <summary>Game thread, SE-2996: a client's delete of a grid this node does not act on was dropped.</summary>
    internal static void DeleteRefused(long grid, ulong client)
    {
        Interlocked.Increment(ref m_deletesRefused);
        Log(
            "delete of grid "
                + grid
                + " by client "
                + client
                + " dropped: unit "
                + UnitService.UnitOf(grid)
                + " is not simulated here or is in a flip"
        );
        // The client's cut or delete did nothing: say so, or a cut leaves the grid and a copy in the clipboard.
        long identity = Sandbox.Game.World.MySession.Static?.Players?.TryGetIdentityId(client) ?? 0;
        if (identity != 0)
            Sandbox.Game.MyVisualScriptLogicProvider.ShowNotification(
                "That grid is moving between servers and was not removed. Try again in a moment.",
                5000,
                "Red",
                identity
            );
    }

    /// <summary>Game thread: tells the online players of these units why they are missing (their resume waits for an
    /// asteroid whose base can't be installed): whoever has a body aboard, else the owner of most blocks. Only players on
    /// this node hear it.</summary>
    internal static void WarnWaiting(IEnumerable<long> units)
    {
        foreach (long unit in units)
        {
            if (!FenceWaits.TryGetValue(unit, out var wait) || wait.Final() is not { } copy)
                continue;
            MyObjectBuilder_CubeBlock[] blocks = copy
                .Builders.SelectMany(grid => grid.CubeBlocks)
                .ToArray();
            string name = copy.Builders.MaxBy(grid => grid.CubeBlocks.Count).DisplayName;
            HashSet<long> aboard = blocks
                .OfType<Sandbox.Common.ObjectBuilders.MyObjectBuilder_Cockpit>()
                .Select(seat => seat.Pilot)
                .Concat((copy.Loose ?? []).OfType<MyObjectBuilder_Character>())
                .Select(body => body?.OwningPlayerIdentityId ?? 0)
                .Where(identity => identity != 0)
                .ToHashSet();
            long owner =
                blocks
                    .Where(block => block.Owner != 0)
                    .GroupBy(block => block.Owner)
                    .MaxBy(owned => owned.Count())
                    ?.Key
                ?? 0;
            foreach (long identity in aboard.Append(owner).Where(id => id != 0).Distinct())
                Sandbox.Game.MyVisualScriptLogicProvider.ShowNotification(
                    $"Your ship {name} is safe but can't be loaded yet, because the asteroid next to it failed to load. An admin has to look at it."
                        + (
                            aboard.Contains(identity)
                                ? " Your character is aboard. Don't respawn, or you lose what it carries."
                                : ""
                        ),
                    20000,
                    "Red",
                    identity
                );
        }
    }

    private static long m_seatsRefused;

    /// <summary>Game thread, SE-3032: a client's request to sit down in a ghost was refused.</summary>
    internal static void SeatRefused(long grid, long seat, ulong client)
    {
        Interlocked.Increment(ref m_seatsRefused);
        Log(
            "seat "
                + seat
                + " of ghost grid "
                + grid
                + " refused to client "
                + client
                + ": unit "
                + UnitService.UnitOf(grid)
                + " is simulated by another node"
        );
        long identity = Sandbox.Game.World.MySession.Static?.Players?.TryGetIdentityId(client) ?? 0;
        if (identity != 0)
            Sandbox.Game.MyVisualScriptLogicProvider.ShowNotification(
                "That seat is on another server right now. Try again in a moment.",
                2500,
                "White",
                identity
            );
    }

    /// <summary>Game thread: POST /cluster/unit-flip?unit= - flip the unit to its grant's target as soon as the shadow
    /// holds a state (placement's call; tests and operators make it by hand).</summary>
    internal static object RequestFlip(long unit)
    {
        (long grant, string target) = UnitService.FlipOf(unit);
        if (grant == 0)
            throw new InvalidOperationException("unit " + unit + " has no grant on this node");
        if (!Flips.ContainsKey(unit))
            Flips[unit] = new FlipState
            {
                Unit = unit,
                Grant = grant,
                Target = target,
            };
        return new
        {
            unit,
            grant,
            target,
        };
    }

    /// <summary>The target holds a state of the unit's current <paramref name="grant"/>. A stream outlives a grant that
    /// was given back until the Registry has heard of it (SE-3379).</summary>
    private static bool MayFlip(ShadowStream stream, long grant)
    {
        lock (stream)
            return stream.Grant == grant && stream.Acked != null;
    }

    /// <summary>SE-3377: the target has all it was sent and it is recent, so T can be announced: until then no further state
    /// goes out.</summary>
    private static bool StreamSettled(long unit, long grant)
    {
        if (!Streams.TryGetValue(unit, out ShadowStream stream))
            return false;
        lock (stream)
            return stream.Grant == grant
                && stream.Acked != null
                && stream.Fresh
                && Volatile.Read(ref stream.Sending) == 0;
    }

    /// <summary>A player in a seat of the unit (placement's report). The flip no longer waits for it (SE-2861).</summary>
    private static bool Aboard(long unit) =>
        UnitGrids(unit).Any(grid => grid.GetFatBlocks<MyCockpit>().Any(seat => seat.Pilot != null));

    private static long WallMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>Flip every granted unit once its shadow holds a state: the benches' <c>flip.auto</c>, and placement's
    /// grants (SE-2881, <c>unit.placement</c>), which ask for nothing else.</summary>
    private static bool AutoFlip =>
        ClusterConfig.GetBool("flip.auto") || ClusterConfig.GetBool("unit.placement");

    /// <summary>Game thread, every frame from <see cref="TickShadows"/>.</summary>
    private static void TickFlips(long nowMs)
    {
        Step("soft wall", TickWall);
        Step("push out", () => TickPushes(nowMs));
        Step("put back", () => TickPutBack(nowMs));
        Step("parked units", TickParked);
        Step("offline profiles", () => TickPreparing(nowMs));
        Step("unit places", () => TickPlaces(nowMs));
        Step("unit pass", () => TickLifecycle(nowMs));
        // A unit this node owns but holds no grids of resumes once the node serves: the startup clean-up drops
        // anything materialized before that.
        if (nowMs >= m_nextResumeCheckMs && UnitService.HasUnits && ClusterRuntime.IsServing)
        {
            m_nextResumeCheckMs = nowMs + 1000;
            EachUnit(
                "resume",
                UnitService.Owned(),
                owned => owned.Unit,
                owned =>
                {
                    (long unit, long epoch) = owned;
                    if (Live(unit))
                        Held[unit] = epoch;
                    else if (
                        !Resuming.Contains(unit)
                        && !(Held.TryGetValue(unit, out long held) && held == epoch)
                    )
                        Resume(unit, epoch);
                }
            );
        }
        if (Flips.Count == 0 && !AnyStopped && Shadows.Count == 0 && !AutoFlip)
            return;
        int lead = Math.Max(20, ClusterConfig.GetInt("flip.leadMs"));
        int attempts = Math.Max(1, ClusterConfig.GetInt("flip.attempts"));
        int queryMs = Math.Max(100, ClusterConfig.GetInt("flip.queryMs"));
        int interval = Math.Max(50, ClusterConfig.GetInt("shadow.intervalMs"));
        if (AutoFlip)
            EachUnit(
                "flip request",
                Streams.Values,
                stream => stream.Unit,
                stream =>
                {
                    if (
                        !Flips.ContainsKey(stream.Unit)
                        && MayFlip(stream, UnitService.FlipOf(stream.Unit).Grant)
                    )
                        RequestFlip(stream.Unit);
                }
            );
        long wallMs = WallMs;
        EachUnit(
            "flip",
            Flips.Values.ToArray(),
            flip => flip.Unit,
            flip => TickFlip(flip, nowMs, wallMs, lead, attempts)
        );
        EachUnit(
            "stopped unit",
            StoppedUnits.Values,
            stopped => stopped.Unit,
            stopped => TickStopped(stopped, nowMs, queryMs, interval)
        );
        EachUnit(
            "shadow",
            Shadows.Values,
            shadow => shadow.Unit,
            shadow => AskIfSilent(shadow, nowMs, queryMs)
        );
    }

    private static void TickFlip(FlipState flip, long nowMs, long wallMs, int lead, int attempts)
    {
        (long grant, _) = UnitService.FlipOf(flip.Unit);
        if (grant != flip.Grant || UnitService.StateOf(flip.Unit).Role != UnitNodeState.Sim)
        {
            Flips.Remove(flip.Unit);
            return;
        }
        if (!flip.Announced)
        {
            if (nowMs < flip.NotBeforeMs || !StreamSettled(flip.Unit, flip.Grant))
                return;
            // SE-3484: taken over on its way out it would drift on.
            if (IsSliding(flip.Unit))
                return;
            // SE-3168: a target that has not answered the last one is asked again when it has.
            if (AwaitsAnswer(flip, nowMs))
                return;
            if (flip.Attempt - flip.Holds - flip.Silent >= attempts)
            {
                // Abandon: the owner keeps the unit and gives the grant back.
                Flips.Remove(flip.Unit);
                UnitService.Abandon(flip.Unit);
                Interlocked.Increment(ref m_flipAbandons);
                Log(
                    "flip of unit "
                        + flip.Unit
                        + " to "
                        + flip.Target
                        + " abandoned after "
                        + flip.Attempt
                        + " announcements"
                        + (flip.Holds > 0 ? " (" + flip.Holds + " held for an overlap)" : "")
                        + (flip.Silent > 0 ? " (" + flip.Silent + " not answered in time)" : "")
                        + ": grant "
                        + flip.Grant
                        + " given back"
                );
                return;
            }
            // SE-2939: a unit with a new grid in it, or docked to another unit's grids, waits for the unit pass,
            // which gives the grant back and merges them. A pilot aboard no longer holds the flip (SE-2940).
            if (NeedsRegroup(flip.Unit))
                return;
            // The rock cut near the unit goes first: it is announced once the World Authority has these cuts, and
            // acked once the target has them (HeldAnnouncement).
            flip.Cuts ??= CutsNear(flip.Unit, BoxesOf(flip.Unit));
            string position = flip.Cuts?.Position();
            if (flip.Cuts != null && position == null)
            {
                flip.Attempt++;
                Raise(ref flip.HeldForCuts, flip.Attempt);
                HeldAnnouncement(flip, nowMs);
                return;
            }
            flip.Attempt++;
            flip.Announced = true;
            flip.TWallMs = wallMs + LeadFor(flip, lead);
            Interlocked.Increment(ref m_flipAttempts);
            SendAnnounce(flip, flip.Attempt, flip.TWallMs, position);
        }
        else if (Volatile.Read(ref flip.Held) == flip.Attempt)
            HeldAnnouncement(flip, nowMs);
        else if (wallMs >= flip.TWallMs)
        {
            bool acked = Volatile.Read(ref flip.Acked) == flip.Attempt;
            VoxelCuts.Near cuts = acked ? CutsNear(flip.Unit, BoxesOf(flip.Unit)) : null;
            // The World Authority is slow or silent: the unit would stand still, only to come back. It isn't stopped,
            // and is announced again once these cuts are answered.
            if (
                cuts == VoxelCuts.Near.Unknown
                || cuts?.UnansweredSince is { } since && nowMs - since > SlowAuthorityMs
            )
            {
                Raise(ref flip.HeldForCuts, flip.Attempt);
                flip.Cuts = cuts;
                HeldAnnouncement(flip, nowMs);
                return;
            }
            // An older target acks without a look at the cuts, and would start in uncut rock.
            bool blind = cuts != null && Volatile.Read(ref flip.Looked) != flip.Attempt;
            if (acked && !blind)
            {
                Flips.Remove(flip.Unit);
                StopUnit(flip, nowMs, cuts);
            }
            else
            {
                flip.Announced = false;
                flip.NotBeforeMs = nowMs + lead;
                flip.Cuts = null;
                bool free = !blind && NotAnswered(flip, nowMs);
                Log(
                    "flip of unit "
                        + flip.Unit
                        + ": "
                        + (
                            blind
                                ? flip.Target
                                    + " can't tell whether it has the rock cut near it, attempt "
                                : "no ack for T of attempt "
                        )
                        + flip.Attempt
                        + ", it simulates on"
                        + (free ? " and waits for the target" : "")
                );
            }
        }
    }

    /// <summary>A unit this node stopped for a target that has not taken over for good yet.</summary>
    private static void TickStopped(StoppedUnit stopped, long nowMs, int queryMs, int interval)
    {
        if (Volatile.Read(ref stopped.Started) == 1 && !stopped.Released)
        {
            stopped.Released = true;
            IgcDeliveryService.UnitReleased(stopped.Unit, stopped.Target);
        }
        if (Volatile.Read(ref stopped.Saved) == 0 && !Saving.ContainsKey(stopped.Unit))
        {
            Saving.TryAdd(stopped.Unit, true);
            WriteUnitSave(
                stopped.Unit,
                stopped.Builders,
                stopped.Stamp,
                stopped.WallTicks,
                kept => OnStopSaved(stopped, kept),
                loose: BuildersOf(stopped.Loose),
                pluginStates: stopped.PluginStates
            );
        }
        if (
            Volatile.Read(ref stopped.Started) == 1
            && Volatile.Read(ref stopped.Saved) == 1
            && UnitService.OnStarted(stopped.Unit, stopped.Grant, saved: true)
        )
        {
            DropStopped(stopped.Unit, "the target started and the final state is saved");
            return;
        }
        if (
            Volatile.Read(ref stopped.EndAnswered) == 0
            && Volatile.Read(ref stopped.Sending) == 0
            && nowMs >= stopped.NextEndMs
            && !AwaitsCuts(stopped, nowMs)
        )
        {
            stopped.NextEndMs = nowMs + interval;
            SendEnd(stopped);
        }
        if (
            Volatile.Read(ref stopped.Started) == 0
            && (Volatile.Read(ref stopped.Refused) == 1 || nowMs - stopped.StoppedMs > queryMs)
            && UnitService.SetQuery(stopped.Unit)
            && stopped.Refused == 1
        )
            ClusterRuntime.HastenHeartbeats();
    }

    /// <summary>A shadow whose owner fell silent asks the Registry who owns the unit.</summary>
    private static void AskIfSilent(ShadowUnit shadow, long nowMs, int queryMs)
    {
        long since = Math.Max(shadow.LastStateMs, shadow.AckedTMs);
        if (
            since > 0
            && nowMs - since > queryMs
            && UnitService.StateOf(shadow.Unit).Role == UnitNodeState.Shadow
            && !WorksOn(shadow.Unit)
        )
            UnitService.SetQuery(shadow.Unit);
    }

    /// <summary>A drill's cut lands some frames after the frame that drilled: the cuts are looked for once more this
    /// long after the stop.</summary>
    private const int LateCutsMs = 50;

    /// <summary>A cut near the unit the World Authority has not answered for this long: a healthy one takes some hundred
    /// ms.</summary>
    private const int SlowAuthorityMs = 1000;

    private static long m_cutWaits;
    private static long m_cutTimeouts;
    private static long m_cutWaitMsMax;

    private static BoundingBoxD[] BoxesOf(long unit) =>
        UnitGrids(unit).Select(grid => grid.PositionComp.WorldAABB).ToArray();

    /// <summary>
    /// Game thread: the end marker of this unit waits until the target has applied the rock cut near it since the ack
    /// (<see cref="VoxelJournalService.CutsNear"/>). After <c>voxel.fenceSeconds</c>, and always before
    /// <c>flip.queryMs</c>, it goes all the same: a target that still lacks the cuts refuses to start the unit
    /// (<see cref="ApplyShadow"/>), and the unit comes back as after an overlap. No unit starts because time ran out.
    /// </summary>
    private static bool AwaitsCuts(StoppedUnit stopped, long nowMs)
    {
        if (stopped.Cuts == null)
            return false;
        long waited = nowMs - stopped.StoppedMs;
        // Room for one more end marker before both nodes ask the Registry about a frozen unit.
        int limit = Math.Min(
            ClusterConfig.GetInt("voxel.fenceSeconds") * 1000,
            ClusterConfig.GetInt("flip.queryMs") - 1500
        );
        string there = Volatile.Read(ref stopped.CutsThere);
        if (waited < LateCutsMs)
            return true;
        if (!stopped.CutsClosed)
        {
            stopped.CutsClosed = true;
            stopped.Cuts = CutsNear(stopped.Unit, stopped.CutsAt) ?? stopped.Cuts;
        }
        if (there == null && waited < limit)
        {
            if (
                Volatile.Read(ref stopped.CutsAsking) == 0
                && nowMs >= stopped.NextCutsMs
                && stopped.Cuts.Position() is { } position
            )
            {
                stopped.NextCutsMs = nowMs + 30;
                AskCuts(stopped, position);
            }
            return true;
        }
        stopped.Position = there ?? stopped.Cuts.Position() ?? "?";
        Interlocked.Increment(ref m_cutWaits);
        if (there == null)
            Interlocked.Increment(ref m_cutTimeouts);
        m_cutWaitMsMax = Math.Max(m_cutWaitMsMax, waited);
        Log(
            "voxel_flip_fence unit="
                + stopped.Unit
                + " target="
                + stopped.Target
                + " cuts="
                + stopped.Cuts.Count
                + " waited_ms="
                + waited
                + " met="
                + (there != null)
                + " limit_ms="
                + limit
        );
        stopped.Cuts = null;
        return false;
    }

    private static VoxelCuts.Near CutsNear(long unit, BoundingBoxD[] boxes)
    {
        if (VoxelJournalService.Instance is not { Checking: true } voxels)
            return null;
        try
        {
            return voxels.CutsNear(boxes);
        }
        catch (Exception exception)
        {
            Log("the cuts near unit " + unit + " are not known: " + exception.Message);
            return VoxelCuts.Near.Unknown;
        }
    }

    private static LogGate m_askGate = new(2000);

    /// <summary>Asks the target whether it applied the cuts up to this position.</summary>
    private static void AskCuts(StoppedUnit stopped, string position)
    {
        Interlocked.Exchange(ref stopped.CutsAsking, 1);
        Task.Run(() =>
        {
            try
            {
                if (Volatile.Read(ref UnitFaults.Cut) == 1)
                    throw new HttpRequestException(
                        "test: the link to " + stopped.Target + " is cut"
                    );
                UnitFaults.LinkDelay();
                string control = SpawnDirectorService.ResolveNodeControl(stopped.Target).Control;
                using HttpResponseMessage response = Http.PostAsync(
                        control.TrimEnd('/')
                            + "/cluster/voxel-applied?unit="
                            + stopped.Unit.ToString(CultureInfo.InvariantCulture),
                        new StringContent(position)
                    )
                    .GetAwaiter()
                    .GetResult();
                UnitFaults.LinkDelay();
                response.EnsureSuccessStatusCode();
                if (response.Content.ReadAsStringAsync().GetAwaiter().GetResult() == "true")
                    Volatile.Write(ref stopped.CutsThere, position);
            }
            catch (Exception exception)
            {
                if (m_askGate.Pass(Environment.TickCount64, out int unlogged))
                    Log(
                        "voxel question about unit "
                            + stopped.Unit
                            + " to "
                            + stopped.Target
                            + " failed: "
                            + exception.Message
                            + (unlogged > 0 ? " (" + unlogged + " lines like this not logged)" : "")
                    );
            }
            finally
            {
                Interlocked.Exchange(ref stopped.CutsAsking, 0);
            }
        });
    }

    private static void OnStopSaved(StoppedUnit stopped, bool kept)
    {
        if (!kept)
            return;
        Volatile.Write(ref stopped.Saved, 1);
        Log("final state of unit " + stopped.Unit + " saved (stamp " + stopped.Stamp + ")");
    }

    // ------------------------------------------------------------------ the owner

    /// <summary>What a target that looked at the cuts adds to its ack.</summary>
    private const string LookedField = "\"voxels\":true";

    /// <summary>The query parameter that names the cuts the target has to have, or nothing.</summary>
    private static string PositionQuery(string position) =>
        position == null ? "" : "&voxels=" + Uri.EscapeDataString(position);

    private static void SendAnnounce(FlipState flip, int attempt, long tWallMs, string position)
    {
        if (UnitFaults.Take(ref UnitFaults.DropAnnounce))
        {
            Log("test: announcement " + attempt + " of unit " + flip.Unit + " dropped");
            return;
        }
        long sentMs = Environment.TickCount64;
        Task.Run(() =>
        {
            try
            {
                if (Volatile.Read(ref UnitFaults.Cut) == 1)
                    throw new HttpRequestException("test: the link to " + flip.Target + " is cut");
                UnitFaults.LinkDelay();
                string control = SpawnDirectorService.ResolveNodeControl(flip.Target).Control;
                using HttpResponseMessage response = Http.PostAsync(
                        control.TrimEnd('/')
                            + "/cluster/ghost-announce?source="
                            + Uri.EscapeDataString(NodeId)
                            + "&unit="
                            + flip.Unit.ToString(CultureInfo.InvariantCulture)
                            + "&grant="
                            + flip.Grant.ToString(CultureInfo.InvariantCulture)
                            + "&attempt="
                            + attempt.ToString(CultureInfo.InvariantCulture)
                            + "&t="
                            + tWallMs.ToString(CultureInfo.InvariantCulture)
                            + PositionQuery(position),
                        null
                    )
                    .GetAwaiter()
                    .GetResult();
                UnitFaults.LinkDelay();
                string answer = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                Volatile.Write(ref flip.AnswerMs, (int)(Environment.TickCount64 - sentMs));
                // Only the ack of this T counts (OnAck): a late one for an earlier attempt changes nothing.
                if (response.IsSuccessStatusCode)
                {
                    if (answer.Contains(LookedField, StringComparison.Ordinal))
                        Raise(ref flip.Looked, attempt);
                    if (answer.Contains(TakesLooseField, StringComparison.Ordinal))
                        Raise(ref flip.TakesLoose, attempt);
                    Raise(ref flip.Acked, attempt);
                }
                // SE-3029: "overlap" is an answer for this T too (OnHeld), and so is "voxels".
                else if ((int)response.StatusCode == 409 && Unready(answer))
                {
                    if (answer.Contains("\"voxels\"", StringComparison.Ordinal))
                        Raise(ref flip.HeldForCuts, attempt);
                    if (answer.Contains(GivesWayField, StringComparison.Ordinal))
                        Raise(ref flip.GivesWay, attempt);
                    Raise(ref flip.Held, attempt);
                }
            }
            catch (Exception exception)
            {
                Log(
                    "announcement "
                        + attempt
                        + " of unit "
                        + flip.Unit
                        + " failed: "
                        + exception.Message
                );
            }
            finally
            {
                Raise(ref flip.Ended, attempt);
            }
        });
    }

    /// <summary>The longest lead (ms) for a target whose answers take their time.</summary>
    private const int LongestLeadMs = 2000;

    /// <summary>Game thread, SE-3168: how far ahead T is announced: <c>flip.leadMs</c>, more when the target's last answer
    /// took longer than that allows.</summary>
    private static int LeadFor(FlipState flip, int lead) =>
        ReadyWaitMs == 0 ? lead : Lead(lead, Volatile.Read(ref flip.AnswerMs));

    internal static int Lead(int lead, int answerMs) =>
        Math.Max(lead, Math.Min(LongestLeadMs, answerMs * 3 / 2));

    /// <summary>
    /// Game thread, SE-3168: T is here and the target has not answered. Its game thread stands still, for a build or a save;
    /// a request that failed is something else and counts. The unit simulates on, and for
    /// <c>flip.readyWaitSeconds</c> from the first such T these announcements are not counted among
    /// <c>flip.attempts</c>. The grant used to go back after three of them, and the next one began from the start.
    /// </summary>
    private static bool NotAnswered(FlipState flip, long nowMs)
    {
        if (ReadyWaitMs == 0 || Volatile.Read(ref flip.Ended) >= flip.Attempt)
            return false;
        if (flip.SilentSinceMs == 0)
            flip.SilentSinceMs = nowMs;
        if (nowMs - flip.SilentSinceMs >= ReadyWaitMs)
            return false;
        flip.Silent++;
        return true;
    }

    private static bool AwaitsAnswer(FlipState flip, long nowMs) =>
        flip.Silent > 0
        && Volatile.Read(ref flip.Ended) < flip.Attempt
        && nowMs - flip.SilentSinceMs < ReadyWaitMs;

    /// <summary>The target can't start the unit now: it would be inside a grid there (SE-3029), or in rock that is cut
    /// here and not there yet, or a grid simulated there has blocks of it (SE-3116).</summary>
    private static bool Unready(string answer) =>
        answer.Contains("\"overlap\"", StringComparison.Ordinal)
        || answer.Contains("\"voxels\"", StringComparison.Ordinal)
        || answer.Contains("\"ids\"", StringComparison.Ordinal);

    private static void Raise(ref int field, int attempt)
    {
        while (true)
        {
            int seen = Volatile.Read(ref field);
            if (seen >= attempt || Interlocked.CompareExchange(ref field, attempt, seen) == seen)
                return;
        }
    }

    /// <summary>How soon the owner announces again after the target answered "overlap".</summary>
    private const int HoldRetryMs = 100;

    private static long m_flipHolds;
    private static LogGate m_holdGate = new(2000);

    /// <summary>
    /// Game thread, SE-3029 (the model's OnHeld): the target answered this announcement with "overlap" or "voxels". The unit
    /// simulates on and is announced again at once, so the takeover comes with the first T at which it is clear of
    /// the target's grids. For <c>flip.overlapWaitSeconds</c> from the first such answer these announcements are not
    /// counted among <c>flip.attempts</c>; after that they are, and the grant goes back.
    /// </summary>
    private static void HeldAnnouncement(FlipState flip, long nowMs)
    {
        flip.Announced = false;
        flip.NotBeforeMs = nowMs + HoldRetryMs;
        bool forCuts = Volatile.Read(ref flip.HeldForCuts) == flip.Attempt;
        if (Volatile.Read(ref flip.GivesWay) == flip.Attempt)
            AskPush(flip.Unit);
        // Held for an overlap the next T can be long after: the cuts are looked for again.
        if (!forCuts || flip.Cuts == VoxelCuts.Near.Unknown)
            flip.Cuts = null;
        if (flip.HoldSinceMs == 0)
            flip.HoldSinceMs = nowMs;
        bool free =
            nowMs - flip.HoldSinceMs < ClusterConfig.GetInt("flip.overlapWaitSeconds") * 1000L;
        if (free)
        {
            flip.Holds++;
            Interlocked.Increment(ref m_flipHolds);
        }
        if (m_holdGate.Pass(nowMs, out int unlogged))
            Log(
                "flip of unit "
                    + flip.Unit
                    + ": "
                    + flip.Target
                    + " holds the ack of attempt "
                    + flip.Attempt
                    + (
                        forCuts
                            ? " (the rock cut near the unit is not there yet)"
                            : " (a grid there is in the way or has blocks of the unit)"
                    )
                    + ", it simulates on"
                    + (
                        free
                            ? ", "
                                + flip.Holds
                                + " such answers not counted in "
                                + (nowMs - flip.HoldSinceMs) / 1000
                                + " s"
                            : ", counted: the wait is over"
                    )
                    + (unlogged > 0 ? " (" + unlogged + " lines like this not logged)" : "")
            );
    }

    /// <summary>Game thread: AtT with the ack. The owner takes the final state, closes its grids, and from then on holds
    /// the state until the target started and the state is saved.</summary>
    private static void StopUnit(FlipState flip, long nowMs, VoxelCuts.Near cuts)
    {
        long started = Stopwatch.GetTimestamp();
        try
        {
            StopUnitNow(flip, nowMs, cuts);
        }
        finally
        {
            AddCost(ref m_stopTicks, ref m_stopMaxTicks, started);
        }
    }

    private static void StopUnitNow(FlipState flip, long nowMs, VoxelCuts.Near cuts)
    {
        long started = Stopwatch.GetTimestamp();
        List<CharacterUnits.Rider> pilots;
        try
        {
            pilots = CharacterUnits.Pilots(UnitGrids(flip.Unit));
        }
        catch (Exception exception)
        {
            UnitService.Abandon(flip.Unit);
            Interlocked.Increment(ref m_flipAbandons);
            Log(
                $"flip of unit {flip.Unit} to {flip.Target} abandoned, its pilots can't be read: grant {flip.Grant} given back: {exception}"
            );
            return;
        }
        MyObjectBuilder_CubeGrid[] builders = CaptureUnit(flip.Unit, save: true);
        if (builders.Length == 0 || !UnitService.Stop(flip.Unit, flip.Grant))
            return;
        long stamp = NextStamp();
        Dictionary<long, GridState> baseline = null;
        long baseStamp = 0;
        if (Streams.TryGetValue(flip.Unit, out ShadowStream stream))
            lock (stream)
                // A shadow state still on its way may be newer than the acknowledged one by the time the end marker
                // lands, and a delta on the wrong base costs a round trip: then the final state goes as a snapshot.
                if (stream.Grant == flip.Grant && Volatile.Read(ref stream.Sending) == 0)
                {
                    baseline = stream.Acked;
                    baseStamp = stream.AckedStamp;
                }
        StopShadow(flip.Unit);
        List<MyCubeGrid> grids = UnitGrids(flip.Unit);
        BoundingBoxD[] cutsAt = grids.Select(grid => grid.PositionComp.WorldAABB).ToArray();
        // Nothing cut since the position the target acked: the end marker goes at once.
        string confirmed = flip.Cuts?.Position();
        bool there = cuts?.Within(confirmed) == true;
        string pluginStates = ScriptMemory.Leaving(
            grids,
            PluginHandoverService.Leaving(PluginHandoverService.Grids(grids)) ?? "{}"
        );
        // SE-2861: the bodies aboard go with the final state, and their clients follow once the target started.
        CharacterUnits.AtStop(flip.Unit, flip.Target, flip.Grant, grids, pilots);
        IgcDeliveryService.UnitStopped(flip.Unit, grids);
        LooseState[] loose =
            CarriesLoose && Volatile.Read(ref flip.TakesLoose) == flip.Attempt
                ? TakeLoose(flip.Unit, grids)
                : [];
        List<(MyCubeGrid, int)> kept = Leave(flip.Unit, flip.Target, grids, builders);
        StoppedUnit stopped = new StoppedUnit
        {
            Unit = flip.Unit,
            Grant = flip.Grant,
            Target = flip.Target,
            Builders = builders,
            PluginStates = pluginStates,
            Loose = loose,
            Stamp = stamp,
            WallTicks = DateTime.UtcNow.Ticks,
            StoppedMs = nowMs,
            Baseline = baseline,
            BaseStamp = baseStamp,
            Kept = kept,
            Cuts = there ? null : cuts,
            CutsAt = cutsAt,
            Position = there ? confirmed : null,
        };
        HoldStopped(stopped);
        Interlocked.Increment(ref m_flipStops);
        Log(
            "unit "
                + flip.Unit
                + " stopped at T for "
                + flip.Target
                + " (grant "
                + flip.Grant
                + ", attempt "
                + flip.Attempt
                + ", final stamp "
                + stamp
                + ", "
                + builders.Length
                + " grids, "
                + loose.Length
                + " loose, "
                + (Us(Stopwatch.GetTimestamp() - started) / 1000).ToString("0")
                + " ms)"
        );
        if (Saving.TryAdd(flip.Unit, true))
            WriteUnitSave(
                flip.Unit,
                builders,
                stamp,
                stopped.WallTicks,
                kept => OnStopSaved(stopped, kept),
                loose: BuildersOf(loose),
                pluginStates: stopped.PluginStates
            );
        stopped.NextEndMs = nowMs;
    }

    /// <summary>Game thread, the stop at T: the unit's grids become ghosts, or close with ghost.keepEntity off. The
    /// ghosts with their revisions, null when the grids closed.</summary>
    private static List<(MyCubeGrid, int)> Leave(
        long unit,
        string target,
        List<MyCubeGrid> grids,
        MyObjectBuilder_CubeGrid[] builders
    )
    {
        if (!KeepEntity)
        {
            CloseNow(grids, returns: true);
            return null;
        }
        ToGhosts(unit, target, grids, builders);
        return grids
            .Where(grid => Ghosts.ContainsKey(grid.EntityId))
            .Select(grid => (grid, Ghosts[grid.EntityId].Revision))
            .ToList();
    }

    /// <summary>The final state with the end marker, repeated until the target answers.</summary>
    private static void SendEnd(StoppedUnit stopped)
    {
        if (UnitFaults.Take(ref UnitFaults.DropEnd))
        {
            Log("test: end marker of unit " + stopped.Unit + " dropped");
            return;
        }
        Interlocked.Exchange(ref stopped.Sending, 1);
        Task.Run(() =>
        {
            try
            {
                if (Volatile.Read(ref UnitFaults.Cut) == 1)
                    throw new HttpRequestException(
                        "test: the link to " + stopped.Target + " is cut"
                    );
                Dictionary<long, GridState> grids = stopped.Builders.ToDictionary(
                    grid => grid.EntityId,
                    Encode
                );
                byte[] body = WriteShadow(
                    stopped.Unit,
                    stopped.Grant,
                    stopped.Stamp,
                    stopped.WallTicks,
                    stopped.BaseStamp,
                    grids,
                    stopped.Baseline,
                    end: true,
                    pluginStates: stopped.PluginStates,
                    loose: stopped.Loose
                );
                UnitFaults.LinkDelay();
                string control = SpawnDirectorService.ResolveNodeControl(stopped.Target).Control;
                using HttpResponseMessage response = Http.PostAsync(
                        control.TrimEnd('/')
                            + "/cluster/ghost-shadow?source="
                            + Uri.EscapeDataString(NodeId)
                            + "&unit="
                            + stopped.Unit.ToString(CultureInfo.InvariantCulture)
                            + PositionQuery(stopped.Position)
                            + "&sum="
                            + Sum(grids),
                        new ByteArrayContent(body)
                    )
                    .GetAwaiter()
                    .GetResult();
                UnitFaults.LinkDelay();
                Interlocked.Add(ref m_shadowBytesOut, body.Length);
                string answer = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if (response.IsSuccessStatusCode)
                {
                    using JsonDocument json = JsonDocument.Parse(answer);
                    if (
                        json.RootElement.TryGetProperty("started", out JsonElement started)
                        && started.GetBoolean()
                    )
                        Volatile.Write(ref stopped.Started, 1);
                    Volatile.Write(ref stopped.EndAnswered, 1);
                }
                else if ((int)response.StatusCode == 409)
                {
                    if (answer.Contains("\"base\"", StringComparison.Ordinal))
                    {
                        // The target holds another state: the final state goes as a snapshot, at once.
                        stopped.Baseline = null;
                        stopped.NextEndMs = 0;
                    }
                    else
                    {
                        // Refused: the target promised the Registry not to start, or the unit would start inside a
                        // grid the target simulates (SE-3029) or in rock it lacks the cuts of. Either way it did not
                        // start, which is no reason to wait. The query decides.
                        Volatile.Write(ref stopped.Refused, 1);
                        Volatile.Write(ref stopped.EndAnswered, 1);
                    }
                }
                Log(
                    "end marker of unit "
                        + stopped.Unit
                        + " to "
                        + stopped.Target
                        + ": "
                        + (int)response.StatusCode
                        + " "
                        + answer
                );
            }
            catch (Exception exception)
            {
                Log("end marker of unit " + stopped.Unit + " failed: " + exception.Message);
            }
            finally
            {
                Interlocked.Exchange(ref stopped.Sending, 0);
            }
        });
    }

    private static void DropStopped(long unit, string why)
    {
        if (!TakeStopped(unit, out StoppedUnit stopped))
            return;
        // Not started by the flip's target: the endpoint directory names the node the Registry gave the unit to.
        if (!stopped.Released)
            IgcDeliveryService.UnitReleased(unit, null);
        PluginHandoverService.Left(stopped.Builders.Select(grid => grid.EntityId));
        UnitService.SetUnitGrids(unit, Array.Empty<long>());
        Log("unit " + unit + ": the final state is dropped, " + why);
        // The node shows the unit as the new owner simulates it: SE-2916, with the ghosts its grids became at T.
        string owner = stopped.Target;
        if (KeepEntity && AdoptGhosts(owner, stopped.Builders))
            return;
        bool keepIds = KeepEntity;
        Task.Run(() =>
        {
            try
            {
                Watch(owner, unit, "auto", keepIds);
            }
            catch (Exception exception)
            {
                Log("ghost of unit " + unit + " from " + owner + " failed: " + exception.Message);
            }
        });
    }

    // ------------------------------------------------------------------ the target

    /// <summary>Handler thread: POST /cluster/ghost-announce - OnAnnounce. 200 acks that T; 409 when this node holds no
    /// shadow of that grant or promised not to start at it, or when the unit will be inside a grid simulated here at T
    /// (SE-3029, HoldAnnounce).</summary>
    internal static (int Status, object Answer) OnAnnounce(
        long unit,
        long grant,
        int attempt,
        long tWallMs,
        string position
    )
    {
        if (Volatile.Read(ref UnitFaults.Cut) == 1)
            return (503, new { ack = false, reason = "test: cut" });
        bool givesWay = false;
        string refused = MySandboxGameInvoke(() =>
        {
            if (
                !UnitService.MayAck(unit, grant)
                || !Shadows.TryGetValue(unit, out ShadowUnit shadow)
            )
                return "no shadow of grant " + grant;
            if (Volatile.Read(ref UnitFaults.BlindAnnounce) == 0 && !HoldsCuts(unit, position))
            {
                Interlocked.Increment(ref m_cutHolds);
                return "voxels";
            }
            if (HeldHere(shadow) is { } held)
            {
                Interlocked.Increment(ref m_idHolds);
                if (m_idHoldGate.Pass(Environment.TickCount64, out int more))
                    Log(
                        "unit "
                            + unit
                            + " stays a ghost here, no ack for attempt "
                            + attempt
                            + " of grant "
                            + grant
                            + ": "
                            + held
                            + (more > 0 ? " (" + more + " lines like this not logged)" : "")
                    );
                return "ids";
            }
            if (OverlapAtT(shadow, tWallMs, out string measured) is { } inside)
            {
                Interlocked.Increment(ref m_overlapHolds);
                givesWay = m_arrivingGivesWay == true;
                if (m_arrivingGivesWay == false)
                    AskPush(m_inTheWay);
                // The owner announces again at once (HeldAnnouncement): one line every two seconds says enough.
                if (m_overlapHoldGate.Pass(Environment.TickCount64, out int unlogged))
                    Log(
                        "unit "
                            + unit
                            + " stays a ghost here, no ack for T of attempt "
                            + attempt
                            + " of grant "
                            + grant
                            + ": "
                            + inside
                            + (unlogged > 0 ? " (" + unlogged + " lines like this not logged)" : "")
                    );
                return "overlap";
            }
            if (measured != null)
                LogOverlapPass(
                    "unit " + unit + ": ack for T of attempt " + attempt + " of grant " + grant,
                    measured
                );
            shadow.AckedTMs = Environment.TickCount64 + Math.Max(0, tWallMs - WallMs);
            return null;
        });
        if (refused != null)
            return (
                409,
                new
                {
                    ack = false,
                    reason = refused,
                    givesWay,
                }
            );
        int delay = Volatile.Read(ref UnitFaults.AckDelayMs);
        if (delay > 0)
            Thread.Sleep(delay);
        if (UnitFaults.Take(ref UnitFaults.DropAck))
            return (503, new { ack = false, reason = "test: ack dropped" });
        return (
            200,
            new
            {
                ack = true,
                attempt,
                voxels = true,
                loose = CarriesLoose,
            }
        );
    }

    private static long m_cutHolds;
    private static long m_cutRefusals;

    /// <summary>Target, game thread: this node has the rock cut near the unit up to the position its owner named.</summary>
    internal static bool HoldsCuts(long unit, string position)
    {
        if (position == null)
            return true;
        try
        {
            return VoxelJournalService.Instance?.Holds(
                    position,
                    () =>
                        Shadows.TryGetValue(unit, out ShadowUnit shadow)
                            ? ShadowGrids(shadow).Select(grid => grid.At)
                            : []
                ) == true;
        }
        catch (JsonException)
        {
            // The owner does not know the position either: the World Authority has not answered it.
            return false;
        }
    }

    // ------------------------------------------------------------------ the target: no start inside a grid (SE-3029)

    /// <summary>How late after an announced T the start is assumed to be at most: the owner stops in its first frame
    /// after T, and the target starts in the frame that takes the end marker.</summary>
    private const int StartSlackMs = 32;

    private static long m_overlapHolds;
    private static long m_overlapRefusals;
    private static long m_overlapShapeTests;
    private static LogGate m_overlapHoldGate = new(2000);
    private static LogGate m_overlapPassGate = new(500);

    /// <summary>Game thread: what the guard measured when it let a unit through, at most two lines a second.</summary>
    private static void LogOverlapPass(string decision, string measured)
    {
        if (m_overlapPassGate.Pass(Environment.TickCount64, out int unlogged))
            Log(
                decision
                    + ": "
                    + measured
                    + (unlogged > 0 ? " (" + unlogged + " lines like this not logged)" : "")
            );
    }

    private static UnitOverlap.Body OverlapBody(MyCubeGrid grid, MatrixD world) =>
        new()
        {
            World = world,
            CellSize = grid.GridSize,
            Min = grid.Min,
            Max = grid.Max,
            Count = grid.BlocksCount,
            Blocks = grid.GetBlocks().Select(block => (block.Min, block.Max, FullCube(block))),
            At = cell =>
                grid.GetCubeBlock(cell) is not { } block ? UnitOverlap.Empty
                : FullCube(block) ? UnitOverlap.Cube
                : UnitOverlap.Block,
        };

    /// <summary>An armor cube: the one block whose cell is solid all through.</summary>
    private static bool FullCube(MySlimBlock block) =>
        block.BlockDefinition.CubeDefinition?.CubeTopology
            is MyCubeTopology.Box
                or MyCubeTopology.StandaloneBox;

    /// <summary>SE-3484: the unit the last overlap was found with. Game thread.</summary>
    private static long m_inTheWay;

    /// <summary>SE-3484: which unit of that overlap slides out, null for neither. Game thread.</summary>
    private static bool? m_arrivingGivesWay;

    /// <summary>In the answer of a target that refuses a unit which is to slide out of the grid in the way.</summary>
    private const string GivesWayField = "\"givesWay\":true";

    /// <summary>
    /// Game thread, SE-3029: the first of the arriving grids whose blocks would interpenetrate a grid simulated here, as
    /// text for the log, or null when the unit is clear of them all; <paramref name="measured"/> then says what was
    /// found on the way (null when no grid here is near). Each arriving grid comes with the entity that shows its
    /// blocks (the shadow's) and the pose and velocity it would start with, <paramref name="ahead"/> seconds from now;
    /// the grids here are moved on by their velocity for that time. Only grids whose world box meets the arriving one
    /// are looked at, and of their blocks only those inside the other's cell range (<see cref="UnitOverlap"/>).
    ///
    /// A moving pair is refused for any block in a cell of the other. For a pair at rest relative to each other (under
    /// <c>unit.restSpeedCms</c>: docked, landed, parked, or stopped inside) the cells only name the blocks, and their
    /// shapes decide (<see cref="ShapeOverlap"/>), so rest join and the players' meeting rule keep taking over units
    /// that touch, and a ship stopped inside a station is not taken. With <c>flip.overlapShapes</c> off only a full
    /// armor cube inside a full armor cube counts at rest.
    /// </summary>
    private static string StartOverlap(
        long unit,
        List<(MyCubeGrid Grid, MatrixD World, Vector3 Velocity)> arriving,
        double ahead,
        out string measured
    )
    {
        measured = null;
        float tolerance = ClusterConfig.GetInt("flip.overlapToleranceCm") / 100f;
        float restSpeed = ClusterConfig.GetInt("unit.restSpeedCms") / 100f;
        bool shapes = ClusterConfig.GetBool("flip.overlapShapes");
        int seen = 0;
        string touched = null;
        List<MyEntity> near = new List<MyEntity>();
        foreach ((MyCubeGrid grid, MatrixD world, Vector3 velocity) in arriving)
        {
            BoundingBoxD box = ((BoundingBoxD)grid.PositionComp.LocalAABB).TransformFast(world);
            // The grids here are found where they are now.
            BoundingBoxD reach = box.GetInflated(ahead * MyGridPhysics.ShipMaxLinearVelocity());
            near.Clear();
            MyEntities.GetTopMostEntitiesInBox(ref reach, near);
            UnitOverlap.Body body = null;
            foreach (MyEntity entity in near)
            {
                if (
                    entity is not MyCubeGrid other
                    || other.MarkedForClose
                    || other.Physics is not { Enabled: true } physics
                    || IsGhost(other)
                    || UnitService.UnitOf(other.EntityId) == unit
                )
                    continue;
                MatrixD otherWorld = other.WorldMatrix;
                Vector3 there = Vector3.Zero;
                if (!other.IsStatic)
                {
                    otherWorld.Translation += (Vector3D)physics.LinearVelocity * ahead;
                    there =
                        physics.LinearVelocity
                        + Vector3.Cross(
                            physics.AngularVelocity,
                            (Vector3)(box.Center - physics.CenterOfMassWorld)
                        );
                }
                if (
                    !((BoundingBoxD)other.PositionComp.LocalAABB)
                        .TransformFast(otherWorld)
                        .Intersects(box)
                )
                    continue;
                seen++;
                float speed = (velocity - there).Length();
                bool byShape = shapes && speed < restSpeed;
                body ??= OverlapBody(grid, world);
                UnitOverlap.Body otherBody = OverlapBody(other, otherWorld);
                HashSet<Vector3I> found = byShape ? new HashSet<Vector3I>() : null;
                (int cells, float depth) = UnitOverlap.Test(
                    body,
                    otherBody,
                    tolerance,
                    cubesOnly: !shapes && speed < restSpeed,
                    found
                );
                if (cells == 0)
                    continue;
                m_inTheWay = UnitService.UnitOf(other.EntityId);
                m_arrivingGivesWay = ArrivingGivesWay(
                    arriving.Select(come => come.Grid),
                    m_inTheWay
                );
                string pair =
                    "grid "
                    + grid.EntityId
                    + " at least "
                    + depth.ToString("F2", CultureInfo.InvariantCulture)
                    + " m inside grid "
                    + other.EntityId
                    + " of unit "
                    + UnitService.UnitOf(other.EntityId)
                    + " simulated here by its cells ("
                    + cells
                    + " cells, relative speed "
                    + speed.ToString("F1", CultureInfo.InvariantCulture)
                    + " m/s)";
                if (!byShape)
                    return pair;
                (int deep, int touching, int tested) = (0, 0, 0);
                try
                {
                    // The other grid's body is in the Havok world where it is now: the arriving grid goes beside it
                    // as it would be beside it at T.
                    (deep, touching, tested) = ShapeOverlap(
                        grid,
                        world * MatrixD.Invert(otherWorld) * other.WorldMatrix,
                        other,
                        found,
                        tolerance
                    );
                    Interlocked.Increment(ref m_overlapShapeTests);
                }
                catch (Exception exception)
                {
                    Log(
                        "shape test of grid "
                            + grid.EntityId
                            + " against grid "
                            + other.EntityId
                            + " failed, full cubes decide: "
                            + exception.Message
                    );
                    deep = UnitOverlap.Test(body, otherBody, tolerance, cubesOnly: true).Cells;
                }
                string shape =
                    "at rest, a block's shape is "
                    + (deep > 0 ? "deeper" : "no deeper")
                    + " than "
                    + tolerance.ToString("F2", CultureInfo.InvariantCulture)
                    + " m in it ("
                    + tested
                    + " blocks share cells, "
                    + touching
                    + " touch)";
                if (deep > 0)
                    return pair + "; " + shape;
                touched ??= pair + "; " + shape;
            }
        }
        measured =
            touched
            ?? (seen > 0 ? "clear of the " + seen + " grids simulated here that it meets" : null);
        return null;
    }

    /// <summary>Game thread, the announcement: <see cref="StartOverlap"/> for where the shadow's grids will be at T by
    /// their movement records, and one and two frames later.</summary>
    private static string OverlapAtT(ShadowUnit shadow, long tWallMs, out string measured)
    {
        measured = null;
        if (
            !ClusterConfig.GetBool("flip.overlapGuard")
            || Volatile.Read(ref UnitFaults.BlindAnnounce) == 1
        )
            return null;
        List<(MyCubeGrid, MatrixD, Vector3 Velocity)> arriving = new();
        for (int late = 0; late <= StartSlackMs; late += 16)
        {
            long ticks = DateTime.UnixEpoch.Ticks + (tWallMs + late) * TimeSpan.TicksPerMillisecond;
            arriving.Clear();
            foreach (long id in shadow.Grids.Keys)
            {
                if (
                    !Ghosts.TryGetValue(id, out Ghost ghost)
                    || ghost.Entity is not { MarkedForClose: false } entity
                )
                    continue;
                Vector3 velocity = Vector3.Zero;
                MatrixD world = ghost.HasPose
                    ? ghost.Pose.Predict(
                        (ticks - ghost.Pose.WallTicks) / (double)TimeSpan.TicksPerSecond,
                        ghost.MaxSpeed,
                        out velocity,
                        out _
                    )
                    : entity.WorldMatrix;
                arriving.Add((entity, world, velocity));
            }
            double ahead = (ticks - DateTime.UtcNow.Ticks) / (double)TimeSpan.TicksPerSecond;
            if (
                StartOverlap(shadow.Unit, arriving, Math.Max(0, ahead), out string found) is
                { } inside
            )
                return inside;
            measured ??= found;
            // A unit that does not move is at the same place a frame later.
            if (arriving.All(grid => grid.Velocity.LengthSquared() < 1e-6f))
                break;
        }
        return null;
    }

    /// <summary>Game thread, the end marker: <see cref="StartOverlap"/> for the pose and velocity of the final state
    /// the shadow just took.</summary>
    private static string OverlapAtEnd(ShadowUnit shadow)
    {
        if (!ClusterConfig.GetBool("flip.overlapGuard"))
            return null;
        List<(MyCubeGrid, MatrixD, Vector3)> arriving = new();
        foreach ((long id, GridState state) in shadow.Grids)
            if (
                Ghosts.TryGetValue(id, out Ghost ghost)
                && ghost.Entity is { MarkedForClose: false } entity
                && ReadHeader(state.Header) is { PositionAndOrientation: { } at } header
            )
                arriving.Add((entity, at.GetMatrix(), header.LinearVelocity));
        string inside = StartOverlap(shadow.Unit, arriving, 0, out string measured);
        if (inside == null && measured != null)
            LogOverlapPass("unit " + shadow.Unit + " starts at the end marker", measured);
        return inside;
    }

    /// <summary>Game thread: OnEnd started this node: the shadow's grids become the simulated unit.</summary>
    private static void StartFromShadow(ShadowUnit shadow, HashSet<long> steady, ShadowAhead ahead)
    {
        long started = Stopwatch.GetTimestamp();
        MyObjectBuilder_CubeGrid[] builders = shadow
            .Grids.Values.Select(state => ahead?.Take(state) ?? Assemble(state))
            .ToArray();
        shadow.DecodeMs = Us(Stopwatch.GetTimestamp() - started) / 1000;
        ScriptMemory.Arrived(shadow.PluginStates, builders);
        if (!StartOverFrames(shadow, builders, () => StartUnit(shadow, builders, steady)))
            StartUnit(shadow, builders, steady);
        IgcDeliveryService.UnitArriving(
            shadow.Unit,
            builders
                .SelectMany(grid => grid.CubeBlocks)
                .OfType<Sandbox.Common.ObjectBuilders.MyObjectBuilder_MyProgrammableBlock>()
                .Select(block => block.EntityId)
        );
        Interlocked.Increment(ref m_flipStarts);
    }

    /// <summary>Game thread, the frame in which the unit of a flip starts here.</summary>
    private static void StartUnit(
        ShadowUnit shadow,
        MyObjectBuilder_CubeGrid[] builders,
        HashSet<long> steady
    )
    {
        // SE-2916: the shadow's entities become the simulated grids where they can.
        if (!StartInPlace(shadow, builders, steady))
            Materialize(
                shadow.Unit,
                builders,
                shadow.Stamp,
                "its shadow at the end marker",
                steady
            );
        AwaitPilots(builders);
        BuildLoose(shadow.Unit, shadow.Loose, shadow.WallTicks);
        PluginHandoverService.Arrived(builders.Select(grid => grid.EntityId), shadow.PluginStates);
    }

    // ------------------------------------------------------------------ both: the grids follow the role

    /// <summary>
    /// Game thread, after every heartbeat answer: a node the Registry names owner simulates the unit, resumed from the
    /// newest copy it can reach (decision 3); a node that lost it closes what it simulates and drops its stopped copy.
    /// </summary>
    internal static void ReconcileUnit(long unit, string role, long epoch)
    {
        if (role != UnitNodeState.Shadow)
            DowngradeUnit(unit);
        bool live = Live(unit);
        if (role == UnitNodeState.Sim)
        {
            if (live)
            {
                long[] grids = UnitGrids(unit).Select(grid => grid.EntityId).ToArray();
                NoteLost(unit, grids);
                UnitService.SetUnitGrids(unit, grids);
                return;
            }
            // SE-2939 (UnitLifecycle's HeldGuard): a unit this node already held at this epoch lost its grids here
            // (deleted, ground down, or its root grid closed): the unit pass ends or re-roots it. A resume would bring
            // the closed grids back from the auto-save.
            if (Resuming.Contains(unit) || !ClusterRuntime.IsServing || HeldAt(unit, epoch))
                return;
            Resume(unit, epoch);
            return;
        }
        if (!UnitNodeState.ClosesGrids(role))
            return;
        if (StoppedUnits.ContainsKey(unit))
            DropStopped(unit, "another node owns it");
        DropParked(unit, "the Registry took it offline or another node owns it");
        // SE-2965: a root grid counted in another unit was merged into it and stays. A reconcile queued before the
        // merge runs after it and finds no state of the ended unit, and a node that owned the unit before a flip
        // keeps its ghost state when the grid comes back inside the other unit.
        if (live && UnitNodeState.ClosesGrids(role, unit, UnitService.UnitOf(unit)))
        {
            Log("unit " + unit + " is owned elsewhere: its grids here close");
            CloseWithPilots(UnitGrids(unit), returns: true);
            UnitService.SetUnitGrids(unit, Array.Empty<long>());
        }
    }

    /// <summary>The unit's grid is simulated here (a real entity, not a ghost or shadow).</summary>
    private static bool Live(long unit) =>
        MyEntities.GetEntityById(unit) is MyCubeGrid grid && !grid.MarkedForClose && !IsGhost(grid);

    /// <summary>Game thread: this node owns the unit, but its grids are still to be built here: the save is being read,
    /// the unit waits for voxel edits or for its turn in <see cref="Builds"/>.</summary>
    internal static bool AwaitsGrids(long unit)
    {
        (string role, long epoch) = UnitService.StateOf(unit);
        return role == UnitNodeState.Sim && !Live(unit) && !HeldAt(unit, epoch);
    }

    /// <summary>Game thread: resume from the newest of the stopped copy, the shadow and the Registry's auto-save.</summary>
    private static void Resume(long unit, long epoch)
    {
        // SE-3102 (UnitLifecycle's OutUnits): the Registry made this unit in a regroup whose answer is still out, and
        // the heartbeat named its owner first. Its grids are here, or closed since.
        if (Regrouping.ContainsKey(unit))
            return;
        long ownStamp = StoppedUnits.TryGetValue(unit, out StoppedUnit stopped) ? stopped.Stamp : 0;
        long parkedStamp = ParkedStamp(unit);
        long shadowStamp = Shadows.TryGetValue(unit, out ShadowUnit shadow) ? shadow.Stamp : 0;
        Resuming.Add(unit);
        Task.Run(async () =>
        {
            (
                MyObjectBuilder_CubeGrid[] Builders,
                long Stamp,
                byte[] Profiles,
                VRage.ObjectBuilders.MyObjectBuilder_EntityBase[] Loose,
                string PluginStates,
                long WallTicks
            ) saved = (null, 0, null, null, null, 0);
            object wake = null;
            // SE-3335: the grids of a large unit that were made over the frames before the one that adds them.
            Dictionary<long, SlicedBuild> ahead = new();
            bool sliced = false;
            string credited = "";
            try
            {
                // A unit whose flip came back has its final state here and needs no second try.
                saved = await ReadUnitSave(
                    unit,
                    epoch,
                    ownCopy: Math.Max(ownStamp, parkedStamp) > 0
                );
                // SE-2880: an offline unit's save carries its profiles: the offline interval is credited before the
                // grids are built, once (a later auto-save carries none).
                if (
                    saved.Profiles != null
                    && saved.Stamp > Math.Max(Math.Max(ownStamp, parkedStamp), shadowStamp)
                )
                {
                    wake = OfflineCompensation.BeginWake([saved.Profiles]);
                    while (wake != null && !OfflineCompensation.WakeReady(wake))
                        await Task.Delay(50);
                }
            }
            catch (Exception exception)
            {
                Log("auto-save of unit " + unit + " unreadable: " + exception.Message);
            }
            // SE-2939: a unit waits for the voxel edits around the copy it is built from, whatever copy that is. Built
            // before them, its grids sat inside the old voxels (planet rescues, SE-2935).
            try
            {
                bool fromSave =
                    saved.Stamp > Math.Max(Math.Max(ownStamp, parkedStamp), shadowStamp);
                Post(() => FenceWaits[unit] = (epoch, Newest));
                bool Wanted() =>
                    UnitService.StateOf(unit) == (UnitNodeState.Sim, epoch)
                    && !Live(unit)
                    && !HeldAt(unit, epoch);
                await AwaitIdentities(unit, Wanted);
                await AwaitVoxelFence(
                    unit,
                    () =>
                        fromSave ? BoundsOf(saved.Builders, saved.Loose)
                        : parkedStamp >= Math.Max(ownStamp, shadowStamp)
                        && ParkedUnits.TryGetValue(unit, out ParkedUnit parked)
                            ? BoundsOf(parked.Builders, parked.Loose)
                        : ownStamp >= shadowStamp
                        && StoppedUnits.TryGetValue(unit, out StoppedUnit own)
                            ? own.Builders.Select(BoundsOf).ToArray()
                        : Shadows.TryGetValue(unit, out ShadowUnit held) ? ShadowGrids(held)
                        : [],
                    own: !fromSave && Math.Max(ownStamp, parkedStamp) >= shadowStamp,
                    make: fromSave || parkedStamp >= ownStamp || shadowStamp > ownStamp,
                    wanted: Wanted
                );
            }
            catch (Exception exception)
            {
                Log("voxel fence of unit " + unit + " failed: " + exception);
            }
            finally
            {
                Post(() => FenceWaits.Remove(unit));
            }
            // SE-2942 test fault: the load is held here, between the credit and the build.
            if (Volatile.Read(ref UnitFaults.ResumeHoldMs) is > 0 and int hold)
                await Task.Delay(hold);
            // SE-3016: the build waits its turn in Builds, a frame builds only unit.buildBudgetMs of them. The unit
            // stays in Resuming until then, which is what tells the rest of the node that it has no grids yet. The
            // queue builds static and bigger units first, the Gateway's rule for supports (UnitRestPlacement.Neighbors,
            // SE-2943), so a pad is built before the ship resting on it. It goes by the save, or by the stopped or
            // parked copy when there is no save; a unit with only a shadow counts as small and not static.
            Post(() =>
            {
                MyObjectBuilder_CubeGrid[] known =
                    saved.Builders
                    ?? (StoppedUnits.TryGetValue(unit, out StoppedUnit own) ? own.Builders : null)
                    ?? (
                        ParkedUnits.TryGetValue(unit, out ParkedUnit parked)
                            ? parked.Builders
                            : null
                    )
                    ?? [];
                Builds.Add(
                    unit,
                    known.Sum(grid => grid.CubeBlocks.Count),
                    known.Any(grid => grid.IsStatic),
                    Build
                );
            });
            void Build()
            {
                try
                {
                    BuildResumed();
                }
                catch (Exception exception)
                {
                    Log("build of unit " + unit + " failed: " + exception);
                }
                finally
                {
                    // What the unit didn't take.
                    foreach (SlicedBuild unused in ahead.Values)
                        unused.Close();
                    ahead.Clear();
                    // Nor held grids, unless their builds have only been started.
                    if (!Resuming.Contains(unit))
                        DropHeld(saved.Builders ?? []);
                }
            }
            // Game thread: the copy the unit will be built from, as its final state.
            FinalSave Newest()
            {
                var final = new FinalSave { Epoch = epoch, Wall = DateTime.UtcNow.Ticks };
                SeenStamp(saved.Stamp);
                if (saved.Stamp > Math.Max(Math.Max(ownStamp, parkedStamp), shadowStamp))
                    (final.Builders, final.Loose, final.PluginStates, final.Profiles, final.Wall) =
                        (
                            saved.Builders,
                            saved.Loose,
                            saved.PluginStates,
                            saved.Profiles,
                            saved.WallTicks
                        );
                else if (
                    parkedStamp >= Math.Max(ownStamp, shadowStamp)
                    && ParkedUnits.TryGetValue(unit, out ParkedUnit parked)
                )
                    (final.Builders, final.Loose, final.PluginStates, final.Wall) = (
                        parked.Builders,
                        parked.Loose,
                        parked.PluginStates,
                        parked.WallTicks
                    );
                else if (
                    ownStamp >= shadowStamp
                    && StoppedUnits.TryGetValue(unit, out StoppedUnit own)
                )
                    (final.Builders, final.Loose, final.PluginStates, final.Wall) = (
                        own.Builders,
                        BuildersOf(own.Loose),
                        own.PluginStates,
                        own.WallTicks
                    );
                else if (Shadows.TryGetValue(unit, out ShadowUnit held))
                    (final.Builders, final.Loose, final.PluginStates, final.Wall) = (
                        held.Grids.Values.Select(Assemble).ToArray(),
                        BuildersOf(held.Loose),
                        held.PluginStates,
                        held.WallTicks
                    );
                return final.Builders is { Length: > 0 } ? final : null;
            }
            void BuildResumed()
            {
                Resuming.Remove(unit);
                if (
                    UnitService.StateOf(unit) != (UnitNodeState.Sim, epoch)
                    || Live(unit)
                    // Its final state was saved while it waited: the node is closing.
                    || HeldAt(unit, epoch)
                    || WaitsForIds(unit, Newest()?.Builders)
                )
                    return;
                string from;
                MyObjectBuilder_CubeGrid[] builders;
                long stamp;
                VRage.ObjectBuilders.MyObjectBuilder_EntityBase[] loose = null;
                LooseState[] carried = null;
                bool resumedParked = false;
                string pluginStates = null;
                bool copy = true;
                // SE-1923: when the state of the copy was taken. After a crash any copy can be older than a courier's grant.
                long savedTicks = 0;
                long parkedTicks = ParkedUnits.TryGetValue(unit, out ParkedUnit kept)
                    ? kept.WallTicks
                    : 0;
                if (saved.Stamp > Math.Max(Math.Max(ownStamp, parkedStamp), shadowStamp))
                {
                    (from, builders, stamp) = ("the auto-save", saved.Builders, saved.Stamp);
                    loose = saved.Loose;
                    savedTicks = saved.WallTicks;
                    pluginStates = saved.PluginStates;
                    if (wake != null)
                        try
                        {
                            Dictionary<
                                long,
                                VRage.ObjectBuilders.MyObjectBuilder_EntityBase
                            > entities = builders.ToDictionary(
                                grid => grid.EntityId,
                                grid => (VRage.ObjectBuilders.MyObjectBuilder_EntityBase)grid
                            );
                            int groups = OfflineCompensation.Apply(
                                entities,
                                [(saved.Profiles, entities.Keys.ToHashSet())],
                                wake
                            );
                            builders = builders
                                .Select(grid => (MyObjectBuilder_CubeGrid)entities[grid.EntityId])
                                .ToArray();
                            // SE-3156: a skipped group was logged as credited, too.
                            credited =
                                groups > 0
                                    ? $" (offline interval credited, {groups} groups)"
                                    : " (no offline credit)";
                            if (groups > 0)
                                Interlocked.Increment(ref m_unitCredits);
                        }
                        catch (Exception exception)
                        {
                            Log("offline credit of unit " + unit + " failed: " + exception.Message);
                        }
                    wake = null;
                    from += credited;
                    if (!sliced)
                    {
                        sliced = true;
                        // Held grids have empty seats, and who still sits here is looked up at the start.
                        if (LifecycleOn)
                            builders = CleanResume(unit, builders, pilots: !StartsOverFrames);
                        saved.Builders = builders;
                        // The unit still counts as resuming until its grids are in the world.
                        if (
                            BuildAhead(
                                unit,
                                epoch,
                                builders,
                                made =>
                                {
                                    ahead = made;
                                    Build();
                                }
                            )
                        )
                        {
                            Resuming.Add(unit);
                            return;
                        }
                    }
                }
                else if (
                    parkedStamp >= Math.Max(ownStamp, shadowStamp)
                    && TakeParked(unit, out var parkedLoose) is { } parkedBuilders
                )
                {
                    (from, builders, stamp) = ("its parked state", parkedBuilders, parkedStamp);
                    savedTicks = parkedTicks;
                    loose = parkedLoose;
                    pluginStates = kept?.PluginStates;
                    resumedParked = true;
                }
                else if (
                    ownStamp >= shadowStamp
                    && StoppedUnits.TryGetValue(unit, out StoppedUnit own)
                )
                {
                    (from, builders, stamp) = ("its final state", own.Builders, own.Stamp);
                    carried = own.Loose;
                    savedTicks = own.WallTicks;
                }
                else if (Shadows.TryGetValue(unit, out ShadowUnit held))
                {
                    (from, builders, stamp) = (
                        "its shadow",
                        held.Grids.Values.Select(Assemble).ToArray(),
                        held.Stamp
                    );
                    pluginStates = held.PluginStates;
                    carried = held.Loose;
                    savedTicks = held.WallTicks;
                    copy = false;
                }
                else
                {
                    // Logged once: the retry in TickFlips skips a unit held at this epoch.
                    Held[unit] = epoch;
                    NoCopies[unit] = epoch;
                    Log(
                        "unit " + unit + ": owner at epoch " + epoch + " but no copy of it anywhere"
                    );
                    return;
                }
                // The flip is given back: what waited for the unit's programmable blocks is delivered here.
                if (TakeStopped(unit, out StoppedUnit returning))
                    IgcDeliveryService.UnitReleased(unit, null);
                ScriptMemory.Arrived(returning?.PluginStates ?? pluginStates, builders);
                // SE-3029: a unit the target refused to start goes on in the entity the stop kept, pilot and all.
                if (
                    returning == null
                    || !ReferenceEquals(builders, returning.Builders)
                    || !ResumeInPlace(returning)
                )
                {
                    // SE-2939: the clean-ups of a partition recovery, for a copy that may be older than the node's
                    // world.
                    var seated = SeatedIn(builders);
                    if (copy && LifecycleOn)
                        builders = CleanResume(unit, builders);
                    Materialize(unit, builders, stamp, from, ahead: ahead);
                    SeatAgain(unit, seated);
                }
                foreach (var pilot in Pilots(builders))
                    ContractLedger.CharacterBuilt(pilot, savedTicks);
                if (LifecycleOn)
                {
                    BuildLoose(unit, loose, savedTicks);
                    BuildLoose(unit, carried, savedTicks);
                }
                if (returning != null)
                    PluginHandoverService.Stayed(returning.Builders.Select(grid => grid.EntityId));
                else if (resumedParked)
                    PluginHandoverService.Stayed(builders.Select(grid => grid.EntityId));
                else if (pluginStates != null)
                    PluginHandoverService.Arrived(
                        builders.Select(grid => grid.EntityId),
                        pluginStates
                    );
                Interlocked.Increment(ref m_unitResumes);
            }
        });
    }

    /// <summary>Game thread: where a shadow's grids are. A ghost has its bounds at hand; only a grid without one is
    /// assembled for them.</summary>
    private static (BoundingSphereD At, bool Static)[] ShadowGrids(ShadowUnit shadow) =>
        shadow
            .Grids.Select(grid =>
                Ghosts.TryGetValue(grid.Key, out Ghost ghost)
                && ghost.Entity is { MarkedForClose: false } entity
                    ? (entity.PositionComp.WorldVolume, entity.IsStatic)
                    : BoundsOf(Assemble(grid.Value))
            )
            .ToArray();

    /// <summary>SE-3016: the resumed units read and not built yet.</summary>
    private static readonly UnitBuildQueue Builds = new();
    private static long m_buildsLoggedMs;
    private static int m_buildsDeferred;
    private static int m_buildFrames;
    private static long m_buildsSinceMs;

    /// <summary>Game thread, every frame from <see cref="TickShadows"/>: builds resumed units for
    /// <c>unit.buildBudgetMs</c>, at least one, and leaves the rest to the next frames.</summary>
    private static void TickBuilds(long nowMs)
    {
        if (Builds.Count == 0 || Builds.Held)
            return;
        int budget = ClusterConfig.GetInt("unit.buildBudgetMs");
        int built = Builds.RunFrame(budget).Count;
        int left = Builds.Count;
        if (left == 0)
        {
            if (m_buildFrames > 0)
                Log(
                    "unit builds: the "
                        + (m_buildsDeferred + built)
                        + " units that waited are built, over "
                        + (m_buildFrames + 1)
                        + " frames and "
                        + (Environment.TickCount64 - m_buildsSinceMs)
                        + " ms"
                );
            m_buildFrames = m_buildsDeferred = 0;
            return;
        }
        if (m_buildFrames++ == 0)
            m_buildsSinceMs = nowMs;
        m_buildsDeferred += built;
        if (nowMs - m_buildsLoggedMs < 5000)
            return;
        m_buildsLoggedMs = nowMs;
        Log(
            "unit builds: "
                + left
                + " units ("
                + Builds.Blocks
                + " blocks) wait for the next frames, "
                + built
                + " built in this one (unit.buildBudgetMs "
                + budget
                + ")"
        );
    }

    /// <summary>
    /// SE-2961: vanilla trash removed a rotor base 1.34 s after a partition recovery added it, before its rotor link
    /// formed again. A unit's own grids are added in one frame and their links hold before the next trash pass
    /// (flip_scenario.py trash-arrival), but a grid that just started still reads as a lone grid while a partner it
    /// links to is not here yet. Every start of a unit here (a flip, a resume from a save or a parked state, a refused
    /// unload) gets the arrival grace a partition import had, <c>unit.arrivalGraceSeconds</c>.
    /// </summary>
    private static void ProtectStart(
        IEnumerable<VRage.ObjectBuilders.MyObjectBuilder_EntityBase> builders
    )
    {
        MySessionComponentTrashPatch.ProtectArrivals(
            builders.Select(builder => builder.EntityId),
            ClusterConfig.GetInt("unit.arrivalGraceSeconds")
        );
        // SE-3185: the node before it keeps its grids as ghosts, and they are as they were at the stop.
        foreach (MyObjectBuilder_CubeGrid grid in builders.OfType<MyObjectBuilder_CubeGrid>())
            Await(grid.EntityId);
    }

    // A node that takes over a dead node's units resumes hundreds at once. Each read blocks its thread until the Registry
    // answers. On pool threads they left none to handle an answer, the heartbeat's included, and the Registry declared
    // this node dead too. So they run on threads of their own, a limited number at a time.
    private const int ParallelSaveReads = 16;
    private const int SaveReadAttempts = 30;
    private static readonly SemaphoreSlim SaveReads = new(ParallelSaveReads);

    /// <summary>For the units whose flip came back: they stand frozen here and don't wait behind a takeover.</summary>
    private static readonly SemaphoreSlim OwnCopyReads = new(4);

    /// <summary><see cref="FetchUnitSave"/> for a resume: a few at a time, and again when the Registry doesn't answer. A
    /// read that failed is no missing save: the unit would stay unbuilt here, or start from an older copy.</summary>
    private static async Task<(
        MyObjectBuilder_CubeGrid[] Builders,
        long Stamp,
        byte[] Profiles,
        VRage.ObjectBuilders.MyObjectBuilder_EntityBase[] Loose,
        string PluginStates,
        long WallTicks
    )> ReadUnitSave(long unit, long epoch, bool ownCopy)
    {
        SemaphoreSlim slots = ownCopy ? OwnCopyReads : SaveReads;
        int attempts = ownCopy ? 1 : SaveReadAttempts;
        for (int attempt = 1; ; attempt++)
        {
            await slots.WaitAsync();
            try
            {
                return await OnOwnThread(() => FetchUnitSave(unit));
            }
            catch (Exception exception)
                when (exception is HttpRequestException or TaskCanceledException
                    // No answer at all says nothing about the save, so only a refusal counts.
                    && (
                        exception is HttpRequestException { StatusCode: not null }
                            ? attempt < attempts
                            : !ownCopy
                    )
                    && Volatile.Read(ref m_finalPass) == 0
                    && UnitService.StateOf(unit) == (UnitNodeState.Sim, epoch)
                )
            {
                if (attempt == 1)
                    Log("auto-save of unit " + unit + " read again: " + exception.Message);
            }
            finally
            {
                slots.Release();
            }
            await Task.Delay(1000);
        }
    }

    /// <summary>The Registry's auto-save of the unit; (null, 0) when it has none. WallTicks: when its state was taken, in
    /// UTC. The stamp only orders the saves: a node that closes saves an older copy again with a new one.</summary>
    internal static (
        MyObjectBuilder_CubeGrid[] Builders,
        long Stamp,
        byte[] Profiles,
        VRage.ObjectBuilders.MyObjectBuilder_EntityBase[] Loose,
        string PluginStates,
        long WallTicks
    ) FetchUnitSave(long unit)
    {
        // SE-2942: the current save from this host's copy, when it holds one.
        if (UnitCopies.LocalSave(unit) is { } local)
        {
            var saved = PartitionSaveFile
                .DeserializeEntities(Unzip(local.Body), local.Grids, out string localPlugins)
                .ToArray();
            return (
                saved.OfType<MyObjectBuilder_CubeGrid>().ToArray(),
                local.Stamp,
                local.Profiles,
                saved.Where(entity => entity is not MyObjectBuilder_CubeGrid).ToArray(),
                localPlugins,
                local.WallTicks
            );
        }
        string gateway = Environment
            .GetEnvironmentVariable("CLUSTER_GATEWAY_REGISTRY")
            ?.TrimEnd('/');
        using HttpResponseMessage response = ClusterRuntime
            .RegistryClient.GetAsync(
                gateway + "/registry/units/save?unit=" + unit.ToString(CultureInfo.InvariantCulture)
            )
            .GetAwaiter()
            .GetResult();
        if ((int)response.StatusCode == 404)
            return (null, 0, null, null, null, 0);
        response.EnsureSuccessStatusCode();
        byte[] body = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
        long stamp = long.Parse(
            response.Headers.GetValues("X-Unit-Stamp").First(),
            CultureInfo.InvariantCulture
        );
        byte[] profiles = null;
        if (
            response.Headers.TryGetValues("X-Unit-Profiles", out IEnumerable<string> lengths)
            && int.Parse(lengths.First(), CultureInfo.InvariantCulture) is > 0 and var length
        )
        {
            profiles = body.Skip(body.Length - length).ToArray();
            body = body.Take(body.Length - length).ToArray();
        }
        // Every grid of the unit: a physical group saves as several (X-Unit-Grids), and reading one dropped the rest.
        int grids = response.Headers.TryGetValues("X-Unit-Grids", out IEnumerable<string> counts)
            ? int.Parse(counts.First(), CultureInfo.InvariantCulture)
            : 1;
        var entities = PartitionSaveFile
            .DeserializeEntities(Unzip(body), grids, out string plugins)
            .ToArray();
        MyObjectBuilder_CubeGrid[] builders = entities.OfType<MyObjectBuilder_CubeGrid>().ToArray();
        // SE-2939: the loose entities the unit adopted follow its grids.
        var loose = entities.Where(entity => entity is not MyObjectBuilder_CubeGrid).ToArray();
        // Without it the unit still loads; only a courier's package older than the save would not come back.
        long wall = response.Headers.TryGetValues("X-Unit-Wall", out var walls)
            ? long.Parse(walls.First(), CultureInfo.InvariantCulture)
            : 0;
        return (builders, stamp, profiles, loose, plugins, wall);
    }

    /// <summary>Game thread: the unit's grids become simulated entities on this node, with the ids they had, in place
    /// of any ghost or shadow of them.</summary>
    private static void Materialize(
        long unit,
        MyObjectBuilder_CubeGrid[] builders,
        long stamp,
        string from,
        HashSet<long> steady = null,
        Dictionary<long, SlicedBuild> ahead = null
    )
    {
        long started = Stopwatch.GetTimestamp();
        // SE-1976 on units: the seated bodies keep the helmet their builder carries.
        CharacterRegistryService.NoteHandedOver(Pilots(builders));
        try
        {
            MaterializeNow(unit, builders, stamp, from, steady, ahead);
        }
        finally
        {
            AddCost(ref m_startTicks, ref m_startMaxTicks, started);
        }
    }

    private static IEnumerable<MyObjectBuilder_Character> Pilots(
        MyObjectBuilder_CubeGrid[] builders
    ) =>
        (builders ?? [])
            .SelectMany(grid => grid.CubeBlocks)
            .OfType<Sandbox.Common.ObjectBuilders.MyObjectBuilder_Cockpit>()
            .Select(seat => seat.Pilot)
            .Where(pilot => pilot != null);

    // Game-thread time of the stops at T (capture and save) and of the starts (materialize), for the benches.
    private static long m_stopTicks;
    private static long m_stopMaxTicks;
    private static long m_startTicks;
    private static long m_startMaxTicks;

    private static void AddCost(ref long total, ref long max, long started)
    {
        long ticks = Stopwatch.GetTimestamp() - started;
        Interlocked.Add(ref total, ticks);
        long seen;
        while (ticks > (seen = Interlocked.Read(ref max)))
            if (Interlocked.CompareExchange(ref max, ticks, seen) == seen)
                break;
    }

    private static double Us(long ticks) => ticks * 1e6 / Stopwatch.Frequency;

    private static void MaterializeNow(
        long unit,
        MyObjectBuilder_CubeGrid[] builders,
        long stamp,
        string from,
        HashSet<long> steady,
        Dictionary<long, SlicedBuild> ahead
    )
    {
        if (StartHeld(unit, builders, stamp, from, steady))
            return;
        CloseShadows(unit, builders);
        Shadows.Remove(unit);
        List<MyEntity> created = Create(unit, builders, ahead);
        List<MyCubeGrid> neighbors = SleepingNeighbors(created);
        ProtectStart(builders);
        AddBuilt(created);
        // SE-2432, SE-2572: every grid of the unit is in the world now: a gear that came locked is locked again before
        // vanilla's own retry, which unlocks it for good when the ground under it has no physics yet.
        RelockGears(unit, created);
        KeepAsleep(unit, builders, created, neighbors, steady);
        UnitService.SetUnitGrids(unit, builders.Select(builder => builder.EntityId));
        Held[unit] = UnitService.StateOf(unit).Epoch;
        ForgetCloses(unit, builders.Select(builder => builder.EntityId), created.Count);
        SeenStamp(stamp);
        Interlocked.Exchange(ref m_nextSubscribeMs, 0);
        Log(
            "unit "
                + unit
                + " simulated here from "
                + from
                + " (stamp "
                + stamp
                + ", "
                + created.Count
                + " of "
                + builders.Length
                + " grids: "
                + string.Join(
                    ", ",
                    builders.Select(builder =>
                        builder.EntityId
                        + " "
                        + (builder.CubeBlocks?.Count ?? 0)
                        + " blocks -> "
                        + (
                            MyEntities.GetEntityById(builder.EntityId) is MyCubeGrid made
                                ? made.BlocksCount + (made.MarkedForClose ? " closing" : "")
                                : "none"
                        )
                    )
                )
                + ")"
        );
    }

    /// <summary>Game thread: closes what is here under the ids of these grids and their blocks: ghosts, shadows, an entity
    /// that is still closing.</summary>
    private static void CloseShadows(long unit, IEnumerable<MyObjectBuilder_CubeGrid> grids)
    {
        MyObjectBuilder_CubeGrid[] builders = grids.ToArray();
        if (builders.Length == 0)
            return;
        List<MyEntity> old = new List<MyEntity>();
        foreach (MyObjectBuilder_CubeGrid builder in builders)
        {
            Watched.TryRemove(builder.EntityId, out _);
            SetHeld(builder.EntityId, false);
            if (Ghosts.Remove(builder.EntityId, out Ghost ghost) && ghost.Entity != null)
            {
                if (ByEntity.TryRemove(ghost.Entity.EntityId, out _))
                    Interlocked.Decrement(ref m_count);
                old.Add(ghost.Entity);
            }
            // Besides the ghost: an entity under the grid's own id still registered, even one already marked for
            // close, would keep the new grid from taking the id (the resume after a lost target read a dead copy).
            if (
                MyEntities.GetEntityById(builder.EntityId) is MyEntity existing
                && !existing.Closed
                && !old.Contains(existing)
            )
            {
                if (existing.MarkedForClose)
                    Log(
                        "unit "
                            + unit
                            + ": grid "
                            + builder.EntityId
                            + " was still closing; closed now"
                    );
                old.Add(existing);
            }
        }
        ScriptMemory.Rebuilding = true;
        try
        {
            CloseNow(old, returns: true);
        }
        finally
        {
            ScriptMemory.Rebuilding = false;
        }
        FreeIds(
            "unit " + unit,
            builders.SelectMany(Ids),
            builders.Select(builder => builder.EntityId).ToHashSet(),
            // Whoever waits for a player's ghost has done so before.
            holder => holder.MarkedForClose || IsGhost(holder)
        );
    }

    /// <summary>Game thread: the unit's grids from their builders, not in the world yet.</summary>
    private static List<MyEntity> Create(
        long unit,
        IEnumerable<MyObjectBuilder_CubeGrid> builders,
        Dictionary<long, SlicedBuild> ahead = null
    )
    {
        List<MyEntity> created = new List<MyEntity>();
        foreach (MyObjectBuilder_CubeGrid builder in builders)
        {
            MyEntity made =
                ahead != null && ahead.Remove(builder.EntityId, out SlicedBuild build)
                    ? build.Register()
                    : null;
            if (
                (made ?? MyEntities.CreateFromObjectBuilder(builder, fadeIn: false))
                is MyEntity entity
            )
            {
                created.Add(entity);
                LogMissing(unit, builder, entity);
            }
        }
        return created;
    }

    /// <summary>Game thread: these grids enter the world. SE-2939: the unit's own grids, not new ones for the unit
    /// pass.</summary>
    private static void AddBuilt(List<MyEntity> created) =>
        Building(() =>
        {
            foreach (MyEntity entity in created)
            {
                MyEntities.Add(entity);
                // SE-3033: the clients build this grid anew, also when they had its ghost.
                Boost(entity.EntityId);
            }
            return true;
        });

    private static void RelockGears(long unit, List<MyEntity> created)
    {
        try
        {
            (int relocked, int left) = LandingGearRelock.Relock(created);
            if (relocked + left > 0)
                Log(
                    "unit "
                        + unit
                        + ": "
                        + relocked
                        + " landing gears locked again, "
                        + left
                        + " left to the game's retry"
                );
        }
        catch (Exception exception)
        {
            Log("unit " + unit + ": its landing gears are left to the game's retry: " + exception);
        }
    }

    /// <summary>SE-2898: how far around a loading unit's grids <see cref="KeepAsleep"/> looks for sleeping bodies.</summary>
    private const double NeighborMeters = 100;

    /// <summary>Game thread, before the unit's grids are added: the dynamic grids already on the node near them whose
    /// bodies sleep.</summary>
    private static List<MyCubeGrid> SleepingNeighbors(List<MyEntity> created)
    {
        List<MyCubeGrid> asleep = new List<MyCubeGrid>();
        if (created.Count == 0)
            return asleep;
        VRageMath.BoundingBoxD box = VRageMath.BoundingBoxD.CreateInvalid();
        foreach (MyEntity entity in created)
            box.Include(entity.PositionComp.WorldAABB);
        box.Inflate(NeighborMeters);
        List<MyEntity> nearby = new List<MyEntity>();
        MyEntities.GetTopMostEntitiesInBox(ref box, nearby);
        foreach (MyEntity entity in nearby)
            if (
                entity is MyCubeGrid grid
                && !grid.IsStatic
                && !grid.MarkedForClose
                && grid.Physics?.RigidBody != null
                && grid.Physics.Enabled
                && !grid.Physics.RigidBody.IsActive
            )
                asleep.Add(grid);
        return asleep;
    }

    /// <summary>
    /// SE-2898 (unit.keepAsleep), right after a unit's grids are added: a unit loads without waking resting physics,
    /// its own or that of the grids already on the node. Havok adds every body awake, and an awake body wakes every
    /// sleeping one it touches, so each unit load near the Moon's resting grids woke them all and the node solved them
    /// together until they settled again (sim speed 0.12). As SE-1272 does for handovers: the unit's grids saved at rest
    /// are put to sleep now and, still at rest two frames later, once more (the first step after an add wakes them).
    /// Neighbors that slept before the add and are awake but still at rest two frames later are put back to sleep too.
    /// Gravity alone can exceed the rest threshold on a flip. Other motion is left alone, and so is every resting body in
    /// touch with it (<see cref="WithMoving"/>): sleep takes all that is connected. Logs unit_keep_asleep ten frames
    /// later, with the knob off too.
    /// </summary>
    private static void KeepAsleep(
        long unit,
        MyObjectBuilder_CubeGrid[] builders,
        List<MyEntity> created,
        List<MyCubeGrid> neighbors,
        HashSet<long> steady
    )
    {
        bool on = ClusterConfig.GetBool("unit.keepAsleep");
        HashSet<long> resting = builders
            .Where(builder =>
                ((VRageMath.Vector3)builder.LinearVelocity).LengthSquared() < 0.01f
                && ((VRageMath.Vector3)builder.AngularVelocity).LengthSquared() < 0.0001f
            )
            .Select(builder => builder.EntityId)
            .ToHashSet();
        List<MyCubeGrid> own = created
            .OfType<MyCubeGrid>()
            .Where(grid => resting.Contains(grid.EntityId))
            .Where(grid =>
                !grid.IsStatic && grid.Physics?.RigidBody != null && grid.Physics.Enabled
            )
            .ToList();
        if (own.Count == 0 && neighbors.Count == 0)
            return;
        // A grid of the unit that arrives at speed counts as moving, whatever its first contact makes of it.
        HashSet<long> arriving = created
            .Select(entity => entity.EntityId)
            .Where(id => !resting.Contains(id) && steady?.Contains(id) != true)
            .ToHashSet();
        if (on && own.Count > 0)
        {
            HashSet<long> withMoving = WithMoving(own, arriving);
            foreach (MyCubeGrid grid in own)
                if (!withMoving.Contains(grid.EntityId))
                    ClusterControlServer.SleepIsland(grid);
        }
        int neighborsAwakeNow = Awake(neighbors);
        const int wakeFrames = 2;
        ClusterControlServer.AfterFrames(
            wakeFrames,
            () =>
            {
                int awake2 = Awake(own);
                int neighborsAwake2 = Awake(neighbors);
                int slept = 0;
                int leftAwake = 0;
                List<MyCubeGrid> awake = ClusterControlServer
                    .LiveGrids(own)
                    .Concat(ClusterControlServer.LiveGrids(neighbors))
                    .Where(grid => grid.Physics.RigidBody.IsActive)
                    .ToList();
                if (on && awake.Count > 0)
                {
                    HashSet<long> withMoving = WithMoving(awake, arriving);
                    foreach (MyCubeGrid grid in awake)
                    {
                        if (withMoving.Contains(grid.EntityId))
                        {
                            leftAwake++;
                            continue;
                        }
                        if (!ClusterControlServer.AtRest(grid))
                        {
                            // A pad simulated elsewhere cannot counter gravity while placement reunites the pair.
                            // Undo only two free-fall steps of a grid stationary through the end marker.
                            var physics = grid.Physics;
                            var gravityStep =
                                physics.Gravity * MyEngineConstants.UPDATE_STEP_SIZE_IN_SECONDS;
                            if (
                                steady?.Contains(grid.EntityId) != true
                                || physics.AngularVelocity.LengthSquared() > 1e-6f
                                || (
                                    physics.LinearVelocity - wakeFrames * gravityStep
                                ).LengthSquared() > 1e-6f
                            )
                                continue;
                            physics.LinearVelocity = VRageMath.Vector3.Zero;
                        }
                        if (ClusterControlServer.SleepIsland(grid))
                            slept++;
                        else
                            leftAwake++;
                    }
                }
                ClusterControlServer.AfterFrames(
                    8,
                    () =>
                    {
                        Interlocked.Add(ref m_neighborsWoken, Awake(neighbors));
                        Log(
                            "unit_keep_asleep unit="
                                + unit
                                + " keepAsleep="
                                + on.ToString().ToLowerInvariant()
                                + " resting="
                                + own.Count
                                + " neighbors="
                                + neighbors.Count
                                + " neighborsAwakeNow="
                                + neighborsAwakeNow
                                + " awake2="
                                + awake2
                                + " neighborsAwake2="
                                + neighborsAwake2
                                + " slept2="
                                + slept
                                + " leftAwake2="
                                + leftAwake
                                + " awake10="
                                + Awake(own)
                                + " neighborsAwake10="
                                + Awake(neighbors)
                        );
                    }
                );
            }
        );
    }

    /// <summary>
    /// SE-3029, game thread: the ids of the bodies around <paramref name="grids"/> that move or are in touch with one that
    /// does (<see cref="RestIslands"/>). <paramref name="arriving"/> move in any case. The one or two steps a resting body
    /// falls after it was woken are no motion.
    /// </summary>
    private static HashSet<long> WithMoving(List<MyCubeGrid> grids, HashSet<long> arriving)
    {
        VRageMath.BoundingBoxD region = VRageMath.BoundingBoxD.CreateInvalid();
        foreach (MyCubeGrid grid in grids)
            region.Include(grid.PositionComp.WorldAABB);
        region.Inflate(NeighborMeters);
        List<MyEntity> near = new List<MyEntity>();
        MyEntities.GetTopMostEntitiesInBox(ref region, near);
        List<long> ids = new List<long>();
        List<VRageMath.BoundingBoxD> boxes = new List<VRageMath.BoundingBoxD>();
        List<bool> moving = new List<bool>();
        foreach (MyEntity entity in near)
        {
            // Static bodies join no islands.
            if (
                entity.MarkedForClose
                || entity.Physics is not { Enabled: true, IsStatic: false } physics
            )
                continue;
            bool moves = arriving.Contains(entity.EntityId) || !OnlyFalls(physics);
            VRageMath.BoundingBoxD box = entity.PositionComp.WorldAABB;
            if (moves)
                // Where it was up to three steps ago: what it touched then can still be in its island.
                box.Include(
                    box.Translate(
                        (VRageMath.Vector3D)physics.LinearVelocity
                            * (-3 * MyEngineConstants.UPDATE_STEP_SIZE_IN_SECONDS)
                    )
                );
            ids.Add(entity.EntityId);
            boxes.Add(box);
            moving.Add(moves);
        }
        bool[] reached = RestIslands.WithMoving(boxes, moving);
        return ids.Where((_, index) => reached[index]).ToHashSet();
    }

    /// <summary>The body is at rest but for what gravity gives it in up to two steps.</summary>
    internal static bool OnlyFalls(VRage.Game.Components.MyPhysicsComponentBase physics)
    {
        if (physics.AngularVelocity.LengthSquared() >= 0.0001f)
            return false;
        VRageMath.Vector3 step = physics.Gravity * MyEngineConstants.UPDATE_STEP_SIZE_IN_SECONDS;
        for (int steps = 0; steps <= 2; steps++)
            if ((physics.LinearVelocity - steps * step).LengthSquared() < 0.01f)
                return true;
        return false;
    }

    // SE-2898: neighbors still awake ten frames after a unit loaded beside them, summed over the loads.
    private static long m_neighborsWoken;

    private static int Awake(List<MyCubeGrid> grids) =>
        ClusterControlServer.LiveGrids(grids).Count(grid => grid.Physics.RigidBody.IsActive);

    /// <summary>Game thread: closes <paramref name="entities"/> now, not at the end of the frame: their ids are free
    /// once it returns.</summary>
    /// <param name="returns">SE-3007: the grids come back here, or their players go where they are: the clients keep their
    /// copies.</param>
    internal static void CloseNow(IEnumerable<MyEntity> entities, bool returns = false)
    {
        MyEntity[] list = entities.Where(entity => entity != null && !entity.Closed).ToArray();
        if (list.Length == 0)
            return;
        if (returns)
            foreach (MyEntity entity in list)
                KeptView.Hold(entity);
        ClusterCloseScope.Run(() =>
        {
            foreach (MyEntity entity in list)
                entity.Close();
            MyEntities.DeleteRememberedEntities();
        });
    }

    private static void CloseNow(IEnumerable<MyCubeGrid> grids, bool returns = false) =>
        CloseNow(grids.Cast<MyEntity>(), returns);

    /// <summary>
    /// Game thread: closes a unit's <paramref name="grids"/> whose state went into a save or to another node, with the
    /// bodies seated in them. A server's cockpit that closes with its pilot ejects the pilot into the world
    /// (<c>MyCockpit.Closing</c> → <c>RemovePilot</c>): the body stayed behind as a lone body while the save still had
    /// it seated, and the two copies took turns in the Registry's row once the unit loaded elsewhere. Each pilot closes
    /// first, which empties its seat.
    /// </summary>
    private static void CloseWithPilots(List<MyCubeGrid> grids, bool returns = false)
    {
        // Before the pilots close: they are part of what a client keeps.
        if (returns)
            foreach (MyCubeGrid grid in grids)
                KeptView.Hold(grid);
        CloseNow(
            grids
                .SelectMany(grid => grid.GetFatBlocks<MyCockpit>())
                .Select(seat => seat.Pilot)
                .Where(pilot => pilot is { MarkedForClose: false })
                .Cast<MyEntity>()
                .Concat(grids)
                .ToList()
        );
    }

    internal static object FlipStatus(bool reset)
    {
        object status = new
        {
            lifecycle = LifecycleStatus(),
            flips = Flips
                .Values.Select(flip => new
                {
                    unit = flip.Unit,
                    grant = flip.Grant,
                    target = flip.Target,
                    attempt = flip.Attempt,
                    announced = flip.Announced,
                    acked = Volatile.Read(ref flip.Acked),
                })
                .ToArray(),
            stopped = StoppedUnits
                .Values.Select(stopped => new
                {
                    unit = stopped.Unit,
                    grant = stopped.Grant,
                    target = stopped.Target,
                    stamp = stopped.Stamp,
                    saved = Volatile.Read(ref stopped.Saved) == 1,
                    started = Volatile.Read(ref stopped.Started) == 1,
                    endAnswered = Volatile.Read(ref stopped.EndAnswered) == 1,
                })
                .ToArray(),
            attempts = Interlocked.Read(ref m_flipAttempts),
            stops = Interlocked.Read(ref m_flipStops),
            abandons = Interlocked.Read(ref m_flipAbandons),
            starts = Interlocked.Read(ref m_flipStarts),
            resumes = Interlocked.Read(ref m_unitResumes),
            resumesInPlace = Interlocked.Read(ref m_keptResumes),
            scripts = ScriptMemory.Status(),
            refusedResumesRebuilt = Interlocked.Read(ref m_rebuiltResumes),
            buildsWaiting = Builds.Count + (Builds.Held ? 1 : 0),
            overlapHolds = Interlocked.Read(ref m_overlapHolds),
            overlapShapeTests = Interlocked.Read(ref m_overlapShapeTests),
            heldAnnouncements = Interlocked.Read(ref m_flipHolds),
            overlapRefusals = Interlocked.Read(ref m_overlapRefusals),
            idHolds = Interlocked.Read(ref m_idHolds),
            idRefusals = Interlocked.Read(ref m_idRefusals),
            idGhostsDropped = Interlocked.Read(ref m_idGhostsDropped),
            leaveHolds = Interlocked.Read(ref m_leaveHolds),
            idGhostsRefreshed = Interlocked.Read(ref m_idGhostsRefreshed),
            stoppedRequests = Interlocked.Read(ref m_stoppedRequests),
            voxelWaits = Interlocked.Read(ref m_cutWaits),
            voxelHolds = Interlocked.Read(ref m_cutHolds),
            voxelRefusals = Interlocked.Read(ref m_cutRefusals),
            voxelWaitTimeouts = Interlocked.Read(ref m_cutTimeouts),
            voxelWaitMsMax = m_cutWaitMsMax,
            stateMismatches = Interlocked.Read(ref m_sumMismatches),
            stateSumUs = Us(Interlocked.Read(ref m_sumTicks)),
            stateSumMaxUs = Us(Interlocked.Read(ref m_sumMaxTicks)),
            deletesRefused = Interlocked.Read(ref m_deletesRefused),
            seatsRefused = Interlocked.Read(ref m_seatsRefused),
            stopUs = Us(Interlocked.Read(ref m_stopTicks)),
            stopMaxUs = Us(Interlocked.Read(ref m_stopMaxTicks)),
            startUs = Us(Interlocked.Read(ref m_startTicks)),
            startMaxUs = Us(Interlocked.Read(ref m_startMaxTicks)),
            offline = OfflineStatus(),
            softWall = WallStatus(reset),
            pushOut = PushStatus(reset),
            putBack = BackStatus(reset),
        };
        if (reset)
        {
            Interlocked.Exchange(ref m_flipAttempts, 0);
            Interlocked.Exchange(ref m_flipStops, 0);
            Interlocked.Exchange(ref m_flipAbandons, 0);
            Interlocked.Exchange(ref m_flipStarts, 0);
            Interlocked.Exchange(ref m_unitResumes, 0);
            Interlocked.Exchange(ref m_overlapHolds, 0);
            Interlocked.Exchange(ref m_overlapRefusals, 0);
            Interlocked.Exchange(ref m_idHolds, 0);
            Interlocked.Exchange(ref m_idRefusals, 0);
            Interlocked.Exchange(ref m_idGhostsDropped, 0);
            Interlocked.Exchange(ref m_leaveHolds, 0);
            Interlocked.Exchange(ref m_idGhostsRefreshed, 0);
            Interlocked.Exchange(ref m_overlapShapeTests, 0);
            Interlocked.Exchange(ref m_keptResumes, 0);
            Interlocked.Exchange(ref m_rebuiltResumes, 0);
            Interlocked.Exchange(ref m_flipHolds, 0);
            Interlocked.Exchange(ref m_stoppedRequests, 0);
            Interlocked.Exchange(ref m_stopTicks, 0);
            Interlocked.Exchange(ref m_stopMaxTicks, 0);
            Interlocked.Exchange(ref m_startTicks, 0);
            Interlocked.Exchange(ref m_startMaxTicks, 0);
        }
        return status;
    }
}

/// <summary>SE-2852 test faults (ClusterTestPlugin <c>/unit-fault</c>): messages to drop, an ack held back, a cut link
/// between the nodes. Counts are drops still to make; zero in production.</summary>
internal static class UnitFaults
{
    internal static int DropAnnounce;
    internal static int DropAck;
    internal static int DropEnd;
    internal static int DropStarted;
    internal static int AckDelayMs;
    internal static int Cut;
    internal static int MessageDelayMs;
    internal static int ParkDelayMs = 0;

    /// <summary>SE-2880: a parked owner holds its offer back (1): the test kills it between the park and the offer.</summary>
    internal static int HoldOffer;

    /// <summary>SE-2942: a resume waits this long before it builds the unit's grids: the test kills or flips the node
    /// during the load.</summary>
    internal static int ResumeHoldMs;

    /// <summary>SE-2965: a reconcile reaches the game thread this much later: the test merges the unit meanwhile.</summary>
    internal static int ReconcileDelayMs;

    /// <summary>SE-3102: answers to a regroup to lose after the Registry took it, as a timeout does.</summary>
    internal static int DropRegroup;

    /// <summary>SE-3029: the target acks an announcement without looking for an overlap (1), so the test reaches the
    /// check at the end marker.</summary>
    internal static int BlindAnnounce;

    /// <summary>Benches (SE-2854): one way delay of the node link for the flip, shadow and hit messages, slept before
    /// the request and again before its answer is read.</summary>
    internal static int PeerDelayMs;

    /// <summary>SE-3168: end markers whose state loses a block at the target before it is compared.</summary>
    internal static int LoseBlock;

    /// <summary>SE-3407: connectors that throw halfway through letting go before their grid is built again.</summary>
    internal static int FailUndock;

    /// <summary>SE-2848: starts over frames that throw once the unit runs.</summary>
    internal static int FailStarted;

    /// <summary>SE-2848: held grids whose mod logic throws at the start, so they are built again.</summary>
    internal static int FailLogic;

    /// <summary>SE-3416: the seats of a unit that starts count as without their pilots until this limit in ms.</summary>
    internal static int HoldSeats;

    internal static void LinkDelay()
    {
        int delay = Volatile.Read(ref PeerDelayMs);
        if (delay > 0)
            Thread.Sleep(delay);
    }

    /// <summary>Takes one drop off <paramref name="count"/>; true when the message is to be dropped.</summary>
    internal static bool Take(ref int count)
    {
        while (true)
        {
            int left = Volatile.Read(ref count);
            if (left <= 0)
                return false;
            if (Interlocked.CompareExchange(ref count, left - 1, left) == left)
                return true;
        }
    }
}
