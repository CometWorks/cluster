namespace ClusterRegistry;

internal sealed partial class GatewayRegistry
{
    private volatile string? _maintenanceId;
    private readonly Dictionary<
        (string Node, long Epoch),
        (long Pulse, DateTimeOffset Seen)
    > _pausedNodes = new();
    internal string? MaintenanceId => _maintenanceId;

    internal bool RotationInProgress()
    {
        lock (_lock)
            return _state.ManagedRotation != null
                || _state.ManagedRoll?.State
                    == CometWorks.ClusterGateway.AdminContract.V1.RollState.Rolling;
    }

    internal void SetMaintenance(string? id)
    {
        lock (_lock)
        {
            _pausedNodes.Clear();
            _maintenanceId = id;
        }
    }

    // Only an advancing game-thread pulse for this pause can reset stall detection.
    private void ObservePause(NodeRegistration node, string? id, long pulse, DateTimeOffset now)
    {
        if (id == null || id != _maintenanceId || pulse <= 0)
            return;
        var key = (node.Node, node.Epoch);
        if (_pausedNodes.TryGetValue(key, out var previous) && previous.Pulse >= pulse)
            return;
        _pausedNodes[key] = (pulse, now);
        node.SimulationProgress = now;
    }

    // SE-2830: a regular node that simulates nothing is not waited for. A hot spare that a rotation restarted just
    // before the request held every player for its world load. Such a node takes no lost owner's unit until it has
    // acknowledged (ReassignTarget), so it cannot start simulating behind the barrier.
    internal bool AllPaused()
    {
        lock (_lock)
        {
            DateTimeOffset now = _clock();
            HashSet<UnitNode> working = WorkingNodes();
            return _maintenanceId != null
                && WorldAuthorityLive()
                && _state
                    .Nodes.Values.Where(n => n.State is NodeState.Active or NodeState.Closed)
                    .All(n =>
                        n.State == NodeState.Active
                            && (n.Serving || n.Spare)
                            && PauseAcknowledged(n, now)
                        || n.Role == NodeRole.Regular && !working.Contains(new(n.Node, n.Epoch))
                    );
        }
    }

    private bool PauseAcknowledged(NodeRegistration node, DateTimeOffset now) =>
        _pausedNodes.TryGetValue((node.Node, node.Epoch), out var report)
        && now - report.Seen < _leaseTtl
        && now < node.LeaseExpires;

    /// <summary>SE-2943: the node incarnations that simulate something: a unit they own or are granted, or a living
    /// body they hold (a body alone moves and is saved in its node's heartbeat). SE-3095: a body aboard a unit is where
    /// its unit is (<see cref="LeftWithCarrier"/>). Caller holds _lock.</summary>
    private HashSet<UnitNode> WorkingNodes()
    {
        HashSet<UnitNode> nodes = [];
        foreach (UnitRow row in _state.Units.Values)
        {
            if (!row.Offline)
                nodes.Add(row.Owner);
            if (row.Grant != null)
                nodes.Add(row.Grant.Target);
        }
        foreach (CharacterUnitRow body in _state.CharacterUnits.Values)
            if (!body.Dead && body.Character != 0 && !LeftWithCarrier(body))
                nodes.Add(new(body.Node, body.NodeEpoch));
        return nodes;
    }

    /// <summary>
    /// SE-3095: the body's unit is offline or on another node than the row says, and the body went with it. The row of a
    /// logged-off player keeps the node that unloaded the unit until another node loads the unit and reports the body, so a
    /// retiring node without a unit or body was held for the whole <c>UnitDrainPatience</c>. A node that kept the body
    /// reports it alone, so the row counts until the node has sampled its bodies for <see cref="CharacterCarrierHold"/>
    /// since it last reported this one. Caller holds _lock.
    /// </summary>
    private bool LeftWithCarrier(CharacterUnitRow body) =>
        !body.Transit
        && body.Carrier != 0
        && _state.Units.TryGetValue(body.Carrier, out UnitRow? carrier)
        && (carrier.Offline || carrier.Owner != new UnitNode(body.Node, body.NodeEpoch))
        && _state.Nodes.TryGetValue(body.Node, out NodeRegistration? node)
        && BodiesAsOf(node) - body.At >= CharacterCarrierHold.TotalMilliseconds;

