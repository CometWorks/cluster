using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace ClusterRegistry;

/// <summary>Message types of the relay IPC (Docs/Gateway/RelayIpc.md). 1-99 carry JSON, 100+ binary.</summary>
internal static class RelayIpcType
{
    public const ushort Hello = 1,
        Heartbeat = 2,
        Config = 3,
        Paused = 5;

    /// <summary>
    /// SE-2417, Registry to a region relay, each second of the quiet after a link-loss window's return:
    /// <c>{continueSeconds, holdLeftSeconds}</c>. A loss within <c>continueSeconds</c> continues the Registry's window,
    /// so the relay's hold ends at most <c>holdLeftSeconds</c> after this message.
    /// </summary>
    public const ushort LinkLossWindow = 6;
    public const ushort JoinRequest = 10,
        JoinAnswer = 11,
        ClientMessage = 12,
        ClientEvent = 15,
        Disconnect = 16,
        ForceReconnect = 17,
        SessionUpdate = 18,
        ReplayConnect = 19;

    /// <summary>SE-2194, relay to Registry after a (re)connect: <c>{sessions: [{clientId, session}]}</c>.</summary>
    public const ushort SessionsSnapshot = 24;
    public const ushort SteamAuth = 20,
        SteamEvent = 21,
        SteamPublish = 22,
        SteamSkins = 23;
    public const ushort Status = 30;
    public const ushort EnsureLink = 40,
        DropLink = 41,
        LinkState = 42,
        NodeControl = 43,
        NodeFrame = 44;
    public const ushort NodeGlobal = 100,
        NodePlugin = 101,
        ClientSend = 102;

    /// <summary><c>[u32 id][u32 total][u32 offset][chunk]</c>: part of one frame larger than <see cref="RelayIpcServer.FragmentAbove"/>.</summary>
    public const ushort Fragment = 199;

    public static bool IsJson(ushort type) => type < 100;
}

/// <summary>One received IPC message. <paramref name="Connection"/> is the relay connection it arrived on
/// (<see cref="RelayIpcServer"/> counts them); correlations are only meaningful inside that connection.</summary>
internal readonly record struct RelayIpcMessage(
    ushort Type,
    uint Correlation,
    ReadOnlyMemory<byte> Body,
    int Connection = 0
)
{
    public JsonElement Json => JsonDocument.Parse(Body).RootElement.Clone();
}

/// <summary>
/// T-0229: ClusterRegistry's end of the relay IPC with gateway-rs (Docs/Gateway/RelayIpc.md).
/// A Unix SOCK_SEQPACKET listener - one message per send, boundaries kept - that accepts one relay
/// at a time. Owns framing, the Hello exchange, heartbeats both ways, request/answer correlation and
/// peer-loss detection; what the messages MEAN is the caller's (the external-relay adapter).
///
/// Threads: one accept/receive thread; <see cref="Send"/> is safe from any thread. Handlers run on
/// the receive thread and must not block on a <see cref="RequestAsync"/> answer (it would arrive on
/// the very thread that waits); hand such work to the thread pool.
/// </summary>
internal sealed class RelayIpcServer : IDisposable
{
    /// <summary>4 (SE-3200): the nodes need a relay with the ready log (gateway-rs, nodelink.rs); the IPC adds login and waitedMs to JoinRequest (SE-3197).
    /// 3 (SE-2194): Hello names a region relay (gateway id, region, join token), <see
    /// cref="RelayIpcType.SessionsSnapshot"/>, and a TCP transport for a relay on another host.
    /// 2: <see cref="RelayIpcType.Fragment"/> (2026-09-24). Version 1 dropped every frame above 256 KiB,
    /// which is where a live world's full global-state snapshots are (0.5-4 MB).</summary>
    public const int Version = 4;
    public const int MaximumMessage = 256 * 1024;

    /// <summary>The largest frame either side sends or reassembles.</summary>
    public const int MaximumReassembled = 64 * 1024 * 1024;
    private const int HeaderSize = 6;
    private const int FragmentHeader = 12;

