using System.Net;

namespace ClusterRegistry;

/// <summary>
/// SE-2330 (rehearsal, 60 s cut): the Gateway removed every session of a region relay 45 s into a link cut
/// (<see cref="DirectGateway.DeadClientGrace"/>), while the relay held its clients for its 180 s hold, and on the return
/// the relay had to drop them all as unknown. A held relay's sessions now live as long as the hold: a cut longer than
/// the grace but inside the hold keeps them, and the hold's end removes them.
/// </summary>
internal static partial class SelfTest
{
    private static void TestRegionRelayHoldSessions()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("region-relay-hold-sessions: " + what);
            Console.WriteLine("region-relay-hold-sessions: " + what);
        }
        const int holdSeconds = 6;
        TimeSpan grace = DirectGateway.DeadClientGrace;
        DirectGateway.DeadClientGrace = TimeSpan.FromSeconds(2);
        string directory = Directory.CreateTempSubdirectory("relay-hold-selftest-").FullName;
        string path = Path.Combine(directory, "gateway-relay.sock");
        int ipcPort = FreeTcpPort();
        Environment.SetEnvironmentVariable("CLUSTER_ALLOW_TEST_ACCEPT_ALL", "true");
        var options = new GatewayOptions(
            new(IPAddress.Loopback, FreeUdpPort()),
            new IPEndPoint(IPAddress.Loopback, FreeUdpPort()),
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
                    HoldSeconds: holdSeconds,
                    DeadSeconds: 10
                ),
            ]
        );
        using var gateway = new DirectGateway(options);
        var gatewayThread = new Thread(() =>
        {
            try
            {
                gateway.Run();
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("region-relay-hold-sessions gateway failed: " + e);
            }
        })
        {
            IsBackground = true,
            Name = "Gateway-Relay-Hold-Self-Test",
        };
        gatewayThread.Start();
        try
        {
            using var main = new ScriptedRelay(path);
            main.Read(RelayIpcType.Config);
            const ulong client = 76561199500012330;
            const ulong relaySession = 1;
            const ulong ended = 76561199500012331;
            const ulong endedSession = 2;
            const ulong lost = 76561199500012332;
            const ulong lostSession = 3;
            const ulong late = 76561199500012478;
            const ulong lateSession = 4;
            ScriptedTcpRelay region = new(ipcPort, RegionRelayId, "us", RegionToken);
            region.Read(RelayIpcType.Config);
            region.Send(
                RelayIpcType.JoinRequest,
                0x23300,
                new
                {
                    clientId = client,
                    session = relaySession,
                    service = "DirectTransport",
                    name = "held",
                    remote = "127.0.0.1:1",
                }
            );
            Check(
                region
                    .Read(RelayIpcType.JoinAnswer, m => m.Correlation == 0x23300)
                    .Json.GetProperty("decision")
                    .GetString() == "accept",
                "the player joined through the region relay"
            );

            region.Send(
                RelayIpcType.JoinRequest,
                0x23301,
                new
                {
                    clientId = ended,
                    session = endedSession,
                    service = "DirectTransport",
                    name = "ended",
                    remote = "127.0.0.1:2",
                }
            );
            Check(
                region
                    .Read(RelayIpcType.JoinAnswer, m => m.Correlation == 0x23301)
                    .Json.GetProperty("decision")
                    .GetString() == "accept",
                "a second player joined through the region relay"
            );

            // SE-2478: a third player the relay itself will have lost by the time it comes back.
            region.Send(
                RelayIpcType.JoinRequest,
                0x23302,
                new
                {
                    clientId = lost,
                    session = lostSession,
                    service = "DirectTransport",
                    name = "lost",
                    remote = "127.0.0.1:3",
                }
            );
            region.Read(RelayIpcType.JoinAnswer, m => m.Correlation == 0x23302);

            // A cut longer than the dead-session grace (2 s here, 45 s live) and inside the hold (6 s).
            region.Dispose();
            // The Gateway ends the second player during the cut (a failed handover, say); the disconnect can't reach
            // the relay, which keeps the client.
            gateway.EndSessionForSelfTest(ended, "ended during the cut");
            Thread.Sleep(TimeSpan.FromSeconds(4));
            Check(
                gateway.SessionForSelfTest(client) is { DisconnectReason: null },
                "4 s into the cut (grace 2 s, hold 6 s) the session is still there"
            );
            Check(
                gateway.RegionRelayDownSinceOf("us") is { } down
                    && DateTimeOffset.UtcNow - down < TimeSpan.FromSeconds(10),
                "SE-2510: the link-loss window sees the region relay disconnected"
            );

            // The relay is back and still serves the client: the session is kept, nothing is ended on the relay.
            region = new ScriptedTcpRelay(ipcPort, RegionRelayId, "us", RegionToken);
            region.Read(RelayIpcType.Config);
            Check(
                gateway.RegionRelayDownSinceOf("us") == null,
                "SE-2510: the region relay is connected again for the link-loss window"
            );
            // SE-2478: a player joins through the relay as it comes back, and the join reaches the Gateway before the
            // snapshot gateway-rs took on reconnecting, which does not list it.
            region.Send(
                RelayIpcType.JoinRequest,
                0x24780,
                new
                {
                    clientId = late,
                    session = lateSession,
                    service = "DirectTransport",
                    name = "late",
                    remote = "127.0.0.1:4",
                }
            );
            Check(
                region
                    .Read(RelayIpcType.JoinAnswer, m => m.Correlation == 0x24780)
                    .Json.GetProperty("decision")
                    .GetString() == "accept",
                "a player joined through the relay as it came back, before its snapshot"
            );
            region.Send(
                RelayIpcType.SessionsSnapshot,
                0,
                new
                {
                    sessions = new[]
                    {
                        new { clientId = client, session = relaySession },
                        new { clientId = ended, session = endedSession },
                    },
                }
            );
            var told = System.Diagnostics.Stopwatch.StartNew();
            region.Read(
                RelayIpcType.Disconnect,
                m => m.Json.GetProperty("clientId").GetUInt64() == ended
            );
            Check(
                told.ElapsedMilliseconds < 1000,
                $"the reconcile tells the relay to drop the player the Gateway ended during the cut ({told.ElapsedMilliseconds} ms, not after the grace)"
            );
            Thread.Sleep(TimeSpan.FromSeconds(3));
            Check(
                gateway.SessionForSelfTest(ended) == null,
                "and that player's session is removed, not kept"
            );
            Check(
                gateway.SessionForSelfTest(client) is { DisconnectReason: null },
                "after the return the session is kept, past the grace again"
            );
            Check(
                gateway.SessionForSelfTest(lost) == null,
                "the held player the relay lost during the cut (not in its snapshot) is removed"
            );
            Check(
                gateway.SessionForSelfTest(late) is { DisconnectReason: null },
                "SE-2478: the player who joined before the snapshot arrived is not removed by it"
            );

            // A cut past the hold: the hold's end removes the session.
            region.Dispose();
            Thread.Sleep(TimeSpan.FromSeconds(holdSeconds + 3));
            Check(
                gateway.SessionForSelfTest(client) == null,
                "a cut past the hold removes the session when the hold ends"
            );
        }
        finally
        {
            DirectGateway.DeadClientGrace = grace;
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
