using System;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// SE-1382: one dump when the heap first passes the dump mark, exit past the limit, 0 turns either off.
    private static void HeapWatchDecide()
    {
        void Expect(HeapWatch.Step expected, long heapMb, int dumpMb, int limitMb, bool dumped)
        {
            HeapWatch.Step step = HeapWatch.Decide(heapMb, dumpMb, limitMb, dumped);
            if (step != expected)
                throw new InvalidOperationException(
                    $"heap-watch: {heapMb} MB, dump {dumpMb}, limit {limitMb}, dumped {dumped}: {step}"
                );
        }
        Expect(HeapWatch.Step.None, 1500, 6144, 16384, false);
        Expect(HeapWatch.Step.Dump, 6144, 6144, 16384, false);
        Expect(HeapWatch.Step.None, 9000, 6144, 16384, true);
        Expect(HeapWatch.Step.Exit, 16384, 6144, 16384, true);
        Expect(HeapWatch.Step.Exit, 20000, 6144, 16384, false);
        Expect(HeapWatch.Step.None, 20000, 0, 0, false);
        Expect(HeapWatch.Step.Dump, 20000, 6144, 0, false);

        // SE-2392: the count includes garbage. Past a mark it only triggers a collection, at most once per 30 s, and the
        // live heap after it decides. The live start: 17408 MB counted, 6817 MB live, limit 16384.
        DateTime t0 = new(2026, 12, 6, 0, 18, 22, DateTimeKind.Utc);
        DateTime next = DateTime.MinValue;
        int collections = 0;
        long live = 6817;
        long? recent = null;
        HeapWatch.Step Check(long countedMb, DateTime now, out long heapMb) =>
            HeapWatch.Check(
                countedMb,
                recent,
                () =>
                {
                    collections++;
                    return live;
                },
                12288,
                16384,
                false,
                now,
                ref next,
                out heapMb
            );
        void ExpectCheck(
            HeapWatch.Step expected,
            long countedMb,
            DateTime now,
            long heapMb,
            int collected
        )
        {
            HeapWatch.Step step = Check(countedMb, now, out long decidedMb);
            if (step != expected || decidedMb != heapMb || collections != collected)
                throw new InvalidOperationException(
                    $"heap-watch check: {countedMb} MB counted at {now:T}: {step} on {decidedMb} MB after {collections} collection(s)"
                );
        }
        ExpectCheck(HeapWatch.Step.None, 9000, t0, 9000, 0); // below both marks: no collection
        ExpectCheck(HeapWatch.Step.None, 17408, t0, 6817, 1); // garbage: collected, live is below both marks
        ExpectCheck(HeapWatch.Step.None, 17408, t0.AddSeconds(2), 17408, 1); // no second collection inside 30 s
        live = 13000;
        ExpectCheck(HeapWatch.Step.Dump, 17408, t0.AddSeconds(30), 13000, 2); // live past the dump mark
        live = 17000;
        ExpectCheck(HeapWatch.Step.Exit, 17408, t0.AddSeconds(60), 17000, 3); // live past the limit

        // SE-2726: the live WA counted 12.3-13.5 GB with 9.8 GB live and took a forced collection every 30 s. A recent
        // full collection under both marks now answers instead; one past a mark is still confirmed by a forced one.
        recent = 9855;
        live = 9855;
        for (int i = 0; i < 20; i++)
            ExpectCheck(HeapWatch.Step.None, 13488, t0.AddSeconds(90 + 30 * i), 9855, 3);
        recent = 12500;
        live = 12600;
        ExpectCheck(HeapWatch.Step.Dump, 13488, t0.AddSeconds(700), 12600, 4);
        recent = 12500;
        live = 9000;
        ExpectCheck(HeapWatch.Step.None, 13488, t0.AddSeconds(710), 13488, 4); // a recent figure past a mark waits for the 30 s
        ExpectCheck(HeapWatch.Step.None, 13488, t0.AddSeconds(730), 9000, 5);
        recent = 9000;
        live = 17000;
        ExpectCheck(HeapWatch.Step.Exit, 17408, t0.AddSeconds(760), 17000, 6); // a count past the limit is always confirmed

        // A full collection counts from when the watch first sees it, for wa.heapRecentSeconds; one there at the first
        // look does not, and 0 turns it off.
        TimeSpan recentFor = TimeSpan.FromMinutes(5);
        long seenIndex = -1;
        DateTime seenAt = DateTime.MinValue;
        void ExpectRecent(long? expected, long index, DateTime now)
        {
            long? got = HeapWatch.Recent(index, 9855, now, recentFor, ref seenIndex, ref seenAt);
            if (got != expected)
                throw new InvalidOperationException(
                    $"heap-watch recent: collection {index} at {now:T}: {got?.ToString() ?? "none"}"
                );
        }
        ExpectRecent(null, 7, t0); // already there at the first look
        ExpectRecent(null, 7, t0.AddSeconds(2));
        ExpectRecent(9855, 8, t0.AddSeconds(4)); // a new one
        ExpectRecent(9855, 8, t0.AddSeconds(4) + recentFor);
        ExpectRecent(null, 8, t0.AddSeconds(5) + recentFor); // too old: force one again
        ExpectRecent(9855, 9, t0.AddSeconds(6) + recentFor);
        recentFor = TimeSpan.Zero;
        ExpectRecent(null, 10, t0.AddMinutes(6)); // 0 = off, as before SE-2726: even a new collection does not count
        seenIndex = -1;
        ExpectRecent(null, 0, t0); // no full collection yet
        ExpectRecent(null, 0, t0.AddSeconds(2));
        // SE-1561: the facts line names the collector's numbers and the node link's queues, with and without a collection.
        foreach (bool collect in new[] { false, true })
        {
            string facts = HeapWatch.Facts(collect);
            foreach (
                string part in new[] { "heap=", "gen2=", "loh=", "collections=", "linkQueue=" }
            )
                if (!facts.Contains(part))
                    throw new InvalidOperationException(
                        "heap-watch: facts lack " + part + ": " + facts
                    );
            if (facts.Contains(" live=") != collect)
                throw new InvalidOperationException(
                    "heap-watch: live only after a collection: " + facts
                );
        }
    }
}
