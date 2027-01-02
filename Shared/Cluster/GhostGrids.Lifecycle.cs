using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Replication;
using Sandbox.Game.Weapons;
using Sandbox.Game.World;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Network;
using VRage.ObjectBuilders;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-2939: every grid is a unit (Docs/GhostGrids.md, "Every grid a unit"), as the UnitLifecycle model checked it
/// (Models/GhostFlip/UnitLifecycle.tla). A grid that appears on a node by any path (built, pasted, a projection welded,
/// split off, an NPC or encounter spawn, a drop container, a respawn pod, a ship taken from storage, a lobby station)
/// is marked new when it is added. Once a <c>unit.lifecycleMs</c> the node's unit pass
/// (<see cref="UnitRegroupPlanner"/>) gives each new grid group a unit, merges units whose grids docked, splits off a
/// unit for grids that came apart and ends a unit whose last grid is gone, in one Registry request with the saves of
/// every unit it creates or changes (<c>POST /registry/units/regroup</c>). The loose entities on the node (floating
/// objects, inventory bags, meteors, missiles) are no units of their own: the nearest unit simulated here adopts
/// the floating objects and bags and saves them with its grids.
/// </summary>
internal static partial class GhostGrids
{
    internal static bool LifecycleOn => ClusterConfig.GetBool("unit.lifecycle");

    private static int m_lifecycleHooked;

    /// <summary>Set on the game thread while the node builds a unit's grids from a copy (resume, start, thaw): they
    /// are no new grids.</summary>
    [ThreadStatic]
    private static bool t_building;

    private static long m_nextLifecycleMs;
    private static long m_lifecycleNotBeforeMs;
    private static int m_regrouping;
    private const int RegroupRetryMs = 5000;

    /// <summary>SE-3239: how long a refused unit pass waits; it doubles with every refusal in a row up to
    /// <see cref="RegroupRetryMs"/>. Most refusals only last until the Registry has committed the flip of a unit that
    /// just started here, and a pilot whose cockpit broke off meanwhile has no control until the pass is through.</summary>
    private const int RefusedRetryMs = 500;
    private static int m_refusedRetryMs = RefusedRetryMs;

    /// <summary>Units a regroup request is on its way for: no periodic save, park or flip of them meanwhile.</summary>
    private static readonly ConcurrentDictionary<long, bool> Regrouping = new();

    /// <summary>SE-2994: the grids of units the game closed on this node (ground down, deleted, stored by a plugin,
    /// merged away), with the unit each counted in: every close outside <see cref="ClusterCloseScope"/>, which marks
    /// the closes the cluster makes itself (park, flip, reconcile). A grid added with the same id drops its entry.
    /// The unit pass reads it for the units it ends (<see cref="UnitRegroupPlanner.ClosedByGame"/>).</summary>
    private static readonly ConcurrentDictionary<long, long> GameClosed = new();

    /// <summary>SE-2994: units that lost a counted grid on this node with no close by the game (the cluster closed it,
    /// or it failed to build), with the unit's epoch then. Such a unit's end is never reported as closed by the game,
    /// also after its labels were rewritten without that grid: the Registry's end guard decides from its saves. A save
    /// of the unit the Registry took clears it, and a new epoch outdates it.</summary>
    private static readonly ConcurrentDictionary<long, long> LostUnseen = new();

    /// <summary>Game thread, before the unit's labels become <paramref name="next"/>: a counted grid that is left out,
    /// is no longer simulated here and was not closed by the game marks the unit (<see cref="LostUnseen"/>). A grid
    /// that only left the unit's group (a split) still stands and marks nothing.</summary>
    private static void NoteLost(long unit, IEnumerable<long> next)
    {
        HashSet<long> kept = next.ToHashSet();
        foreach (long grid in UnitService.GridIdsOf(unit))
        {
            if (
                kept.Contains(grid)
                || GameClosed.TryGetValue(grid, out long of) && of == unit
                || MyEntities.GetEntityById(grid) is MyCubeGrid { MarkedForClose: false } live
                    && !IsGhost(live)
            )
                continue;
            MarkLost(unit, "grid " + grid + " left it with no close by the game");
            return;
        }
    }

    private static void MarkLost(long unit, string why)
    {
        long epoch = UnitService.StateOf(unit).Epoch;
        if (!LostUnseen.TryGetValue(unit, out long at) || at != epoch)
            Log("unit " + unit + ": " + why + "; its end is not reported as closed by the game");
        LostUnseen[unit] = epoch;
    }

    /// <summary>Game thread: the unit's grids are built here from these builders; an older close of one of the ids
    /// says nothing about them. A builder that made no grid is a loss nobody saw.</summary>
    private static void ForgetCloses(long unit, IEnumerable<long> builders, int built)
    {
        int count = 0;
        foreach (long grid in builders)
        {
            GameClosed.TryRemove(grid, out _);
            count++;
        }
        if (built < count)
            MarkLost(unit, (count - built) + " of its " + count + " grids failed to build");
    }

    /// <summary>The loose entities each unit simulated here adopted: entity id to unit.</summary>
    private static readonly ConcurrentDictionary<long, long> Adopted = new();

    /// <summary>Any thread (SE-2995): the unit simulated here that adopted a loose entity or carries a standing body,
    /// 0 for none. As of the last unit pass.</summary>
    internal static long AdoptedBy(long entity) =>
        Adopted.TryGetValue(entity, out long unit) ? unit : 0;

    private static long m_regroups;
    private static long m_regroupErrors;
    private static long m_unitsCreated;
    private static long m_unitsChanged;
    private static long m_unitsEnded;
    private static long m_grantsGivenBack;

    /// <summary>DIS-0296: no loose grid joins a unit before this (<see cref="LooseJoinWaits"/>).</summary>
    private static long m_looseJoinsFromMs;
    private static string m_lastRegroupError;

    /// <summary>Game thread, every frame (<see cref="Tick"/>): grids added from now on are checked for a unit.</summary>
    private static void HookLifecycle()
    {
        if (m_lifecycleHooked == 0 && Interlocked.Exchange(ref m_lifecycleHooked, 1) == 0)
        {
            MyEntities.OnEntityAdd += OnEntityAdd;
            MyEntities.OnEntityAdd += WatchCloses;
        }
    }

    /// <summary>Game thread: every grid added tells when it is marked for close, and is no closed grid any more.</summary>
    private static void WatchCloses(MyEntity entity)
    {
        if (entity is not MyCubeGrid)
            return;
        GameClosed.TryRemove(entity.EntityId, out _);
        // Through the interface: MyEntity declares the event twice (its own and the mod API's).
        ((VRage.ModAPI.IMyEntity)entity).OnMarkForClose -= OnGridMarkedForClose;
        ((VRage.ModAPI.IMyEntity)entity).OnMarkForClose += OnGridMarkedForClose;
    }

