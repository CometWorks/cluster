using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PluginSdk.Storage;

namespace ClusterPlugin;

/// <summary>
/// The cluster's backend of PluginSdk's <see cref="SharedStore"/>: a client of the storage service on
/// the main host (cluster-storage, Docs/Gateway/SharedStorage.md; the wire format is
/// GatewayRs/storage/src/wire.rs). It keeps two connections, one for records and listings and one for
/// blob transfer, so a large upload never delays a small call. Calls are multiplexed and never block
/// the caller. While a connection is down every call answers <see cref="StoreCode.Unavailable"/> at once.
/// </summary>
internal sealed class StorageClient : ISharedStoreProvider, IDisposable
{
    private const ushort Protocol = 1;
    private const int Chunk = 256 << 10;
    private const int MaxFrame = (1 << 20) + (64 << 10);
    private const int ListPage = 10_000;

    /// <summary>Unacknowledged upload chunks in flight: 4 MiB.</summary>
    private const int UploadWindow = 16;

    private const byte Hello = 1,
        Ping = 2,
        Get = 3,
        Stat = 4,
        Put = 5,
        Delete = 6,
        List = 7,
        Read = 8,
        UploadBegin = 9,
        UploadChunk = 10,
        UploadCommit = 11,
        Batch = 12,
        IdentifyNode = 14,
        ReplyFrame = 0x80,
        DataFrame = 0x81;

    // Statuses of the wire, then the two this client adds.
    private const byte Ok = 0,
        NotFound = 1,
        Conflict = 2,
        NotModified = 3,
        TooLarge = 4,
        NoSpace = 5,
        Invalid = 6,
        Fenced = 9,
        Unreachable = 100,
        TimedOut = 101;

    /// <summary>Deadline of a call that moves no blob.</summary>
    internal TimeSpan CallTimeout = TimeSpan.FromSeconds(5);

    /// <summary>A connection that received nothing for this long is dropped; pings go out every third of it.</summary>
    internal TimeSpan DeadAfter = TimeSpan.FromSeconds(6);

    /// <summary>The longest a blob transfer may take; a stalled one ends sooner, by <see cref="DeadAfter"/>.</summary>
    internal TimeSpan TransferTimeout = TimeSpan.FromMinutes(10);

    private readonly Connection control;
    private readonly Connection bulk;

    // Chunk failures of staged uploads, reported when the upload is committed.
    private readonly ConcurrentDictionary<Guid, byte> failedUploads = new();
    private readonly Action<string> log;

    internal StorageClient(string host, int port, string token, string name, Action<string> log)
    {
        this.log = log;
        control = new Connection(this, host, port, token, name + " control", log);
        bulk = new Connection(this, host, port, token, name + " bulk", log);
    }

    /// <summary><c>tcp://host:port</c> or <c>host:port</c>; null when the text is neither.</summary>
    internal static StorageClient Parse(
        string endpoint,
        string token,
        string name,
        Action<string> log
    )
    {
        string text = (endpoint ?? "").Trim();
        if (text.StartsWith("tcp://", StringComparison.Ordinal))
            text = text.Substring(6);
        int colon = text.LastIndexOf(':');
        return
            colon > 0
            && int.TryParse(text.Substring(colon + 1), out int port)
            && port > 0
            && port < 65536
            ? new StorageClient(text.Substring(0, colon), port, token ?? "", name, log)
            : null;
    }

    internal bool IsConnected => control.Up && bulk.Up;

    // Node id and registry epoch as the body of Identify; null until the node has registered.
    private volatile byte[] identity;
    private volatile bool fenced;

    /// <summary>True once this node was fenced: every call answers <see cref="StoreCode.Unavailable"/>.</summary>
    internal bool IsFenced => fenced;

    /// <summary>
    /// SE-2446: tells the service which node epoch this is, now and after every reconnect. The service
    /// then asks the Registry before each write and refuses it once that epoch is dead.
    /// </summary>
    internal void IdentifyAs(string node, long epoch)
    {
        identity = new Body().Str(node).U64((ulong)epoch).Bytes();
        control.Identify();
        bulk.Identify();
    }

