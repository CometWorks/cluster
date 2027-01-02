using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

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

    /// <summary>Writes the body of <paramref name="url"/> to <paramref name="partial"/>, plain also when it came gzipped
    /// (SE-3081), and returns the index's revision and the bytes that came over the link. The client's timeout covers the
    /// whole body, as it does for a buffered read.</summary>
    internal static (long Revision, long Bytes) ToFile(
        HttpClient client,
        string url,
        string partial
    )
    {
        using var deadline = new CancellationTokenSource(client.Timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.AcceptEncoding.ParseAdd("gzip");
            using HttpResponseMessage response = client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .GetAwaiter()
                .GetResult();
            response.EnsureSuccessStatusCode();
            using var file = new FileStream(
                partial,
                FileMode.Create,
                FileAccess.ReadWrite,
                FileShare.None
            );
            using var wire = new CountedStream(
                response.Content.ReadAsStreamAsync(deadline.Token).GetAwaiter().GetResult()
            );
            using Stream body = response.Content.Headers.ContentEncoding.Contains("gzip")
                ? new GZipStream(wire, CompressionMode.Decompress)
                : wire;
            body.CopyToAsync(file, deadline.Token).GetAwaiter().GetResult();
            file.Flush(true);
            file.Position = 0;
            var head = new byte[HeadBytes];
            int read = file.ReadAtLeast(head, HeadBytes, throwOnEndOfStream: false);
            long revision = Revision(head.AsSpan(0, read));
            file.Seek(-1, SeekOrigin.End);
            if (file.ReadByte() != '}')
                throw new InvalidDataException("the unit index is cut off");
            return (revision, wire.Count);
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

    /// <summary>Counts what is read through it.</summary>
    private sealed class CountedStream(Stream inner) : Stream
    {
        internal long Count { get; private set; }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken token = default
        )
        {
            int read = await inner.ReadAsync(buffer, token).ConfigureAwait(false);
            Count += read;
            return read;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = inner.Read(buffer, offset, count);
            Count += read;
            return read;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                inner.Dispose();
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }
}
