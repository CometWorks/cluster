namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2343: the NodeLifecycle model's LapseIsFinal. A node whose lease has lapsed is dead to the Registry even
    /// before the sweep declares it Dead: its heartbeat and its claims are refused, so a lapsed node cannot renew a
    /// lease the sweep is about to expire, or claim a partition the Registry is about to give away. On main both were
    /// answered as long as the sweep had not run yet. The lapse is not final where the sweep itself would not expire
    /// the lease: the start-up hold of a restarted Gateway, and a sweep that runs late by half a TTL (the registry was
    /// busy; SE-2298 shields the leases). A lease held by a network window is covered by the multihost-window sections.
    /// </summary>
    private static void TestLeaseLapseIsFinal()
    {
        static bool Refused(Action action)
        {
            try
            {
                action();
                return false;
            }
            catch (RegistryConflictException e) when (e.Message.Contains("lease lapsed"))
            {
                return true;
            }
        }
        string directory = Directory.CreateTempSubdirectory("gw-selftest-").FullName;
        TextWriter console = Console.Out;
        Console.SetOut(TextWriter.Null);
        try
        {
            DateTimeOffset now = DateTimeOffset.UnixEpoch;
            NodeRegistration one,
                two;
            using (
                var registry = new GatewayRegistry(
                    directory,
                    Admission,
                    () => now,
                    TimeSpan.FromSeconds(10)
                )
            )
            {
                one = Register(registry, "one", "ep-one", Guid.NewGuid());
                two = Register(registry, "two", "ep-two", Guid.NewGuid());
                registry.ClaimPartition(1, one.Node, one.Epoch, 0);
                registry.ExpireLeases(); // a sweep has run: the Registry is past its start-up hold

                // "one" goes silent past its lease; "two" heartbeats; the sweep has not run since.
                Elapse(
                    ref now,
                    TimeSpan.FromSeconds(11),
                    () => registry.Heartbeat(two.Node, two.Epoch, [])
                );
                Assert(registry.Nodes().Single(x => x.Node == "one").State == NodeState.Active);
                Assert(Refused(() => registry.Heartbeat(one.Node, one.Epoch, [])));
                Assert(Refused(() => registry.ClaimPartition(2, one.Node, one.Epoch, 0)));
                Assert(Refused(() => registry.ClaimRecoveries(one.Node, one.Epoch, [])));
                // The control: the node that kept its lease is answered.
                registry.Heartbeat(two.Node, two.Epoch, []);
                registry.ClaimPartition(3, two.Node, two.Epoch, 0);
                // The sweep then does what the refusal promised: "one" is Dead and partition 1 is free.
                registry.ExpireLeases();
                Assert(registry.Nodes().Single(x => x.Node == "one").State == NodeState.Dead);
                Assert(registry.GetPartitionOwner(1)?.Node == null);
            }

            // A restarted Gateway holds every lease for one TTL: "two" was silent through the restart and is answered.
            now += TimeSpan.FromSeconds(30);
            using (
                var registry = new GatewayRegistry(
                    directory,
                    Admission,
                    () => now,
                    TimeSpan.FromSeconds(10)
                )
            )
            {
                registry.Heartbeat(two.Node, two.Epoch, []);
                registry.ExpireLeases();
                Assert(registry.Nodes().Single(x => x.Node == "two").State == NodeState.Active);
            }
        }
        finally
        {
            Console.SetOut(console);
            Directory.Delete(directory, true);
        }

        // A late sweep: the registry clock and the monotonic clock both moved on by half a TTL since the last sweep,
        // so the next sweep shields the leases first and a heartbeat that waited behind the stall is answered. A 1 s TTL
        // keeps the real wait short. The control: the same lapse without the monotonic gap is refused.
        string busy = Directory.CreateTempSubdirectory("gw-selftest-").FullName;
        Console.SetOut(TextWriter.Null);
        try
        {
            DateTimeOffset now = DateTimeOffset.UnixEpoch;
            using var registry = new GatewayRegistry(
                busy,
                Admission,
                () => now,
                TimeSpan.FromSeconds(1)
            );
            NodeRegistration node = Register(registry, "one", "ep-one", Guid.NewGuid());
            registry.ExpireLeases();
            now += TimeSpan.FromSeconds(2);
            Assert(Refused(() => registry.Heartbeat(node.Node, node.Epoch, [])));
            Thread.Sleep(600);
            registry.Heartbeat(node.Node, node.Epoch, []);
            registry.ExpireLeases();
            Assert(registry.Nodes().Single(x => x.Node == "one").State == NodeState.Active);
        }
        finally
        {
            Console.SetOut(console);
            Directory.Delete(busy, true);
        }
        Console.WriteLine(
            "lease-lapse-final: a lapsed, unswept lease is refused heartbeat and claims; start-up hold and late sweep answered"
        );
    }
}
