using System.Net;
using System.Text.Json;

namespace ClusterRegistry;

/// <summary>
/// SE-2273: the round trip of a region relay's link, as <c>links[].rttP50Ms</c> and <c>rttP99Ms</c> of
/// /admin/v1/regions report it: null without samples, the link's delay with them, waits behind bulk data included, and
/// null again when the link is down.
/// </summary>
internal static partial class SelfTest
{
    private static void TestRelayRoundTrip()
    {
        RoundTripWindowRules();
        RelayRejoin("relay-round-trip", steam: false, RoundTripOfDelayedLink);
        RoundTripBehindBulkData();
    }

    /// <summary>The window by itself, on a made-up clock.</summary>
    private static void RoundTripWindowRules()
    {
        var window = new RoundTripWindow();
        TimeSpan start = TimeSpan.FromHours(1);
        TimeSpan At(double seconds) => start + TimeSpan.FromSeconds(seconds);
        Assert(window.Percentiles(start) == null);
        window.Sent(1, At(0));
        window.Echoed(7, At(0.1)); // never sent
        Assert(window.Percentiles(At(0.1)) == null);
        for (int i = 1; i <= 100; i++)
        {
            window.Sent(i, At(i));
            window.Echoed(i, At(i + (i <= 98 ? 0.1 : 0.7)));
            window.Echoed(i, At(i + 0.9)); // a second echo counts for nothing
        }
        Assert(window.Percentiles(At(101)) is { P50: 100, P99: 700 });
        // Without new samples the old ones expire.
        Assert(window.Percentiles(At(101) + RoundTripWindow.Length) == null);
        window.Sent(200, At(400));
        window.Clear();
        window.Echoed(200, At(400.1));
        Assert(window.Percentiles(At(401)) == null);
    }

    private static void RoundTripOfDelayedLink(
        DirectGateway gateway,
        ScriptedRelay main,
        ScriptedTcpRelay region,
        Action<bool, string> check
    )
    {
        (double? P50, double? P99, string State) Link()
        {
            JsonElement link = JsonSerializer
                .SerializeToElement(gateway.RegionsStatus(), RelayIpcServer.JsonOptions)
                .GetProperty("links")[0];
            double? Ms(string name) =>
                link.GetProperty(name) is { ValueKind: JsonValueKind.Number } value
                    ? value.GetDouble()
                    : null;
            return (Ms("rttP50Ms"), Ms("rttP99Ms"), link.GetProperty("state").GetString()!);
        }
        void Echo(ScriptedTcpRelay relay, int delayMs)
        {
            long seq = relay.Read(RelayIpcType.Heartbeat).Json.GetProperty("seq").GetInt64();
            Thread.Sleep(delayMs);
            relay.Send(RelayIpcType.Heartbeat, 0, new { echo = seq });
        }
        // The echo is read on the Gateway's receive thread.
        void Settle() => Thread.Sleep(100);

        region.Read(RelayIpcType.Heartbeat); // unanswered, as by a relay that does not echo
        check(Link() is (null, null, "up"), "a link without samples reports null");

        for (int i = 0; i < 3; i++)
            Echo(region, 120);
        Settle();
        var link = Link();
        check(
            link is { P50: >= 120 and < 250, P99: >= 120, State: "up" },
            $"a link delayed by 120 ms reports p50 {link.P50} ms, p99 {link.P99} ms"
        );

        region.Dispose();
        for (int i = 0; i < 50 && Link().State != "hold"; i++)
            Thread.Sleep(100);
        link = Link();
        check(link is (null, null, "hold"), $"a link that is down ({link.State}) reports null");

        using var again = new ScriptedTcpRelay(region.Port, RegionRelayId, "us", RegionToken);
        again.Read(RelayIpcType.Config);
        check(
            Link() is (null, null, "up"),
            "a link that came back does not report the old connection's samples"
        );
        Echo(again, 0);
        Settle();
        link = Link();
        check(link.P99 < 120, $"and measures anew: p99 {link.P99} ms");
    }

    /// <summary>A link that takes 100 ms per bulk frame: the heartbeat behind them waits.</summary>
    private static void RoundTripBehindBulkData()
    {
        int port = FreeTcpPort();
        using var server = new RelayIpcServer(
            new IPEndPoint(IPAddress.Loopback, port),
            RegionRelayId,
            RegionToken,
            TimeSpan.FromSeconds(10)
        );
        server.Start();
        using var relay = new ScriptedTcpRelay(port, RegionRelayId, "us", RegionToken);
        relay.Read(RelayIpcType.Heartbeat);
        // Queued right after a heartbeat, 1.5 s of frames are still being read when the next one is sent.
        for (int i = 0; i < 15; i++)
            server.Send(RelayIpcType.ClientSend, 0, new byte[64 * 1024]);
        for (int i = 0; i < 15; i++)
        {
            relay.Read(RelayIpcType.ClientSend);
            Thread.Sleep(100);
        }
        long seq = relay.Read(RelayIpcType.Heartbeat).Json.GetProperty("seq").GetInt64();
        relay.Send(RelayIpcType.Heartbeat, 0, new { echo = seq });
        Thread.Sleep(100);
        double? waited = server.RoundTrip?.P99;
        Console.WriteLine($"relay-round-trip: a heartbeat behind bulk data took {waited} ms");
        Assert(waited is > 300 and < 2000);
    }
}
