namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-3181: the step in which a starting node takes over the World Authority's state takes minutes on a loaded host,
    /// and the node reports Serving in the middle of it. The Registry closed it for a stall. Now such a step has the long
    /// limit, a node that has started still has 45 s, and one that hangs in its start is closed and killed in the end.
    /// </summary>
    private static void TestStartStall()
    {
        string directory = Directory.CreateTempSubdirectory("gw-start-stall-").FullName;
        try
        {
            DateTimeOffset now = DateTimeOffset.UnixEpoch;
            using var registry = new GatewayRegistry(
                directory,
                Admission,
                () => now,
                TimeSpan.FromSeconds(15)
            );
            NodeRegistration Start(string name) => Register(registry, name, name, Guid.NewGuid());
            // The node's heartbeats, once a second; its state after them.
            NodeState Beat(
                NodeRegistration node,
                int seconds,
                long frame,
                bool serving,
                int pending = 0
            )
            {
                for (int second = 0; second < seconds; second++)
                {
                    now += TimeSpan.FromSeconds(1);
                    if (Row(node).State != NodeState.Dead)
                        registry.Heartbeat(
                            node.Node,
                            node.Epoch,
                            simulationFrame: frame,
                            recoveryLoadsPending: pending,
                            serving: serving
                        );
                    registry.ExpireLeases();
                }
                return Row(node).State;
            }
            NodeRegistration Row(NodeRegistration node) =>
                registry.Nodes().Single(x => x.Node == node.Node);

            // Serving comes in the middle of the 201 s step.
            NodeRegistration slow = Start("slow");
            Assert(Beat(slow, 110, 12, serving: false) == NodeState.Active);
            Assert(Beat(slow, 91, 12, serving: true) == NodeState.Active);
            // The step ends and the node plays: it has the short limit from here on.
            Assert(Beat(slow, 1, 13, serving: true) == NodeState.Active);
            Assert(Beat(slow, 44, 13, serving: true) == NodeState.Active);
            Assert(Beat(slow, 1, 13, serving: true) == NodeState.Closed);
            Assert(Beat(slow, 45, 13, serving: true) == NodeState.Dead);

            // Serving came first and frames went on; the state arrives later, and the node says so.
            NodeRegistration late = Start("late");
            for (int frame = 0; frame < 5; frame++)
                Beat(late, 1, frame, serving: true, pending: 1);
            Assert(Beat(late, 201, 4, serving: true, pending: 1) == NodeState.Active);
            Assert(Beat(late, 1, 5, serving: true) == NodeState.Active);
            Assert(Beat(late, 45, 5, serving: true) == NodeState.Closed);

            // A node that hangs in its start: closed after 10 minutes, dead after 15.
            NodeRegistration hung = Start("hung");
            Assert(Beat(hung, 600, 12, serving: false) == NodeState.Active);
            Assert(Beat(hung, 1, 12, serving: false) == NodeState.Closed);
            Assert(Beat(hung, 300, 12, serving: false) == NodeState.Dead);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
