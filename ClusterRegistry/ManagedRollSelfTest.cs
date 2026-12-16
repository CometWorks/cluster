using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2095: a roll round moves every regular slot of a managed deployment onto a candidate revision. The candidate's
    /// nodes are refused before the round and admitted during it; the spare restarts on the candidate first, then each
    /// serving node, oldest first, drains into the candidate spare and its slot respawns from the candidate (the executor
    /// plan names the revision). The round ends Rolled with every slot assigned and running the candidate, a revision
    /// outside the pair is still closed, a Gateway restart keeps the round, and the World Authority is left alone.
    /// A second fleet shows the gates: a slow node after a step stops the round there, a resume continues it, and an
    /// operator abort stops it too. Red before SE-2095: the candidate's join is refused.
    /// </summary>
    private static void TestManagedRoll()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("managed-roll: " + what);
        }
        const string current = "config",
            candidate = "config-candidate";
        string[] regulars = ["r1", "r2", "r3", "s1"];
        ManagedDeployment deployment = new(
            current,
            Guid.NewGuid(),
            [
                .. regulars.Select(
                    (node, i) =>
                        new ManagedSlot(
                            node,
                            "host-1",
                            node,
                            "127.0.0.1:" + (28530 + i),
                            NodeRole.Regular,
                            Spare: node == "s1"
                        )
                ),
                new("wa", "host-1", "wa", "127.0.0.1:28539", NodeRole.WA),
            ]
        );

        // One fleet: registry, executor lease, nodes registered on the current revision, three partitions.
        RollFleet Boot(string root)
        {
            var fleet = new RollFleet(root, deployment);
            foreach (string node in regulars)
                fleet.Register(node, current);
            fleet.Registry.RegisterNode(
                Join("wa", "127.0.0.1:28539", Guid.NewGuid()) with
                {
                    Role = NodeRole.WA,
                }
            );
            fleet.Revisions["wa"] = current;
            fleet.Beat();
            Check(fleet.Registry.Lifecycle().Phase == ClusterPhase.Serving, "the cluster serves");
            fleet.Own(1, "r1");
            fleet.Own(2, "r2");
            fleet.Own(3, "r3");
            fleet.Registry.SetHandoverConfig(
                new Dictionary<string, string?>
                {
                    [GatewayRegistry.RotationLifetimeKey] = "0",
                    [GatewayRegistry.RollSettleKey] = "5",
                    [GatewayRegistry.RollStepTimeoutKey] = "300",
                }
            );
            return fleet;
        }

        string regionalRoot = Path.Combine(
            Path.GetTempPath(),
            "cluster-regional-roll-" + Guid.NewGuid()
        );
        try
        {
            var split = deployment with
            {
                Slots =
                [
                    .. deployment.Slots.Select(s =>
                        s.Node == "r2" ? s with { Host = "host-2" } : s
                    ),
                ],
            };
            using var regional = new RollFleet(regionalRoot, split);
            regional.Registry.RegionLinkHosts = new Dictionary<string, double> { ["host-2"] = 60 };
            foreach (string node in regulars)
                regional.Register(node, current, "same-machine");
            regional.Registry.RegisterNode(
                Join("wa", "127.0.0.1:28539", Guid.NewGuid()) with
                {
                    Role = NodeRole.WA,
                }
            );
            regional.Revisions["wa"] = current;
            Check(
                regional.Live("r2").Host == "host-2" && regional.Live("s1").Host == "host-1",
                "a shared machine name must not hide a managed region"
            );
            regional.Live("r2").Host = "same-machine";
            regional.Registry.SetHandoverConfig(
                new Dictionary<string, string?> { [GatewayRegistry.RollSettleKey] = "2" }
            );
            regional.Restart();
            regional.Registry.RegionLinkHosts = new Dictionary<string, double> { ["host-2"] = 60 };
            Check(regional.Live("r2").Host == "host-2", "repair pre-upgrade rows at restart");
            Check(
                !regional.Registry.ReadyForFirstRetention(),
                "registration alone cannot start scheduled retention"
            );
            regional.Tick(2);
            Check(
                regional.Registry.ReadyForFirstRetention(),
                "start scheduled retention on current proofs"
            );
            Check(regional.Registry.Lifecycle().Phase == ClusterPhase.Serving, "both hosts serve");
            try
            {
                regional.Registry.StartRoll(new(candidate), "self-test");
                throw new InvalidOperationException("the remote host would drain across the WAN");
            }
            catch (RegistryConflictException error)
            {
                Check(error.Message.Contains("host-2 has no local hot spare"), error.Message);
            }
            Check(regional.Registry.RollStatus().Candidate == null, "refusal leaves no candidate");
            regional.Own(7, "r2");
            NodeRegistration restarted = regional.Register("r2", current);
            Check(
                !restarted.Spare && regional.Live("s1").Spare,
                "a crash without a local spare must not take another region's spare"
            );
        }
        finally
        {
            Directory.Delete(regionalRoot, true);
        }

        string root = Path.Combine(Path.GetTempPath(), "cluster-managed-roll-" + Guid.NewGuid());
        RollFleet? fleet = null;
        try
        {
            fleet = Boot(root);
            GatewayRegistry registry = fleet.Registry;
            bool refused = false;
            try
            {
                registry.RegisterNode(
                    Join("s1", "127.0.0.1:28533", Guid.NewGuid()) with
                    {
                        ClusterConfigHash = candidate,
                    }
                );
            }
            catch (RegistryConflictException error)
                when (error.Message.Contains("cluster config hash"))
            {
                refused = true;
            }
            Check(refused, "a candidate node is refused before a roll");
            Check(fleet.Tick(30) == null, "no step without a roll");

            registry.RegionLinkHosts = new Dictionary<string, double> { ["host-1"] = 60 };
            registry.RegionRelayDownSince = _ => DateTimeOffset.UnixEpoch;
            Check(
                Throws<RegistryConflictException>(() =>
                    registry.StartRoll(new(candidate), "self-test")
                ),
                "an unavailable relay blocks staging the first step"
            );
            registry.RegionRelayDownSince = null;
            Admin.RollStatus status = registry.StartRoll(new(candidate), "self-test");
            Check(
                status.State == Admin.RollState.Rolling && status.Candidate == candidate,
                "the roll starts"
            );

            registry.RegionRelayDownSince = _ => DateTimeOffset.UnixEpoch;
            fleet.Tick(1);
            Check(
                registry.RollStatus().State == Admin.RollState.Aborted
                    && fleet.Live("s1").State == NodeState.Active,
                "a link failure aborts before touching the spare"
            );
            registry.RegionRelayDownSince = null;
            registry.StartRoll(new(candidate), "self-test");

            // Step 1: the spare restarts on the candidate.
            string? closed = fleet.Tick(2);
            Check(closed == null, "the spare step retires no serving node");
            Admin.NodePlan spareSlot = registry.AdminNodePlan().Single(x => x.SlotKey == "s1");
            Check(
                spareSlot.Revision == candidate
                    && spareSlot.IncumbentAction == Admin.IncumbentAction.Draining
                    && fleet.Live("s1").State == NodeState.Closed,
                "the spare is closed and its slot is assigned the candidate"
            );
            Check(
                registry.RollStatus().Step is { Kind: "spare", Node: "s1" },
                "the step is the spare"
            );
            fleet.Respawn("s1", candidate);
            Check(fleet.Live("s1").Spare, "the spare comes back as the spare");
            fleet.Tick(7);
            Check(
                registry.RollStatus() is { StepsDone: 1, LastGates: var gates }
                    && gates.All(g => g.Passed),
                "step 1 settled and passed its gates: "
                    + string.Join(
                        "; ",
                        registry
                            .RollStatus()
                            .LastGates.Select(g => g.Name + "=" + g.Passed + " " + g.Detail)
                    )
            );

            // Steps 2-4: each serving node, oldest first, drains into the candidate spare.
            string spare = "s1";
            List<string> recycled = [];
            for (int step = 2; step <= 4; step++)
            {
                string? node = registry.RetiringNodes() is [string retiring]
                    ? retiring
                    : fleet.Tick(3);
                Check(node != null, $"step {step}: a node is recycled");
                Check(
                    registry.PreferredDrainReceiver(node!) == spare,
                    $"step {step}: {node} drains into the candidate spare {spare}"
                );
                Check(
                    registry.AdminNodePlan().Single(x => x.SlotKey == node).Revision == candidate,
                    $"step {step}: {node}'s slot respawns from the candidate"
                );
                if (step == 3)
                {
                    // A Gateway restart mid-step keeps the round and the step.
                    fleet.Restart();
                    registry = fleet.Registry;
                    Check(
                        registry.RollStatus()
                            is { State: Admin.RollState.Rolling, Step.Kind: "recycle" }
                            && registry.RetiringNodes().SequenceEqual([node!]),
                        "a gateway restart keeps the roll and its step"
                    );
                }
                fleet.Drain(node!, spare);
                fleet.Respawn(node!, candidate);
                recycled.Add(node!);
                fleet.Tick(7);
                Check(registry.RollStatus().StepsDone == step, $"step {step} is done");
                spare = node!;
            }
            Check(
                recycled.SequenceEqual(["r1", "r2", "r3"]),
                "oldest first: " + string.Join(",", recycled)
            );
            fleet.Tick(2);
            status = registry.RollStatus();
            Check(
                status.State == Admin.RollState.Rolled
                    && status
                        .Slots.Where(x => x.Role == Admin.NodeRole.Regular)
                        .All(x => x.Assigned == candidate && x.Running == candidate),
                "every regular slot is assigned and runs the candidate: "
                    + string.Join(
                        ", ",
                        status.Slots.Select(x => $"{x.Node} {x.Assigned}/{x.Running}")
                    )
            );
            Check(
                status.Slots.Single(x => x.Role == Admin.NodeRole.WorldAuthority).Running
                    == current,
                "the World Authority stays on the current revision"
            );
            Check(registry.Partitions().Count(x => x.Node != null) == 3, "no partition is lost");
            Check(fleet.Tick(60) == null, "nothing recycles once rolled (lifetime rotation off)");

            // A revision outside the pair is still closed.
            NodeRegistration r1 = fleet.Live("r1");
            registry.Heartbeat(
                "r1",
                r1.Epoch,
                [],
                serving: true,
                deploymentRevision: "config-other",
                configurationVerified: true
            );
            Check(
                fleet.Live("r1").State == NodeState.Closed
                    && registry.AdminNodePlan().Single(x => x.SlotKey == "r1").LastFailure
                        == "deployment_revision_mismatch",
                "a third revision is closed"
            );
            refused = false;
            try
            {
                registry.StartRoll(new("config-third"), "self-test");
            }
            catch (RegistryConflictException)
            {
                refused = true;
            }
            Check(refused, "another candidate waits for this roll to be confirmed or rolled back");
        }
        finally
        {
            fleet?.Dispose();
            Directory.Delete(root, true);
        }

        // SE-2498: a dormant node (no partition, 4 Hz by design) at its dormant ratio does not stop the round.
        root = Path.Combine(Path.GetTempPath(), "cluster-managed-roll-dormant-" + Guid.NewGuid());
        fleet = null;
        try
        {
            fleet = Boot(root);
            GatewayRegistry registry = fleet.Registry;
            registry.StartRoll(new(candidate), "self-test");
            fleet.Tick(2);
            fleet.Respawn("s1", candidate);
            fleet.Ratios["r2"] = 0.07;
            fleet.Dormant.Add("r2");
            fleet.Tick(8);
            Admin.RollStatus status = registry.RollStatus();
            Check(
                status.State != Admin.RollState.Aborted
                    && status.LastGates.Single(g => g.Name == "sim-speed") is { Passed: true },
                "SE-2498: a dormant node at 0.07 passes the sim speed gate: "
                    + (
                        status.AbortReason
                        ?? string.Join("; ", status.LastGates.Select(g => $"{g.Name} {g.Detail}"))
                    )
            );
        }
        finally
        {
            fleet?.Dispose();
            Directory.Delete(root, true);
        }

        // The gates: a slow node after step 1 stops the round; resume continues; an operator abort stops it.
        root = Path.Combine(Path.GetTempPath(), "cluster-managed-roll-gates-" + Guid.NewGuid());
        fleet = null;
        try
        {
            fleet = Boot(root);
            GatewayRegistry registry = fleet.Registry;
            registry.StartRoll(new(candidate), "self-test");
            fleet.Tick(2);
            fleet.Respawn("s1", candidate);
            fleet.Ratios["r2"] = 0.5;
            fleet.Tick(8);
            Admin.RollStatus status = registry.RollStatus();
            Check(
                status.State == Admin.RollState.Aborted
                    && status.AbortReason?.Contains("sim-speed") == true
                    && status.LastGates.Single(g => g.Name == "sim-speed") is { Passed: false }
                    && status.Step == null,
                "a slow node fails the sim speed gate and stops the round: " + status.AbortReason
            );
            Check(
                fleet.Tick(30) == null && registry.RetiringNodes().Length == 0,
                "a stopped round starts no step"
            );
            Check(
                registry.AdminNodePlan().Single(x => x.SlotKey == "s1").Revision == candidate
                    && registry.AdminNodePlan().Single(x => x.SlotKey == "r1").Revision == null,
                "the stopped round leaves a mixed fleet: the spare on the candidate, r1 on the current"
            );
            fleet.Ratios["r2"] = 1;
            status = registry.StartRoll(new(candidate), "self-test");
            Check(
                status.State == Admin.RollState.Rolling && status.AbortReason == null,
                "the round resumes"
            );
            Check(fleet.Tick(3) == "r1", "the resumed round recycles the oldest node");
            status = registry.AbortRoll(new("operator stop"), "self-test");
            Check(
                status.State == Admin.RollState.Aborted
                    && status.AbortReason == "aborted by self-test: operator stop",
                "an operator abort stops the round"
            );
            fleet.Drain("r1", "s1");
            fleet.Respawn("r1", candidate);
            Check(
                fleet.Tick(30) == null && registry.RetiringNodes().Length == 0,
                "the recycle in flight finishes, and nothing else starts"
            );
            Check(fleet.Live("r1").Spare, "r1 came back as the spare on the candidate");
        }
        finally
        {
            fleet?.Dispose();
            Directory.Delete(root, true);
        }
    }

    /// <summary>A managed fleet on a fake clock for <see cref="TestManagedRoll"/>: registers, beats each node with its
    /// own revision, plays the executor, and drains a recycled node the way ScaleInPass and the node do.</summary>
    private sealed class RollFleet : IDisposable
    {
        private readonly string _root;
        private readonly ManagedDeployment _deployment;
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        private readonly Dictionary<string, Admin.ExecutorPollRequest> _requests = [];

        public string Host(string node) => _deployment.Slots.Single(s => s.Node == node).Host;

        public GatewayRegistry Registry { get; private set; }
        public Dictionary<string, string> Revisions { get; } = [];
        public Dictionary<string, double> Ratios { get; } = [];
        public HashSet<string> Dormant { get; } = [];

        public RollFleet(string root, ManagedDeployment deployment)
        {
            _root = root;
            _deployment = deployment;
            Registry = Create();
            foreach (var host in deployment.Slots.Select(s => s.Host).Distinct())
            {
                var request = new Admin.ExecutorPollRequest(
                    host,
                    "executor-" + host,
                    Guid.NewGuid(),
                    null,
                    1,
                    []
                )
                {
                    DeploymentRevision = deployment.Revision,
                };
                _requests[host] = request with { Lease = Registry.PollExecutor(request).Lease };
            }
        }

        private GatewayRegistry Create()
        {
            var registry = new GatewayRegistry(
                _root,
                Admission,
                () => _now,
                TimeSpan.FromSeconds(10),
                managedDeployment: _deployment
            );
            registry.SimulationRatios = () =>
                Registry
                    .Nodes()
                    .Where(x => x.State == NodeState.Active)
                    .ToDictionary(x => x.Node, x => Ratios.GetValueOrDefault(x.Node, 1));
            registry.DormantNodes = () => Dormant;
            return registry;
        }

        public void Restart()
        {
            Registry.Flush();
            Registry.Dispose();
            Registry = Create();
            foreach (var (host, previous) in _requests)
            {
                var request = previous with
                {
                    Lease = null,
                    Sequence = previous.Sequence + 1,
                    Reports = [],
                };
                _requests[host] = request with { Lease = Registry.PollExecutor(request).Lease };
            }
        }

        public NodeRegistration Live(string node) => Registry.Nodes().Single(x => x.Node == node);

        /// <summary>SE-2097: one executor poll from a Host whose active bundle is <paramref name="revision"/>, with an
        /// observation of <paramref name="slot"/>; the Gateway checks the revision of polls that report.</summary>
        public void PollAs(string revision, string slot)
        {
            var host = Host(slot);
            var request = _requests[host];
            _requests[host] = request with { Sequence = request.Sequence + 1, Reports = [] };
            Registry.PollExecutor(
                _requests[host] with
                {
                    DeploymentRevision = revision,
                    Reports =
                    [
                        new(slot, "attempt-" + slot, Admin.NodeObservation.Spawning, null, 0, null),
                    ],
                }
            );
        }

        private string Endpoint(string node) =>
            _deployment.Slots.Single(slot => slot.Node == node).Endpoint;

        public NodeRegistration Register(string node, string revision, string? reportedHost = null)
        {
            Revisions[node] = revision;
            return Registry.RegisterNode(
                Join(node, Endpoint(node), Guid.NewGuid()) with
                {
                    Host = reportedHost,
                    ClusterConfigHash = revision,
                }
            );
        }

        public void Beat()
        {
            foreach (
                NodeRegistration node in Registry
                    .Nodes()
                    .Where(x => x.State is NodeState.Active or NodeState.Closed)
            )
                Registry.Heartbeat(
                    node.Node,
                    node.Epoch,
                    [],
                    serving: true,
                    deploymentRevision: Revisions[node.Node],
                    configurationVerified: true
                );
        }

        /// <summary>One second at a time, as the lease thread runs the pass; stops at the second a recycle starts.</summary>
        public string? Tick(int seconds)
        {
            for (int second = 0; second < seconds; second++)
            {
                _now = _now.AddSeconds(1);
                Beat();
                if (second % 5 == 0)
                {
                    foreach (var (host, request) in _requests)
                    {
                        _requests[host] = request with
                        {
                            Sequence = request.Sequence + 1,
                            Reports = [],
                        };
                        Registry.PollExecutor(_requests[host]);
                    }
                }
                bool idle = Registry.RetiringNodes().Length == 0;
                Registry.NodeControlPass();
                if (idle && Registry.RetiringNodes() is [string started])
                    return started;
            }
            return null;
        }

        public void Own(ulong partition, string node)
        {
            NodeRegistration owner = Live(node);
            PartitionOwnership owned = Registry.ClaimPartition(
                partition,
                node,
                owner.Epoch,
                Registry.Partitions().FirstOrDefault(x => x.Partition == partition)?.Generation ?? 0
            );
            Registry.RegisterSave(
                new SaveId(partition, owned.Generation, 1),
                node,
                owner.Epoch,
                SaveKind.Periodic,
                1,
                "c" + partition,
                1,
                node + "/" + partition,
                entities: 3
            );
        }

        /// <summary>The recycled node's partitions move to the receiver, the node closes and reports Empty.</summary>
        public void Drain(string node, string receiver)
        {
            NodeRegistration from = Live(node);
            foreach (
                ulong partition in Registry
                    .Partitions()
                    .Where(x => x.Node == node)
                    .Select(x => x.Partition)
                    .ToArray()
            )
            {
                Registry.ReleasePartition(
                    partition,
                    node,
                    from.Epoch,
                    Registry.GetPartitionOwner(partition).Generation
                );
                Own(partition, receiver);
            }
            if (from.State == NodeState.Active)
                Registry.CloseNode(node, from.Epoch, TimeSpan.FromSeconds(60));
        }

        /// <summary>The closed node reports Empty, Host kills it and reports Gone, and the slot's new incarnation
        /// registers on <paramref name="revision"/>, which the executor plan must have named.</summary>
        public void Respawn(string node, string revision)
        {
            NodeRegistration from = Live(node);
            Registry.MarkEmpty(node, from.Epoch);
            Tick(1);
            var host = Host(node);
            var request = _requests[host];
            _requests[host] = request with
            {
                Sequence = request.Sequence + 1,
                Reports =
                [
                    new(
                        node,
                        "attempt-" + node + from.Epoch,
                        Admin.NodeObservation.Gone,
                        node,
                        from.Epoch,
                        null
                    ),
                ],
            };
            Admin.NodePlan slot = Registry
                .PollExecutor(_requests[host])
                .Plan.Single(x => x.SlotKey == node);
            if (!slot.SpawnAllowed || slot.IncumbentAction != Admin.IncumbentAction.None)
                throw new InvalidOperationException(
                    $"managed-roll: {node}: Gone lets the slot respawn"
                );
            if ((slot.Revision ?? _deployment.Revision) != revision)
                throw new InvalidOperationException(
                    $"managed-roll: {node}: the plan names {slot.Revision ?? _deployment.Revision}, not {revision}"
                );
            Register(node, revision);
            Beat();
        }

        public void Dispose() => Registry.Dispose();
    }
}
