#nullable enable
using System;
using System.IO;

namespace ClusterProtocol;

/// <summary>T-0340 step 5: a save file streamed to its requester instead of read whole into memory first.</summary>
public static class SaveFileStream
{
    /// <summary>
    /// Opens <paramref name="path"/> at <paramref name="offset"/> (a resumed fetch). Save files are installed whole and
    /// never rewritten in place (written under a temporary name, then renamed or linked), so the open file keeps its
    /// length and bytes even when the name is replaced or unlinked while it is being served.
    /// </summary>
    public static FileStream Open(string path, long offset)
    {
        var file = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            81920,
            FileOptions.SequentialScan
        );
        if (offset < 0 || offset > file.Length)
        {
            file.Dispose();
            throw new ArgumentOutOfRangeException(nameof(offset));
        }
        file.Position = offset;
        return file;
    }

    /// <summary>Copies exactly <paramref name="count"/> bytes; a file that ends early is an error, never a short answer
    /// passed off as whole.</summary>
    public static void Copy(Stream file, Stream output, long count)
    {
        byte[] buffer = new byte[81920];
        while (count > 0)
        {
            int read = file.Read(buffer, 0, (int)Math.Min(buffer.Length, count));
            if (read <= 0)
                throw new EndOfStreamException("Save file ended " + count + " byte(s) early");
            output.Write(buffer, 0, read);
            count -= read;
        }
    }
}
