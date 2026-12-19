using System.Diagnostics;
using System.Net;
using System.Reflection;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    private static void TestPlayerAccess()
    {
        var directory = Directory.CreateTempSubdirectory("player-access-").FullName;
        try
        {
            var now = DateTimeOffset.UtcNow;
            var policy = new Admin.PlayerAccessPolicy(
                1,
                "cluster:test",
                1,
                now,
                now.AddMinutes(2),
                true,
                true,
                [
                    new(7, true, true, true, 4, now.AddMinutes(1)),
                    new(8, false, true, false, 0, now.AddMinutes(1)),
                    new(9, false, false, false, 0, now.AddMinutes(1)),
                ]
            );
            var book = new AdmissionBook(
                new AdmissionSettings(MemberLimit: 2, Reserved: [10], Banned: [11]),
                directory
            );
            book.PlayerAccess.Apply(policy, "cluster:test");
            Assert(book.Reject(7, 7, 2, false, false) == null); // Role priority bypasses the full-server cap.
            Assert(book.Reject(8, 8, 0, false, false) == JoinResult.NotInGroup);
            Assert(book.Reject(9, 9, 0, false, false) == JoinResult.NotInGroup);
            Assert(book.Reject(10, 10, 0, false, false) == JoinResult.NotInGroup); // Native reserved is not whitelist membership.
            Assert(book.Reject(11, 11, 0, false, false) == JoinResult.BannedByAdmins);
            Assert(book.Reject(8, 8, 0, false, false, lobbyGuest: true) == null);
            Assert(book.Reject(8, 8, 2, false, false, lobbyGuest: true) == JoinResult.ServerFull);
            Assert(
                book.Reject(11, 11, 0, false, false, lobbyGuest: true) == JoinResult.BannedByAdmins
            );
            book.Ban(7, true);
            Assert(book.Reject(7, 7, 0, false, false) == JoinResult.BannedByAdmins);
            book.Ban(7, false);
            Assert(
                !book.PlayerAccess.CheckAdmission(7, now.AddMinutes(1), out bool expiredPriority)
                    && !expiredPriority
            );
            Assert(book.PlayerAccess.ConfirmedDenial(8, now));
            Assert(!book.PlayerAccess.ConfirmedDenial(9, now)); // An outage cannot eject existing sessions.
            Assert(!book.PlayerAccess.ConfirmedDenial(8, now.AddMinutes(2)));
            var restored = new PlayerAccessBook(directory);
            Assert(restored.KickDelay.TotalSeconds == 30);
            book.PlayerAccess.Apply(policy with { KickDelaySeconds = 45 }, "cluster:test");
            Assert(new PlayerAccessBook(directory).KickDelay.TotalSeconds == 45);
            AssertArgument(() =>
                book.PlayerAccess.Apply(policy with { KickDelaySeconds = 0 }, "cluster:test")
            );
            AssertArgument(() =>
                book.PlayerAccess.Apply(policy with { KickDelaySeconds = 301 }, "cluster:test")
            );
            Assert(restored.Allows(7, now) && !restored.Allows(10, now));
            Assert(!restored.Allows(7, now.AddMinutes(2))); // An expired policy never reopens the whitelist after restart.
            File.Delete(Path.Combine(directory, "player-access.json"));
            var missing = new PlayerAccessBook(directory, "cluster:test");
            Assert(!missing.Allows(7, now)); // Missing decisions cannot erase whitelist intent.
            AssertArgument(() =>
                missing.Apply(policy with { Revision = 0, Enabled = false }, "cluster:test")
            );
            AssertThrows(() => new PlayerAccessBook(directory, "cluster:other"));
            AssertArgument(() =>
                book.PlayerAccess.Apply(policy with { Target = "cluster:other" }, "cluster:test")
            );
            AssertArgument(() =>
                book.PlayerAccess.Apply(policy with { Revision = 0 }, "cluster:test")
            );
            AssertArgument(() =>
                book.PlayerAccess.Apply(
                    policy with
                    {
                        Players = [new(7, true, true, true, 5, now)],
                    },
                    "cluster:test"
                )
            );
            book.PlayerAccess.Apply(policy with { Revision = 2, Enabled = false }, "cluster:test");
            Assert(
                book.PlayerAccess.CheckAdmission(7, now.AddDays(1), out bool disabledPriority)
                    && !disabledPriority
            );
            Assert(book.Reject(7, 7, 2, false, false) == JoinResult.ServerFull);
            Assert(book.Reject(10, 10, 2, false, false) == null); // Manual reserved membership is preserved.

            // A fresh/restored Registry must close before its first control-plane heartbeat arrives.
            Directory.Delete(directory, true);
            var cold = new PlayerAccessBook(directory, "cluster:test", new(20, true));
            Assert(!cold.Allows(7, now));
            Assert(!new PlayerAccessBook(directory, "cluster:test").Allows(7, now));
            AssertArgument(() =>
                cold.Apply(policy with { Revision = 19, Enabled = false }, "cluster:test")
            );
            cold.Apply(policy with { Revision = 20 }, "cluster:test");
            Assert(cold.Allows(7, now));
            var restoredOlder = new PlayerAccessBook(directory, "cluster:test", new(21, true));
            Assert(!restoredOlder.Allows(7, now));
            var disableLaunch = new PlayerAccessBook(directory, "cluster:test", new(22, false));
            Assert(!disableLaunch.Allows(7, now)); // Launch intent alone never removes persisted restrictions.
            disableLaunch.Apply(
                policy with
                {
                    Revision = 22,
                    Enabled = false,
                    Whitelist = false,
                },
                "cluster:test"
            );
            Assert(disableLaunch.Allows(7, now));
            var staleLaunch = new PlayerAccessBook(directory, "cluster:test", new(21, true));
            Assert(staleLaunch.Allows(7, now)); // Old launch metadata cannot undo a fresh explicit disable.

            // If the whitelist marker commits but the policy write fails, the live Gateway must close too.
            var decisionPath = Path.Combine(directory, "player-access.json");
            File.Delete(decisionPath);
            Directory.CreateDirectory(decisionPath);
            try
            {
                staleLaunch.Apply(policy with { Revision = 23 }, "cluster:test");
                throw new InvalidOperationException(
                    "self-test failed: expected policy write failure"
                );
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Assert(!staleLaunch.Allows(7, now));
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static void TestPlayerAccessGrace()
    {
        var directory = Directory.CreateTempSubdirectory("player-access-grace-").FullName;
        var socket = Path.Combine(directory, "relay.sock");
        var options = new GatewayOptions(
            new(IPAddress.Loopback, FreeUdpPort()),
            new(IPAddress.Loopback, FreeUdpPort()),
            null,
            false,
            null,
            null,
            null,
            directory,
            TimeSpan.FromMinutes(1),
            Admission,
            null,
            [],
            DirectFrontend: true,
            SteamListen: new(IPAddress.Loopback, FreeUdpPort()),
            ExternalRelay: true,
            RelaySocket: socket
        );
        using var gateway = new DirectGateway(options);
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var registry = (GatewayRegistry)
            typeof(DirectGateway).GetField("_registry", flags)!.GetValue(gateway)!;
        var book = (AdmissionBook)
            typeof(DirectGateway).GetField("_admission", flags)!.GetValue(gateway)!;
        string target = "cluster:" + registry.AdminStatus(0).ClusterId;
        DateTimeOffset issued = DateTimeOffset.UtcNow;
        var policy = new Admin.PlayerAccessPolicy(
            1,
            target,
            1,
            issued,
            issued.AddMinutes(2),
            true,
            true,
            [],
            KickDelaySeconds: 2
        );
        book.PlayerAccess.Apply(policy, target);
        var running = Task.Run(gateway.Run);
        ScriptedRelay? relay = null;
        try
        {
            relay = new ScriptedRelay(socket);
            relay.Read(RelayIpcType.Config);
            relay.Send(
                RelayIpcType.JoinRequest,
                7,
                new
                {
                    clientId = 7UL,
                    session = 1UL,
                    service = "Steam",
                    remote = "steam:7",
                }
            );
            var answer = relay.Read(RelayIpcType.JoinAnswer, m => m.Correlation == 7);
            Assert(answer.Json.GetProperty("decision").GetString() == "accept");
            var elapsed = Stopwatch.StartNew();
            relay.Send(
                RelayIpcType.SteamEvent,
                0,
                new
                {
                    clientId = 7UL,
                    kind = "ticket",
                    response = 0,
                    owner = 7UL,
                }
            );

            // A policy refresh during the wait neither attaches the client nor extends its deadline.
            Thread.Sleep(1000);
            book.PlayerAccess.Apply(policy with { KickDelaySeconds = 300 }, target);
            relay.Read(RelayIpcType.Disconnect);
            Assert(elapsed.Elapsed >= TimeSpan.FromSeconds(2));
            Assert(elapsed.Elapsed < TimeSpan.FromSeconds(5));
            Assert(
                !relay.Seen.Any(m => m.Type is RelayIpcType.EnsureLink or RelayIpcType.NodeFrame)
            );

            relay.Send(
                RelayIpcType.JoinRequest,
                8,
                new
                {
                    clientId = 8UL,
                    session = 2UL,
                    service = "DirectTransport",
                    remote = "127.0.0.1:2",
                }
            );
            answer = relay.Read(RelayIpcType.JoinAnswer, m => m.Correlation == 8);
            Assert(answer.Json.GetProperty("decision").GetString() == "accept");
            relay.Read(
                RelayIpcType.SessionUpdate,
                m => m.Json.GetProperty("clientId").GetUInt64() == 8
            );
            book.PlayerAccess.Apply(
                policy with
                {
                    Revision = 2,
                    Players = [new(8, true, true, false, 0, issued.AddMinutes(1))],
                },
                target
            );
            relay.Read(
                RelayIpcType.NodeFrame,
                m =>
                    m.Json.GetProperty("kind").GetString() == "attach"
                    && m.Json.GetProperty("clientId").GetUInt64() == 8
            );
            Assert(
                !relay.Seen.Any(m =>
                    m.Type == RelayIpcType.Disconnect
                    && m.Json.GetProperty("clientId").GetUInt64() == 8
                )
            );

            // Bring the station online while player 9 is waiting, then exercise repeat attach on the same session.
            string wa = "127.0.0.1:" + FreeUdpPort();
            string endpoint = "127.0.0.1:" + FreeUdpPort();
            var authority = registry.RegisterNode(
                Join("wa", wa, Guid.NewGuid()) with
                {
                    Role = NodeRole.WA,
                }
            );
            var node = registry.RegisterNode(
                Join("lobby", endpoint, Guid.NewGuid()) with
                {
                    ControlEndpoint = "http://localhost:1",
                }
            );
            registry.Heartbeat(node.Node, node.Epoch, []);
            var owner = registry.ClaimPartition(21, node.Node, node.Epoch, 0);
            const long grid = 101;
            var op = registry.BeginAdminOperation(
                "lobby-set",
                "station",
                "admin",
                "station",
                null,
                out _
            );
            registry.ReserveLobby(op, new(0, grid, Position: new(100, 2, 0)));
            Assert(
                registry.AcceptLobby(
                    registry.MarkLobbyDispatched(registry.PendingLobby!),
                    node,
                    new("ready", grid, 21, owner.Generation, "Lobby", 100, 2, 0, null)
                )
            );
            // Placing the station is a relocation, so its node reports that relocation's revision.
            var report = new AccessLobbyReport(
                grid,
                authority.AuthorityGeneration,
                new(100, 3, 0),
                MoveRevision: 1
            );
            void Report(AccessLobbyReport? status) =>
                registry.Heartbeat(node.Node, node.Epoch, [], liveness: true, accessLobby: status);
            Report(report with { MoveRevision = 0 });
            Assert(registry.ResolveAccessLobby(9) == null);
            Report(report with { Generation = 0 });
            Assert(registry.ResolveAccessLobby(9) == null);
            // !lobby reads the same readiness: no landing from a stale report, the owner's landing from a fresh one.
            Assert(registry.AccessLobbyLanding() == null);
            Report(report);
            Assert(registry.AccessLobbyLanding() is { X: 100, Y: 3, Z: 0 });
            Report(report with { Generation = 0 });
            relay.Send(
                RelayIpcType.JoinRequest,
                9,
                new
                {
                    clientId = 9UL,
                    session = 3UL,
                    service = "DirectTransport",
                    remote = "127.0.0.1:3",
                }
            );
            relay.Read(RelayIpcType.JoinAnswer, m => m.Correlation == 9);
            using var homeControl = new HttpListener();
            string controlUrl = "http://127.0.0.1:" + FreeTcpPort();
            homeControl.Prefixes.Add(controlUrl + "/");
            homeControl.Start();
            var home = registry.RegisterNode(
                Join("home", "127.0.0.1:" + FreeUdpPort(), Guid.NewGuid()) with
                {
                    ControlEndpoint = controlUrl,
                }
            );
            registry.Heartbeat(home.Node, home.Epoch, []);
            var homeOwner = registry.ClaimPartition(22, home.Node, home.Epoch, 0);
            registry.SetCharacterHome(
                10,
                123,
                456,
                22,
                home.Node,
                home.Epoch,
                homeOwner.Generation,
                0,
                0
            );
            registry.SetCharacterHome(
                9,
                4245,
                789,
                22,
                home.Node,
                home.Epoch,
                homeOwner.Generation,
                0,
                0
            );
            Report(report);
            var lobbyRoute = registry.ResolveAccessLobby(10)!.Value.Route;
            Assert(
                registry.ResolveAccessLobbyJoin(10, lobbyRoute, grid, _ => throw new Exception())
                    == null
            );
            registry.Heartbeat(
                home.Node,
                home.Epoch,
                [],
                liveness: true,
                accessLobby: report with
                {
                    Landing = null,
                }
            );
            Assert(registry.ResolveAccessLobbyJoin(10, lobbyRoute, grid, _ => null) == null);
            var reclaim = registry.ResolveAccessLobbyJoin(
                10,
                lobbyRoute,
                grid,
                probe =>
                {
                    Assert(
                        probe.Route.Partition == 22
                            && probe.Route.Generation == homeOwner.Generation
                    );
                    Assert(probe.Route.Epoch == home.Epoch && probe.Home.Entity == 456);
                    return true;
                }
            );
            Assert(reclaim is { AwaitCharacter: true } && reclaim.Value.Route.Node == home.Node);
            // CJ: the partition is still owned and contains a ship, but the owner found no body or pilot.
            registry.RouteClient(10, 22, 111); // Last controlled the grid in this partition.
            var fresh = registry.ResolveAccessLobbyJoin(10, lobbyRoute, grid, _ => false);
            Assert(fresh == (lobbyRoute, false));
            Assert(registry.GetClientPartition(10) == null);
            Assert(registry.RoutedPartition(10) == lobbyRoute.Partition);
            Assert(registry.GetCharacterHome(10)?.Entity == 456);
            // Exercise the real join with the owner's reply. A delayed negative from a previous
            // home version must be ignored, even when the owner and partition stayed the same.
            void AnswerProbe(long character, Action? beforeReply = null)
            {
                while (true)
                {
                    var context = homeControl
                        .GetContextAsync()
                        .WaitAsync(TimeSpan.FromSeconds(4))
                        .GetAwaiter()
                        .GetResult();
                    if (context.Request.Url!.AbsolutePath != "/cluster/lobby-anchor")
                    {
                        context.Response.StatusCode = 404;
                        context.Response.Close();
                        continue;
                    }
                    using var request = System.Text.Json.JsonDocument.Parse(
                        context.Request.InputStream
                    );
                    Assert(request.RootElement.GetProperty("mode").GetString() == "guest-home");
                    Assert(request.RootElement.GetProperty("character").GetInt64() == character);
                    Assert(
                        request.RootElement.GetProperty("generation").GetInt64()
                            == homeOwner.Generation
                    );
                    beforeReply?.Invoke();
                    context.Response.ContentType = "application/json";
                    context.Response.Close("{\"status\":\"absent\"}"u8.ToArray(), false);
                    return;
                }
            }
            AnswerProbe(
                789,
                () =>
                {
                    var old = registry.GetCharacterHome(9)!;
                    registry.SetCharacterHome(
                        9,
                        4245,
                        790,
                        22,
                        home.Node,
                        home.Epoch,
                        homeOwner.Generation,
                        old.Version,
                        old.WriteRevision
                    );
                }
            );
            AnswerProbe(790);
            homeControl.Stop();
            AnswerPlayerBinding(relay, wa, authority.AuthorityGeneration, 9, 3);
            void ExpectBinding(bool guest, bool awaitCharacter = false)
            {
                var attach = relay.Read(
                    RelayIpcType.NodeFrame,
                    m =>
                        m.Json.GetProperty("kind").GetString() == "attach"
                        && m.Json.GetProperty("clientId").GetUInt64() == 9
                );
                Assert(attach.Json.GetProperty("endpoint").GetString() == endpoint);
                using var body = System.Text.Json.JsonDocument.Parse(
                    attach.Json.GetProperty("body").GetBytesFromBase64()
                );
                var binding = body.RootElement.GetProperty("AccessLobby");
                Assert(
                    guest
                        ? binding.GetProperty("GridId").GetInt64() == grid
                            && binding.GetProperty("Y").GetDouble() == 3
                            && binding.GetProperty("AwaitExistingCharacter").GetBoolean()
                                == awaitCharacter
                        : binding.ValueKind == System.Text.Json.JsonValueKind.Null
                );
                relay.Send(
                    RelayIpcType.NodeControl,
                    0,
                    new
                    {
                        clientId = 9UL,
                        session = 3UL,
                        endpoint,
                        kind = "attachAck",
                    }
                );
                relay.Read(
                    RelayIpcType.SessionUpdate,
                    m =>
                        m.Json.GetProperty("clientId").GetUInt64() == 9
                        && m.Json.GetProperty("attached").GetBoolean()
                        && m.Json.GetProperty("routable").GetBoolean()
                );
            }
            ExpectBinding(true);
            book.PlayerAccess.Apply(
                policy with
                {
                    Revision = 3,
                    Players = [new(9, true, true, false, 0, issued.AddMinutes(1))],
                },
                target
            );
            ExpectBinding(false);
            book.PlayerAccess.Apply(policy with { Revision = 4 }, target);
            gateway.RecheckConnectedPlayerAccess();
            ExpectBinding(true, awaitCharacter: true);
            Report(null);
            Thread.Sleep(1000);
            Report(report);
            Thread.Sleep(1300);
            Assert(gateway.SessionForSelfTest(9) is { DisconnectReason: null });
            Report(null);
            elapsed.Restart();
            relay.Read(
                RelayIpcType.Disconnect,
                m => m.Json.GetProperty("clientId").GetUInt64() == 9
            );
            Assert(elapsed.Elapsed >= TimeSpan.FromSeconds(2));
        }
        finally
        {
            gateway.Stop();
            running.GetAwaiter().GetResult();
            relay?.Dispose();
            Directory.Delete(directory, true);
        }
    }
}