    /// <summary>SE-2994: a unit's grid closes. Inside <see cref="ClusterCloseScope"/> the cluster closes it and its
    /// state lives on in a save or on another node; the session's unload closes everything. Any other close is the
    /// game's or a plugin's: the grid is gone for good.</summary>
    private static void OnGridMarkedForClose(VRage.ModAPI.IMyEntity entity)
    {
        // A ghost or shadow closing is a picture going away; the unit's grids are on another node.
        if (
            ClusterCloseScope.Active
            || MyEntities.IsClosingAll
            || entity is not MyCubeGrid { Save: true } grid
            || IsGhost(grid)
        )
            return;
        long unit = UnitService.UnitOf(entity.EntityId);
        if (unit != 0)
            GameClosed[entity.EntityId] = unit;
    }

    /// <summary>Game thread: a grid added that is no ghost and no unit's grid is new: the unit pass gives it a
    /// unit.</summary>
    private static void OnEntityAdd(MyEntity entity)
    {
        if (
            t_building
            || entity is not MyCubeGrid grid
            || !grid.Save
            || grid.MarkedForClose
            || !ClusterRuntime.IsServing
            || IsGhost(grid)
            || UnitService.IsUnitGrid(grid.EntityId)
            || !LifecycleOn
        )
            return;
        UnitService.MarkNew(grid.EntityId);
    }

    /// <summary>Runs <paramref name="build"/> with the new-grid check off: the grids it adds are a unit's.</summary>
    private static T Building<T>(Func<T> build)
    {
        bool before = t_building;
        t_building = true;
        try
        {
            return build();
        }
        finally
        {
            t_building = before;
        }
    }

    /// <summary>The unit is docked to grids it doesn't count (another unit's, a new grid, one in no unit), or its
    /// root grid is gone: the unit pass has to regroup it before it can flip.</summary>
    private static bool NeedsRegroup(long unit)
    {
        if (!LifecycleOn)
            return false;
        if (Regrouping.ContainsKey(unit))
            return true;
        List<MyCubeGrid> grids = UnitGrids(unit);
        if (grids.Count == 0)
            return true;
        foreach (MyCubeGrid grid in grids)
        foreach (MyCubeGrid linked in MyCubeGridGroups.Static.Physical.GetGroupNodes(grid))
            if (!linked.MarkedForClose && UnitService.UnitOf(linked.EntityId) != unit)
                return true;
        return false;
    }

    /// <summary>Game thread, from <see cref="TickFlips"/>: the unit pass.</summary>
    private static void TickLifecycle(long nowMs)
    {
        if (!LifecycleOn)
            return;
        // SE-2942: once the final saves of a stop began, the units' grids and loose entities stay as they were taken.
        if (
            nowMs < m_nextLifecycleMs
            || !ClusterRuntime.IsServing
            || Volatile.Read(ref m_finalPass) != 0
        )
            return;
        m_nextLifecycleMs = nowMs + Math.Max(100, ClusterConfig.GetInt("unit.lifecycleMs"));
        AdoptLoose();
        if (nowMs < m_lifecycleNotBeforeMs || Volatile.Read(ref m_regrouping) != 0)
            return;
        Regroup(nowMs);
    }

    /// <summary>Ask for the unit pass on the next tick (an admin's grid delete).</summary>
    internal static void RequestUnitPass()
    {
        m_nextLifecycleMs = 0;
        m_lifecycleNotBeforeMs = 0;
    }

    private static void Regroup(long nowMs)
    {
        // The units this node holds: owns at an epoch it held their grids at, simulated, no flip or park on the way.
        HashSet<long> holding = new HashSet<long>();
        foreach ((long unit, long epoch) in UnitService.Owned())
            if (
                Held.TryGetValue(unit, out long held)
                && held == epoch
                && !Resuming.Contains(unit)
                && !StoppedUnits.ContainsKey(unit)
                && !ParkedUnits.ContainsKey(unit)
                // Closed for its final state: it has no grids here, which is no end.
                && !FinalSaves.ContainsKey(unit)
            )
                holding.Add(unit);
        // The grids in play: the held units' live grids and the new ones, with everything docked to them.
        List<MyCubeGrid> seeds = new List<MyCubeGrid>();
        foreach (long unit in holding)
        foreach (long id in UnitService.GridIdsOf(unit))
            if (LiveGrid(id) is { } grid)
                seeds.Add(grid);
        foreach (long id in UnitService.NewGrids())
            if (LiveGrid(id) is { } grid)
                seeds.Add(grid);
            else if (MyEntities.GetEntityById(id) == null)
                UnitService.ForgetNew(id);
        if (seeds.Count == 0 && holding.Count == 0)
            return;
        CheckLocks(seeds);
        HashSet<long> seen = new HashSet<long>();
        List<IReadOnlyCollection<long>> components = new List<IReadOnlyCollection<long>>();
        Dictionary<long, long> label = new Dictionary<long, long>();
        Dictionary<long, MyCubeGrid> byId = new Dictionary<long, MyCubeGrid>();
        foreach (MyCubeGrid seed in seeds)
        {
            if (seen.Contains(seed.EntityId))
                continue;
            List<long> component = new List<long>();
            foreach (MyCubeGrid grid in MyCubeGridGroups.Static.Physical.GetGroupNodes(seed))
            {
                if (grid.MarkedForClose || !grid.Save || IsGhost(grid) || !seen.Add(grid.EntityId))
                    continue;
                component.Add(grid.EntityId);
                byId[grid.EntityId] = grid;
                long unit = UnitService.UnitOf(grid.EntityId);
                if (unit != 0)
                    label[grid.EntityId] = unit;
            }
            if (seen.Add(seed.EntityId))
            {
                component.Add(seed.EntityId);
                byId[seed.EntityId] = seed;
                long unit = UnitService.UnitOf(seed.EntityId);
                if (unit != 0)
                    label[seed.EntityId] = unit;
            }
            if (component.Count > 0)
                components.Add(component);
        }
        // SE-2939 (Viktor): a grid resting on another one is in its unit too, lock or no lock.
        components = RestJoin(components, label, byId, seen);
        UnitRegroupPlanner.Plan plan = UnitRegroupPlanner.Make(components, label, holding);
        if (plan == null)
            return;
        SubmitRegroup(plan, byId, label, nowMs);
    }