    /// <summary>Frames above this travel as fragments of at most this size. A SEQPACKET message must fit the
    /// socket's send buffer (net.core.wmem_default, 208 KiB here), so <see cref="MaximumMessage"/> itself
    /// fails with EMSGSIZE; 64 KiB stays well inside any default.</summary>
    public const int FragmentAbove = 64 * 1024;
    private const int FragmentChunk = FragmentAbove - HeaderSize - FragmentHeader;

    /// <summary>.NET names no constant for it; SOCK_SEQPACKET is 5 on Linux.</summary>
    private const SocketType SeqPacket = (SocketType)5;

    private readonly string? _path;

    /// <summary>SE-2194: a region relay's TCP listen address on the trusted link; null for the Unix socket.</summary>
    private readonly IPEndPoint? _tcpListen;
    private readonly string? _expectedRelayId;
    private readonly string? _expectedToken;
    private readonly TimeSpan _heartbeat;
    private readonly int _missedLimit;
    private readonly object _sendLock = new();
    private readonly ConcurrentDictionary<uint, TaskCompletionSource<RelayIpcMessage>> _pending =
        new();
    private Socket? _listener;
    private volatile Socket? _peer;

    /// <summary>Counts accepted relay connections; stamped on every received message (T-0296 r3).</summary>
    private int _connection;
    private Thread? _acceptThread;
    private Timer? _heartbeatTimer;
    private volatile bool _running;
    private uint _nextCorrelation;
    private uint _nextFragmented;

    /// <summary>One message or fragment at a time is assembled here, under <see cref="_sendLock"/>: a
    /// multi-MB global never needs a whole-frame copy (they were LOH allocations, ~10 per message).</summary>
    private readonly byte[] _sendBuffer = new byte[FragmentAbove];
    private long _heartbeatSeq;
    private long _lastReceivedTicks;
    private readonly RoundTripWindow _roundTrips = new();

    public string? PeerBuild { get; private set; }

    /// <summary>The relay id and region its Hello named (SE-2194); empty for the main relay.</summary>
    public string PeerRelayId { get; private set; } = "";
    public string PeerRegion { get; private set; } = "";
    public bool Tcp => _tcpListen != null;

    /// <summary>Where this server listens, for logs and status.</summary>
    public string Address => _tcpListen?.ToString() ?? _path ?? "";
    public int? PeerPid { get; private set; }
    public bool Connected => _peer != null && PeerBuild != null;
    public DateTimeOffset? LastReceived =>
        Interlocked.Read(ref _lastReceivedTicks) is var t and > 0
            ? new DateTimeOffset(t, TimeSpan.Zero)
            : null;

    /// <summary>SE-2273: the heartbeat round trip in ms over the last two minutes; null while the link is down, without
    /// samples, or with a relay that does not echo.</summary>
    public (double P50, double P99)? RoundTrip =>
        Connected ? _roundTrips.Percentiles(RoundTripWindow.Now) : null;
    public long MessagesReceived,
        MessagesSent,
        PeerLosses,
        FragmentedReceived,
        FragmentedSent,
        FragmentFailures;

    /// <summary>Raised on the receive thread for every message except Hello and Heartbeat, and answers to pending requests.</summary>
    public event Action<RelayIpcMessage>? Message;

    /// <summary>Raised after a relay completed its Hello (the adapter re-sends Config, Nodes, WaGeneration).</summary>
    public event Action? PeerReady;

    /// <summary>Raised when the relay disconnects or misses its heartbeats.</summary>
    public event Action<string>? PeerLost;

    public string Build { get; init; } =
        typeof(RelayIpcServer).Assembly.GetName().Version?.ToString() ?? "unknown";

    public RelayIpcServer(string path, TimeSpan? heartbeat = null, int missedLimit = 3)
    {
        _path = path;
        _heartbeat = heartbeat ?? TimeSpan.FromSeconds(1);
        _missedLimit = missedLimit;
    }

