using System.Net;
using System.Reflection;
using System.Text.Json;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2366: a node the Registry declared Dead gets no World Authority command through the Gateway. A region host
    /// cut off past its hold window keeps simulating; its nodes are declared Dead and the main host recovers their
    /// partitions from saves. When the link returns, the node's WaOutbox resends the commands of the whole cut before
    /// its heartbeat learns of the fence, and the Gateway forwarded them: it checked the frame's origin and the World
    /// Authority generation, not the node's state. Payments and settlements of a timeline the takeover rolled back
    /// were applied to the ledger.
    ///
    /// The frame goes through the real RouteGlobalMessage. No World Authority link is connected, so a frame that
    /// passes admission fails at the send ("target node link is disconnected"); a refused one never gets there.
    /// </summary>
    private static void TestAuthorityFence()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("authority-fence: " + what);
        }
        string directory = Path.Combine(Path.GetTempPath(), "authority-fence-" + Guid.NewGuid());
        var options = new GatewayOptions(
            new(IPAddress.Loopback, FreeUdpPort()),
            new(IPAddress.Loopback, FreeUdpPort()),
            null,
            false,
            null,
            null,
            null,
            directory,
            TimeSpan.FromSeconds(1),
            Admission,
            null,
            []
        );
        TextWriter error = Console.Error;
        var captured = new StringWriter();
        using var gateway = new DirectGateway(options);
        try
        {
            GatewayRegistry registry = (GatewayRegistry)
                typeof(DirectGateway)
                    .GetField("_registry", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .GetValue(gateway)!;
            MethodInfo getLink = typeof(DirectGateway).GetMethod(
                "GetNodeLink",
                BindingFlags.NonPublic | BindingFlags.Instance
            )!;
            MethodInfo route = typeof(DirectGateway).GetMethod(
                "RouteGlobalMessage",
                BindingFlags.NonPublic | BindingFlags.Instance
            )!;
            NodeRegistration authority = registry.RegisterNode(
                Join("wa-1", "127.0.0.1:28450", Guid.NewGuid()) with
                {
                    Role = NodeRole.WA,
                }
            );
            NodeRegistration live = registry.RegisterNode(
                Join("node-1", "127.0.0.1:28451", Guid.NewGuid())
            );
            NodeRegistration draining = registry.RegisterNode(
                Join("node-2", "127.0.0.1:28452", Guid.NewGuid())
            );
            registry.CloseNode(draining.Node, draining.Epoch);
            NodeRegistration dead = registry.RegisterNode(
                Join("node-3", "127.0.0.1:28453", Guid.NewGuid())
            );
            long generation = registry.WorldAuthority().Generation;
            Check(generation > 0, "the fixture has a World Authority generation");

            long sequence = 0;
            // What the Gateway logs for a command frame from `node`: "admitted" when it got as far as the send to the
            // World Authority, "refused" when admission threw it out.
            string Route(NodeRegistration node)
            {
                byte[] frame = JsonSerializer.SerializeToUtf8Bytes(
                    new
                    {
                        Kind = node.Role == NodeRole.WA ? "Broadcast" : "Command",
                        Generation = generation,
                        Origin = node.Node,
                        Subsystem = "ledger",
                        Sequence = ++sequence,
                        OperationId = Guid.NewGuid(),
                        Payload = "{}",
                    }
                );
                object link = getLink.Invoke(gateway, [IPEndPoint.Parse(node.Endpoint)])!;
                captured.GetStringBuilder().Clear();
                Console.SetError(captured);
                try
                {
                    route.Invoke(gateway, [link, frame]);
                }
                finally
                {
                    Console.SetError(error);
                }
                string log = captured.ToString();
                return log.Contains("target node link is disconnected", StringComparison.Ordinal)
                        ? "admitted"
                    : log.Contains("Rejected global-state frame", StringComparison.Ordinal)
                        ? "refused"
                    : "unknown: " + log.Trim();
            }

            // Both Active links are disconnected. The first failed send must not skip the second.
            Route(authority);
            string broadcast = captured.ToString();
            Check(
                broadcast.Contains(live.Endpoint) && broadcast.Contains(dead.Endpoint),
                "broadcast attempts both Active links even when the first is disconnected"
            );
            Check(Route(live) == "admitted", "an Active node's command is admitted");
            Check(Route(draining) == "admitted", "a Closed (draining) node's command is admitted");
            // SE-2446: what the storage service asks before it takes a node's write.
            Check(
                registry.IsMember(live.Node, live.Epoch)
                    && registry.IsMember(draining.Node, draining.Epoch)
                    && registry.IsMember(dead.Node, dead.Epoch),
                "Active and Closed node epochs are members"
            );
            Check(
                !registry.IsMember(live.Node, live.Epoch + 1) && !registry.IsMember("node-9", 1),
                "another epoch of a node and an unknown node are no members"
            );
            Check(
                registry.DeclareDead(dead.Node, dead.Epoch, "SE-2366 self-test"),
                "the fixture declares node-3 dead"
            );
            Check(
                registry.Nodes().Single(x => x.Node == dead.Node).State == NodeState.Dead,
                "node-3's row is Dead"
            );
            Check(
                !registry.IsMember(dead.Node, dead.Epoch)
                    && registry.IsMember(live.Node, live.Epoch),
                "a Dead node epoch is no member: the storage service refuses its writes"
            );
            string verdict = Route(dead);
            Check(
                verdict == "refused",
                "a Dead node's command, sent under the live World Authority generation, is refused (got "
                    + verdict
                    + ")"
            );
        }
        finally
        {
            Console.SetError(error);
            try
            {
                Directory.Delete(directory, true);
            }
            catch (IOException) { }
        }
    }
}
