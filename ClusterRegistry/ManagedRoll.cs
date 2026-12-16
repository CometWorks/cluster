using System.Globalization;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

/// <summary>SE-2095: the roll round in the registry state. <see cref="Candidate"/> is admitted next to the deployment's own
/// revision for as long as the record exists, whatever its state, so a stopped round leaves a working mixed fleet.</summary>
internal sealed class ManagedRollState
{
    public string Candidate { get; set; } = "";
    public Admin.RollState State { get; set; }
    public string StartedBy { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public int StepsDone { get; set; }
    public ManagedRollStep? Step { get; set; }
    public string? AbortReason { get; set; }
    public Admin.RollGate[] LastGates { get; set; } = [];

    /// <summary>SE-2097: the round rolls back onto the deployment's own revision. The candidate stays admitted until
    /// it ends RolledBack.</summary>
    public bool Back { get; set; }

    /// <summary>SE-2097: once Confirmed, the revision the deployment had before. A Host that has not promoted the
    /// candidate yet still polls with it, and a Gateway restarted from its old bundle reads it from there.</summary>
    public string? From { get; set; }

    /// <summary>SE-2097 with SE-2104: confirmed without a round, a Gateway swapped onto a candidate whose change is the
    /// Gateway's alone. The nodes keep running <see cref="From"/>, so it stays admitted until they restart.</summary>
    public bool GatewayOnly { get; set; }
}

/// <summary>The step in flight. The baselines are the in-memory counters when it started: a Gateway restart zeroes the
/// counters, and a counter below its baseline is read as a new baseline rather than as a negative count.</summary>
internal sealed class ManagedRollStep
{
    public string Kind { get; set; } = "";
    public string Node { get; set; } = "";
    public long Epoch { get; set; }
    public string? Spare { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? SettledAt { get; set; }
    public bool Forced { get; set; }
    public long HandoverAborts { get; set; }
    public long RecoveryFailures { get; set; }

    /// <summary>SE-2097: the revision this step moves its slot to; null on records from before, the candidate.</summary>
    public string? Revision { get; set; }
}

/// <summary>
/// SE-2095: a roll round, accelerated rotation onto a candidate bundle. The candidate differs from the deployment in one
/// component and was staged on every Host next to it (Quasar); the registry admits both revisions while the record
/// exists and tells each slot which one it spawns from (<see cref="NodeSlotPlan.Revision"/>, the executor plan).
///
/// One step at a time, from <see cref="NodeControlPass"/>:
/// 1. <c>spare</c>: every hot spare slot is moved to the candidate. Its incarnation holds nothing, so it is closed, reports
///    Empty, Host kills it and the slot respawns from the candidate, still the spare.
/// 2. <c>recycle</c>: the oldest serving regular node not on the candidate drains into the live candidate spare, the way
///    lifetime rotation does it (<see cref="StartManagedRecycle"/>), and its slot respawns from the candidate as the next
///    spare.
/// A step has settled when the slot's new incarnation proved its configuration on the candidate. After
/// <c>roll.settleSeconds</c> more the health gates run: no handover aborted and no forced drain, every serving node at
/// or above <c>roll.minSimSpeed</c> (a dormant node that owns no partition is left out, SE-2498), no failed recovery load, no slot failure (crash, dead node, failed spawn). A failed
/// gate, or a step that does not settle in <c>roll.stepTimeoutSeconds</c>, stops the round where it is (Aborted), as an
/// operator abort does. The round is Rolled once every regular slot spawns from the candidate and every live regular
/// node runs it. The World Authority is not rolled here: SE-2096 swaps it to the warm standby, which
/// the round's start moves onto the candidate (SE-2155). Lifetime rotation waits
/// while a round rolls. Caller of every private method holds _lock.
/// </summary>
internal sealed partial class GatewayRegistry
{
    internal const string RollSettleKey = "roll.settleSeconds";
    internal const string RollStepTimeoutKey = "roll.stepTimeoutSeconds";
    internal const string RollMinSimSpeedKey = "roll.minSimSpeed";
    internal const string RollMaxHandoverAbortsKey = "roll.maxHandoverAborts";

    private string? _rollWaitLogged;

    /// <summary>Handover aborts and failed recovery loads since the process started, for the roll's health gates.</summary>
    private long _handoverAborts,
        _recoveryFailures;

    /// <summary>The simulation ratio of each node from the newest complete partition-report pass, or null when that pass is
    /// stale. The Gateway sets it; the registry has no other view of sim speed.</summary>
    internal Func<IReadOnlyDictionary<string, double>?>? SimulationRatios { get; set; }

