using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;

namespace ClusterRegistry;

/// <summary>
/// SE-2417: a cut within the quiet after a link-loss window's return continues that window, which can run out early or
/// at once. The region relay's own hold may have ended before the return or never started, so on its own clock it would
/// hold its players for a fresh <c>holdSeconds</c> on nodes the window has declared Dead. The Gateway tells a connected
/// relay how a cut would end its hold (<see cref="RelayIpcType.LinkLossWindow"/>), and its own hold of the relay's
/// sessions ends by the window's end too. The Registry is stood in for by
/// <see cref="DirectGateway.LinkLossContinuationForTest"/>.
/// </summary>
internal static partial class SelfTest
{
    private static void TestRegionLinkContinuation()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("region-link-continuation: " + what);
            Console.WriteLine("region-link-continuation: " + what);
        }
        const int holdSeconds = 20;
        string directory = Directory.CreateTempSubdirectory("link-continuation-selftest-").FullName;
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
        // The window the next cut would continue: a loss within 60 s continues it, and it has already run out (the
        // ticket's trace: the relay's own hold ended before the return, and the second cut finds the window over).
        var continuation = new StrongBox<(DateTimeOffset Before, DateTimeOffset Ends)?>(
            (
                DateTimeOffset.UtcNow + TimeSpan.FromSeconds(60),
                DateTimeOffset.UtcNow - TimeSpan.FromSeconds(1)
            )
        );
        DirectGateway.LinkLossContinuationForTest = id =>
            id == RegionRelayId ? continuation.Value : null;
        using var gateway = new DirectGateway(options);
        var gatewayThread = new Thread(() =>
        {
            try
            {
                gateway.Run();
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("region-link-continuation gateway failed: " + e);
            }
        })
        {
            IsBackground = true,
            Name = "Gateway-Link-Continuation-Self-Test",
        };
        gatewayThread.Start();
        try
        {
            using var main = new ScriptedRelay(path);
            main.Read(RelayIpcType.Config);
            ScriptedTcpRelay region = new(ipcPort, RegionRelayId, "us", RegionToken);
            region.Read(RelayIpcType.Config);
            RelayIpcMessage told = region.Read(RelayIpcType.LinkLossWindow);
            double continueSeconds = told.Json.GetProperty("continueSeconds").GetDouble();
            Check(
                told.Json.GetProperty("holdLeftSeconds").GetDouble() == 0
                    && continueSeconds is > 55 and <= 60,
                $"the relay is told on connect that a cut within {continueSeconds:F1} s ends its hold at once"
            );

            ulong Join(ulong client, ulong session)
            {
                region.Send(
                    RelayIpcType.JoinRequest,
                    (uint)session,
                    new
                    {
                        clientId = client,
                        session,
                        service = "DirectTransport",
                        name = "region-" + session,
                        remote = "127.0.0.1:" + session,
                    }
                );
                Check(
                    region
                        .Read(RelayIpcType.JoinAnswer, m => m.Correlation == (uint)session)
                        .Json.GetProperty("decision")
                        .GetString() == "accept",
                    $"player {session} joined through the region relay"
                );
                return client;
            }

            // The cut continues the window: the Gateway's hold of the relay's sessions ends at once, not after its own
            // 20 s. Before SE-2417 it held them for the whole hold, as the relay held its players.
            ulong first = Join(76561199500024171, 1);
            region.Dispose();
            var cut = Stopwatch.StartNew();
            while (gateway.SessionForSelfTest(first) != null && cut.Elapsed.TotalSeconds < 5)
                Thread.Sleep(50);
            Check(
                gateway.SessionForSelfTest(first) == null,
                $"a cut that continues a run-out window ends the held session after {cut.ElapsedMilliseconds} ms, "
                    + $"not after the {holdSeconds} s hold"
            );

            // A cut that opens a fresh window: the hold is the relay's own.
            continuation.Value = null;
            region = new ScriptedTcpRelay(ipcPort, RegionRelayId, "us", RegionToken);
            region.Read(RelayIpcType.Config);
            ulong second = Join(76561199500024172, 2);
            region.Dispose();
            Thread.Sleep(TimeSpan.FromSeconds(3));
            Check(
                gateway.SessionForSelfTest(second) is { DisconnectReason: null },
                "a cut that opens a fresh window keeps the session for the relay's own hold (3 s in)"
            );
        }
        finally
        {
            DirectGateway.LinkLossContinuationForTest = null;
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
