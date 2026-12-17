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
            // A node without a partition row is not waited for (SE-2830), so node-1 holds one.
            long generation = registry.ClaimPartition(1, node.Node, node.Epoch, 0).Generation;
            void Beat(NodeRegistration n, string? id, long value) =>
                registry.Heartbeat(
                    n.Node,
                    n.Epoch,
                    n == node ? [new PartitionVersion(1, generation, 1)] : [],
                    simulationFrame: 42,
                    serving: true,
                    liveness: true,
                    maintenanceId: id,
                    maintenancePulse: value
                );
            registry.SetMaintenance("first");
            Beat(wa, "first", 1);
            Beat(node, "stale", 1);
            Assert(!registry.AllPaused());
            Beat(node, "first", 1);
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
                if (i >= 10)
                    Assert(!registry.AllPaused());
            }
            Assert(node.State == NodeState.Closed && wa.State == NodeState.Active);
            registry.SetMaintenance(null);
            Assert(registry.MaintenanceId == null && !registry.AllPaused());
        }
        finally
        {
            Directory.Delete(directory, true);
        }
        TestMaintenancePauseIdleNodes();
    }

    // SE-2830: a rotation restarted a hot spare 5 s before a pause, and every player stayed frozen for 55 s while the
    // spare loaded the world. A regular node without a partition row is not waited for, and it takes no recovery
    // claim until it has acknowledged, so the pause counts every node that can simulate a partition.
    private static void TestMaintenancePauseIdleNodes()
    {
        string directory = Directory.CreateTempSubdirectory("maintenance-idle-").FullName;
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
                Join("wa", "127.0.0.1:28450", Guid.NewGuid()) with
                {
                    Role = NodeRole.WA,
                }
            );
            var node = Register(registry, "node-1", "127.0.0.1:28451", Guid.NewGuid());
            var other = Register(registry, "node-2", "127.0.0.1:28452", Guid.NewGuid());
            var idle = Register(registry, "node-3", "127.0.0.1:28453", Guid.NewGuid());
            registry.SetNodeSpare("spare", true);
            var spare = Register(registry, "spare", "127.0.0.1:28454", Guid.NewGuid());
            Assert(spare.Spare);
            long generation = registry.ClaimPartition(1, node.Node, node.Epoch, 0).Generation;
            PartitionOwnership orphan = registry.ClaimPartition(2, other.Node, other.Epoch, 0);
            registry.RegisterSave(
                new SaveId(2, orphan.Generation, 1),
                other.Node,
                other.Epoch,
                SaveKind.Periodic,
                1,
                "hash",
                2,
                "node-2/save",
                "http://node-2/control"
            );
            void Beats(string? id, long pulse, bool idleAcknowledges)
            {
                foreach (var n in new[] { wa, node, other, idle })
                {
                    bool acknowledges = n != idle || idleAcknowledges;
                    registry.Heartbeat(
                        n.Node,
                        n.Epoch,
                        n == node ? [new PartitionVersion(1, generation, 1)] : [],
                        simulationFrame: 42,
                        serving: true,
                        liveness: true,
                        maintenanceId: acknowledges ? id : null,
                        maintenancePulse: acknowledges ? pulse : 0
                    );
                }
                // Still loading the world: no frame and no acknowledgment.
                registry.Heartbeat(spare.Node, spare.Epoch, [], liveness: true);
            }
            // node-2 stops reporting partition 2, whose lease lapses: it waits for a recovery claim.
            Elapse(ref now, TimeSpan.FromSeconds(11), () => Beats(null, 0, false));
            registry.ExpireLeases();
            Assert(registry.GetPartitionOwner(2).Node == null);

            registry.SetMaintenance("pause");
            Beats("pause", 1, false);
            Assert(registry.AllPaused());
            Assert(registry.ClaimRecoveries(idle.Node, idle.Epoch, [2]).Length == 0);
            // Once node-3 holds the pause it may recover, and from then on the pause counts it.
            Beats("pause", 2, true);
            Assert(registry.ClaimRecoveries(idle.Node, idle.Epoch, [2]).Length == 1);
            registry.SetMaintenance("next");
            Beats("next", 3, false);
            Assert(!registry.AllPaused());
            Beats("next", 4, true);
            Assert(registry.AllPaused());
            registry.SetMaintenance(null);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
