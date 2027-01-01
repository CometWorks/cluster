using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2097: a roll round rolled back and a roll round confirmed. Rolling back runs the round in reverse, spares first,
    /// until every regular slot runs the deployment's revision again; the parked standby World Authority goes back at
    /// once, and the candidate is refused afterwards. Confirm waits for the World Authority on the candidate and makes
    /// the candidate the deployment's revision; a Host still on the old bundle may poll, a Gateway restarted from its old
    /// bundle keeps the confirmed revision, and the next roll replaces the record. Red before SE-2097: there was no
    /// way back and no confirm, so a recorded candidate blocked every later roll. SE-2502: during the rollback a swap
    /// onto the standby still on the candidate is refused; red before SE-2502, nothing checked the standby's revision.
    /// </summary>
    private static void TestManagedRollBack()
    {
        RunManagedRollBack(false);
        RunManagedRollBack(true);
    }

    private static void RunManagedRollBack(bool regional)
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("managed-roll-back: " + what);
        }
        const string current = "config",
            candidate = "config-candidate";
        ManagedSlot Wa(string node, int port) =>
            new(node, "host-1", node, "127.0.0.1:" + port, NodeRole.WA);
        ManagedDeployment deployment = new(
            current,
            Guid.NewGuid(),
            [
                new("r1", "host-1", "r1", "127.0.0.1:28560", NodeRole.Regular),
                new(
                    "r2",
                    regional ? "host-2" : "host-1",
                    "r2",
                    "127.0.0.1:28561",
                    NodeRole.Regular
                ),
                new("s1", "host-1", "s1", "127.0.0.1:28562", NodeRole.Regular, Spare: true),
                .. regional
                    ? new ManagedSlot[]
                    {
                        new("s2", "host-2", "s2", "127.0.0.1:28565", NodeRole.Regular, Spare: true),
                    }
                    : Array.Empty<ManagedSlot>(),
                Wa("wa-1", 28563),
                Wa("wa-2", 28564),
            ]
        );

        // Plays the Hosts and nodes for every step of the round until it ends, every slot respawning on revision.
        static Admin.RollStatus Drive(RollFleet fleet, string revision)
        {
            for (int i = 0; i < 60; i++)
            {
                Admin.RollStatus status = fleet.Registry.RollStatus();
                if (status.State != Admin.RollState.Rolling)
                    return status;
                if (status.Step is { } step && fleet.Live(step.Node).Epoch == step.Epoch)
                {
                    if (step.Kind == "recycle")
                    {
                        Check(
                            fleet.Host(step.Node) == fleet.Host(step.Spare!),
                            "drain stays on the source host"
                        );
                        fleet.Drain(step.Node, step.Spare!);
                    }
                    fleet.Respawn(step.Node, revision);
                }
                fleet.Tick(3);
            }
            throw new InvalidOperationException("managed-roll-back: the round did not end");
        }

        static bool Conflicts(Action action)
        {
            try
            {
                action();
                return false;
            }
            catch (RegistryConflictException)
            {
                return true;
            }
        }

        // SE-2609: during a rollback the World Authority dies and the standby takes over that Host has not restarted onto
        // the deployment's revision yet. When the round ends, the candidate is admitted no more and that World Authority
        // is closed; its slot must start again on the deployment's revision. Red before SE-3067: the slot was held in
        // Draining, as for a bad configuration, and no World Authority came back.
        string heldRoot = Path.Combine(
            Path.GetTempPath(),
            "cluster-managed-roll-back-held-" + Guid.NewGuid()
        );
        TimeSpan newestWait = GatewayRegistry.NewestWorldAuthorityWait;
        GatewayRegistry.NewestWorldAuthorityWait = TimeSpan.Zero; // the wait for the slot that died
        try
        {
            using var held = new RollFleet(heldRoot, deployment);
            NodeJoinRequest Asks(string node, int port, string revision) =>
                Join(node, "127.0.0.1:" + port, Guid.NewGuid()) with
                {
                    Role = NodeRole.WA,
                    ClusterConfigHash = revision,
                    DeploymentRevision = revision,
                };
            foreach (ManagedSlot slot in deployment.Slots.Where(x => x.Role == NodeRole.Regular))
                held.Register(slot.Node, current);
            held.Revisions["wa-1"] = current;
            NodeRegistration first = held.Registry.RegisterNode(Asks("wa-1", 28563, current));
            held.Registry.SetHandoverConfig(
                new Dictionary<string, string?>
                {
                    [GatewayRegistry.RotationLifetimeKey] = "0",
                    [GatewayRegistry.RollSettleKey] = "2",
                    [GatewayRegistry.RollStepTimeoutKey] = "300",
                }
            );
            held.Tick(2);
            held.Registry.StartRoll(new(candidate), "self-test");
            Drive(held, candidate);
            NodeJoinRequest standby = Asks("wa-2", 28564, candidate);
            held.Registry.StandbyPoll(standby);
            held.Registry.RollBack(new("test"), "self-test");
            held.Registry.CloseNode(first.Node, first.Epoch);
            held.Registry.MarkEmpty(first.Node, first.Epoch);
            Check(held.Registry.StandbyPoll(standby), "the standby on the candidate takes over");
            held.Revisions["wa-2"] = candidate;
            NodeRegistration second = held.Registry.RegisterNode(standby);
            Check(
                Drive(held, current).State == Admin.RollState.RolledBack,
                "the rollback ends under it"
            );
            held.Tick(2);
            Check(
                held.Live("wa-2") is { State: NodeState.Closed } closed
                    && closed.Epoch == second.Epoch,
                "the World Authority on the rolled back candidate is closed"
            );
            NodeSlotPlan plan = held.Registry.NodePlan().Single(x => x.SlotKey == "wa-2");
            Check(
                plan is { Desired: NodeDesiredState.Wanted, Revision: null },
                $"its slot starts again on the deployment's revision: {plan.Desired} {plan.Revision}"
            );
        }
        finally
        {
            GatewayRegistry.NewestWorldAuthorityWait = newestWait;
            if (Directory.Exists(heldRoot))
                Directory.Delete(heldRoot, true);
        }

        string root = Path.Combine(
            Path.GetTempPath(),
            "cluster-managed-roll-back-" + Guid.NewGuid()
        );
        using var fleet = new RollFleet(root, deployment);
        try
        {
            var links = new Dictionary<string, double> { [regional ? "host-2" : "host-1"] = 60 };
            if (regional)
                fleet.Registry.RegionLinkHosts = links;
            foreach (var slot in deployment.Slots.Where(x => x.Role == NodeRole.Regular))
                fleet.Register(slot.Node, current);
            fleet.Registry.RegisterNode(
                Join("wa-1", "127.0.0.1:28563", Guid.NewGuid()) with
                {
                    Role = NodeRole.WA,
                    ClusterConfigHash = current,
                }
            );
            fleet.Revisions["wa-1"] = current;
            fleet.Beat();
            fleet.Registry.SetHandoverConfig(
                new Dictionary<string, string?>
                {
                    [GatewayRegistry.RotationLifetimeKey] = "0",
                    [GatewayRegistry.RollSettleKey] = "2",
                    [GatewayRegistry.RollStepTimeoutKey] = "300",
                }
            );
            fleet.Tick(2);
            Check(fleet.Registry.Lifecycle().Phase == ClusterPhase.Serving, "the cluster serves");
            Check(
                Conflicts(() => fleet.Registry.ConfirmRoll("self-test")),
                "nothing to confirm without a roll"
            );
            Check(
                Conflicts(() => fleet.Registry.RollBack(new("why"), "self-test")),
                "nothing to roll back without a roll"
            );

            var wa = fleet.Live("wa-1");

            // Forward, then back.
            fleet.Registry.StartRoll(new(candidate), "self-test");
            Admin.RollStatus status = Drive(fleet, candidate);
            Check(status.State == Admin.RollState.Rolled, "the round rolls: " + status.State);
            Check(
                Conflicts(() => fleet.Registry.ConfirmRoll("self-test")),
                "confirm waits for the World Authority on the candidate"
            );
            Check(
                Conflicts(() => fleet.Registry.RollBack(new("why"), "self-test")),
                "a rollback waits until the standby World Authority parks"
            );
            fleet.Registry.StandbyPoll(
                Join("wa-2", "127.0.0.1:28564", Guid.NewGuid()) with
                {
                    Role = NodeRole.WA,
                    ClusterConfigHash = candidate,
                    DeploymentRevision = candidate,
                }
            );
            Check(
                fleet.Registry.StandbyRevisionRefusal(fleet.Registry.Standby()!) == null,
                "a standby on its slot's revision may take a swap"
            );
            status = fleet.Registry.RollBack(new("test the way back"), "self-test");
            Check(status is { State: Admin.RollState.Rolling, Back: true }, "the rollback starts");
            // SE-2502: the parked standby still runs the candidate until its Host restarts it; a swap now would put
            // the World Authority on the revision the rollback leaves.
            Check(
                fleet.Registry.StandbyRevisionRefusal(fleet.Registry.Standby()!) is { } restarting
                    && restarting.Contains(candidate),
                "a swap onto the standby still on the candidate is refused"
            );
            Check(
                fleet.Registry.AdminNodePlan().Single(x => x.SlotKey == "wa-2").Revision is null,
                "the parked standby goes back to the deployment's revision at once"
            );
            Check(
                fleet.Registry.RollBack(new("again"), "self-test").Back,
                "a second rollback call answers the running one"
            );
            status = Drive(fleet, current);
            Check(
                status.State == Admin.RollState.RolledBack
                    && status.Current == current
                    && status
                        .Slots.Where(x => x.Role == Admin.NodeRole.Regular)
                        .All(x => x.Assigned == current && x.Running == current),
                "every regular slot is back on the deployment's revision: "
                    + string.Join(
                        ", ",
                        status.Slots.Select(x => $"{x.Node} {x.Assigned}/{x.Running}")
                    )
            );
            Check(
                fleet.Registry.AdminNodePlan().All(x => x.Revision is null),
                "no slot names a revision after the rollback"
            );
            Check(
                Conflicts(() =>
                    fleet.Registry.StandbyPoll(
                        Join("wa-2", "127.0.0.1:28564", Guid.NewGuid()) with
                        {
                            Role = NodeRole.WA,
                            ClusterConfigHash = candidate,
                        }
                    )
                ),
                "the rolled back candidate is refused"
            );

            // Forward again: the rolled back record is replaced. The World Authority swaps onto the candidate.
            status = fleet.Registry.StartRoll(new(candidate), "self-test");
            Check(
                status is { State: Admin.RollState.Rolling, Back: false, StepsDone: 0 },
                "a new round starts"
            );
            Check(
                Drive(fleet, candidate).State == Admin.RollState.Rolled,
                "the second round rolls"
            );
            fleet.Revisions["wa-1"] = candidate;
            fleet.Tick(1);
            Check(
                Conflicts(() => fleet.Registry.RollBack(new("why"), "self-test")),
                "a rollback waits for the World Authority to swap back"
            );
            // SE-2104: the Gateway was swapped onto the candidate too.
            Check(
                Conflicts(() => fleet.Registry.ConfirmRoll("self-test")),
                "a missing standby prevents confirmation"
            );
            fleet.Registry.StandbyPoll(
                Join("wa-2", "127.0.0.1:28564", Guid.NewGuid()) with
                {
                    Role = NodeRole.WA,
                    ClusterConfigHash = current,
                    DeploymentRevision = current,
                }
            );
            Check(
                fleet.Registry.RollStatus().StandbyRevision == current,
                "the rollback target is parked"
            );
            fleet.Registry.Heartbeat(
                wa.Node,
                wa.Epoch,
                serving: false,
                deploymentRevision: candidate,
                configurationVerified: true
            );
            Check(
                fleet
                    .Registry.RollStatus()
                    .Slots.All(slot =>
                        slot.Role != Admin.NodeRole.WorldAuthority || slot.Running == null
                    ) && Conflicts(() => fleet.Registry.ConfirmRoll("self-test")),
                "proof alone cannot confirm a loading authority"
            );
            fleet.Beat();
            fleet.Registry.RegionLinkHosts = links;
            fleet.Registry.RegionRelayDownSince = _ => DateTimeOffset.UnixEpoch;
            Check(
                Conflicts(() => fleet.Registry.ConfirmRoll("self-test")),
                "a disconnected region blocks confirm"
            );
            fleet.Registry.RegionRelayDownSince = null;
            fleet.Registry.AuthorizeGatewayRevision(candidate);
            status = fleet.Registry.ConfirmRoll("self-test");
            Check(
                status is { State: Admin.RollState.Confirmed, Current: candidate, From: current },
                $"the candidate is confirmed: {status.State} {status.Current} from {status.From}"
            );
            Check(
                fleet.Registry.GatewayRevision == null,
                "the swapped Gateway runs the deployment's own revision now"
            );
            Check(
                fleet.Registry.AdminNodePlan().All(x => x.Revision == candidate),
                "every slot is assigned the candidate by name"
            );
            Check(
                fleet.Registry.ConfirmRoll("self-test").State == Admin.RollState.Confirmed,
                "confirm again answers"
            );
            fleet.PollAs(current, "wa-2");
            fleet.PollAs(candidate, "wa-2");
            Check(
                Conflicts(() => fleet.PollAs("config-other", "wa-2")),
                "a Host on a third revision is refused"
            );
            fleet.Tick(5);
            Check(
                fleet
                    .Registry.Nodes()
                    .Where(x => x.State == NodeState.Active)
                    .All(x => fleet.Revisions[x.Node] == candidate)
                    && fleet.Registry.Nodes().Count(x => x.State == NodeState.Active)
                        == deployment.Slots.Length - 1,
                "nothing is closed after the confirm"
            );

            // A Gateway restarted from its old bundle, whose deployment file names the old revision.
            fleet.Restart();
            if (regional)
                fleet.Registry.RegionLinkHosts = links;
            status = fleet.Registry.RollStatus();
            Check(
                status is { State: Admin.RollState.Confirmed, Current: candidate },
                $"a Gateway restart keeps the confirmed revision: {status.State} {status.Current}"
            );
            Check(
                Conflicts(() => fleet.Registry.StartRoll(new("config-third"), "self-test"))
                    && fleet.Registry.RollStatus().State == Admin.RollState.Confirmed,
                "a refused roll preserves the confirmed record until fresh heartbeats arrive"
            );
            fleet.Beat();
            status = fleet.Registry.StartRoll(new("config-third"), "self-test");
            Check(
                status
                    is {
                        State: Admin.RollState.Rolling,
                        Candidate: "config-third",
                        Current: candidate
                    },
                "the next roll replaces the confirmed record"
            );
        }
        finally
        {
            fleet.Dispose();
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }
}