    /// <summary>SE-2498: the nodes whose newest partition report owns no partition. Such a node without clients ticks at
    /// <c>dormant.hz</c> by design (T-0355), so its ratio says nothing about load and the sim speed gate leaves it out.
    /// Null when unknown.</summary>
    internal Func<IReadOnlySet<string>?>? DormantNodes { get; set; }

    private bool RevisionAdmitted(string? revision) =>
        revision != null
        && (
            revision == _state.ManagedDeployment?.Revision
            || _state.ManagedRoll is { State: not Admin.RollState.RolledBack } roll
                && revision == roll.Candidate
            // SE-2104: the nodes run on after a confirmed Gateway-only swap.
            || _state.ManagedRoll
                is { State: Admin.RollState.Confirmed, GatewayOnly: true } gatewayOnly
                && revision == gatewayOnly.From
        );

    /// <summary>SE-2097: the revision the round moves the regular slots to: the candidate, or back to the
    /// deployment's own.</summary>
    private string RollTarget(ManagedRollState roll) =>
        roll.Back ? _state.ManagedDeployment!.Revision : roll.Candidate;

    /// <summary>The revision the World Authority's live incarnation proved, or null when none serves.</summary>
    private string? WorldAuthorityRevision() =>
        WorldAuthorityLive() && _state.Nodes[_state.WorldAuthority.Node!] is { Serving: true } row
            ? RunningRevision(row)
            : null;

    /// <summary>SE-2155/SE-2097: points every World Authority slot that does not hold the World Authority, the parked
    /// standby, at <paramref name="revision"/> (null: the deployment's own). Host restarts a parked standby on the
    /// bundle its plan names; it holds nothing, so nobody notices.</summary>
    private void PointStandbys(string? revision, DateTimeOffset now)
    {
        foreach (
            ManagedSlot standby in _state.ManagedDeployment!.Slots.Where(slot =>
                slot.Role == NodeRole.WA && slot.Node != _state.WorldAuthority.Node
            )
        )
        {
            NodeSlotPlan plan = _state.NodePlan[standby.SlotKey];
            if (plan.Revision == revision)
                continue;
            plan.Revision = revision;
            _state.NodePlanUpdated = now;
            Console.WriteLine(
                $"Roll: standby World Authority {standby.Node} restarts on {revision ?? _state.ManagedDeployment.Revision}"
            );
        }
    }

    /// <summary>
    /// SE-2502: why a World Authority swap must not promote <paramref name="standby"/> now, or null. Host restarts a
    /// parked standby on the bundle its slot's plan names (PointStandbys); until it has, a standby still runs the old
    /// one. A rollback points the standby back at the deployment's revision, and a swap onto a standby still on the
    /// candidate would leave the World Authority on a revision the round no longer admits once it ends RolledBack.
    /// A standby that reports no revision (a build before SE-2502, or no managed deployment) is not judged.
    /// </summary>
    public string? StandbyRevisionRefusal(WorldAuthorityStandby standby)
    {
        lock (_lock)
        {
            if (
                _state.ManagedDeployment is not { } deployment
                || standby.Revision is not { } running
                || deployment.Slots.SingleOrDefault(slot => slot.Node == standby.Node)
                    is not { } slot
                || !_state.NodePlan.TryGetValue(slot.SlotKey, out NodeSlotPlan? plan)
            )
                return null;
            string planned = AssignedRevision(plan);
            return running == planned
                ? null
                : $"The standby World Authority '{standby.Node}' runs {running}; Host is restarting it onto {planned}.";
        }
    }

    /// <summary>The revision a slot spawns from.</summary>
    private string AssignedRevision(NodeSlotPlan slot) =>
        slot.Revision ?? _state.ManagedDeployment!.Revision;

    /// <summary>The revision the node's current incarnation proved, or null.</summary>
    private string? RunningRevision(NodeRegistration node) =>
        _state
            .ManagedProofs.Values.FirstOrDefault(proof =>
                proof.Node == node.Node && proof.Epoch == node.Epoch
            )
            ?.Revision;

    private NodeSlotPlan SlotOfManagedNode(string node) =>
        _state.NodePlan[_state.ManagedDeployment!.Slots.Single(s => s.Node == node).SlotKey];

    internal string? RollLinkProblem()
    {
        lock (_lock)
        {
            foreach (string host in RegionLinkHosts.Keys)
                if (
                    RegionRelayDownSince?.Invoke(host) != null
                    || _state.LinkLoss.GetValueOrDefault(host) is { Resumed: null }
                )
                    return $"region link to {host} is down";
            return LinkLossPause();
        }
    }

