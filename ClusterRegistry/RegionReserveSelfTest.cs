using System.Diagnostics;
using System.Net;
using LiteNetLib;
using static ClusterRegistry.DirectGateway;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    private static void ReserveCheck(bool ok, string what)
    {
        Console.WriteLine($"region-reserve: {(ok ? "PASS" : "FAIL")} {what}");
        Assert(ok);
    }

    /// <summary>SE-2196 §12.1: free(r) = C - N - sum over q != r of max(0, R_q - n_q), on the admission book.</summary>
    private static void TestRegionReserveMath()
    {
        const ulong Admin = 7,
            ReservedId = 8,
            Player = 9;
        var book = new AdmissionBook(
            new AdmissionSettings(MemberLimit: 10, Administrators: [Admin], Reserved: [ReservedId])
        );
        Dictionary<string, int> reserve = new() { ["eu"] = 3, ["us"] = 2 };
        int Held(string? region, int home, int eu, int us) =>
            AdmissionBook.ReservedForOthers(
                region,
                reserve,
                new Dictionary<string, int>
                {
                    ["home"] = home,
                    ["eu"] = eu,
                    ["us"] = us,
                }
            );
        JoinResult? Join(ulong id, string? region, int home, int eu, int us) =>
            book.Reject(
                id,
                id,
                home + eu + us,
                false,
                false,
                reservedForOthers: Held(region, home, eu, us)
            );
        ReserveCheck(
            Held("home", 5, 0, 0) == 5
                && Join(Player, "home", 5, 0, 0) == JoinResult.ServerFull
                && Join(Player, "home", 4, 0, 0) == null,
            "reserve honored: with eu 3 and us 2 held, home fills 5 of 10 and the sixth is refused"
        );
        ReserveCheck(
            Held("eu", 5, 0, 0) == 2 && Join(Player, "eu", 5, 0, 0) == null,
            "a region's own reserve never holds a slot against its own players"
        );
        ReserveCheck(
            Held("home", 5, 3, 1) == 1
                && Join(Player, "home", 5, 3, 1) == JoinResult.ServerFull
                && Join(Player, "us", 5, 3, 1) == null
                && Join(Player, "home", 4, 3, 2) == null
                && Join(Player, "home", 5, 3, 2) == JoinResult.ServerFull,
            "a used reserve holds nothing more: with eu 3/3 and us 2/2 online, home takes the last slot, then the plain cap holds"
        );
        ReserveCheck(
            Join(Player, "eu", 7, 0, 2) == null
                && Join(Player, "eu", 7, 1, 2) == JoinResult.ServerFull
                && book.ReserveRefuses(9, 0) == false,
            "no slot lost when a region is empty: eu's reserve is eu's, and at 9 of 10 the last one is open; at 10 the plain cap refuses"
        );
        ReserveCheck(
            Join(Admin, "home", 9, 0, 0) == null && Join(ReservedId, "home", 9, 0, 0) == null,
            "admins and reserved ids bypass the reserve as they bypass the cap"
        );
        ReserveCheck(
            Held(null, 3, 3, 0) == 2 && Join(Player, null, 5, 3, 0) == JoinResult.ServerFull,
            "a bot has no region: every unused reserve holds against it"
        );
        ReserveCheck(
            new AdmissionBook(new AdmissionSettings(MemberLimit: 0)).Reject(
                Player,
                Player,
                100,
                false,
                false,
                reservedForOthers: 50
            ) == null,
            "memberLimit 0 (no cap): no reserve either"
        );
        string file = Path.GetTempFileName();
        File.WriteAllText(
            file,
            """
            {"regions": {"eu": {"reserve": 3, "displayName": "Europe"}, "home": {}},
             "regionNotice": {"enabled": false, "delaySeconds": 5, "awayText": "Away in {region}"},
             "regionLink": {"rttMs": 240},
             "relays": []}
            """
        );
        RegionPolicy policy = RegionPolicy.Load(file);
        File.Delete(file);
        ReserveCheck(
            policy.Reserve.GetValueOrDefault("eu") == 3
                && policy.Reserve.GetValueOrDefault("home") == 0
                && policy.DisplayName("eu") == "Europe"
                && policy.DisplayName("us") == "US"
                && !policy.Notice.Enabled
                && policy.Notice.DelaySeconds == 5
                && policy.Notice.RepeatSeconds == 600
                && policy.Notice.AwayText == "Away in {region}"
                && policy.Notice.BackText == new RegionNoticeOptions().BackText
                && policy.RegionLinkRttMs == 240
                && RegionPolicy.Default.RegionLinkRttMs == null,
            "the region-relays file's regions, regionNotice and regionLink keys, with their defaults"
        );
    }

    /// <summary>
    /// SE-2196 scripted scenario: a real Gateway with a main and an "eu" gateway-rs, Direct Transport clients through
    /// each, cap 4 with 2 slots reserved for eu. Then the cross-region notice on the same sessions, with the Gateway's
    /// own notice pass on a simulated clock (delay 3 s, repeat 20 s).
    /// </summary>
    private static void TestRegionReserveScenario()
    {
        string? binary = Environment.GetEnvironmentVariable("GATEWAY_RS_BIN");
        if (string.IsNullOrEmpty(binary))
        {
            Console.WriteLine(
                "self-test section region-reserve-scenario: SKIPPED (GATEWAY_RS_BIN is not set)"
            );
            return;
        }
        Assert(File.Exists(binary));
        int mainPort = FreeUdpPort(),
            regionPort = FreeUdpPort(),
            controlPort = FreeTcpPort(),
            registryIpcPort = FreeTcpPort();
        RegionFakeNode node = new(TimeSpan.Zero, _ => false);
        string directory = Directory.CreateTempSubdirectory("relay-reserve-selftest-").FullName;
        string admission = Path.Combine(directory, "admission.json");
        File.WriteAllText(admission, """{"memberLimit": 4}""");
        RegionNoticeOptions notice = new(DelaySeconds: 3, RepeatSeconds: 20);
        var policy = new RegionPolicy(
            new Dictionary<string, int> { ["eu"] = 2 },
            new Dictionary<string, string> { [GatewayOptions.HomeRegion] = "Sirius" },
            notice,
            ReconnectGraceSeconds: 60
        );
        var options = new GatewayOptions(
            new(IPAddress.Loopback, mainPort),
            new(IPAddress.Loopback, node.Port),
            new(IPAddress.Loopback, controlPort),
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
            AdmissionConfig: admission,
            JoinToken: RegionToken,
            ExternalRelay: true,
            RelaySocket: Path.Combine(directory, "gateway-relay.sock"),
            RegionRelays:
            [
                new RegionRelayOptions(
                    RegionRelayId,
                    "eu",
                    new IPEndPoint(IPAddress.Loopback, registryIpcPort),
                    Steam: null,
                    Direct: new IPEndPoint(IPAddress.Loopback, regionPort),
                    ServerName: null,
                    HoldSeconds: 10,
                    DeadSeconds: 5
                ),
            ],
            RegionPolicy: policy
        );
        using var gateway = new DirectGateway(options);
        // The section's `using` disposes the gateway, and with it the stop event Run waits on, right after Stop has
        // signalled it; a Run still waking from that wait (a loaded host) throws ObjectDisposedException, and on a bare
        // thread that ended the process. Program runs Run on the main thread and disposes only after it returns.
        var gatewayThread = new Thread(() =>
        {
            try
            {
                gateway.Run();
            }
            catch (ObjectDisposedException) { }
        })
        {
            IsBackground = true,
            Name = "Gateway-RegionReserve-Self-Test",
        };
        gatewayThread.Start();
        using KillOnDispose mainRelay = new(StartGatewayRs(binary, options.RelaySocket!));
        var regionStart = new ProcessStartInfo(binary) { UseShellExecute = false };
        foreach (
            string argument in new[]
            {
                "--ipc",
                $"tcp://127.0.0.1:{registryIpcPort}",
                "--gateway-id",
                RegionRelayId,
                "--region",
                "eu",
                "--workers",
                "2",
            }
        )
            regionStart.ArgumentList.Add(argument);
        regionStart.Environment["CLUSTER_RELAY_TOKEN"] = RegionToken;
        using KillOnDispose regionRelay = new(
            Process.Start(regionStart)
                ?? throw new InvalidOperationException("region gateway-rs did not start")
        );
        using var http = new HttpClient();
        // The Gateway opens its control listener after the relay socket the relays waited for, so a refused
        // connection here only means "not yet".
        bool RelaysConnected()
        {
            try
            {
                return http.GetStringAsync($"http://127.0.0.1:{controlPort}/transport/status")
                    .GetAwaiter()
                    .GetResult()
                    .Contains("\"connected\":true");
            }
            catch (HttpRequestException)
            {
                return false;
            }
        }
        RegionPumpUntil(RelaysConnected, [node], [], 20);

        Dictionary<ulong, TestClient> clients = [];
        // Joins and waits until the Gateway accepted or refused it; true when it plays.
        bool Join(ulong id, bool eu)
        {
            var client = new TestClient(id, eu ? regionPort : mainPort);
            clients[id] = client;
            RegionPumpUntil(
                () =>
                    client.Peer?.ConnectionState
                        is ConnectionState.Connected
                            or ConnectionState.Disconnected,
                [node],
                [.. clients.Values.Select(c => c.Manager)],
                15
            );
            bool admitted =
                client.Peer?.ConnectionState == ConnectionState.Connected
                && gateway.IngressRegionOf(id) == (eu ? "eu" : GatewayOptions.HomeRegion);
            if (!admitted)
            {
                client.Dispose();
                clients.Remove(id);
            }
            return admitted;
        }
        void Leave(ulong id)
        {
            clients[id].Dispose();
            clients.Remove(id);
            RegionPumpUntil(
                () => gateway.IngressRegionOf(id) == null,
                [node],
                [.. clients.Values.Select(c => c.Manager)],
                15
            );
        }

        ReserveCheck(
            Join(101, false) && Join(102, false) && !Join(103, false),
            "region-reserve-scenario: cap 4, eu reserve 2: home 101 and 102 join, home 103 is refused"
        );
        ReserveCheck(
            Join(201, true) && Join(202, true) && !Join(203, true),
            "region-reserve-scenario: eu 201 and 202 take their reserve; eu 203 meets the plain cap"
        );
        Leave(201);
        ReserveCheck(
            !Join(103, false) && Join(203, true),
            "region-reserve-scenario: eu 201 leaves: its slot stays eu's (home 103 refused, eu 203 joins)"
        );
        Leave(202);
        Leave(203);
        // 101 and 102 online, eu empty. 102 drops, 104 takes the freed slot (1 + 2 held < 4), and now home is full
        // again: a newcomer 105 is refused, but 102 coming back within the grace keeps its slot.
        Leave(102);
        ReserveCheck(
            Join(104, false) && !Join(105, false) && Join(102, false),
            "region-reserve-scenario: 102 reconnects within the grace and keeps its slot; newcomer 105 is refused there"
        );
        Leave(102);
        Leave(104);
        ReserveCheck(
            Join(201, true) && Join(202, true) && Join(106, false) && !Join(107, false),
            "region-reserve-scenario: with eu's reserve in use, home takes the last open slot, then the cap holds"
        );

        // §12.2 on the live sessions: 201 (eu) and 101 (home) online.
        gateway.TestNodeRegions = new() { ["home-0"] = GatewayOptions.HomeRegion, ["eu-0"] = "eu" };
        List<(double At, ulong Client, string Text)> lines = [];
        double now = 0;
        gateway.TestNoticeSink = (_, client, text) => lines.Add((now, client, text));
        CostModel model = CostModel.Deployed();
        DateTime start = new(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc);
        (PartitionReport Report, string Node)[] At(string euNode) =>
            [
                (
                    new PartitionReport(
                        3000,
                        1000,
                        [RegionPart(1, 0, 1000, euNode == "home-0" ? [101, 201] : [101])],
                        0,
                        50
                    ),
                    "home-0"
                ),
                (
                    new PartitionReport(
                        3000,
                        1000,
                        euNode == "eu-0" ? [RegionPart(2, 1e6, 1000, [201])] : [],
                        0,
                        50
                    ),
                    "eu-0"
                ),
            ];
        void Run(double until, Func<double, string> euNodeAt)
        {
            for (; now < until; now++)
                gateway.RegionNoticePassForTest(At(euNodeAt(now)), model, start.AddSeconds(now));
        }
        Run(2, _ => "home-0");
        ReserveCheck(lines.Count == 0, "region-notice: nothing before the delay (3 s)");
        Run(30, _ => "home-0");
        ReserveCheck(
            lines.Count == 1
                && lines[0] is { At: 3, Client: 201 }
                && lines[0].Text.Contains("hosted in Sirius"),
            $"region-notice: one away line for eu 201 at 3 s, none for home 101 ({string.Join(" | ", lines)})"
        );
        Run(60, _ => "eu-0");
        ReserveCheck(
            lines.Count == 2
                && lines[1] is { At: 33, Client: 201 }
                && lines[1].Text == notice.BackText,
            $"region-notice: one back line 3 s after the area is local again ({lines[^1]})"
        );
        // The partition bounces every 5 s for 40 s: one away line once the 20 s repeat has passed since the last.
        Run(100, t => ((int)(t - 60) / 5) % 2 == 0 ? "home-0" : "eu-0");
        double[] bounced = [.. lines.Skip(2).Select(l => l.At)];
        ReserveCheck(
            bounced.SequenceEqual([63.0, 68, 83, 88]) && gateway.RegionNoticeCounts.Held == 4,
            $"region-notice: a partition bouncing every 5 s for 40 s: lines at {string.Join(", ", bounced)} s, one per direction per 20 s, {gateway.RegionNoticeCounts.Held} held"
        );
        gateway.TestRegionPolicy = policy with { Notice = notice with { Enabled = false } };
        int before = lines.Count;
        Run(160, t => t < 130 ? "home-0" : "eu-0");
        ReserveCheck(lines.Count == before, "region-notice: enabled false sends nothing");

        foreach (TestClient client in clients.Values)
            client.Dispose();
        gateway.Stop();
        gatewayThread.Join(2000);
        node.Dispose();
        Directory.Delete(directory, true);
    }
}
