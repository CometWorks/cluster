using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace ClusterPlugin;

/// <summary>
/// SE-2851: the node's side of unit ownership (Docs/GhostGrids.md, "Unit ownership"). It holds a
/// <see cref="UnitNodeState"/> per unit this node has heard of, reports them on the liveness heartbeat and applies the
/// Registry's answer: a grant taken starts the shadow stream to its target, a decision that ends it stops the stream,
/// and a shadow whose grant ended is downgraded to a plain ghost.
/// </summary>
internal static class UnitService
{
    private static readonly Dictionary<long, UnitNodeState> States = new();
    private static readonly object Lock = new();

    /// <summary>SE-2852: the role changes of each unit with their wall time, for the rig's "one simulating node".</summary>
    private static readonly Dictionary<long, List<(long WallMs, string Role, long Epoch)>> History =
        new();

    /// <summary>SE-2852: the grids of the units this node simulates or holds stopped, by grid id
    /// (<see cref="IsUnitGrid"/>).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<
        long,
        long
    > UnitGridIds = new();

    /// <summary>SE-2939: the same by unit (the node's labels of the UnitLifecycle model), replaced whole.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<
        long,
        long[]
    > GridsByUnit = new();

    /// <summary>SE-2939: grids that appeared on this node (built, pasted, spawned, split off) and have no unit yet,
    /// with the wall time they were first seen. The unit pass gives them one.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<
        long,
        long
    > NewGridIds = new();

    /// <summary>Any thread: this node has heard of a unit or holds a new grid (a plain field read, for the ghost tick's
    /// early out).</summary>
    internal static bool HasUnits => States.Count > 0 || !NewGridIds.IsEmpty;

    /// <summary>Any thread: <paramref name="entity"/> is a grid of a unit, or a new grid waiting for one (SE-2939).</summary>
    internal static bool IsUnitGrid(long entity) =>
        !UnitGridIds.IsEmpty && UnitGridIds.ContainsKey(entity)
        || !NewGridIds.IsEmpty && NewGridIds.ContainsKey(entity);

    /// <summary>Any thread (SE-2891): the unit <paramref name="entity"/> is a grid of, 0 for none.</summary>
    internal static long UnitOf(long entity) =>
        !UnitGridIds.IsEmpty && UnitGridIds.TryGetValue(entity, out long unit) ? unit : 0;

    /// <summary>Any thread (SE-2939): the grid ids this node counts in <paramref name="unit"/>.</summary>
    internal static long[] GridIdsOf(long unit) =>
        GridsByUnit.TryGetValue(unit, out long[] grids) ? grids : Array.Empty<long>();

    /// <summary>Game thread: the grids of <paramref name="unit"/> now, replacing what it had.</summary>
    internal static void SetUnitGrids(long unit, IEnumerable<long> grids)
    {
        HashSet<long> now = grids.ToHashSet();
        if (GridsByUnit.TryGetValue(unit, out long[] before))
            foreach (long grid in before)
                if (!now.Contains(grid))
                    ((ICollection<KeyValuePair<long, long>>)UnitGridIds).Remove(
                        new KeyValuePair<long, long>(grid, unit)
                    );
        foreach (long grid in now)
        {
            // A grid moves between units only by a regroup: the unit it leaves loses it here.
            if (UnitGridIds.TryGetValue(grid, out long other) && other != unit)
                if (GridsByUnit.TryGetValue(other, out long[] others))
                    GridsByUnit[other] = others.Where(id => id != grid).ToArray();
            UnitGridIds[grid] = unit;
            NewGridIds.TryRemove(grid, out _);
        }
        if (now.Count == 0)
            GridsByUnit.TryRemove(unit, out _);
        else
            GridsByUnit[unit] = now.ToArray();
    }

