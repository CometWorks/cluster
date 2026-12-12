using System.Security.Cryptography;
using ClusterPlugin;

var root = Directory.CreateTempSubdirectory();
try
{
    byte[] bytes = [1, 2, 3];
    string hash = Convert.ToHexString(SHA256.HashData(bytes));
    string path = VoxelBaseCache.FileName(root.FullName, "moon", 12, hash);
    if (
        VoxelBaseCache.Read(path, 3, hash) != null
        || VoxelBaseCache.FileName(root.FullName, "moon", 12, "../file") != null
    )
        throw new Exception("Invalid cache hit");
    Parallel.For(0, 8, _ => VoxelBaseCache.Store(path, bytes));
    if (
        !VoxelBaseCache.Read(path, 3, hash).SequenceEqual(bytes)
        || VoxelBaseCache.Read(path, 2, hash) != null
        || path == VoxelBaseCache.FileName(root.FullName, "moon", 13, hash)
        || path == VoxelBaseCache.FileName(root.FullName, "earth", 12, hash)
    )
        throw new Exception("Invalid cached base");
    File.WriteAllBytes(path, [3, 2, 1]);
    if (VoxelBaseCache.Read(path, 3, hash) != null)
        throw new Exception("Corrupt cache hit");
    VoxelBaseCache.Store(path, bytes);
    if (!VoxelBaseCache.Read(path, 3, hash).SequenceEqual(bytes))
        throw new Exception("Failed recovery");
    Console.WriteLine(
        "PASS cold, concurrent fill, warm, version, storage, length, corruption and recovery"
    );
    string other = VoxelBaseCache.FileName(root.FullName, "earth", 1, hash);
    VoxelBaseCache.Store(other, bytes);
    foreach (long version in new long[] { 13, 9, 14 })
        VoxelBaseCache.Store(VoxelBaseCache.FileName(root.FullName, "moon", version, hash), bytes);
    var kept = Directory
        .GetFiles(Path.GetDirectoryName(path))
        .Select(Path.GetFileName)
        .Order()
        .ToArray();
    if (!kept.SequenceEqual([$"13-{hash}.vx2", $"14-{hash}.vx2"]) || !File.Exists(other))
        throw new Exception(
            "The cache must keep only the two newest bases of a storage: " + string.Join(",", kept)
        );
    Console.WriteLine("PASS prune keeps the two newest versions per storage");
}
finally
{
    root.Delete(true);
}

var downloads = new VoxelBaseDownloads();
int active = 0;
using var ready = new CountdownEvent(VoxelBaseDownloads.Limit);
using var resume = new ManualResetEventSlim();
bool Hold()
{
    if (Interlocked.Increment(ref active) > VoxelBaseDownloads.Limit)
        throw new Exception("More than four downloads in flight");
    if (!ready.IsSet)
        ready.Signal();
    if (!resume.Wait(TimeSpan.FromSeconds(10)))
        throw new TimeoutException("Download held too long");
    Interlocked.Decrement(ref active);
    return true;
}

var transfers = Enumerable
    .Range(0, 12)
    .Select(i =>
        Task.Factory.StartNew(
            () => downloads.Install($"map-{i}", "hash", Hold),
            TaskCreationOptions.LongRunning
        )
    )
    .ToArray();
if (!ready.Wait(TimeSpan.FromSeconds(10)))
    throw new Exception("The first four downloads could not run together");
resume.Set();
Task.WaitAll(transfers);

using var started = new ManualResetEventSlim();
resume.Reset();
var first = Task.Run(() =>
    downloads.Install(
        "moon-1",
        "hash",
        () =>
        {
            started.Set();
            return resume.Wait(TimeSpan.FromSeconds(10));
        }
    )
);
if (!started.Wait(TimeSpan.FromSeconds(10)))
    throw new Exception("The prefetch never started");
bool joined = false;
var load = new Thread(() => joined = downloads.Install("moon-1", "hash", () => false));
load.Start();
if (
    !SpinWait.SpinUntil(
        () => load.ThreadState.HasFlag(ThreadState.WaitSleepJoin),
        TimeSpan.FromSeconds(5)
    )
)
    throw new Exception("World loading did not join the prefetch");
if (downloads.Install("moon-1", "other", () => false))
    throw new Exception("Joined a different checksum");
resume.Set();
load.Join();
if (!first.Result || !joined || downloads.Install("moon-1", "hash", () => false))
    throw new Exception("Incorrect shared download result");
try
{
    downloads.Install("moon-1", "hash", () => throw new IOException());
}
catch (IOException) { }
if (!downloads.Install("moon-1", "hash", () => true))
    throw new Exception("A failed prefetch prevented a retry");
Console.WriteLine("PASS bounded downloads, shared install, changed checksum and retry");
