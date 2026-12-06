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
        HeapWatch.Step Check(long countedMb, DateTime now, out long heapMb) =>
            HeapWatch.Check(
                countedMb,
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
