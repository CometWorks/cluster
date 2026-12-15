using System.Text.Json;
using ClusterPlugin;
using Cache = Concealment.Accounting.OfflineRateCache;
using Channel = ClusterPlugin.GlobalStateChannel;
using Link = ClusterPlugin.DirectTransportNodeLinkPatch;

static void Check(bool ok, string description)
{
    if (!ok)
        throw new InvalidOperationException(description);
    Console.WriteLine("PASS " + description);
}

static void Contribute(int samples, int epoch = 0) =>
    Channel.Receive(
        "node",
        JsonSerializer.Serialize(new[] { new Cache.Entry("ore", 1, 1, samples, 0, false, epoch) })
    );

OfflineRateCache.Install();
Cache.Receive(
    JsonSerializer.Serialize(
        Enumerable
            .Range(0, 1500)
            .Select(i => new Cache.Entry(i + new string('a', 3960), 1, 1, 1, 0, false))
    )
);
Contribute(1);
OfflineRateCache.Report("[]");
for (int i = 2; i <= 63; i++)
{
    Contribute(i);
    if (i % 9 == 0)
        OfflineRateCache.Report("[]");
}
Check(
    Cache.TryGet("ore", out var latest) && latest.Samples == 63,
    "merged 63 reports without waiting for the link"
);
Check(
    Channel.Sent == 1 && OfflineCompensation.Captures == 1 && Channel.Last.Length >= 6000000,
    $"slow link retained one snapshot ({Channel.Last.Length} bytes) and built no replacements"
);

OfflineRateCache.Clear("ore", 0, Guid.NewGuid());
Contribute(64);
OfflineRateCache.Report("[]");
Check(
    ClusterRuntime.Saves == 1
        && Channel.Sent == 1
        && Cache.Epoch("ore") == 1
        && !Cache.TryGet("ore", out _),
    "clear persists immediately and rejects a late pre-clear measurement"
);
Check(OfflineRateCache.BroadcastPending, "a clear blocked by the ordered queue remains visible");
ClusterRuntime.IsWorldAuthority = false;
OfflineRateCache.Report("[]");
Check(
    Channel.LastRequest == null && !OfflineRateCache.BroadcastPending,
    "a queued empty report after fencing sends nothing and hides the old authority's dirty flag"
);
string contribution = JsonSerializer.Serialize(
    new[] { new Cache.Entry("ore", 1, 1, 65, 0, false) }
);
OfflineRateCache.Report(contribution);
Check(Channel.LastRequest == contribution, "a replica forwards nonempty contributions");
ClusterRuntime.IsWorldAuthority = true;
Link.Depth = 0;
Link.IsConnected = false;
OfflineRateCache.Report("[]");
Check(OfflineCompensation.Captures == 1, "disconnected tick skips serialization");
Check(
    Channel.Snapshot() != Channel.Last,
    "targeted resync sees the clear before the next broadcast"
);
Link.IsConnected = true;
Channel.Fail = true;
try
{
    OfflineRateCache.Report("[]");
    throw new InvalidOperationException("expected send failure");
}
catch (IOException e)
{
    Check(e.Message == "link lost", "send failure surfaced");
}
Check(OfflineRateCache.BroadcastPending, "a failed send remains visible until retry");
Channel.Fail = false;
OfflineRateCache.Report("[]");
Check(
    Channel.Sent == 2 && Channel.Last == OfflineRateCache.PersistedRecord(),
    "retry sends current state without a new contribution"
);
Check(!OfflineRateCache.BroadcastPending, "successful retry clears the pending flag");
Cache.Reset();
Channel.Apply(Channel.Last);
Check(
    Cache.Epoch("ore") == 1
        && !Cache.TryGet("ore", out _)
        && Cache.TryGet("0" + new string('a', 3960), out _),
    "replica converges including the cleared epoch and untouched measurements"
);
Link.Depth = 0;
OfflineRateCache.Clear("ore", 0, Guid.NewGuid());
OfflineRateCache.Report("[]");
Check(
    Channel.Sent == 2 && ClusterRuntime.Saves == 1,
    "clean tick and stale clear do not republish"
);

