using System.Diagnostics;
using System.Net;

namespace ClusterRegistry;

/// <summary>
/// SE-2197 (acceptance finding on the two-region bed, long cut): a player whose region relay session is still alive joins
/// again through the main relay. Single-flight refused that join until the old relay timed the session out (2 min). The
/// join through another relay now ends the old session at once and is accepted. A second join through the SAME relay is
/// still refused and ends nothing.
/// </summary>
internal static partial class SelfTest
{
    private static void TestRegionRelayRejoin()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("region-relay-rejoin: " + what);
            Console.WriteLine("region-relay-rejoin: " + what);
        }
        string directory = Directory.CreateTempSubdirectory("relay-rejoin-selftest-").FullName;
        string path = Path.Combine(directory, "gateway-relay.sock");
        int ipcPort = FreeTcpPort();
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
            JoinToken: RegionToken,
            ExternalRelay: true,
            RelaySocket: path,
            Region: "eu",
            RegionRelays:
            [
                new RegionRelayOptions(
                    RegionRelayId,
                    "us",
                    new IPEndPoint(IPAddress.Loopback, ipcPort),
                    Steam: null,
                    Direct: new IPEndPoint(IPAddress.Loopback, FreeUdpPort()),
                    ServerName: null,
                    HoldSeconds: 30,
                    DeadSeconds: 10
                ),
            ]
        );
        TimeSpan heldFloorBefore = DirectGateway.HeldSourceFloor;
        using var gateway = new DirectGateway(options);
        // SE-2235 (joined with SE-2197): the relays' holdSeconds is the floor of the held-source cap, so a source held for
        // an unreachable region target waits out the link-loss window before its target is declared dead.
        TimeSpan heldFloor = DirectGateway.HeldSourceFloor;
        DirectGateway.HeldSourceFloor = heldFloorBefore;
        if (heldFloor < TimeSpan.FromSeconds(30))
            throw new InvalidOperationException(
                $"region-relay-rejoin: the held-source cap floor is {heldFloor.TotalSeconds:F0} s, not the relays' holdSeconds 30"
            );
        var gatewayThread = new Thread(() =>
        {
            try
            {
                gateway.Run();
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("region-relay-rejoin gateway failed: " + e);
            }
        })
        {
            IsBackground = true,
            Name = "Gateway-Relay-Rejoin-Self-Test",
        };
        gatewayThread.Start();
        try
        {
            using var main = new ScriptedRelay(path);
            main.Read(RelayIpcType.Config);
            using var region = new ScriptedTcpRelay(ipcPort, RegionRelayId, "us", RegionToken);
            region.Read(RelayIpcType.Config);
            const ulong client = 76561199500012197;
            object Join(ulong session) =>
                new
                {
                    clientId = client,
                    session,
                    service = "DirectTransport",
                    name = "rejoin",
                    remote = "127.0.0.1:" + session,
                };
            string Decision(RelayIpcMessage answer) =>
                answer.Json.GetProperty("decision").GetString()!;

            region.Send(RelayIpcType.JoinRequest, 0x21970, Join(1));
            Check(
                Decision(region.Read(RelayIpcType.JoinAnswer, m => m.Correlation == 0x21970))
                    == "accept",
                "the player joined through the region relay"
            );

            // A second join through the same relay: refused, the session it has stays.
            region.Send(RelayIpcType.JoinRequest, 0x21971, Join(2));
            Check(
                Decision(region.Read(RelayIpcType.JoinAnswer, m => m.Correlation == 0x21971))
                    == "reject",
                "a second join through the same relay is refused"
            );
            Check(
                gateway.SessionForSelfTest(client) is { DisconnectReason: null },
                "and the session through it stays"
            );

            // The player comes back through the main relay: the region relay's session ends at once and the join
            // goes on.
            Stopwatch waited = Stopwatch.StartNew();
            main.Send(RelayIpcType.JoinRequest, 0x21972, Join(3));
            Check(
                Decision(main.Read(RelayIpcType.JoinAnswer, m => m.Correlation == 0x21972))
                    == "accept",
                $"the join through the main relay is accepted at once ({waited.ElapsedMilliseconds} ms, not the old relay's 2 min)"
            );
            region.Read(
                RelayIpcType.Disconnect,
                m => m.Json.GetProperty("clientId").GetUInt64() == client
            );
            Check(true, "the region relay is told to drop the old session");
            Check(
                gateway.SessionForSelfTest(client) is { DisconnectReason: null },
                "the player has one live session, the new one"
            );

            // And back the other way: a main relay session ends when the player joins through the region relay.
            region.Send(RelayIpcType.JoinRequest, 0x21973, Join(4));
            Check(
                Decision(region.Read(RelayIpcType.JoinAnswer, m => m.Correlation == 0x21973))
                    == "accept",
                "a join through the region relay ends the main relay's session and is accepted"
            );
            main.Read(
                RelayIpcType.Disconnect,
                m => m.Json.GetProperty("clientId").GetUInt64() == client
            );
            Check(true, "the main relay is told to drop its session");
        }
        finally
        {
            gateway.Stop();
            gatewayThread.Join(2000);
            Environment.SetEnvironmentVariable("CLUSTER_ALLOW_TEST_ACCEPT_ALL", null);
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException) { }
        }
    }
}