    private string? RollFleetProblem(ManagedDeployment deployment, string? revision = null)
    {
        if (RollLinkProblem() is { } problem)
            return problem;
        foreach (var slot in deployment.Slots.Where(x => x.Role == NodeRole.Regular))
        {
            if (
                !SlotServes(slot)
                || revision != null && RunningRevision(_state.Nodes[slot.Node]) != revision
            )
                return $"regular slot {slot.Node} is not serving on the required revision";
        }
        if (RegionLinkHosts.Count > 0)
            foreach (
                var group in deployment
                    .Slots.Where(x => x.Role == NodeRole.Regular)
                    .GroupBy(x => x.Host)
            )
                if (!group.Any(x => _state.SpareNodes.Contains(x.Node)))
                    return $"host {group.Key} has no local hot spare";
        return null;
    }

    public Admin.RollStatus StartRoll(Admin.RollRequest request, string actor)
    {
        lock (_lock)
        {
            if (_state.ManagedDeployment is not { } deployment)
                throw new RegistryConflictException("A roll needs a managed deployment.");
            string candidate = request.Candidate?.Trim() ?? "";
            if (candidate.Length is 0 or > 128)
                throw new ArgumentException("A candidate revision is required.");
            if (candidate == deployment.Revision)
                throw new ArgumentException("The candidate is the deployment's own revision.");
            // SE-2097: a confirmed or rolled back round is history; the next one replaces it.
            bool resumed =
                _state.ManagedRoll is
                { State: not (Admin.RollState.Confirmed or Admin.RollState.RolledBack) };
            if (resumed && _state.ManagedRoll is { } roll)
            {
                if (roll.Back)
                    throw new RegistryConflictException(
                        $"The roll onto {roll.Candidate} is rolling back ({roll.State}); finish it with roll/rollback first."
                    );
                if (roll.Candidate != candidate)
                    throw new RegistryConflictException(
                        $"A roll onto {roll.Candidate} is recorded ({roll.State}); confirm or roll it back before another candidate."
                    );
                if (roll.State == Admin.RollState.Rolling)
                    return RollStatusCore();
            }
            if (_state.Phase != ClusterPhase.Serving)
                throw new RegistryConflictException(
                    $"A roll starts only on a Serving cluster; it is {_state.Phase}."
                );
            if (!deployment.Slots.Any(slot => slot.Spare) && _state.SpareNodes.Count == 0)
                throw new RegistryConflictException("A roll needs a hot spare.");
            DateTimeOffset now = _clock();
            if (!resumed && RollFleetProblem(deployment) is { } problem)
                throw new RegistryConflictException(problem);
            if (
                deployment.Slots.Count(slot => slot.Role == NodeRole.WA) > 1
                && SwapVoxelProblem() is { } uncovered
            )
                throw new RegistryConflictException(uncovered);
            if (!resumed)
                _state.ManagedRoll = null;
            _state.ManagedRoll ??= new ManagedRollState
            {
                Candidate = candidate,
                StartedAt = now,
                StartedBy = actor,
            };
            _state.ManagedRoll.State = Admin.RollState.Rolling;
            _state.ManagedRoll.EndedAt = null;
            _state.ManagedRoll.AbortReason = null;
            _rollWaitLogged = null;
            // SE-2155: the warm standby World Authority restarts on the candidate, so a swap moves the World
            // Authority onto it. It holds nothing while parked; its Host restarts it on the planned revision.
            PointStandbys(candidate, now);
            Emit(
                "roll.started",
                data: new Dictionary<string, string>
                {
                    ["candidate"] = candidate,
                    ["actor"] = actor,
                    ["resumed"] = resumed.ToString(),
                }
            );
            Console.WriteLine(
                $"Roll: {(resumed ? "resuming" : "starting")} the round onto {candidate} from {deployment.Revision} ({actor})"
            );
            Persist();
            Flush();
            return RollStatusCore();
        }
    }

    public Admin.RollStatus AbortRoll(Admin.RollAbortRequest request, string actor)
    {
        lock (_lock)
        {
            if (_state.ManagedRoll is not { State: Admin.RollState.Rolling })
                throw new RegistryConflictException("No roll round is running.");
            EndRoll(
                Admin.RollState.Aborted,
                $"aborted by {actor}: {(string.IsNullOrWhiteSpace(request.Reason) ? "no reason given" : request.Reason.Trim())}"
            );
            Persist();
            Flush();
            return RollStatusCore();
        }
    }

