using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using ClusterPlugin;
using PluginSdk.Clustering;
using PluginSdk.Storage;

// SE-2282: the storage client of the cluster plugin, as a node on a region host uses it. A real
// cluster-storage process serves a scratch root; the client reaches it through a proxy in this process
// that delays each direction by half the round trip (default 138 ms, the measured region link) and can
// cut the link the way a dead tunnel does: packets vanish, no connection is closed.

int rtt = 138;
for (int i = 0; i < args.Length - 1; i++)
    if (args[i] == "--rtt")
        rtt = int.Parse(args[i + 1]);

int failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine((ok ? "PASS " : "FAIL ") + what);
    if (!ok)
        failures++;
}

string repo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
string binary =
    Environment.GetEnvironmentVariable("CLUSTER_STORAGE_BIN")
    ?? Path.Combine(repo, "GatewayRs/target/release/cluster-storage");

// On disk, not /tmp: that is RAM on some hosts.
string scratch = Path.Combine(
    Environment.GetEnvironmentVariable("CLUSTER_STORAGE_TEST_DIR")
        ?? Path.Combine(repo, "GatewayRs/target/tmp"),
    "storage-client-" + Environment.ProcessId
);
string root = Path.Combine(scratch, "root");
Directory.CreateDirectory(root);

int FreePort()
{
    var probe = new TcpListener(IPAddress.Loopback, 0);
    probe.Start();
    int port = ((IPEndPoint)probe.LocalEndpoint).Port;
    probe.Stop();
    return port;
}

int serverPort = FreePort();
Process StartServer(int? onPort = null, string serveRoot = null, string registry = null)
{
    int port = onPort ?? serverPort;
    var start = new ProcessStartInfo(binary) { RedirectStandardError = true };
    foreach (
        string arg in new[]
        {
            "serve",
            "--root",
            serveRoot ?? root,
            "--listen",
            "127.0.0.1:" + port,
            "--min-free-gib",
            "0",
        }
    )
        start.ArgumentList.Add(arg);
    if (registry != null)
    {
        start.ArgumentList.Add("--registry");
        start.ArgumentList.Add(registry);
    }
    start.Environment["CLUSTER_STORAGE_TOKEN"] = "check-token";
    Process process = Process.Start(start)!;
    process.ErrorDataReceived += (_, _) => { };
    process.BeginErrorReadLine();
    for (int i = 0; i < 200; i++)
    {
        try
        {
            using var probe = new TcpClient();
            probe.Connect(IPAddress.Loopback, port);
            return process;
        }
        catch (SocketException)
        {
            Thread.Sleep(25);
        }
    }
    throw new InvalidOperationException("cluster-storage did not start: " + binary);
}

Process server = StartServer();
var proxy = new DelayProxy(serverPort, rtt / 2);
var logs = new List<string>();
StorageClient NewClient(string name, string token = "check-token") =>
    new StorageClient(
        "127.0.0.1",
        proxy.Port,
        token,
        name,
        line =>
        {
            lock (logs)
                logs.Add(line);
        }
    )
    {
        DeadAfter = TimeSpan.FromSeconds(3),
    };

async Task WaitConnected(StorageClient client, int seconds = 10)
{
    var waited = Stopwatch.StartNew();
    while (!client.IsConnected && waited.Elapsed.TotalSeconds < seconds)
        await Task.Delay(20);
}

byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);
byte[] Blob(int size, int seed)
{
    var data = new byte[size];
    new Random(seed).NextBytes(data);
    return data;
}

// Latency of an operation: median of a few rounds, in ms.
var timings = new List<(string Name, double Median, double Worst, int RoundTrips)>();
async Task Time(string name, int roundTrips, int rounds, Func<int, Task> operation)
{
    var samples = new List<double>();
    for (int round = 0; round < rounds; round++)
    {
        var watch = Stopwatch.StartNew();
        await operation(round);
        samples.Add(watch.Elapsed.TotalMilliseconds);
    }
    samples.Sort();
    timings.Add((name, samples[samples.Count / 2], samples[^1], roundTrips));
}

