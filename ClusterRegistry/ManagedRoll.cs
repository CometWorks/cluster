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
            || revision == _state.ManagedRoll?.Candidate
        );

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
            if (_state.ManagedRoll is { } roll)
            {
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
            bool resumed = _state.ManagedRoll != null;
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
            foreach (
                ManagedSlot standby in deployment.Slots.Where(slot =>
                    slot.Role == NodeRole.WA && slot.Node != _state.WorldAuthority.Node
                )
            )
            {
                _state.NodePlan[standby.SlotKey].Revision = candidate;
                _state.NodePlanUpdated = now;
                Console.WriteLine(
                    $"Roll: standby World Authority {standby.Node} restarts on {candidate}"
                );
            }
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
                        node is { State: NodeState.Active } ? RunningRevision(node) : null
                    );
                }),
            ]
        );
    }

    private void EndRoll(Admin.RollState state, string? reason)
    {
        ManagedRollState roll = _state.ManagedRoll!;
        roll.State = state;
        roll.EndedAt = _clock();
        roll.AbortReason = reason;
        Emit(
            state == Admin.RollState.Rolled ? "roll.rolled" : "roll.aborted",
            data: new Dictionary<string, string>
            {
                ["candidate"] = roll.Candidate,
                ["steps"] = roll.StepsDone.ToString(CultureInfo.InvariantCulture),
                ["reason"] = reason ?? "",
            }
        );
        Console.WriteLine(
            state == Admin.RollState.Rolled
                ? $"Roll: every regular node runs {roll.Candidate} after {roll.StepsDone} step(s) in {Duration(roll.EndedAt!.Value - roll.StartedAt)}"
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
                string? unsettled = StepUnsettled(step, roll.Candidate, now);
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

    /// <summary>Starts the next step, or ends the round when every regular slot is on the candidate.</summary>
    private bool StartRollStep(ManagedRollState roll, DateTimeOffset now)
    {
        string candidate = roll.Candidate;
        ManagedDeployment deployment = _state.ManagedDeployment!;
        ManagedSlot[] regulars = [.. deployment.Slots.Where(slot => slot.Role == NodeRole.Regular)];
        bool OnCandidate(ManagedSlot slot) =>
            AssignedRevision(_state.NodePlan[slot.SlotKey]) == candidate
            && (
                _state.Nodes.GetValueOrDefault(slot.Node) is not { State: NodeState.Active } node
                || RunningRevision(node) == candidate
            );
        if (regulars.All(OnCandidate))
        {
            EndRoll(Admin.RollState.Rolled, null);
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
        };
        // 1. Spares first: a spare not on the candidate restarts on it. It holds nothing, so nobody notices.
        ManagedSlot? spareSlot = regulars.FirstOrDefault(slot =>
            _state.SpareNodes.Contains(slot.Node) && !OnCandidate(slot)
        );
        if (spareSlot != null)
        {
            NodeSlotPlan plan = _state.NodePlan[spareSlot.SlotKey];
            plan.Revision = candidate;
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
        string? host = HostOfNode(oldest.Node);
        NodeRegistration? spare = active
            .Where(x =>
                _state.SpareNodes.Contains(x.Node)
                && x.Serving
                && NodeLeaseLive(x, now)
                && ManagedNodeReady(x)
                && RunningRevision(x) == candidate
            )
            .OrderBy(x =>
                string.Equals(HostOfNode(x.Node), host, StringComparison.OrdinalIgnoreCase) ? 0 : 1
            )
            .ThenBy(x => x.Registered)
            .ThenBy(x => x.Node, StringComparer.Ordinal)
            .FirstOrDefault();
        if (spare == null)
        {
            RollWait("no live hot spare on the candidate");
            return false;
        }
        NodeSlotPlan slotPlan = StartManagedRecycle(oldest, spare, host, now, "roll");
        slotPlan.Revision = candidate;
        newStep.Kind = "recycle";
        newStep.Node = oldest.Node;
        newStep.Epoch = oldest.Epoch;
        newStep.Spare = spare.Node;
        roll.Step = newStep;
        _rollWaitLogged = null;
        Console.WriteLine(
            $"Roll: step {roll.StepsDone + 1}: recycling {oldest.Node} epoch={oldest.Epoch} "
                + $"({OwnedPartitions(oldest.Node)} partition(s)) into candidate spare {spare.Node}; its slot restarts on {candidate}"
        );
        return true;
    }
}