    /// <summary>
    /// SE-2097: rolls the recorded round back, the same round in reverse: spares first, then the oldest serving node
    /// on the candidate drains into a spare on the deployment's revision, until every regular slot runs that revision
    /// again. The parked standby World Authority goes back to it at once. The World Authority itself must run the
    /// deployment's revision first: swap it back onto the standby, which the forward swap left on the old bundle. A
    /// step in flight settles first. Calling it again resumes a stopped rollback, or answers the rolled back state.
    /// </summary>
    public Admin.RollStatus RollBack(Admin.RollAbortRequest request, string actor)
    {
        lock (_lock)
        {
            if (_state.ManagedRoll is not { } roll || roll.State == Admin.RollState.Confirmed)
                throw new RegistryConflictException("No unconfirmed roll is recorded.");
            if (
                roll.State == Admin.RollState.RolledBack
                || roll.Back && roll.State == Admin.RollState.Rolling
            )
                return RollStatusCore();
            if (WorldAuthorityRevision() is not { } running)
                throw new RegistryConflictException(
                    "The World Authority has not proved its revision yet."
                );
            if (running == roll.Candidate)
                throw new RegistryConflictException(
                    $"The World Authority runs the candidate {roll.Candidate}: swap it back onto the standby first."
                );
            DateTimeOffset now = _clock();
            // Right after the swap back the old World Authority is still exiting; its Host would count that as a failed
            // slot in the first step's gates. The round starts once it waits as the standby again.
            if (
                _state.ManagedDeployment!.Slots.Count(slot => slot.Role == NodeRole.WA) > 1
                && !(
                    _standby is { Promote: false } parked
                    && parked.Node != _state.WorldAuthority.Node
                    && now - parked.Seen < StandbyFreshness
                )
            )
                throw new RegistryConflictException(
                    "The standby World Authority has not parked yet since the last swap: retry once it waits."
                );
            // A step that stopped the round unsettled would never settle now; a recycle still draining finishes.
            if (
                roll.State == Admin.RollState.Aborted
                && roll.Step is { SettledAt: null }
                && _state.ManagedRotation == null
            )
                roll.Step = null;
            roll.Back = true;
            roll.State = Admin.RollState.Rolling;
            roll.EndedAt = null;
            roll.AbortReason = null;
            _rollWaitLogged = null;
            PointStandbys(null, now);
            string reason = string.IsNullOrWhiteSpace(request.Reason)
                ? "no reason given"
                : request.Reason.Trim();
            Emit(
                "roll.rollback",
                data: new Dictionary<string, string>
                {
                    ["candidate"] = roll.Candidate,
                    ["actor"] = actor,
                    ["reason"] = reason,
                }
            );
            Console.WriteLine(
                $"Roll: rolling back from {roll.Candidate} onto {_state.ManagedDeployment!.Revision} ({actor}: {reason})"
            );
            Persist();
            Flush();
            return RollStatusCore();
        }
    }

    /// <summary>
    /// SE-2097: makes a Rolled candidate the deployment's revision. Needs the World Authority on the candidate (swapped
    /// onto the standby). Every slot is assigned the candidate by name, so a Host that has not promoted it to its
    /// active bundle yet still spawns from it; the parked standby on the old bundle restarts on it. The old revision is
    /// admitted no more, but a Host may poll with it until Quasar promotes the candidate there (<see
    /// cref="ManagedRollState.From"/>). Calling it again answers the confirmed state.
    /// </summary>
    public Admin.RollStatus ConfirmRoll(string actor)
    {
        lock (_lock)
        {
            if (
                _state.ManagedRoll is { State: Admin.RollState.Confirmed } confirmed
                && (_state.GatewayRevision == null || _state.GatewayRevision == confirmed.Candidate)
            )
                return RollStatusCore();
            if (
                _state.GatewayRevision is { } swapped
                && _state.ManagedRoll
                    is null
                        or { State: Admin.RollState.Confirmed or Admin.RollState.RolledBack }
            )
                return ConfirmGatewaySwap(swapped, actor);
            if (_state.ManagedRoll is not { State: Admin.RollState.Rolled, Back: false } roll)
                throw new RegistryConflictException(
                    _state.ManagedRoll is { } other
                        ? $"The roll onto {other.Candidate} is {(other.Back ? "rolling back" : other.State.ToString())}; only a Rolled round is confirmed."
                        : "No roll is recorded."
                );
            if (WorldAuthorityRevision() is var authority && authority != roll.Candidate)
                throw new RegistryConflictException(
                    $"The World Authority runs {authority ?? "nothing proven"}, not {roll.Candidate}: swap it onto the standby first."
                );
            DateTimeOffset now = _clock();
            ManagedDeployment deployment = _state.ManagedDeployment!;
            if (RollFleetProblem(deployment, roll.Candidate) is { } problem)
                throw new RegistryConflictException(problem);
            if (
                deployment.Slots.Count(slot => slot.Role == NodeRole.WA) > 1
                && !(
                    Standby() is { Promote: false } parked && parked.Revision == deployment.Revision
                )
            )
                throw new RegistryConflictException(
                    "Wait for a parked World Authority before confirming."
                );
            roll.From = deployment.Revision;
            _state.ManagedDeployment = deployment with { Revision = roll.Candidate };
            foreach (NodeSlotPlan plan in _state.NodePlan.Values)
                plan.Revision = roll.Candidate;
            _state.NodePlanUpdated = now;
            roll.State = Admin.RollState.Confirmed;
            roll.EndedAt = now;
            // SE-2104: a Gateway swapped onto the candidate runs the deployment's own revision now.
            if (_state.GatewayRevision == roll.Candidate)
                _state.GatewayRevision = null;
            Emit(
                "roll.confirmed",
                data: new Dictionary<string, string>
                {
                    ["revision"] = roll.Candidate,
                    ["from"] = roll.From,
                    ["actor"] = actor,
                }
            );
            Console.WriteLine(
                $"Roll: {roll.Candidate} confirmed as the deployment's revision, replacing {roll.From} ({actor})"
            );
            Persist();
            Flush();
            return RollStatusCore();
        }
    }

