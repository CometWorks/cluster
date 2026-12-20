using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace ClusterPlugin;

internal static class GlobalCommandLedger
{
    internal const string AdminSafeZonesSubsystem = "admin-safezones";
    private const int MaxEntries = 4096;
    private static readonly object Sync = new();
    private static readonly Dictionary<Key, Stored> Results = new();
    private static readonly Dictionary<Key, Inflight> Pending = new();
    private static long m_order;
    private static long m_durableOrder;
    private static bool m_capturing;

    public static GlobalCommandResult Execute(
        string subsystem,
        Guid operationId,
        string payload,
        Func<GlobalCommandResult> handler
    ) => Execute(subsystem, operationId, payload, handler, out _);

    /// <summary>
    /// <paramref name="order"/> is the result's place in the ledger (0 for a refusal the ledger does not keep): the
    /// result is in a recoverable global save once <see cref="IsDurable"/> says so (#1270).
    /// With <paramref name="waitInFlight"/> off, an operation another thread is still running gives null instead of
    /// waiting for it: the game thread must not wait, as that handler may be waiting for the game thread (SE-1561).
    /// </summary>
    public static GlobalCommandResult Execute(
        string subsystem,
        Guid operationId,
        string payload,
        Func<GlobalCommandResult> handler,
        out long order,
        bool waitInFlight = true
    )
    {
        order = 0;
        if (
            string.IsNullOrWhiteSpace(subsystem)
            || operationId == Guid.Empty
            || payload == null
            || handler == null
        )
            throw new ArgumentException(
                "A subsystem, operation ID, payload, and handler are required"
            );
        var key = new Key(subsystem, operationId);
        string fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        TaskCompletionSource<GlobalCommandResult> pending;
        bool owner;
        lock (Sync)
        {
            while (m_capturing)
                System.Threading.Monitor.Wait(Sync);
            if (Results.TryGetValue(key, out Stored stored))
            {
                if (stored.Fingerprint != fingerprint)
                    return Conflict();
                order = stored.Order;
                return stored.Result;
            }
            if (!Pending.TryGetValue(key, out Inflight inflight))
            {
                pending = new TaskCompletionSource<GlobalCommandResult>(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                Pending.Add(key, new Inflight(fingerprint, pending));
                owner = true;
            }
            else
            {
                if (inflight.Fingerprint != fingerprint)
                    return Conflict();
                pending = inflight.Completion;
                owner = false;
            }
        }
        if (!owner)
        {
            if (!waitInFlight)
                return null;
            GlobalCommandResult shared = pending.Task.GetAwaiter().GetResult();
            lock (Sync)
                order = Results.TryGetValue(key, out Stored done) ? done.Order : 0;
            return shared;
        }

        GlobalCommandResult result;
        try
        {
            result = GlobalCommandCodec.Read(GlobalCommandCodec.Write(handler()));
        }
        catch (Exception exception)
        {
            result = new GlobalCommandResult(
                false,
                string.Empty,
                SecretRedactor.Redact(exception.Message)
            );
        }
        lock (Sync)
        {
            Results[key] = Store(subsystem, order = ++m_order, fingerprint, result);
            Pending.Remove(key);
            // ponytail: retain recent outcomes; move this table to durable transaction storage if 4096 live operations is insufficient.
            Trim();
            System.Threading.Monitor.PulseAll(Sync);
        }
        pending.SetResult(result);
        return result;
    }

    /// <summary>
    /// SE-2499: results a pending replay still needs (an admitted contract settlement whose transition no node reported
    /// ended, and its legs). Kept while older results are evicted, as long as the table has room for them.
    /// </summary>
    internal static Func<string, Guid, bool> Pinned;

    // Under Sync. Oldest first, pinned results last; the table never holds more than MaxEntries, which a snapshot's
    // reader (and an older build's) requires.
    private static void Trim()
    {
        Func<string, Guid, bool> pinned = Pinned;
        while (Results.Count > MaxEntries)
        {
            Key victim = Results
                .MinBy(item =>
                    (
                        pinned != null && pinned(item.Key.Subsystem, item.Key.OperationId) ? 1 : 0,
                        item.Value.Order
                    )
                )
                .Key;
            Results.Remove(victim);
        }
    }

    // A successful zone edit returns the entire replica set. The global save already
    // carries that set. Keep the receipt (including on restore from older saves), so
    // a retry can get the current view without executing the edit a second time.
    private static Stored Store(
        string subsystem,
        long order,
        string fingerprint,
        GlobalCommandResult result
    )
    {
        if (subsystem == AdminSafeZonesSubsystem && result.Success)
            result = result with { Payload = string.Empty };
        return new Stored(order, fingerprint, result);
    }

    // Called outside Sync: reading the current set takes the safe-zone lock.
    internal static GlobalCommandResult ZoneReply(GlobalCommandResult result, Func<string> snapshot)
    {
        if (!result.Success || result.Payload.Length != 0)
            return result;
        string view = snapshot();
        if (view == null || view.Length > GlobalCommandCodec.MaxPayloadLength)
            return new(false, "", "World Authority safe zone snapshot unavailable");
        return result with { Payload = view };
    }

    private static GlobalCommandResult Conflict() =>
        new(false, string.Empty, "Operation ID was reused with a different payload");

    /// <summary>
    /// <paramref name="order"/>: every result up to it is in <paramref name="ledger"/>, and no handler ran while
    /// <paramref name="capture"/> did, so the state those results describe is in <paramref name="value"/> too.
    /// </summary>
    public static bool TryCapture<T>(
        Func<T> capture,
        out T value,
        out string ledger,
        out long order
    )
    {
        if (capture == null)
            throw new ArgumentNullException(nameof(capture));
        lock (Sync)
        {
            if (Pending.Count != 0)
            {
                value = default;
                ledger = null;
                order = 0;
                return false;
            }
            m_capturing = true;
        }
        try
        {
            value = capture();
            lock (Sync)
            {
                ledger = WriteSnapshot();
                order = m_order;
            }
            return true;
        }
        finally
        {
            lock (Sync)
            {
                m_capturing = false;
                System.Threading.Monitor.PulseAll(Sync);
            }
        }
    }

    /// <summary>A global save that holds every result up to <paramref name="order"/> is registered and recoverable.</summary>
    public static void MarkDurable(long order)
    {
        lock (Sync)
            m_durableOrder = Math.Max(m_durableOrder, order);
    }

    public static bool IsDurable(long order)
    {
        lock (Sync)
            return order <= m_durableOrder;
    }

    public static long DurableOrder
    {
        get
        {
            lock (Sync)
                return m_durableOrder;
        }
    }

    /// <summary>The order of the newest result (after <see cref="Restore"/>: of the restored save's last one).</summary>
    public static long Order
    {
        get
        {
            lock (Sync)
                return m_order;
        }
    }

    /// <summary>
    /// #1318: a journaled command a replacement World Authority replayed, recorded under its operation id and its order
    /// with the result its node was given, so a retry gets that answer and new commands are numbered after it.
    /// </summary>
    public static void Replay(
        string subsystem,
        Guid operationId,
        string payload,
        long order,
        GlobalCommandResult result
    )
    {
        if (
            string.IsNullOrWhiteSpace(subsystem)
            || operationId == Guid.Empty
            || payload == null
            || order <= 0
            || result == null
        )
            throw new ArgumentException(
                "A subsystem, operation ID, payload, order, and result are required"
            );
        string fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        lock (Sync)
        {
            while (m_capturing)
                System.Threading.Monitor.Wait(Sync);
            Results[new Key(subsystem, operationId)] = Store(subsystem, order, fingerprint, result);
            m_order = Math.Max(m_order, order);
            Trim();
        }
    }

    public static string Snapshot()
    {
        lock (Sync)
            return WriteSnapshot();
    }

    public static void Restore(string payload)
    {
        SnapshotModel snapshot =
            JsonSerializer.Deserialize<SnapshotModel>(
                string.IsNullOrWhiteSpace(payload) ? "{\"Entries\":[]}" : payload
            ) ?? throw new InvalidOperationException("Invalid global command ledger");
        if (
            snapshot.Entries == null
            || snapshot.Entries.Length > MaxEntries
            || snapshot.Entries.Any(entry =>
                string.IsNullOrWhiteSpace(entry.Subsystem)
                || entry.Subsystem.Length > 128
                || entry.OperationId == Guid.Empty
                || entry.Order <= 0
                || entry.Fingerprint?.Length != 64
                || entry.Fingerprint.Any(character => !Uri.IsHexDigit(character))
                || entry.Result == null
            )
            || snapshot
                .Entries.Select(entry => new Key(entry.Subsystem, entry.OperationId))
                .Distinct()
                .Count() != snapshot.Entries.Length
            || snapshot.Entries.Select(entry => entry.Order).Distinct().Count()
                != snapshot.Entries.Length
        )
            throw new InvalidOperationException("Invalid global command ledger entries");
        lock (Sync)
        {
            if (Pending.Count != 0)
                throw new InvalidOperationException(
                    "Cannot restore the command ledger while operations are pending"
                );
            Results.Clear();
            foreach (Entry entry in snapshot.Entries)
                Results.Add(
                    new Key(entry.Subsystem, entry.OperationId),
                    Store(
                        entry.Subsystem,
                        entry.Order,
                        entry.Fingerprint,
                        GlobalCommandCodec.Read(GlobalCommandCodec.Write(entry.Result))
                    )
                );
            m_order = snapshot.Entries.Select(entry => entry.Order).DefaultIfEmpty().Max();
            // Restored from a catalogued global save: durable already.
            m_durableOrder = m_order;
        }
    }

    private static string WriteSnapshot() =>
        JsonSerializer.Serialize(
            new SnapshotModel(
                Results
                    .OrderBy(item => item.Value.Order)
                    .Select(item => new Entry(
                        item.Key.Subsystem,
                        item.Key.OperationId,
                        item.Value.Order,
                        item.Value.Fingerprint,
                        item.Value.Result
                    ))
                    .ToArray()
            )
        );

    private readonly record struct Key(string Subsystem, Guid OperationId);

    private sealed record Stored(long Order, string Fingerprint, GlobalCommandResult Result);

    private sealed record Inflight(
        string Fingerprint,
        TaskCompletionSource<GlobalCommandResult> Completion
    );

    private sealed record Entry(
        string Subsystem,
        Guid OperationId,
        long Order,
        string Fingerprint,
        GlobalCommandResult Result
    );

    private sealed record SnapshotModel(Entry[] Entries);
}