    /// <summary>
    /// SE-2194: the IPC of a region relay on another host: TCP on the trusted link, frames prefixed with
    /// their u32 length and never fragmented. The relay must name <paramref name="relayId"/> and present
    /// <paramref name="token"/> (the cluster join token) in its Hello. Lost after <paramref name="deadAfter"/>
    /// of silence instead of three heartbeats: a 220 ms link retransmits.
    /// </summary>
    public RelayIpcServer(IPEndPoint listen, string relayId, string token, TimeSpan deadAfter)
    {
        _tcpListen = listen;
        _expectedRelayId = relayId;
        _expectedToken = token;
        _heartbeat = TimeSpan.FromSeconds(1);
        _missedLimit = Math.Max(3, (int)Math.Ceiling(deadAfter.TotalSeconds));
    }

    /// <summary>Socket buffers of a TCP relay link: about the bandwidth-delay product of 100 Mbit/s at 250 ms.</summary>
    private const int TcpBuffer = 8 * 1024 * 1024;

    public void Start()
    {
        if (_tcpListen != null)
        {
            _listener = new Socket(_tcpListen.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            _listener.SetSocketOption(
                SocketOptionLevel.Socket,
                SocketOptionName.ReuseAddress,
                true
            );
            _listener.Bind(_tcpListen);
            _listener.Listen(4);
        }
        else
        {
            if (File.Exists(_path))
                File.Delete(_path!); // a stale socket from a previous gateway
            _listener = new Socket(AddressFamily.Unix, SeqPacket, ProtocolType.Unspecified);
            _listener.Bind(new UnixDomainSocketEndPoint(_path!));
            File.SetUnixFileMode(_path!, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            _listener.Listen(1);
        }
        _running = true;
        _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "Gateway-Relay-IPC" };
        _acceptThread.Start();
        _heartbeatTimer = new Timer(_ => Beat(), null, _heartbeat, _heartbeat);
    }

    private void AcceptLoop()
    {
        byte[] buffer = new byte[MaximumMessage];
        while (_running)
        {
            Socket peer;
            try
            {
                peer = _listener!.Accept();
            }
            catch (Exception) when (!_running)
            {
                return;
            }
            catch (SocketException error)
            {
                Console.WriteLine("WARNING: relay IPC accept failed: " + error.Message);
                Thread.Sleep(250);
                continue;
            }
            if (_tcpListen != null)
            {
                peer.NoDelay = true;
                peer.SendBufferSize = TcpBuffer;
                peer.ReceiveBufferSize = TcpBuffer;
                // One connection at a time: a restarted relay waits in the backlog until the old
                // connection is dropped, at the latest after the dead time.
            }
            int connection = Interlocked.Increment(ref _connection);
            _roundTrips.Clear();
            _peer = peer;
            PeerBuild = null;
            Interlocked.Exchange(ref _lastReceivedTicks, DateTimeOffset.UtcNow.UtcTicks);
            string reason = "relay disconnected";
            var reassembler = new RelayIpcReassembler(this);
            try
            {
                Send(
                    RelayIpcType.Hello,
                    0,
                    new
                    {
                        version = Version,
                        role = "registry",
                        pid = Environment.ProcessId,
                        build = Build,
                    }
                );
                while (_running)
                {
                    if (_tcpListen != null)
                    {
                        byte[]? tcpFrame = ReceiveTcpFrame(peer);
                        if (tcpFrame == null)
                            break;
                        Interlocked.Exchange(
                            ref _lastReceivedTicks,
                            DateTimeOffset.UtcNow.UtcTicks
                        );
                        Interlocked.Increment(ref MessagesReceived);
                        Dispatch(
                            new RelayIpcMessage(
                                BinaryPrimitives.ReadUInt16LittleEndian(tcpFrame),
                                BinaryPrimitives.ReadUInt32LittleEndian(tcpFrame.AsSpan(2)),
                                tcpFrame.AsMemory(HeaderSize),
                                connection
                            )
                        );
                        continue;
                    }
                    int read = peer.Receive(buffer);
                    if (read == 0)
                        break;
                    if (read < HeaderSize)
                    {
                        reason = $"short message ({read} bytes)";
                        break;
                    }
                    Interlocked.Exchange(ref _lastReceivedTicks, DateTimeOffset.UtcNow.UtcTicks);
                    ReadOnlySpan<byte> frame = buffer.AsSpan(0, read);
                    ReadOnlyMemory<byte> body;
                    if (BinaryPrimitives.ReadUInt16LittleEndian(frame) == RelayIpcType.Fragment)
                    {
                        byte[]? complete = reassembler.Push(frame[HeaderSize..]);
                        if (complete == null)
                            continue;
                        if (complete.Length < HeaderSize)
                        {
                            reason = $"short reassembled message ({complete.Length} bytes)";
                            break;
                        }
                        Interlocked.Increment(ref FragmentedReceived);
                        frame = complete;
                        body = complete.AsMemory(HeaderSize); // the reassembled array is ours: no second copy
                    }
                    else
                        body = frame[HeaderSize..].ToArray();
                    Interlocked.Increment(ref MessagesReceived);
                    ushort type = BinaryPrimitives.ReadUInt16LittleEndian(frame);
                    uint correlation = BinaryPrimitives.ReadUInt32LittleEndian(frame[2..]);
                    var message = new RelayIpcMessage(type, correlation, body, connection);
                    Dispatch(message);
                }
            }
            catch (Exception error)
                when (error
                        is IOException
                            or SocketException
                            or ObjectDisposedException
                            or JsonException
                            or InvalidDataException
                )
            {
                reason = error.Message;
            }
            DropPeer(peer, reason);
        }
    }

    /// <summary>One length-prefixed frame off a TCP relay link; null when the peer closed it.</summary>
    private static byte[]? ReceiveTcpFrame(Socket peer)
    {
        Span<byte> prefix = stackalloc byte[4];
        if (!ReceiveExactly(peer, prefix))
            return null;
        int length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (length < HeaderSize || length > MaximumReassembled)
            throw new InvalidDataException($"TCP frame of {length} bytes");
        byte[] frame = new byte[length];
        return ReceiveExactly(peer, frame) ? frame : null;
    }

    private static bool ReceiveExactly(Socket peer, Span<byte> destination)
    {
        while (!destination.IsEmpty)
        {
            int read = peer.Receive(destination);
            if (read == 0)
                return false;
            destination = destination[read..];
        }
        return true;
    }

    private void Dispatch(RelayIpcMessage message)
    {
        switch (message.Type)
        {
            case RelayIpcType.Hello:
                JsonElement hello = message.Json;
                int version = hello.GetProperty("version").GetInt32();
                if (version != Version)
                    throw new InvalidDataException(
                        $"relay speaks IPC version {version}, this gateway {Version}"
                    );
                string relayId = hello.TryGetProperty("gatewayId", out JsonElement gid)
                    ? gid.GetString() ?? ""
                    : "";
                if (_tcpListen != null)
                {
                    string token = hello.TryGetProperty("token", out JsonElement t)
                        ? t.GetString() ?? ""
                        : "";
                    if (relayId != _expectedRelayId)
                        throw new InvalidDataException(
                            $"relay '{relayId}' connected to the IPC of region relay '{_expectedRelayId}'"
                        );
                    if (
                        !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                            Encoding.UTF8.GetBytes(token),
                            Encoding.UTF8.GetBytes(_expectedToken ?? "")
                        )
                    )
                        throw new InvalidDataException(
                            $"region relay '{relayId}' did not present the cluster join token"
                        );
                }
                PeerRelayId = relayId;
                PeerRegion = hello.TryGetProperty("region", out JsonElement region)
                    ? region.GetString() ?? ""
                    : "";
                PeerPid = hello.TryGetProperty("pid", out JsonElement pid) ? pid.GetInt32() : null;
                PeerBuild = hello.TryGetProperty("build", out JsonElement build)
                    ? build.GetString() ?? ""
                    : "";
                Console.WriteLine(
                    $"relay IPC: gateway-rs connected (pid {PeerPid}, build {PeerBuild})"
                );
                PeerReady?.Invoke();
                return;
            case RelayIpcType.Heartbeat:
                if (message.Json.TryGetProperty("echo", out JsonElement echo))
                    _roundTrips.Echoed(echo.GetInt64(), RoundTripWindow.Now);
                return;
        }
        if (
            message.Correlation != 0
            && _pending.TryRemove(
                message.Correlation,
                out TaskCompletionSource<RelayIpcMessage>? waiter
            )
        )
        {
            waiter.TrySetResult(message);
            return;
        }
        try
        {
            Message?.Invoke(message);
        }
        catch (Exception error)
        {
            Console.WriteLine(
                $"WARNING: relay IPC handler for message {message.Type} failed: {error.Message}"
            );
        }
    }

