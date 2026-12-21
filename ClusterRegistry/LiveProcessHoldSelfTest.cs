using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// #1218: a node whose process froze (a blocking full GC under host CPU saturation) keeps its lease while its host
    /// reports the process running, up to the grace; a crash (Gone), a host that stopped reporting, the end of the grace
    /// and a disabled grace all still declare it Dead.
    /// </summary>
    private static void TestLiveProcessHold()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("live-process-hold: " + what);
        }
        TimeSpan ttl = TimeSpan.FromSeconds(15);
        string root = Path.Combine(
            Path.GetTempPath(),
            "cluster-live-process-hold-" + Guid.NewGuid()
        );
        DateTimeOffset now = DateTimeOffset.UtcNow;
        try
        {
            using var registry = new GatewayRegistry(root, Admission, () => now, ttl)
            {
                LiveProcessGrace = TimeSpan.FromSeconds(60),
            };
            var request = new Admin.ExecutorPollRequest(
                "host-1",
                "executor-1",
                Guid.NewGuid(),
                null,
                1,
                []
            );
            request = request with { Lease = registry.PollExecutor(request).Lease };
            // One frozen node per case, each on its own slot of host-1.
            NodeRegistration Start(string node, ulong partition)
            {
                registry.PutNodeSlot(
                    "slot-" + node,
                    "host-1",
                    NodeRole.Regular,
                    NodeDesiredState.Wanted
                );
                NodeRegistration row = Register(
                    registry,
                    node,
                    "127.0.0.1:" + (28400 + (int)partition),
                    Guid.NewGuid()
                );
                registry.ClaimPartition(partition, row.Node, row.Epoch, 0);
                return row;
            }
            Admin.ExecutorNodeReport Report(NodeRegistration row, Admin.NodeObservation state) =>
                new("slot-" + row.Node, "attempt-" + row.Node, state, row.Node, row.Epoch, null);
            void Poll(params Admin.ExecutorNodeReport[] reports)
            {
                request = request with { Sequence = request.Sequence + 1, Reports = reports };
                registry.PollExecutor(request);
            }
            bool Live(NodeRegistration row, ulong partition) =>
                registry.HasLiveNode(row.Node, row.Epoch)
                && registry.HasLiveOwnership(partition, row.Node, row.Epoch, 1);
            NodeState State(NodeRegistration row) =>
                registry.Nodes().Single(x => x.Node == row.Node).State;

            NodeRegistration frozen = Start("frozen", 1),
                crashed = Start("crashed", 2),
                orphaned = Start("orphaned", 3);
            NodeRegistration[] all = [frozen, crashed, orphaned];
            Poll([.. all.Select(row => Report(row, Admin.NodeObservation.Ready))]);
            Check(
                all.All(row => Live(row, (ulong)Array.IndexOf(all, row) + 1)),
                "every node starts live"
            );

            // 18:47:40 local-node-3: the process freezes right after a renewal. The host keeps reporting it Ready; the
            // crashed node's process is gone; the orphaned node's host stops reporting.
            for (int second = 1; second <= 30; second++)
            {
                now = now.AddSeconds(1);
                if (second % 2 == 0) // Quasar.Host polls every 2 s on polaris
                    Poll(
                        Report(frozen, Admin.NodeObservation.Ready),
                        Report(crashed, Admin.NodeObservation.Gone)
                    );
                registry.ExpireLeases();
            }
            Check(
                State(frozen) == NodeState.Active && Live(frozen, 1),
                "a frozen node whose host reports it running is held past its lease"
            );
            Check(
                State(crashed) == NodeState.Dead
                    && registry.PartitionsOwnedBy(crashed.Node, crashed.Epoch).Length == 0,
                "a node whose process is Gone dies at its lease, as before"
            );
            Check(
                State(orphaned) == NodeState.Dead,
                "a node whose host stopped reporting dies once the last report is stale"
            );

            // 18:48:15: it wakes. Its heartbeat renews the lease and keeps the partition: no fence, no players dropped.
            registry.Heartbeat(frozen.Node, frozen.Epoch, [new PartitionVersion(1, 1, 3)]);
            Check(
                State(frozen) == NodeState.Active
                    && registry.ExpireLeases() == 0
                    && Live(frozen, 1),
                "the woken node renews and keeps its partition"
            );

            // A freeze past the grace (counted from the last renewal) is death even while the host reports it running.
            DateTimeOffset renewed = now;
            while (now < renewed + TimeSpan.FromSeconds(59))
            {
                now = now.AddSeconds(1);
                Poll(Report(frozen, Admin.NodeObservation.Ready)); // accepted: a held lease is live (#1218)
                registry.ExpireLeases();
            }
            Check(State(frozen) == NodeState.Active, "held up to the grace");
            now = now.AddSeconds(2);
            registry.ExpireLeases();
            Check(
                State(frozen) == NodeState.Dead
                    && registry.PartitionsOwnedBy(frozen.Node, frozen.Epoch).Length == 0,
                "past the grace the node is Dead and its partition released"
            );

            // A freeze right after a frame report: the first report after it carries the same frame. The silence is not a
            // game-thread stall (no Closed, no forced drain 9 s after waking) - once a minute; a second freeze soon after is.
            NodeRegistration stalled = Start("stalled", 5);
            long frame = 100;
            void Beat(long simulationFrame) =>
                registry.Heartbeat(
                    stalled.Node,
                    stalled.Epoch,
                    [new PartitionVersion(5, 1, 3)],
                    simulationFrame: simulationFrame
                );
            void Freeze(int seconds)
            {
                for (int second = 1; second <= seconds; second++)
                {
                    now = now.AddSeconds(1);
                    if (second % 2 == 0)
                        Poll(Report(stalled, Admin.NodeObservation.Ready));
                    registry.ExpireLeases();
                }
            }
            for (int second = 0; second < 3; second++)
            {
                Beat(++frame);
                now = now.AddSeconds(1);
            }
            Poll(Report(stalled, Admin.NodeObservation.Ready));
            Freeze(35);
            Beat(frame);
            Check(
                State(stalled) == NodeState.Active && Live(stalled, 5),
                "a node waking from a freeze on an unchanged frame is not closed as stalled"
            );
            for (int second = 0; second < 5; second++)
            {
                now = now.AddSeconds(1);
                Beat(++frame);
            }
            Freeze(50); // past SimulationStallDrain (45 s, SE-2013), still within the minute
            Beat(frame);
            Check(
                State(stalled) == NodeState.Closed,
                "a second freeze within the minute counts as a stall again (closed for a drain)"
            );

            // Control: grace 0 is the old behaviour - the lapse is death however alive the process is.
            registry.LiveProcessGrace = TimeSpan.Zero;
            NodeRegistration unheld = Start("unheld", 4);
            Poll(Report(unheld, Admin.NodeObservation.Ready));
            now = now.AddSeconds(16); // its Ready report is 16 s old: fresh enough for a hold
            registry.ExpireLeases();
            Check(State(unheld) == NodeState.Dead, "with the grace off a lapsed lease is death");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