    /// <summary>Any thread (SE-2939): a grid appeared without a unit.</summary>
    internal static void MarkNew(long grid) =>
        NewGridIds.TryAdd(grid, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    /// <summary>SE-2939: the new grids waiting for a unit.</summary>
    internal static long[] NewGrids() => NewGridIds.Keys.ToArray();

    internal static void ForgetNew(long grid) => NewGridIds.TryRemove(grid, out _);

    /// <summary>SE-2939: the Registry made <paramref name="unit"/> for this node at <paramref name="epoch"/> (a regroup):
    /// the node owns it as if it had heard the decision.</summary>
    internal static void Created(long unit, long epoch) =>
        Change(unit, state => state.OnDecision(epoch, Self, Self, mayDrop: true));

    /// <summary>SE-2939: the unit's row ended (merged into another, or its last grid gone): the node forgets it.</summary>
    internal static void Forget(long unit)
    {
        lock (Lock)
        {
            if (States.Remove(unit, out UnitNodeState state))
                GhostGrids.Log(
                    "unit " + unit + " " + state.Role + " -> ended at epoch " + state.Epoch
                );
            if (GridsByUnit.TryRemove(unit, out long[] grids))
                foreach (long grid in grids)
                    ((ICollection<KeyValuePair<long, long>>)UnitGridIds).Remove(
                        new KeyValuePair<long, long>(grid, unit)
                    );
        }
    }

    /// <summary>Runs <paramref name="change"/> on the unit's state under the lock, and records a role change.</summary>
    private static T Change<T>(long unit, Func<UnitNodeState, T> change)
    {
        lock (Lock)
        {
            UnitNodeState state = Get(unit);
            (string role, long epoch) = (state.Role, state.Epoch);
            T result = change(state);
            Record(state, role, epoch);
            return result;
        }
    }

    private static void Record(UnitNodeState state, string role, long epoch)
    {
        if (state.Role == role && state.Epoch == epoch)
            return;
        if (!History.TryGetValue(state.Unit, out var list))
            History[state.Unit] = list = new();
        list.Add((DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), state.Role, state.Epoch));
        if (list.Count > 64)
            list.RemoveAt(0);
        GhostGrids.Log(
            "unit " + state.Unit + " " + role + " -> " + state.Role + " at epoch " + state.Epoch
        );
    }

    internal static bool MayAck(long unit, long grant)
    {
        lock (Lock)
            return States.TryGetValue(unit, out UnitNodeState state) && state.MayAck(grant);
    }

    internal static bool MayStart(long unit, long grant)
    {
        lock (Lock)
            return States.TryGetValue(unit, out UnitNodeState state) && state.MayStart(grant);
    }

    internal static bool Stop(long unit, long grant) => Change(unit, state => state.Stop(grant));

    internal static bool OnEnd(long unit, long grant) => Change(unit, state => state.OnEnd(grant));

    internal static bool OnStarted(long unit, long grant, bool saved) =>
        Change(unit, state => state.OnStarted(grant, saved));

    internal static void Abandon(long unit) =>
        Change(
            unit,
            state =>
            {
                state.Abandon();
                return true;
            }
        );

    /// <summary>A stopped source or a shadow without an end marker asks the Registry who owns the unit. False when it
    /// asks already, and in any other role (SE-3444): the heartbeat thread makes a stopped source the owner again before
    /// the game thread drops its stopped copy. A question asked in between stayed set, and ended the next grant.</summary>
    internal static bool SetQuery(long unit)
    {
        lock (Lock)
        {
            if (
                !States.TryGetValue(unit, out UnitNodeState state)
                || state.Query
                || state.Role is not (UnitNodeState.Stopped or UnitNodeState.Shadow)
            )
                return false;
            state.Query = true;
            GhostGrids.Log("unit " + unit + " asks the Registry who owns it (" + state.Role + ")");
            return true;
        }
    }

    /// <summary>The grant this node took as the unit's owner and its target; (0, null) without one.</summary>
    internal static (long Grant, string Target) FlipOf(long unit)
    {
        lock (Lock)
            return States.TryGetValue(unit, out UnitNodeState state)
                ? (state.FlipGrant, state.FlipTarget)
                : (0, null);
    }

    /// <summary>
    /// Any thread, SE-2996: the answer of the <c>CometWorks.Cluster.IsFrozen</c> mark that plugins read before they
    /// store, remove, move or put to sleep a grid: true for a grid of a unit this node does not act on
    /// (<see cref="UnitNodeState.Acts"/>: a ghost or shadow of another node's unit, a unit stopped, parked or granted
    /// away) and for any other ghost. False for a grid of a unit simulated here, a new grid no unit has yet and an id
    /// that is no grid here. Two lock-free map reads, then a map read under the unit lock for a unit's grid; nothing
    /// is allocated.
    /// </summary>
    internal static bool Frozen(long grid)
    {
        if (GhostGrids.IsGhostGrid(grid))
            return true;
        long unit = UnitOf(grid);
        if (unit == 0)
            return false;
        lock (Lock)
            return !(States.TryGetValue(unit, out UnitNodeState state) && state.Acts);
    }