    private void DropPeer(Socket peer, string reason)
    {
        if (!ReferenceEquals(Interlocked.CompareExchange(ref _peer, null, peer), peer))
            return;
        try
        {
            peer.Dispose();
        }
        catch (Exception) { }
        bool wasReady = PeerBuild != null;
        PeerBuild = null;
        Interlocked.Increment(ref PeerLosses);
        foreach (uint key in _pending.Keys)
            if (_pending.TryRemove(key, out TaskCompletionSource<RelayIpcMessage>? waiter))
                waiter.TrySetException(new IOException("relay IPC lost: " + reason));
        if (_running)
            Console.WriteLine($"WARNING: relay IPC: gateway-rs lost ({reason})");
        if (wasReady && _running)
            PeerLost?.Invoke(reason);
    }

    private void Beat()
    {
        Socket? peer = _peer;
        if (peer == null)
            return;
        long last = Interlocked.Read(ref _lastReceivedTicks);
        if (DateTimeOffset.UtcNow.UtcTicks - last > _heartbeat.Ticks * _missedLimit)
        {
            DropPeer(peer, $"no message for {_missedLimit} heartbeats");
            return;
        }
        try
        {
            long seq = Interlocked.Increment(ref _heartbeatSeq);
            _roundTrips.Sent(seq, RoundTripWindow.Now);
            Send(RelayIpcType.Heartbeat, 0, new { seq });
        }
        catch (Exception) { }
    }

