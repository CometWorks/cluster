#nullable enable
using System;
using System.Buffers;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;

namespace ClusterProtocol;

/// <summary>
/// SE-2330: reads a request body for a managed <see cref="HttpListener"/> and closes the connection when the body
/// stops arriving.
/// </summary>
/// <remarks>
/// A lost connection can leave the listener or a worker waiting for the rest of a request indefinitely.
/// During an import on 2026-12-05, that blocked control requests while the node kept sending heartbeats.
/// The watchdog aborts stalled connections so the read can unwind.
/// </remarks>
public static class HttpListenerBodyRead
{
    /// <summary>How long a body may make no progress before its connection is closed (CLUSTER_CONTROL_BODY_STALL_SECONDS).</summary>
    public static TimeSpan StallTimeout = TimeSpan.FromSeconds(
        double.TryParse(
            Environment.GetEnvironmentVariable("CLUSTER_CONTROL_BODY_STALL_SECONDS"),
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out double seconds
        )
        && seconds > 0
            ? seconds
            : 15
    );

    /// <summary>
    /// The whole body of <paramref name="context"/>'s request. Throws <see cref="IOException"/> when it stalled (the
    /// connection is closed then) and <see cref="ArgumentException"/> past <paramref name="limit"/> bytes.
    /// </summary>
    public static byte[] ReadAll(
        HttpListenerContext context,
        long limit = long.MaxValue,
        TimeSpan? stall = null
    )
    {
        using var body = new MemoryStream();
        WithProgress(
            context,
            stall,
            read =>
            {
                byte[] chunk = new byte[65536];
                int count;
                while ((count = read(chunk)) > 0)
                {
                    if (body.Length + count > limit)
                        throw new ArgumentException($"Request body exceeds {limit} bytes");
                    body.Write(chunk, 0, count);
                }
            }
        );
        return body.ToArray();
    }

    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static string ReadText(HttpListenerContext context)
    {
        string? text = null;
        WithProgress(
            context,
            null,
            read => text = DecodeText(read, context.Request.ContentLength64)
        );
        return text!;
    }

    private static string DecodeText(Func<byte[], int> read, long length)
    {
        byte[] chunk = ArrayPool<byte>.Shared.Rent(16384);
        try
        {
            long bytes = 0;
            int ReadChunk()
            {
                int count = read(chunk);
                bytes += count;
                if (count == 0 && length >= 0 && bytes != length)
                    throw new EndOfStreamException("Incomplete control request");
                return count;
            }

            var decoder = Utf8.GetDecoder();
            int count = ReadChunk();
            // Client views are Base64. Decode straight into the result for known, moderate lengths.
            // A larger Content-Length is accepted but does not reserve memory up front.
            if (length is >= 0 and <= 64 * 1024 * 1024)
            {
                int written = 0;
                string text = string.Create(
                    (int)length,
                    decoder,
                    (destination, utf8) =>
                    {
                        while (count > 0)
                        {
                            written += utf8.GetChars(
                                chunk.AsSpan(0, count),
                                destination[written..],
                                false
                            );
                            count = ReadChunk();
                        }
                        written += utf8.GetChars(
                            ReadOnlySpan<byte>.Empty,
                            destination[written..],
                            true
                        );
                        destination[written..].Clear();
                    }
                );
                return written == text.Length ? text : text.Substring(0, written);
            }

            var builder = new StringBuilder();
            char[] chars = ArrayPool<char>.Shared.Rent(Utf8.GetMaxCharCount(chunk.Length));
            try
            {
                while (count > 0)
                {
                    builder.Append(chars, 0, decoder.GetChars(chunk, 0, count, chars, 0, false));
                    count = ReadChunk();
                }
                builder.Append(chars, 0, decoder.GetChars(chunk, 0, 0, chars, 0, true));
                return builder.ToString();
            }
            finally
            {
                ArrayPool<char>.Shared.Return(chars);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private static void WithProgress(
        HttpListenerContext context,
        TimeSpan? stall,
        Action<Func<byte[], int>> consume
    )
    {
        TimeSpan timeout = stall ?? StallTimeout;
        object gate = new object();
        bool done = false;
        bool aborted = false;
        long progress = 0;
        long seen = -1;
        using Timer watchdog = new Timer(
            _ =>
            {
                long now = Interlocked.Read(ref progress);
                lock (gate)
                {
                    if (done)
                        return;
                    if (now == seen)
                    {
                        aborted = true;
                        try
                        {
                            context.Response.Abort();
                        }
                        catch (Exception) { }
                        return;
                    }
                    seen = now;
                }
            },
            null,
            timeout,
            timeout
        );
        try
        {
            consume(buffer =>
            {
                int count = context.Request.InputStream.Read(buffer, 0, buffer.Length);
                Interlocked.Add(ref progress, count);
                return count;
            });
        }
        catch (Exception error) when (error is not ArgumentException)
        {
            lock (gate)
                if (aborted)
                    throw new IOException(
                        $"request body made no progress for {timeout.TotalSeconds:0.#} s at {progress} bytes; connection closed",
                        error
                    );
            throw;
        }
        finally
        {
            lock (gate)
                done = true;
        }
        lock (gate)
            if (aborted)
                throw new IOException(
                    $"request body made no progress for {timeout.TotalSeconds:0.#} s at {progress} bytes; connection closed"
                );
    }
}
