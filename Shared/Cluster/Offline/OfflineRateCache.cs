using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ClusterPlugin;

internal static class OfflineRateCache
{
    private const string Subsystem = "offline-rates";

    // Leave room for ordinary global traffic without waiting for a completely idle link.
    private const int MaxQueuedPackets = 256;
    private static readonly object Publisher = new();
    private static volatile bool m_dirty;
    private static long m_next;

    internal static bool BroadcastPending => m_dirty && ClusterRuntime.IsWorldAuthority;

    internal static void Install()
    {
        GlobalStateChannel.RegisterAuthorityHandler(Subsystem, Receive);
        GlobalStateChannel.RegisterCommandHandler(
            Subsystem + "-clear",
            (_, key) => ClearOnAuthority(key),
            journaled: true
        );
        GlobalStateChannel.RegisterCommandHandler(
            Subsystem + "-clear-epoch",
            (_, payload) =>
            {
                var request =
                    JsonSerializer.Deserialize<ClearRequest>(payload)
                    ?? throw new ArgumentException("Missing cache clear request");
                return ClearOnAuthority(request.Key, request.ExpectedEpoch);
            },
            journaled: true
        );
        GlobalStateChannel.RegisterReplicaHandler(Subsystem, Restore);
        GlobalStateChannel.RegisterSnapshot(Subsystem, PersistedRecord, Restore);
    }

    internal static void Update()
    {
        if (!ClusterRuntime.IsClustered || Environment.TickCount64 < m_next)
            return;
        m_next = Environment.TickCount64 + 5000;
        string payload = (string)OfflineCompensation.Call("CacheContributions");
        if (payload == "[]" && !BroadcastPending)
            return;
        _ = Task.Run(() =>
        {
            try
            {
                Report(payload);
            }
            catch (Exception e)
            {
                Console.WriteLine(
                    "[ClusterPlugin] offline rate cache publish deferred: "
                        + SecretRedactor.Redact(e.Message)
                );
            }
        });
    }

    internal static void Report(string payload)
    {
        if (!ClusterRuntime.IsWorldAuthority)
        {
            if (payload != "[]")
                GlobalStateChannel.SendRequest(Subsystem, payload);
            return;
        }
        if (payload != "[]")
            Receive("local", payload);

        if (!Monitor.TryEnter(Publisher))
            return;
        try
        {
            if (
                !m_dirty
                || !DirectTransportNodeLinkPatch.IsConnected
                || DirectTransportNodeLinkPatch.GlobalOrderedDepth() > MaxQueuedPackets
            )
                return;

            // Consume before capture so a concurrent contribution or clear schedules another tick.
            m_dirty = false;
            GlobalStateChannel.Publish(Subsystem, PersistedRecord(), retry: false);
        }
        catch
        {
            m_dirty = true;
            throw;
        }
        finally
        {
            Monitor.Exit(Publisher);
        }
    }

    private static void Receive(string origin, string payload)
    {
        OfflineCompensation.Call("CacheReceive", payload);
        m_dirty = true;
    }

    internal static string PersistedRecord()
    {
        // A resync must not overtake an older capture waiting for its broadcast sequence.
        lock (Publisher)
            return (string)OfflineCompensation.Call("CacheSnapshot");
    }

    internal static void Restore(string payload) =>
        OfflineCompensation.Call("CacheRestore", payload);

    internal static string Clear(string key) =>
        ClusterRuntime.IsWorldAuthority
            ? GlobalStateChannel.ExecuteLocalCommand(Subsystem + "-clear", key)
            : GlobalStateChannel.SendCommand(Subsystem + "-clear", key);

    private sealed record ClearRequest(string Key, int ExpectedEpoch);

    internal static string Clear(string key, int expectedEpoch, Guid operationId)
    {
        if (expectedEpoch < 0)
            throw new ArgumentException("expectedEpoch must be non-negative");
        string payload = JsonSerializer.Serialize(new ClearRequest(key, expectedEpoch));
        return ClusterRuntime.IsWorldAuthority
            ? GlobalStateChannel.ExecuteLocalCommand(
                Subsystem + "-clear-epoch",
                payload,
                operationId
            )
            : GlobalStateChannel.SendCommand(Subsystem + "-clear-epoch", payload, operationId);
    }

    private static string ClearOnAuthority(string key, int? expectedEpoch = null)
    {
        string result = (string)OfflineCompensation.Call("CacheClear", key, expectedEpoch);
        using var reply = JsonDocument.Parse(result);
        if (!reply.RootElement.GetProperty("cleared").GetBoolean())
            return result;
        m_dirty = true;
        ClusterRuntime.RequestGlobalSave();
        return result;
    }

    internal static object Status() => OfflineCompensation.Call("CacheStatus");
}