    private static void SubmitRegroup(
        UnitRegroupPlanner.Plan plan,
        Dictionary<long, MyCubeGrid> byId,
        Dictionary<long, long> label,
        long nowMs
    )
    {
        // A grant on a unit the pass changes: the owner gives it back first (the model's GiveBack); the Registry
        // refuses a regroup of a unit with a grant pending.
        bool waiting = false;
        foreach (long unit in plan.Touched)
        {
            (long grant, _) = UnitService.FlipOf(unit);
            if (grant == 0)
                continue;
            waiting = true;
            Flips.Remove(unit);
            UnitService.Abandon(unit);
            Interlocked.Increment(ref m_grantsGivenBack);
            Log("unit " + unit + ": grant " + grant + " given back, the unit pass regroups it");
        }
        if (waiting)
        {
            m_lifecycleNotBeforeMs = nowMs + 2000;
            return;
        }
        Dictionary<long, long> epochs = new Dictionary<long, long>();
        foreach (long unit in plan.Touched)
            epochs[unit] = UnitService.StateOf(unit).Epoch;
        // The saves of the units created or changed, taken now on the game thread (the scripts' Save() runs, as for
        // any unit save), with the loose entities each adopted.
        long stamp = NextStamp();
        long wall = DateTime.UtcNow.Ticks;
        long captureStarted = Stopwatch.GetTimestamp();
        var parts =
            new List<(
                long Unit,
                long Epoch,
                long[] Grids,
                MyObjectBuilder_EntityBase[] Entities,
                string PluginStates,
                long[] From
            )>();
        foreach ((long unit, long[] grids) in plan.Units)
        {
            ShadowCapture.Active = false;
            List<MyObjectBuilder_EntityBase> entities = grids
                .Where(byId.ContainsKey)
                .Select(id => (MyObjectBuilder_EntityBase)byId[id].GetObjectBuilder())
                .ToList();
            entities.AddRange(CaptureLoose(unit));
            parts.Add(
                (
                    unit,
                    epochs.TryGetValue(unit, out long epoch) ? epoch : 0,
                    grids,
                    entities.ToArray(),
                    PluginHandoverService.Checkpoint(grids),
                    UnitRegroupPlanner.SourcesOf(grids, label)
                )
            );
        }
        m_looseJoinsFromMs =
            Environment.TickCount64
            + UnitRegroupPlanner.LooseJoinPauseMs(
                (Stopwatch.GetTimestamp() - captureStarted) * 1000.0 / Stopwatch.Frequency
            );
        foreach (long unit in plan.Touched.Concat(plan.Created))
            Regrouping[unit] = true;
        Volatile.Write(ref m_regrouping, 1);
        // SE-2994: the ended units whose grids the game closed, all of them: the end guard takes these.
        HashSet<long> closed = plan
            .Ended.Where(unit =>
                !(
                    LostUnseen.TryGetValue(unit, out long lostAt)
                    && lostAt == UnitService.StateOf(unit).Epoch
                )
                && UnitRegroupPlanner.ClosedByGame(
                    unit,
                    UnitService.GridIdsOf(unit),
                    grid => GameClosed.TryGetValue(grid, out long of) ? of : 0
                )
            )
            .ToHashSet();
        string why =
            (plan.Created.Length > 0 ? "new " + string.Join(",", plan.Created) + " " : "")
            + (plan.Changed.Length > 0 ? "changed " + string.Join(",", plan.Changed) + " " : "")
            + (plan.Ended.Length > 0 ? "ended " + string.Join(",", plan.Ended) : "")
            + (closed.Count > 0 ? " closed by the game " + string.Join(",", closed) : "");
        RegistryWrite(() => SendRegroup(plan, parts, epochs, closed, stamp, wall, why.Trim()));
    }

    /// <summary>
    /// Game thread: <paramref name="components"/> joined by <see cref="UnitRegroupPlanner.RestLinked"/>: grids at rest
    /// or loose (<see cref="GridLoose"/>) within <c>unit.restJoinMeters</c> of each other, and grids of one unit within
    /// <c>unit.restLeaveMeters</c>. A unit grid or new grid found near one in play is taken in with its physical group; a
    /// group with a grid in no unit (the lobby station) is left out, and so is a new loose grid that may not join yet
    /// (<see cref="LooseJoinWaits"/>).
    /// </summary>
    private static List<IReadOnlyCollection<long>> RestJoin(
        List<IReadOnlyCollection<long>> components,
        Dictionary<long, long> label,
        Dictionary<long, MyCubeGrid> byId,
        HashSet<long> seen
    )
    {
        double join = ClusterConfig.GetInt("unit.restJoinMeters");
        double leave = Math.Max(join, ClusterConfig.GetInt("unit.restLeaveMeters"));
        double restSpeed = ClusterConfig.GetInt("unit.restSpeedCms") / 100.0;
        Dictionary<long, int> componentOf = new Dictionary<long, int>();
        for (int i = 0; i < components.Count; i++)
            foreach (long id in components[i])
                componentOf[id] = i;
        Dictionary<int, bool> atRest = new Dictionary<int, bool>();
        Dictionary<int, bool> orLoose = new Dictionary<int, bool>();
        bool AtRest(int component) =>
            atRest.TryGetValue(component, out bool known)
                ? known
                : atRest[component] = components[component]
                    .All(id => GridAtRest(byId[id], restSpeed));
        bool OrLoose(int component) =>
            orLoose.TryGetValue(component, out bool known)
                ? known
                : orLoose[component] = components[component]
                    .All(id => GridAtRest(byId[id], restSpeed) || GridLoose(byId[id]));
        HashSet<long> waiting = new HashSet<long>();
        HashSet<long> isNew = UnitService.NewGrids().ToHashSet();
        Queue<long> todo = new Queue<long>(componentOf.Keys);
        List<(long, long)> links = new List<(long, long)>();
        List<MyEntity> found = new List<MyEntity>();
        while (todo.Count > 0)
        {
            MyCubeGrid grid = byId[todo.Dequeue()];
            BoundingBoxD box = grid.PositionComp.WorldAABB;
            BoundingBoxD search = box.GetInflated(leave);
            found.Clear();
            MyGamePruningStructure.GetTopMostEntitiesInBox(ref search, found);
            foreach (MyEntity entity in found)
            {
                if (
                    entity is not MyCubeGrid other
                    || other == grid
                    || other.MarkedForClose
                    || !other.Save
                    || IsGhost(other)
                )
                    continue;
                if (!componentOf.ContainsKey(other.EntityId))
                {
                    if (seen.Contains(other.EntityId))
                        continue;
                    List<MyCubeGrid> group = MyCubeGridGroups
                        .Static.Physical.GetGroupNodes(other)
                        .Where(x => !x.MarkedForClose && x.Save && !IsGhost(x))
                        .ToList();
                    if (
                        group.Count == 0
                        || group.Any(x =>
                            UnitService.UnitOf(x.EntityId) == 0 && !isNew.Contains(x.EntityId)
                        )
                    )
                        continue;
                    components.Add([.. group.Select(x => x.EntityId)]);
                    foreach (MyCubeGrid x in group)
                    {
                        seen.Add(x.EntityId);
                        byId[x.EntityId] = x;
                        componentOf[x.EntityId] = components.Count - 1;
                        long unit = UnitService.UnitOf(x.EntityId);
                        if (unit != 0)
                            label[x.EntityId] = unit;
                        todo.Enqueue(x.EntityId);
                    }
                }
                int a = componentOf[grid.EntityId],
                    b = componentOf[other.EntityId];
                if (a == b)
                    continue;
                BoundingBoxD near = other.PositionComp.WorldAABB;
                double gap = UnitRegroupPlanner.BoxGap(
                    (box.Min.X, box.Min.Y, box.Min.Z),
                    (box.Max.X, box.Max.Y, box.Max.Z),
                    (near.Min.X, near.Min.Y, near.Min.Z),
                    (near.Max.X, near.Max.Y, near.Max.Z)
                );
                long unitA = label.GetValueOrDefault(grid.EntityId),
                    unitB = label.GetValueOrDefault(other.EntityId);
                bool Linked(Func<int, bool> still) =>
                    UnitRegroupPlanner.RestLinked(
                        gap,
                        still(a),
                        still(b),
                        unitA,
                        unitB,
                        join,
                        leave
                    );
                if (!Linked(AtRest))
                {
                    if (!Linked(OrLoose))
                        continue;
                    if (LooseJoinWaits(unitA) || LooseJoinWaits(unitB))
                    {
                        waiting.Add(unitA == 0 ? grid.EntityId : other.EntityId);
                        continue;
                    }
                }
                links.Add((grid.EntityId, other.EntityId));
            }
        }
        if (links.Count > 0)
            components = UnitRegroupPlanner.Join(components, links);
        // As a unit of its own for these seconds, a piece with a lower id than the base would give its id to the base's
        // unit later, and the unit would change once more when the piece is ground up.
        if (waiting.Count > 0)
            components.RemoveAll(component =>
                component.Any(waiting.Contains) && !component.Any(label.ContainsKey)
            );
        return components;
    }

