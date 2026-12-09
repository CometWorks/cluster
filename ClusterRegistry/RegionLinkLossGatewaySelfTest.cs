using System.Net;

namespace ClusterRegistry;

/// <summary>
/// SE-2197 (acceptance finding on the two-region bed): the main relay's node link to a region node times out before the
/// Registry's link-loss window opens. Its clients must stall, not be force-reconnected: the link's return re-attaches
/// them, and only the window running out (the Registry no longer holds the node) ends them. Driven through a scripted
/// gateway-rs; the Registry's hold is stood in for by <see cref="DirectGateway.LinkLossHoldForTest"/>.
/// </summary>
internal static partial class SelfTest
{
    private static void TestRegionLinkLossGateway()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("region-link-loss-gateway: " + what);
            Console.WriteLine("region-link-loss-gateway: " + what);
        }
        string directory = Directory.CreateTempSubdirectory("link-loss-gateway-selftest-").FullName;
        string path = Path.Combine(directory, "gateway-relay.sock");
        Environment.SetEnvironmentVariable("CLUSTER_ALLOW_TEST_ACCEPT_ALL", "true");
        var backend = new IPEndPoint(IPAddress.Loopback, FreeUdpPort());
        var options = new GatewayOptions(
            new(IPAddress.Loopback, FreeUdpPort()),
            backend,
            null,
            false,
            null,
            null,
            null,
            null,
            TimeSpan.FromSeconds(10),
            null,
            null,
            [],
            DirectFrontend: true,
            ExternalRelay: true,
            RelaySocket: path
        );
        bool held = true;
        DirectGateway.LinkLossHoldForTest = endpoint =>
            endpoint == backend.ToString() && Volatile.Read(ref held)
                ? TimeSpan.FromSeconds(30)
                : null;
        using var gateway = new DirectGateway(options);
        var gatewayThread = new Thread(() =>
        {
            try
            {
                gateway.Run();
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("region-link-loss-gateway failed: " + e);
            }
        })
        {
            IsBackground = true,
            Name = "Gateway-Link-Loss-Self-Test",
        };
        gatewayThread.Start();
        try
        {
            using var relay = new ScriptedRelay(path);
            relay.Read(RelayIpcType.Config);
            const ulong client = 76561199500002197;
            relay.Send(
                RelayIpcType.JoinRequest,
                0x2197,
                new
                {
                    clientId = client,
                    session = 1UL,
                    service = "DirectTransport",
                    name = "cross-region",
                    remote = "127.0.0.1:1",
                }
            );
            Check(
                relay
                    .Read(RelayIpcType.JoinAnswer, m => m.Correlation == 0x2197)
                    .Json.GetProperty("decision")
                    .GetString() == "accept",
                "the client joined"
            );
            bool Attach(RelayIpcMessage m) =>
                m.Json.GetProperty("kind").GetString() == "attach"
                && m.Json.GetProperty("clientId").GetUInt64() == client;
            relay.Read(RelayIpcType.NodeFrame, Attach);
            void Link(bool connected) =>
                relay.Send(
                    RelayIpcType.LinkState,
                    0,
                    new
                    {
                        endpoint = backend.ToString(),
                        connected,
                        reason = connected ? null : "selftest region link cut",
                    }
                );
            bool Ended() =>
                relay.Seen.Any(m =>
                    m.Type == RelayIpcType.Disconnect
                    && m.Json.GetProperty("clientId").GetUInt64() == client
                ) || gateway.SessionForSelfTest(client) is not { DisconnectReason: null };

            // A cut shorter than the window: the client stalls, then the link's return re-attaches it.
            relay.Seen.Clear();
            Link(false);
            Thread.Sleep(3000);
            Check(!Ended(), "a cut inside the window holds the client (3 s, no reconnect)");
            // SE-2199 (package v, case 4b): gateway-rs ended the hold 10 s in with client-backlog-overflow. The hold is a
            // deliberate one, so the client's backlog does not age while it stands (attachPending to gateway-rs).
            Check(
                gateway.LinkLossHeldForSelfTest(client) == true,
                "the held client's backlog is exempt from the age bound"
            );
            Link(true);
            relay.Read(RelayIpcType.NodeFrame, Attach);
            Thread.Sleep(1500);
            Check(!Ended(), "the link's return re-attaches the held client and keeps it");
            Check(
                gateway.LinkLossHeldForSelfTest(client) == false,
                "the backlog ages again once the hold ended"
            );

            // A cut that outlasts the window: once the Registry no longer holds the node, the client is reconnected.
            relay.Seen.Clear();
            Link(false);
            Thread.Sleep(2000);
            Check(!Ended(), "a second cut holds the client again");
            Volatile.Write(ref held, false);
            relay.Read(
                RelayIpcType.Disconnect,
                m => m.Json.GetProperty("clientId").GetUInt64() == client
            );
            Check(true, "the window run out ends the held client (node-link-lost)");
        }
        finally
        {
            DirectGateway.LinkLossHoldForTest = null;
            gateway.Stop();
            Environment.SetEnvironmentVariable("CLUSTER_ALLOW_TEST_ACCEPT_ALL", null);
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException) { }
        }
    }
}