    /// <summary>Sends one message; JSON types take any serialisable body, binary types a byte array.</summary>
    public void Send(ushort type, uint correlation, object body)
    {
        byte[] payload = body switch
        {
            byte[] bytes when !RelayIpcType.IsJson(type) => bytes,
            _ when RelayIpcType.IsJson(type) => JsonSerializer.SerializeToUtf8Bytes(
                body,
                JsonOptions
            ),
            _ => throw new ArgumentException($"message type {type} needs a byte[] body"),
        };
        SendBinary(type, correlation, default, payload);
    }

    /// <summary>
    /// Sends the frame <c>[type][correlation][prefix][payload]</c> without ever building it whole:
    /// each message or fragment is gathered into <see cref="_sendBuffer"/>. The fragments of one frame
    /// go out back to back under the send lock, so a later message from any thread cannot overtake it.
    /// </summary>
    public void SendBinary(
        ushort type,
        uint correlation,
        ReadOnlySpan<byte> prefix,
        ReadOnlySpan<byte> payload
    )
    {
        int total = HeaderSize + prefix.Length + payload.Length;
        if (total > MaximumReassembled)
            throw new ArgumentException(
                $"relay IPC message of {prefix.Length + payload.Length} bytes exceeds {MaximumReassembled}"
            );
        Socket peer = _peer ?? throw new IOException("relay IPC: no gateway-rs connected");
        if (_tcpListen != null)
        {
            // TCP: one length-prefixed frame, whole; the send lock keeps frames from interleaving.
            byte[] frame = new byte[4 + total];
            BinaryPrimitives.WriteInt32LittleEndian(frame, total);
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4), type);
            BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(6), correlation);
            prefix.CopyTo(frame.AsSpan(4 + HeaderSize));
            payload.CopyTo(frame.AsSpan(4 + HeaderSize + prefix.Length));
            lock (_sendLock)
                try
                {
                    peer.Send(frame);
                }
                catch (Exception error) when (error is SocketException or ObjectDisposedException)
                {
                    throw new IOException(
                        "relay IPC: region relay connection lost while sending: " + error.Message,
                        error
                    );
                }
            Interlocked.Increment(ref MessagesSent);
            return;
        }
        Span<byte> header = stackalloc byte[HeaderSize];
        BinaryPrimitives.WriteUInt16LittleEndian(header, type);
        BinaryPrimitives.WriteUInt32LittleEndian(header[2..], correlation);
        lock (_sendLock)
            try
            {
                Span<byte> buffer = _sendBuffer;
                if (total <= FragmentAbove)
                {
                    Gather(header, prefix, payload, 0, buffer[..total]);
                    peer.Send(buffer[..total]);
                }
                else
                {
                    uint id = _nextFragmented++;
                    for (int offset = 0; offset < total; offset += FragmentChunk)
                    {
                        int length = Math.Min(FragmentChunk, total - offset);
                        BinaryPrimitives.WriteUInt16LittleEndian(buffer, RelayIpcType.Fragment);
                        BinaryPrimitives.WriteUInt32LittleEndian(buffer[2..], 0);
                        BinaryPrimitives.WriteUInt32LittleEndian(buffer[HeaderSize..], id);
                        BinaryPrimitives.WriteUInt32LittleEndian(
                            buffer[(HeaderSize + 4)..],
                            (uint)total
                        );
                        BinaryPrimitives.WriteUInt32LittleEndian(
                            buffer[(HeaderSize + 8)..],
                            (uint)offset
                        );
                        Gather(
                            header,
                            prefix,
                            payload,
                            offset,
                            buffer.Slice(HeaderSize + FragmentHeader, length)
                        );
                        peer.Send(buffer[..(HeaderSize + FragmentHeader + length)]);
                    }
                    Interlocked.Increment(ref FragmentedSent);
                }
            }
            catch (Exception error) when (error is SocketException or ObjectDisposedException)
            {
                // #1138: the peer can be dropped (relay lost, or this server disposed) after it was read above.
                // Callers take IOException as "no relay connected"; anything else escaped a thread-pool callback
                // (OnRelayLinkState -> OnLinkConnected) and killed the gateway.
                throw new IOException(
                    "relay IPC: gateway-rs connection lost while sending: " + error.Message,
                    error
                );
            }
        Interlocked.Increment(ref MessagesSent);
    }

    /// <summary>Copies bytes <c>offset..offset+destination.Length</c> of <c>a ++ b ++ c</c> into <paramref name="destination"/>.</summary>
    private static void Gather(
        ReadOnlySpan<byte> a,
        ReadOnlySpan<byte> b,
        ReadOnlySpan<byte> c,
        int offset,
        Span<byte> destination
    )
    {
        foreach (int part in new[] { 0, 1, 2 })
        {
            ReadOnlySpan<byte> source = part switch
            {
                0 => a,
                1 => b,
                _ => c,
            };
            if (offset >= source.Length)
            {
                offset -= source.Length;
                continue;
            }
            int length = Math.Min(source.Length - offset, destination.Length);
            source.Slice(offset, length).CopyTo(destination);
            destination = destination[length..];
            offset = 0;
            if (destination.IsEmpty)
                return;
        }
    }

    /// <summary>Splits a frame into <see cref="RelayIpcType.Fragment"/> messages of at most <see cref="FragmentAbove"/> bytes.</summary>
    internal static IEnumerable<byte[]> Fragments(uint id, byte[] frame)
    {
        for (int offset = 0; offset < frame.Length; offset += FragmentChunk)
        {
            int length = Math.Min(FragmentChunk, frame.Length - offset);
            byte[] message = new byte[HeaderSize + FragmentHeader + length];
            BinaryPrimitives.WriteUInt16LittleEndian(message, RelayIpcType.Fragment);
            BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(HeaderSize), id);
            BinaryPrimitives.WriteUInt32LittleEndian(
                message.AsSpan(HeaderSize + 4),
                (uint)frame.Length
            );
            BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(HeaderSize + 8), (uint)offset);
            frame.AsSpan(offset, length).CopyTo(message.AsSpan(HeaderSize + FragmentHeader));
            yield return message;
        }
    }

    internal void NoteFragmentFailure(string why)
    {
        Interlocked.Increment(ref FragmentFailures);
        Console.WriteLine("WARNING: relay IPC: fragmented frame dropped: " + why);
    }

    /// <summary>Sends a request and awaits the relay's answer (same correlation).</summary>
    public async Task<RelayIpcMessage> RequestAsync(
        ushort type,
        object body,
        TimeSpan timeout,
        CancellationToken cancel = default
    )
    {
        uint correlation;
        do correlation = Interlocked.Increment(ref _nextCorrelation);
        while (correlation == 0);
        var waiter = new TaskCompletionSource<RelayIpcMessage>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _pending[correlation] = waiter;
        try
        {
            Send(type, correlation, body);
            return await waiter.Task.WaitAsync(timeout, cancel);
        }
        finally
        {
            _pending.TryRemove(correlation, out _);
        }
    }

    /// <summary>
    /// Answers a relay request (JoinRequest and the like). T-0296 r3: only on the connection that asked. Answers are
    /// produced off the receive thread, so the relay can be lost and reconnected in between; the new connection has
    /// no such request, and an accept it silently drops leaves a session here that the relay does not have. Checked
    /// again after the send, so a reconnect during it is reported as well.
    /// </summary>
    public void Answer(RelayIpcMessage request, ushort type, object body)
    {
        if (request.Connection != Volatile.Read(ref _connection))
            throw new IOException("relay IPC: the request's gateway-rs connection is gone");
        Send(type, request.Correlation, body);
        if (request.Connection != Volatile.Read(ref _connection))
            throw new IOException(
                "relay IPC: the request's gateway-rs connection was lost while answering"
            );
    }

    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public void Dispose()
    {
        _running = false;
        _heartbeatTimer?.Dispose();
        try
        {
            _listener?.Dispose();
        }
        catch (Exception) { }
        if (_peer is Socket peer)
            DropPeer(peer, "gateway stopping");
        try
        {
            if (_path != null && File.Exists(_path))
                File.Delete(_path);
        }
        catch (Exception) { }
    }
}

