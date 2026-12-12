using System;
using System.IO;
using System.Threading;
using VRage.Utils;

namespace ClusterPlugin;

/// <summary>
/// SE-1382: the World Authority's managed heap grew from 1.5 to 67 GB in 70 minutes and froze its host, every node with it,
/// and the process left no evidence of what held the memory. This watch writes one heap dump when the heap first passes
/// wa.heapDumpMb, and ends the process (exit 6) when it passes wa.heapLimitMb, so Host restarts a WA that still fits in
/// memory instead of the host swapping to a standstill. Both marks apply to the live heap after a full collection (SE-2392).
/// </summary>
internal static class HeapWatch
{
    internal const int ExitCode = 6;
    private const int MB = 1 << 20;

    internal enum Step
    {
        None,
        Dump,
        Exit,
    }

    internal static Step Decide(long heapMb, int dumpMb, int limitMb, bool dumped)
    {
        if (limitMb > 0 && heapMb >= limitMb)
            return Step.Exit;
        if (dumpMb > 0 && !dumped && heapMb >= dumpMb)
            return Step.Dump;
        return Step.None;
    }

    /// <summary>SE-2392: at most one forced full collection per this interval.</summary>
    internal static readonly TimeSpan CollectEvery = TimeSpan.FromSeconds(30);

    /// <summary>
    /// SE-2392: GC.GetTotalMemory(false) counts dead objects until a gen2 collection reaches them, and a World Authority
    /// start allocates and drops about 10 GB of voxel buffers in two minutes (17.4 GB counted, 6.8 GB live), so the
    /// count alone ended healthy starts. A count past a mark only triggers a full collection (<paramref name="liveMb"/>,
    /// at most once per <see cref="CollectEvery"/>); the live heap after it decides. <paramref name="heapMb"/> is the
    /// figure that decided.
    /// SE-2726: the live Octahedron World Authority held 9.8 GB, counted 12.3-13.5 GB, and so took a forced compacting
    /// collection of 0.5-1.3 s every 30 s that always ended under the marks. <paramref name="recentLiveMb"/> is the live
    /// heap after the last full collection, the runtime's own or a forced one, if it ran within wa.heapRecentSeconds;
    /// when it is under both marks no collection is forced.
    /// </summary>
    internal static Step Check(
        long countedMb,
        long? recentLiveMb,
        Func<long> liveMb,
        int dumpMb,
        int limitMb,
        bool dumped,
        DateTime now,
        ref DateTime nextCollect,
        out long heapMb
    )
    {
        heapMb = countedMb;
        if (Decide(countedMb, dumpMb, limitMb, dumped) == Step.None)
            return Step.None;
        // SE-2726: a full collection of the last few minutes that left the live heap under both marks answers too. Only a
        // figure past a mark, none that recent, or a count past the exit limit takes a forced collection to confirm, so
        // a heap that grew since that collection still exits on time.
        if (
            recentLiveMb is long recent
            && (limitMb <= 0 || countedMb < limitMb)
            && Decide(recent, dumpMb, limitMb, dumped) == Step.None
        )
        {
            heapMb = recent;
            return Step.None;
        }
        if (now < nextCollect)
            return Step.None;
        nextCollect = now + CollectEvery;
        heapMb = liveMb();
        return Decide(heapMb, dumpMb, limitMb, dumped);
    }

    /// <summary>
    /// SE-2726: the live heap after the last full collection while it is younger than <paramref name="recentFor"/>
    /// (wa.heapRecentSeconds), else null. <paramref name="index"/> and <paramref name="liveMb"/> describe the newest full collection the runtime
    /// reports; it counts from when the watch first sees its index, and one already there at the first look does not count.
    /// </summary>
    internal static long? Recent(
        long index,
        long liveMb,
        DateTime now,
        TimeSpan recentFor,
        ref long seenIndex,
        ref DateTime seenAt
    )
    {
        if (index != seenIndex)
        {
            seenAt = seenIndex < 0 ? DateTime.MinValue : now;
            seenIndex = index;
        }
        return recentFor > TimeSpan.Zero && index > 0 && now - seenAt <= recentFor ? liveMb : null;
    }

    /// <summary>The newest full (gen2) collection, background or blocking: its index and the heap after it, less fragmentation.</summary>
    private static (long Index, long LiveMb) LastFullCollection()
    {
#if NET5_0_OR_GREATER
        GCMemoryInfo blocking = GC.GetGCMemoryInfo(GCKind.FullBlocking),
            background = GC.GetGCMemoryInfo(GCKind.Background);
        GCMemoryInfo last = background.Index > blocking.Index ? background : blocking;
        return (last.Index, (last.HeapSizeBytes - last.FragmentedBytes) / MB);
#else
        return (0, 0);
#endif
    }

    /// <summary>A blocking full collection that also compacts the large object heap; the heap size after it, in MB.</summary>
    private static long CollectLive()
    {
        long counted = GC.GetTotalMemory(false) / MB;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System
            .Runtime
            .GCLargeObjectHeapCompactionMode
            .CompactOnce;
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        long live = GC.GetTotalMemory(false) / MB;
        Log(
            "managed heap "
                + counted
                + " MB counted, "
                + live
                + " MB live after a full collection ("
                + watch.ElapsedMilliseconds
                + " ms)"
        );
        return live;
    }

    private static int m_started;

    internal static void Start()
    {
        if (Interlocked.Exchange(ref m_started, 1) != 0)
            return;
        new Thread(Watch) { IsBackground = true, Name = "ClusterHeapWatch" }.Start();
    }

