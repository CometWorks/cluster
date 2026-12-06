#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Threading;

namespace ClusterProtocol;

/// <summary>
/// SE-2330: reads a request body for a managed <see cref="HttpListener"/> and closes the connection when the body
/// stops arriving.
/// </summary>
/// <remarks>
/// The node control server handles one request at a time on its listen thread. When the sender of a request body
/// goes away mid-body without the close reaching the node (a Gateway crash or restart, a network cut), the node waits
/// for the rest forever: it never sends on that connection while it reads, so it never learns the peer is gone. Every
/// later control request queues behind it, the node answers nothing while it still heartbeats, and the Gateway ends up
/// declaring it dead (a region link cut in the middle of an import, 2026-12-05). A read that makes no progress for
/// <see cref="StallTimeout"/> now aborts the connection, which ends the blocked read with an exception.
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
        using MemoryStream body = new MemoryStream();
        byte[] chunk = new byte[65536];
        try
        {
            int read;
            while ((read = context.Request.InputStream.Read(chunk, 0, chunk.Length)) > 0)
            {
                if (body.Length + read > limit)
                    throw new ArgumentException($"Request body exceeds {limit} bytes");
                body.Write(chunk, 0, read);
                Interlocked.Add(ref progress, read);
            }
        }
        catch (Exception error) when (error is not ArgumentException)
        {
            lock (gate)
                if (aborted)
                    throw new IOException(
                        $"request body made no progress for {timeout.TotalSeconds:0.#} s at {body.Length} bytes; connection closed",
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
                    $"request body made no progress for {timeout.TotalSeconds:0.#} s at {body.Length} bytes; connection closed"
                );
        return body.ToArray();
    }
}
