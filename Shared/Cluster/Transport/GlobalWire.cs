using System;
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
        byte[] payload = new byte[length];
        if (
            !BrotliDecoder.TryDecompress(frame.AsSpan(Header), payload, out int written)
            || written != length
        )
            throw new InvalidDataException("Invalid compressed global frame");
        return payload;
    }
}