    /// <summary>DIS-0296: whether a loose grid may not join this unit yet. A join changes the unit, so the owner would give
    /// a pending grant back, and a pit that keeps grinding would hold its base on the node. And a join saves the unit on
    /// the game thread, so they pause after one (<see cref="UnitRegroupPlanner.LooseJoinPauseMs"/>). The final pass waits
    /// for nothing: it saves every grid.</summary>
    private static bool LooseJoinWaits(long unit) =>
        unit != 0
        && Volatile.Read(ref m_finalPass) == 0
        && (Environment.TickCount64 < m_looseJoinsFromMs || UnitService.FlipOf(unit).Grant != 0);

    private static MyCubeGrid LiveGrid(long id) =>
        MyEntities.GetEntityById(id) is MyCubeGrid grid
        && !grid.MarkedForClose
        && grid.Save
        && !IsGhost(grid)
            ? grid
            : null;

    private static void SendRegroup(
        UnitRegroupPlanner.Plan plan,
        List<(
            long Unit,
            long Epoch,
            long[] Grids,
            MyObjectBuilder_EntityBase[] Entities,
            string PluginStates,
            long[] From
        )> parts,
        Dictionary<long, long> epochs,
        HashSet<long> closed,
        long stamp,
        long wall,
        string why
    )
    {
        try
        {
            var body = new
            {
                Units = parts
                    .Select(part => new
                    {
                        part.Unit,
                        part.Epoch,
                        Stamp = stamp,
                        WallTicks = wall,
                        Grids = part.Entities.Length,
                        Body = Convert.ToBase64String(
                            Zip(
                                PartitionSaveFile.SerializeEntities(
                                    part.Entities.ToList(),
                                    part.PluginStates
                                )
                            )
                        ),
                        part.From,
                    })
                    .ToArray(),
                Ends = plan
                    .Ended.Select(unit => new
                    {
                        Unit = unit,
                        Epoch = epochs[unit],
                        Closed = closed.Contains(unit),
                    })
                    .ToArray(),
                Why = why,
            };
            string answer = PostRegroup(JsonSerializer.Serialize(body), why);
            Dictionary<long, long> created = UnitRegroupPlanner.CreatedOf(answer);
            // SE-2942 test seam (unit.regroupHoldMs, default 0): the Registry took the regroup, the node applies it
            // that much later, for the rig that stops the cluster in between.
            int hold = ClusterConfig.GetInt("unit.regroupHoldMs");
            if (hold > 0)
                Thread.Sleep(hold);
            Post(() => ApplyRegroup(plan, parts, created, why));
        }
        catch (Exception exception)
        {
            Interlocked.Increment(ref m_regroupErrors);
            m_lastRegroupError = exception.Message;
            Log("unit pass (" + why + ") refused or failed: " + exception.Message);
            Post(() =>
            {
                m_lifecycleNotBeforeMs = Environment.TickCount64 + m_refusedRetryMs;
                m_refusedRetryMs = Math.Min(2 * m_refusedRetryMs, RegroupRetryMs);
                EndRegroup(plan);
            });
        }
    }

    /// <summary>Its own client: the body holds whole bases, which can take longer than the 10 s of
    /// <see cref="ClusterRuntime.RegistryClient"/> to reach a Registry in another region.</summary>
    private static readonly HttpClient RegroupHttp = RegroupClient();

    private static HttpClient RegroupClient()
    {
        HttpClient client = ClusterHttp.Client(TimeSpan.FromSeconds(60));
        ClusterRuntime.AuthorizeRegistryClient(client);
        return client;
    }