/// <summary>
/// Reassembles <see cref="RelayIpcType.Fragment"/> bodies (one instance per connection, receive
/// thread only). Fragments of one frame arrive in order; fragments of different frames may
/// interleave, because gateway-rs sends from several threads without a lock. Any inconsistency
/// drops that frame and says so.
/// </summary>
internal sealed class RelayIpcReassembler(RelayIpcServer? owner)
{
    private const int MaximumPartials = 64;
    private readonly Dictionary<uint, (byte[] Buffer, int Filled)> _partials = new();
    public long Failures;

    public byte[]? Push(ReadOnlySpan<byte> body)
    {
        if (body.Length < 12)
            return Fail(null, $"fragment of {body.Length} bytes has no header");
        uint id = BinaryPrimitives.ReadUInt32LittleEndian(body);
        uint total = BinaryPrimitives.ReadUInt32LittleEndian(body[4..]);
        uint offset = BinaryPrimitives.ReadUInt32LittleEndian(body[8..]);
        ReadOnlySpan<byte> chunk = body[12..];
        if (offset == 0)
        {
            if (_partials.ContainsKey(id))
                Fail(id, $"frame {id} restarted before it completed");
            if (total < 6 || total > RelayIpcServer.MaximumReassembled)
                return Fail(
                    null,
                    $"frame {id} of {total} bytes is outside 6..{RelayIpcServer.MaximumReassembled}"
                );
            if (_partials.Count >= MaximumPartials)
                foreach (uint other in _partials.Keys.ToArray())
                    Fail(other, $"more than {MaximumPartials} frames in reassembly");
            _partials[id] = (new byte[total], 0);
        }
        if (!_partials.TryGetValue(id, out var partial))
            return Fail(null, $"fragment at {offset} of frame {id} without its start");
        if (
            partial.Buffer.Length != total
            || partial.Filled != offset
            || offset + (uint)chunk.Length > total
        )
            return Fail(
                id,
                $"fragment {offset}+{chunk.Length} of {total} does not follow {partial.Filled}"
            );
        chunk.CopyTo(partial.Buffer.AsSpan((int)offset));
        partial.Filled += chunk.Length;
        if (partial.Filled < total)
        {
            _partials[id] = partial;
            return null;
        }
        _partials.Remove(id);
        return partial.Buffer;
    }

    private byte[]? Fail(uint? id, string why)
    {
        if (id is uint key)
            _partials.Remove(key);
        Failures++;
        if (owner != null)
            owner.NoteFragmentFailure(why);
        else
            Console.WriteLine("WARNING: relay IPC: fragmented frame dropped: " + why);
        return null;
    }
}
