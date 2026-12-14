using System;
using System.IO;
using System.IO.Compression;

namespace ClusterPlugin;

/// <summary>
/// SE-2326: what a voxel journal fetch costs on the wire. Entries are absolute range snapshots, one byte of content and
/// one of material per voxel, and compress to 3-13% of their size; a node that catches up after a start fetches
/// hundreds of MB to GB of them. A node asks for a compressed batch (z=1), and a World Authority from before this
/// ignores the parameter and answers the plain batch, which <see cref="Inflate"/> passes through. <see cref="Pacer"/>
/// keeps one node's fetches under a byte rate, so a catch-up across a region link can't starve handover, node
/// control and storage traffic. Pure, so Test/VoxelJournalWire checks it without a game.
/// </summary>
internal static class VoxelJournalWire
{
    /// <summary>First four bytes of a compressed batch, unlike a batch's or any entry's magic.</summary>
    public const uint ZipMagic = 0x315A_4A56; // "VJZ1"

    public static byte[] Deflate(byte[] body)
    {
        using MemoryStream result = new();
        result.Write(BitConverter.GetBytes(ZipMagic));
        using (DeflateStream deflate = new(result, CompressionLevel.Fastest, leaveOpen: true))
            deflate.Write(body);
        return result.ToArray();
    }

    /// <summary>The batch a fetch answered with, inflated when it came compressed.</summary>
    public static byte[] Inflate(byte[] body)
    {
        if (body.Length < 4 || BitConverter.ToUInt32(body, 0) != ZipMagic)
            return body;
        using MemoryStream input = new(body, 4, body.Length - 4);
        using DeflateStream deflate = new(input, CompressionMode.Decompress);
        using MemoryStream output = new();
        deflate.CopyTo(output);
        return output.ToArray();
    }

    /// <summary>
    /// A token bucket over the wire bytes of one node's journal fetches: at most one second of the rate as a burst,
    /// then the rate. <see cref="Spend"/> says how long to wait before the next fetch. A rate of 0 or less waits never.
    /// </summary>
    internal sealed class Pacer
    {
        private double m_tokens = double.PositiveInfinity;
        private long m_last;
        private readonly Func<long> m_nowMs;

        public Pacer(Func<long> nowMs = null)
        {
            m_nowMs = nowMs ?? (() => Environment.TickCount64);
            m_last = m_nowMs();
        }

        public int Spend(long bytes, double bytesPerSecond)
        {
            long now = m_nowMs();
            if (bytesPerSecond <= 0)
            {
                m_last = now;
                return 0;
            }
            m_tokens = Math.Min(bytesPerSecond, m_tokens + (now - m_last) * bytesPerSecond / 1000);
            m_last = now;
            m_tokens -= bytes;
            return m_tokens >= 0 ? 0 : (int)Math.Ceiling(-m_tokens * 1000 / bytesPerSecond);
        }
    }
}

internal static class VoxelJournalWireChecks
{
    public static void Run(Action<bool, string> check)
    {
        // A range snapshot as the journal holds them: mostly full or empty voxels, one material
        byte[] batch = new byte[600_000];
        new Random(2326).NextBytes(batch.AsSpan(0, 20_000));
        for (int i = 20_000; i < batch.Length; i++)
            batch[i] = (byte)(i % 4096 < 2048 ? 255 : 0);
        byte[] zipped = VoxelJournalWire.Deflate(batch);
        check(
            zipped.Length < batch.Length / 5,
            $"a range batch compresses ({batch.Length} -> {zipped.Length} bytes)"
        );
        check(
            VoxelJournalWire.Inflate(zipped).AsSpan().SequenceEqual(batch),
            "it inflates to the same bytes"
        );
        byte[] plain = { 0x56, 0x4A, 0x42, 0x31, 1, 2, 3 };
        check(
            ReferenceEquals(VoxelJournalWire.Inflate(plain), plain),
            "a plain batch from an older World Authority passes through"
        );

        long now = 0;
        var pacer = new VoxelJournalWire.Pacer(() => now);
        check(pacer.Spend(500_000, 1_000_000) == 0, "within the first second's burst: no wait");
        check(
            pacer.Spend(1_000_000, 1_000_000) == 500,
            "past it: wait until the rate allows (500 ms)"
        );
        now += 500;
        check(pacer.Spend(0, 1_000_000) == 0, "after the wait the bucket is even");
        now += 10_000;
        check(
            pacer.Spend(1_500_000, 1_000_000) == 500,
            "an idle bucket fills to one second, no more"
        );
        check(pacer.Spend(10_000_000, 0) == 0, "rate 0: no cap");
        long sent = 0,
            waited = 0;
        var steady = new VoxelJournalWire.Pacer(() => now);
        for (int i = 0; i < 100; i++)
        {
            int wait = steady.Spend(700_000, 2_000_000);
            now += wait;
            waited += wait;
            sent += 700_000;
        }
        check(
            sent / (waited / 1000.0) <= 2_000_000 * 1.05,
            $"a catch-up of 70 MB at a 2 MB/s cap takes {waited / 1000.0:F1} s"
        );
    }
}