    /// <summary>
    /// Off the game thread (SE-3102, UnitLifecycle's <c>AnswerLost</c>): sends a regroup until the Registry answers it.
    /// One without an answer (a timeout, a lost connection, a 5xx) may have been applied. The same request again, with
    /// the same stamps, finds that done and gets the answer. A new plan can't repeat it: a ship that docked and left
    /// again meanwhile is in none, so the node would simulate a unit the Registry has ended, which no save takes. The
    /// units in it stay in <see cref="Regrouping"/> until then, and the node starts no other regroup. A refusal ends
    /// it, also the one for a node that is not live at the epoch of the request. A stop waits for it no longer than
    /// for its final saves (<see cref="FinalSavesWritten"/>).
    /// </summary>
    private static string PostRegroup(string body, string why)
    {
        string url =
            Environment.GetEnvironmentVariable("CLUSTER_GATEWAY_REGISTRY")?.TrimEnd('/')
            + "/registry/units/regroup?node="
            + Uri.EscapeDataString(NodeId)
            + "&epoch="
            + Interlocked
                .Read(ref ClusterRuntime.RegistryNodeEpoch)
                .ToString(CultureInfo.InvariantCulture);
        while (true)
        {
            string lost;
            try
            {
                using HttpResponseMessage response = RegroupHttp
                    .PostAsync(url, new StringContent(body, Encoding.UTF8, "application/json"))
                    .GetAwaiter()
                    .GetResult();
                string answer = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if (UnitFaults.Take(ref UnitFaults.DropRegroup))
                    throw new HttpRequestException("test fault: the answer is lost");
                if (response.IsSuccessStatusCode)
                    return answer;
                lost = (int)response.StatusCode + " " + answer.Trim();
                if ((int)response.StatusCode < 500)
                    throw new InvalidOperationException(lost);
            }
            catch (Exception exception)
                when (exception is HttpRequestException or OperationCanceledException)
            {
                lost = exception.Message;
            }
            Interlocked.Increment(ref m_regroupErrors);
            m_lastRegroupError = lost;
            Log("unit pass (" + why + ") has no answer, sent again: " + lost);
            Thread.Sleep(RegroupRetryMs);
        }
    }

    /// <summary>Game thread: the Registry took the regroup; the node's labels and unit states follow it.</summary>
    private static void ApplyRegroup(
        UnitRegroupPlanner.Plan plan,
        List<(
            long Unit,
            long Epoch,
            long[] Grids,
            MyObjectBuilder_EntityBase[] Entities,
            string PluginStates,
            long[] From
        )> parts,
        Dictionary<long, long> created,
        string why
    )
    {
        m_refusedRetryMs = RefusedRetryMs;
        foreach ((long unit, long epoch) in created)
        {
            UnitService.Created(unit, epoch);
            Held[unit] = epoch;
        }
        foreach (var part in parts)
        {
            UnitService.SetUnitGrids(part.Unit, part.Grids);
            LostUnseen.TryRemove(part.Unit, out _);
            LastSavedMs[part.Unit] = Environment.TickCount64;
            if (UnitSaveStates.TryGetValue(part.Unit, out UnitSaveState state))
                state.Saved = null;
        }
        foreach (long unit in plan.Ended)
        {
            UnitService.Forget(unit);
            LostUnseen.TryRemove(unit, out _);
            Held.Remove(unit);
            UnitSaveStates.Remove(unit);
            LastSavedMs.TryRemove(unit, out _);
            Places.TryRemove(unit, out _);
            foreach (KeyValuePair<long, long> adopted in Adopted)
                if (adopted.Value == unit)
                    Adopted.TryRemove(adopted.Key, out _);
        }
        Interlocked.Increment(ref m_regroups);
        Interlocked.Add(ref m_unitsCreated, plan.Created.Length);
        Interlocked.Add(ref m_unitsChanged, plan.Changed.Length);
        Interlocked.Add(ref m_unitsEnded, plan.Ended.Length);
        Log(
            "unit pass: "
                + why
                + " ("
                + string.Join(
                    "; ",
                    parts.Select(part => part.Unit + ": " + string.Join(",", part.Grids))
                )
                + ")"
        );
        EndRegroup(plan);
        // A grid docked or new since the plan waits for the next pass, right away.
        m_nextLifecycleMs = 0;
    }

    private static void EndRegroup(UnitRegroupPlanner.Plan plan)
    {
        foreach (long unit in plan.Touched.Concat(plan.Created))
            Regrouping.TryRemove(unit, out _);
        Volatile.Write(ref m_regrouping, 0);
        // A closed grid the node no longer counts in that unit (the unit ended or changed) is done with.
        foreach (KeyValuePair<long, long> gone in GameClosed)
            if (UnitService.UnitOf(gone.Key) != gone.Value)
                GameClosed.TryRemove(gone);
    }

    // ------------------------------------------------------------------ loose entities

    /// <summary>A loose entity: no grid, no character.</summary>
    internal static bool IsLooseEntity(MyEntity entity) =>
        IsItemOrBag(entity) || entity is MyMeteor or MyMissile;

    /// <summary>The body a player's session controls: never closed with its unit (the session would lose it).</summary>
    private static bool IsControlledBody(MyEntity entity) =>
        entity is MyCharacter character
        && MySession.Static.Players.GetControllingPlayer(character) != null;

    /// <summary>Loose entities that may be saved with a unit: a meteor or missile is gone in seconds.</summary>
    private static bool KeepsLoose(MyEntity entity) =>
        (IsItemOrBag(entity) || entity is MyCharacter { IsDead: false, Parent: null })
        // SE-3032: a ghost character is another node's body.
        && !GhostCharacters.IsGhost(entity);

    private static UnitRegroupPlanner.LooseKind KindOf(MyEntity entity) =>
        entity switch
        {
            // SE-3072: a destroyed container's loot bag counts as one, the game clears both away.
            MyFloatingObject or MyCargoContainerInventoryBagEntity => UnitRegroupPlanner
                .LooseKind
                .Floating,
            MyInventoryBagEntity => UnitRegroupPlanner.LooseKind.Bag,
            MyCharacter => UnitRegroupPlanner.LooseKind.LoneBody,
            _ => UnitRegroupPlanner.LooseKind.Transient,
        };

    /// <summary>The far riders each unit simulated here reported to the Registry last.</summary>
    private static readonly ConcurrentDictionary<long, string> ReportedRiders = new();

    /// <summary>Units whose far riders the Registry refused or didn't get, with when to try again: once a minute,
    /// logged once until it succeeds.</summary>
    private static readonly ConcurrentDictionary<long, DateTime> RidersRetry = new();

    /// <summary>SE-3227: units whose riders the Registry has as they are here, so it needs no margin around the unit for
    /// bags it doesn't know (<see cref="UnitPlace"/>.BagsTold).</summary>
    private static readonly ConcurrentDictionary<long, bool> RidersTold = new();