    /// <summary>SE-2943: <paramref name="node"/>'s current incarnation simulates something (<see cref="WorkingNodes"/>): the
    /// pause waits for it, and a retiring node does not close on it (ScaleInPass).</summary>
    internal bool Working(string node)
    {
        lock (_lock)
            return _state.Nodes.TryGetValue(node, out NodeRegistration? row)
                && WorkingNodes().Contains(new(node, row.Epoch));
    }

    /// <summary>SE-2943 (found by SE-2946): the nodes a unit keeps awake, as the node's own rule has it
    /// (UnitService.KeepsAwake): the owner of an online unit (simulating or parking it) and a grant's target (shadowing
    /// it). Such a node never ticks at dormant.hz, so the roll's sim speed gate must not count it dormant. A living body
    /// alone does not keep a node awake, so it is not counted here.</summary>
    internal HashSet<string> UnitAwakeNodes()
    {
        lock (_lock)
        {
            HashSet<string> nodes = [];
            foreach (UnitRow row in _state.Units.Values)
            {
                if (!row.Offline)
                    nodes.Add(row.Owner.Node);
                if (row.Grant != null)
                    nodes.Add(row.Grant.Target.Node);
            }
            return nodes;
        }
    }

    // A node the barrier does not count takes no unit while the pause holds.
    private bool UncountedDuringPause(NodeRegistration node) =>
        _maintenanceId != null
        && !PauseAcknowledged(node, _clock())
        && !WorkingNodes().Contains(new(node.Node, node.Epoch));
}

internal sealed partial class DirectGateway
{
    private string PausePath => Path.Combine(_options.RegistryDirectory!, "maintenance-pause.id");

    private string? PauseRefusal()
    {
        if (_registry == null || _registry.MaintenanceId != null)
            return "Maintenance already active or no registry.";
        if (_registry.RotationInProgress())
            return "A node rotation or roll is in progress.";
        foreach (
            var node in _registry
                .Nodes()
                .Where(n => n.State is NodeState.Active or NodeState.Closed)
        )
        {
            if (!ClusterProtocol.Compatibility.CanPause(node.Compatibility))
                return $"Node {node.Node} does not support maintenance pauses.";
            if (node.State != NodeState.Active || !(node.Serving || node.Spare))
                return $"Node {node.Node} is draining or starting.";
        }
        return null;
    }

    private void PauseWorld()
    {
        if (!_rotation.Wait(TimeSpan.FromSeconds(1)))
            throw new InvalidOperationException("A node rotation is in progress.");
        try
        {
            if (PauseRefusal() is { } reason)
                throw new InvalidOperationException(reason);
            string id = Guid.NewGuid().ToString("N");
            File.WriteAllText(PausePath + ".tmp", id);
            File.Move(PausePath + ".tmp", PausePath);
            _registry!.SetMaintenance(id);
            if (_registry.RotationInProgress())
                throw new InvalidOperationException(
                    "A rotation began during maintenance preparation."
                );
            Console.WriteLine($"maintenance requested id={id}");
        }
        finally
        {
            _rotation.Release();
        }
    }

    private void ReleaseWorld()
    {
        if (_registry!.MaintenanceId == null)
            return;
        File.Delete(PausePath);
        _registry.SetMaintenance(null);
        Console.WriteLine("maintenance resumed");
    }

    // A reply from the previous phase cannot prove the game thread has seen the freeze or the new WA.
    private void RenewPause()
    {
        if (_registry!.MaintenanceId != null)
            _registry.SetMaintenance(Guid.NewGuid().ToString("N"));
    }

    // SE-2943: a body move's node calls run on a held game thread too (the game's invoke queue runs outside the session
    // update), so the pause also waits for the moves under way; no new one starts while it holds (BeginBodyMove).
    private bool ReadyToResume() =>
        SwapLinksBack() && _registry!.AllPaused() && Volatile.Read(ref _bodyMoves) == 0;

    // A timeout cannot authorize play under an absent authority. Failover still runs while we wait.
    private void RecoverPause(Action? recovered = null)
    {
        Console.Error.WriteLine("maintenance waiting for a serving authority and paused nodes");
        new Thread(() =>
        {
            while (!_stop.IsSet && !ReadyToResume())
                Thread.Sleep(250);
            if (_stop.IsSet)
                return;
            Thaw([]);
            ReleaseWorld();
            recovered?.Invoke();
            Volatile.Write(ref _swapRunning, 0);
        })
        {
            IsBackground = true,
            Name = "Maintenance-Recovery",
        }.Start();
    }
}