    /// <summary>SE-2097 with SE-2104: the Gateway was swapped onto a candidate whose change is the Gateway's alone, so
    /// no round ran. Its revision becomes the deployment's; the nodes keep running the old one, which stays admitted
    /// (<see cref="ManagedRollState.GatewayOnly"/>), and each slot spawns from the candidate from now on. Caller holds
    /// _lock.</summary>
    private Admin.RollStatus ConfirmGatewaySwap(string swapped, string actor)
    {
        DateTimeOffset now = _clock();
        ManagedDeployment deployment = _state.ManagedDeployment!;
        if (RollFleetProblem(deployment) is { } problem)
            throw new RegistryConflictException(problem);
        var roll = new ManagedRollState
        {
            Candidate = swapped,
            State = Admin.RollState.Confirmed,
            StartedBy = actor,
            StartedAt = now,
            EndedAt = now,
            From = deployment.Revision,
            GatewayOnly = true,
        };
        _state.ManagedRoll = roll;
        _state.ManagedDeployment = deployment with { Revision = swapped };
        foreach (NodeSlotPlan plan in _state.NodePlan.Values)
            plan.Revision = swapped;
        _state.NodePlanUpdated = now;
        _state.GatewayRevision = null;
        Emit(
            "roll.confirmed",
            data: new Dictionary<string, string>
            {
                ["revision"] = swapped,
                ["from"] = roll.From,
                ["actor"] = actor,
                ["gatewayOnly"] = "true",
            }
        );
        Console.WriteLine(
            $"Roll: the Gateway's {swapped} confirmed as the deployment's revision, replacing {roll.From} ({actor})"
        );
        Persist();
        Flush();
        return RollStatusCore();
    }

    public Admin.RollStatus RollStatus()
    {
        lock (_lock)
            return RollStatusCore();
    }

    private Admin.RollStatus RollStatusCore()
    {
        ManagedDeployment deployment =
            _state.ManagedDeployment
            ?? throw new RegistryConflictException("A roll needs a managed deployment.");
        ManagedRollState? roll = _state.ManagedRoll;
        return new(
            deployment.Revision,
            roll?.Candidate,
            roll?.State,
            roll?.StartedAt,
            roll?.EndedAt,
            roll?.StepsDone ?? 0,
            roll?.Step is { } step
                ? new Admin.RollStep(step.Kind, step.Node, step.Epoch, step.Spare, step.StartedAt)
                : null,
            roll?.AbortReason,
            roll?.LastGates ?? [],
            [
                .. deployment.Slots.Select(slot =>
                {
                    NodeRegistration? node = _state.Nodes.GetValueOrDefault(slot.Node);
                    return new Admin.RollSlot(
                        slot.SlotKey,
                        slot.Node,
                        slot.Role == NodeRole.WA
                            ? Admin.NodeRole.WorldAuthority
                            : Admin.NodeRole.Regular,
                        _state.SpareNodes.Contains(slot.Node),
                        AssignedRevision(_state.NodePlan[slot.SlotKey]),
                        slot.Role == NodeRole.WA
                            ? slot.Node == _state.WorldAuthority.Node
                                ? WorldAuthorityRevision()
                                : null
                            : node is { State: NodeState.Active }
                                ? RunningRevision(node)
                                : null
                    );
                }),
            ],
            roll?.Back ?? false,
            roll?.From
        )
        {
            StandbyRevision = Standby() is { Promote: false } parked ? parked.Revision : null,
        };
    }