    /// <summary>
    /// SE-2446: the Registry rejected this node for good, or the service refused a write because of it.
    /// Nothing leaves this node any more: what a fenced node would store belongs to a timeline the
    /// cluster rolled back. Calls answer Unavailable at once, with the reason as the detail.
    /// </summary>
    internal void Fence(string reason)
    {
        if (fenced)
            return;
        fenced = true;
        log?.Invoke("shared store closed, this node is fenced: " + reason);
        control.Fence();
        bulk.Fence();
    }

    /// <summary>Round trip of the last ping on the record connection, in milliseconds; -1 before the first.</summary>
    internal double LastPingMilliseconds => control.LastPingMilliseconds;

    public void Dispose()
    {
        control.Dispose();
        bulk.Dispose();
    }

    private sealed class Reply
    {
        public byte Status;
        public byte[] Body = Array.Empty<byte>();
    }

    private static readonly Reply Down = new Reply { Status = Unreachable };
    private static readonly Reply Refused = new Reply { Status = Fenced };

    private sealed class Pending
    {
        public uint Id;
        public TaskCompletionSource<Reply> Done;
        public volatile Stream Sink;
        public Action<Reply> Callback;
    }

    private sealed class Connection : IDisposable
    {
        private readonly StorageClient owner;
        private readonly string host;
        private readonly int port;
        private readonly string token;
        private readonly string name;
        private readonly Action<string> log;
        private readonly ConcurrentDictionary<uint, Pending> pending = new();
        private readonly SemaphoreSlim writing = new SemaphoreSlim(1, 1);
        private readonly CancellationTokenSource stop = new CancellationTokenSource();
        private Socket socket;
        private NetworkStream stream;
        private int nextId;
        private long lastReceived;
        private bool reportedDown;
        public volatile bool Up;
        public double LastPingMilliseconds = -1;

        public Connection(
            StorageClient owner,
            string host,
            int port,
            string token,
            string name,
            Action<string> log
        )
        {
            this.owner = owner;
            this.host = host;
            this.port = port;
            this.token = token;
            this.name = name;
            this.log = log;
            Task.Run(Run);
            Task.Run(Watch);
        }

        public void Dispose()
        {
            stop.Cancel();
            Drop();
        }

        private void Drop()
        {
            Up = false;
            try
            {
                Volatile.Read(ref socket)?.Dispose();
            }
            catch (Exception) { }
        }

        private void FailPending(Reply with = null)
        {
            foreach (uint id in pending.Keys)
                if (pending.TryRemove(id, out Pending waiting))
                    Complete(waiting, with ?? Down);
        }

        /// <summary>Answers what is in flight as refused; later calls never reach the wire.</summary>
        public void Fence() => FailPending(Refused);

        // The identity the service of this connection was last told.
        private byte[] identified;

        /// <summary>Sends the node's identity when this connection has not sent it yet.</summary>
        public void Identify()
        {
            byte[] identity = owner.identity;
            if (identity == null || !Up || ReferenceEquals(identity, Volatile.Read(ref identified)))
                return;
            Volatile.Write(ref identified, identity);
            // A service from before SE-2446 answers Invalid and goes on without the check.
            _ = Send(IdentifyNode, identity, new Pending());
        }

        private static void Complete(Pending waiting, Reply reply)
        {
            waiting.Done?.TrySetResult(reply);
            waiting.Callback?.Invoke(reply);
        }