    /// <summary>Save standing bodies with their carrier, including online players so a node kill restores body
    /// and ship from the same save. Seated pilots are in their cockpit builders. The Registry saves lone bodies.
    /// Floating objects and bags ride the nearest unit. Report far riders to the Registry.</summary>
    private static void AdoptLoose()
    {
        List<(long Unit, Vector3D Center, double Radius)> units = Places
            .Select(pair =>
                (
                    pair.Key,
                    new Vector3D(pair.Value.X, pair.Value.Y, pair.Value.Z),
                    pair.Value.Radius
                )
            )
            .ToList();
        HashSet<long> alive = new HashSet<long>();
        Dictionary<long, List<(double X, double Y, double Z)>> far =
            new Dictionary<long, List<(double X, double Y, double Z)>>();
        double looseMeters = ClusterConfig.GetInt("unit.looseMeters");
        foreach (MyEntity entity in MyEntities.GetEntities())
        {
            if (!KeepsLoose(entity) || entity.MarkedForClose || !entity.Save)
                continue;
            Vector3D at = entity.PositionComp.GetPosition();
            if (entity is MyCharacter body)
            {
                // Review finding 3: SE-2940's one rule for aboard.
                long carrier = CharacterUnits.CarrierOf(body);
                if (
                    UnitRegroupPlanner.Ride(
                        carrier != 0
                            ? UnitRegroupPlanner.LooseKind.CarriedBody
                            : UnitRegroupPlanner.LooseKind.LoneBody,
                        0,
                        0,
                        looseMeters
                    ) != UnitRegroupPlanner.LooseRide.Near
                )
                    continue;
                Adopted[entity.EntityId] = carrier;
                alive.Add(entity.EntityId);
                continue;
            }
            (long Unit, Vector3D Center, double Radius) nearest =
                units.Count == 0
                    ? (0, at, 0)
                    : units.MinBy(unit => Vector3D.DistanceSquared(unit.Center, at));
            UnitRegroupPlanner.LooseRide ride = UnitRegroupPlanner.Ride(
                KindOf(entity),
                units.Count == 0 ? double.PositiveInfinity : Vector3D.Distance(nearest.Center, at),
                nearest.Radius,
                looseMeters
            );
            if (ride is not (UnitRegroupPlanner.LooseRide.Near or UnitRegroupPlanner.LooseRide.Far))
                continue;
            Adopted[entity.EntityId] = nearest.Unit;
            alive.Add(entity.EntityId);
            if (
                UnitRegroupPlanner.IsRider(
                    KindOf(entity),
                    Vector3D.Distance(nearest.Center, at),
                    nearest.Radius
                )
            )
            {
                if (!far.TryGetValue(nearest.Unit, out var list))
                    far[nearest.Unit] = list = new List<(double X, double Y, double Z)>();
                list.Add((at.X, at.Y, at.Z));
            }
        }
        foreach (long id in Adopted.Keys)
            if (!alive.Contains(id))
                Adopted.TryRemove(id, out _);
        ReportFarRiders(far);
    }

    /// <summary>Game thread: a body aboard <paramref name="unit"/> left its items in a bag. The bag gets its unit now
    /// instead of at the next pass, and both units are saved next. A crash before that brings back the body from the
    /// older save; one between the saves of two units can bring back both or neither.</summary>
    internal static void SaveWithBags(long unit, long owner)
    {
        AdoptLoose();
        if (unit != 0)
            CarrierChanged(unit);
        foreach ((long id, long bagUnit) in Adopted)
            if (
                MyEntities.GetEntityById(id) is MyInventoryBagEntity bag
                && bag.OwnerIdentityId == owner
            )
                CarrierChanged(bagUnit);
    }

    /// <summary>Game thread: tells the Registry each unit's far riders when they changed
    /// (<c>POST /registry/units/riders</c>), off the game thread.</summary>
    private static void ReportFarRiders(Dictionary<long, List<(double X, double Y, double Z)>> far)
    {
        foreach (long unit in Places.Keys.Concat(ReportedRiders.Keys).Distinct().ToArray())
        {
            if (!Places.ContainsKey(unit) && !far.ContainsKey(unit))
            {
                // No longer simulated here: its new owner or its last save speaks for it now.
                ReportedRiders.TryRemove(unit, out _);
                RidersRetry.TryRemove(unit, out _);
                RidersTold.TryRemove(unit, out _);
                continue;
            }
            double[][] riders = UnitRegroupPlanner.FarRiders(
                far.TryGetValue(unit, out var list) ? list : []
            );
            string json = JsonSerializer.Serialize(riders);
            // The first report goes out even when it is empty: it replaces a former owner's (SE-3227).
            if (
                ReportedRiders.TryGetValue(unit, out string sent) && json == sent
                || RidersRetry.TryGetValue(unit, out DateTime retry) && DateTime.UtcNow < retry
            )
                continue;
            ReportedRiders[unit] = json;
            RidersTold.TryRemove(unit, out _);
            // The owner check is by node epoch, like the regroup's (SE-2940 found every report refused with the
            // unit's epoch).
            long nodeEpoch = Volatile.Read(ref ClusterRuntime.RegistryNodeEpoch);
            RegistryWrite(() => SendFarRiders(unit, nodeEpoch, json));
        }
    }

    private static void SendFarRiders(long unit, long nodeEpoch, string json)
    {
        try
        {
            string gateway = Environment
                .GetEnvironmentVariable("CLUSTER_GATEWAY_REGISTRY")
                ?.TrimEnd('/');
            using HttpResponseMessage response = ClusterRuntime
                .RegistryClient.PostAsync(
                    gateway
                        + "/registry/units/riders?unit="
                        + unit.ToString(CultureInfo.InvariantCulture)
                        + "&node="
                        + Uri.EscapeDataString(NodeId)
                        + "&epoch="
                        + nodeEpoch.ToString(CultureInfo.InvariantCulture),
                    new StringContent(json, Encoding.UTF8, "application/json")
                )
                .GetAwaiter()
                .GetResult();
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(((int)response.StatusCode).ToString());
            // Unless newer riders wait to be sent.
            if (ReportedRiders.TryGetValue(unit, out string sent) && sent == json)
                RidersTold[unit] = true;
            if (RidersRetry.TryRemove(unit, out _))
                Log("unit " + unit + ": far riders reported again");
        }
        catch (Exception exception)
        {
            // Sent again in a minute, an empty list too; logged once until it goes through.
            ReportedRiders[unit] = "unsent";
            bool first = !RidersRetry.ContainsKey(unit);
            RidersRetry[unit] = DateTime.UtcNow.AddMinutes(1);
            if (first)
                Log(
                    "unit "
                        + unit
                        + ": far riders not reported, retrying once a minute: "
                        + exception.Message
                );
        }
    }

