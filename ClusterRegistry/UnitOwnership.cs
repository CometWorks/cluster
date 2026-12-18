namespace ClusterRegistry;

/// <summary>
/// SE-2850: which node simulates a unit, a connected grid group (SE-2837). The Registry's part of the GhostFlip model
/// (Models/GhostFlip): an owner row per unit with its unit epoch and the owner before the last flip, a single-use grant
/// to a target, the probe of that target while a frozen group waits, and the reassignment of a lost owner's unit.
///
/// Everything travels in the node heartbeat. A node reports the units it holds anything of (<see cref="UnitReport"/>);
/// the answer carries the messages for it (<see cref="UnitMessage"/>): the decisions the Registry owes it, the pending
/// grant to its owner and the probe to the grant's target. Each is repeated on every heartbeat until the node has
/// handled it or the row has moved, which is the model's resend of a lost message. Units live next to the partition
/// rows for now; nothing creates a unit row outside the self-tests yet (SE-2852 brings the flip that uses them).
/// </summary>
internal sealed partial class GatewayRegistry
{
    /// <summary>Creates the owner row of a unit that has none (the model's Init): <paramref name="node"/> owns it at epoch 1.</summary>
    internal UnitRow CreateUnit(long unit, string node)
    {
        lock (_lock)
        {
            if (_state.Units.ContainsKey(unit))
                throw new RegistryConflictException($"unit {unit} already has an owner row");
            UnitNode owner =
                LiveUnitNode(node)
                ?? throw new RegistryConflictException($"node {node} is not live");
            var row = new UnitRow
            {
                Unit = unit,
                Owner = owner,
                Epoch = 1,
                Next = 2,
                Previous = owner,
            };
            _state.Units[unit] = row;
            PersistOwnership();
            return row.Copy();
        }
    }

    /// <summary>
    /// RegGrant: placement grants the unit's next epoch to <paramref name="target"/>. The grant is only a permission; the
    /// owner takes it once (its heartbeat answer repeats it until it does or gives it back). Returns the grant's epoch.
    /// </summary>
    internal long GrantUnit(long unit, string target)
    {
        lock (_lock)
        {
            UnitRow row = UnitRowOf(unit);
            if (row.Grant != null)
                throw new RegistryConflictException(
                    $"unit {unit} has a pending grant at {row.Grant.Epoch}"
                );
            UnitNode to =
                LiveUnitNode(target)
                ?? throw new RegistryConflictException($"node {target} is not live");
            if (to.Node == row.Owner.Node)
                throw new RegistryConflictException($"node {target} already owns unit {unit}");
            if (UnitNodeLost(row.Owner))
                throw new RegistryConflictException($"the owner of unit {unit} is lost");
            row.Grant = new UnitGrant(to, row.Next);
            row.Next++;
            TouchUnit(row);
            PersistOwnership();
            return row.Grant.Epoch;
        }
    }

    /// <summary>
    /// RegWithdraw (SE-2851): placement no longer wants the handover. The Registry probes the grant's target as for a
    /// frozen unit: "started" commits the flip all the same, "not started" returns the unit to its owner at a new epoch,
    /// which ends the target's shadow. False when no grant is pending or a probe is already out.
    /// </summary>
    internal bool WithdrawUnit(long unit)
    {
        lock (_lock)
        {
            UnitRow row = UnitRowOf(unit);
            if (row.Grant == null || row.Probing)
                return false;
            row.Probing = true;
            TouchUnit(row);
            PersistOwnership();
            return true;
        }
    }