        /// <summary>Connects, says hello and reads answers until the connection ends; then again.</summary>
        private async Task Run()
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    var connecting = new Socket(SocketType.Stream, ProtocolType.Tcp)
                    {
                        NoDelay = true,
                    };
                    // The watch also ends a connection that got no answer to its hello.
                    Interlocked.Exchange(ref lastReceived, Stopwatch());
                    Volatile.Write(ref socket, connecting);
                    Task connect = connecting.ConnectAsync(host, port);
                    if (
                        await Task.WhenAny(connect, Task.Delay(3000, stop.Token))
                            .ConfigureAwait(false) != connect
                    )
                        throw new TimeoutException("connect timed out");
                    await connect.ConfigureAwait(false);
                    stream = new NetworkStream(connecting, false);
                    Interlocked.Exchange(ref lastReceived, Stopwatch());
                    byte[] hello = new Body().U16(Protocol).Str(token).Str(name).Bytes();
                    await WriteFrame(Hello, 0, hello, null, 0, 0).ConfigureAwait(false);
                    var head = new byte[9];
                    (byte kind, uint _, byte[] body) = await ReadFrame(head).ConfigureAwait(false);
                    if (kind != ReplyFrame || body.Length == 0 || body[0] != Ok)
                        throw new IOException(
                            "the storage service refused the connection (status "
                                + (body.Length > 0 ? body[0] : 255)
                                + ")"
                        );
                    // Before the first call of the connection, so no write of an identified node goes unchecked.
                    byte[] identity = owner.identity;
                    Volatile.Write(ref identified, identity);
                    if (identity != null)
                    {
                        await WriteFrame(IdentifyNode, 0, identity, null, 0, 0)
                            .ConfigureAwait(false);
                        await ReadFrame(head).ConfigureAwait(false);
                    }
                    Up = true;
                    // The node registered while this connection said hello.
                    Identify();
                    if (reportedDown)
                        log?.Invoke($"storage {name}: connected to {host}:{port}");
                    reportedDown = false;
                    while (true)
                    {
                        (kind, uint id, body) = await ReadFrame(head).ConfigureAwait(false);
                        if (kind == DataFrame)
                        {
                            Stream sink = pending.TryGetValue(id, out Pending reading)
                                ? reading.Sink
                                : null;
                            if (sink != null)
                                await sink.WriteAsync(body, 0, body.Length).ConfigureAwait(false);
                        }
                        else if (
                            kind == ReplyFrame
                            && body.Length > 0
                            && pending.TryRemove(id, out Pending waiting)
                        )
                        {
                            var rest = new byte[body.Length - 1];
                            Buffer.BlockCopy(body, 1, rest, 0, rest.Length);
                            if (body[0] == Fenced)
                                owner.Fence(
                                    "the storage service refused a write of a dead node epoch"
                                );
                            Complete(waiting, new Reply { Status = body[0], Body = rest });
                        }
                    }
                }
                catch (Exception e)
                {
                    if (!reportedDown && !stop.IsCancellationRequested)
                        log?.Invoke(
                            $"storage {name}: {host}:{port} unreachable ({e.Message}); calls answer Unavailable until it is back"
                        );
                    reportedDown = true;
                }
                Drop();
                FailPending();
                try
                {
                    await Task.Delay(1000, stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
            }
        }

