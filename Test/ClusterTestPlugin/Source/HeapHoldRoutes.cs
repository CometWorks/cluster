using System;
using System.Collections.Generic;

namespace ClusterTestPlugin;

/// <summary>
/// SE-1615: managed heap held on purpose, so a bench can push the World Authority past wa.heapLimitMb and watch it
/// exit 6. The arrays are never written, so the host's RAM moves far less than the heap.
/// </summary>
internal static class HeapHoldRoutes
{
    private const int ChunkMb = 256;
    private static readonly List<byte[]> Held = new();
    private static readonly List<byte[]>[] Ring = new List<byte[]>[8];
    private static long RingNext;

    public static void Register()
    {
        // POST /test-heap-hold?mb= - hold `mb` more MB of managed heap; answers the heap size after it.
        TestRoutes.Add(
            "POST",
            "/test-heap-hold",
            context =>
            {
                long mb = TestRoutes.Long(context, "mb");
                if (mb is <= 0 or > 65536)
                    throw new ArgumentOutOfRangeException("mb");
                lock (Held)
                    for (long left = mb; left > 0; left -= ChunkMb)
                        Held.Add(new byte[(int)Math.Min(left, ChunkMb) << 20]);
                long heapMb = GC.GetTotalMemory(false) >> 20;
                Plugin.Log($"heap-hold +{mb} MB, managed heap {heapMb} MB (SE-1615)");
                TestRoutes.Json(context, 200, new { heldMb = mb, heapMb });
            }
        );

        // POST /test-heap-churn?mb=&slots= - SE-2726: allocate `mb` MB in 64 KB arrays into the next of `slots` ring
        // slots, dropping what that slot held. Each batch lives through a few collections, so it is promoted and dies
        // in gen2, where only a full collection frees it: the counted heap runs far above the live heap, as on the
        // World Authority. mb=0 drops every slot. Answers the counted heap after it.
        TestRoutes.Add(
            "POST",
            "/test-heap-churn",
            context =>
            {
                long mb = TestRoutes.Long(context, "mb");
                long slots = TestRoutes.Long(context, "slots");
                if (mb is < 0 or > 4096 || slots is < 1 or > 8)
                    throw new ArgumentOutOfRangeException("mb");
                lock (Ring)
                {
                    if (mb == 0)
                        Array.Clear(Ring, 0, Ring.Length);
                    else
                    {
                        var batch = new List<byte[]>((int)(mb * 16));
                        for (long i = 0; i < mb * 16; i++)
                            batch.Add(new byte[64 << 10]);
                        Ring[RingNext++ % slots] = batch;
                    }
                }
                TestRoutes.Json(context, 200, new { heapMb = GC.GetTotalMemory(false) >> 20 });
            }
        );
    }
}
