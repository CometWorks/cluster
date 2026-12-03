using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Sandbox;

namespace ClusterPlugin;

/// <summary>
/// SE-2193: every place a node can wait on another host (the World Authority, the Registry) reports the wait here. One
/// that ran on the game thread is counted per kind and logged at most every 10 s per kind, so a test can require none
/// and a live log names the call. A node on a remote host pays a round trip of 200 ms or more for each.
/// </summary>
internal static class GameThreadWaits
{
    private sealed class Kind
    {
        public long Count;
        public long Ticks;
        public long MaxTicks;
        public long LoggedAt;
    }

    private static readonly ConcurrentDictionary<string, Kind> Kinds = new(StringComparer.Ordinal);

    internal static bool OnGameThread =>
        MySandboxGame.Static?.UpdateThread is Thread update && update == Thread.CurrentThread;

    /// <summary>Call after a blocking cross-host wait that began at <paramref name="started"/> (a Stopwatch timestamp).</summary>
    internal static void Note(string what, long started)
    {
        if (!OnGameThread)
            return;
        long ticks = Stopwatch.GetTimestamp() - started;
        Kind kind = Kinds.GetOrAdd(what, _ => new Kind());
        Interlocked.Increment(ref kind.Count);
        Interlocked.Add(ref kind.Ticks, ticks);
        long max;
        while ((max = Interlocked.Read(ref kind.MaxTicks)) < ticks)
            if (Interlocked.CompareExchange(ref kind.MaxTicks, ticks, max) == max)
                break;
        long now = Environment.TickCount64;
        long logged = Interlocked.Read(ref kind.LoggedAt);
        if (
            now - logged >= 10000
            && Interlocked.CompareExchange(ref kind.LoggedAt, now, logged) == logged
        )
            Console.WriteLine(
                "[ClusterPlugin] game_thread_cross_host_wait what="
                    + what
                    + " ms="
                    + Ms(ticks).ToString("0.0")
                    + " count="
                    + Interlocked.Read(ref kind.Count)
            );
    }

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    internal static object Snapshot() =>
        Kinds
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(
                pair => pair.Key,
                pair => new
                {
                    count = Interlocked.Read(ref pair.Value.Count),
                    totalMs = Math.Round(Ms(Interlocked.Read(ref pair.Value.Ticks)), 1),
                    maxMs = Math.Round(Ms(Interlocked.Read(ref pair.Value.MaxTicks)), 1),
                }
            );

    internal static long Total => Kinds.Values.Sum(kind => Interlocked.Read(ref kind.Count));

    internal static void Reset() => Kinds.Clear();
}
