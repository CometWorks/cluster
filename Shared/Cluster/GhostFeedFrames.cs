using System;
using System.Collections.Generic;
using System.IO;

namespace ClusterPlugin;

/// <summary>
/// SE-3032: how a batch of the characters' feed lies on the wire, so nodes of two versions can feed each other while a
/// new version is rolled out. A batch is the sender's version (one byte), then the records, each a kind (one byte),
/// a length (ushort) and that many bytes. A reader skips the kinds it does not know, and what it does not know of a
/// record by the length. No game types here: <c>Test/GhostGrids</c> checks it without a game.
/// </summary>
internal static class GhostFeedFrames
{
    internal static byte[] Write(byte version, IEnumerable<(byte Kind, byte[] Body)> records)
    {
        using MemoryStream batch = new();
        using BinaryWriter writer = new(batch);
        writer.Write(version);
        foreach ((byte kind, byte[] body) in records)
        {
            writer.Write(kind);
            writer.Write(checked((ushort)body.Length));
            writer.Write(body);
        }
        writer.Flush();
        return batch.ToArray();
    }

    /// <summary>The sender's version and its records. A batch cut short gives the records before the cut.</summary>
    internal static (byte Version, List<(byte Kind, byte[] Body)> Records) Read(byte[] batch)
    {
        List<(byte, byte[])> records = new();
        if (batch.Length == 0)
            return (0, records);
        int at = 1;
        while (at + 3 <= batch.Length)
        {
            int length = BitConverter.ToUInt16(batch, at + 1);
            if (at + 3 + length > batch.Length)
                break;
            records.Add((batch[at], batch.AsSpan(at + 3, length).ToArray()));
            at += 3 + length;
        }
        return (batch[0], records);
    }
}
