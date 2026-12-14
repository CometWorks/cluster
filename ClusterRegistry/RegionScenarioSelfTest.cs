using System.Diagnostics;
using System.Net;
using System.Text.Json;
using LiteNetLib;
using static ClusterRegistry.DirectGateway;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2195 scripted scenario: a real Gateway with a main gateway-rs and an "eu" region gateway-rs, clients joining
    /// through each, and the Gateway's own region pass and load planner run on a simulated clock over partition
    /// reports of four nodes (two per region). Timers in seconds: D 6 s, M 30 s. Checks that players joining
    /// through the region relay pull their partition there, that a visitor does not pull a base away while its owner
    /// plays on it, that an overloaded host still sheds, and what GET /admin/v1/regions shows.
    /// </summary>
    private static void TestRegionScenario()
    {
        string? binary = Environment.GetEnvironmentVariable("GATEWAY_RS_BIN");
        if (string.IsNullOrEmpty(binary))
        {
            Console.WriteLine(
                "self-test section region-scenario: SKIPPED (GATEWAY_RS_BIN is not set)"
            );
            return;
        }
        Assert(File.Exists(binary));
        int mainPort = FreeUdpPort(),
            regionPort = FreeUdpPort(),
            controlPort = FreeTcpPort(),
            registryIpcPort = FreeTcpPort();
        RegionFakeNode node = new(TimeSpan.Zero, _ => false);
        string relayDirectory = Directory.CreateTempSubdirectory("relay-rs-selftest-").FullName;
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
            JoinToken: RegionToken,
            ExternalRelay: true,
            RelaySocket: Path.Combine(relayDirectory, "gateway-relay.sock"),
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
            ]
        );
        using var gateway = new DirectGateway(options);
        gateway.TestNodeRegions = new()
        {
            ["home-0"] = GatewayOptions.HomeRegion,
            ["home-1"] = GatewayOptions.HomeRegion,
            ["eu-0"] = "eu",
            ["eu-1"] = "eu",
        };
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
            Name = "Gateway-RegionScenario-Self-Test",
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

        // 101 owns the base and plays from home; 201 and 202 play together from eu; 203 visits from eu.
        const ulong Owner = 101,
            EuA = 201,
            EuB = 202,
            Visitor = 203;
        using TestClient owner = new(Owner, mainPort);
        using TestClient euA = new(EuA, regionPort);
        using TestClient euB = new(EuB, regionPort);
        using TestClient visitor = new(Visitor, regionPort);
        TestClient[] clients = [owner, euA, euB, visitor];
        RegionPumpUntil(
            () =>
                clients.All(c => c.Peer?.ConnectionState == ConnectionState.Connected)
                && gateway.IngressRegionOf(Owner) == GatewayOptions.HomeRegion
                && new[] { EuA, EuB, Visitor }.All(id => gateway.IngressRegionOf(id) == "eu"),
            [node],
            [.. clients.Select(c => c.Manager)],
            20
        );
        RegionCheck(true, "region-scenario: 101 joined through the main relay, 201-203 through eu");

        CostModel model = CostModel.Deployed() with
        {
            RegionConfirmSeconds = 6,
            RegionMinDwellSeconds = 30,
        };
        string[] names = ["home-0", "home-1", "eu-0", "eu-1"];
        (PartitionReport Report, string Node)[] Cluster(
            params (string Node, PartitionInfo Part)[] placed
        ) =>
            [
                .. names.Select(
                    (name, i) =>
                        (
                            new PartitionReport(
                                3000,
                                1000,
                                [
                                    RegionPart(9000 + (ulong)i, 1e6 * (i + 1), 100_000),
                                    .. placed.Where(p => p.Node == name).Select(p => p.Part),
                                ],
                                0,
                                50,
                                SimLoadSupported: true
                            ),
                            name
                        )
                ),
            ];
        ulong[][] ownedBy101 =
        [
            [Owner, 5000],
        ];
        PartitionInfo Base(params ulong[] players) =>
            RegionPart(2, 6e6, 100_000, players, ownedBy101);
        // Unit 1: the eu pair, spawned on a home node. Unit 2: 101's base, 101 and the visitor on it.
        (PartitionReport Report, string Node)[] cluster = Cluster(
            ("home-0", RegionPart(1, 0, 100_000, [EuA, EuB])),
            ("home-1", Base(Owner, Visitor))
        );
        DateTime start = DateTime.UtcNow;
        List<(double At, RegionPlan Plan)> moves = [];
        void Run(double from, double to, Func<double, PartitionInfo>? baseAt = null)
        {
            for (double t = from; t < to; t++)
            {
                if (baseAt != null)
                {
                    string at = NodeHolding(cluster, 2);
                    cluster =
                    [
                        .. cluster.Select(n =>
                            n.Node != at
                                ? n
                                : (
                                    n.Report with
                                    {
                                        Partitions =
                                        [
                                            .. n.Report.Partitions.Where(p => p.Id != 2),
                                            baseAt(t),
                                        ],
                                    },
                                    n.Node
                                )
                        ),
                    ];
                }
                gateway.RegionPassForTest(
                    cluster,
                    model,
                    start.AddSeconds(t),
                    out RegionPlan[] plans
                );
                foreach (RegionPlan plan in plans)
                {
                    moves.Add((t, plan));
                    cluster = Land(cluster, plan.Plan);
                }
            }
        }
        string Moves() =>
            string.Join(
                ", ",
                moves.Select(m =>
                    $"t={m.At} [{string.Join(" ", m.Plan.Plan.Members.Select(x => x.Id))}] {m.Plan.Plan.Source}->{m.Plan.Plan.Target}"
                )
            );

        Run(0, 60);
        RegionCheck(
            moves.Count == 1
                && moves[0].At == 6
                && moves[0].Plan.Plan.Members.Any(m => m.Id == 1)
                && NodeHolding(cluster, 1).StartsWith("eu"),
            $"region-scenario: the eu pair pulls its partition to an eu node after D = 6 s ({Moves()})"
        );
        RegionCheck(
            NodeHolding(cluster, 2) == "home-1",
            $"region-scenario: the eu visitor does not pull 101's base away while 101 plays on it (60 s, base on {NodeHolding(cluster, 2)})"
        );

        // GET /admin/v1/regions on the Gateway's control port, as Quasar reads it (SE-2198).
        using var http = new HttpClient();
        using JsonDocument regions = JsonDocument.Parse(
            http.GetStringAsync($"http://127.0.0.1:{controlPort}/admin/v1/regions")
                .GetAwaiter()
                .GetResult()
        );
        JsonElement data = regions.RootElement.GetProperty("data");
        JsonElement Region(string name) =>
            data.GetProperty("regions")
                .EnumerateArray()
                .Single(r => r.GetProperty("name").GetString() == name);
        JsonElement eu = Region("eu"),
            home = Region(GatewayOptions.HomeRegion);
        RegionCheck(
            data.GetProperty("homeRegion").GetString() == GatewayOptions.HomeRegion
                && eu.GetProperty("playersOnline").GetInt32() == 3
                && home.GetProperty("playersOnline").GetInt32() == 1
                && eu.GetProperty("crossRegionPlayers").GetInt32() == 1
                && home.GetProperty("crossRegionPlayers").GetInt32() == 0
                && eu.GetProperty("regionMovesPerHour").GetInt32() == 1
                && eu.GetProperty("relay").GetProperty("ipc").GetString() == "up"
                && data.GetProperty("regionMoves").GetInt64() == 1
                && data.GetProperty("links")[0].GetProperty("state").GetString() == "up",
            $"region-scenario: /admin/v1/regions: eu 3 online, 1 cross-region, 1 move/h, relay up; home 1 online ({data.GetRawText()[..Math.Min(400, data.GetRawText().Length)]})"
        );

        // 101 logs off: the visitor alone gets the empty base after D (§6.2: one visitor beats an absent owner), and
        // the base returns home once the visitor leaves too, not before M.
        int before = moves.Count;
        Run(60, 200, t => t < 120 ? Base(Visitor) : Base());
        var baseMoves = moves
            .Skip(before)
            .Where(m => m.Plan.Plan.Members.Any(x => x.Id == 2))
            .ToArray();
        RegionCheck(
            baseMoves.Length == 2
                && baseMoves[0].At == 66
                && baseMoves[0].Plan.To == "eu"
                && baseMoves[1].Plan.To == GatewayOptions.HomeRegion
                && baseMoves[1].At >= baseMoves[0].At + 30,
            $"region-scenario: owner gone, the visitor gets the base after D, it returns home after M ({Moves()})"
        );

        // An overloaded home host still sheds: home-0 at 1.2M with four of 101's empty units, home-1 at 600k. The
        // load tier moves one to eu although every unit wants home.
        PartitionInfo Heavy(ulong id, double x) => RegionPart(id, x, 300_000, null, ownedBy101);
        (PartitionReport Report, string Node)[] overloaded =
        [
            (
                new PartitionReport(
                    3000,
                    1000,
                    [Heavy(11, 0), Heavy(12, 20_000), Heavy(13, 40_000), Heavy(14, 60_000)],
                    0,
                    50,
                    SimLoadSupported: true
                ),
                "home-0"
            ),
            (
                new PartitionReport(
                    3000,
                    1000,
                    [Heavy(15, 1e6), Heavy(16, 1e6 + 20_000)],
                    0,
                    50,
                    SimLoadSupported: true
                ),
                "home-1"
            ),
            (new PartitionReport(3000, 1000, [], 0, 50, SimLoadSupported: true), "eu-0"),
            (new PartitionReport(3000, 1000, [], 0, 50, SimLoadSupported: true), "eu-1"),
        ];
        RegionInputs? inputs = gateway.RegionPassForTest(
            overloaded,
            model,
            start.AddSeconds(300),
            out RegionPlan[] none
        );
        RebalancePlan[] shed = ChooseRebalancePlans(
            overloaded,
            model,
            [],
            _ => false,
            regions: inputs
        );
        RegionCheck(
            inputs != null && none.Length == 0 && shed.Any(p => p.Target.StartsWith("eu")),
            $"region-scenario: an overloaded home host still sheds to eu ({string.Join(", ", shed.Select(p => $"{p.Source}->{p.Target}"))})"
        );

        // A heavy fleet takes an empty node. A change of pilot reverses the preference, but
        // the heavy cooldown lasts longer than the region dwell and counts every switch.
        ulong[] bots = [.. Enumerable.Range(1, 35).Select(i => Bot + (ulong)i)];
        var fleet = RegionPart(31, 0, 100_000, [EuA, .. bots]);
        cluster = [HeavyNode("home-0", fleet), HeavyNode("eu-0")];
        Run(400, 407);
        RegionCheck(NodeHolding(cluster, 31) == "eu-0", "the heavy fleet gets an empty eu node");
        // A second, larger heavy unit would normally send the smaller fleet straight back.
        var collision = new[]
        {
            HeavyNode("home-0"),
            HeavyNode("eu-0", fleet, HeavyAt(32, 1e5, 100_000, clients: 40)),
        };
        var heavy = HeavyMembers(collision, model, [], new HashSet<ulong>());
        ulong Split(Func<ulong, bool>? cooling) =>
            ChooseRebalancePlans(
                    collision,
                    model,
                    [],
                    _ => false,
                    heavy: heavy,
                    heavyCooling: cooling
                )
                .Single(p => p.Kind == RebalanceKind.HeavySplit)
                .Members.Single()
                .Id;
        RegionCheck(
            Split(null) == 31
                && Split(id => gateway.HeavyCooling(id, start.AddSeconds(407), model)) == 32,
            "heavy split leaves the newly arrived fleet in place"
        );

        // With 25 clients the fleet stays heavy by hysteresis. Its cooldown still uses the original 36.
        cluster =
        [
            HeavyNode("home-0"),
            HeavyNode("eu-0", fleet with { Clients = [Owner, .. bots.Take(24)] }),
        ];
        double release = 406 + 36 * model.HeavyCooldownSecondsPerClient;
        Run(407, 415);
        Run(release - 1, release);
        RegionCheck(
            NodeHolding(cluster, 31) == "eu-0",
            "all 36 clients count toward the heavy cooldown"
        );
        Run(release, release + 1);
        RegionCheck(
            NodeHolding(cluster, 31) == "home-0",
            "the fleet can return when the cooldown ends"
        );

        gateway.Stop();
        gatewayThread.Join(2000);
        node.Dispose();
        Directory.Delete(relayDirectory, true);
    }
}