    /// <summary>
    /// SE-2851: the unit's auto-save, written by its owner (or by the owner before the last flip, which saves its final
    /// state after the flip). Kept when its stamp is newer than the stored one; the write is durable on return.
    /// </summary>
    internal bool SaveUnit(
        long unit,
        string node,
        long nodeEpoch,
        long stamp,
        long wallTicks,
        int grids,
        byte[] body
    )
    {
        lock (_lock)
        {
            UnitRow row = UnitRowOf(unit);
            var from = new UnitNode(node, nodeEpoch);
            if (UnitNodeLost(from) || (from != row.Owner && from != row.Previous))
                throw new RegistryConflictException(
                    $"node {node} at epoch {nodeEpoch} neither owns unit {unit} nor owned it before the last flip"
                );
            if (_state.UnitSaves.TryGetValue(unit, out UnitSave? stored) && stored.Stamp >= stamp)
                return false;
            _state.UnitSaves[unit] = new UnitSave
            {
                Unit = unit,
                Node = node,
                Epoch = row.Epoch,
                Stamp = stamp,
                WallTicks = wallTicks,
                Grids = grids,
                Body = Convert.ToBase64String(body),
                Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(body)),
            };
            PersistOwnership();
            return true;
        }
    }

    /// <summary>SE-2851: the unit's newest auto-save, or null.</summary>
    internal UnitSave? UnitSaveOf(long unit)
    {
        lock (_lock)
            return _state.UnitSaves.TryGetValue(unit, out UnitSave? save) ? save : null;
    }

    internal UnitRow? UnitOwner(long unit)
    {
        lock (_lock)
            return _state.Units.TryGetValue(unit, out UnitRow? row) ? row.Copy() : null;
    }

    internal UnitRow[] Units()
    {
        lock (_lock)
            return _state.Units.Values.Select(x => x.Copy()).ToArray();
    }

    /// <summary>
    /// The heartbeat's unit part: applies the node's reports (RegOnAbandon, RegOnStarted, RegOnAnswer, RegOnQuery and the
    /// acknowledgement of decisions it handled) and returns the messages for it (RegResend, RegResendGrant, RegReprobe and
    /// the decisions owed to it).
    /// </summary>
    internal UnitMessage[] UnitHeartbeat(
        string node,
        long epoch,
        IReadOnlyList<UnitReport>? reports
    )
    {
        lock (_lock)
        {
            if (_state.Units.Count == 0)
                return [];
            var from = new UnitNode(node, epoch);
            bool changed = false;
            foreach (UnitReport report in reports ?? [])
                if (_state.Units.TryGetValue(report.Unit, out UnitRow? row))
                    changed |= OnUnitReport(row, from, report);
            if (changed)
                PersistOwnership();
            return UnitMessagesFor(from);
        }
    }

    private bool OnUnitReport(UnitRow row, UnitNode from, UnitReport report)
    {
        bool changed = false;
        // A decision the node handled (acted on, or ignored as outdated) is not repeated.
        if (
            report.Handled > 0
            && row.Tell.RemoveAll(x => x.To == from && x.Epoch <= report.Handled) > 0
        )
            changed = true;
        // RegOnAbandon: out of announcements, the owner keeps the unit and gives the grant back.
        if (report.Abandoned != 0 && row.Grant?.Epoch == report.Abandoned)
        {
            row.Grant = null;
            row.Probing = false;
            changed = true;
        }
        // RegOnStarted: the target simulates at the grant's epoch; its report repeats that until the row has moved.
        if (
            report.Role == UnitReport.Sim
            && row.Grant is { } started
            && started.Target == from
            && report.Epoch == started.Epoch
        )
        {
            Commit(row, [row.Owner]);
            changed = true;
        }
        // RegOnAnswer: the target's answer to the probe binds it.
        if (
            report.Answer is { } answer
            && row.Grant is { } probed
            && probed.Target == from
            && answer.Grant == probed.Epoch
        )
        {
            if (answer.Started)
                Commit(row, [row.Owner]);
            else if (!UnitNodeLost(row.Owner))
                // A promise never to start at this grant: the owner resumes at a new epoch, which outdates the grant.
                SetUnitOwner(row, row.Owner, row.Next, [probed.Target]);
            else if (answer.Shadow)
                // Without the owner, the target takes the unit from its shadow (finding 6: only with one).
                SetUnitOwner(row, probed.Target, row.Next, []);
            else
            {
                // No shadow to resume from: the grant ends and the lost-owner rule decides (ReconcileUnits).
                row.Grant = null;
                row.Probing = false;
            }
            changed = true;
        }
        // RegOnQuery: a stopped source or a shadow without an end marker asks who owns the unit.
        if (report.Query)
        {
            if (row.Grant != null)
            {
                // Decision 1: while a grant is pending, the target is asked first.
                if (!row.Probing)
                {
                    row.Probing = true;
                    changed = true;
                }
            }
            else if (
                !row.Tell.Any(x =>
                    x.To == from && x.Owner == row.Owner.Node && x.Epoch == row.Epoch
                )
            )
            {
                row.Tell.Add(new UnitTell(from, row.Owner.Node, row.Epoch));
                changed = true;
            }
        }
        if (changed)
            TouchUnit(row);
        return changed;
    }

    private UnitMessage[] UnitMessagesFor(UnitNode node)
    {
        var messages = new List<UnitMessage>();
        foreach (UnitRow row in _state.Units.Values)
        {
            bool owner = row.Owner == node;
            foreach (UnitTell tell in row.Tell)
                if (
                    tell.To == node
                    && !(owner && tell.Owner == node.Node && tell.Epoch == row.Epoch)
                )
                    messages.Add(
                        new UnitMessage(row.Unit, UnitMessage.Decision, tell.Epoch, tell.Owner)
                    );
            if (owner)
            {
                // RegResend: the owner hears its row again on every heartbeat.
                messages.Add(
                    new UnitMessage(row.Unit, UnitMessage.Decision, row.Epoch, row.Owner.Node)
                );
                // RegResendGrant: the pending grant until the owner takes it or gives it back.
                if (row.Grant != null && !row.Probing)
                    messages.Add(
                        new UnitMessage(
                            row.Unit,
                            UnitMessage.GrantType,
                            row.Grant.Epoch,
                            row.Grant.Target.Node
                        )
                    );
            }
            // RegReprobe: the target is asked until it answers.
            if (row.Probing && row.Grant?.Target == node)
                messages.Add(new UnitMessage(row.Unit, UnitMessage.Probe, row.Grant.Epoch));
        }
        return messages.ToArray();
    }

    /// <summary>
    /// RegLost and RegReassign, from the lease sweep: a lost grant target returns the unit to its owner at a new epoch; a
    /// lost owner with a pending grant has its target probed; a lost owner without one gives the unit to the owner before
    /// the last flip if that node is live (decision 2), otherwise to the live regular node that owns the fewest units.
    /// </summary>
    private bool ReconcileUnits()
    {
        bool changed = false;
        foreach (UnitRow row in _state.Units.Values)
        {
            bool rowChanged = false;
            if (row.Grant is { } grant && UnitNodeLost(grant.Target))
            {
                if (!UnitNodeLost(row.Owner))
                    SetUnitOwner(row, row.Owner, row.Next, []);
                else
                {
                    row.Grant = null;
                    row.Probing = false;
                }
                rowChanged = true;
            }
            else if (row.Grant != null && !row.Probing && UnitNodeLost(row.Owner))
            {
                row.Probing = true;
                rowChanged = true;
            }
            if (row.Grant == null && UnitNodeLost(row.Owner) && ReassignTarget(row) is { } next)
            {
                SetUnitOwner(row, next, row.Next, []);
                rowChanged = true;
            }
            if (rowChanged)
                TouchUnit(row);
            changed |= rowChanged;
        }
        return changed;
    }

    private UnitNode? ReassignTarget(UnitRow row)
    {
        if (!UnitNodeLost(row.Previous))
            return row.Previous;
        return _state
            .Nodes.Values.Where(x => x.Role == NodeRole.Regular && x.State == NodeState.Active)
            .OrderBy(x => _state.Units.Values.Count(u => u.Owner.Node == x.Node))
            .ThenBy(x => x.Node, StringComparer.Ordinal)
            .Select(x => new UnitNode(x.Node, x.Epoch))
            .FirstOrDefault();
    }

    /// <summary>The grant's target becomes the owner at the grant's epoch (the model's Commit).</summary>
    private void Commit(UnitRow row, IEnumerable<UnitNode> tell)
    {
        UnitGrant grant = row.Grant!;
        UnitNode previous = row.Owner;
        SetUnitOwner(row, grant.Target, grant.Epoch, tell);
        row.Previous = previous;
    }

    /// <summary>The model's SetOwner: writes the row and owes the decision to the nodes in tell and the new owner.</summary>
    private static void SetUnitOwner(
        UnitRow row,
        UnitNode owner,
        long epoch,
        IEnumerable<UnitNode> tell
    )
    {
        row.Owner = owner;
        row.Epoch = epoch;
        row.Grant = null;
        row.Probing = false;
        row.Next = Math.Max(row.Next, epoch + 1);
        foreach (UnitNode to in tell.Append(owner).Distinct())
            if (!row.Tell.Any(x => x.To == to && x.Owner == owner.Node && x.Epoch == epoch))
                row.Tell.Add(new UnitTell(to, owner.Node, epoch));
    }

    /// <summary>A node the Registry has declared lost: Dead, gone, or registered again under a new epoch (a restarted
    /// process knows nothing of the unit).</summary>
    private bool UnitNodeLost(UnitNode node) =>
        !_state.Nodes.TryGetValue(node.Node, out NodeRegistration? row)
        || row.Epoch != node.Epoch
        || row.State == NodeState.Dead;

    private UnitNode? LiveUnitNode(string node) =>
        _state.Nodes.TryGetValue(node, out NodeRegistration? row)
        && row.Role == NodeRole.Regular
        && row.State == NodeState.Active
            ? new UnitNode(row.Node, row.Epoch)
            : null;

    private UnitRow UnitRowOf(long unit) =>
        _state.Units.TryGetValue(unit, out UnitRow? row)
            ? row
            : throw new RegistryConflictException($"unit {unit} has no owner row");

    private void TouchUnit(UnitRow row) => _state.Units.Touch(row.Unit);
}