try
{
    const string Id = "Storage Client Checks";
    PluginCluster.BindOwner(Id, typeof(DelayProxy).Assembly);
    string prefix = "plugins/" + PluginStorage.FolderName(Id) + "/";
    string Disk(string key) => Path.Combine(root, prefix + key);

    StorageClient node1 = NewClient("node-1");
    StorageClient node2 = NewClient("node-2");
    await WaitConnected(node1);
    await WaitConnected(node2);
    Check(node1.IsConnected && node2.IsConnected, "two nodes connect through the proxy");

    // --- Through the SDK facility, as a plugin calls it.
    Check(
        PluginStorage.RegisterStoreProvider(node1),
        "the client registers as the SDK's store provider"
    );
    Environment.SetEnvironmentVariable("CLUSTER_NODE_ID", "node-1");
    Environment.SetEnvironmentVariable(
        PluginStorage.StorageServiceVariable,
        "tcp://127.0.0.1:" + proxy.Port
    );
    SharedStore store = PluginStorage.GetSharedStore(Id);
    StoreResult created = await store.PutAsync(
        "live.cfg",
        Bytes("<a>1</a>"),
        StoreCondition.Absent
    );
    Check(
        created.Ok && File.ReadAllText(Disk("live.cfg")) == "<a>1</a>",
        "a record put through SharedStore is the file under the plugin's folder on the main host"
    );
    StoreResult read = await store.GetAsync("live.cfg");
    Check(
        read.Ok
            && Encoding.UTF8.GetString(read.Data) == "<a>1</a>"
            && read.Version == created.Version,
        "get returns the content and the version"
    );
    Check(
        read.Version
            == BitConverter
                .ToString(System.Security.Cryptography.SHA256.HashData(read.Data), 0, 16)
                .Replace("-", "")
                .ToLowerInvariant(),
        "the version is the content hash, the same as the SDK's file backend computes"
    );
    Check(
        (await store.GetAsync("live.cfg", read.Version)).Code == StoreCode.NotModified,
        "a conditional get of an unchanged record is NotModified"
    );
    StoreResult conflict = await store.PutAsync(
        "live.cfg",
        Bytes("<a>2</a>"),
        StoreCondition.Absent
    );
    Check(
        conflict.Code == StoreCode.Conflict && conflict.Version == created.Version,
        "a second create is a conflict that names the current version"
    );
    Check(
        (
            await store.PutAsync(
                "live.cfg",
                Bytes("<a>2</a>"),
                StoreCondition.IfVersion(read.Version)
            )
        ).Ok,
        "compare-and-set with the version read succeeds"
    );
    Check(
        (
            await store.PutAsync(
                "live.cfg",
                Bytes("<a>3</a>"),
                StoreCondition.IfVersion(read.Version)
            )
        ).Code == StoreCode.Conflict,
        "compare-and-set with a stale version is a conflict"
    );
    Check(
        (await store.GetAsync("missing")).Code == StoreCode.NotFound,
        "a missing record is NotFound"
    );
    StoreListing listing = await store.ListAsync();
    Check(
        listing.Ok && listing.Entries.Count == 1 && listing.Entries[0].Key == "live.cfg",
        "a listing has keys relative to the plugin"
    );

    byte[] grid = Blob(5 * 1024 * 1024 + 123, 1);
    StoreUpload staged = await store.StageAsync("GridBlobs/7/a.sbc", new MemoryStream(grid));
    StoreResult saved = await store.BatchAsync(
        new[]
        {
            StoreOp.Commit(staged, StoreCondition.Absent),
            StoreOp.Put("Players/7.xml", Bytes("a"), StoreCondition.Absent),
        }
    );
    Check(
        staged.Ok
            && saved.Ok
            && File.ReadAllBytes(Disk("GridBlobs/7/a.sbc")).AsSpan().SequenceEqual(grid),
        "a staged blob and its record commit in one batch"
    );
    var back = new MemoryStream();
    StoreResult download = await store.DownloadAsync("GridBlobs/7/a.sbc", back);
    Check(download.Ok && back.ToArray().AsSpan().SequenceEqual(grid), "the blob downloads intact");
    StoreResult refused = await store.BatchAsync(
        new[]
        {
            StoreOp.Delete("GridBlobs/7/a.sbc", StoreCondition.Any),
            StoreOp.Put("Players/7.xml", Bytes("b"), StoreCondition.Absent),
        }
    );
    Check(
        refused.Code == StoreCode.Conflict
            && refused.FailedOp == 1
            && File.Exists(Disk("GridBlobs/7/a.sbc")),
        "a batch with a failing condition applies nothing and names the op"
    );
    Check(
        (
            await store.UploadAsync(
                "GridBlobs/7/a.sbc",
                new MemoryStream(Bytes("other")),
                StoreCondition.Absent
            )
        ).Code == StoreCode.Conflict,
        "a blob is written once"
    );
    Check(
        (await store.DeleteAsync("GridBlobs/7/a.sbc", StoreCondition.Any)).Ok
            && !File.Exists(Disk("GridBlobs/7/a.sbc")),
        "delete removes the entry"
    );
    PluginStorage.UnregisterStoreProvider(node1);

    // --- Two nodes save and load one player's hangar at the same time.
    const int Saves = 12;
    string index = prefix + "Players/9.xml";
    async Task<int> SaveMany(StorageClient node, string tag)
    {
        int conflicts = 0;
        for (int n = 0; n < Saves; n++)
        {
            string name = tag + "-" + n;
            StoreUpload upload = await node.StageAsync(
                prefix + "GridBlobs/9/" + name + ".sbc",
                new MemoryStream(Blob(200_000, n)),
                default
            );
            while (true)
            {
                StoreResult current = await node.GetAsync(index, null, default);
                string lines = current.Ok ? Encoding.UTF8.GetString(current.Data) : "";
                StoreResult put = await node.BatchAsync(
                    new[]
                    {
                        StoreOp.Commit(upload, StoreCondition.Absent),
                        StoreOp.Put(
                            index,
                            Bytes(lines + name + "\n"),
                            StoreCondition.IfVersion(current.Version)
                        ),
                    },
                    default
                );
                if (put.Ok)
                    break;
                if (put.Code != StoreCode.Conflict)
                    throw new InvalidOperationException(
                        "save failed: " + put.Code + " " + put.Detail
                    );
                conflicts++;
            }
        }
        return conflicts;
    }
    int[] saveConflicts = await Task.WhenAll(SaveMany(node1, "n1"), SaveMany(node2, "n2"));
    string[] entries = Encoding
        .UTF8.GetString((await node1.GetAsync(index, null, default)).Data)
        .Split('\n', StringSplitOptions.RemoveEmptyEntries);
    int blobs = (await node1.ListAsync(prefix + "GridBlobs/9/", false, default)).Entries.Count;
    Check(
        entries.Length == 2 * Saves
            && entries.Distinct().Count() == 2 * Saves
            && blobs == 2 * Saves,
        $"two nodes saving one player's grids concurrently: {entries.Length} entries, {blobs} blobs, none lost or doubled ({saveConflicts.Sum()} conflicts retried)"
    );

    async Task<List<string>> LoadAll(StorageClient node, string tag)
    {
        var won = new List<string>();
        foreach (string name in entries)
            while (true)
            {
                StoreResult current = await node.GetAsync(index, null, default);
                var lines = Encoding
                    .UTF8.GetString(current.Data)
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .ToList();
                if (!lines.Remove(name))
                    break;
                // The claim: take the entry out of the index, naming this node in the record.
                StoreResult put = await node.BatchAsync(
                    new[]
                    {
                        StoreOp.Put(
                            index,
                            Bytes(string.Join("\n", lines) + "\n#" + tag + " took " + name + "\n"),
                            StoreCondition.IfVersion(current.Version)
                        ),
                    },
                    default
                );
                if (put.Ok)
                {
                    var blob = new MemoryStream();
                    if (
                        (
                            await node.DownloadAsync(
                                prefix + "GridBlobs/9/" + name + ".sbc",
                                blob,
                                default
                            )
                        ).Ok
                        && blob.Length == 200_000
                    )
                        won.Add(name);
                    await node.BatchAsync(
                        new[]
                        {
                            StoreOp.Delete(
                                prefix + "GridBlobs/9/" + name + ".sbc",
                                StoreCondition.Any
                            ),
                        },
                        default
                    );
                    break;
                }
            }
        return won;
    }
    List<string>[] loaded = await Task.WhenAll(LoadAll(node1, "n1"), LoadAll(node2, "n2"));
    var all = loaded.SelectMany(list => list).ToList();
    Check(
        all.Count == 2 * Saves && all.Distinct().Count() == 2 * Saves,
        $"two nodes loading the same {2 * Saves} grids concurrently: each grid loaded exactly once ({loaded[0].Count} + {loaded[1].Count})"
    );
    Check(
        (await node1.ListAsync(prefix + "GridBlobs/9/", false, default)).Entries.Count == 0,
        "every loaded grid's blob is gone"
    );

    // --- Latencies of the plugin operations at this round trip.
    string player = prefix + "Players/1.xml";
    await node1.BatchAsync(
        new[] { StoreOp.Put(player, Bytes("<Entries/>"), StoreCondition.Any) },
        default
    );
    foreach (
        (string label, int size) in new[] { ("0.5 MB", 512 * 1024), ("34 MB", 34 * 1024 * 1024) }
    )
    {
        byte[] data = Blob(size, size);
        int rounds = size > 1 << 20 ? 2 : 5;
        var versions = new string[rounds];
        await Time(
            $"hangar save, {label} grid",
            2,
            rounds,
            async round =>
            {
                StoreResult current = await node1.GetAsync(player, null, default);
                StoreUpload upload = await node1.StageAsync(
                    $"{prefix}GridBlobs/1/{size}-{round}.sbc",
                    new MemoryStream(data),
                    default
                );
                StoreResult put = await node1.BatchAsync(
                    new[]
                    {
                        StoreOp.Commit(upload, StoreCondition.Absent),
                        StoreOp.Put(
                            player,
                            Bytes($"<Entries n='{size}-{round}'/>"),
                            StoreCondition.IfVersion(current.Version)
                        ),
                    },
                    default
                );
                if (!put.Ok)
                    throw new InvalidOperationException("save: " + put.Code + " " + put.Detail);
            }
        );
        await Time(
            $"hangar load, {label} grid",
            3,
            rounds,
            async round =>
            {
                StoreResult current = await node1.GetAsync(player, null, default);
                StoreResult claim = await node1.BatchAsync(
                    new[]
                    {
                        StoreOp.Put(
                            player,
                            Bytes($"<Entries claimed='{size}-{round}'/>"),
                            StoreCondition.IfVersion(current.Version)
                        ),
                    },
                    default
                );
                var sink = new MemoryStream(size);
                StoreResult blob = await node1.DownloadAsync(
                    $"{prefix}GridBlobs/1/{size}-{round}.sbc",
                    sink,
                    default
                );
                if (!claim.Ok || !blob.Ok || sink.Length != size)
                    throw new InvalidOperationException("load: " + claim.Code + " " + blob.Code);
                versions[round] = claim.Version;
            }
        );
        await Time(
            "hangar remove",
            2,
            rounds,
            async round =>
            {
                StoreResult current = await node1.GetAsync(player, null, default);
                StoreResult put = await node1.BatchAsync(
                    new[]
                    {
                        StoreOp.Put(
                            player,
                            Bytes($"<Entries removed='{size}-{round}'/>"),
                            StoreCondition.IfVersion(current.Version)
                        ),
                        StoreOp.Delete(
                            $"{prefix}GridBlobs/1/{size}-{round}.sbc",
                            StoreCondition.Any
                        ),
                    },
                    default
                );
                if (!put.Ok)
                    throw new InvalidOperationException("remove: " + put.Code);
            }
        );
    }
    await Time(
        "hangar list (get record)",
        1,
        5,
        async _ => await node1.GetAsync(player, null, default)
    );
    StoreResult live = await node1.BatchAsync(
        new[]
        {
            StoreOp.Put(prefix + "live.cfg", Bytes(new string('x', 1400)), StoreCondition.Any),
        },
        default
    );
    await Time(
        "live config poll, unchanged",
        1,
        5,
        async _ =>
        {
            if (
                (await node1.GetAsync(prefix + "live.cfg", live.Version, default)).Code
                != StoreCode.NotModified
            )
                throw new InvalidOperationException("poll");
        }
    );
    await Time(
        "live config change (get + put)",
        2,
        5,
        async round =>
        {
            StoreResult current = await node1.GetAsync(prefix + "live.cfg", null, default);
            live = await node1.BatchAsync(
                new[]
                {
                    StoreOp.Put(
                        prefix + "live.cfg",
                        Bytes(new string('y', 1400) + round),
                        StoreCondition.IfVersion(current.Version)
                    ),
                },
                default
            );
        }
    );
    await Time(
        "home set (get + put)",
        2,
        5,
        async round =>
        {
            StoreResult current = await node1.GetAsync(prefix + "homes/1.xml", null, default);
            await node1.BatchAsync(
                new[]
                {
                    StoreOp.Put(
                        prefix + "homes/1.xml",
                        Bytes("<Homes n='" + round + "'/>"),
                        StoreCondition.IfVersion(current.Version)
                    ),
                },
                default
            );
        }
    );
    byte[] backup = Blob(1_300_000, 5);
    await Time(
        "grid backup write, 1.3 MB + sidecar",
        1,
        5,
        async round =>
        {
            StoreUpload upload = await node1.StageAsync(
                $"{prefix}GridBackups/1/100/{round}.sbc",
                new MemoryStream(backup),
                default
            );
            StoreResult put = await node1.BatchAsync(
                new[]
                {
                    StoreOp.Commit(upload, StoreCondition.Absent),
                    StoreOp.Put(
                        $"{prefix}GridBackups/1/100/{round}.json",
                        Bytes("{}"),
                        StoreCondition.Absent
                    ),
                },
                default
            );
            if (!put.Ok)
                throw new InvalidOperationException("backup: " + put.Code + " " + put.Detail);
        }
    );
    // 20,000 entries written straight to disk, indexed by a server restart.
    for (int owner = 0; owner < 200; owner++)
    {
        string folder = Path.Combine(root, prefix, "GridBackups", "bulk" + owner.ToString("000"));
        Directory.CreateDirectory(folder);
        for (int n = 0; n < 100; n++)
            File.WriteAllText(Path.Combine(folder, n + ".sbc"), "x");
    }
    server.Kill();
    server.WaitForExit();
    server = StartServer();
    await Task.Delay(1500);
    await WaitConnected(node1);
    await WaitConnected(node2);
    Check(node1.IsConnected, "the client reconnects after a server restart");
    int listed = 0;
    await Time(
        "list 20,000 backups (3 pages)",
        3,
        3,
        async _ =>
            listed = (await node1.ListAsync(prefix + "GridBackups/", false, default)).Entries.Count
    );
    Check(listed >= 20_000, $"a listing of {listed} entries comes from the index");
    await Time(
        "list one owner's backups",
        1,
        5,
        async _ => await node1.ListAsync(prefix + "GridBackups/bulk007/", true, default)
    );

    Console.WriteLine();
    Console.WriteLine(
        $"Latency through a {rtt} ms round trip (median / worst, ms; link round trips by design):"
    );
    foreach (var (name, median, worst, roundTrips) in timings)
        Console.WriteLine($"  {name, -38} {median, 8:F0} {worst, 8:F0}   {roundTrips} RT");
    Console.WriteLine();
    if (rtt >= 20)
        foreach (
            var (name, median, _, roundTrips) in timings.Where(t =>
                !t.Name.Contains("MB") && !t.Name.Contains("20,000")
            )
        )
            Check(
                median < (roundTrips + 0.6) * rtt + 60,
                $"{name}: {median:F0} ms is {roundTrips} round trip(s)"
            );

    // --- The link dies in the middle of an upload and of a record call.
    byte[] big = Blob(20 * 1024 * 1024, 9);
    Task<StoreUpload> uploading = node1.StageAsync(
        prefix + "GridBlobs/cut/a.sbc",
        new MemoryStream(big),
        default
    );
    await Task.Delay(Math.Max(rtt, 30));
    proxy.Cut = true;
    var cutAt = Stopwatch.StartNew();
    var callWatch = Stopwatch.StartNew();
    Task<StoreResult> during = node1.GetAsync(player, null, default);
    double callReturned = callWatch.Elapsed.TotalMilliseconds;
    StoreResult duringResult = await during;
    double recordFailedAfter = cutAt.Elapsed.TotalSeconds;
    StoreUpload cutUpload = await uploading;
    StoreResult commit = cutUpload.Ok
        ? await node1.BatchAsync(
            new[] { StoreOp.Commit(cutUpload, StoreCondition.Absent) },
            default
        )
        : new StoreResult(cutUpload.Code);
    double uploadFailedAfter = cutAt.Elapsed.TotalSeconds;
    Check(
        callReturned < 20,
        $"a call on a dead link returns its task without blocking the caller ({callReturned:F1} ms)"
    );
    Check(
        duringResult.Code is StoreCode.Unavailable or StoreCode.Timeout && recordFailedAfter < 5.5,
        $"a record call in flight when the link dies answers {duringResult.Code} after {recordFailedAfter:F1} s"
    );
    Check(
        commit.Code is StoreCode.Unavailable or StoreCode.Timeout && uploadFailedAfter < 12,
        $"an upload in flight when the link dies answers {commit.Code} after {uploadFailedAfter:F1} s"
    );
    // Once the connection is marked down, calls fail at once.
    var down = Stopwatch.StartNew();
    while (node1.IsConnected && down.Elapsed.TotalSeconds < 10)
        await Task.Delay(50);
    var fast = Stopwatch.StartNew();
    StoreResult failFast = await node1.GetAsync(player, null, default);
    StoreUpload failFastUpload = await node1.StageAsync(
        prefix + "GridBlobs/cut/b.sbc",
        new MemoryStream(big),
        default
    );
    StoreListing failFastList = await node1.ListAsync(prefix, false, default);
    Check(
        failFast.Code == StoreCode.Unavailable
            && failFastUpload.Code == StoreCode.Unavailable
            && failFastList.Code == StoreCode.Unavailable
            && fast.Elapsed.TotalMilliseconds < 50,
        $"while the link is down every call answers Unavailable at once ({fast.Elapsed.TotalMilliseconds:F1} ms for three calls)"
    );
    Check(!File.Exists(Disk("GridBlobs/cut/a.sbc")), "the cut upload left no entry");
    // 20 s of link loss in all, then the link is back.
    await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, 20 - cutAt.Elapsed.TotalSeconds)));
    Check(
        (await node1.GetAsync(player, null, default)).Code == StoreCode.Unavailable,
        "still Unavailable 20 s into the link loss"
    );
    proxy.Cut = false;
    var restored = Stopwatch.StartNew();
    await WaitConnected(node1, 15);
    StoreResult retry = await node1.BatchAsync(
        new[]
        {
            StoreOp.Commit(
                await node1.StageAsync(
                    prefix + "GridBlobs/cut/a.sbc",
                    new MemoryStream(big),
                    default
                ),
                StoreCondition.Absent
            ),
        },
        default
    );
    Check(
        retry.Ok && new FileInfo(Disk("GridBlobs/cut/a.sbc")).Length == big.Length,
        $"after the link returns the client reconnects ({restored.Elapsed.TotalSeconds:F1} s) and the retried upload succeeds"
    );
    lock (logs)
        Check(
            logs.Any(line => line.Contains("unreachable"))
                && logs.Any(line => line.Contains("connected")),
            "the client logs the loss and the return once each: "
                + string.Join(" | ", logs.Where(line => line.Contains("node-1 control")))
        );

    // --- A write whose answer was lost: the retry sees a conflict that carries its own content's version.
    StoreResult before = await node1.GetAsync(player, null, default);
    byte[] mine = Bytes("<Entries lost-answer='1'/>");
    proxy.DropAnswers = true;
    StoreResult lost = await node1.BatchAsync(
        new[] { StoreOp.Put(player, mine, StoreCondition.IfVersion(before.Version)) },
        default
    );
    proxy.DropAnswers = false;
    await WaitConnected(node1, 15);
    StoreResult again = await node1.BatchAsync(
        new[] { StoreOp.Put(player, mine, StoreCondition.IfVersion(before.Version)) },
        default
    );
    string mineVersion = BitConverter
        .ToString(System.Security.Cryptography.SHA256.HashData(mine), 0, 16)
        .Replace("-", "")
        .ToLowerInvariant();
    Check(
        lost.Code is StoreCode.Unavailable or StoreCode.Timeout
            && again.Code == StoreCode.Conflict
            && again.Version == mineVersion,
        $"a write whose answer was lost ({lost.Code}) is recognized on retry: the conflict's version is the version of the data sent"
    );

    // --- A wrong token never connects.
    StorageClient intruder = NewClient("intruder", "wrong");
    await Task.Delay(1500);
    Check(
        !intruder.IsConnected
            && (await intruder.GetAsync(player, null, default)).Code == StoreCode.Unavailable,
        "a client with a wrong token stays disconnected"
    );
    intruder.Dispose();
    node1.Dispose();
    node2.Dispose();

    // --- SE-2446: a node epoch the Registry declared dead cannot write, and its store closes.
    // A region node declared Dead behind a cut link has its storage connection back before its heartbeat
    // brings the 409. The service asks the Registry (a stand-in here) before each write of a node.
    var deadEpochs = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>();
    int asked = 0;
    int registryPort = FreePort();
    using var registry = new HttpListener();
    registry.Prefixes.Add($"http://127.0.0.1:{registryPort}/");
    registry.Start();
    _ = Task.Run(async () =>
    {
        try
        {
            while (true)
            {
                HttpListenerContext context = await registry.GetContextAsync();
                Interlocked.Increment(ref asked);
                string who =
                    context.Request.QueryString["node"]
                    + "/"
                    + context.Request.QueryString["epoch"];
                context.Response.StatusCode =
                    context.Request.Url!.AbsolutePath != "/registry/nodes/member"
                    || context.Request.Headers["Authorization"] != "Bearer check-token"
                        ? 400
                    : deadEpochs.ContainsKey(who) ? 409
                    : 200;
                context.Response.Close();
            }
        }
        catch (Exception) { }
    });
    int fencePort = FreePort();
    string fenceRoot = Path.Combine(scratch, "fence-root");
    Directory.CreateDirectory(fenceRoot);
    Process fenceServer = StartServer(fencePort, fenceRoot, "http://127.0.0.1:" + registryPort);
    try
    {
        StorageClient Member(string name, string node, long epoch)
        {
            var client = new StorageClient("127.0.0.1", fencePort, "check-token", name, _ => { });
            client.IdentifyAs(node, epoch);
            return client;
        }
        Task<StoreResult> Home(StorageClient client, string text, StoreCondition condition) =>
            client.BatchAsync(
                new[] { StoreOp.Put("plugins/e/Homes/1.xml", Bytes(text), condition) },
                default
            );
        StorageClient region = Member("region node", "node-2", 7);
        StorageClient main = Member("main node", "node-1", 3);
        await WaitConnected(region);
        await WaitConnected(main);
        StoreResult home = await Home(region, "<Homes at='7'/>", StoreCondition.Absent);
        Check(
            home.Code == StoreCode.Ok && asked == 1,
            $"a member's write goes through once the Registry was asked ({home.Code}, asked {asked}x)"
        );

        deadEpochs["node-2/7"] = true;
        StoreResult zombie = await Home(
            region,
            "<Homes rolled-back='1'/>",
            StoreCondition.IfVersion(home.Version)
        );
        Check(
            zombie.Code == StoreCode.Unavailable
                && zombie.Detail == StorageClient.FencedDetail
                && region.IsFenced,
            $"a dead epoch's write is refused and closes its store: {zombie.Code} \"{zombie.Detail}\""
        );
        int askedAtFence = asked;
        StoreResult zombieRetry = await Home(
            region,
            "<Homes rolled-back='2'/>",
            StoreCondition.Any
        );
        Check(
            zombieRetry.Code == StoreCode.Unavailable && asked == askedAtFence,
            "its retries never reach the service"
        );
        Check(
            File.ReadAllText(Path.Combine(fenceRoot, "plugins/e/Homes/1.xml")) == "<Homes at='7'/>",
            "the record is as the cluster last had it"
        );
        StoreResult other = await Home(
            main,
            "<Homes at='7' by='node-1'/>",
            StoreCondition.IfVersion(home.Version)
        );
        Check(other.Code == StoreCode.Ok && !main.IsFenced, "another node keeps writing");
        StorageClient reborn = Member("node-2 again", "node-2", 8);
        await WaitConnected(reborn);
        StoreResult next = await Home(reborn, "<Homes at='8'/>", StoreCondition.Any);
        Check(next.Code == StoreCode.Ok, "the node's next epoch writes: " + next.Code);

        // The identity goes out again on a new connection: after a service restart the check still holds.
        fenceServer.Kill();
        fenceServer.WaitForExit();
        fenceServer = StartServer(fencePort, fenceRoot, "http://127.0.0.1:" + registryPort);
        await Task.Delay(1500);
        await WaitConnected(main, 15);
        deadEpochs["node-1/3"] = true;
        StoreResult late = await Home(main, "<Homes rolled-back='3'/>", StoreCondition.Any);
        Check(
            late.Code == StoreCode.Unavailable && main.IsFenced,
            "a reconnected node is still known by its epoch: " + late.Code
        );

        // The node hears its 409 first (FenceForRejection): nothing more leaves it.
        int askedBefore = asked;
        reborn.Fence("check");
        StoreResult rejected = await Home(reborn, "<Homes rolled-back='4'/>", StoreCondition.Any);
        StoreResult rejectedRead = await reborn.GetAsync("plugins/e/Homes/1.xml", null, default);
        Check(
            rejected.Code == StoreCode.Unavailable
                && rejectedRead.Code == StoreCode.Unavailable
                && asked == askedBefore
                && File.ReadAllText(Path.Combine(fenceRoot, "plugins/e/Homes/1.xml"))
                    == "<Homes at='8'/>",
            "a fenced node's store answers Unavailable without a call"
        );
        region.Dispose();
        main.Dispose();
        reborn.Dispose();
    }
    finally
    {
        try
        {
            fenceServer.Kill();
            fenceServer.WaitForExit();
        }
        catch (InvalidOperationException) { }
    }
}
finally
{
    try
    {
        server.Kill();
        server.WaitForExit();
    }
    catch (InvalidOperationException) { }
    proxy.Dispose();
    Directory.Delete(scratch, true);
}