    /// <summary>The role and its epoch; ghost and 0 when the node never heard of the unit.</summary>
    internal static (string Role, long Epoch) StateOf(long unit)
    {
        lock (Lock)
            return States.TryGetValue(unit, out UnitNodeState state)
                ? (state.Role, state.Epoch)
                : (UnitNodeState.Ghost, 0);
    }

    internal static bool IsParking(long unit, long unload)
    {
        lock (Lock)
            return States.TryGetValue(unit, out UnitNodeState state)
                && state.Role == UnitNodeState.Parked
                && state.Unload == unload;
    }

    private static string Self => Environment.GetEnvironmentVariable("CLUSTER_NODE_ID") ?? "node";

    private static UnitNodeState Get(long unit)
    {
        if (!States.TryGetValue(unit, out UnitNodeState state))
            States[unit] = state = new UnitNodeState(unit);
        return state;
    }

    internal static bool MayShadow(long unit, long grant)
    {
        lock (Lock)
            return !States.TryGetValue(unit, out UnitNodeState state)
                || state.Role is UnitNodeState.Ghost or UnitNodeState.Shadow
                    && state.MayShadow(grant);
    }

    /// <summary>Game thread: a shadow state of <paramref name="grant"/> arrived; true when this node may hold it.</summary>
    internal static bool OnShadowState(long unit, long grant, long stamp, long held) =>
        Change(unit, state => state.OnDelta(grant, stamp, held));

    /// <summary>SE-2893: true while this node simulates <paramref name="unit"/> at <paramref name="epoch"/>.</summary>
    internal static bool Simulates(long unit, long epoch)
    {
        lock (Lock)
            return States.TryGetValue(unit, out UnitNodeState state)
                && state.Role == UnitNodeState.Sim
                && state.Epoch == epoch;
    }

    /// <summary>The units this node simulates, optionally including units waiting for the game thread to park their grids.</summary>
    internal static List<(long Unit, long Epoch)> Owned(bool includeParking = false)
    {
        lock (Lock)
            return States
                .Values.Where(state =>
                    state.Role == UnitNodeState.Sim
                    || (
                        includeParking
                        && state.Role == UnitNodeState.Parked
                        && GridsByUnit.ContainsKey(state.Unit)
                    )
                )
                .Select(state => (state.Unit, state.Epoch))
                .ToList();
    }

    /// <summary>Any thread: the units this node parks whose parked state is not saved yet: the Registry's newest save of
    /// them is an older one.</summary>
    internal static List<long> UnsavedParks()
    {
        lock (Lock)
            return States
                .Values.Where(state =>
                    state.Role == UnitNodeState.Parked && !GhostGrids.ParkedSaved(state.Unit)
                )
                .Select(state => state.Unit)
                .ToList();
    }

    /// <summary>Any thread (SE-2945): how many grids this node counts in <paramref name="unit"/>.</summary>
    internal static int GridCountOf(long unit) => UnitGridIds.Count(pair => pair.Value == unit);

    /// <summary>The heartbeat's Units field (the Registry's UnitReport), or null with nothing to report.</summary>
    internal static object[] Reports()
    {
        lock (Lock)
        {
            List<object> reports = new();
            foreach (UnitNodeState state in States.Values)
                if (state.Report() is { } report)
                    reports.Add(
                        new
                        {
                            state.Unit,
                            report.Role,
                            report.Epoch,
                            report.Handled,
                            report.Query,
                            report.Abandoned,
                            NoCopy = report.Role == UnitNodeState.Sim
                                && GhostGrids.NoCopy(state.Unit, report.Epoch),
                            Answer = report.Answer is { } answer
                                ? new
                                {
                                    answer.Grant,
                                    answer.Started,
                                    answer.Shadow,
                                }
                                : null,
                            Place = report.Role == UnitNodeState.Sim
                            && GhostGrids.PlaceOf(state.Unit) is { } place
                                ? new
                                {
                                    place.X,
                                    place.Y,
                                    place.Z,
                                    place.Radius,
                                    place.Aboard,
                                    place.Fast,
                                    place.Speed,
                                    place.LoadUs,
                                    place.Box,
                                    // A moving unit pairs with none: its grid boxes would only fill the heartbeat.
                                    GridBoxes = place.AtRest ? place.GridBoxes : null,
                                    place.AtRest,
                                    place.Static,
                                    place.BlockedBy,
                                    place.StayHome,
                                    place.BagsTold,
                                    place.Keep,
                                    ViewGrids = GridIdsOf(state.Unit),
                                }
                                : null,
                            Offer = report.Offer is { } offer
                            && System.Threading.Volatile.Read(ref UnitFaults.HoldOffer) == 0
                                ? new { offer.Unload, offer.Stamp }
                                : null,
                        }
                    );
            return reports.Count == 0 ? null : reports.ToArray();
        }
    }

