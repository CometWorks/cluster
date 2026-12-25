using System.Net;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2943: a node's control-liveness rescue kick is ignored when the client's session is on another node, and
    /// carried out when it comes from the session's node, or names no node (an older node).
    /// </summary>
    private static void TestRescueKickNode()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("rescue-kick-node: " + what);
        }
        string root = Directory.CreateTempSubdirectory("rescue-kick-selftest-").FullName;
        TextWriter console = Console.Out;
        try
        {
            var endpoint = new IPEndPoint(IPAddress.Loopback, FreeUdpPort());
            using var gateway = new DirectGateway(
                new GatewayOptions(
                    endpoint,
                    endpoint,
                    null,
                    false,
                    null,
                    null,
                    null,
                    root,
                    TimeSpan.FromSeconds(10),
                    Admission,
                    null,
                    []
                )
            );
            GatewayRegistry registry = gateway.RegistryForSelfTest!;
            Register(registry, "node-4", "127.0.0.1:30967", Guid.NewGuid());
            Register(registry, "node-7", "127.0.0.1:30970", Guid.NewGuid());
            gateway.AddSessionForSelfTest(1, IPEndPoint.Parse("127.0.0.1:30970"));
            var log = new StringWriter();
            Console.SetOut(log);
            Check(
                gateway.RescueFromAnotherNodeForSelfTest(1, "node-4"),
                "a rescue from node-4 of a session on node-7 is ignored"
            );
            Check(
                log.ToString().Contains("Ignored the rescue kick of client 1 from node-4"),
                "and logged"
            );
            Check(
                !gateway.RescueFromAnotherNodeForSelfTest(1, "node-7"),
                "a rescue from the session's node is carried out"
            );
            Check(
                !gateway.RescueFromAnotherNodeForSelfTest(1, null)
                    && !gateway.RescueFromAnotherNodeForSelfTest(1, ""),
                "a rescue naming no node is carried out, as after a lost message (SE-3131)"
            );
            gateway.AddSessionForSelfTest(2, IPEndPoint.Parse("127.0.0.1:39999"));
            Check(
                !gateway.RescueFromAnotherNodeForSelfTest(2, "node-4"),
                "a session on an endpoint the Registry doesn't know is rescued as before"
            );
        }
        finally
        {
            Console.SetOut(console);
            Directory.Delete(root, true);
        }
    }
}
