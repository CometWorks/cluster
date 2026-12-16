using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Reflection;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// T-0369 harness: one client-bearing <c>FencedHandover</c> against a scripted relay (gateway-rs's end of the
    /// IPC socket: it acknowledges every Attach/Detach and reports target traffic on the replayed connect) and two
    /// scripted node control servers. <paramref name="respond"/> answers one node control request: a status code,
    /// or null to drop the connection without an answer (a transport failure to the gateway).
    /// </summary>
    private sealed class ScriptedHandover : IDisposable
    {
        public const ulong Client = 76561199500000023,
            Partition = 303693,
            RelaySession = 7;
        public static readonly string ClientState = new string('X', 128 * 1024) + "+&=/%?# π雪";

        /// <summary>Every node control request in arrival order: "source adopt-ready", "target commit", ...</summary>
        public readonly ConcurrentQueue<string> Calls = new();
        public readonly ConcurrentQueue<string> SwitchFrames = new();

        /// <summary>SE-2237: the routing state the Gateway pushed to gateway-rs, in order.</summary>
        public readonly ConcurrentQueue<(
            string? Link,
            bool Switching,
            bool FlushClient
        )> SessionUpdates = new();
        public string SourceEndpoint => _sourceEndpoint;
        public string TargetEndpoint => _targetEndpoint;
        public string TargetControl => _targetControl;

        /// <summary>Routing fields and decoded request bodies, in arrival order.</summary>
        public readonly ConcurrentQueue<(
            string Call,
            System.Collections.Specialized.NameValueCollection Query
        )> Requests = new();
        public readonly GatewayRegistry Registry;
        public volatile bool ClientDisconnected;

        /// <summary>SE-2235: the last grant token and transfer id each call carried (Authorization, transferId).</summary>
        public readonly ConcurrentDictionary<string, (string Token, string Transfer)> Grants =
            new();

        /// <summary>SE-2237: the crew aboard the partition; <see cref="Client"/> is the first.</summary>
        public readonly ulong[] Clients;

        /// <summary>SE-2237: the clients whose session the Gateway ended.</summary>
        public readonly ConcurrentDictionary<ulong, bool> Disconnected = new();

        /// <summary>
        /// SE-2237: the target's answer to one client's adopt-ready, by client and how often it was asked; null answers
        /// with the scripted defaults.
        /// </summary>
        public volatile Func<ulong, int, (int Status, string Body)?>? AdoptReadyFor;

        private static ulong SessionOf(ulong client) => RelaySession + (client - Client);

        /// <summary>SE-2237: the client's game goes away (gateway-rs reports its connection closed).</summary>
        public void Leave(ulong client) =>
            _relay.Send(
                RelayIpcType.ClientEvent,
                0,
                new
                {
                    clientId = client,
                    session = SessionOf(client),
                    @event = "disconnected",
                }
            );

        public static string StateOf(ulong client) =>
            client == Client ? ClientState : "view-of-" + client;

        /// <summary>T-0373: the source's /cluster/partitions answer (JSON); null answers like any other action.</summary>
        public volatile string? SourcePartitions;

        /// <summary>SE-2237: the target's answer to adopt-ready; a node that adopts on readiness says "adopted N".</summary>
        public volatile string? AdoptReadyBody;
        public volatile string? ImportFailureBody;
        private readonly string _directory = Directory
            .CreateTempSubdirectory("handover-abort-selftest-")
            .FullName;
        private readonly DirectGateway _gateway;
        private readonly ScriptedRelay _relay;
        private readonly HttpListener[] _listeners;
        private readonly string _sourceControl,
            _targetControl,
            _sourceEndpoint,
            _targetEndpoint;
        private volatile bool _stop;
        private readonly ConcurrentDictionary<ulong, string> _attachedTo = new();

        public ScriptedHandover(
            Func<string, int, int?> respond,
            Func<string, bool>? acknowledge = null,
            bool leaveDuringDetach = false,
            int clients = 1,
            int ackDelayMs = 0
        )
        {
            Clients = Enumerable.Range(0, clients).Select(i => Client + (ulong)i).ToArray();
            var adoptReadySeen = new ConcurrentDictionary<ulong, int>();
            int sourcePort = FreeTcpPort(),
                targetPort = FreeTcpPort();
            _sourceControl = "127.0.0.1:" + sourcePort;
            _targetControl = "127.0.0.1:" + targetPort;
            _sourceEndpoint = "127.0.0.1:" + FreeUdpPort();
            do _targetEndpoint = "127.0.0.1:" + FreeUdpPort();
            while (_targetEndpoint == _sourceEndpoint);
            var seen = new ConcurrentDictionary<string, int>();
            _listeners = [Serve("source", sourcePort), Serve("target", targetPort)];
            HttpListener Serve(string node, int port)
            {
                var listener = new HttpListener();
                listener.Prefixes.Add($"http://127.0.0.1:{port}/cluster/");
                listener.Start();
                new Thread(() =>
                {
                    while (listener.IsListening)
                    {
                        HttpListenerContext context;
                        try
                        {
                            context = listener.GetContext();
                        }
                        catch (Exception)
                        {
                            return;
                        }
                        string action = context.Request.Url!.AbsolutePath["/cluster/".Length..];
                        string call = node + " " + action;
                        if (
                            context.Request.Headers["Authorization"] is { } authorization
                            && authorization.StartsWith("Bearer ", StringComparison.Ordinal)
                        )
                            Grants[call] = (
                                authorization[7..],
                                context.Request.QueryString["transferId"] ?? ""
                            );
                        Calls.Enqueue(call);
                        var fields = new System.Collections.Specialized.NameValueCollection(
                            context.Request.QueryString
                        );
                        string? payload = action switch
                        {
                            "adopt" or "adopt-ready" => "state",
                            "commit" => "dropped",
                            "capture" => "clients",
                            _ => null,
                        };
                        if (payload != null)
                        {
                            if (fields[payload] != null || context.Request.RawUrl!.Length > 1024)
                            {
                                context.Response.StatusCode = 414;
                                context.Response.Close();
                                continue;
                            }
                            fields[payload] = ClusterProtocol.ControlBody.Read(context, payload);
                        }
                        if (action == "import" && fields["clients"] == "body")
                        {
                            byte[] import = ClusterProtocol.HttpListenerBodyRead.ReadAll(context);
                            using var stream = new MemoryStream(
                                import,
                                0,
                                int.Parse(fields["prepareBytes"]!)
                            );
                            using var gzip = new System.IO.Compression.GZipStream(
                                stream,
                                System.IO.Compression.CompressionMode.Decompress
                            );
                            using var reader = new StreamReader(gzip);
                            string state = reader.ReadToEnd();
                            fields["clients"] = ClusterProtocol.ControlBody.TakeCrew(ref state);
                        }
                        Requests.Enqueue((call, fields));
                        int? status = respond(
                            call,
                            seen.AddOrUpdate(call, 1, (_, count) => count + 1)
                        );
                        (int Status, string Body)? perClient =
                            call == "target adopt-ready"
                            && AdoptReadyFor is { } answer
                            && ulong.TryParse(
                                context.Request.QueryString["client"],
                                out ulong asked
                            )
                                ? answer(
                                    asked,
                                    adoptReadySeen.AddOrUpdate(asked, 1, (_, count) => count + 1)
                                )
                                : null;
                        if (perClient != null)
                            status = perClient.Value.Status;
                        if (status == null)
                        {
                            // The connection dies inside the answer: the gateway's request fails with an HttpRequestException
                            // (HttpListener.Abort alone still completes an empty 200 on this runtime).
                            try
                            {
                                context.Response.ContentLength64 = 4096;
                                context.Response.OutputStream.Write("cut"u8);
                                context.Response.OutputStream.Flush();
                            }
                            catch (Exception) { }
                            context.Response.Abort();
                            continue;
                        }
                        byte[] body =
                            perClient != null
                                ? System.Text.Encoding.UTF8.GetBytes(perClient.Value.Body)
                            : action == "capture"
                                ? CaptureBytes(
                                    context.Request.QueryString["clientless"] == "true"
                                        ? []
                                        : Clients
                                )
                            : action == "partitions"
                            && node == "source"
                            && SourcePartitions is { } partitions
                                ? System.Text.Encoding.UTF8.GetBytes(partitions)
                            : call == "target import" && ImportFailureBody is { } refusal
                                ? System.Text.Encoding.UTF8.GetBytes(refusal)
                            : call == "target adopt-ready" && AdoptReadyBody is { } adopted
                                ? System.Text.Encoding.UTF8.GetBytes(adopted)
                            : action == "tee-status" ? "{\"known\":false}"u8.ToArray()
                            : action == "status" && node == "source"
                                ? System.Text.Encoding.UTF8.GetBytes(
                                    "{\"captured\":true,\"imported\":false,\"stateVerified\":false,\"adopted\":false,"
                                        + "\"clientless\":true,\"committedGeneration\":0,\"released\":false,"
                                        + $"\"thawed\":{(Calls.Contains("source thaw") ? "true" : "false")},\"discarded\":false}}"
                                )
                            : "ok\n"u8.ToArray();
                        try
                        {
                            context.Response.StatusCode = status.Value;
                            context.Response.OutputStream.Write(body);
                            context.Response.Close();
                        }
                        catch (Exception) { }
                    }
                })
                {
                    IsBackground = true,
                    Name = "Scripted-Handover-" + node,
                }.Start();
                return listener;
            }

            string path = Path.Combine(_directory, "gateway-relay.sock");
            Environment.SetEnvironmentVariable("CLUSTER_ALLOW_TEST_ACCEPT_ALL", "true");
            var options = new GatewayOptions(
                new(IPAddress.Loopback, FreeUdpPort()),
                IPEndPoint.Parse(_sourceEndpoint),
                null,
                false,
                null,
                null,
                null,
                Path.Combine(_directory, "registry"),
                TimeSpan.FromMinutes(10),
                Admission,
                null,
                [],
                DirectFrontend: true,
                ExternalRelay: true,
                RelaySocket: path
            );
            _gateway = new DirectGateway(options);
            new Thread(() =>
            {
                try
                {
                    _gateway.Run();
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine("handover-abort gateway failed: " + e);
                }
            })
            {
                IsBackground = true,
                Name = "Gateway-Handover-Abort-Self-Test",
            }.Start();
            Registry = (GatewayRegistry)
                typeof(DirectGateway)
                    .GetField("_registry", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .GetValue(_gateway)!;
            NodeRegistration source = Registry.RegisterNode(
                Join("source", _sourceEndpoint, Guid.NewGuid()) with
                {
                    ControlEndpoint = _sourceControl,
                }
            );
            Registry.RegisterNode(
                Join("target", _targetEndpoint, Guid.NewGuid()) with
                {
                    ControlEndpoint = _targetControl,
                }
            );
            Registry.ClaimPartition(Partition, source.Node, source.Epoch, 0);

            _relay = new ScriptedRelay(path);
            _relay.OnMessage = message =>
            {
                if (message.Type == RelayIpcType.SessionUpdate)
                {
                    System.Text.Json.JsonElement update = message.Json;
                    SessionUpdates.Enqueue(
                        (
                            update.GetProperty("link").GetString(),
                            update.GetProperty("switching").GetBoolean(),
                            update.TryGetProperty("flushClient", out var flush)
                                && flush.GetBoolean()
                        )
                    );
                }
                else if (message.Type == RelayIpcType.NodeFrame)
                {
                    System.Text.Json.JsonElement frame = message.Json;
                    string kind = frame.GetProperty("kind").GetString()!,
                        endpoint = frame.GetProperty("endpoint").GetString()!;
                    if (kind is not ("attach" or "detach"))
                        return;
                    string action = (endpoint == _sourceEndpoint ? "source " : "target ") + kind;
                    ulong frameClient = frame.GetProperty("clientId").GetUInt64();
                    SwitchFrames.Enqueue(action);
                    if (
                        leaveDuringDetach
                        && action == "source detach"
                        && SwitchFrames.Contains("source attach")
                    )
                    {
                        _relay!.Send(
                            RelayIpcType.ClientEvent,
                            0,
                            new
                            {
                                clientId = frameClient,
                                session = SessionOf(frameClient),
                                @event = "disconnected",
                            }
                        );
                        return;
                    }
                    if (acknowledge?.Invoke(action) == false)
                        return;
                    if (kind == "attach")
                        _attachedTo[frameClient] = endpoint;
                    void SendAck() =>
                        _relay!.Send(
                            RelayIpcType.NodeControl,
                            0,
                            new
                            {
                                clientId = frameClient,
                                session = SessionOf(frameClient),
                                endpoint,
                                kind = kind + "Ack",
                            }
                        );
                    // SE-2199: a node link with a round trip (a relay-ingress client over a delayed region link).
                    if (ackDelayMs > 0)
                        _ = Task.Delay(ackDelayMs).ContinueWith(_ => SendAck());
                    else
                        SendAck();
                }
                // gateway-rs replays the client's connect to the link it is now on; the node's first answer is the target traffic.
                else if (message.Type == RelayIpcType.ReplayConnect)
                {
                    ulong replayed = message.Json.GetProperty("clientId").GetUInt64();
                    _relay!.Send(
                        RelayIpcType.ClientEvent,
                        0,
                        new
                        {
                            clientId = replayed,
                            session = SessionOf(replayed),
                            @event = "targetReady",
                            detail = _attachedTo.GetValueOrDefault(replayed, ""),
                        }
                    );
                }
                else if (message.Type == RelayIpcType.Disconnect)
                {
                    ulong ended = message.Json.GetProperty("clientId").GetUInt64();
                    Disconnected[ended] = true;
                    if (ended == Client)
                        ClientDisconnected = true;
                }
            };
            _relay.Read(RelayIpcType.Config);
            foreach (ulong client in Clients)
            {
                ulong session = SessionOf(client);
                uint correlation = 0x900 + (uint)(client - Client);
                _relay.Send(
                    RelayIpcType.JoinRequest,
                    correlation,
                    new
                    {
                        clientId = client,
                        session,
                        service = "DirectTransport",
                        name = "Pilot-" + (client % 1000),
                        remote = "127.0.0.1:" + (1 + client - Client),
                    }
                );
                Assert(
                    _relay
                        .Read(RelayIpcType.JoinAnswer, m => m.Correlation == correlation)
                        .Json.GetProperty("decision")
                        .GetString() == "accept"
                );
                _relay.Send(
                    RelayIpcType.ClientMessage,
                    0,
                    new
                    {
                        clientId = client,
                        session,
                        messageId = 14,
                        channel = 2,
                        packet = Convert.ToBase64String(ClientConnectedFixture),
                    }
                );
                _relay.Read(
                    RelayIpcType.SessionUpdate,
                    m =>
                        m.Json.GetProperty("clientId").GetUInt64() == client
                        && m.Json.TryGetProperty(
                            "attached",
                            out System.Text.Json.JsonElement attached
                        )
                        && attached.ValueKind == System.Text.Json.JsonValueKind.True
                );
            }
            new Thread(() =>
            {
                while (!_stop)
                    try
                    {
                        _relay.Read(ushort.MaxValue);
                    }
                    catch (Exception) { }
            })
            {
                IsBackground = true,
                Name = "Scripted-Handover-Relay",
            }.Start();
        }

        /// <param name="clients">T-0354b: a clientless capture carries no client state.</param>
        private static byte[] CaptureBytes(ulong[] clients)
        {
            using MemoryStream stream = new();
            using (BinaryWriter writer = new(stream, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                byte[][] states = clients
                    .Select(client => System.Text.Encoding.UTF8.GetBytes(StateOf(client)))
                    .ToArray();
                writer.Write(-1);
                writer.Write(2);
                writer.Write(clients.Length);
                for (int i = 0; i < clients.Length; i++)
                {
                    writer.Write(clients[i]);
                    writer.Write(states[i].Length);
                }
                writer.Write(0);
                writer.Write(2);
                foreach (byte[] state in states)
                    writer.Write(state);
                writer.Write(new byte[] { 4, 5 });
            }
            return stream.ToArray();
        }

        /// <summary>Runs the client-bearing handover source -> target; returns its failure, or null when it committed.</summary>
        public Exception? Handover() => Handover(Partition, null);

        public void UnfencedHandover()
        {
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
            var sessions = (IDictionary)
                typeof(DirectGateway).GetField("_clients", flags)!.GetValue(_gateway)!;
            var move = (Task)
                typeof(DirectGateway)
                    .GetMethod("UnfencedHandover", flags)!
                    .Invoke(
                        _gateway,
                        [
                            sessions[Client],
                            _sourceControl,
                            _targetControl,
                            IPEndPoint.Parse(_targetEndpoint),
                            Partition,
                        ]
                    )!;
            move.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
        }

        /// <summary>
        /// T-0354b: the client-bearing handover of <paramref name="partition"/>, and with <paramref name="delay"/> set as a
        /// requested move does it (DirectGateway.WhenRegistryApplied, its waits replaced by <paramref name="delay"/>).
        /// </summary>
        public Exception? Handover(
            ulong partition,
            Func<TimeSpan, Task>? delay,
            TimeSpan? readinessBudget = null
        )
        {
            const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
            var all = (IDictionary)
                typeof(DirectGateway).GetField("_clients", Private)!.GetValue(_gateway)!;
            object[] crew = Clients
                .Select(client =>
                    all[client]
                    ?? throw new InvalidOperationException(
                        "self-test: client " + client + " has no gateway session"
                    )
                )
                .ToArray();
            Array sessions = Array.CreateInstance(crew[0].GetType(), crew.Length);
            for (int i = 0; i < crew.Length; i++)
                sessions.SetValue(crew[i], i);
            Task Once() =>
                (Task)
                    typeof(DirectGateway)
                        .GetMethod("FencedHandover", Private)!
                        .Invoke(
                            _gateway,
                            [
                                sessions,
                                _sourceControl,
                                _targetControl,
                                IPEndPoint.Parse(_targetEndpoint),
                                partition,
                                false,
                                readinessBudget,
                            ]
                        )!;
            return Wait(
                delay == null ? Once() : DirectGateway.WhenRegistryApplied(partition, Once, delay)
            );
        }

        /// <summary>T-0354b: the clientless handover of <paramref name="partition"/>, plain or as a requested move (see <see cref="Handover(ulong, Func{TimeSpan, Task}?)"/>).</summary>
        public Exception? Clientless(ulong partition, Func<TimeSpan, Task>? delay)
        {
            const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
            Task Once() =>
                (Task)
                    typeof(DirectGateway)
                        .GetMethod("FencedClientlessHandover", Private)!
                        .Invoke(
                            _gateway,
                            [
                                _sourceControl,
                                _targetControl,
                                IPEndPoint.Parse(_targetEndpoint),
                                partition,
                                false,
                                false,
                            ]
                        )!;
            return Wait(
                delay == null ? Once() : DirectGateway.WhenRegistryApplied(partition, Once, delay)
            );
        }

        private static Exception? Wait(Task handover)
        {
            try
            {
                if (!handover.Wait(TimeSpan.FromSeconds(60)))
                    throw new TimeoutException("self-test: the handover did not finish in 60 s");
                return null;
            }
            catch (AggregateException e)
            {
                return e.InnerExceptions.Count == 1 ? e.InnerException : e;
            }
        }

        /// <summary>
        /// T-0373: closes the source in the registry and runs the automatic pass's drain catch-up (DrainClosedNodes) with
        /// the target as the only serving node; the client counts as world-ready and settled. Returns what escaped it.
        /// </summary>
        public Exception? DrainClosedSource()
        {
            const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
            object session =
                (
                    (IDictionary)
                        typeof(DirectGateway).GetField("_clients", Private)!.GetValue(_gateway)!
                )[Client]
                ?? throw new InvalidOperationException(
                    "self-test: the client has no gateway session"
                );
            session
                .GetType()
                .GetField("WorldReadyAt")!
                .SetValue(session, DateTimeOffset.UtcNow.AddMinutes(-1));
            session.GetType().GetField("WorldReady")!.SetValue(session, true);
            NodeRegistration source = Registry.Nodes().Single(x => x.Node == "source"),
                target = Registry.Nodes().Single(x => x.Node == "target");
            Registry.CloseNode(source.Node, source.Epoch);
            Type servedType = typeof(DirectGateway).GetNestedType(
                "ServedNode",
                BindingFlags.NonPublic
            )!;
            object served = Activator.CreateInstance(
                servedType,
                target.Node,
                target.Epoch,
                _targetControl,
                IPEndPoint.Parse(_targetEndpoint)
            )!;
            Type pair = typeof(ValueTuple<,>).MakeGenericType(servedType, typeof(PartitionReport));
            Array active = Array.CreateInstance(pair, 1);
            active.SetValue(
                Activator.CreateInstance(pair, served, new PartitionReport(3000, 100, [], 0)),
                0
            );
            try
            {
                typeof(DirectGateway)
                    .GetMethod("DrainClosedNodes", Private)!
                    .Invoke(_gateway, [active]);
                return null;
            }
            catch (TargetInvocationException e)
            {
                return e.InnerException;
            }
        }

        public string Owner => Registry.GetPartitionOwner(Partition).Node ?? "none";

        public int Count(string call) => Calls.Count(x => x == call);

        /// <summary>SE-2199: sends the node's ack of a frame the acknowledge callback held back ("target attach", ...).</summary>
        public void Acknowledge(string action)
        {
            string endpoint = action.StartsWith("source ", StringComparison.Ordinal)
                ? _sourceEndpoint
                : _targetEndpoint;
            string kind = action[(action.IndexOf(' ') + 1)..];
            if (kind == "attach")
                _attachedTo[Client] = endpoint;
            _relay.Send(
                RelayIpcType.NodeControl,
                0,
                new
                {
                    clientId = Client,
                    session = RelaySession,
                    endpoint,
                    kind = kind + "Ack",
                }
            );
        }

        /// <summary>SE-2199: where the Gateway has the client: its link, attached link and pending attach or detach.</summary>
        public string Binding()
        {
            const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
            object session = (
                (IDictionary)
                    typeof(DirectGateway).GetField("_clients", Private)!.GetValue(_gateway)!
            )[Client]!;
            string Of(string member) =>
                (
                    session.GetType().GetField(member)?.GetValue(session)
                    ?? session.GetType().GetProperty(member)?.GetValue(session)
                )
                    is { } link
                    ? link.GetType().GetField("Endpoint")!.GetValue(link)!.ToString()
                    == _targetEndpoint
                        ? "target"
                        : "source"
                    : "none";
            return $"link={Of("Link")} attached={Of("AttachedLink")} attaching={Of("AttachingLink")} detaching={Of("DetachingLink")}";
        }

        /// <summary>SE-2199: the Gateway's stale target bindings still open, as client ids.</summary>
        public int StaleTargetBindings()
        {
            var all = (IDictionary)
                typeof(DirectGateway)
                    .GetField(
                        "_staleTargetClients",
                        BindingFlags.NonPublic | BindingFlags.Instance
                    )!
                    .GetValue(_gateway)!;
            int count = 0;
            foreach (object perTarget in all.Values)
                count += ((ICollection)perTarget).Count;
            return count;
        }

        /// <summary>SE-2235: gateway-rs reports the target's node link down or up again.</summary>
        public void TargetLink(bool connected) =>
            _relay.Send(
                RelayIpcType.LinkState,
                0,
                new
                {
                    endpoint = _targetEndpoint,
                    connected,
                    reason = "self-test cut",
                }
            );

        /// <summary>SE-2235: the target node restarts and joins the Registry with a new epoch.</summary>
        public void RejoinTarget() =>
            Registry.RegisterNode(
                Join("target", _targetEndpoint, Guid.NewGuid()) with
                {
                    ControlEndpoint = _targetControl,
                }
            );

        /// <summary>SE-2235: one reconciliation pass over every open handover record.</summary>
        public DirectGateway Gateway => _gateway;

        /// <summary>SE-2235: what the held-partition seam was told, in order.</summary>
        public List<(ulong Partition, bool Held)> HeldNotices()
        {
            var notices = new List<(ulong, bool)>();
            _gateway.HeldPartitionChanged = (p, h) =>
            {
                lock (notices)
                    notices.Add((p, h));
                SourceAdoptsAtNotice.Enqueue(Count("source adopt"));
                ReachedAtNotice.Enqueue(_gateway.HeldLineReachesForTest(Client));
            };
            return notices;
        }

        /// <summary>SE-2199: how many re-adopts the source had been asked for when each held notice went out.</summary>
        public readonly ConcurrentQueue<int> SourceAdoptsAtNotice = new();

        /// <summary>SE-2199: whether each held notice's line would have reached the client right away.</summary>
        public readonly ConcurrentQueue<bool> ReachedAtNotice = new();

        public void Reconcile() =>
            (
                (Task)
                    typeof(DirectGateway)
                        .GetMethod(
                            "ReconcileHandovers",
                            BindingFlags.NonPublic | BindingFlags.Instance
                        )!
                        .Invoke(_gateway, null)!
            ).Wait();

        /// <summary>
        /// SE-2235: what the target node does with an import's grant before it touches the body
        /// (ClusterControlServer.RequireRegistryGrant). Throws RegistryConflictException when the Registry refuses it.
        /// </summary>
        public void PresentImportGrant(ulong partition)
        {
            (string token, string transfer) = Grants["target import"];
            NodeRegistration target = Registry.Nodes().Single(n => n.Node == "target");
            Registry.ValidateGrant(
                new GrantValidation(
                    token,
                    "handover",
                    transfer,
                    partition,
                    Registry.GetPartitionOwner(partition).Generation,
                    0,
                    target.Node,
                    target.Epoch
                )
            );
        }

        public int IndexOf(string call) => Calls.ToList().IndexOf(call);

        public void Dispose()
        {
            _stop = true;
            try
            {
                _gateway.Stop();
            }
            catch (Exception) { }
            foreach (HttpListener listener in _listeners)
                try
                {
                    listener.Close();
                }
                catch (Exception) { }
            _relay.Dispose();
            _gateway.Dispose();
            Environment.SetEnvironmentVariable("CLUSTER_ALLOW_TEST_ACCEPT_ALL", null);
            try
            {
                Directory.Delete(_directory, recursive: true);
            }
            catch (IOException) { }
        }
    }

    private static void TestHandoverImportRejectionReports()
    {
        const string mismatch =
            "System.IO.InvalidDataException: Frozen source and imported target object builders differ; "
            + "residuals=1 residual-signature=0123456789abcdef residual-entities=42";
        const string blocked = "handover_import_blocked";
        const string failed = "handover_failure";
        const ulong clientlessPartition = 42;
        bool failDiscard = false;
        using var scripted = new ScriptedHandover(
            (call, _) =>
                call == "target import" || call == "target discard" && failDiscard ? 500 : 200
        );
        NodeRegistration source = scripted.Registry.Nodes().Single(n => n.Node == "source");
        scripted.Registry.ClaimPartition(clientlessPartition, source.Node, source.Epoch, 0);
        scripted.SourcePartitions = """{"partitions":[{"id":42,"clients":[],"memberCount":1}]}""";
        string directory = Directory.CreateTempSubdirectory("handover-import-reports-").FullName;
        string? previousDirectory = Environment.GetEnvironmentVariable("ERROR_REPORTING_DIRECTORY");
        try
        {
            Environment.SetEnvironmentVariable("ERROR_REPORTING_DIRECTORY", directory);
            scripted.ImportFailureBody = mismatch;
            foreach (ulong partition in new[] { ScriptedHandover.Partition, clientlessPartition })
            {
                int reports = Reports(blocked).Length;
                var before = scripted.Registry.GetPartitionOwner(partition) with { };
                int attempts = GatewayRegistry.HandoverValidationAborts;
                for (int n = 1; n <= attempts + 1; n++)
                {
                    Exception? error = Run(partition);
                    Assert(
                        error
                            is DirectGateway.HandoverImportException
                            {
                                Signature: "0123456789abcdef"
                            }
                    );
                    Assert(scripted.Registry.HandoverScheduleBlocked(partition) == (n >= attempts));
                    Assert(Reports(blocked).Length == reports + (n >= attempts ? 1 : 0));
                }
                var after = scripted.Registry.GetPartitionOwner(partition);
                Assert(
                    after.Node == before.Node
                        && after.Epoch == before.Epoch
                        && after.Generation == before.Generation
                );
                Assert(scripted.Registry.Incomplete().Length == 0);
            }
            Assert(Reports(failed).Length == 0);
            Assert(
                Reports(blocked)
                    .All(r =>
                        r.GetProperty("message").GetString()!.Contains("HTTP 500")
                        && r.GetProperty("message")
                            .GetString()!
                            .Contains("residual-signature=0123456789abcdef")
                        && r.GetProperty("exception").ValueKind
                            == System.Text.Json.JsonValueKind.Null
                    )
            );
            int imports = scripted.Count("target import");
            int attemptsTotal = 2 * (GatewayRegistry.HandoverValidationAborts + 1);
            Assert(
                imports == attemptsTotal
                    && scripted.Count("source capture") == imports
                    && scripted.Count("target discard") == imports
                    && scripted.Count("source thaw") == imports
                    && scripted.Count("target commit") == 0
                    && scripted.Count("source release") == 0
                    && !scripted.ClientDisconnected
            );

            scripted.ImportFailureBody = "System.IO.IOException: unexpected import failure";
            Assert(
                Run(clientlessPartition)
                    is DirectGateway.HandoverImportException { Signature: null }
            );
            Assert(
                Reports(failed)
                    .Single()
                    .GetProperty("exception")
                    .GetString()!
                    .Contains("unexpected import failure")
            );
            Assert(
                scripted
                    .Registry.HandoverBlocks()
                    .Single(b => b.Partition == clientlessPartition)
                    .Attempts
                    == GatewayRegistry.HandoverValidationAborts + 1
            );

            scripted.ImportFailureBody = mismatch;
            failDiscard = true;
            Assert(Run(clientlessPartition) is AggregateException);
            Assert(
                Reports(failed)
                    .Any(r =>
                        r.GetProperty("exception").GetString()!.Contains("AggregateException")
                    )
            );
            Assert(Reports(blocked).Length == 2 && scripted.Registry.Incomplete().Length == 1);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ERROR_REPORTING_DIRECTORY", previousDirectory);
            Directory.Delete(directory, recursive: true);
        }

        Exception? Run(ulong partition) =>
            partition == clientlessPartition
                ? scripted.Clientless(partition, null)
                : scripted.Handover();

        System.Text.Json.JsonElement[] Reports(string kind) =>
            Directory
                .GetFiles(directory, "*.json")
                .Select(path =>
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(path));
                    return doc.RootElement.Clone();
                })
                .Where(report => report.GetProperty("kind").GetString() == kind)
                .ToArray();
    }

    /// <summary>
    /// T-0369 defect A (2026-10-02 00:05:08, transfer 8b6dd7a7): the adopt-ready poll retried a non-success answer
    /// but let a transport failure escape, so one failed POST aborted a handover whose client was already switched
    /// to the target. Here the connection of the first adopt-ready, of the first adopt and of the first tee-status
    /// request dies: the handover must still commit.
    /// </summary>
    /// <summary>
    /// SE-2237 (the Quasar real-client rig, package p): the target falls silent while its node link stays up (docker pause:
    /// the first seconds of a real region-link cut). Its attach ack never comes, so the switch that runs during the import
    /// never completes, and the abort used to end the client's session ("after an unconfirmed handover switch"). The
    /// target never got CLIENT_CONNECTED, so the client goes back to its source and is re-adopted there like a client
    /// whose switch completed. At each point where the target can fall silent: before it claims the import, between the
    /// claim and the import's answer, and after "imported" before adopt-ready. Each time the client keeps its session, is
    /// on one backend at every instant, and moves again once the target answers. Joined with SE-2235, a target that
    /// claimed the import holds the source: the seam reports the hold (paused line) and its release (resumed line).
    /// </summary>
    private static void TestHandoverSilentTargetKeepsClient()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("handover-silent-target-keeps-client: " + what);
        }
        const BindingFlags Any =
            BindingFlags.NonPublic
            | BindingFlags.Public
            | BindingFlags.Instance
            | BindingFlags.Static;
        // SE-2235's held-source seam and reconciliation exist only where both stacks are joined.
        FieldInfo? seam = typeof(DirectGateway).GetField("HeldPartitionChanged", Any);
        FieldInfo? cap = typeof(DirectGateway).GetField("HeldSourceCapOverride", Any);
        DirectGateway.SwitchTimeoutOverride = TimeSpan.FromSeconds(1);
        try
        {
            foreach (string point in new[] { "before-claim", "claimed", "imported" })
            {
                bool silent = true;
                ScriptedHandover? scripted = null;
                using (
                    scripted = new ScriptedHandover(
                        (call, _) =>
                        {
                            // Back, the target answers its status probe with an unknown transfer: reachable, so
                            // reconciliation aborts the open record there.
                            if (
                                // On this branch alone the scripted source answers its status with "ok", which is
                                // no status; SE-2235's harness scripts one.
                                call == "source status"
                                    && seam == null
                                || !Volatile.Read(ref silent) && call == "target status"
                            )
                                return 404;
                            if (!Volatile.Read(ref silent))
                                return 200;
                            if (!call.StartsWith("target ", StringComparison.Ordinal))
                                return 200;
                            if (call != "target import")
                                return null;
                            if (point == "before-claim")
                                return null;
                            // SE-2235's harness presents the grant as the target's import would (the claim).
                            typeof(ScriptedHandover)
                                .GetMethod("PresentImportGrant", Any)
                                ?.Invoke(scripted, [ScriptedHandover.Partition]);
                            return point == "claimed" ? null : 200;
                        },
                        acknowledge: action =>
                            !(Volatile.Read(ref silent) && action == "target attach")
                    )
                )
                {
                    DirectGateway gateway = (DirectGateway)
                        typeof(ScriptedHandover).GetField("_gateway", Any)!.GetValue(scripted)!;
                    var notices = new List<(ulong Partition, bool Held)>();
                    seam?.SetValue(
                        gateway,
                        (Action<ulong, bool>)(
                            (p, h) =>
                            {
                                lock (notices)
                                    notices.Add((p, h));
                            }
                        )
                    );
                    Exception? failure = scripted.Handover();
                    string[] frames = [.. scripted.SwitchFrames];
                    Console.WriteLine(
                        $"handover-silent-target-keeps-client: {point}: failure={failure?.GetType().Name ?? "none"} owner={scripted.Owner} "
                            + $"disconnected={scripted.ClientDisconnected} notices=[{string.Join(", ", notices)}] frames=[{string.Join(", ", frames)}] "
                            + $"calls=[{string.Join(", ", scripted.Calls)}]"
                    );
                    Check(failure != null, point + ": the handover did not fail");
                    Check(!scripted.ClientDisconnected, point + ": the client's session was ended");
                    Check(
                        scripted.Owner == "source",
                        point + ": the partition is owned by " + scripted.Owner
                    );
                    Check(
                        scripted.Count("source adopt") == 1,
                        point + ": the source did not re-adopt the client"
                    );
                    // One backend at every instant: the source is attached again only after the target was detached.
                    int toTarget = Array.LastIndexOf(frames, "target attach");
                    int detached =
                        toTarget < 0 ? -1 : Array.IndexOf(frames, "target detach", toTarget);
                    // SE-2443: an import that fails at once cancels the switch before "target attach"; the client
                    // then never left the source, and any source detach was followed by a source attach.
                    Check(
                        toTarget < 0
                            ? Array.LastIndexOf(frames, "source detach")
                                <= Array.LastIndexOf(frames, "source attach")
                            : detached > toTarget
                                && Array.LastIndexOf(frames, "source attach") > detached,
                        point
                            + ": the client was attached to the source before it was detached from the target: "
                            + string.Join(", ", frames)
                    );
                    if (seam != null && point != "before-claim")
                    {
                        // Joined with SE-2235: the target claimed the import, so the source holds until the cap.
                        Check(
                            notices.SequenceEqual([(ScriptedHandover.Partition, true)]),
                            point
                                + ": the hold was not reported (paused line): "
                                + string.Join(", ", notices)
                        );
                        cap!.SetValue(null, TimeSpan.FromSeconds(1));
                        try
                        {
                            Thread.Sleep(1200);
                            for (int pass = 0; pass < 2; pass++)
                                (
                                    (Task)
                                        typeof(DirectGateway)
                                            .GetMethod("ReconcileHandovers", Any)!
                                            .Invoke(gateway, null)!
                                ).Wait();
                        }
                        finally
                        {
                            cap.SetValue(null, null);
                        }
                        Check(
                            notices.SequenceEqual([
                                (ScriptedHandover.Partition, true),
                                (ScriptedHandover.Partition, false),
                            ]),
                            point
                                + ": the release was not reported (resumed line): "
                                + string.Join(", ", notices)
                        );
                        // The cap declared the silent target dead; it comes back as a new epoch.
                        scripted.Registry.RegisterNode(
                            Join("target", scripted.TargetEndpoint, Guid.NewGuid()) with
                            {
                                ControlEndpoint = scripted.TargetControl,
                            }
                        );
                    }
                    // The target answers again; reconciliation settles a record the abort could not close (the discard
                    // went unanswered).
                    Volatile.Write(ref silent, false);
                    for (
                        int pass = 0;
                        pass < 3 && scripted.Registry.Incomplete().Length != 0;
                        pass++
                    )
                        (
                            (Task)
                                typeof(DirectGateway)
                                    .GetMethod("ReconcileHandovers", Any)!
                                    .Invoke(gateway, null)!
                        ).Wait();
                    Check(
                        scripted.Registry.Incomplete().Length == 0,
                        point + ": the handover was left open"
                    );
                    Check(scripted.Count("source thaw") >= 1, point + ": the source did not thaw");
                    Check(
                        !scripted.ClientDisconnected,
                        point + ": the client's session ended after the rollback"
                    );

                    // The client moves.
                    int before = scripted.SwitchFrames.Count;
                    Exception? again = scripted.Handover();
                    string[] moved = [.. scripted.SwitchFrames.Skip(before)];
                    Check(
                        again == null,
                        point + ": the client could not move again: " + again?.Message
                    );
                    Check(
                        scripted.Owner == "target",
                        point + ": owned by " + scripted.Owner + " after moving again"
                    );
                    Check(
                        !scripted.ClientDisconnected,
                        point + ": the session ended on moving again"
                    );
                    Check(
                        moved.Length >= 2
                            && moved[0] == "source detach"
                            && moved[1] == "target attach",
                        point
                            + ": moving again did not detach before attaching: "
                            + string.Join(", ", moved)
                    );
                }
            }
        }
        finally
        {
            DirectGateway.SwitchTimeoutOverride = null;
        }
    }

    /// <summary>
    /// SE-2237 (the join review, items 2 and 4): the client's binding now moves to the target while it imports, so a
    /// failed import has a switched client to bring back. The import fails after the switch completed, on a slow link
    /// (every source answer takes 300 ms). The client goes back to the source, which re-adopts it with the view captured
    /// before the import (the record the rollback reads is the pre-import one), and its session is kept. The client's
    /// own packets stay held for the whole handover (switching) and are flushed to the source only after the re-adopt.
    /// </summary>
    private static void TestHandoverImportFailureReadopts()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("handover-import-failure-readopts: " + what);
        }
        using var scripted = new ScriptedHandover(
            (call, _) =>
            {
                if (call == "target import")
                {
                    // The switch finishes while the target imports.
                    Thread.Sleep(500);
                    return 500;
                }
                if (call.StartsWith("source ", StringComparison.Ordinal))
                    Thread.Sleep(300);
                return 200;
            }
        );
        Exception? failure = scripted.Handover();
        string[] frames = [.. scripted.SwitchFrames];
        Console.WriteLine(
            $"handover-import-failure-readopts: failure={failure?.GetType().Name ?? "none"} owner={scripted.Owner} "
                + $"disconnected={scripted.ClientDisconnected} frames=[{string.Join(", ", frames)}] "
                + $"calls=[{string.Join(", ", scripted.Calls)}]"
        );
        Check(failure != null, "the handover did not fail");
        Check(scripted.Owner == "source", "the partition is owned by " + scripted.Owner);
        Check(
            Array.IndexOf(frames, "target attach") >= 0,
            "the client was not switched to the target during the import (nothing to roll back)"
        );
        Check(!scripted.ClientDisconnected, "the client's session was ended");
        Check(
            scripted.Count("source adopt") == 1
                && scripted.IndexOf("source adopt") < scripted.IndexOf("source thaw"),
            "the source did not re-adopt the client before it thawed"
        );
        foreach (
            var (call, query) in scripted.Requests.Where(x =>
                x.Call is "source adopt-ready" or "source adopt"
            )
        )
            Check(
                query["state"] == ScriptedHandover.ClientState,
                call + " did not carry the view captured before the import"
            );
        // The client's packets were held while it switched (gateway-rs forwards only when not switching) and released
        // towards the source after the re-adopt: never routable to the target.
        var updates = scripted.SessionUpdates.ToArray();
        Check(
            updates.Where(x => x.Link == scripted.TargetEndpoint).All(x => x.Switching),
            "the client's packets were routable to the target during the handover: "
                + string.Join(
                    " | ",
                    updates.Select(x => $"{x.Link} sw={x.Switching} flush={x.FlushClient}")
                )
        );
        int flush = Array.FindLastIndex(updates, x => x.FlushClient);
        Check(
            flush >= 0
                && updates[flush].Link == scripted.SourceEndpoint
                && !updates[flush].Switching,
            "the held client packets were not flushed to the source: "
                + string.Join(
                    " | ",
                    updates.Select(x => $"{x.Link} sw={x.Switching} flush={x.FlushClient}")
                )
        );
    }

    private static void TestUnfencedHandover()
    {
        using var scripted = new ScriptedHandover((_, _) => 200);
        scripted.UnfencedHandover();
        var requests = scripted.Requests.ToArray();
        Assert(
            requests
                .Select(r => r.Call)
                .SequenceEqual(["source capture", "target import", "target adopt", "source remove"])
        );
        string client = ScriptedHandover.Client.ToString(
            System.Globalization.CultureInfo.InvariantCulture
        );
        Assert(requests[0].Query["clients"] == client);
        Assert(
            requests[1].Query["clients"] == client && requests[1].Query["prepareEncoding"] == "gzip"
        );
        Assert(requests[2].Query["state"] == ScriptedHandover.StateOf(ScriptedHandover.Client));
    }

    /// <summary>
    /// SE-2237: the Gateway asks the target once per client to adopt it when it is ready (adopt=true, waitMs), and a
    /// target that answers "adopted" gets no separate adopt: across a region link the poll and the adopt were about
    /// three round trips. The binding moves while the target imports, and the connect replay waits for the import.
    /// </summary>
    private static void TestHandoverAdoptOnReady()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("handover-adopt-on-ready: " + what);
        }
        using var scripted = new ScriptedHandover((_, _) => 200)
        {
            AdoptReadyBody = "adopted 3 replicables\n",
        };
        Exception? failure = scripted.Handover();
        Console.WriteLine(
            $"handover-adopt-on-ready: failure={failure?.GetType().Name ?? "none"} calls=[{string.Join(", ", scripted.Calls)}]"
        );
        Check(failure == null, "the handover failed: " + failure?.Message);
        Check(scripted.Owner == "target", "the partition is owned by " + scripted.Owner);
        Check(
            scripted.Count("target adopt-ready") == 1 && scripted.Count("target adopt") == 0,
            "the target was asked again or separately to adopt"
        );
        var request = scripted.Requests.Single(x => x.Call == "target adopt-ready").Query;
        Check(
            request["adopt"] == "true"
                && long.TryParse(request["waitMs"], out long wait)
                && wait > 0,
            "adopt-ready did not ask the target to adopt on readiness"
        );
        Check(
            scripted.IndexOf("target import") < scripted.IndexOf("target adopt-ready"),
            "the adoption was asked for before the import"
        );
    }

    /// <summary>
    /// SE-2237 (P3-HND-CREW): a crew of two and of four clients in one partition. Every client gets its own adopt-ready
    /// call. When one of them is never ready on the target, the others, already adopted there, keep their sessions: the
    /// handover commits with them and only the refused client is disconnected. When none is adopted, the handover rolls
    /// back and every client is re-adopted on the source.
    /// </summary>
    private static void TestHandoverCrewAdopts()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("handover-crew-adopts: " + what);
        }
        foreach (int crew in new[] { 2, 4 })
        foreach (string mode in new[] { "all", "one-refused", "one-leaves", "none" })
        {
            using var scripted = new ScriptedHandover((_, _) => 200, clients: crew)
            {
                AdoptReadyBody = "adopted 3 replicables\n",
            };
            ulong refused = scripted.Clients[1];
            if (mode != "all")
                scripted.AdoptReadyFor = (client, nth) =>
                {
                    if (mode != "none" && client != refused)
                        return null;
                    if (mode == "one-leaves" && nth == 1)
                        scripted.Leave(client);
                    return (503, "not ready: Transferred character entity is not ready\n");
                };
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            Exception? failure = scripted.Handover(
                ScriptedHandover.Partition,
                null,
                // A client that left is not waited for: the budget is long enough to tell.
                TimeSpan.FromSeconds(mode == "one-leaves" ? 20 : 2)
            );
            elapsed.Stop();
            string[] askedTarget = scripted
                .Requests.Where(x => x.Call == "target adopt-ready")
                .Select(x => x.Query["client"]!)
                .Distinct()
                .ToArray();
            string[] readopted = scripted
                .Requests.Where(x => x.Call == "source adopt-ready" || x.Call == "source adopt")
                .Select(x => x.Query["client"]!)
                .Distinct()
                .ToArray();
            string label = $"{crew} clients, {mode}";
            foreach (string call in new[] { "source capture", "target import" })
                Check(
                    scripted.Requests.First(x => x.Call == call).Query["clients"]
                        == string.Join(",", scripted.Clients),
                    label + ": wrong crew on " + call
                );
            if (mode == "one-leaves")
                Check(
                    elapsed.Elapsed < TimeSpan.FromSeconds(10),
                    label + ": the Gateway waited for the client that left: " + elapsed.Elapsed
                );
            Console.WriteLine(
                $"handover-crew-adopts: {label}: failure={failure?.GetType().Name ?? "none"} owner={scripted.Owner} "
                    + $"disconnected=[{string.Join(", ", scripted.Disconnected.Keys)}] target=[{string.Join(", ", askedTarget)}] "
                    + $"source=[{string.Join(", ", readopted)}] message={failure?.Message}"
            );
            Check(
                askedTarget.Length == crew,
                label + ": not every client was asked to adopt on the target"
            );
            foreach (ulong client in scripted.Clients)
                Check(
                    scripted.Requests.Any(x =>
                        x.Call == "target adopt-ready"
                        && x.Query["client"] == client.ToString()
                        && x.Query["state"] == ScriptedHandover.StateOf(client)
                        && x.Query["adopt"] == "true"
                    ),
                    label + ": client " + client + " was not asked with its own view"
                );
            if (mode == "none")
            {
                Check(failure is TimeoutException, label + ": the handover did not time out");
                Check(
                    failure!.Message.Contains("Transferred character entity is not ready"),
                    label + ": the timeout does not say why: " + failure.Message
                );
                Check(scripted.Owner == "source", label + ": owner " + scripted.Owner);
                Check(scripted.Disconnected.IsEmpty, label + ": a client's session was ended");
                Check(
                    readopted.Length == crew,
                    label + ": not every client was re-adopted on the source"
                );
                continue;
            }
            Check(failure == null, label + ": the handover failed: " + failure?.Message);
            Check(scripted.Owner == "target", label + ": owner " + scripted.Owner);
            foreach (
                ulong client in scripted.Clients.Where(x => mode != "one-leaves" || x != refused)
            )
                Check(
                    scripted.Disconnected.ContainsKey(client)
                        == (mode == "one-refused" && client == refused),
                    label
                        + ": client "
                        + client
                        + (scripted.Disconnected.ContainsKey(client) ? " was" : " was not")
                        + " disconnected"
                );
            Check(
                scripted.Count("target adopt") == 0,
                label + ": a client adopted on readiness was asked to adopt again"
            );
            // The target's commit waits for every rider it adopted; the gateway names the one it dropped.
            string? dropped = scripted.Requests.Single(x => x.Call == "target commit").Query[
                "dropped"
            ];
            Check(
                mode == "all" ? dropped == null : dropped == refused.ToString(),
                label + ": the commit named dropped=" + (dropped ?? "(none)")
            );
        }
    }

    /// <summary>
    /// SE-2237: a remote source gzips its capture answer when the Gateway asks (encoding=gzip) and says so in
    /// X-Capture-Encoding; the Gateway parses the same capture either way, and a plain answer (an older node) as is.
    /// </summary>
    private static void TestCaptureGzip()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("capture-gzip: " + what);
        }
        ulong[] crew = [ScriptedHandover.Client, ScriptedHandover.Client + 1];
        byte[] plain = (byte[])
            typeof(ScriptedHandover)
                .GetMethod("CaptureBytes", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, [crew])!;
        using var buffer = new MemoryStream();
        using (
            var gzip = new System.IO.Compression.GZipStream(
                buffer,
                System.IO.Compression.CompressionLevel.Fastest,
                leaveOpen: true
            )
        )
            gzip.Write(plain);
        using var zipped = new HttpResponseMessage(HttpStatusCode.OK);
        zipped.Headers.Add("X-Capture-Encoding", "gzip");
        using var raw = new HttpResponseMessage(HttpStatusCode.OK);
        HandoverCapture a = HandoverCapture.Parse(
                DirectGateway.CaptureBody(zipped, buffer.ToArray())
            ),
            b = HandoverCapture.Parse(DirectGateway.CaptureBody(raw, plain));
        foreach (HandoverCapture capture in new[] { a, b })
            Check(
                crew.All(client => capture.StateFor(client) == ScriptedHandover.StateOf(client)),
                "a client's view did not survive the round trip"
            );
        // SE-2577: the Gateway asks for it by region, not by address: a source in another region gzips (on the one-host
        // delay bench region nodes run on loopback), one in the Gateway's own region answers plain (a local handover's
        // freeze gets no compression time).
        foreach (string? region in new[] { null, "us" })
        {
            using var scripted = new ScriptedHandover((_, _) => 200);
            if (region != null)
                scripted.Gateway.TestNodeRegions = new() { ["source"] = region };
            Exception? failure = scripted.Handover();
            Check(failure == null, "the handover failed: " + failure?.Message);
            var captures = scripted.Requests.Where(x => x.Call == "source capture").ToArray();
            Check(
                captures.Length > 0
                    && captures.All(x => (x.Query["encoding"] == "gzip") == (region != null)),
                region == null
                    ? "a capture in the Gateway's region was asked for gzip"
                    : "a capture from another region was not asked for gzip"
            );
        }
    }

    private static void TestHandoverAdoptReadyTransportFailure()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException(
                    "handover-adopt-ready-transport-failure: " + what
                );
        }
        using var scripted = new ScriptedHandover(
            (call, nth) =>
                call is "target adopt-ready" or "target adopt" or "source tee-status" && nth == 1
                    ? null
                    : 200
        );
        Exception? failure = scripted.Handover();
        Console.WriteLine(
            $"handover-adopt-ready-transport-failure: failure={failure?.GetType().Name ?? "none"}"
                + (failure == null ? "" : $" ({failure.Message})")
                + $" owner={scripted.Owner} calls=[{string.Join(", ", scripted.Calls)}]"
        );
        Check(
            failure == null,
            "a dropped adopt-ready connection aborted the handover: " + failure?.Message
        );
        Check(
            scripted.Owner == "target",
            "the partition is owned by " + scripted.Owner + ", not the target"
        );
        Check(
            scripted.Count("target adopt-ready") == 2
                && scripted.Count("target adopt") == 2
                && scripted.Count("source tee-status") == 2,
            "the dropped requests were not retried once each"
        );
        Check(
            scripted.Count("target commit") == 1 && scripted.Count("source release") == 1,
            "no target commit or source release"
        );
        Check(
            scripted.Count("source thaw") == 0 && scripted.Count("target discard") == 0,
            "a committed handover was cleaned up as aborted"
        );
        Check(!scripted.ClientDisconnected, "the client was disconnected");
    }

    /// <summary>
    /// SE-1080: a balance migration passes a short adopt-ready budget, so a target that never gets ready (live: a
    /// trader crew whose binding never matched) aborts it in that budget instead of 30 s + 10 s per extra client,
    /// during which the partition stays frozen and the automatic loop does nothing else. The abort cleans up as
    /// any other: the target copy is discarded and the source thawed.
    /// </summary>
    private static void TestHandoverBalanceReadinessBudget()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("handover-balance-readiness-budget: " + what);
        }
        using var scripted = new ScriptedHandover(
            (call, _) => call == "target adopt-ready" ? 500 : 200
        );
        Stopwatch watch = Stopwatch.StartNew();
        Exception? failure = scripted.Handover(
            ScriptedHandover.Partition,
            null,
            TimeSpan.FromSeconds(2)
        );
        watch.Stop();
        Console.WriteLine(
            $"handover-balance-readiness-budget: failure={failure?.GetType().Name ?? "none"} after {watch.Elapsed.TotalSeconds:F1}s"
                + $" owner={scripted.Owner} adoptReadyPolls={scripted.Count("target adopt-ready")}"
        );
        Check(
            failure is TimeoutException,
            "the handover did not time out on readiness: " + (failure?.Message ?? "it committed")
        );
        Check(
            watch.Elapsed < TimeSpan.FromSeconds(10),
            $"the readiness wait took {watch.Elapsed.TotalSeconds:F1}s, not the 2 s budget"
        );
        Check(
            scripted.Owner == "source",
            "the partition is owned by " + scripted.Owner + " after the abort"
        );
        Check(
            scripted.Count("target discard") == 1 && scripted.Count("source thaw") == 1,
            "the abort did not discard the target copy and thaw the source"
        );
    }

    private static void TestHandoverSwitchFailure()
    {
        static void Check(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException(message);
        }

        foreach (string interrupted in new[] { "source detach", "target attach", "client left" })
        {
            using var scripted = new ScriptedHandover(
                (call, _) => call.EndsWith(" status", StringComparison.Ordinal) ? 503 : 200,
                acknowledge: action => action != interrupted,
                leaveDuringDetach: interrupted == "client left"
            );
            Stopwatch elapsed = Stopwatch.StartNew();
            Exception? failure = scripted.Handover();
            if (interrupted == "client left")
            {
                Check(
                    failure is RegistryConflictException,
                    $"Expected client departure, got {failure}"
                );
                Check(
                    elapsed.Elapsed < TimeSpan.FromSeconds(8),
                    "Client departure waited for the detach deadline"
                );
            }
            else
            {
                // SE-2237: a switch left unconfirmed (the source never acked the detach, or the target the attach)
                // never got the client's CLIENT_CONNECTED to the target, so the client goes back to its source and is
                // re-adopted there (handover-silent-target-keeps-client).
                Check(
                    interrupted == "source detach"
                        ? failure is TimeoutException
                        : failure is IOException,
                    $"Expected a real {interrupted} failure, got {failure}"
                );
                Check(
                    !scripted.ClientDisconnected,
                    $"An unconfirmed {interrupted} ended the client's session"
                );
                Check(
                    scripted.Count("source adopt") == 1,
                    $"The client whose {interrupted} went unconfirmed was not re-adopted on the source"
                );
            }
            Assert(scripted.Owner == "source" && scripted.Registry.Incomplete().Length == 0);
            Assert(scripted.Count("target discard") == 1 && scripted.Count("source thaw") == 1);
            Assert(scripted.Count("target adopt") == 0);
            Assert(scripted.Count("target commit") == 0 && scripted.Count("source release") == 0);
            // The join's Detach ahead of the session's first Attach (SE-2199) is not the switch's.
            Assert(
                scripted
                    .SwitchFrames.SkipWhile(action => action != "source attach")
                    .Count(action => action == "source detach") == 1
            );
            Assert(
                scripted.SwitchFrames.Count(action => action == "target attach")
                    == (interrupted == "target attach" ? 1 : 0)
            );
        }
    }

    /// <summary>
    /// T-0369 defect B: a handover that aborts AFTER its client was switched to the target. The switch detached the
    /// client from the source (vanilla ClientLeft: its player is gone there) and the rollback attaches it again as
    /// a fresh connection, which the source only turns back into a player controlling its body when it is adopted -
    /// what the target would have been asked. Without it the source reports the partition clientless while the
    /// route names the client (303693 for 6.5 minutes). Here the target refuses the adopt: the source must be asked
    /// adopt-ready and adopt for the client, unfenced and with the captured view, before the thaw, and the client
    /// keeps its session. Second run: the source refuses the re-adoption, so the client is disconnected (its
    /// reconnect is a real join) and the cleanup still thaws and aborts.
    /// </summary>
    private static void TestHandoverAbortReadoptsOnSource()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("handover-abort-readopts-on-source: " + what);
        }
        using (var scripted = new ScriptedHandover((call, _) => call == "target adopt" ? 500 : 200))
        {
            Exception? failure = scripted.Handover();
            Console.WriteLine(
                $"handover-abort-readopts-on-source: failure={failure?.GetType().Name ?? "none"} owner={scripted.Owner} "
                    + $"disconnected={scripted.ClientDisconnected} calls=[{string.Join(", ", scripted.Calls)}]"
            );
            Check(failure != null, "the handover did not abort");
            Check(
                scripted.Owner == "source",
                "the partition is owned by " + scripted.Owner + " after the abort"
            );
            Check(
                scripted.Count("target discard") == 1 && scripted.Count("source thaw") == 1,
                "the abort did not discard the target copy and thaw the source"
            );
            Check(
                scripted.Count("source adopt-ready") >= 1 && scripted.Count("source adopt") == 1,
                "the source was not asked to adopt the client it got back (it stops reporting the client on the partition)"
            );
            Check(
                scripted.IndexOf("source adopt") < scripted.IndexOf("source thaw"),
                "the source was thawed before it re-adopted its client"
            );
            foreach (
                (
                    string call,
                    System.Collections.Specialized.NameValueCollection query
                ) in scripted.Requests.Where(x => x.Call is "source adopt-ready" or "source adopt")
            )
                Check(
                    query["client"] == ScriptedHandover.Client.ToString()
                        && query["state"] == ScriptedHandover.ClientState
                        && query["transferId"] == null,
                    call + " did not carry the client's captured view unfenced"
                );
            Check(!scripted.ClientDisconnected, "the re-adopted client was disconnected");
            Check(
                scripted.Registry.Incomplete().Length == 0,
                "the handover record was left incomplete"
            );
        }
        using (
            var scripted = new ScriptedHandover(
                (call, _) => call is "target adopt" or "source adopt" ? 500 : 200
            )
        )
        {
            Exception? failure = scripted.Handover();
            for (int waited = 0; waited < 50 && !scripted.ClientDisconnected; waited++)
                Thread.Sleep(100);
            Console.WriteLine(
                $"handover-abort-readopts-on-source: source refuses: failure={failure?.GetType().Name ?? "none"} owner={scripted.Owner} "
                    + $"disconnected={scripted.ClientDisconnected} calls=[{string.Join(", ", scripted.Calls)}]"
            );
            Check(
                failure != null && scripted.Owner == "source",
                "the handover did not abort back to the source"
            );
            Check(
                scripted.ClientDisconnected,
                "a client the source could not re-adopt kept its session (routed, attached, reported by no node)"
            );
            Check(
                scripted.Count("source thaw") == 1 && scripted.Registry.Incomplete().Length == 0,
                "a failed re-adoption kept the cleanup from thawing and aborting"
            );
        }
    }

    /// <summary>
    /// SE-2235: the target is cut off after it imported, with a client aboard that was already switched to it. The client
    /// cannot get the target's detach ack across the cut, and used to have its session ended for it. Once the target is
    /// fenced or held it is no live backend, so the client goes back to the source without the ack and waits there, frozen
    /// with the paused line, until reconciliation thaws the source. Earned red: before, the abort disconnected the client.
    /// A: the target stays unreachable until the cap declares it dead; it restarts, gets the stale client's detach when
    /// its link comes up, and the client then moves to it. B: the target answers again before reconciliation and still
    /// has the client bound; reconciliation's discard (tombstone) goes with a fresh detach for it.
    /// </summary>
    /// <summary>
    /// SE-2468: after a persistence failure the Gateway tells the handover's nodes nothing more. A failed handover's
    /// cleanup neither discards on the target nor thaws or releases the source, and reconciliation does not run: the
    /// Registry's memory may hold what the disk never got, and the restart reconciles from the disk.
    /// </summary>
    private static void TestHandoverPersistenceFailClosed()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("handover-persistence-fail-closed: " + what);
        }
        ScriptedHandover? scripted = null;
        using (
            scripted = new ScriptedHandover(
                (call, _) =>
                {
                    // The target answers its status probe with an unknown transfer: reachable, so reconciliation
                    // would decide to abort and discard there.
                    if (call == "target status")
                        return 404;
                    if (call != "target import")
                        return 200;
                    typeof(GatewayRegistry)
                        .GetField(
                            "_persistenceFailure",
                            BindingFlags.NonPublic | BindingFlags.Instance
                        )!
                        .SetValue(scripted!.Registry, new IOException("injected flush failure"));
                    return 500;
                }
            )
        )
        {
            Exception? failure = scripted.Handover();
            Console.WriteLine(
                $"handover-persistence-fail-closed: failure={failure?.GetType().Name ?? "none"} "
                    + $"calls=[{string.Join(", ", scripted.Calls)}]"
            );
            Check(failure != null, "the handover did not fail");
            Check(scripted.Registry.PersistenceFailed, "the injected failure was not seen");
            string[] cleanup = ["target discard", "source thaw", "source release"];
            Check(
                cleanup.All(call => scripted.Count(call) == 0),
                "the failed handover's cleanup reached a node"
            );
            scripted.Reconcile();
            Check(
                cleanup.All(call => scripted.Count(call) == 0),
                "reconciliation reached a node after the persistence failure"
            );
        }
        // The registry flush on commit (#318): the Commit's own flush fails, so memory says Committed while the disk
        // does not. The cleanup must not take that for a commit: no target discard, no source release or thaw.
        using (
            var committing = new ScriptedHandover((call, _) => call == "target status" ? 404 : 200)
        )
        {
            committing.Registry.TestFaultOnCommitted = new IOException(
                "injected commit flush failure"
            );
            Exception? failure = committing.Handover();
            Console.WriteLine(
                $"handover-persistence-fail-closed: commit flush: failure={failure?.GetType().Name ?? "none"} "
                    + $"calls=[{string.Join(", ", committing.Calls)}]"
            );
            Check(failure != null, "the handover with a failed commit flush did not fail");
            Check(committing.Registry.PersistenceFailed, "the failed commit flush was not seen");
            string[] cleanup = ["target discard", "target commit", "source thaw", "source release"];
            Check(
                cleanup.All(call => committing.Count(call) == 0),
                "a handover whose commit flush failed reached a node"
            );
            committing.Reconcile();
            Check(
                cleanup.All(call => committing.Count(call) == 0),
                "reconciliation reached a node after the failed commit flush"
            );
        }
    }

    private static void TestHandoverCutKeepsClient()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("handover-cut-keeps-client: " + what);
        }
        const ulong partition = ScriptedHandover.Partition;
        // No source attach between the client's switch to the target and the first detach sent to it: the client is on
        // one backend at every instant.
        static void CheckOneBackend(string[] frames)
        {
            int toTarget = Array.LastIndexOf(frames, "target attach");
            int back = Array.LastIndexOf(frames, "source attach");
            int detached = toTarget < 0 ? -1 : Array.IndexOf(frames, "target detach", toTarget);
            Check(
                toTarget >= 0 && detached > toTarget && back > detached,
                "the client was attached to the source before it was detached from the target: "
                    + string.Join(", ", frames)
            );
        }
        DirectGateway.SwitchTimeoutOverride = TimeSpan.FromSeconds(1);
        try
        {
            bool cut = true;
            ScriptedHandover? a = null;
            using (
                a = new ScriptedHandover(
                    (call, _) =>
                    {
                        if (
                            !Volatile.Read(ref cut)
                            || !call.StartsWith("target ", StringComparison.Ordinal)
                        )
                            return 200;
                        if (call != "target import")
                            return null;
                        a!.PresentImportGrant(partition);
                        return 200;
                    },
                    acknowledge: action => !(Volatile.Read(ref cut) && action == "target detach")
                )
            )
            {
                var notices = a.HeldNotices();
                Exception? failure = a.Handover();
                string[] frames = [.. a.SwitchFrames];
                Console.WriteLine(
                    $"handover-cut-keeps-client: A: failure={failure?.GetType().Name ?? "none"} owner={a.Owner} "
                        + $"disconnected={a.ClientDisconnected} frames=[{string.Join(", ", frames)}] calls=[{string.Join(", ", a.Calls)}]"
                );
                Check(failure != null, "A: the handover did not fail");
                Check(!a.ClientDisconnected, "A: the client's session was ended");
                CheckOneBackend(frames);
                Check(a.Count("source adopt") == 1, "A: the source did not re-adopt the client");
                Check(
                    a.Count("source thaw") == 0,
                    "A: the source thawed while the target could still import"
                );
                Check(
                    notices.SequenceEqual([(partition, true)]),
                    "A: the hold was not reported (no paused line): " + string.Join(", ", notices)
                );
                Check(
                    a.SourceAdoptsAtNotice.FirstOrDefault() == 1,
                    "A: the paused line went out before the client was re-adopted on the source"
                );
                // Real-client case 1 on package v: the handover's switch stays open until reconciliation settles it, and
                // the paused line waited for its end (42 s instead of 20 s).
                Check(
                    a.ReachedAtNotice.FirstOrDefault(),
                    "A: the paused line was held back for the open switch of a re-adopted client"
                );

                // The target's node link drops too. At the cap the target is declared dead and the source thaws.
                a.TargetLink(false);
                // Set only now: the Gateway's own reconciliation passes run during the handover's readiness wait.
                DirectGateway.HeldSourceCapOverride = TimeSpan.FromSeconds(1);
                Thread.Sleep(1200);
                a.Reconcile();
                a.Reconcile();
                DirectGateway.HeldSourceCapOverride = null;
                Check(!a.ClientDisconnected, "A: reconciliation ended the kept client's session");
                Check(a.Count("source thaw") == 1, "A: the source did not thaw at the cap");
                Check(a.Owner == "source", "A: the partition is owned by " + a.Owner);
                Check(
                    notices.SequenceEqual([(partition, true), (partition, false)]),
                    "A: the release was not reported (no resumed line): "
                        + string.Join(", ", notices)
                );
                Check(a.Registry.Incomplete().Length == 0, "A: the handover was left open");

                // The target restarts. Its link comes up: it is told again to drop the client it may still have bound,
                // as on every reconnect until it acks.
                int Detaches() => a.SwitchFrames.Count(x => x == "target detach");
                int detaches = Detaches();
                Volatile.Write(ref cut, false);
                a.RejoinTarget();
                a.TargetLink(false);
                a.TargetLink(true);
                for (int waited = 0; waited < 50 && Detaches() == detaches; waited++)
                    Thread.Sleep(100);
                Check(
                    Detaches() > detaches,
                    "A: the returning target was not detached from the stale client"
                );
                Thread.Sleep(300);
                int acked = Detaches();
                a.TargetLink(false);
                a.TargetLink(true);
                Thread.Sleep(1000);
                Check(
                    Detaches() == acked,
                    "A: the stale detach was sent again after the target acked it: "
                        + string.Join(", ", a.SwitchFrames)
                );

                // And the client moves again.
                int before = a.SwitchFrames.Count;
                Exception? again = a.Handover();
                string[] moved = [.. a.SwitchFrames.Skip(before)];
                Console.WriteLine(
                    $"handover-cut-keeps-client: A again: failure={again?.GetType().Name ?? "none"} owner={a.Owner} "
                        + $"frames=[{string.Join(", ", moved)}]"
                );
                Check(again == null, "A: the client could not move again: " + again?.Message);
                Check(
                    a.Owner == "target",
                    "A: the partition is owned by " + a.Owner + " after moving again"
                );
                Check(!a.ClientDisconnected, "A: the client's session ended on moving again");
                Check(
                    moved.Length >= 2 && moved[0] == "source detach" && moved[1] == "target attach",
                    "A: moving again did not detach before attaching: " + string.Join(", ", moved)
                );
            }

            Volatile.Write(ref cut, true);
            ScriptedHandover? b = null;
            using (
                b = new ScriptedHandover(
                    (call, _) =>
                    {
                        // Back, the target answers its status probe with an unknown transfer: reachable, so the abort
                        // discards there. The probe takes a moment, so two overlapping passes would both see it.
                        if (!Volatile.Read(ref cut))
                        {
                            if (call != "target status")
                                return 200;
                            Thread.Sleep(200);
                            return 404;
                        }
                        if (!call.StartsWith("target ", StringComparison.Ordinal))
                            return 200;
                        if (call != "target import")
                            return null;
                        b!.PresentImportGrant(partition);
                        return 200;
                    },
                    acknowledge: action => !(Volatile.Read(ref cut) && action == "target detach")
                )
            )
            {
                var notices = b.HeldNotices();
                Exception? failure = b.Handover();
                Check(
                    failure != null && !b.ClientDisconnected,
                    "B: the client did not stay on the source"
                );
                CheckOneBackend([.. b.SwitchFrames]);
                int discards = b.Count("target discard"),
                    detaches = b.SwitchFrames.Count(x => x == "target detach");
                // The target answers again and still has the client bound.
                Volatile.Write(ref cut, false);
                // SE-2443: two passes at once (the Gateway's own loop runs one every second) settle the record once.
                Parallel.Invoke(b.Reconcile, b.Reconcile);
                for (
                    int waited = 0;
                    waited < 50 && b.SwitchFrames.Count(x => x == "target detach") == detaches;
                    waited++
                )
                    Thread.Sleep(100);
                Console.WriteLine(
                    $"handover-cut-keeps-client: B: owner={b.Owner} disconnected={b.ClientDisconnected} "
                        + $"frames=[{string.Join(", ", b.SwitchFrames)}] calls=[{string.Join(", ", b.Calls)}]"
                );
                Check(
                    b.Count("target discard") == discards + 1,
                    "B: reconciliation did not discard on the target"
                );
                Check(
                    b.SwitchFrames.Count(x => x == "target detach") == detaches + 1,
                    "B: the target's stale binding of the client was not detached"
                );
                Check(b.Count("source thaw") == 1, "B: the source did not thaw");
                Check(!b.ClientDisconnected, "B: the kept client's session was ended");
                Check(b.Owner == "source", "B: the partition is owned by " + b.Owner);
                Check(
                    notices.SequenceEqual([(partition, true), (partition, false)]),
                    "B: the seam did not see the hold and its release: "
                        + string.Join(", ", notices)
                );
            }
        }
        finally
        {
            DirectGateway.SwitchTimeoutOverride = null;
            DirectGateway.HeldSourceCapOverride = null;
        }
    }

    /// <summary>
    /// SE-2235 (SE-2199 acceptance, transfer 3a1767af): a region link cut during a clientless handover. The import got
    /// no answer, the discard could not reach the target, and the Gateway thawed the source anyway; 34 s later the body
    /// still in flight reached the target, passed its grant check and was imported next to the live source. Here the
    /// target's import and discard connections die. When the target never presented the grant, the Registry fences it
    /// and the source thaws, and the late body's grant is refused before anything is imported. When the target did
    /// present it before the cut, it may still import, so the source must stay frozen for reconciliation.
    /// Earned red: before the fence the late grant validated and the source thawed in both cases.
    /// </summary>
    private static void TestHandoverLateImportFenced()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("handover-late-import: " + what);
        }
        const ulong partition = 43;
        using (
            var scripted = new ScriptedHandover(
                (call, _) => call is "target import" or "target discard" ? null : 200
            )
        )
        {
            NodeRegistration source = scripted.Registry.Nodes().Single(n => n.Node == "source");
            scripted.Registry.ClaimPartition(partition, source.Node, source.Epoch, 0);
            scripted.SourcePartitions =
                """{"partitions":[{"id":43,"clients":[],"memberCount":1}]}""";
            var lostNotices = scripted.HeldNotices();
            Exception? failure = scripted.Clientless(partition, null);
            Check(lostNotices.Count == 0, "a source that thawed was reported held");
            Console.WriteLine(
                $"handover-late-import: lost body: failure={failure?.GetType().Name ?? "none"} calls=[{string.Join(", ", scripted.Calls)}]"
            );
            Check(failure != null, "the handover did not fail");
            Check(
                scripted.Count("source thaw") == 1,
                "the source did not thaw although the Registry could fence the target"
            );
            bool refused = false;
            try
            {
                scripted.PresentImportGrant(partition);
            }
            catch (RegistryConflictException)
            {
                refused = true;
            }
            Check(refused, "the late import body's grant validated after the source thawed");
        }
        ScriptedHandover? claimed = null;
        using (
            claimed = new ScriptedHandover(
                (call, _) =>
                {
                    if (call == "target import")
                    {
                        claimed!.PresentImportGrant(partition);
                        return null;
                    }
                    return call == "target discard" ? null : 200;
                }
            )
        )
        {
            NodeRegistration source = claimed.Registry.Nodes().Single(n => n.Node == "source");
            claimed.Registry.ClaimPartition(partition, source.Node, source.Epoch, 0);
            claimed.SourcePartitions =
                """{"partitions":[{"id":43,"clients":[],"memberCount":1}]}""";
            var claimedNotices = claimed.HeldNotices();
            Exception? failure = claimed.Clientless(partition, null);
            Check(
                claimedNotices.SequenceEqual([(partition, true)]),
                "the held source was not reported on the seam: " + string.Join(", ", claimedNotices)
            );
            Console.WriteLine(
                $"handover-late-import: claimed body: failure={failure?.GetType().Name ?? "none"} calls=[{string.Join(", ", claimed.Calls)}]"
            );
            Check(failure != null, "the handover did not fail");
            Check(
                claimed.Count("source thaw") == 0,
                "the source thawed while the target could still import the body it had claimed"
            );
            Check(
                claimed.Registry.Incomplete().Length == 1,
                "the handover was not left open for reconciliation"
            );
        }

        // The target keeps its lease but never answers again (the Gateway cannot reach its control endpoint). The source
        // must not stay frozen without limit: at the cap the target's epoch is declared dead, the source thaws, and a
        // body still in flight is refused at its grant check.
        ScriptedHandover? silent = null;
        using (
            silent = new ScriptedHandover(
                (call, _) =>
                {
                    if (call == "target import")
                        silent!.PresentImportGrant(partition);
                    return call.StartsWith("target ", StringComparison.Ordinal) ? null : 200;
                }
            )
        )
        {
            NodeRegistration source = silent.Registry.Nodes().Single(n => n.Node == "source");
            silent.Registry.ClaimPartition(partition, source.Node, source.Epoch, 0);
            silent.SourcePartitions = """{"partitions":[{"id":43,"clients":[],"memberCount":1}]}""";
            var silentNotices = silent.HeldNotices();
            Exception? failure = silent.Clientless(partition, null);
            Check(
                failure != null && silent.Count("source thaw") == 0,
                "the held source thawed at the abort"
            );
            TransferGrant inFlight = silent.Registry.IssueGrant(
                new GrantRequest(
                    "handover",
                    silent.Grants["target import"].Transfer,
                    partition,
                    silent.Registry.GetPartitionOwner(partition).Generation,
                    0,
                    source.Node,
                    source.Epoch,
                    "target"
                )
            );
            DirectGateway.HeldSourceCapOverride = TimeSpan.FromSeconds(1);
            try
            {
                // The cap counts from source-held, not from the first reconciliation pass: the first pass after it
                // declares the target dead, and the next one aborts and thaws.
                Thread.Sleep(1200);
                silent.Reconcile();
                Check(
                    silent.Registry.Nodes().Single(n => n.Node == "target").State == NodeState.Dead,
                    "the cap was not counted from source-held: the first pass past it did not declare the target dead"
                );
                silent.Reconcile();
            }
            finally
            {
                DirectGateway.HeldSourceCapOverride = null;
            }
            NodeRegistration target = silent.Registry.Nodes().Single(n => n.Node == "target");
            Console.WriteLine(
                $"handover-late-import: silent target: state={target.State} incomplete={silent.Registry.Incomplete().Length} "
                    + $"calls=[{string.Join(", ", silent.Calls)}]"
            );
            Check(
                target.State == NodeState.Dead,
                "the unreachable target was not declared dead at the cap"
            );
            Check(silent.Count("source thaw") == 1, "the source did not thaw at the cap");
            Check(
                silentNotices.SequenceEqual([(partition, true), (partition, false)]),
                "the seam did not see the hold and its release: " + string.Join(", ", silentNotices)
            );
            Check(silent.Registry.Incomplete().Length == 0, "the handover was not aborted");
            bool refused = false;
            try
            {
                silent.Registry.ValidateGrant(
                    new GrantValidation(
                        inFlight.Token,
                        "handover",
                        inFlight.TransferId,
                        partition,
                        inFlight.Generation,
                        0,
                        target.Node,
                        target.Epoch
                    )
                );
            }
            catch (RegistryConflictException)
            {
                refused = true;
            }
            Check(
                refused,
                "a body still in flight passed its grant check after the source thawed at the cap"
            );
        }
    }
}