    /// <summary>Heartbeat thread: the heartbeat answer's Units, the Registry's messages for this node (none when it is
    /// not an array).</summary>
    internal static void OnMessages(JsonElement units)
    {
        List<(long Unit, string Type, long Epoch, string Node, long Number)> messages = new();
        if (units.ValueKind == JsonValueKind.Array)
            foreach (JsonElement message in units.EnumerateArray())
                messages.Add(
                    (
                        Prop(message, "Unit").GetInt64(),
                        Prop(message, "Type").GetString(),
                        Prop(message, "Epoch").GetInt64(),
                        Prop(message, "Node").GetString(),
                        TryProp(message, "Number") is { ValueKind: JsonValueKind.Number } number
                            ? number.GetInt64()
                            : 0
                    )
                );
        // Tests (SE-2852, finding 5): the Registry's answers reach the node late, and out of order.
        int delay = System.Threading.Volatile.Read(ref UnitFaults.MessageDelayMs);
        if (delay > 0 && messages.Count > 0)
        {
            System.Threading.Tasks.Task.Delay(delay).ContinueWith(_ => Apply(messages));
            return;
        }
        Apply(messages);
    }

    private static void QueuePark(long unit, long number)
    {
        void Post() => GhostGrids.Post(() => GhostGrids.ParkUnit(unit, number));

        int delay = System.Threading.Volatile.Read(ref UnitFaults.ParkDelayMs);
        if (delay > 0)
            System.Threading.Tasks.Task.Delay(delay).ContinueWith(_ => Post());
        else
            Post();
    }

    /// <summary>Applies the Registry's messages, then brings the shadow stream and the shadow in line with each state.</summary>
    internal static void Apply(
        IEnumerable<(long Unit, string Type, long Epoch, string Node, long Number)> messages
    )
    {
        // SE-3377: the Registry repeats a probe until it is answered.
        messages = messages.Where(m => m.Type != "probe" || !GhostGrids.WorksOn(m.Unit)).ToList();
        lock (Lock)
        {
            HashSet<long> heard = new();
            foreach (
                IGrouping<
                    long,
                    (long Unit, string Type, long Epoch, string Node, long Number)
                > unit in messages.GroupBy(m => m.Unit)
            )
            {
                UnitNodeState state = Get(unit.Key);
                heard.Add(unit.Key);
                (string role, long epoch) = (state.Role, state.Epoch);
                long id = unit.Key;
                // Decision 2: a stopped source or a parked owner drops its copy only once its final state is saved.
                state.Apply(
                    unit.Select(m => (m.Type, m.Epoch, m.Node, m.Number)),
                    Self,
                    mayDrop: state.Role switch
                    {
                        UnitNodeState.Stopped => GhostGrids.StoppedSaved(id),
                        UnitNodeState.Parked => GhostGrids.ParkedSaved(id),
                        _ => true,
                    },
                    onUnload: number => QueuePark(id, number),
                    onRefuse: () => GhostGrids.Post(() => GhostGrids.ThawUnit(id)),
                    mayPark: number => GhostGrids.ReadyToPark(id, number),
                    finalPassStarted: GhostGrids.FinalPassStarted
                );
                Record(state, role, epoch);
            }
            GhostGrids.StopPreparing(
                messages.Where(m => m.Type == "unload").Select(m => m.Unit).ToHashSet()
            );
            // A unit the Registry sent nothing for ends its repeated probe answer.
            foreach (UnitNodeState state in States.Values)
                if (!heard.Contains(state.Unit))
                    state.Apply(Array.Empty<(string, long, string, long)>(), Self, true);
            foreach (UnitNodeState state in States.Values)
                Reconcile(state);
        }
    }

    /// <summary>Any thread (SE-2939, gap 12): a unit or a new grid keeps this node out of dormancy, so its units' ships,
    /// production and scripts run at full rate.</summary>
    internal static bool KeepsAwake
    {
        get
        {
            if (!UnitGridIds.IsEmpty || !NewGridIds.IsEmpty)
                return true;
            lock (Lock)
                return States.Values.Any(state => state.KeepsNodeAwake);
        }
    }