Console.WriteLine(failures == 0 ? "ALL PASS" : failures + " FAILED");
return failures == 0 ? 0 : 1;

/// <summary>A TCP proxy that delays each direction and can drop traffic without closing connections.</summary>
sealed class DelayProxy : IDisposable
{
    private readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
    private readonly int target;
    private readonly int delay;
    private readonly CancellationTokenSource stop = new CancellationTokenSource();

    /// <summary>Both directions vanish, as on a dead tunnel.</summary>
    public volatile bool Cut;

    /// <summary>Only the server's answers vanish.</summary>
    public volatile bool DropAnswers;
    public int Port { get; }

    public DelayProxy(int target, int delayMilliseconds)
    {
        this.target = target;
        delay = delayMilliseconds;
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Accept();
    }

    private async Task Accept()
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient near;
            try
            {
                near = await listener.AcceptTcpClientAsync(stop.Token);
            }
            catch (Exception)
            {
                return;
            }
            if (Cut)
            {
                // A SYN into a dead tunnel gets no answer: hold the connection without serving it.
                _ = Task.Delay(60_000).ContinueWith(_ => near.Dispose());
                continue;
            }
            var far = new TcpClient { NoDelay = true };
            near.NoDelay = true;
            try
            {
                await far.ConnectAsync(IPAddress.Loopback, target);
            }
            catch (SocketException)
            {
                near.Dispose();
                continue;
            }
            _ = Pump(near, far, false);
            _ = Pump(far, near, true);
        }
    }

    private async Task Pump(TcpClient from, TcpClient to, bool answers)
    {
        // Reader and delayed writer are decoupled so that the delay does not limit the throughput.
        var queue = System.Threading.Channels.Channel.CreateUnbounded<(long Due, byte[] Data)>();
        Task writer = Task.Run(async () =>
        {
            try
            {
                await foreach ((long due, byte[] data) in queue.Reader.ReadAllAsync())
                {
                    long wait = due - Environment.TickCount64;
                    if (wait > 0)
                        await Task.Delay((int)wait);
                    if (Cut || answers && DropAnswers)
                        continue;
                    await to.GetStream().WriteAsync(data);
                }
            }
            catch (Exception) { }
            to.Dispose();
        });
        var buffer = new byte[64 << 10];
        try
        {
            while (true)
            {
                int n = await from.GetStream().ReadAsync(buffer);
                if (n == 0)
                    break;
                if (Cut || answers && DropAnswers)
                    continue;
                queue.Writer.TryWrite(
                    (Environment.TickCount64 + delay, buffer.AsSpan(0, n).ToArray())
                );
            }
        }
        catch (Exception) { }
        queue.Writer.TryComplete();
        await writer;
    }

    public void Dispose()
    {
        stop.Cancel();
        listener.Stop();
    }
}