    /// <summary>Game thread: the loose entities <paramref name="unit"/> adopted, live.</summary>
    private static List<MyEntity> LooseOf(long unit) =>
        Adopted
            .Where(pair => pair.Value == unit)
            .Select(pair => MyEntities.GetEntityById(pair.Key))
            .Where(entity => entity != null && !entity.MarkedForClose && KeepsLoose(entity))
            .ToList();

    /// <summary>Game thread: the builders of the loose entities <paramref name="unit"/> adopted, for its save. A park
    /// leaves out the bodies a session controls (<paramref name="controlled"/> false): they stay live here.</summary>
    internal static MyObjectBuilder_EntityBase[] CaptureLoose(long unit, bool controlled = true)
    {
        if (!LifecycleOn)
            return Array.Empty<MyObjectBuilder_EntityBase>();
        List<MyObjectBuilder_EntityBase> builders = new List<MyObjectBuilder_EntityBase>();
        foreach (MyEntity entity in LooseOf(unit).Where(x => controlled || !IsControlledBody(x)))
            try
            {
                if (entity.GetObjectBuilder() is { } builder)
                    builders.Add(builder);
            }
            catch (Exception exception)
            {
                Log(
                    "loose entity "
                        + entity.EntityId
                        + " of unit "
                        + unit
                        + " not saved: "
                        + exception.Message
                );
            }
        return builders.ToArray();
    }

    /// <summary>Game thread: a parked unit takes its loose entities with it, but not a body a player's session controls:
    /// that stays live here (alone now, with a Registry save of its own), and the parked state is without it.</summary>
    private static void CloseLoose(long unit)
    {
        List<MyEntity> loose = LooseOf(unit).Where(entity => !IsControlledBody(entity)).ToList();
        foreach (MyEntity entity in loose)
            Adopted.TryRemove(entity.EntityId, out _);
        CloseNow(loose);
    }

    /// <summary>Game thread: the loose entities of a unit's save that are not on the node yet.</summary>
    private static int BuildLoose(
        long unit,
        IEnumerable<MyObjectBuilder_EntityBase> loose,
        long savedTicks = 0
    )
    {
        int built = 0;
        // SE-1976 on units: a body keeps the helmet its builder carries, not the Registry's record of it.
        CharacterRegistryService.NoteHandedOver(loose);
        foreach (
            MyObjectBuilder_EntityBase builder in loose ?? Array.Empty<MyObjectBuilder_EntityBase>()
        )
        {
            if (MyEntities.EntityExists(builder.EntityId))
                continue;
            ProtectStart(new[] { builder });
            try
            {
                if (MyEntities.CreateFromObjectBuilderAndAdd(builder, fadeIn: false) is { } entity)
                {
                    Adopted[entity.EntityId] = unit;
                    built++;
                    if (builder is MyObjectBuilder_Character body)
                        ContractLedger.CharacterBuilt(body, savedTicks);
                }
            }
            catch (Exception exception)
            {
                Log(
                    "loose entity "
                        + builder.EntityId
                        + " of unit "
                        + unit
                        + " not built: "
                        + exception.Message
                );
            }
        }
        return built;
    }

    // ------------------------------------------------------------------ resume clean-ups

    /// <summary>
    /// Game thread: the clean-ups for a unit built from a copy (its auto-save, its stopped
    /// or parked state): a pilot whose body is already on the node leaves its seat (a duplicate body otherwise), a
    /// seat's stray character goes, and a grid now counted in another unit here is left out (a stale member).
    /// Returns the builders to build. Without <paramref name="pilots"/> the seats stay as they are.
    /// </summary>
    private static MyObjectBuilder_CubeGrid[] CleanResume(
        long unit,
        MyObjectBuilder_CubeGrid[] builders,
        bool pilots = true
    )
    {
        if (builders == null)
            return null;
        ulong scope = unchecked((ulong)unit);
        List<MyObjectBuilder_CubeGrid> kept = new List<MyObjectBuilder_CubeGrid>();
        foreach (MyObjectBuilder_CubeGrid builder in builders)
        {
            long other = UnitService.UnitOf(builder.EntityId);
            if (other != 0 && other != unit && LiveGrid(builder.EntityId) != null)
            {
                Log(
                    "unit "
                        + unit
                        + ": grid "
                        + builder.EntityId
                        + " of its copy is live here in unit "
                        + other
                        + ": left out (stale member)"
                );
                continue;
            }
            kept.Add(builder);
        }
        if (!pilots)
            return kept.ToArray();
        PartitionPersistence.StripPilots(
            scope,
            kept,
            // Only a stale online pilot, whose body is live here already: a logged-off pilot has no live body and
            // stays seated, it is the player's body (SE-2940).
            pilot => MyEntities.GetEntityById(pilot) is MyCharacter { MarkedForClose: false },
            "is already live on this node (unit resume, SE-2939)"
        );
        PartitionPersistence.StripOrphanSeatCharacters(scope, kept);
        return kept.ToArray();
    }

    /// <summary>Game thread, SE-3085: the living bodies in the unit's seats now, in the grids that a rebuild closes.</summary>
    private static List<(long Seat, MyCharacter Body)> SeatedIn(
        MyObjectBuilder_CubeGrid[] builders
    ) =>
        builders
            .SelectMany(grid => grid.CubeBlocks)
            .OfType<Sandbox.Common.ObjectBuilders.MyObjectBuilder_Cockpit>()
            .Select(seat =>
                (seat.EntityId, (MyEntities.GetEntityById(seat.EntityId) as MyCockpit)?.Pilot)
            )
            .Where(seat =>
                seat.Pilot is { MarkedForClose: false, IsDead: false }
                && !GhostCharacters.IsGhost(seat.Pilot)
            )
            .ToList();