        /// <summary>Pings, and drops a connection that has been silent for too long.</summary>
        private async Task Watch()
        {
            while (!stop.IsCancellationRequested)
            {
                TimeSpan dead = owner.DeadAfter;
                try
                {
                    await Task.Delay(
                            TimeSpan.FromMilliseconds(dead.TotalMilliseconds / 3),
                            stop.Token
                        )
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                if (Stopwatch() - Interlocked.Read(ref lastReceived) > dead.TotalMilliseconds)
                {
                    Drop();
                    continue;
                }
                if (!Up)
                    continue;
                long sent = Stopwatch();
                _ = Send(
                    Ping,
                    Array.Empty<byte>(),
                    new Pending
                    {
                        Callback = reply =>
                        {
                            if (reply.Status == Ok)
                                LastPingMilliseconds = Stopwatch() - sent;
                        },
                    }
                );
            }
        }

        private static long Stopwatch() =>
            System.Diagnostics.Stopwatch.GetTimestamp()
            * 1000
            / System.Diagnostics.Stopwatch.Frequency;

        private async Task<(byte, uint, byte[])> ReadFrame(byte[] head)
        {
            await ReadExactly(head, 9).ConfigureAwait(false);
            int length = BitConverter.ToInt32(head, 0);
            if (length < 5 || length > MaxFrame)
                throw new IOException("frame of " + length + " bytes");
            var body = new byte[length - 5];
            await ReadExactly(body, body.Length).ConfigureAwait(false);
            return (head[4], BitConverter.ToUInt32(head, 5), body);
        }

        private async Task ReadExactly(byte[] buffer, int count)
        {
            int read = 0;
            while (read < count)
            {
                int n = await stream.ReadAsync(buffer, read, count - read).ConfigureAwait(false);
                if (n == 0)
                    throw new EndOfStreamException("the storage service closed the connection");
                read += n;
                Interlocked.Exchange(ref lastReceived, Stopwatch());
            }
        }

        private async Task WriteFrame(
            byte kind,
            uint id,
            byte[] body,
            byte[] tail,
            int tailOffset,
            int tailCount
        )
        {
            var head = new byte[9 + body.Length];
            BitConverter.GetBytes(5 + body.Length + tailCount).CopyTo(head, 0);
            head[4] = kind;
            BitConverter.GetBytes(id).CopyTo(head, 5);
            Buffer.BlockCopy(body, 0, head, 9, body.Length);
            await writing.WaitAsync().ConfigureAwait(false);
            try
            {
                await stream.WriteAsync(head, 0, head.Length).ConfigureAwait(false);
                if (tailCount > 0)
                    await stream.WriteAsync(tail, tailOffset, tailCount).ConfigureAwait(false);
            }
            finally
            {
                writing.Release();
            }
        }

        /// <summary>Sends a request; its answer goes to <paramref name="waiting"/>. False when the connection is down.</summary>
        public async Task<bool> Send(
            byte kind,
            byte[] body,
            Pending waiting,
            byte[] tail = null,
            int tailOffset = 0,
            int tailCount = 0
        )
        {
            if (!Up || owner.fenced)
            {
                Complete(waiting, owner.fenced ? Refused : Down);
                return false;
            }
            uint id = unchecked((uint)Interlocked.Increment(ref nextId));
            waiting.Id = id;
            pending[id] = waiting;
            try
            {
                await WriteFrame(kind, id, body, tail, tailOffset, tailCount).ConfigureAwait(false);
                // The connection may have gone down between the check and the registration.
                if (!Up && pending.TryRemove(id, out _))
                {
                    Complete(waiting, Down);
                    return false;
                }
                return true;
            }
            catch (Exception)
            {
                if (pending.TryRemove(id, out _))
                    Complete(waiting, Down);
                Drop();
                return false;
            }
        }

        /// <summary>One request and its answer, within the deadline.</summary>
        public async Task<Reply> Call(
            byte kind,
            byte[] body,
            TimeSpan timeout,
            CancellationToken cancel,
            Stream sink = null
        )
        {
            var waiting = new Pending
            {
                Done = new TaskCompletionSource<Reply>(
                    TaskCreationOptions.RunContinuationsAsynchronously
                ),
                Sink = sink,
            };
            await Send(kind, body, waiting).ConfigureAwait(false);
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            {
                Task late = Task.Delay(timeout, deadline.Token);
                if (
                    await Task.WhenAny(waiting.Done.Task, late).ConfigureAwait(false)
                    != waiting.Done.Task
                )
                {
                    // A download that ran out of time must stop writing into the caller's stream.
                    waiting.Sink = null;
                    pending.TryRemove(waiting.Id, out _);
                    return new Reply { Status = TimedOut };
                }
                deadline.Cancel();
                return await waiting.Done.Task.ConfigureAwait(false);
            }
        }
    }

    /// <summary>Little-endian request body writer.</summary>
    private sealed class Body
    {
        private readonly MemoryStream stream = new MemoryStream();

        public Body U8(byte value)
        {
            stream.WriteByte(value);
            return this;
        }

        public Body Raw(byte[] value)
        {
            stream.Write(value, 0, value.Length);
            return this;
        }

        public Body U16(ushort value) => Raw(BitConverter.GetBytes(value));

