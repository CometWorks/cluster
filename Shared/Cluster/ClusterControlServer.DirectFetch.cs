using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;

namespace ClusterPlugin;

/// <summary>
/// SE-2192 (MultiRegion.md §9): a handover snapshot that goes from the source node to the target node, not through the
/// gateway. With <c>keep=true</c> the source's capture answers the gateway without the sector and keeps the sector here
/// under the transfer id; the target's import, given <c>fetchFrom</c>, takes it from the source's
/// <c>GET /cluster/capture-result</c> and checks its SHA-256. Between two nodes of a remote host the sector then never
/// crosses the region link.
/// </summary>
internal sealed partial class ClusterControlServer
{
    /// <summary>How long a kept sector waits for its fetch. A gateway that retries recaptures, so this only bounds memory.</summary>
    private static readonly TimeSpan KeptCaptureLifetime = TimeSpan.FromSeconds(60);

    private sealed record KeptCapture(byte[] Sector, string Sha256, DateTime Expires);

    private static readonly ConcurrentDictionary<Guid, KeptCapture> m_keptCaptures = new();

    /// <summary>
    /// Keeps the sector of <paramref name="payload"/> (a HandoverCapture, format 2) under <paramref name="transferId"/>
    /// and answers the payload without it, its sector length 0. The sector's length, entity body length and hash go
    /// into the response headers, for the gateway's import deadline and the target's check.
    /// </summary>
    private static byte[] KeepCapture(HttpListenerContext context, Guid transferId, byte[] payload)
    {
        int clients = BitConverter.ToInt32(payload, 8);
        int lengthAt = 12 + clients * 12 + 4;
        int sectorLength = BitConverter.ToInt32(payload, lengthAt);
        int sectorAt = payload.Length - sectorLength;
        byte[] sector = new byte[sectorLength];
        Buffer.BlockCopy(payload, sectorAt, sector, 0, sectorLength);
        byte[] stripped = new byte[sectorAt];
        Buffer.BlockCopy(payload, 0, stripped, 0, sectorAt);
        BitConverter.GetBytes(0).CopyTo(stripped, lengthAt);
        string hash = Sha256Hex(sector);
        DateTime now = DateTime.UtcNow;
        foreach (var kept in m_keptCaptures)
            if (kept.Value.Expires < now)
                m_keptCaptures.TryRemove(kept.Key, out _);
        m_keptCaptures[transferId] = new KeptCapture(sector, hash, now + KeptCaptureLifetime);
        context.Response.Headers["X-Capture-Sector-Bytes"] = sectorLength.ToString(
            CultureInfo.InvariantCulture
        );
        context.Response.Headers["X-Capture-Sector-Body-Bytes"] = SectorBodyBytes(sector)
            .ToString(CultureInfo.InvariantCulture);
        context.Response.Headers["X-Capture-Sector-Sha256"] = hash;
        return stripped;
    }

    /// <summary>GET /cluster/capture-result?transferId=: the kept sector, for the target (or the gateway's fallback).</summary>
    private static void ServeKeptCapture(HttpListenerContext context)
    {
        Guid transferId =
            OptionalTransferId(context)
            ?? throw new ArgumentException("Missing transferId query parameter");
        if (!m_keptCaptures.TryGetValue(transferId, out KeptCapture kept))
        {
            WriteText(context, 404, "no kept capture for transfer " + transferId + "\n");
            return;
        }
        context.Response.Headers["X-Capture-Sector-Sha256"] = kept.Sha256;
        Write(context, 200, "application/octet-stream", kept.Sector);
    }

    /// <summary>
    /// Target, handler thread: the sector of <paramref name="transferId"/> from <paramref name="source"/>, checked against
    /// <paramref name="sha256"/>. A transport failure or a wrong hash throws <see cref="CaptureFetchException"/>, which the
    /// import route answers 502, so the gateway falls back to carrying the sector itself.
    /// </summary>
    private static byte[] FetchKeptCapture(string source, Guid transferId, string sha256)
    {
        Stopwatch wall = Stopwatch.StartNew();
        byte[] sector;
        try
        {
            using HttpClient client = ClusterHttp.Client(
                LinkRtt.Scaled(TimeSpan.FromSeconds(30), 4)
            );
            using HttpResponseMessage response = Authorized(client)
                .GetAsync(
                    "http://"
                        + source.TrimEnd('/')
                        + "/cluster/capture-result?transferId="
                        + transferId.ToString("D")
                )
                .GetAwaiter()
                .GetResult();
            if (!response.IsSuccessStatusCode)
                throw new CaptureFetchException(
                    "capture-result from "
                        + source
                        + " answered "
                        + (int)response.StatusCode
                        + " "
                        + response.Content.ReadAsStringAsync().GetAwaiter().GetResult().Trim()
                );
            sector = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
        }
        catch (Exception error) when (error is not CaptureFetchException)
        {
            throw new CaptureFetchException(
                "capture-result from " + source + " failed: " + error.Message
            );
        }
        string hash = Sha256Hex(sector);
        if (!string.Equals(hash, sha256, StringComparison.OrdinalIgnoreCase))
            throw new CaptureFetchException(
                "capture-result from "
                    + source
                    + " has SHA-256 "
                    + hash
                    + ", the capture said "
                    + sha256
            );
        Log(
            "capture_fetch transferId="
                + transferId
                + " source="
                + source
                + " bytes="
                + sector.Length
                + " ms="
                + wall.ElapsedMilliseconds
        );
        return sector;
    }

    private sealed class CaptureFetchException : Exception
    {
        public CaptureFetchException(string message)
            : base(message) { }
    }

    private static string Sha256Hex(byte[] bytes)
    {
        using SHA256 sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
    }

    /// <summary>The entity body length a partition save file ("MPS1") declares at offset 84, else the sector's length.</summary>
    private static long SectorBodyBytes(byte[] sector)
    {
        if (
            sector.Length < 100
            || sector[0] != (byte)'M'
            || sector[1] != (byte)'P'
            || sector[2] != (byte)'S'
            || sector[3] != (byte)'1'
        )
            return sector.Length;
        return Math.Max(sector.Length, BitConverter.ToInt64(sector, 84));
    }
}