Channel.DuringSend = () =>
{
    Channel.DuringSend = null;
    Task.Run(() =>
        {
            Contribute(3, epoch: 1);
            OfflineRateCache.Report("[]");
        })
        .WaitAsync(TimeSpan.FromSeconds(3))
        .GetAwaiter()
        .GetResult();
};
OfflineRateCache.Clear("other");
OfflineRateCache.Report("[]");
Check(Channel.Sent == 3, "overlapping tick cannot enqueue a second capture");
Link.Depth = 256;
OfflineRateCache.Report("[]");
Check(
    Channel.Sent == 4 && Channel.Last == Channel.Snapshot(),
    "a concurrent change survives capture"
);

Link.Depth = 0;
int before = Channel.Sent;
for (int i = 0; i < 7; i++)
{
    for (int n = 0; n < 9; n++)
        Contribute(4 + 9 * i + n, epoch: 1);
    OfflineRateCache.Report("[]");
    Link.Depth = 0;
}
Check(
    Channel.Sent - before == 7 && Channel.Last == Channel.Snapshot(),
    "63 reports over seven drained ticks produce seven current records"
);

namespace Concealment.Accounting
{
    static class HostSettings
    {
        public static string Get(string key) => throw new NotSupportedException(key);
    }
}

namespace ClusterPlugin
{
    static class ClusterRuntime
    {
        public static bool IsWorldAuthority = true;
        public static bool IsClustered => true;
        public static int Saves;

        public static void RequestGlobalSave() => Saves++;
    }

    static class SecretRedactor
    {
        public static string Redact(string message) => message;
    }

    static class DirectTransportNodeLinkPatch
    {
        public static bool IsConnected = true;
        public static int Depth;

        public static int GlobalOrderedDepth() => Depth;
    }

    static class OfflineCompensation
    {
        public static int Captures;

        public static object Call(string method, params object[] args)
        {
            switch (method)
            {
                case "CacheSnapshot":
                    Captures++;
                    return Cache.PersistedRecord();
                case "CacheReceive":
                    Cache.Receive((string)args[0]);
                    return null;
                case "CacheRestore":
                    Cache.Restore((string)args[0]);
                    return null;
                case "CacheClear":
                    return Cache.ClearOnAuthority((string)args[0], (int?)args[1]);
                default:
                    throw new NotSupportedException(method);
            }
        }
    }

    static class GlobalStateChannel
    {
        public static Action<string, string> Receive;
        static readonly Dictionary<string, Func<string, string, string>> Commands = new();
        public static int Sent;
        public static bool Fail;
        public static string Last;
        public static string LastRequest;
        public static Action DuringSend;
        public static Func<string> Snapshot;
        public static Action<string> Apply;

        public static void RegisterAuthorityHandler(string name, Action<string, string> handler) =>
            Receive = handler;

        public static void RegisterCommandHandler(
            string name,
            Func<string, string, string> handler,
            bool journaled
        ) => Commands.Add(name, handler);

        public static string ExecuteLocalCommand(string name, string payload, Guid? id = null) =>
            Commands[name]("wa", payload);

        public static void RegisterSnapshot(
            string name,
            Func<string> provider,
            Action<string> handler
        ) => Snapshot = provider;

        public static void RegisterReplicaHandler(string name, Action<string> handler) =>
            Apply = handler;

        public static void SendRequest(string name, string payload) => LastRequest = payload;

        public static string SendCommand(string name, string payload, Guid? id = null) =>
            throw new NotSupportedException();

        public static void Publish(string name, string payload, bool retry = true)
        {
            if (Fail)
                throw new IOException("link lost");
            DuringSend?.Invoke();
            Sent++;
            Last = payload;
            Link.Depth += (payload.Length + 1013) / 1014;
        }
    }
}
