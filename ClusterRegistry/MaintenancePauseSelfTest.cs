using ClusterPlugin;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    private static void TestMaintenancePause()
    {
        Assert(ClusterProtocol.Compatibility.CanPause(ClusterProtocol.Compatibility.Own));
        Assert(!ClusterProtocol.Compatibility.CanPause("gateway-swap=0:1-1"));
        var gate = new MaintenancePause();
        Assert(!gate.BeforeFrame(true));
        gate.Request("first");
        Assert(!gate.BeforeFrame(false) && gate.Held == null);
        Assert(gate.BeforeFrame(true) && gate.Held == "first");
        long pulse = gate.Pulse;
        Assert(gate.BeforeFrame(true) && gate.Pulse > pulse);
        // A held game thread waiting out the command freeze acknowledges the renewed ID from its wait.
        gate.Request("frozen");
        pulse = gate.Pulse;
        gate.WhileWaiting();
        Assert(gate.Held == "frozen" && gate.Pulse > pulse);
        gate.Request(null);
        Assert(!gate.BeforeFrame(true) && gate.Held == null);
        // A thread that was not held in this frame cannot acknowledge.
        gate.Request("late");
        pulse = gate.Pulse;
        gate.WhileWaiting();
        Assert(gate.Held == null && gate.Pulse == pulse);

        string directory = Directory.CreateTempSubdirectory("maintenance-pause-").FullName;
        DateTimeOffset now = DateTimeOffset.UnixEpoch;
        try
        {
            using var registry = new GatewayRegistry(
                directory,
                Admission,
                () => now,
                TimeSpan.FromSeconds(10)
            );
            var wa = registry.RegisterNode(
                Join("wa", "127.0.0.1:28440", Guid.NewGuid()) with
                {
                    Role = NodeRole.WA,
                }
            );
            var node = Register(registry, "node-1", "127.0.0.1:28441", Guid.NewGuid());
            void Beat(NodeRegistration n, string? id, long value) =>
                registry.Heartbeat(
                    n.Node,
                    n.Epoch,
                    simulationFrame: 42,
                    serving: true,
                    liveness: true,
                    maintenanceId: id,
                    maintenancePulse: value
                );
            // Both have started (SE-3181): the short stall limit below holds only from the first step after that.
            foreach (NodeRegistration n in new[] { wa, node })
                for (int frame = 40; frame < 42; frame++)
                    registry.Heartbeat(n.Node, n.Epoch, simulationFrame: frame, serving: true);
            // The World Authority is waited for. (A regular node is not, SE-2946: see AllPaused.)
            registry.SetMaintenance("first");
            Beat(node, "first", 1);
            Beat(wa, "stale", 1);
            Assert(!registry.AllPaused());
            Beat(wa, "first", 1);
            Assert(registry.AllPaused());
            // A delayed reply cannot acknowledge the new phase.
            registry.SetMaintenance("next");
            Beat(node, "first", 2);
            Beat(wa, "first", 2);
            Assert(!registry.AllPaused());
            for (int i = 2; i <= 122; i++)
            {
                now += TimeSpan.FromSeconds(1);
                Beat(node, "next", i);
                Beat(wa, "next", i);
                Assert(registry.AllPaused() && registry.ExpireLeases() == 0);
            }
            // A live network loop repeating a stuck game thread's last pulse still triggers a drain.
            for (int i = 1; i <= 45; i++)
            {
                now += TimeSpan.FromSeconds(1);
                Beat(node, "next", 122);
                Beat(wa, "next", 122 + i);
            }
            Assert(node.State == NodeState.Closed && wa.State == NodeState.Active);
            registry.SetMaintenance(null);
            Assert(registry.MaintenanceId == null && !registry.AllPaused());
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
