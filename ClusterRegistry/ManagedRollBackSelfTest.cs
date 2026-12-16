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
            fleet.Own(1, "r1");
            fleet.Own(2, "r2");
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
            fleet.Registry.RegisterVoxelBase(
                "EarthLike",
                1,
                308305,
                wa.Node,
                wa.Epoch,
                wa.AuthorityGeneration,
                10,
                "SUM",
                "wa/base"
            );
            fleet.Registry.ReportVoxelJournal(
                new("EarthLike", 1, 308305),
                wa.Node,
                wa.Epoch,
                wa.AuthorityGeneration
            );
            Check(fleet.Registry.SwapVoxelProblem() == null, "the base covers the journal");
            var from = fleet.Registry.WorldAuthority();
            fleet.Registry.ReportVoxelJournal(
                new("EarthLike", 1, 308329),
                wa.Node,
                wa.Epoch,
                wa.AuthorityGeneration
            );
            Check(
                Conflicts(() => fleet.Registry.StartRoll(new(candidate), "self-test"))
                    && fleet.Registry.RollStatus().Candidate == null,
                "no rotation with edits only in the serving slot"
            );
            Check(
                Conflicts(() => fleet.Registry.CloseForSwap(from, TimeSpan.FromSeconds(30)))
                    && fleet.Live("wa-1").State == NodeState.Active,
                "an edit during settling leaves the serving authority active"
            );
            fleet.Registry.RegisterVoxelBase(
                "EarthLike",
                2,
                308329,
                wa.Node,
                wa.Epoch,
                wa.AuthorityGeneration,
                12,
                "SUM2",
                "wa/base2"
            );
            fleet.Registry.ReportVoxelJournal(
                new("EarthLike", 2, 308329),
                wa.Node,
                wa.Epoch,
                wa.AuthorityGeneration
            );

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
                fleet.Registry.Partitions().Count(x => x.Node != null) == 2,
                "no partition is lost"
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
                [],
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
