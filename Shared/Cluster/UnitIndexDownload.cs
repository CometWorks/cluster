using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;

namespace ClusterPlugin;

/// <summary>
/// SE-3073: takes the unit index from the Registry straight into a file. The index of a long-running world is over
/// 100 MB. Read as a string, parsed and encoded again, each copy went through several buffers of 128 and 256 MB, and
/// the runtime's shared array pool kept enough of them to grow a node by gigabytes.
/// </summary>
internal static class UnitIndexDownload
{
    /// <summary>The index begins with its revision (ClusterRegistry/UnitIndex.cs), so this much of it is enough.</summary>
    private const int HeadBytes = 256;

    /// <summary>Writes the body of <paramref name="url"/> to <paramref name="partial"/> and returns the index's
    /// revision and its size. The client's timeout covers the whole body, as it does for a buffered read.</summary>
    internal static (long Revision, long Bytes) ToFile(
        HttpClient client,
        string url,
        string partial
    )
    {
        using var deadline = new CancellationTokenSource(client.Timeout);
        try
        {
            using HttpResponseMessage response = client
                .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .GetAwaiter()
                .GetResult();
            response.EnsureSuccessStatusCode();
            using var file = new FileStream(
                partial,
                FileMode.Create,
                FileAccess.ReadWrite,
                FileShare.None
            );
            response.Content.CopyToAsync(file, deadline.Token).GetAwaiter().GetResult();
            file.Flush(true);
            file.Position = 0;
            var head = new byte[HeadBytes];
            int read = file.ReadAtLeast(head, HeadBytes, throwOnEndOfStream: false);
            long revision = Revision(head.AsSpan(0, read));
            file.Seek(-1, SeekOrigin.End);
            if (file.ReadByte() != '}')
                throw new InvalidDataException("the unit index is cut off");
            return (revision, file.Length);
        }
        catch (OperationCanceledException exception)
        {
            throw new HttpRequestException("the unit index took too long", exception);
        }
    }

    private static long Revision(ReadOnlySpan<byte> head)
    {
        var reader = new Utf8JsonReader(head, isFinalBlock: false, state: default);
        if (
            reader.Read()
            && reader.TokenType == JsonTokenType.StartObject
            && reader.Read()
            && reader.ValueTextEquals("Revision")
            && reader.Read()
            && reader.TokenType == JsonTokenType.Number
        )
            return reader.GetInt64();
        throw new InvalidDataException("the unit index does not begin with its revision");
    }
}
