using System.Diagnostics;
using System.Net;

namespace ClusterRegistry;

/// <summary>
/// SE-2197 (acceptance finding on the two-region bed, long cut): a player whose region relay session is still alive joins
/// again through the main relay. Single-flight refused that join until the old relay timed the session out (2 min). The
/// join through another relay now ends the old session at once and is accepted. A second join through the SAME relay is
/// still refused and ends nothing.
/// SE-3197: over Steam, where a session request comes before the login, only the login ends the old session. Without it the
/// join waits, is refused after a while, and the old session stays.
/// </summary>
internal static partial class SelfTest
{
    private static void TestRegionRelayRejoin() =>
        RelayRejoin("region-relay-rejoin", steam: false, RejoinThroughOtherRelay);

    private static void TestRegionRelayRejoinSteam() =>
        RelayRejoin("region-relay-rejoin-steam", steam: true, SteamRejoinThroughOtherRelay);

    private static void RelayRejoin(
        string name,
        bool steam,
        Action<DirectGateway, ScriptedRelay, ScriptedTcpRelay, Action<bool, string>> test
    )
    {
        void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException(name + ": " + what);
            Console.WriteLine(name + ": " + what);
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
            SteamListen: steam ? new(IPAddress.Loopback, FreeUdpPort()) : null,
            Region: "eu",
            RegionRelays:
            [
                new RegionRelayOptions(
                    RegionRelayId,
                    "us",
                    new IPEndPoint(IPAddress.Loopback, ipcPort),
                    Steam: steam ? new IPEndPoint(IPAddress.Loopback, FreeUdpPort()) : null,
                    Direct: new IPEndPoint(IPAddress.Loopback, FreeUdpPort()),
                    ServerName: null,
                    HoldSeconds: 30,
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
                Console.Error.WriteLine(name + " gateway failed: " + e);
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
            test(gateway, main, region, Check);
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

    private static string Decision(RelayIpcMessage answer) =>
        answer.Json.GetProperty("decision").GetString()!;

    private static void RejoinThroughOtherRelay(
        DirectGateway gateway,
        ScriptedRelay main,
        ScriptedTcpRelay region,
        Action<bool, string> Check
    )
    {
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
            Decision(main.Read(RelayIpcType.JoinAnswer, m => m.Correlation == 0x21972)) == "accept",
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

    private static void SteamRejoinThroughOtherRelay(
        DirectGateway gateway,
        ScriptedRelay main,
        ScriptedTcpRelay region,
        Action<bool, string> Check
    )
    {
        const ulong client = 76561199500012198;
        uint correlation = 0x31970;
        object Join(ulong session, bool? login, int waitedMs) =>
            login is { } known
                ? new
                {
                    clientId = client,
                    session,
                    service = "Steam",
                    remote = $"steam:{client}",
                    login = known,
                    waitedMs,
                }
                : new
                {
                    clientId = client,
                    session,
                    service = "Steam",
                    remote = $"steam:{client}",
                };
        string AskRegion(ulong session, bool? login, int waitedMs = 0)
        {
            uint asked = ++correlation;
            region.Send(RelayIpcType.JoinRequest, asked, Join(session, login, waitedMs));
            return Decision(region.Read(RelayIpcType.JoinAnswer, m => m.Correlation == asked));
        }
        string AskMain(ulong session, bool? login, int waitedMs = 0)
        {
            uint asked = ++correlation;
            main.Send(RelayIpcType.JoinRequest, asked, Join(session, login, waitedMs));
            return Decision(main.Read(RelayIpcType.JoinAnswer, m => m.Correlation == asked));
        }
        // The sessions here never log in, and without a login the Gateway ends one after this grace.
        (TimeSpan grace, TimeSpan age) = (
            DirectGateway.SteamLoginGrace,
            DirectGateway.RelayChangeAge
        );
        DirectGateway.SteamLoginGrace = TimeSpan.FromMinutes(5);
        try
        {
            Check(AskRegion(1, false) == "accept", "the player joined through the region relay");
            Check(
                AskRegion(2, true) == "reject",
                "a second join through the same relay is refused"
            );
            Check(
                AskMain(3, null) == "reject",
                "so is one through a relay that doesn't tell of the login"
            );
            Check(AskMain(4, true) == "hold", "a login right after the first one waits");
            Check(
                gateway.SessionForSelfTest(client) is { DisconnectReason: null },
                "and the session of the first one stays"
            );
            DirectGateway.RelayChangeAge = TimeSpan.Zero;
            Check(
                AskMain(4, false) == "reject",
                "a join that waited long enough for its login is refused"
            );
            DirectGateway.RelayChangeAge = TimeSpan.FromMilliseconds(50);
            Thread.Sleep(100);
            Check(AskMain(5, false) == "hold", "a join through the main relay waits for its login");
            Check(
                gateway.SessionForSelfTest(client) is { DisconnectReason: null },
                "and ends nothing without it"
            );
            Check(AskMain(5, true, 1000) == "hold", "with the login it waits one more round");
            region.Read(
                RelayIpcType.Disconnect,
                m => m.Json.GetProperty("session").GetUInt64() == 1
            );
            Check(
                gateway.SessionForSelfTest(client) == null,
                "in which the region relay's session ends"
            );
            Check(AskMain(5, true, 2000) == "accept", "and is then accepted");
            Check(
                gateway.SessionForSelfTest(client) is { DisconnectReason: null },
                "the player has one live session, the new one"
            );
        }
        finally
        {
            DirectGateway.SteamLoginGrace = grace;
            DirectGateway.RelayChangeAge = age;
        }
    }
}
