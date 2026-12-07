using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2097 with SE-2104: a Gateway swapped onto a candidate whose change is the Gateway's alone is confirmed without
    /// a round. The candidate becomes the deployment's revision and each slot spawns from it, while the running nodes
    /// keep the old revision: their heartbeats and Host polls stay admitted, so nothing is closed. Red
    /// before: confirm needed a Rolled round, and a heartbeat on the old revision closed its node.
    /// </summary>
    private static void TestManagedRollGatewayOnly()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("managed-roll-gateway-only: " + what);
        }
        const string current = "config",
            candidate = "config-gateway";
        ManagedDeployment deployment = new(
            current,
            Guid.NewGuid(),
            [
                new("r1", "host-1", "r1", "127.0.0.1:28570", NodeRole.Regular),
                new("r2", "host-1", "r2", "127.0.0.1:28571", NodeRole.Regular),
                new("s1", "host-1", "s1", "127.0.0.1:28572", NodeRole.Regular, Spare: true),
                new("wa", "host-1", "wa", "127.0.0.1:28573", NodeRole.WA),
            ]
        );
        string root = Path.Combine(
            Path.GetTempPath(),
            "cluster-managed-roll-gateway-" + Guid.NewGuid()
        );
        using var fleet = new RollFleet(root, deployment);
        try
        {
            foreach (string node in new[] { "r1", "r2", "s1" })
                fleet.Register(node, current);
            fleet.Registry.RegisterNode(
                Join("wa", "127.0.0.1:28573", Guid.NewGuid()) with
                {
                    Role = NodeRole.WA,
                    ClusterConfigHash = current,
                }
            );
            fleet.Revisions["wa"] = current;
            fleet.Beat();
            fleet.Own(1, "r1");
            fleet.Own(2, "r2");
            fleet.Tick(2);
            Check(fleet.Registry.Lifecycle().Phase == ClusterPhase.Serving, "the cluster serves");
            Check(
                Throws<RegistryConflictException>(() => fleet.Registry.ConfirmRoll("self-test")),
                "nothing to confirm before a swap"
            );

            fleet.Registry.AuthorizeGatewayRevision(candidate);
            Admin.RollStatus status = fleet.Registry.ConfirmRoll("self-test");
            Check(
                status is { State: Admin.RollState.Confirmed, Current: candidate, From: current },
                $"the swapped Gateway's revision is confirmed: {status.State} {status.Current} from {status.From}"
            );
            Check(fleet.Registry.GatewayRevision == null, "the swap is the deployment's own now");
            Check(
                fleet.Registry.AdminNodePlan().All(x => x.Revision == candidate),
                "every slot spawns from the candidate"
            );
            Check(
                fleet.Registry.ConfirmRoll("self-test").State == Admin.RollState.Confirmed,
                "confirm again answers"
            );
            fleet.PollAs(current, "r1");
            fleet.PollAs(candidate, "r1");
            Check(
                Throws<RegistryConflictException>(() => fleet.PollAs("config-other", "r1")),
                "a Host on a third revision is refused"
            );
            fleet.Tick(5);
            Check(
                fleet.Registry.Nodes().Count(x => x.State == NodeState.Active) == 4
                    && fleet.Registry.Lifecycle().Phase == ClusterPhase.Serving,
                "the nodes on the old revision keep serving"
            );
            status = fleet.Registry.StartRoll(new("config-third"), "self-test");
            Check(
                status is { State: Admin.RollState.Rolling, Current: candidate },
                "the next roll replaces the record"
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
