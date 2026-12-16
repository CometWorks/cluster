using System.Text.Json;
using System.Text.Json.Serialization;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

/// <summary>One approved slot. <paramref name="Spare"/> designates a regular slot a hot spare at the start of a generation
/// (ManagedDeployment.md "Hot spares"); which slots are spares changes at runtime as spares replace dead nodes.</summary>
internal sealed record ManagedSlot(
    string SlotKey,
    string Host,
    string Node,
    string Endpoint,
    NodeRole Role,
    bool Spare = false
);

/// <summary><paramref name="RecoveryUpdate"/>: a recovery start that also takes a new revision or slot inventory, so a
/// cluster whose every stop ends dirty can still receive the build that fixes it (#1296).</summary>
internal sealed record ManagedDeployment(
    string Revision,
    Guid StartGeneration,
    ManagedSlot[] Slots,
    bool Recover = false,
    bool RecoveryUpdate = false
);

internal sealed record ManagedRestore(Guid RestoreId, string Revision);

internal sealed record ManagedProof(string Node, long Epoch, string Revision);

internal sealed partial class GatewayRegistry
{
    internal static ManagedDeployment? ReadManagedDeployment()
    {
        string? path = Environment.GetEnvironmentVariable("CLUSTER_MANAGED_DEPLOYMENT");
        if (string.IsNullOrWhiteSpace(path))
            return null;
        if (new FileInfo(path).Length > 1024 * 1024)
            throw new InvalidDataException("Managed deployment exceeds 1 MiB.");
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonStringEnumConverter() },
        };
        var deployment =
            JsonSerializer.Deserialize<ManagedDeployment>(File.ReadAllBytes(path), json)
            ?? throw new InvalidDataException("Managed deployment is empty.");
        if (
            !Guid.TryParse(
                Environment.GetEnvironmentVariable("CLUSTER_START_GENERATION"),
                out var generation
            )
            || generation == Guid.Empty
        )
            throw new InvalidDataException("A managed start generation is required.");
        string? recovery = Environment.GetEnvironmentVariable("CLUSTER_START_RECOVERY");
        bool recover = false,
            update = recovery == "update";
        if (recovery is not null && !update && !bool.TryParse(recovery, out recover))
            throw new InvalidDataException("Invalid managed recovery flag.");
        return deployment with
        {
            StartGeneration = generation,
            Recover = recover || update,
            RecoveryUpdate = update,
        };
    }

    // Called once during construction, before exposing any API. The immutable manifest is
    // authorized by Host; restarting a process is never authorization to undo a shutdown.
    private void InitializeManagedDeployment(ManagedDeployment deployment, string directory)
    {
        if (
            string.IsNullOrWhiteSpace(deployment.Revision)
            || deployment.Revision.Length > 128
            || deployment.StartGeneration == Guid.Empty
            || deployment.Slots is null
            || deployment.Slots.Length is < 2 or > 256
            || deployment.Slots.Count(slot => slot.Role == NodeRole.WA) is < 1 or > 2 // SE-2155: a second one is the warm standby
            || !deployment.Slots.Any(slot => slot.Role == NodeRole.Regular)
            || deployment.Slots.Any(slot =>
                string.IsNullOrWhiteSpace(slot.Host)
                || string.IsNullOrWhiteSpace(slot.SlotKey)
                || string.IsNullOrWhiteSpace(slot.Node)
                || string.IsNullOrWhiteSpace(slot.Endpoint)
                || !Enum.IsDefined(slot.Role)
            )
            || deployment.Slots.Select(slot => slot.SlotKey).Distinct().Count()
                != deployment.Slots.Length
            || deployment.Slots.Select(slot => slot.Node).Distinct().Count()
                != deployment.Slots.Length
            || deployment.Slots.Any(slot => slot.Spare && slot.Role != NodeRole.Regular)
            || !deployment.Slots.Any(slot => slot.Role == NodeRole.Regular && !slot.Spare)
        )
            throw new InvalidDataException("Invalid managed deployment inventory.");
        string restorePath = Path.Combine(directory, "managed-restore.json");
        if (File.Exists(restorePath))
        {
            var restore =
                JsonSerializer.Deserialize<ManagedRestore>(
                    File.ReadAllBytes(restorePath),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)
                ) ?? throw new InvalidDataException("Missing restore authorization.");
            if (restore.RestoreId == Guid.Empty)
                throw new InvalidDataException("Invalid restore authorization.");
            if (_state.LastManagedRestore != restore.RestoreId)
            {
                if (
                    restore.Revision != deployment.Revision
                    || _state.ManagedDeployment?.Revision == deployment.Revision
                )
                    throw new RegistryConflictException(
                        "Restore authorization must match a newly prepared deployment revision with rotated credentials."
                    );
                FenceManagedIncarnations();
                _state.Executors.Clear();
                _state.NodePlan.Clear();
                foreach (var slot in deployment.Slots)
                    _state.NodePlan.Add(
                        slot.SlotKey,
                        new(slot.SlotKey, slot.Host, slot.Role, NodeDesiredState.Wanted)
                    );
                _state.ManagedDeployment = deployment;
                SeedManagedSpares(deployment);
                _state.ManagedProofs.Clear();
                _state.PluginStore.Restored();
                _state.PluginLifecycles.Clear();
                _state.LastManagedRestore = restore.RestoreId;
                _state.CleanShutdown = null;
                _state.LastShutdown = null;
                _state.ShutdownStarted = null;
                _state.ShutdownNodes.Clear();
                _state.Phase = ClusterPhase.Bootstrapping;
                _state.Startup = StartupKind.Recovery;
                Persist();
                Flush();
            }
        }
        var previous = _state.ManagedDeployment;
        if (previous is not null && previous.StartGeneration == deployment.StartGeneration)
        {
            // SE-2097: a confirmed roll changed the revision of this generation; the Gateway's own bundle, which a
            // roll never replaces, still names the one before.
            if (
                _state.ManagedRoll is { State: Admin.RollState.Confirmed } confirmed
                && confirmed.Candidate == previous.Revision
                && confirmed.From == deployment.Revision
                && previous.Slots.SequenceEqual(deployment.Slots)
            )
                return;
            // SE-2104: a Gateway swapped onto a candidate bundle reads that bundle's manifest. The swap authorized its
            // revision; the nodes keep the deployment's.
            bool swapped =
                previous.Revision != deployment.Revision
                && deployment.Revision == _state.GatewayRevision;
            if (
                previous.Revision != deployment.Revision && !swapped
                || !previous.Slots.SequenceEqual(deployment.Slots)
            )
                throw new RegistryConflictException(
                    "A start generation cannot change deployment inputs."
                );
            if (!swapped && _state.GatewayRevision != null)
            {
                // Back on the deployment's own Gateway build (the swap back).
                _state.GatewayRevision = null;
                Persist();
                Flush();
            }
            return; // Preserve drains, failures, pending kills and operator changes.
        }
        bool recoveryStart = deployment.Recover && previous is not null;
        if (
            deployment.Recover
            && (
                previous is null
                || !deployment.RecoveryUpdate
                    && (
                        previous.Revision != deployment.Revision
                        || !previous.Slots.SequenceEqual(deployment.Slots)
                    )
            )
        )
            throw new RegistryConflictException(
                "Recovery requires the unchanged managed deployment inventory."
            );
        if (
            !recoveryStart
            && (
                previous is null
                    ? _state.Nodes.Count != 0 || _state.NodePlan.Count != 0
                    : _state.Phase != ClusterPhase.Down || !IsWarmShutdown(_state.CleanShutdown)
            )
        )
            throw new RegistryConflictException(
                "A new managed generation requires clean Down or explicit stopped-fleet recovery."
            );
        if (recoveryStart)
        {
            // Host must prove the entire fleet stopped before authorizing this generation.
            // Keep saves and plugin records; invalidate only obsolete runtime authority and operations.
            FenceManagedIncarnations();
            _state.Executors.Clear();
        }
        _state.Startup =
            previous is null || recoveryStart ? StartupKind.Recovery : StartupKind.Warm;
        _state.LastShutdown = _state.CleanShutdown;
        if (_state.Startup == StartupKind.Warm)
            _startedFromGlobal = _state.LastShutdown?.GlobalRef;
        _state.CleanShutdown = null;
        _state.ShutdownStarted = null;
        _state.ShutdownNodes.Clear();
        _state.NodePlan.Clear();
        foreach (var slot in deployment.Slots)
            _state.NodePlan.Add(
                slot.SlotKey,
                new(slot.SlotKey, slot.Host, slot.Role, NodeDesiredState.Wanted)
            );
        _state.ManagedDeployment = deployment;
        _state.GatewayRevision = null;
        SeedManagedSpares(deployment);
        _state.ManagedProofs.Clear();
        _state.Phase = ClusterPhase.Bootstrapping;
        Persist();
        Flush();
    }

    /// <summary>The managed deployment's revision, the one its nodes run; null when unmanaged.</summary>
    public string? ManagedDeploymentRevision
    {
        get
        {
            lock (_lock)
                return _state.ManagedDeployment?.Revision;
        }
    }

    /// <summary>SE-2104: the revision of the bundle the running Gateway was started from, when a Gateway swap put it on
    /// another bundle than the deployment's; null on the deployment's own.</summary>
    public string? GatewayRevision
    {
        get
        {
            lock (_lock)
                return _state.GatewayRevision;
        }
    }

    /// <summary>SE-2104, before a Gateway swap exits: the next Gateway may start this generation from the bundle of
    /// <paramref name="revision"/>. The deployment's own revision needs no authorization. Returns the revision
    /// authorized before, for <see cref="RestoreGatewayRevision"/>.</summary>
    public string? AuthorizeGatewayRevision(string revision)
    {
        lock (_lock)
        {
            ManagedDeployment deployment =
                _state.ManagedDeployment
                ?? throw new RegistryConflictException(
                    "A Gateway swap needs a managed deployment."
                );
            string? previous = _state.GatewayRevision;
            if (revision != deployment.Revision)
                _state.GatewayRevision = revision;
            Persist();
            Flush();
            return previous;
        }
    }

    /// <summary>SE-2418: takes back an authorization of a Gateway swap that failed before its exit, so no Gateway
    /// starts this generation from a bundle no swap moved it to.</summary>
    public void RestoreGatewayRevision(string? previous)
    {
        lock (_lock)
        {
            _state.GatewayRevision = previous;
            Persist();
            Flush();
        }
    }

    /// <summary>
    /// Every generation starts with the approved spare slots, before any node registers, so no spare is ever
    /// placement-eligible. At runtime the set moves: a promoted spare serves and the dead node's slot comes back as
    /// the spare (PromoteSparesForDeadNodes). Replaying a generation keeps the moved set.
    /// </summary>
    private void SeedManagedSpares(ManagedDeployment deployment)
    {
        _state.SpareNodes.Clear();
        _state.ManagedRotation = null; // SE-1168: a new generation starts from the approved spares, so no recycle carries over
        _state.ManagedRoll = null; // SE-2095: and from one revision: its Hosts staged no candidate
        foreach (var slot in deployment.Slots.Where(slot => slot.Spare))
            _state.SpareNodes.Add(slot.Node);
        foreach (var node in _state.Nodes.Values)
            node.Spare = _state.SpareNodes.Contains(node.Node);
    }

    private void FenceManagedIncarnations()
    {
        foreach (var node in _state.Nodes.Values)
        {
            node.State = NodeState.Dead;
            node.Serving = false;
        }
        foreach (var owner in _state.Partitions.Values)
        {
            owner.Node = null;
            owner.Epoch = 0;
            owner.Generation++;
            owner.LeaseExpires = DateTimeOffset.MinValue;
            owner.Recovering = false;
            Touch(owner);
        }
        _state.WorldAuthority.Node = null;
        _state.WorldAuthority.Epoch = 0;
        _state.WorldAuthority.Generation++;
        _state.WorldAuthority.LeaseExpires = DateTimeOffset.MinValue;
        _state.WorldAuthority.ControlEndpoint = null;
        foreach (
            var handover in _state.Handovers.Values.Where(h =>
                h.State is HandoverState.Begun or HandoverState.Active
            )
        )
        {
            handover.State = HandoverState.Aborted;
            Touch(handover);
        }
        _state.AdminOperations.Clear();
    }

    private void ValidateManagedReport(
        Admin.ExecutorPollRequest request,
        Admin.ExecutorNodeReport report
    )
    {
        if (_state.ManagedDeployment is not { } deployment)
            return;
        var slot = deployment.Slots.SingleOrDefault(slot => slot.SlotKey == report.SlotKey);
        if (
            slot is null
            || slot.Host != request.Host
            || request.DeploymentRevision != deployment.Revision
                // SE-2097: after a confirm, until Quasar promotes the candidate on this Host
                && !(
                    _state.ManagedRoll is { State: Admin.RollState.Confirmed } confirmed
                    && request.DeploymentRevision == confirmed.From
                )
            || report.Node is not null && report.Node != slot.Node
        )
            throw new RegistryConflictException(
                "Executor observation does not match the active deployment."
            );
    }

    private void RecordManagedReports(Admin.ExecutorPollRequest request)
    {
        // Executor readiness observes process startup. Only the runtime may prove live config.
        foreach (var report in request.Reports)
            if (
                report.Epoch > 0
                && _state.Nodes.TryGetValue(report.Node ?? "", out var node)
                && node.Epoch == report.Epoch
                && report.State == Admin.NodeObservation.Failed
                && report.Failure?.StartsWith("configuration_drift:", StringComparison.Ordinal)
                    == true
            )
                RecordManagedHeartbeat(node, request.DeploymentRevision, false, report.Failure);
    }

    private void RecordManagedHeartbeat(
        NodeRegistration node,
        string? revision,
        bool verified,
        string? failure
    )
    {
        if (_state.ManagedDeployment is not { } deployment)
            return;
        var slot = deployment.Slots.Single(s => s.Node == node.Node);
        if (
            verified
            && RevisionAdmitted(revision)
            && failure is null
            && node.State == NodeState.Active
        )
            _state.ManagedProofs[slot.SlotKey] = new(node.Node, node.Epoch, revision);
        else
        {
            _state.ManagedProofs.Remove(slot.SlotKey);
            if (
                node.State == NodeState.Active
                && (failure is not null || !RevisionAdmitted(revision))
            )
            {
                CloseNode(node.Node, node.Epoch);
                var plan = _state.NodePlan[slot.SlotKey];
                plan.IncumbentNode = node.Node;
                plan.IncumbentEpoch = node.Epoch;
                plan.IncumbentAction = NodeIncumbentAction.Draining;
                // A replacement with identical bad configuration would repeat the same failure.
                // Hold this slot until a corrected deployment or explicit operator action.
                plan.Desired = NodeDesiredState.Draining;
                plan.LastFailure = failure ?? "deployment_revision_mismatch";
                Persist();
            }
        }
    }

    // A previous incarnation's Empty row can pass the holder check before any regular slot serves.
    internal bool ReadyForFirstRetention()
    {
        lock (_lock)
            return _state.ManagedDeployment is not { } deployment || ManagedStartServes(deployment);
    }

    private void AdvanceManagedReadiness()
    {
        if (
            _state.ManagedDeployment is { } deployment
            && _state.Phase == ClusterPhase.Bootstrapping
            && ManagedStartServes(deployment)
        )
        {
            if (!ManagedSlotsServe(deployment))
                Console.WriteLine(
                    "managed start: serving without region slot(s) "
                        + string.Join(
                            ", ",
                            deployment
                                .Slots.Where(slot =>
                                    slot.Role == NodeRole.Regular && !SlotServes(slot)
                                )
                                .Select(slot => slot.SlotKey + "@" + slot.Host)
                        )
                        + " after their start grace; their partitions recover on the hosts that serve, and their nodes "
                        + "join through balancing when they come back (SE-2663)"
                );
            _state.Phase = ClusterPhase.Serving;
            Emit(
                "cluster.phase",
                data: new Dictionary<string, string> { ["phase"] = nameof(ClusterPhase.Serving) }
            );
            Persist();
        }
    }

    // SE-2155: every regular slot and the World Authority serve. A second World Authority slot is the standby,
    // which never registers until a swap or failover promotes it.
    private bool ManagedSlotsServe(ManagedDeployment deployment) =>
        deployment.Slots.Where(slot => slot.Role == NodeRole.Regular).All(SlotServes)
        && deployment.Slots.Where(slot => slot.Role == NodeRole.WA).Any(SlotServes);

    /// <summary>
    /// SE-2663: what a cold start needs before it serves. The slots on the main host and the World Authority always;
    /// the slots of a region host only until its start grace (the region's link-loss hold, <see cref="RegionLinkHosts"/>)
    /// has passed since this Registry loaded. A region host that is down or broken at a start then leaves the cluster
    /// Degraded (<see cref="MissingRegionHosts"/>) instead of Bootstrapping for good. Its partitions recover on the main
    /// host as any unowned partition does (after the late-save hold), and its nodes join through balancing when the
    /// host comes back.
    /// </summary>
    private bool ManagedStartServes(ManagedDeployment deployment)
    {
        if (ManagedSlotsServe(deployment))
            return true;
        DateTimeOffset now = _clock();
        return deployment
                .Slots.Where(slot => slot.Role == NodeRole.Regular)
                .All(slot =>
                    SlotServes(slot)
                    || RegionLinkHosts.TryGetValue(slot.Host, out double grace)
                        && now >= _loadedAt + TimeSpan.FromSeconds(grace)
                )
            && deployment.Slots.Where(slot => slot.Role == NodeRole.Regular).Any(SlotServes)
            && deployment.Slots.Where(slot => slot.Role == NodeRole.WA).Any(SlotServes);
    }

    /// <summary>SE-2663: the region hosts none of whose regular slots serves. A single node of a host that restarts (a
    /// rotation) does not count: the host is there.</summary>
    private string[] MissingRegionHosts(ManagedDeployment deployment) =>
        deployment
            .Slots.Where(slot =>
                slot.Role == NodeRole.Regular && RegionLinkHosts.ContainsKey(slot.Host)
            )
            .GroupBy(slot => slot.Host, StringComparer.OrdinalIgnoreCase)
            .Where(host => !host.Any(SlotServes))
            .Select(host => host.Key)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private bool SlotServes(ManagedSlot slot) =>
        _state.Nodes.TryGetValue(slot.Node, out var node) && node.Serving && ManagedNodeReady(node);

    private bool ManagedNodeReady(NodeRegistration node) =>
        _state.ManagedDeployment is not { } deployment
        || node.State == NodeState.Active
            && node.LeaseExpires > _clock()
            && _state.ManagedProofs.Values.Any(proof =>
                proof.Node == node.Node
                && proof.Epoch == node.Epoch
                && RevisionAdmitted(proof.Revision)
            );
}
