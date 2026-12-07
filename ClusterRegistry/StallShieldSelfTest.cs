namespace ClusterRegistry;

/// <summary>
/// SE-2298 (StallShield.cs): a pass that holds the registry lock longer than the lease TTL no longer kills the nodes
/// whose heartbeats waited behind it, and a node that stops heartbeating still dies one TTL after the stall.
/// Real clock, 2 s TTL: about 6 s.
/// </summary>
internal static partial class SelfTest
{
    private static void TestLeaseStallShield()
    {
        string directory = Directory.CreateTempSubdirectory("gw-selftest-").FullName;
        try
        {
            TimeSpan ttl = TimeSpan.FromSeconds(2);
            using var registry = new GatewayRegistry(
                directory,
                Admission,
                () => DateTimeOffset.UtcNow,
                ttl
            );
            NodeRegistration authority = registry.RegisterNode(
                Join("wa-1", "wa-one", Guid.NewGuid()) with
                {
                    Role = NodeRole.WA,
                    ControlEndpoint = "http://127.0.0.1:29419",
                }
            );
            NodeRegistration one = Register(registry, "one", "ep1", Guid.NewGuid());
            ulong partition = registry.AllocatePartitionIds(one.Node, one.Epoch, 1)[0];
            registry.ClaimPartition(partition, one.Node, one.Epoch, 0);
            long generation = registry
                .Partitions()
                .Single(x => x.Partition == partition)
                .Generation;
            void Beat()
            {
                registry.Heartbeat(authority.Node, authority.Epoch, []);
                registry.Heartbeat(
                    one.Node,
                    one.Epoch,
                    [new PartitionVersion(partition, generation, 0)]
                );
            }
            Beat();
            registry.ExpireLeases();

            // The lease thread sweeps every 100 ms while a pass holds the lock for 1.5 TTL; the heartbeats wait.
            using var stop = new CancellationTokenSource();
            var sweeper = new Thread(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    registry.ExpireLeases();
                    Thread.Sleep(100);
                }
            });
            var pass = new Thread(() => registry.HoldLockForSelfTest(ttl * 1.5));
            pass.Start();
            Thread.Sleep(50);
            sweeper.Start();
            pass.Join();
            // The sweeper had the lock queued ahead of the heartbeats; give it its turn.
            Thread.Sleep(200);
            Beat();
            Assert(registry.LeaseStallShields == 1);
            Assert(
                registry
                    .Nodes()
                    .Where(x => x.Node is "wa-1" or "one")
                    .All(x => x.State == NodeState.Active)
            );
            Assert(registry.WorldAuthority() is { Node: "wa-1" });
            Assert(registry.Partitions().Single(x => x.Partition == partition).Node == one.Node);

            // Control: the shield is one TTL, not immunity. The WA stops heartbeating and is Dead after its lease.
            DateTime deadline = DateTime.UtcNow + ttl * 3;
            while (
                registry.Nodes().Single(x => x.Node == "wa-1").State != NodeState.Dead
                && DateTime.UtcNow < deadline
            )
            {
                registry.Heartbeat(
                    one.Node,
                    one.Epoch,
                    [new PartitionVersion(partition, generation, 0)]
                );
                Thread.Sleep(200);
            }
            stop.Cancel();
            sweeper.Join();
            Assert(registry.Nodes().Single(x => x.Node == "wa-1").State == NodeState.Dead);
            Assert(registry.Nodes().Single(x => x.Node == "one").State == NodeState.Active);
            AssertConflict(() => registry.Heartbeat(authority.Node, authority.Epoch, []));
            Assert(registry.LeaseStallShields == 1);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