/// <summary>A node process: a restarted one comes back under a new epoch.</summary>
internal sealed record UnitNode(string Node, long Epoch);

/// <summary>SE-2851: a unit's auto-save: its grids' builders (a partition-save entity body, gzip) with the stamp of the
/// state, so a node the Registry names can resume from the newest of its own copy, its shadow and this.</summary>
internal sealed class UnitSave
{
    public long Unit { get; set; }
    public string Node { get; set; } = "";

    /// <summary>The unit's epoch when it was written.</summary>
    public long Epoch { get; set; }
    public long Stamp { get; set; }
    public long WallTicks { get; set; }
    public int Grids { get; set; }

    /// <summary>Base64 of the body.</summary>
    public string Body { get; set; } = "";
    public string Sha256 { get; set; } = "";
}

/// <summary>A pending grant: the target and the unit epoch it will own the unit at.</summary>
internal sealed record UnitGrant(UnitNode Target, long Epoch);

/// <summary>A decision the Registry owes a node: <paramref name="Owner"/> owns the unit at <paramref name="Epoch"/>.</summary>
internal sealed record UnitTell(UnitNode To, string Owner, long Epoch);

/// <summary>The owner row of a unit (GhostFlip's <c>reg</c>, one per unit; durable in the Registry store).</summary>
internal sealed class UnitRow
{
    public long Unit { get; set; }
    public UnitNode Owner { get; set; } = new("", 0);