    /// <summary>
    /// Game thread, SE-3085: a unit was built again here. Closing its old grids put the bodies beside their seats, and
    /// <see cref="CleanResume"/> took their copies out of the builders. They sit down again in the seats built now. Left
    /// standing, a pilot loses the ship, and its client is shown next to nothing for some seconds. A body stays where it
    /// is when its seat is gone or taken.
    /// A client that has to get the grid anew loses the standing body first and gets it back in its seat, as at a flip.
    /// With the body still there, the game client controls a seat whose grid isn't in its scene yet, and crashes: its HUD
    /// reads the power system the grid doesn't have.
    /// </summary>
    private static void SeatAgain(long unit, List<(long Seat, MyCharacter Body)> seated)
    {
        foreach ((long id, MyCharacter body) in seated)
        {
            if (
                body.MarkedForClose
                || body.IsDead
                || body.Parent is MyCockpit
                || MyEntities.GetEntityById(id) is not MyCockpit { Pilot: null } seat
            )
                continue;
            int resent = 0;
            if (
                MyMultiplayer.Static?.ReplicationLayer is MyReplicationServer server
                && MyExternalReplicable.FindByObject(body) is IMyReplicable character
            )
            {
                IMyReplicable grid = MyExternalReplicable.FindByObject(seat.CubeGrid);
                server.RemoveForClients(
                    character,
                    client =>
                    {
                        if (
                            !client.HasReplicable(character)
                            || grid != null && client.IsReplicableReady(grid)
                        )
                            return false;
                        resent++;
                        return true;
                    },
                    true
                );
            }
            seat.AttachPilot(body, seat.m_sitAnimation);
            Log(
                "unit "
                    + unit
                    + ": body "
                    + body.EntityId
                    + (seat.Pilot == body ? " sits" : " could not sit down")
                    + " again in seat "
                    + id
                    + ", "
                    + resent
                    + " clients get it with the grid"
            );
        }
    }

    /// <summary>Off the game thread: a unit is built only once this node has the World Authority's identities, for the
    /// bodies aboard. After a cluster start units can load before the list arrives.</summary>
    private static async Task AwaitIdentities(long unit, Func<bool> wanted)
    {
        long started = Environment.TickCount64;
        bool waited = false;
        while (!await OnGameThread(() => MyPlayerCollectionPatch.IdentitiesKnown || !wanted()))
        {
            waited = true;
            await Task.Delay(50);
        }
        if (waited)
            Log(
                "unit "
                    + unit
                    + " waited "
                    + (Environment.TickCount64 - started)
                    + " ms for the identities"
            );
    }

    /// <summary>
    /// Off the game thread: waits for the voxel edits around the copy the unit will be built from, for as long as
    /// <paramref name="wanted"/> (the unit is still this node's to build). It holds no thread, and other units resume
    /// meanwhile.
    /// </summary>
    /// <param name="own">The unit ran here until its copy was taken.</param>
    /// <param name="make">Make the asteroids around it first. Not for a unit that was only stopped: it goes on at once, as
    /// if it had never stopped.</param>
    private static async Task AwaitVoxelFence(
        long unit,
        Func<(BoundingSphereD At, bool Static)[]> grids,
        bool own,
        bool make,
        Func<bool> wanted
    )
    {
        if (!LifecycleOn || VoxelJournalService.Instance is not { } voxels)
            return;
        (BoundingSphereD At, bool Static)[] at = await OnGameThread(grids);
        // The game makes no asteroid for a static grid, so none appears around it at its start either.
        BoundingSphereD[] moving = make
            ? at.Where(grid => !grid.Static).Select(grid => grid.At).ToArray()
            : [];
        while (
            voxels.Checking && !await OnGameThread(() => VoxelJournalService.MakeAsteroids(moving))
        )
            await Task.Delay(20);
        VoxelJournalService.RecoveryFence fence = await OnGameThread(() =>
            voxels.BeginRecoveryFence(unit, at.Select(grid => grid.At), own)
        );
        if (fence == null)
            return;
        long started = Environment.TickCount64;
        // Setting voxel.fenceSeconds to 0 also ends the waits that are running. Edits are applied every 250 ms. An
        // asteroid made for this unit stays only while a tracker covers it or it has edits, so each round makes it anew.
        try
        {
            while (
                !await OnGameThread(() =>
                    !wanted()
                    || !voxels.Checking
                    || VoxelJournalService.MakeAsteroids(moving) && fence.Ready()
                )
            )
                await Task.Delay(250);
        }
        finally
        {
            Post(() => voxels.EndRecoveryFence(unit));
        }
        Log(
            "unit "
                + unit
                + " waited "
                + (Environment.TickCount64 - started)
                + " ms for the voxel fence"
        );
    }

    /// <summary>Off the game thread: what <paramref name="read"/> returns there, its exception included.</summary>
    private static Task<T> OnGameThread<T>(Func<T> read)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            try
            {
                done.SetResult(read());
            }
            catch (Exception exception)
            {
                done.SetException(exception);
            }
        });
        return done.Task;
    }

    private static (BoundingSphereD At, bool Static) BoundsOf(MyObjectBuilder_CubeGrid builder) =>
        (SphereOf(builder), builder.IsStatic && !HasPilot(builder));

    private static bool HasPilot(MyObjectBuilder_CubeGrid builder) =>
        builder.CubeBlocks?.Any(block =>
            block is Sandbox.Common.ObjectBuilders.MyObjectBuilder_Cockpit { Pilot: not null }
        ) == true;

    /// <summary>The grids of a copy with its loose entities. A static grid with a body or items aboard counts as moving:
    /// the game makes asteroids around those, and what is in a tunnel of the base would be inside the rock.</summary>
    private static (BoundingSphereD At, bool Static)[] BoundsOf(
        MyObjectBuilder_CubeGrid[] builders,
        MyObjectBuilder_EntityBase[] loose
    ) =>
        (builders ?? [])
            .Select(BoundsOf)
            .Select(grid => (grid.At, grid.Static && loose is not { Length: > 0 }))
            .ToArray();

    /// <summary>A grid builder's bounds: its position and the farthest block from it.</summary>
    private static BoundingSphereD SphereOf(MyObjectBuilder_CubeGrid builder)
    {
        Vector3D center = builder.PositionAndOrientation?.Position ?? Vector3D.Zero;
        double size = builder.GridSizeEnum == MyCubeSize.Large ? 2.5 : 0.5;
        double radius = size;
        foreach (
            MyObjectBuilder_CubeBlock block in builder.CubeBlocks
                ?? new List<MyObjectBuilder_CubeBlock>()
        )
            radius = Math.Max(radius, ((Vector3D)(Vector3I)block.Min).Length() * size + 2 * size);
        return new BoundingSphereD(center, radius);
    }

    internal static object LifecycleStatus() =>
        new
        {
            on = LifecycleOn,
            regroups = Interlocked.Read(ref m_regroups),
            errors = Interlocked.Read(ref m_regroupErrors),
            lastError = m_lastRegroupError,
            created = Interlocked.Read(ref m_unitsCreated),
            changed = Interlocked.Read(ref m_unitsChanged),
            ended = Interlocked.Read(ref m_unitsEnded),
            grantsGivenBack = Interlocked.Read(ref m_grantsGivenBack),
            newGrids = UnitService.NewGrids().Length,
            regrouping = Regrouping.Keys.ToArray(),
            adoptedLoose = Adopted.Count,
            looseSent = m_looseSent,
            looseArrived = m_looseArrived,
        };
}