    private static void Reconcile(UnitNodeState state)
    {
        // Gap 12: wake before the resume or shadow is posted, so a unit never loads at the dormant rate.
        if (state.KeepsNodeAwake)
            ClusterRuntime.Wake(5);
        if (state.Role == UnitNodeState.Sim && state.FlipGrant > 0)
            GhostGrids.StartShadow(state.Unit, state.FlipGrant, state.FlipTarget);
        else if (GhostGrids.Streaming(state.Unit))
            GhostGrids.StopShadow(state.Unit);
        long unit = state.Unit;
        // SE-2852: the node's grids follow its role: a node named owner resumes the unit from the newest copy it can
        // reach, a node that lost it closes what it simulates and drops its stopped copy. SE-2943: the role is read
        // when the game thread runs the reconcile, not when it is queued. A flip target queued one as the shadow, its
        // end marker started the unit before the game thread got to it, and the stale "shadow" closed the grids it
        // had just started: the unit pass reported the ship ended at its new epoch and the Registry ended it.
        Action reconcile = UnitNodeState.ReconcileLater(unit, StateOf, GhostGrids.ReconcileUnit);
        // Tests (SE-2965): the game thread gets the reconcile late, after a unit pass that ended the unit meanwhile.
        int delay = System.Threading.Volatile.Read(ref UnitFaults.ReconcileDelayMs);
        if (delay > 0)
            System.Threading.Tasks.Task.Delay(delay).ContinueWith(_ => GhostGrids.Post(reconcile));
        else
            GhostGrids.Post(reconcile);
    }

    internal static object Status()
    {
        lock (Lock)
            return States
                .Values.Select(state => new
                {
                    unit = state.Unit,
                    role = state.Role,
                    epoch = state.Epoch,
                    seen = state.Seen,
                    refused = state.Refused,
                    handled = state.Handled,
                    flipGrant = state.FlipGrant,
                    flipTarget = state.FlipTarget,
                    query = state.Query,
                    history = History.TryGetValue(state.Unit, out var list)
                        ? list.Select(x => new
                            {
                                wallMs = x.WallMs,
                                role = x.Role,
                                epoch = x.Epoch,
                            })
                            .ToArray()
                        : null,
                })
                .ToArray();
    }

    /// <summary>SE-2880: <paramref name="scope"/> of an offline profile is a unit this node simulates or parks (unit ids
    /// are grid entity ids, far above any partition id).</summary>
    internal static bool IsUnitScope(ulong scope)
    {
        lock (Lock)
            return States.TryGetValue((long)scope, out UnitNodeState state)
                && (state.Role == UnitNodeState.Sim || state.Role == UnitNodeState.Parked);
    }

    /// <summary>SE-2880: the unit's epoch as the profile's generation.</summary>
    internal static uint Generation(ulong scope)
    {
        lock (Lock)
            return States.TryGetValue((long)scope, out UnitNodeState state)
                ? unchecked((uint)state.Epoch)
                : 0;
    }

    /// <summary>SE-2880: this node may profile the unit: it simulates or parks it at <paramref name="generation"/>.</summary>
    internal static bool CanProfile(ulong scope, uint generation) =>
        ClusterRuntime.IsServing && (generation == 0 || Generation(scope) == generation);

    /// <summary>SE-2880: the parked final state of <paramref name="unit"/> for <paramref name="unload"/> is saved with
    /// <paramref name="stamp"/>: the node offers the unit from its next heartbeat.</summary>
    internal static bool OnParkSaved(long unit, long unload, long stamp) =>
        Change(unit, state => state.OnParkSaved(unload, stamp));

    /// <summary>SE-3005: the unit taken for <paramref name="unload"/> has no grid here to park, or with
    /// <paramref name="again"/> a docked grid to take in first: it simulates on (<see cref="UnitNodeState.Unpark"/>).</summary>
    internal static bool Unpark(long unit, long unload, bool again = false) =>
        Change(unit, state => state.Unpark(unload, again));

    private static JsonElement? TryProp(JsonElement element, string name)
    {
        foreach (JsonProperty property in element.EnumerateObject())
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        return null;
    }

    private static JsonElement Prop(JsonElement element, string name)
    {
        foreach (JsonProperty property in element.EnumerateObject())
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        throw new KeyNotFoundException(name);
    }
}