    private void EndRoll(Admin.RollState state, string? reason)
    {
        ManagedRollState roll = _state.ManagedRoll!;
        roll.State = state;
        roll.EndedAt = _clock();
        roll.AbortReason = reason;
        Emit(
            state switch
            {
                Admin.RollState.Rolled => "roll.rolled",
                Admin.RollState.RolledBack => "roll.rolled-back",
                _ => "roll.aborted",
            },
            data: new Dictionary<string, string>
            {
                ["candidate"] = roll.Candidate,
                ["steps"] = roll.StepsDone.ToString(CultureInfo.InvariantCulture),
                ["reason"] = reason ?? "",
            }
        );
        Console.WriteLine(
            state is Admin.RollState.Rolled or Admin.RollState.RolledBack
                ? $"Roll: every regular node runs {RollTarget(roll)} after {roll.StepsDone} step(s) in {Duration(roll.EndedAt!.Value - roll.StartedAt)}"
                    + (roll.Back ? $"; {roll.Candidate} rolled back" : "")
                : $"Roll: stopped after {roll.StepsDone} step(s): {reason}"
        );
    }

    /// <summary>From <see cref="NodeControlPass"/> before lifetime rotation. Returns whether a round is rolling (lifetime
    /// rotation then waits) and sets <paramref name="changed"/> when the state changed.</summary>
    private bool ManagedRollStep(DateTimeOffset now, out bool changed)
    {
        changed = false;
        if (_state.ManagedRoll is not { State: Admin.RollState.Rolling } roll)
            return false;
        if (roll.Step is { } step)
        {
            if (_state.ManagedRotation is { } recycle)
            {
                step.Forced |= recycle.Forced;
                changed |= AdvanceManagedRecycle(recycle, now);
            }
            if (step.SettledAt == null)
            {
                string? unsettled = StepUnsettled(step, step.Revision ?? roll.Candidate, now);
                if (unsettled != null)
                {
                    double timeout = RotationSeconds(RollStepTimeoutKey, 900);
                    if (now - step.StartedAt > TimeSpan.FromSeconds(timeout))
                    {
                        roll.LastGates =
                        [
                            new(
                                "settled",
                                false,
                                $"{step.Kind} {step.Node} not settled after {timeout:0} s: {unsettled}"
                            ),
                        ];
                        EndRoll(Admin.RollState.Aborted, roll.LastGates[0].Detail);
                        changed = true;
                    }
                    else
                        RollWait($"{step.Kind} {step.Node}: {unsettled}");
                    return true;
                }
                step.SettledAt = now;
                changed = true;
                Console.WriteLine(
                    $"Roll: {step.Kind} {step.Node} settled in {Duration(now - step.StartedAt)}; health gates in "
                        + $"{RotationSeconds(RollSettleKey, 30):0} s"
                );
            }
            if (now - step.SettledAt < TimeSpan.FromSeconds(RotationSeconds(RollSettleKey, 30)))
                return true;
            roll.LastGates = RollGates(step);
            roll.StepsDone++;
            roll.Step = null;
            changed = true;
            Admin.RollGate[] failed = [.. roll.LastGates.Where(gate => !gate.Passed)];
            Console.WriteLine(
                $"Roll: step {roll.StepsDone} ({step.Kind} {step.Node}) gates: "
                    + string.Join(
                        "; ",
                        roll.LastGates.Select(g =>
                            $"{g.Name} {(g.Passed ? "ok" : "FAILED")} ({g.Detail})"
                        )
                    )
            );
            if (failed.Length != 0)
            {
                EndRoll(
                    Admin.RollState.Aborted,
                    "health gate failed: "
                        + string.Join("; ", failed.Select(g => $"{g.Name}: {g.Detail}"))
                );
                return true;
            }
        }
        changed |= StartRollStep(roll, now);
        return true;
    }

    private void RollWait(string wait)
    {
        if (_rollWaitLogged == wait)
            return;
        _rollWaitLogged = wait;
        Console.WriteLine($"Roll: waiting: {wait}");
    }

    /// <summary>Why the step has not settled yet, or null once the slot's new incarnation proved the candidate.</summary>
    private string? StepUnsettled(ManagedRollStep step, string candidate, DateTimeOffset now)
    {
        if (_state.ManagedRotation is { } recycle && recycle.Node == step.Node)
            return $"draining ({OwnedPartitions(step.Node)} partition(s) left)";
        NodeRegistration? row = _state.Nodes.GetValueOrDefault(step.Node);
        if (row == null || row.Epoch <= step.Epoch)
            return "waiting for the slot's new incarnation";
        if (row.State != NodeState.Active || !NodeLeaseLive(row, now))
            return $"the new incarnation is {row.State}";
        if (RunningRevision(row) != candidate || !ManagedNodeReady(row))
            return "the new incarnation has not proved the candidate's configuration";
        return null;
    }

