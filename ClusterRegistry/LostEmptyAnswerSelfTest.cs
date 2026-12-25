using ClusterPlugin;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-3181: the Registry takes a closing node's Empty report and the answer gets lost. The node's next heartbeat says
    /// Empty, and the node exits on it as on the answer. Without the fix it waited for Closed for good, renewed its
    /// lease and kept its slot. A node that never reported itself Empty doesn't exit, whatever its row says.
    /// </summary>
    private static void TestLostEmptyAnswer()
    {
        string directory = Directory.CreateTempSubdirectory("gw-lost-empty-").FullName;
        try
        {
            DateTimeOffset now = DateTimeOffset.UnixEpoch;
            using var registry = new GatewayRegistry(directory, Admission, () => now);
            NodeRegistration node = Register(registry, "closing", "local", Guid.NewGuid());
            var report = new EmptyReport();
            bool finals = false,
                loseRequest = false,
                loseAnswer = false;
            int posts = 0;
            // One round of the node's registry loop: a heartbeat, then what the node makes of the state it names.
            bool Beat(EmptyReport by)
            {
                now += TimeSpan.FromSeconds(1);
                NodeState state = registry.Heartbeat(node.Node, node.Epoch).State;
                try
                {
                    return by.Accepted(
                        state == NodeState.Closed,
                        state == NodeState.Empty,
                        () => finals,
                        () =>
                        {
                            posts++;
                            if (loseRequest)
                                throw new TaskCanceledException("the request got lost");
                            registry.MarkEmpty(node.Node, node.Epoch);
                            if (loseAnswer)
                                throw new TaskCanceledException("the answer got lost");
                        }
                    );
                }
                catch (TaskCanceledException)
                {
                    return false;
                }
            }
            NodeState State() => registry.Nodes().Single().State;

            Assert(!Beat(report) && posts == 0); // just registered, or a spare without units
            registry.CloseNode(node.Node, node.Epoch);
            Assert(!Beat(report) && posts == 0); // its finals are not in: nothing is reported
            finals = loseRequest = true;
            Assert(!Beat(report) && posts == 1 && State() == NodeState.Closed); // still Closed: it asks again
            loseRequest = false;
            loseAnswer = true;
            Assert(!Beat(report) && posts == 2 && State() == NodeState.Empty);
            Assert(Beat(report) && posts == 2); // told Empty by a heartbeat: it exits, without another report
            Assert(!Beat(new EmptyReport()) && posts == 2); // a node that reported nothing stays
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
