using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using LiteNetLib;
using LiteNetLib.Utils;
using static ClusterRegistry.DirectGateway;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    private const string RegionRelayId = "eu1";
    private const string RegionToken = "selftest-join-token";

    /// <summary>
    /// SE-2194 (Plan/MultiRegion.md §3-§5): a main gateway-rs on the Unix socket and a region gateway-rs on
    /// TCP, both real binaries. Node 0 stands on the main host and node 1 on the region host, so the
    /// region relay's IPC and its link to node 0, and the main relay's link to node 1, cross the 220 ms
    /// region link (110 ms each way, added by a TCP proxy and by the fake nodes). A client joins through
    /// each relay, lands on both nodes over its own relay's links, and survives handovers; the region
    /// relay keeps forwarding through a short IPC loss and ends its clients after a long one.
    /// </summary>
    private static void TestMultiRegionExternal() => RunMultiRegionExternal(false);

    private static void RunMultiRegionExternal(bool loadedDetach)
    {
        string section = loadedDetach ? "multi-region-detach" : "multi-region-external";
        string? binary = Environment.GetEnvironmentVariable("GATEWAY_RS_BIN");
        if (string.IsNullOrEmpty(binary))
        {
            Console.WriteLine($"self-test section {section}: SKIPPED (GATEWAY_RS_BIN is not set)");
            return;
        }
        Assert(File.Exists(binary));
        TimeSpan oneWay = TimeSpan.FromMilliseconds(110);
        const double HoldSeconds = 4,
            DeadSeconds = 3;

        int mainPort = FreeUdpPort(),
            regionPort = FreeUdpPort();
        var nodes = new RegionFakeNode[2];
        // Node 0 is on the main host, node 1 on the region host: the link between a relay and the
        // node on the other host crosses the region link.
        for (int i = 0; i < nodes.Length; i++)
        {
            int index = i;
            nodes[i] = new RegionFakeNode(
                oneWay,
                relay => index == 0 ? relay == RegionRelayId : relay == ""
            );
        }
        int controlPort = FreeTcpPort(),
            registryIpcPort = FreeTcpPort();
        using var ipcProxy = new DelayTcpProxy(
            new IPEndPoint(IPAddress.Loopback, registryIpcPort),
            oneWay
        );
        string relayDirectory = Directory.CreateTempSubdirectory("relay-mr-selftest-").FullName;
        var options = new GatewayOptions(
            new(IPAddress.Loopback, mainPort),
            new(IPAddress.Loopback, nodes[0].Port),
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
                    HoldSeconds: HoldSeconds,
                    DeadSeconds: DeadSeconds
                ),
            ]
        );
        using var gateway = new DirectGateway(options);
        Exception? gatewayFailure = null;
        var gatewayThread = new Thread(() =>
        {
            try
            {
                gateway.Run();
            }
            catch (Exception e)
            {
                gatewayFailure = e;
            }
        })
        {
            IsBackground = true,
            Name = "Gateway-MultiRegion-Self-Test",
        };
        gatewayThread.Start();
        using KillOnDispose mainRelay = new(StartGatewayRs(binary, options.RelaySocket!));
        var regionStart = new ProcessStartInfo(binary) { UseShellExecute = false };
        foreach (
            string argument in new[]
            {
                "--ipc",
                $"tcp://127.0.0.1:{ipcProxy.Port}",
                "--gateway-id",
                RegionRelayId,
                "--region",
                "eu",
                "--ipc-dead-seconds",
                DeadSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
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
        JsonElement Status()
        {
            using JsonDocument document = JsonDocument.Parse(
                http.GetStringAsync($"http://127.0.0.1:{controlPort}/transport/status")
                    .GetAwaiter()
                    .GetResult()
            );
            return document.RootElement.Clone();
        }
        JsonElement RegionStatus() => Status().GetProperty("regionRelays")[0];
        JsonElement? SessionOf(ulong client) =>
            Status()
                .GetProperty("sessions")
                .EnumerateArray()
                .Where(x => x.GetProperty("client").GetUInt64() == client)
                .Select(x => (JsonElement?)x)
                .SingleOrDefault();

        using TestClient home = new(101, mainPort);
        using TestClient visitor = new(202, regionPort);
        NetManager[] clients = [home.Manager, visitor.Manager];
        void Pump(Func<bool> condition, double seconds = 15) =>
            RegionPumpUntil(condition, nodes, clients, seconds);
        var results = new List<string>();
        void Pass(string what) => results.Add("PASS " + what);

        Stopwatch joined = Stopwatch.StartNew();
        Pump(() =>
            home.Peer?.ConnectionState == ConnectionState.Connected
            && visitor.Peer?.ConnectionState == ConnectionState.Connected
            && nodes[0].Attached(101) == ""
            && nodes[0].Attached(202) == RegionRelayId
        );
        Pass(
            $"join through each relay: home via main, visitor via {RegionRelayId}, both on node 0 ({joined.ElapsedMilliseconds} ms)"
        );
        Assert(RegionStatus().GetProperty("connected").GetBoolean());
        JsonElement visitorSession = SessionOf(202)!.Value;
        JsonElement homeSession = SessionOf(101)!.Value;
        Assert(
            visitorSession.GetProperty("ingressRegion").GetString() == "eu"
                && visitorSession.GetProperty("relay").GetString() == RegionRelayId
                && homeSession.GetProperty("ingressRegion").GetString() == GatewayOptions.HomeRegion
                && homeSession.GetProperty("relay").GetString() == ""
                && Status().GetProperty("region").GetString() == GatewayOptions.HomeRegion
        );
        Pass("status: ingressRegion eu/home and relay per session");

        byte next = 10;
        // A round trip for one client over the node it is on, through its own relay's link.
        void RoundTrip(TestClient client, ulong id, string relayId, int node)
        {
            byte up = next++,
                down = next++;
            client.Send(up);
            Pump(() => nodes[node].Relayed(id, up) is { } from && from == relayId);
            for (int other = 0; other < nodes.Length; other++)
                Assert(other == node || nodes[other].Relayed(id, up) == null);
            nodes[node].Reply(relayId, id, down);
            Pump(() => client.Received.Contains(down));
        }
        RoundTrip(home, 101, "", 0);
        RoundTrip(visitor, 202, RegionRelayId, 0);
        Pass("data both ways for both clients on node 0");

        void Finish()
        {
            Assert(gatewayFailure == null);
            foreach (string line in results)
                Console.WriteLine(section + ": " + line);
            gateway.Stop();
            gatewayThread.Join(2000);
            foreach (RegionFakeNode node in nodes)
                node.Dispose();
            Directory.Delete(relayDirectory, true);
        }

        if (loadedDetach)
        {
            // SE-2947: the source sends DetachAck after the data already queued on this ordered channel.
            TimeSpan timeout = TimeSpan.FromSeconds(2);
            TimeSpan? previous = DirectGateway.SwitchTimeoutOverride,
                previousDetach = DirectGateway.DetachTimeout;
            try
            {
                DirectGateway.SwitchTimeoutOverride = timeout;
                DirectGateway.DetachTimeout = null;
                nodes[0].QueueWindow(RegionRelayId, 202);
                Stopwatch elapsed = Stopwatch.StartNew();
                Task<HttpResponseMessage> move = http.PostAsync(
                    $"http://127.0.0.1:{controlPort}/switch?client=202&backend=127.0.0.1:{nodes[1].Port}",
                    null
                );
                Pump(() => move.IsCompleted);
                using HttpResponseMessage answer = move.GetAwaiter().GetResult();
                answer.EnsureSuccessStatusCode();
                Assert(elapsed.Elapsed > timeout);
                Assert(nodes[0].Attached(202) == null && nodes[1].Attached(202) == RegionRelayId);
                Pass($"regional detach drained the source in {elapsed.ElapsedMilliseconds} ms");
                RoundTrip(visitor, 202, RegionRelayId, 1);

                // SE-3133: a silent source acks late. Its own limit decides, not the one of the other steps.
                (bool Moved, string Answer) LateAck(ulong id, int from, double ackSeconds)
                {
                    nodes[from].HoldDetachAck = TimeSpan.FromSeconds(ackSeconds);
                    Task<HttpResponseMessage> late = http.PostAsync(
                        $"http://127.0.0.1:{controlPort}/switch?client={id}&backend=127.0.0.1:{nodes[1 - from].Port}",
                        null
                    );
                    Pump(() => late.IsCompleted);
                    nodes[from].HoldDetachAck = TimeSpan.Zero;
                    using HttpResponseMessage reply = late.GetAwaiter().GetResult();
                    return (
                        reply.IsSuccessStatusCode,
                        reply.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                    );
                }
                DirectGateway.DetachTimeout = TimeSpan.FromSeconds(5);
                (bool moved, string text) = LateAck(202, from: 1, ackSeconds: 3);
                Assert(moved && nodes[0].Attached(202) == RegionRelayId);
                RoundTrip(visitor, 202, RegionRelayId, 0);
                Pass("a detach ack within its own limit completes the switch");
                (moved, text) = LateAck(101, from: 0, ackSeconds: 8);
                Assert(!moved && text.Contains("Timed out detaching", StringComparison.Ordinal));
                Assert(nodes[1].Attached(101) == null);
                Pass("a detach ack beyond its limit ends the switch");
                DirectGateway.DetachTimeout = null;
                (moved, text) = LateAck(202, from: 0, ackSeconds: 5);
                Assert(!moved && text.Contains("Timed out detaching", StringComparison.Ordinal));
                Pass("without a limit of its own the detach has that of the other steps");
            }
            finally
            {
                DirectGateway.SwitchTimeoutOverride = previous;
                DirectGateway.DetachTimeout = previousDetach;
            }
            Finish();
            return;
        }

        var random = new Random(0x2194);
        var switchMs = new List<double>();
        int[] at = [0, 0];
        for (int i = 0; i < 16; i++)
        {
            int which = i % 2;
            TestClient client = which == 0 ? home : visitor;
            ulong id = which == 0 ? 101UL : 202UL;
            string relayId = which == 0 ? "" : RegionRelayId;
            int target = 1 - at[which];
            if (random.Next(4) == 0)
                target = at[which]; // a switch to the node it is on already
            Stopwatch took = Stopwatch.StartNew();
            Task<HttpResponseMessage> request = http.PostAsync(
                $"http://127.0.0.1:{controlPort}/switch?client={id}&backend=127.0.0.1:{nodes[target].Port}",
                null
            );
            Pump(() => request.IsCompleted);
            using HttpResponseMessage response = request.GetAwaiter().GetResult();
            response.EnsureSuccessStatusCode();
            switchMs.Add(took.Elapsed.TotalMilliseconds);
            at[which] = target;
            Pump(() =>
                nodes[target].Attached(id) == relayId && nodes[1 - target].Attached(id) == null
            );
            RoundTrip(client, id, relayId, target);
        }
        Assert(
            nodes.All(node => node.LinkCount("") == 1 && node.LinkCount(RegionRelayId) == 1)
                && home.Peer?.ConnectionState == ConnectionState.Connected
                && visitor.Peer?.ConnectionState == ConnectionState.Connected
        );
        switchMs.Sort();
        Pass(
            $"16 handovers across nodes, each over the client's own relay; switch median {switchMs[switchMs.Count / 2]:F0} ms, max {switchMs[^1]:F0} ms"
        );

        // §4.5: a short, silent IPC loss (the link drops everything, no FIN): both ends notice it by missed
        // heartbeats within the dead time. The region relay holds: its client keeps playing, and the
        // Registry keeps the session until the relay is back and restates it.
        ipcProxy.Stall();
        Stopwatch stalled = Stopwatch.StartNew();
        Pump(() => RegionStatus().GetProperty("held").GetBoolean(), DeadSeconds + 5);
        double noticed = stalled.Elapsed.TotalSeconds;
        Assert(noticed >= DeadSeconds - 1.5);
        // SE-2199: /admin/v1/regions shows the held link as Quasar (SE-2198) reads it: state "hold" and whole seconds left.
        using (
            JsonDocument regions = JsonDocument.Parse(
                JsonSerializer.Serialize(gateway.RegionsStatus())
            )
        )
        {
            JsonElement link = regions.RootElement.GetProperty("links")[0];
            JsonElement left = link.GetProperty("holdSecondsLeft");
            Assert(
                link.GetProperty("state").GetString() == "hold"
                    && left.ValueKind == JsonValueKind.Number
                    && left.TryGetInt32(out int seconds)
                    && seconds >= 0
                    && seconds <= HoldSeconds
                    && !left.GetRawText().Contains('.')
            );
        }
        RoundTrip(visitor, 202, RegionRelayId, at[1]);
        Assert(SessionOf(202) != null);
        ipcProxy.Restore();
        Pump(
            () =>
                RegionStatus() is var relay
                && relay.GetProperty("connected").GetBoolean()
                && !relay.GetProperty("held").GetBoolean(),
            DeadSeconds + 10
        );
        RoundTrip(visitor, 202, RegionRelayId, at[1]);
        Assert(
            SessionOf(202)?.GetProperty("relay").GetString() == RegionRelayId
                && visitor.Peer?.ConnectionState == ConnectionState.Connected
        );
        Pass(
            $"silent IPC loss noticed after {noticed:F1} s (dead {DeadSeconds} s): region client kept forwarding and its session"
        );

        // A long loss, closed at once: the hold ends on both sides, the region client is disconnected, the
        // home one plays on.
        ipcProxy.Break();
        Stopwatch lost = Stopwatch.StartNew();
        Pump(
            () =>
                visitor.Peer?.ConnectionState != ConnectionState.Connected
                && SessionOf(202) == null,
            DeadSeconds + HoldSeconds + 10
        );
        RoundTrip(home, 101, "", at[0]);
        Pass(
            $"long IPC loss: region client ended after {lost.Elapsed.TotalSeconds:F1} s (hold {HoldSeconds} s), home client unaffected"
        );
        ipcProxy.Restore();
        Pump(() => RegionStatus().GetProperty("connected").GetBoolean(), DeadSeconds + 10);
        using TestClient again = new(303, regionPort);
        Pump(
            () =>
                again.Peer?.ConnectionState == ConnectionState.Connected
                && nodes[0].Attached(303) == RegionRelayId,
            15
        );
        Pass("region relay back: a new client joins through it");

        Finish();
    }

    /// <summary>
    /// SE-2194 §4.1 and §5.1 with scripted relays, no Steam: a region relay's TCP Hello must name the relay
    /// of its port and carry the join token; the accepted one gets Steam in its Config and its own browser
    /// row, the main row's players and cap under its own name.
    /// </summary>
    private static void TestRegionRelaySteam()
    {
        string directory = Directory.CreateTempSubdirectory("relay-region-steam-").FullName;
        string path = Path.Combine(directory, "gateway-relay.sock");
        int ipcPort = FreeTcpPort();
        var regionSteam = new IPEndPoint(IPAddress.Loopback, FreeUdpPort());
        var options = new GatewayOptions(
            new(IPAddress.Loopback, FreeUdpPort()),
            new(IPAddress.Loopback, FreeUdpPort()),
            new(IPAddress.Loopback, FreeTcpPort()),
            false,
            null,
            null,
            null,
            null,
            TimeSpan.FromSeconds(10),
            null,
            null,
            [],
            SteamListen: new(IPAddress.Loopback, FreeUdpPort()),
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
                    Steam: regionSteam,
                    Direct: null,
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
                Console.Error.WriteLine("region-relay-steam gateway failed: " + e);
            }
        })
        {
            IsBackground = true,
        };
        gatewayThread.Start();
        using var main = new ScriptedRelay(path);
        main.Read(RelayIpcType.Config);
        JsonElement mainRow = main.Read(RelayIpcType.SteamPublish).Json;

        // Refused: another relay's id on this port, and a wrong token.
        foreach (
            (string id, string token) in new[] { ("us2", RegionToken), (RegionRelayId, "wrong") }
        )
        {
            using var refused = new ScriptedTcpRelay(ipcPort, id, "us", token);
            Assert(refused.Closed());
        }
        using var region = new ScriptedTcpRelay(ipcPort, RegionRelayId, "us", RegionToken);
        JsonElement config = region.Read(RelayIpcType.Config).Json;
        Assert(
            config.GetProperty("steam").GetProperty("enabled").GetBoolean()
                && config.GetProperty("steam").GetProperty("port").GetInt32() == regionSteam.Port
                && !config.GetProperty("direct").GetProperty("enabled").GetBoolean()
                && config.GetProperty("holdSeconds").GetDouble() == 30
        );
        JsonElement regionRow = region.Read(RelayIpcType.SteamPublish).Json;
        string mainName = mainRow.GetProperty("serverName").GetString()!;
        Assert(regionRow.GetProperty("serverName").GetString() == mainName + " US");
        foreach (string field in new[] { "maxPlayers", "players", "tags", "mapName", "rules" })
            Assert(
                regionRow.GetProperty(field).GetRawText() == mainRow.GetProperty(field).GetRawText()
            );
        Console.WriteLine(
            $"region-relay-steam: PASS wrong id and wrong token refused; row '{regionRow.GetProperty("serverName").GetString()}' beside '{mainName}', same players, cap and tags"
        );
        gateway.Stop();
        gatewayThread.Join(2000);
        Directory.Delete(directory, true);
    }

    /// <summary>
    /// SE-2310 with scripted relays, no Steam: a Steam player joins through the main relay and one through the
    /// region relay. Both browser rows carry the same players, names and cap; a join and a leave through one
    /// relay reach the other's row within 2 s; a lost region relay's player stays in the main row through the
    /// hold, a relay back within it gets the current row at once, and the hold's end takes the player out.
    /// </summary>
    private static void TestRegionRelaySamePlayers()
    {
        const double HoldSeconds = 8;
        string directory = Directory.CreateTempSubdirectory("relay-region-players-").FullName;
        string path = Path.Combine(directory, "gateway-relay.sock");
        int ipcPort = FreeTcpPort();
        var options = new GatewayOptions(
            new(IPAddress.Loopback, FreeUdpPort()),
            new(IPAddress.Loopback, FreeUdpPort()),
            new(IPAddress.Loopback, FreeTcpPort()),
            false,
            null,
            null,
            null,
            null,
            TimeSpan.FromSeconds(10),
            null,
            null,
            [],
            SteamListen: new(IPAddress.Loopback, FreeUdpPort()),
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
                    Steam: new IPEndPoint(IPAddress.Loopback, FreeUdpPort()),
                    Direct: null,
                    ServerName: null,
                    HoldSeconds: HoldSeconds,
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
                Console.Error.WriteLine("region-relay-same-players gateway failed: " + e);
            }
        })
        {
            IsBackground = true,
        };
        gatewayThread.Start();

        static string Players(JsonElement row) =>
            string.Join(
                ",",
                row.GetProperty("players")
                    .EnumerateArray()
                    .Select(p =>
                        $"{p.GetProperty("userId").GetUInt64()}:{p.GetProperty("name").GetString()}"
                    )
                    .Order()
            );
        // A Steam session joins through a relay and Steam accepts its ticket: admitted.
        static void Join(
            Action<ushort, uint, object> send,
            Func<ushort, Func<RelayIpcMessage, bool>?, RelayIpcMessage> read,
            ulong clientId,
            ulong session
        )
        {
            send(
                RelayIpcType.JoinRequest,
                (uint)session,
                new
                {
                    clientId,
                    session,
                    service = "Steam",
                    name = (string?)null,
                    remote = $"steam:{clientId}",
                }
            );
            Assert(
                read(RelayIpcType.JoinAnswer, null).Json.GetProperty("decision").GetString()
                    == "accept"
            );
            send(
                RelayIpcType.ClientMessage,
                0,
                new
                {
                    clientId,
                    session,
                    messageId = 14,
                    channel = 2,
                    packet = Convert.ToBase64String(ClientConnectedFixture),
                }
            );
            read(RelayIpcType.SteamAuth, null);
            send(
                RelayIpcType.SteamEvent,
                0,
                new
                {
                    kind = "ticket",
                    clientId,
                    response = 0,
                    owner = clientId,
                }
            );
        }

        const ulong home = 76561198000002310,
            visitor = 76561198000002311;
        using var main = new ScriptedRelay(path);
        main.Read(RelayIpcType.Config);
        var region = new ScriptedTcpRelay(ipcPort, RegionRelayId, "us", RegionToken);
        region.Read(RelayIpcType.Config);
        void Note(string line) => Console.WriteLine("region-relay-same-players: " + line);

        Join(main.Send, main.Read, home, 1);
        Stopwatch joined = Stopwatch.StartNew();
        region.Read(RelayIpcType.SteamPublish, m => Players(m.Json).Contains($"{home}:"));
        double homeSeen = joined.Elapsed.TotalSeconds;
        Join(region.Send, region.Read, visitor, 2);
        joined.Restart();
        JsonElement mainRow = main.Read(
            RelayIpcType.SteamPublish,
            m => Players(m.Json).Contains($"{visitor}:")
        ).Json;
        double visitorSeen = joined.Elapsed.TotalSeconds;
        JsonElement regionRow = region
            .Read(RelayIpcType.SteamPublish, m => Players(m.Json).Contains($"{visitor}:"))
            .Json;
        Note($"join seen: main to region {homeSeen:F1} s, region to main {visitorSeen:F1} s");
        Assert(homeSeen < 2 && visitorSeen < 2);
        Assert(Players(mainRow) == Players(regionRow) && Players(mainRow).Split(',').Length == 2);
        Assert(
            mainRow.GetProperty("maxPlayers").GetInt32() > 0
                && mainRow.GetProperty("maxPlayers").GetInt32()
                    == regionRow.GetProperty("maxPlayers").GetInt32()
        );
        Note(
            $"PASS a join through one relay shows on the other's row (main to region {homeSeen:F1} s, region to main {visitorSeen:F1} s); both rows [{Players(mainRow)}], cap {mainRow.GetProperty("maxPlayers").GetInt32()}"
        );

        // A leave through the main relay
        main.Send(
            RelayIpcType.ClientEvent,
            0,
            new
            {
                clientId = home,
                session = 1UL,
                @event = "disconnected",
                detail = "left",
            }
        );
        Stopwatch left = Stopwatch.StartNew();
        region.Read(RelayIpcType.SteamPublish, m => !Players(m.Json).Contains($"{home}:"));
        double leftSeen = left.Elapsed.TotalSeconds;
        Note($"a leave through the main relay left the region row in {leftSeen:F1} s");
        Assert(leftSeen < 2);
        Note("PASS a leave through one relay shows on the other's row within 2 s");

        // The region relay is lost: the main row keeps its player through the hold.
        region.Dispose();
        Stopwatch lost = Stopwatch.StartNew();
        JsonElement held = main.Read(RelayIpcType.SteamPublish).Json;
        Assert(Players(held).Contains($"{visitor}:") && lost.Elapsed.TotalSeconds < HoldSeconds);

        // Back within the hold: the relay restates its session and gets the current row at once.
        region = new ScriptedTcpRelay(ipcPort, RegionRelayId, "us", RegionToken);
        region.Read(RelayIpcType.Config);
        region.Send(
            RelayIpcType.SessionsSnapshot,
            0,
            new { sessions = new[] { new { clientId = visitor, session = 2UL } } }
        );
        Stopwatch back = Stopwatch.StartNew();
        JsonElement rejoined = region.Read(RelayIpcType.SteamPublish).Json;
        Assert(Players(rejoined) == Players(held));
        Assert(back.Elapsed.TotalSeconds < 2);
        Note(
            $"PASS region relay lost: the main row keeps its player; back within the hold it gets the row [{Players(rejoined)}] in {back.Elapsed.TotalSeconds:F1} s"
        );

        // Lost for longer than the hold: its player leaves the main row once the hold ends.
        region.Dispose();
        lost.Restart();
        // Wait as long as the assert below allows: the hold, then up to 1 s for the 1 Hz sweep that ends it and
        // 1 s for the 1 Hz row push lands at about HoldSeconds + 2, right at Read's default 10 s (SE-2406).
        main.Read(
            RelayIpcType.SteamPublish,
            m => !Players(m.Json).Contains($"{visitor}:"),
            HoldSeconds + 3
        );
        double ended = lost.Elapsed.TotalSeconds;
        Note($"lost past the hold: its player left the main row after {ended:F1} s");
        Assert(ended >= HoldSeconds - 1.5 && ended < HoldSeconds + 3);
        Note(
            $"PASS lost past the hold ({HoldSeconds} s): its player left the main row after {ended:F1} s"
        );

        gateway.Stop();
        gatewayThread.Join(2000);
        Directory.Delete(directory, true);
    }

    /// <summary>A region relay's end of the TCP IPC, scripted: Hello with its identity, heartbeats, reads.</summary>
    private sealed class ScriptedTcpRelay : IDisposable
    {
        private readonly Socket _socket = new(SocketType.Stream, ProtocolType.Tcp)
        {
            ReceiveTimeout = 5000,
        };
        private readonly object _sendLock = new();
        private readonly Timer _heartbeats;

        public int Port { get; }

        public ScriptedTcpRelay(int port, string id, string region, string token)
        {
            Port = port;
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    _socket.Connect(new IPEndPoint(IPAddress.Loopback, port));
                    break;
                }
                catch (SocketException) when (attempt < 100)
                {
                    Thread.Sleep(50);
                }
            }
            Send(
                RelayIpcType.Hello,
                new
                {
                    version = RelayIpcServer.Version,
                    role = "relay",
                    pid = 1,
                    build = "scripted",
                    gatewayId = id,
                    region,
                    token,
                }
            );
            _heartbeats = new Timer(
                _ =>
                {
                    try
                    {
                        Send(RelayIpcType.Heartbeat, new { seq = 1 });
                    }
                    catch { }
                },
                null,
                0,
                300
            );
        }

        private void Send(ushort type, object body) => Send(type, 0, body);

        public void Send(ushort type, uint correlation, object body)
        {
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(body);
            byte[] frame = new byte[4 + 6 + json.Length];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(
                frame,
                (uint)(6 + json.Length)
            );
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4), type);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(
                frame.AsSpan(6),
                correlation
            );
            json.CopyTo(frame, 10);
            lock (_sendLock)
                _socket.Send(frame);
        }

        private RelayIpcMessage? Next()
        {
            byte[] length = new byte[4];
            if (!Fill(length))
                return null;
            byte[] frame = new byte[
                System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(length)
            ];
            if (!Fill(frame))
                return null;
            return new RelayIpcMessage(
                System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(frame),
                System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(2)),
                frame[6..]
            );
        }

        private bool Fill(byte[] buffer)
        {
            for (int at = 0; at < buffer.Length; )
            {
                int read = _socket.Receive(buffer, at, buffer.Length - at, SocketFlags.None);
                if (read == 0)
                    return false;
                at += read;
            }
            return true;
        }

        /// <summary>Whether the Registry closes the connection within 5 s without sending a Config.</summary>
        public bool Closed()
        {
            try
            {
                while (Next() is { } message)
                    if (message.Type == RelayIpcType.Config)
                        return false;
                return true;
            }
            catch (SocketException)
            {
                return true;
            }
        }

        public RelayIpcMessage Read(ushort wanted, Func<RelayIpcMessage, bool>? match = null)
        {
            Stopwatch waited = Stopwatch.StartNew();
            while (waited.Elapsed < TimeSpan.FromSeconds(10))
                if (
                    Next() is { } message
                    && message.Type == wanted
                    && (match == null || match(message))
                )
                    return message;
            throw new InvalidOperationException($"self-test: no region relay message {wanted}");
        }

        public void Dispose()
        {
            _heartbeats.Dispose();
            _socket.Dispose();
        }
    }

    private static void RegionPumpUntil(
        Func<bool> condition,
        RegionFakeNode[] nodes,
        NetManager[] clients,
        double seconds
    )
    {
        Stopwatch timeout = Stopwatch.StartNew();
        while (!condition() && timeout.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            foreach (RegionFakeNode node in nodes)
                node.Poll();
            foreach (NetManager client in clients)
                client.PollEvents();
            Thread.Sleep(1);
        }
        Assert(condition());
    }

    /// <summary>
    /// A cluster node's link end for several relays: accepts the node-link handshake with an optional relay
    /// id, acks attaches and detaches, and records relayed frames by relay. Traffic with the relays
    /// <c>delayed</c> names waits <c>oneWay</c> in each direction, as over the region link.
    /// </summary>
    private sealed class RegionFakeNode : IDisposable
    {
        private readonly NetManager _manager;
        private readonly Dictionary<NetPeer, string> _relayOf = [];
        private readonly Dictionary<string, NetPeer> _peers = [];
        private readonly List<(long Due, Action Act)> _pending = [],
            _heldAcks = [];

        /// <summary>How late this node answers a detach. It sends nothing meanwhile.</summary>
        public TimeSpan HoldDetachAck;
        private readonly Func<string, bool> _delayed;
        private readonly long _delayTicks;

        /// <summary>client → the relay its current attach came over; absent while detached.</summary>
        private readonly Dictionary<ulong, string> _attached = [];
        private readonly Dictionary<(ulong, byte), string> _relayed = [];
        private readonly Dictionary<string, int> _links = [];
        public readonly int Port;

        public RegionFakeNode(TimeSpan oneWay, Func<string, bool> delayed)
        {
            _delayed = delayed;
            _delayTicks = (long)(oneWay.TotalSeconds * Stopwatch.Frequency);
            var listener = new EventBasedNetListener();
            listener.ConnectionRequestEvent += request =>
            {
                if (
                    !DirectTransportCodec.TryDecodeHandshake(request.Data, out ulong id)
                    || id != DirectTransportCodec.NodeLinkId
                    || !DirectTransportCodec.TryDecodeNodeLinkHandshake(
                        request.Data,
                        out string token,
                        out string relayId
                    )
                    || token != RegionToken
                )
                {
                    request.Reject();
                    return;
                }
                NetPeer peer = request.Accept();
                _relayOf[peer] = relayId;
                _peers[relayId] = peer;
                _links[relayId] = _links.GetValueOrDefault(relayId) + 1;
            };
            listener.OnNodeLinkPacket(
                (peer, packet) =>
                {
                    string relayId = _relayOf[peer];
                    Later(relayId, () => Handle(relayId, packet));
                }
            );
            _manager = TestManager(listener);
            do Port = FreeUdpPort();
            while (!_manager.Start(IPAddress.Loopback, IPAddress.IPv6Any, Port));
        }

        private void Later(string relayId, Action act)
        {
            if (_delayed(relayId))
                _pending.Add((Stopwatch.GetTimestamp() + _delayTicks, act));
            else
                act();
        }

        private void Handle(string relayId, NodeLinkPacket packet)
        {
            switch (packet.Kind)
            {
                case NodeLinkMessage.Attach:
                    _attached[packet.ClientId] = relayId;
                    Send(relayId, packet.ClientId, NodeLinkMessage.AttachAck, []);
                    break;
                case NodeLinkMessage.Detach:
                    if (_attached.GetValueOrDefault(packet.ClientId) == relayId)
                        _attached.Remove(packet.ClientId);
                    long due =
                        Stopwatch.GetTimestamp()
                        + (long)(HoldDetachAck.TotalSeconds * Stopwatch.Frequency);
                    _heldAcks.Add(
                        (due, () => Send(relayId, packet.ClientId, NodeLinkMessage.DetachAck, []))
                    );
                    break;
                case NodeLinkMessage.Relay when packet.Payload.Length > 0:
                    _relayed[(packet.ClientId, packet.Payload[^1])] = relayId;
                    break;
            }
        }

        private void Send(string relayId, ulong clientId, NodeLinkMessage kind, byte[] payload)
        {
            NodeLinkPacket packet = new(
                kind,
                clientId,
                kind == NodeLinkMessage.Relay ? (byte)2 : (byte)0,
                payload,
                DeliveryMethod.ReliableOrdered
            );
            Later(
                relayId,
                () =>
                {
                    if (_peers.TryGetValue(relayId, out NetPeer? peer))
                        peer.Send(
                            DirectTransportCodec.EncodeNodeLink(packet),
                            (byte)(clientId % 16),
                            packet.Delivery
                        );
                }
            );
        }

        public void QueueWindow(string relayId, ulong clientId)
        {
            // Delay the reliable send window itself. Later alone delays only the application callbacks.
            _manager.UpdateTime = 150;
            byte[] data = new byte[1090];
            GameFrame(7, 1).CopyTo(data, 0);
            for (int i = 0; i < 950; i++)
                Send(relayId, clientId, NodeLinkMessage.Relay, data);
        }

        public void Reply(string relayId, ulong clientId, byte value) =>
            Send(relayId, clientId, NodeLinkMessage.Relay, GameFrame(7, value));

        public string? Attached(ulong clientId) => _attached.GetValueOrDefault(clientId);

        public string? Relayed(ulong clientId, byte value) =>
            _relayed.GetValueOrDefault((clientId, value));

        public int LinkCount(string relayId) => _links.GetValueOrDefault(relayId);

        public void Poll()
        {
            _manager.PollEvents();
            long now = Stopwatch.GetTimestamp();
            foreach ((long Due, Action Act) ack in _heldAcks.Where(ack => ack.Due <= now).ToArray())
            {
                _heldAcks.Remove(ack);
                ack.Act();
            }
            // In order: the delay is the same for every packet, so due order is arrival order.
            while (_pending.Count > 0 && _pending[0].Due <= now)
            {
                Action act = _pending[0].Act;
                _pending.RemoveAt(0);
                act();
            }
        }

        public void Dispose() => _manager.Stop();
    }

    /// <summary>
    /// A TCP proxy that delays every byte by <c>oneWay</c> in each direction, so a RelayIpc connection
    /// through it sees twice that as its round trip. <see cref="Break"/> closes the connections and
    /// <see cref="Stall"/> silently drops their bytes; both refuse new ones until <see cref="Restore"/>.
    /// </summary>
    private sealed class DelayTcpProxy : IDisposable
    {
        private readonly IPEndPoint _upstream;
        private readonly TimeSpan _oneWay;
        private readonly List<Socket> _open = [];
        private TcpListener _listener;
        private volatile bool _stalled;
        public readonly int Port;

        public DelayTcpProxy(IPEndPoint upstream, TimeSpan oneWay)
        {
            _upstream = upstream;
            _oneWay = oneWay;
            Port = FreeTcpPort();
            _listener = Listen();
        }

        private TcpListener Listen()
        {
            var listener = new TcpListener(IPAddress.Loopback, Port);
            listener.Server.SetSocketOption(
                SocketOptionLevel.Socket,
                SocketOptionName.ReuseAddress,
                true
            );
            listener.Start();
            new Thread(() => Accept(listener)) { IsBackground = true }.Start();
            return listener;
        }

        private void Accept(TcpListener listener)
        {
            while (true)
            {
                Socket client;
                try
                {
                    client = listener.AcceptSocket();
                }
                catch (Exception)
                {
                    return;
                }
                var server = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                client.NoDelay = true;
                try
                {
                    server.Connect(_upstream);
                }
                catch (SocketException)
                {
                    client.Dispose();
                    server.Dispose();
                    continue;
                }
                lock (_open)
                    _open.AddRange([client, server]);
                Pipe(client, server);
                Pipe(server, client);
            }
        }

        private void Pipe(Socket from, Socket to)
        {
            var queue = new BlockingCollection<(long Due, byte[] Data)>();
            long delay = (long)(_oneWay.TotalSeconds * Stopwatch.Frequency);
            new Thread(() =>
            {
                byte[] buffer = new byte[64 * 1024];
                try
                {
                    int read;
                    while ((read = from.Receive(buffer)) > 0)
                        queue.Add((Stopwatch.GetTimestamp() + delay, buffer[..read]));
                }
                catch (Exception) { }
                queue.CompleteAdding();
            })
            {
                IsBackground = true,
            }.Start();
            new Thread(() =>
            {
                try
                {
                    foreach ((long due, byte[] data) in queue.GetConsumingEnumerable())
                    {
                        long wait = due - Stopwatch.GetTimestamp();
                        if (wait > 0)
                            Thread.Sleep(TimeSpan.FromSeconds((double)wait / Stopwatch.Frequency));
                        if (!_stalled)
                            to.Send(data);
                    }
                    to.Shutdown(SocketShutdown.Send);
                }
                catch (Exception)
                {
                    from.Dispose();
                    to.Dispose();
                }
            })
            {
                IsBackground = true,
            }.Start();
        }

        public void Break()
        {
            _listener.Stop();
            lock (_open)
            {
                foreach (Socket socket in _open)
                {
                    try
                    {
                        socket.Shutdown(SocketShutdown.Both);
                    }
                    catch (Exception) { }
                    socket.Dispose();
                }
                _open.Clear();
            }
        }

        public void Stall()
        {
            _stalled = true;
            _listener.Stop();
        }

        public void Restore()
        {
            Break();
            _stalled = false;
            _listener = Listen();
        }

        public void Dispose() => Break();
    }
}