    private Admin.RollGate[] RollGates(ManagedRollStep step)
    {
        long aborts =
            _handoverAborts < step.HandoverAborts
                ? _handoverAborts
                : _handoverAborts - step.HandoverAborts;
        long failedLoads =
            _recoveryFailures < step.RecoveryFailures
                ? _recoveryFailures
                : _recoveryFailures - step.RecoveryFailures;
        double maxAborts = RotationSeconds(RollMaxHandoverAbortsKey, 0);
        double minSimSpeed = RotationSeconds(RollMinSimSpeedKey, 0.8);
        string[] slotFailures =
        [
            .. _state
                .NodePlan.Values.Where(slot => slot.Failures.Any(at => at >= step.StartedAt))
                .Select(slot => $"{slot.SlotKey}: {slot.LastFailure ?? "failed"}"),
        ];
        IReadOnlySet<string>? dormant = DormantNodes?.Invoke();
        string[] serving =
        [
            .. _state
                .Nodes.Values.Where(x =>
                    x.Role == NodeRole.Regular
                    && x.State == NodeState.Active
                    && x.Serving
                    && !x.Spare
                    && dormant?.Contains(x.Node) != true
                )
                .Select(x => x.Node),
        ];
        IReadOnlyDictionary<string, double>? ratios = SimulationRatios?.Invoke();
        Admin.RollGate simSpeed;
        if (ratios == null)
            simSpeed = new("sim-speed", false, "no fresh partition reports");
        else
        {
            string[] missing = [.. serving.Where(node => !ratios.ContainsKey(node))];
            (string Node, double Ratio)[] slow =
            [
                .. serving
                    .Where(ratios.ContainsKey)
                    .Select(node => (node, ratios[node]))
                    .Where(x => x.Item2 < minSimSpeed),
            ];
            simSpeed = new(
                "sim-speed",
                missing.Length == 0 && slow.Length == 0,
                missing.Length != 0 ? "no report from " + string.Join(", ", missing)
                    : slow.Length != 0
                        ? string.Join(", ", slow.Select(x => $"{x.Node} {x.Ratio:0.00}"))
                            + $" < {minSimSpeed:0.00}"
                    : $"min {(serving.Length == 0 ? 1 : serving.Min(node => ratios[node])):0.00} >= {minSimSpeed:0.00}"
            );
        }
        return
        [
            new(
                "handovers",
                aborts <= maxAborts && !step.Forced,
                step.Forced
                    ? $"the drain of {step.Node} timed out and the node was closed"
                    : $"{aborts} aborted (max {maxAborts:0})"
            ),
            simSpeed,
            new("recoveries", failedLoads == 0, $"{failedLoads} failed recovery load(s)"),
            new(
                "errors",
                slotFailures.Length == 0,
                slotFailures.Length == 0 ? "no slot failures" : string.Join("; ", slotFailures)
            ),
        ];
    }