    /// <summary>The unit epoch the owner holds the unit at.</summary>
    public long Epoch { get; set; }

    /// <summary>The owner before the last flip: the first choice when the owner is lost (decision 2).</summary>
    public UnitNode Previous { get; set; } = new("", 0);

    public UnitGrant? Grant { get; set; }

    /// <summary>The next unit epoch; epochs are never reused.</summary>
    public long Next { get; set; }

    /// <summary>A recovery of the pending grant is in progress: its target is probed (the model's <c>rec</c>).</summary>
    public bool Probing { get; set; }

    /// <summary>Decisions owed to nodes, repeated in their heartbeat answers until they report them handled.</summary>
    public List<UnitTell> Tell { get; set; } = [];

    public UnitRow Copy() =>
        new()
        {
            Unit = Unit,
            Owner = Owner,
            Epoch = Epoch,
            Previous = Previous,
            Grant = Grant,
            Next = Next,
            Probing = Probing,
            Tell = [.. Tell],
        };
}

/// <summary>
/// A node's report of one unit in its heartbeat. <paramref name="Role"/> is what it holds: <see cref="Sim"/>,
/// <see cref="Shadow"/> or <see cref="Stopped"/>, at unit epoch <paramref name="Epoch"/>. <paramref name="Handled"/> is the
/// newest decision epoch it has acted on or ignored as outdated; <paramref name="Query"/> asks who owns the unit (a
/// stopped source or a shadow without an end marker); <paramref name="Abandoned"/> gives a grant back;
/// <paramref name="Answer"/> answers the probe.
/// </summary>
internal sealed record UnitReport(
    long Unit,
    string Role,
    long Epoch,
    long Handled = 0,
    bool Query = false,
    long Abandoned = 0,
    UnitAnswer? Answer = null
)
{
    public const string Sim = "sim";
    public const string Shadow = "shadow";
    public const string Stopped = "stopped";
}

/// <summary>The target's answer to a probe at grant epoch <paramref name="Grant"/>: started, or a promise never to start at
/// it; and whether it holds a shadow of that grant (finding 6).</summary>
internal sealed record UnitAnswer(long Grant, bool Started, bool Shadow);

/// <summary>
/// A message for a node in its heartbeat answer: <see cref="Decision"/> (<paramref name="Node"/> owns the unit at
/// <paramref name="Epoch"/>), <see cref="GrantType"/> (to the owner: hand the unit to <paramref name="Node"/> at
/// <paramref name="Epoch"/>) or <see cref="Probe"/> (to a grant's target: started at <paramref name="Epoch"/>?).
/// </summary>
internal sealed record UnitMessage(long Unit, string Type, long Epoch, string? Node = null)
{
    public const string Decision = "decision";
    public const string GrantType = "grant";
    public const string Probe = "probe";
}
