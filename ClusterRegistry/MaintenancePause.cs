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

    // SE-2830: a regular node with nothing to simulate is not waited for: a hot spare that a rotation restarted just
    // before the request held every player for its world load. That test read the partition rows, which are gone
    // (SE-2946), so no regular node is waited for: the known units-only gap of counting the nodes that own units.
    internal bool AllPaused()
    {
        lock (_lock)
        {
            DateTimeOffset now = _clock();
            return _maintenanceId != null
                && WorldAuthorityLive()
                && _state
                    .Nodes.Values.Where(n => n.State is NodeState.Active or NodeState.Closed)
                    .All(n =>
                        n.State == NodeState.Active
                            && (n.Serving || n.Spare)
                            && PauseAcknowledged(n, now)
                        || n.Role == NodeRole.Regular
                    );
        }
    }

    private bool PauseAcknowledged(NodeRegistration node, DateTimeOffset now) =>
        _pausedNodes.TryGetValue((node.Node, node.Epoch), out var report)
        && now - report.Seen < _leaseTtl
        && now < node.LeaseExpires;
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

    private bool ReadyToResume() => SwapLinksBack() && _registry!.AllPaused();

    // A timeout cannot authorize play under an absent authority. Failover still runs while we wait.
    private void RecoverPause()
    {
        Console.Error.WriteLine("maintenance waiting for a serving authority and paused nodes");
        new Thread(() =>
        {
            while (!_stop.IsSet && !ReadyToResume())
                Thread.Sleep(250);
            if (_stop.IsSet)
                return;
            Thaw();
            ReleaseWorld();
            Volatile.Write(ref _swapRunning, 0);
        })
        {
            IsBackground = true,
            Name = "Maintenance-Recovery",
        }.Start();
    }
}