    /// <summary>Starts the next step, or ends the round when every regular slot is on its target: the candidate, or
    /// the deployment's revision when it rolls back (SE-2097).</summary>
    private bool StartRollStep(ManagedRollState roll, DateTimeOffset now)
    {
        string candidate = RollTarget(roll);
        ManagedDeployment deployment = _state.ManagedDeployment!;
        // The revision a slot is assigned: by name for the candidate, none (the deployment's own) when rolling back.
        string? assign = roll.Back ? null : candidate;
        ManagedSlot[] regulars = [.. deployment.Slots.Where(slot => slot.Role == NodeRole.Regular)];
        bool OnCandidate(ManagedSlot slot) =>
            AssignedRevision(_state.NodePlan[slot.SlotKey]) == candidate
            && (
                _state.Nodes.GetValueOrDefault(slot.Node) is not { State: NodeState.Active } node
                || RunningRevision(node) == candidate
            );
        if (RollLinkProblem() is { } problem)
        {
            EndRoll(Admin.RollState.Aborted, problem);
            return true;
        }
        if (regulars.All(OnCandidate))
        {
            if (RollFleetProblem(deployment, candidate) is { } missing)
            {
                EndRoll(Admin.RollState.Aborted, missing);
                return true;
            }
            if (roll.Back)
            {
                // Every slot spawns from the deployment's bundle again, so Quasar may drop the candidate.
                foreach (NodeSlotPlan plan in _state.NodePlan.Values)
                    plan.Revision = null;
                _state.NodePlanUpdated = now;
            }
            EndRoll(roll.Back ? Admin.RollState.RolledBack : Admin.RollState.Rolled, null);
            return true;
        }
        if (_state.Phase != ClusterPhase.Serving)
        {
            RollWait($"the cluster is {_state.Phase}");
            return false;
        }
        if (RecycleWait() is { } wait)
        {
            RollWait(wait);
            return false;
        }
        var newStep = new ManagedRollStep
        {
            StartedAt = now,
            HandoverAborts = _handoverAborts,
            RecoveryFailures = _recoveryFailures,
            Revision = candidate,
        };
        // 1. Spares first: a spare not on the candidate restarts on it. It holds nothing, so nobody notices.
        ManagedSlot? spareSlot = regulars.FirstOrDefault(slot =>
            _state.SpareNodes.Contains(slot.Node) && !OnCandidate(slot)
        );
        if (spareSlot != null)
        {
            NodeSlotPlan plan = _state.NodePlan[spareSlot.SlotKey];
            plan.Revision = assign;
            _state.NodePlanUpdated = now;
            NodeRegistration? row = _state.Nodes.GetValueOrDefault(spareSlot.Node);
            newStep.Kind = "spare";
            newStep.Node = spareSlot.Node;
            newStep.Epoch = row?.Epoch ?? 0;
            if (row is { State: NodeState.Active })
            {
                plan.IncumbentNode = row.Node;
                plan.IncumbentEpoch = row.Epoch;
                plan.IncumbentAction = NodeIncumbentAction.Draining;
                plan.RetryAt = null;
                row.State = NodeState.Closed;
                row.ForceDrainAt ??= now + TimeSpan.FromMinutes(1);
                Emit(
                    "node.closing",
                    row.Node,
                    new Dictionary<string, string>
                    {
                        ["epoch"] = row.Epoch.ToString(CultureInfo.InvariantCulture),
                    }
                );
            }
            roll.Step = newStep;
            _rollWaitLogged = null;
            Console.WriteLine(
                $"Roll: step {roll.StepsDone + 1}: hot spare {spareSlot.Node} epoch={newStep.Epoch} restarts on {candidate}"
            );
            return true;
        }
        // 2. The oldest serving node not on the candidate drains into a live candidate spare.
        NodeRegistration[] active =
        [
            .. _state.Nodes.Values.Where(x =>
                x.Role == NodeRole.Regular && x.State == NodeState.Active
            ),
        ];
        NodeRegistration? oldest = RotationOrder(active, now)
            .FirstOrDefault(node =>
                !OnCandidate(deployment.Slots.Single(s => s.Node == node.Node))
            );
        if (oldest == null)
        {
            RollWait("no serving node left to recycle, but some slot is not on the candidate yet");
            return false;
        }
        string Host(string node) => deployment.Slots.Single(slot => slot.Node == node).Host;
        string host = Host(oldest.Node);
        NodeRegistration? spare = active
            .Where(x =>
                _state.SpareNodes.Contains(x.Node)
                && x.Serving
                && NodeLeaseLive(x, now)
                && ManagedNodeReady(x)
                && RunningRevision(x) == candidate
                && (RegionLinkHosts.Count == 0 || Host(x.Node) == host)
            )
            .OrderBy(x => Host(x.Node) == host ? 0 : 1)
            .ThenBy(x => x.Registered)
            .ThenBy(x => x.Node, StringComparer.Ordinal)
            .FirstOrDefault();
        if (spare == null)
        {
            if (RegionLinkHosts.Count > 0)
            {
                EndRoll(
                    Admin.RollState.Aborted,
                    $"no live local hot spare on {candidate} at {host}"
                );
                return true;
            }
            RollWait($"no live hot spare on {candidate}");
            return false;
        }
        NodeSlotPlan slotPlan = StartManagedRecycle(oldest, spare, host, now, "roll");
        slotPlan.Revision = assign;
        newStep.Kind = "recycle";
        newStep.Node = oldest.Node;
        newStep.Epoch = oldest.Epoch;
        newStep.Spare = spare.Node;
        roll.Step = newStep;
        _rollWaitLogged = null;
        Console.WriteLine(
            $"Roll: step {roll.StepsDone + 1}: recycling {oldest.Node} epoch={oldest.Epoch} "
                + $"({OwnedPartitions(oldest.Node)} partition(s)) into spare {spare.Node} on {candidate}; its slot restarts on {candidate}"
        );
        return true;
    }
}
