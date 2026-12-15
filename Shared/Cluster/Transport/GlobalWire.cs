using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;

namespace ClusterProtocol;

internal static class GlobalWire
{
    // Plain envelopes start with JSON. GZB1 carries the original length followed by Brotli data.
    private const int Header = 8;
    private const int MaxLength = 64 * 1024 * 1024;
    internal const int Threshold = 4096;

    internal static byte[] Pack(byte[] payload)
    {
        if (payload.Length is < Threshold or > MaxLength)
            return payload;
        using var buffer = new MemoryStream();
        buffer.Write("GZB1"u8);
        Span<byte> size = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(size, payload.Length);
        buffer.Write(size);
        using (var stream = new BrotliStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
            stream.Write(payload);
        return buffer.Length < payload.Length ? buffer.ToArray() : payload;
    }

    internal static byte[] Unpack(byte[] frame)
    {
        if (!frame.AsSpan().StartsWith("GZB1"u8))
            return frame;
        if (frame.Length < Header)
            throw new InvalidDataException("Short global frame header");
        int length = BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(4));
        if (length is < Threshold or > MaxLength)
            throw new InvalidDataException("Invalid global frame length");
        // Grow only as the decoder fills the buffer. A damaged header can claim up to 64 MiB.
        byte[] payload = new byte[Math.Min(length, 64 * 1024)];
        using var decoder = new BrotliDecoder();
        ReadOnlySpan<byte> input = frame.AsSpan(Header);
        int offset = 0;
        while (true)
        {
            OperationStatus status = decoder.Decompress(
                input,
                payload.AsSpan(offset),
                out int consumed,
                out int written
            );
            input = input[consumed..];
            offset += written;
            if (status == OperationStatus.Done && offset == length && input.IsEmpty)
                return payload;
            if (status != OperationStatus.DestinationTooSmall || payload.Length == length)
                throw new InvalidDataException("Invalid compressed global frame");
            Array.Resize(ref payload, Math.Min(length, payload.Length * 2));
        }
    }
}
