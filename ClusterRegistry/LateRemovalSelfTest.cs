using System.Collections;
using System.Net;
using System.Reflection;
using System.Text;
using LiteNetLib;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-3098: the old node's removals can reach the relay after a dead player's switch began. Held until the switch
    /// ends, they leave a grid on the client that its respawn screen then doesn't ask for. So they go to the client at
    /// once, while the new node's packets wait for the adoption.
    /// </summary>
    private static void TestLateRemoval(bool external)
    {
        string? binary = null;
        if (external)
        {
            binary = Environment.GetEnvironmentVariable("GATEWAY_RS_BIN");
            if (string.IsNullOrEmpty(binary))
            {
                Console.WriteLine(
                    "self-test section late-removal-external: SKIPPED (GATEWAY_RS_BIN is not set)"
                );
                return;
            }
            Assert(File.Exists(binary));
        }
        LateRemovalCase(binary, dead: true);
        LateRemovalCase(binary, dead: false);
        LateRemovalCase(binary, dead: true, silent: NodeLinkMessage.Detach);
        LateRemovalCase(binary, dead: true, silent: NodeLinkMessage.Attach);
        LateRemovalCase(binary, dead: true, clientLeaves: true);
        LateRemovalCase(binary, dead: false, leavesInAdoption: true);
        LateRemovalCase(binary, dead: false, notReady: true);
    }

    /// <param name="silent">What isn't acknowledged: the source's detach or the target's attach. The switch fails.</param>
    /// <param name="clientLeaves">The client goes between the detach and the target's answer to the attach.</param>
    /// <param name="leavesInAdoption">SE-3167: the client goes while the target is asked to adopt it. The target would
    /// adopt the client's next session with the old one's view, so that one waits, and the target isn't asked again.</param>
    /// <param name="notReady">SE-3241: the target isn't ready for the client, and holds the view. It is sent again only to a
    /// target that lost it. Then its answer is lost.</param>
    private static void LateRemovalCase(
        string? binary,
        bool dead,
        NodeLinkMessage? silent = null,
        bool clientLeaves = false,
        bool leavesInAdoption = false,
        bool notReady = false
    )
    {
        string label =
            $"dead={dead} silent={silent?.ToString() ?? "none"} clientLeaves={clientLeaves} leavesInAdoption={leavesInAdoption} notReady={notReady}";
        void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException($"late-removal ({label}): {what}");
        }
        const ulong clientId = 3098;
        const byte Removal = 71,
            New = 72;
        bool switching = false,
            attachAsked = false;

        NetManager Node(int index)
        {
            var listener = new EventBasedNetListener();
            listener.ConnectionRequestEvent += request => request.Accept();
            listener.OnNodeLinkPacket(
                (peer, packet) =>
                {
                    if (
                        packet.ClientId != clientId
                        || packet.Kind is not (NodeLinkMessage.Attach or NodeLinkMessage.Detach)
                    )
                        return;
                    void Send(NodeLinkMessage kind, byte[] payload) =>
                        peer.Send(
                            DirectTransportCodec.EncodeNodeLink(
                                new(
                                    kind,
                                    clientId,
                                    kind == NodeLinkMessage.Relay ? (byte)2 : (byte)0,
                                    payload,
                                    DeliveryMethod.ReliableOrdered
                                )
                            ),
                            (byte)(clientId % 16),
                            DeliveryMethod.ReliableOrdered
                        );
                    bool attach = packet.Kind == NodeLinkMessage.Attach;
                    // The Gateway began the switch before it sent this detach: the removal is late.
                    if (switching && !attach && index == 0)
                        Send(NodeLinkMessage.Relay, GameFrame(7, Removal));
                    if (switching && attach && index == 1)
                        attachAsked = true;
                    if (switching && (packet.Kind == silent || clientLeaves && attach))
                        return;
                    Send(attach ? NodeLinkMessage.AttachAck : NodeLinkMessage.DetachAck, []);
                    if (switching && attach && index == 1)
                        Send(NodeLinkMessage.Relay, GameFrame(7, New));
                }
            );
            return TestManager(listener);
        }

        int[] ports = [FreeUdpPort(), FreeUdpPort()];
        NetManager[] nodes = [Node(0), Node(1)];
        for (int i = 0; i < 2; i++)
            Assert(nodes[i].Start(IPAddress.Loopback, IPAddress.IPv6Any, ports[i]));

        using var adopt = new ManualResetEventSlim();
        bool adoptAsked = false;
        int adoptAsks = 0;
        var asks = new List<string>();
        var changes = new HashSet<string>();
        int control = FreeTcpPort();
        using var http = new HttpListener();
        http.Prefixes.Add($"http://127.0.0.1:{control}/");
        http.Start();
        new Thread(() =>
        {
            try
            {
                while (true)
                {
                    HttpListenerContext context = http.GetContext();
                    string route = context.Request.Url!.AbsolutePath.Split('/')[^1];
                    if (route == "adopt-ready")
                    {
                        Interlocked.Increment(ref adoptAsks);
                        Volatile.Write(ref adoptAsked, true);
                        adopt.Wait(TimeSpan.FromSeconds(20));
                        if (leavesInAdoption)
                            context.Response.StatusCode = 503;
                    }
                    string answer =
                        route == "character-bodyless"
                            ? "{\"state\":\"view\"}"
                            : "{\"preview\":null}";
                    if (route == "adopt-ready" && notReady)
                    {
                        using var body = new StreamReader(context.Request.InputStream);
                        asks.Add(context.Request.QueryString["held"] + "/" + body.ReadToEnd());
                        changes.Add(context.Request.QueryString["change"]!);
                        if (asks.Count < 3)
                            (context.Response.StatusCode, answer) =
                                asks.Count == 1 ? (503, "not ready: why\n") : (410, "");
                        if (asks.Count == 3)
                        {
                            context.Response.ContentLength64 = 50;
                            context.Response.OutputStream.Write("adopted"u8);
                            context.Response.Abort();
                            continue;
                        }
                    }
                    context.Response.OutputStream.Write(Encoding.UTF8.GetBytes(answer));
                    context.Response.Close();
                }
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { }
        })
        {
            IsBackground = true,
        }.Start();

        int gatewayPort = FreeUdpPort();
        string directory = Directory.CreateTempSubdirectory("late-removal-selftest-").FullName;
        var options = new GatewayOptions(
            new(IPAddress.Loopback, gatewayPort),
            new(IPAddress.Loopback, ports[0]),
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
            ExternalRelay: binary != null,
            RelaySocket: binary == null ? null : Path.Combine(directory, "gateway-relay.sock")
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
                Console.Error.WriteLine("late-removal gateway failed: " + e);
            }
        })
        {
            IsBackground = true,
            Name = "Gateway-Late-Removal-Self-Test",
        };
        gatewayThread.Start();
        try
        {
            using KillOnDispose? relay =
                binary == null ? null : new(StartGatewayRs(binary, options.RelaySocket!));
            using TestClient client = new(clientId, gatewayPort);
            NetManager[] managers = [.. nodes, client.Manager];
            const BindingFlags flags =
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            var clients = (IDictionary)
                typeof(DirectGateway).GetField("_clients", flags)!.GetValue(gateway)!;
            object? Session() => clients.Contains(clientId) ? clients[clientId] : null;
            T Get<T>(object of, string name) =>
                (T)
                    (
                        of.GetType().GetProperty(name, flags)?.GetValue(of)
                        ?? of.GetType().GetField(name, flags)?.GetValue(of)
                    )!;
            PumpUntil(
                () => Session() is { } joined && Get<object?>(joined, "AttachedLink") != null,
                managers
            );
            object session = Session()!;
            session
                .GetType()
                .GetField("ClientConnectedPacket")!
                .SetValue(
                    session,
                    new GatewayPacket(clientId, 2, GameFrame(14, 1), DeliveryMethod.ReliableOrdered)
                );

            NodeRegistration Row(string name, int index) =>
                new(
                    name,
                    1,
                    $"127.0.0.1:{ports[index]}",
                    DateTimeOffset.UtcNow,
                    ControlEndpoint: $"http://127.0.0.1:{control}"
                );
            if (silent != null)
                DirectGateway.SwitchTimeoutOverride = TimeSpan.FromSeconds(1);
            switching = true;
            Task move = Task.Run(() =>
                (Task)
                    typeof(DirectGateway)
                        .GetMethod("MoveSessionToBody", flags)!
                        .Invoke(
                            gateway,
                            [
                                session,
                                Row("two", 1),
                                dead ? null
                                : notReady ? new DirectGateway.PlayerView(null, "view"u8.ToArray())
                                : new DirectGateway.PlayerView("view"),
                                dead ? Row("one", 0) : null,
                                false,
                                null,
                            ]
                        )!
            );
            if (leavesInAdoption)
            {
                bool Waits()
                {
                    try
                    {
                        typeof(DirectGateway)
                            .GetMethod("RouteOfJoin", flags)!
                            .Invoke(gateway, [clientId]);
                        return false;
                    }
                    catch (TargetInvocationException e)
                        when (e.InnerException is RegistryBusyException)
                    {
                        return true;
                    }
                }
                PumpUntil(() => Volatile.Read(ref adoptAsked), managers);
                client.Peer!.Disconnect();
                PumpUntil(() => Session() == null, managers);
                Check(Waits(), "the next join waits for the request under way");
                adopt.Set();
                PumpUntil(() => move.IsCompleted, managers);
                Check(move.IsFaulted && adoptAsks == 1, $"no more requests, not {adoptAsks}");
                Check(!Waits(), "then it goes on");
            }
            else if (silent != null || clientLeaves)
            {
                if (clientLeaves)
                {
                    PumpUntil(() => attachAsked, managers);
                    Check(Get<bool>(session, "BufferServerPackets"), "held from the detach on");
                    client.Peer!.Disconnect();
                }
                PumpUntil(() => move.IsCompleted, managers);
                Check(move.IsFaulted, "the switch fails");
            }
            else
            {
                PumpUntil(() => Volatile.Read(ref adoptAsked), managers);
                PumpFor(TimeSpan.FromMilliseconds(300), managers);
                byte[] shown = client.Received.ToArray();
                Check(
                    shown.SequenceEqual(dead ? [Removal] : Array.Empty<byte>()),
                    $"before the adoption the client got [{string.Join(",", shown)}], "
                        + (dead ? "not the old node's late removal alone" : "not nothing")
                );
                adopt.Set();
                PumpUntil(() => move.IsCompleted && client.Received.Count == 2, managers);
                move.GetAwaiter().GetResult();
                Check(client.Received.SequenceEqual([Removal, New]), "both arrive, in order");
                if (notReady)
                    Check(
                        asks.SequenceEqual(["/view", "true/", "/view", "true/"])
                            && changes.Count == 1,
                        "the view goes to the target once, and again when it lost it, but not for a lost answer: "
                            + string.Join(" ", asks)
                    );
            }
            Check(
                !Get<bool>(session, "BufferServerPackets")
                    && !Get<bool>(session, "SwitchingBackend"),
                "nothing is held after the switch"
            );
        }
        finally
        {
            DirectGateway.SwitchTimeoutOverride = null;
            adopt.Set();
            gateway.Stop();
            gatewayThread.Join(2000);
            foreach (NetManager node in nodes)
                node.Stop();
            http.Close();
            try
            {
                Directory.Delete(directory, true);
            }
            catch (IOException) { }
        }
    }
}