    private static void Watch()
    {
        bool dumped = false;
        DateTime nextCollect = DateTime.MinValue;
        long seenIndex = -1;
        DateTime seenAt = DateTime.MinValue;
        while (true)
        {
            Thread.Sleep(2000);
            if (!ClusterRuntime.IsWorldAuthority)
                continue;
            DateTime now = DateTime.UtcNow;
            (long index, long lastLiveMb) = LastFullCollection();
            switch (
                Check(
                    GC.GetTotalMemory(false) / MB,
                    Recent(
                        index,
                        lastLiveMb,
                        now,
                        TimeSpan.FromSeconds(ClusterConfig.GetInt("wa.heapRecentSeconds")),
                        ref seenIndex,
                        ref seenAt
                    ),
                    CollectLive,
                    ClusterConfig.GetInt("wa.heapDumpMb"),
                    ClusterConfig.GetInt("wa.heapLimitMb"),
                    dumped,
                    now,
                    ref nextCollect,
                    out long heapMb
                )
            )
            {
                case Step.Dump:
                    dumped = true;
                    Log(
                        "managed heap " + heapMb + " MB passed wa.heapDumpMb; " + WriteDump(heapMb)
                    );
                    Log(Facts(collect: false));
                    break;
                case Step.Exit:
                    // A heap that jumped past both marks between two checks still leaves its dump.
                    if (!dumped)
                        Log(
                            "managed heap "
                                + heapMb
                                + " MB passed wa.heapLimitMb; "
                                + WriteDump(heapMb)
                        );
                    Log(Facts(collect: true));
                    ClusterRuntime.ExitProcess(
                        ExitCode,
                        "managed heap " + heapMb + " MB passed wa.heapLimitMb"
                    );
                    return;
            }
        }
    }

    /// <summary>
    /// SE-1561: the dump of the second runaway heap was deleted before anyone read it, and the log said nothing about what
    /// the heap held. These numbers stay in the log: what the collector sees, and the node link's send queues, which have
    /// no cap. With <paramref name="collect"/> the heap is collected first, so "live" tells kept memory from garbage the
    /// collector had not reached; that pause is only taken right before the exit.
    /// </summary>
    internal static string Facts(bool collect)
    {
        try
        {
            string live = collect ? " live=" + GC.GetTotalMemory(true) / MB + "MB" : string.Empty;
#if NET5_0_OR_GREATER
            GCMemoryInfo info = GC.GetGCMemoryInfo();
            var generations = new System.Text.StringBuilder();
            ReadOnlySpan<GCGenerationInfo> sizes = info.GenerationInfo;
            string[] names = { "gen0", "gen1", "gen2", "loh", "poh" };
            for (int i = 0; i < sizes.Length && i < names.Length; i++)
                generations
                    .Append(' ')
                    .Append(names[i])
                    .Append('=')
                    .Append(sizes[i].SizeAfterBytes / MB)
                    .Append("MB");
            return "facts:"
                + live
                + " heap="
                + info.HeapSizeBytes / MB
                + "MB committed="
                + info.TotalCommittedBytes / MB
                + "MB fragmented="
                + info.FragmentedBytes / MB
                + "MB"
                + generations
                + " collections="
                + GC.CollectionCount(0)
                + "/"
                + GC.CollectionCount(1)
                + "/"
                + GC.CollectionCount(2)
                + " workingSet="
                + Environment.WorkingSet / MB
                + "MB linkQueue="
                + System.Text.Json.JsonSerializer.Serialize(
                    DirectTransportNodeLinkPatch.GlobalQueueDepths()
                );
#else
            return "facts:"
                + live
                + " heap="
                + GC.GetTotalMemory(false) / MB
                + "MB gen2= loh= collections="
                + GC.CollectionCount(0)
                + "/"
                + GC.CollectionCount(1)
                + "/"
                + GC.CollectionCount(2)
                + " linkQueue="
                + System.Text.Json.JsonSerializer.Serialize(
                    DirectTransportNodeLinkPatch.GlobalQueueDepths()
                );
#endif
        }
        catch (Exception exception)
        {
            return "facts: unavailable (" + exception.GetType().Name + "): " + exception.Message;
        }
    }

    private static void Log(string text) =>
        MyLog.Default?.WriteLineAndConsole("[ClusterPlugin] heap watch: " + text);

    /// <summary>
    /// A dump with the managed heap, readable with dotnet-dump (dumpheap -stat, gcroot). The folder is the one crash dumps go to
    /// (DOTNET_DbgMiniDumpName), else the node's data root. Never throws; skipped when the disk has less room than the
    /// process's working set and 1 GB. The process stands still while the tool writes.
    /// </summary>
    internal static string WriteDump(long heapMb)
    {
        try
        {
            if (!OperatingSystem.IsLinux())
                return "no dump: Linux only";
            string crashDumps = Environment.GetEnvironmentVariable("DOTNET_DbgMiniDumpName");
            string folder = !string.IsNullOrEmpty(crashDumps)
                ? Path.GetDirectoryName(Path.GetFullPath(crashDumps))
                : Environment.GetEnvironmentVariable("CLUSTER_DATA_ROOT")
                    ?? Environment.CurrentDirectory;
            long freeMb = new DriveInfo(folder).AvailableFreeSpace / MB,
                needMb = Environment.WorkingSet / MB + 1024;
            if (freeMb < needMb)
                return "no dump: " + freeMb + " MB free in " + folder + ", needs " + needMb + " MB";
            string path = Path.Combine(
                folder,
                "heap-" + Environment.ProcessId + "-" + heapMb + "MB.dmp"
            );
            long started = Environment.TickCount64;
            const uint withHeap = 2;
            GameThreadStacks.RequestDump(path, withHeap, 0);
            return "heap dump "
                + path
                + " written in "
                + (Environment.TickCount64 - started) / 1000.0
                + " s";
        }
        catch (Exception exception)
        {
            return "no dump (" + exception.GetType().Name + "): " + exception.Message;
        }
    }
}
