using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2155: a managed deployment with a second World Authority slot, the warm standby. The cluster serves once the
    /// regular nodes and one World Authority do, while the standby stays parked and never registers. A roll moves the
    /// standby's slot onto the candidate, not the World Authority's, and the standby on the candidate is admitted while
    /// it waits. A third World Authority slot is refused. Red before SE-2155: the inventory with two World Authority
    /// slots is refused, the cluster never leaves Bootstrapping while the standby waits, and the deployment never
    /// reports ready to Quasar.
    /// </summary>
    private static void TestManagedStandby()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("managed-standby: " + what);
        }
        const string current = "config",
            candidate = "config-candidate";
        ManagedSlot Wa(string node, int port) =>
            new(node, "host-1", node, "127.0.0.1:" + port, NodeRole.WA);
        ManagedDeployment deployment = new(
            current,
            Guid.NewGuid(),
            [
                new("r1", "host-1", "r1", "127.0.0.1:28550", NodeRole.Regular),
                new("s1", "host-1", "s1", "127.0.0.1:28551", NodeRole.Regular, Spare: true),
                Wa("wa-1", 28552),
                Wa("wa-2", 28553),
            ]
        );

        string root = Path.Combine(Path.GetTempPath(), "cluster-managed-standby-" + Guid.NewGuid());
        try
        {
            Check(
                Throws<InvalidDataException>(() =>
                    new GatewayRegistry(
                        Path.Combine(root, "three"),
                        Admission,
                        managedDeployment: deployment with
                        {
                            Slots = [.. deployment.Slots, Wa("wa-3", 28554)],
                        }
                    ).Dispose()
                ),
                "a third World Authority slot is refused"
            );

            using var fleet = new RollFleet(Path.Combine(root, "fleet"), deployment);
            GatewayRegistry registry = fleet.Registry;
            fleet.Register("r1", current);
            fleet.Register("s1", current);
            registry.RegisterNode(
                Join("wa-1", "127.0.0.1:28552", Guid.NewGuid()) with
                {
                    Role = NodeRole.WA,
                    ClusterConfigHash = current,
                }
            );
            fleet.Revisions["wa-1"] = current;
            NodeJoinRequest standby = Join("wa-2", "127.0.0.1:28553", Guid.NewGuid()) with
            {
                Role = NodeRole.WA,
                ClusterConfigHash = current,
            };
            Check(
                !registry.StandbyPoll(standby),
                "the second World Authority waits as the standby"
            );
            fleet.Tick(2);
            Check(
                registry.Lifecycle().Phase == ClusterPhase.Serving,
                "the cluster serves while the standby waits: " + registry.Lifecycle().Phase
            );
            Check(
                registry.AdminStatus(0).ManagedDeploymentReady,
                "the deployment reports ready while the standby waits"
            );

            var waiting = standby with
            {
                Instance = Guid.NewGuid(),
                ClusterConfigHash = candidate,
                DeploymentRevision = candidate,
            };
            Check(
                Throws<RegistryConflictException>(() => registry.StandbyPoll(waiting)),
                "a standby on the candidate is refused before a roll"
            );
            registry.StartRoll(new(candidate), "self-test");
            Admin.NodePlan[] plan = registry.AdminNodePlan();
            Check(
                plan.Single(x => x.SlotKey == "wa-2").Revision == candidate,
                "the roll moves the standby's slot onto the candidate"
            );
            Check(
                plan.Single(x => x.SlotKey == "wa-1").Revision is null or current,
                "the World Authority's slot stays on the deployment's revision"
            );
            fleet.Tick(6); // the old standby process stops asking
            Check(
                !registry.StandbyPoll(waiting) && registry.Standby()?.Node == "wa-2",
                "the standby restarted on the candidate is admitted and waits"
            );
            Check(registry.RollStatus().StandbyRevision == candidate, "the candidate is parked");
            fleet.Tick(6);
            Check(
                registry.RollStatus().StandbyRevision == null,
                "an expired standby is not reported"
            );
            Check(!registry.StandbyStops, "a serving cluster keeps its standby");
            registry.BeginShutdown(emergency: false, TimeSpan.FromSeconds(90));
            Check(registry.StandbyStops, "a stopping cluster tells its standby to end");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }
}