        public Body U32(uint value) => Raw(BitConverter.GetBytes(value));

        public Body U64(ulong value) => Raw(BitConverter.GetBytes(value));

        public Body Str(string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value ?? "");
            return U16((ushort)bytes.Length).Raw(bytes);
        }

        public Body Blob(byte[] value) => U32((uint)value.Length).Raw(value);

        public Body Condition(StoreCondition condition) =>
            condition.Kind == StoreConditionKind.Any ? U8(0)
            : condition.Kind == StoreConditionKind.Absent ? U8(1)
            : U8(2).Raw(FromHex(condition.Version));

        public byte[] Bytes() => stream.ToArray();
    }

    private static string Hex(byte[] bytes, int offset, int count) =>
        BitConverter.ToString(bytes, offset, count).Replace("-", "").ToLowerInvariant();

    /// <summary>A version as its 16 bytes; a malformed one becomes a version nothing has.</summary>
    private static byte[] FromHex(string version)
    {
        var bytes = new byte[16];
        if (version != null && version.Length == 32)
            for (int i = 0; i < 16; i++)
                if (
                    !byte.TryParse(
                        version.Substring(i * 2, 2),
                        System.Globalization.NumberStyles.HexNumber,
                        null,
                        out bytes[i]
                    )
                )
                    return new byte[16];
        return bytes;
    }

    private static DateTime FromMilliseconds(long milliseconds) =>
        new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(milliseconds);

    internal const string FencedDetail =
        "this node is fenced: the cluster no longer accepts what it stores";

    private static StoreCode Code(byte status) =>
        status switch
        {
            Ok => StoreCode.Ok,
            NotFound => StoreCode.NotFound,
            Conflict => StoreCode.Conflict,
            NotModified => StoreCode.NotModified,
            TooLarge => StoreCode.TooLarge,
            NoSpace => StoreCode.NoSpace,
            Invalid => StoreCode.Invalid,
            TimedOut => StoreCode.Timeout,
            // Unauthorized and internal errors of the service are not the caller's to handle. Neither is a
            // fence (SE-2446) or a write the Registry gave no verdict on: both read as storage out of reach.
            _ => StoreCode.Unavailable,
        };

    /// <summary>A failed answer as a result; a conflict carries the current version (after <paramref name="skip"/> bytes).</summary>
    private static StoreResult Failed(Reply reply, int skip = 0, int failedOp = -1)
    {
        string version =
            reply.Status == Conflict && reply.Body.Length >= skip + 17 && reply.Body[skip] != 0
                ? Hex(reply.Body, skip + 1, 16)
                : null;
        string detail =
            reply.Status == Invalid && reply.Body.Length >= skip + 2
                ? Encoding.UTF8.GetString(
                    reply.Body,
                    skip + 2,
                    Math.Min(BitConverter.ToUInt16(reply.Body, skip), reply.Body.Length - skip - 2)
                )
            : reply.Status == Fenced ? FencedDetail
            : null;
        return new StoreResult(Code(reply.Status), version, failedOp: failedOp, detail: detail);
    }

    public async Task<StoreResult> GetAsync(
        string key,
        string unlessVersion,
        CancellationToken cancel
    )
    {
        Body body = new Body().Str(key);
        body = unlessVersion == null ? body.U8(0) : body.U8(1).Raw(FromHex(unlessVersion));
        Reply reply = await control
            .Call(Get, body.Bytes(), CallTimeout, cancel)
            .ConfigureAwait(false);
        if (reply.Status == NotModified)
            return new StoreResult(StoreCode.NotModified, unlessVersion);
        if (reply.Status != Ok || reply.Body.Length < 28)
            return Failed(reply);
        var data = new byte[BitConverter.ToInt32(reply.Body, 24)];
        Buffer.BlockCopy(reply.Body, 28, data, 0, data.Length);
        return new StoreResult(
            StoreCode.Ok,
            Hex(reply.Body, 0, 16),
            data,
            data.Length,
            FromMilliseconds(BitConverter.ToInt64(reply.Body, 16))
        );
    }

    public async Task<StoreResult> StatAsync(string key, CancellationToken cancel)
    {
        // Hashing a large blob the service has not hashed yet can take longer than a record call.
        Reply reply = await control
            .Call(
                Stat,
                new Body().Str(key).Bytes(),
                TimeSpan.FromSeconds(CallTimeout.TotalSeconds * 4),
                cancel
            )
            .ConfigureAwait(false);
        return reply.Status == Ok && reply.Body.Length >= 32
            ? new StoreResult(
                StoreCode.Ok,
                Hex(reply.Body, 0, 16),
                size: BitConverter.ToInt64(reply.Body, 24),
                modifiedUtc: FromMilliseconds(BitConverter.ToInt64(reply.Body, 16))
            )
            : Failed(reply);
    }

    public async Task<StoreListing> ListAsync(string prefix, bool shallow, CancellationToken cancel)
    {
        var entries = new List<StoreEntry>();
        string after = "";
        while (true)
        {
            byte[] body = new Body()
                .Str(prefix)
                .Str(after)
                .U32(ListPage)
                .U8((byte)(shallow ? 1 : 0))
                .Bytes();
            Reply reply = await control.Call(List, body, CallTimeout, cancel).ConfigureAwait(false);
            if (reply.Status != Ok || reply.Body.Length < 5)
                return new StoreListing(Code(reply.Status == Ok ? Unreachable : reply.Status));
            bool more = reply.Body[0] != 0;
            int count = BitConverter.ToInt32(reply.Body, 1);
            int at = 5;
            for (int i = 0; i < count; i++)
            {
                int length = BitConverter.ToUInt16(reply.Body, at);
                string key = Encoding.UTF8.GetString(reply.Body, at + 2, length);
                at += 2 + length;
                entries.Add(
                    new StoreEntry(
                        key,
                        reply.Body[at] != 0,
                        BitConverter.ToInt64(reply.Body, at + 1),
                        FromMilliseconds(BitConverter.ToInt64(reply.Body, at + 9))
                    )
                );
                at += 17;
                after = key;
            }
            if (!more || count == 0)
                return new StoreListing(StoreCode.Ok, entries);
        }
    }

    public async Task<StoreResult> DownloadAsync(
        string key,
        Stream destination,
        CancellationToken cancel
    )
    {
        byte[] body = new Body().Str(key).U64(0).U64(0).Bytes();
        Reply reply = await bulk.Call(Read, body, TransferTimeout, cancel, destination)
            .ConfigureAwait(false);
        return reply.Status == Ok && reply.Body.Length >= 16
            ? new StoreResult(
                StoreCode.Ok,
                size: BitConverter.ToInt64(reply.Body, 0),
                modifiedUtc: FromMilliseconds(BitConverter.ToInt64(reply.Body, 8))
            )
            : Failed(reply);
    }

    /// <summary>
    /// Sends the blob's chunks back to back. It does not wait for the last acknowledgements: a chunk the
    /// service refused is remembered and reported when the upload is committed, which saves a round trip.
    /// </summary>
    public async Task<StoreUpload> StageAsync(string key, Stream source, CancellationToken cancel)
    {
        Guid id = Guid.NewGuid();
        byte[] idBytes = id.ToByteArray();
        long expected = source.CanSeek ? source.Length - source.Position : 0;
        byte failed = Ok;
        void Note(Reply reply)
        {
            if (reply.Status != Ok && failed == Ok)
                failed = reply.Status;
        }
        StoreUpload Fail(byte status)
        {
            return new StoreUpload(Code(status), key, id, 0, null);
        }
        if (
            !await bulk.Send(
                    UploadBegin,
                    new Body().Raw(idBytes).Str(key).U64((ulong)expected).Bytes(),
                    new Pending { Callback = Note }
                )
                .ConfigureAwait(false)
        )
            return Fail(Unreachable);
        using (var window = new SemaphoreSlim(UploadWindow, UploadWindow))
        using (var sha = SHA256.Create())
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel))
        {
            deadline.CancelAfter(TransferTimeout);
            // The semaphore outlives late acknowledgements only as an object; releasing it after disposal is ignored.
            bool closed = false;
            var buffer = new byte[Chunk];
            long size = 0;
            try
            {
                while (true)
                {
                    int n = 0;
                    // Fill the chunk: streams may return short reads.
                    while (n < buffer.Length)
                    {
                        int read = await source
                            .ReadAsync(buffer, n, buffer.Length - n, deadline.Token)
                            .ConfigureAwait(false);
                        if (read == 0)
                            break;
                        n += read;
                    }
                    if (n == 0)
                        break;
                    sha.TransformBlock(buffer, 0, n, null, 0);
                    await window.WaitAsync(deadline.Token).ConfigureAwait(false);
                    if (failed != Ok)
                        return Fail(failed);
                    var acknowledged = new Pending
                    {
                        Callback = reply =>
                        {
                            Note(reply);
                            lock (window)
                                if (!closed)
                                    window.Release();
                        },
                    };
                    if (
                        !await bulk.Send(
                                UploadChunk,
                                new Body().Raw(idBytes).U64((ulong)size).Bytes(),
                                acknowledged,
                                buffer,
                                0,
                                n
                            )
                            .ConfigureAwait(false)
                    )
                        return Fail(Unreachable);
                    size += n;
                    if (n < buffer.Length)
                        break;
                }
                sha.TransformFinalBlock(buffer, 0, 0);
                if (failed != Ok)
                    return Fail(failed);
                // Later failures surface at the commit.
                return new StoreUpload(StoreCode.Ok, key, id, size, sha.Hash);
            }
            catch (OperationCanceledException)
            {
                return Fail(TimedOut);
            }
            finally
            {
                lock (window)
                    closed = true;
                if (failed != Ok)
                    failedUploads[id] = failed;
            }
        }
    }

    public async Task<StoreResult> BatchAsync(IReadOnlyList<StoreOp> ops, CancellationToken cancel)
    {
        var body = new Body().U16((ushort)ops.Count);
        bool commits = false;
        foreach (StoreOp op in ops)
            switch (op.Kind)
            {
                case StoreOpKind.Put:
                    body.U8(Put).Str(op.Key).Condition(op.Condition).Blob(op.Data);
                    break;
                case StoreOpKind.Delete:
                    body.U8(Delete).Str(op.Key).Condition(op.Condition);
                    break;
                default:
                    commits = true;
                    body.U8(UploadCommit)
                        .Raw(op.Upload.Id.ToByteArray())
                        .Str(op.Key)
                        .Condition(op.Condition)
                        .U64((ulong)op.Upload.Size)
                        .Raw(op.Upload.Sha256);
                    break;
            }
        byte[] bytes = body.Bytes();
        if (bytes.Length > MaxFrame - 16)
            return new StoreResult(StoreCode.TooLarge, detail: "batch");
        // A commit goes down the blob connection, behind the chunks it commits.
        Reply reply = commits
            ? await bulk.Call(Batch, bytes, TransferTimeout, cancel).ConfigureAwait(false)
            : await control.Call(Batch, bytes, CallTimeout, cancel).ConfigureAwait(false);
        if (reply.Status == Ok)
            return new StoreResult(
                StoreCode.Ok,
                reply.Body.Length >= 16 ? Hex(reply.Body, reply.Body.Length - 16, 16) : null
            );
        int failedOp = reply.Body.Length >= 2 ? BitConverter.ToUInt16(reply.Body, 0) : -1;
        // The commit of an upload that lost a chunk fails as invalid; the chunk's own failure says why.
        if (
            reply.Status == Invalid
            && failedOp >= 0
            && failedOp < ops.Count
            && ops[failedOp].Upload != null
            && failedUploads.TryRemove(ops[failedOp].Upload.Id, out byte chunkFailure)
        )
            return new StoreResult(Code(chunkFailure), failedOp: failedOp);
        return Failed(reply, 2, failedOp);
    }
}
