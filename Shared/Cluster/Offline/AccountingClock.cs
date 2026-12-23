using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Sandbox.Game.World;

namespace ClusterPlugin;

// Resource work is not replication time. The Gateway durably acknowledges actual
// WA native progress; neither a missed sample nor wall time extrapolates work.
internal static class AccountingClock
{
    internal sealed record Sample(
        [property: JsonRequired] string World,
        [property: JsonRequired] string Epoch,
        [property: JsonRequired] long Frame,
        [property: JsonRequired] long Generation,
        [property: JsonRequired] long SunTicks,
        [property: JsonRequired] long HistoryFrom,
        [property: JsonRequired] Dictionary<long, long> SunRuns,
        [property: JsonRequired] int Version = 1
    );

    private static readonly object Sync = new();
    private static Sample committed;
    private static bool gatewaySeen;
    private static MySession session;
    private static int lastNative;
    private static long frame;
    private static long frameOrigin;
    private static string epoch;
    private static string nativeEpoch;
    private static int lastLocalNative;
    private static long localFrame;
    private static long localHistoryFrom;
    private static long phaseTicks;
    private static readonly SortedDictionary<long, long> pendingSun = new();
    private static readonly SortedDictionary<long, long> localSun = new();
    private static long localRunFrame,
        localRunTicks,
        authorityRunFrame,
        authorityRunTicks;
    private static bool haveLocalRun,
        haveAuthorityRun;
    private static string fault;
    private const string Subsystem = "offline-accounting-clock";
    private static readonly HttpClient Client = ClusterHttp.Client(TimeSpan.FromSeconds(10));

    internal static void Install()
    {
        ClusterRuntime.AuthorizeRegistryClient(Client);
        GlobalStateChannel.RegisterQueryHandler(
            Subsystem,
            (_, _) =>
            {
                // The sample is taken on the game thread; the Registry commit runs here, on the link thread, so
                // the WA's game thread does not wait for the Registry (SE-2193 audit).
                var done = new TaskCompletionSource<Sample>(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                Sandbox.MySandboxGame.Static.Invoke(
                    () =>
                    {
                        try
                        {
                            done.TrySetResult(Sampled());
                        }
                        catch (Exception e)
                        {
                            done.TrySetException(e);
                        }
                    },
                    "Cluster native accounting snapshot"
                );
                return JsonSerializer.Serialize(
                    Commit(done.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult())
                );
            }
        );
    }

    /// <summary>Game thread: the WA's current sample, as committed next.</summary>
    private static Sample Sampled()
    {
        Update();
        return Proposal()
            ?? throw new InvalidOperationException("WA simulation clock has not initialized");
    }

    private static Sample Commit(Sample sample)
    {
        var body = new
        {
            Node = Environment.GetEnvironmentVariable("CLUSTER_NODE_ID"),
            Epoch = ClusterRuntime.RegistryNodeEpoch,
            Sample = sample,
        };
        using var content = new StringContent(
            JsonSerializer.Serialize(body),
            System.Text.Encoding.UTF8,
            "application/json"
        );
        string gateway = Environment
            .GetEnvironmentVariable("CLUSTER_GATEWAY_REGISTRY")
            ?.TrimEnd('/');
        using var response = Client
            .PostAsync(gateway + "/registry/offline-accounting-clock", content)
            .GetAwaiter()
            .GetResult();
        response.EnsureSuccessStatusCode();
        var result = JsonSerializer.Deserialize<Sample>(response.Content.ReadAsStream());
        Receive(result, ClusterRuntime.AuthorityGeneration);
        return result;
    }

    // SE-2202: a fresh sample asked for on a worker before a freeze or wake, so the game thread does not wait for it.
    private static DateTime s_freshUntil;
    private static DateTime s_freshAskedAt;
    private static Task s_freshRequest;
    private static readonly List<Action> s_freshArrived = new();
    private static readonly TimeSpan FreshLife = TimeSpan.FromSeconds(2);

    /// <summary>True when the last fresh request got no sample (the WA unreachable).</summary>
    internal static bool FreshFailed { get; private set; }

    // Game thread: when the first of the failed requests in a row was made, and when the last one ended; 0 = none failed.
    private static long s_failingSince;
    private static long s_lastFailed;

    /// <summary>Game thread, after <see cref="EnsureFresh"/>: for how long every fresh request has failed, 0 after one that
    /// got its sample. A failure from before a pause of 10 s without requests doesn't count.</summary>
    internal static long FreshFailingMs =>
        s_failingSince == 0 ? 0 : Environment.TickCount64 - s_failingSince;

    private static bool AsyncFresh =>
        ClusterRuntime.IsClustered && !ClusterRuntime.IsWorldAuthority && WaOutbox.Enabled;

    /// <summary>
    /// SE-2202, game thread, before a freeze or a wake: true when a sample the WA committed after this node asked for it
    /// arrived in the last 2 s (and is at least <paramref name="minFrame"/>), so <see cref="ReadFresh"/> answers without
    /// a round trip. Otherwise asks for one on a worker and answers false; the caller tries again, and
    /// <paramref name="arrived"/> runs on the game thread once the answer is in. The order stays that of the blocking
    /// read: decision, WA commit, transition. Always true where the blocking read is in use. A sample asked for before
    /// <paramref name="askedAfter"/> does not count (a wake needs one newer than the freezes it ends).
    /// </summary>
    internal static bool EnsureFresh(DateTime askedAfter = default, Action arrived = null)
    {
        if (!AsyncFresh)
            return true;
        lock (Sync)
            if (
                DateTime.UtcNow < s_freshUntil
                && committed != null
                && s_freshAskedAt >= askedAfter
                && Ready
            )
                return true;
        if (arrived != null)
            s_freshArrived.Add(arrived);
        if (s_freshRequest != null)
            return false;
        DateTime asked = DateTime.UtcNow;
        long began = Environment.TickCount64;
        if (began - s_lastFailed > 10_000)
            s_failingSince = 0;
        s_freshRequest = Task.Run(() =>
        {
            bool ok = false;
            try
            {
                // SE-2236: one attempt, as the blocking read made. A read needs no exactly-once retry, and the outbox's
                // retry until answered held a drain forever when the WA never got the command: FreshFailed lets the
                // drain fall back to the last durable clock, and a wake or a sweep asks again on its next pass.
                Sample sample = JsonSerializer.Deserialize<Sample>(
                    GlobalStateChannel.SendCommand(Subsystem, "")
                );
                Receive(sample, ClusterRuntime.AuthorityGeneration);
                lock (Sync)
                {
                    s_freshUntil = DateTime.UtcNow + FreshLife;
                    s_freshAskedAt = asked;
                }
                ok = true;
            }
            catch (Exception e)
            {
                Console.WriteLine(
                    "[ClusterPlugin] accounting clock fresh read failed: "
                        + SecretRedactor.Redact(e.Message)
                );
            }
            Sandbox.MySandboxGame.Static?.Invoke(
                () =>
                {
                    FreshFailed = !ok;
                    if (ok)
                        s_failingSince = 0;
                    else
                    {
                        s_lastFailed = Environment.TickCount64;
                        if (s_failingSince == 0)
                            s_failingSince = began;
                    }
                    s_freshRequest = null;
                    Action[] waiting = s_freshArrived.ToArray();
                    s_freshArrived.Clear();
                    foreach (Action each in waiting)
                        each();
                },
                "ClusterPlugin accounting clock fresh"
            );
        });
        return false;
    }

    // Freeze and wake linearize at an actual WA native-work sample, not at a
    // possibly old heartbeat. Replies are published only after the durable commit.
    internal static (string Epoch, long Frame, long Generation, long SunTicks) ReadFresh()
    {
        // SE-2202: the transition's caller had the sample fetched off the game thread (EnsureFresh).
        if (AsyncFresh)
            lock (Sync)
                if (DateTime.UtcNow < s_freshUntil && Ready)
                    return Read();
        var sample = ClusterRuntime.IsWorldAuthority
            ? Commit(Sampled())
            : JsonSerializer.Deserialize<Sample>(GlobalStateChannel.SendCommand(Subsystem, ""));
        Receive(sample, ClusterRuntime.AuthorityGeneration);
        return Read();
    }

    internal static byte[] SunPath(string domain, string requestedEpoch, long from, long through)
    {
        if (domain == "ClusterLocal")
        {
            lock (Sync)
            {
                if (
                    requestedEpoch != nativeEpoch
                    || from < localHistoryFrom
                    || through > localFrame
                    || through < from
                )
                    throw new InvalidDataException("Local sun/work interval is unavailable");
                if (through > from && !localSun.Any(p => p.Key <= from))
                    throw new InvalidDataException("Local sun/work origin is missing");
                var prior = localSun.LastOrDefault(p => p.Key <= from);
                var runs = localSun
                    .Where(p => p.Key > from && p.Key < through)
                    .Prepend(prior)
                    .Select(p => new[] { p.Key, p.Value })
                    .ToArray();
                return JsonSerializer.SerializeToUtf8Bytes(
                    new
                    {
                        Version = 1,
                        Epoch = nativeEpoch,
                        From = from,
                        Through = through,
                        Runs = runs,
                    }
                );
            }
        }
        string gateway = Environment
            .GetEnvironmentVariable("CLUSTER_GATEWAY_REGISTRY")
            ?.TrimEnd('/');
        return Client
            .GetByteArrayAsync(
                gateway
                    + "/registry/offline-accounting-sun?epoch="
                    + Uri.EscapeDataString(requestedEpoch)
                    + "&from="
                    + from
                    + "&through="
                    + through
            )
            .GetAwaiter()
            .GetResult();
    }

    internal static void CompletedNativeUpdate(MySession current, int before, long sunTicks)
    {
        try
        {
            RecordNativeUpdate(current, before, sunTicks);
        }
        catch (Exception e) when (e is InvalidDataException or OverflowException)
        {
            // A missing accounting observation holds settlement, not the game.
            lock (Sync)
                fault ??= e.Message;
        }
    }

    internal static long SunTicks(MySession current) =>
        current.ElapsedGameTime.Ticks
        - (
            ClusterRuntime.IsWorldAuthority
                ? TimeOfDayService.OffsetMilliseconds
                : SessionClockPatch.AppliedOffsetMilliseconds
        ) * 10000;

    private static void RecordNativeUpdate(MySession current, int before, long sunTicks)
    {
        if (
            current?.Ready != true
            || !ClusterRuntime.IsClustered
            || before == current.GameplayFrameCounter
        )
            return;
        lock (Sync)
        {
            if (!ReferenceEquals(session, current))
            {
                ObserveLocal();
                return;
            }
            if (unchecked((uint)(current.GameplayFrameCounter - before)) != 1 || sunTicks < 0)
                throw new InvalidDataException("Unobserved native accounting progress");
            ObserveLocal();
            long work = localFrame - 1;
            if (
                !haveLocalRun
                || sunTicks != checked(localRunTicks + (work - localRunFrame) * 160000)
            )
            {
                localSun[work] = sunTicks;
                localRunFrame = work;
                localRunTicks = sunTicks;
                haveLocalRun = true;
            }
            if (localFrame % 100 == 0)
            {
                // LIVE profiles have already executed their native work. This
                // advisory cache is bounded by the existing observation window;
                // durable unpaid WA runs below are never evicted here.
                long window = (ClusterConfig.GetInt("offline.observeSeconds") * 1000L + 15) / 16;
                if (ClusterConfig.Get("offline.longObservation") == "InPlace")
                    window = Math.Max(
                        window,
                        checked(
                            (long)
                                Math.Ceiling(
                                    current.Settings.SunRotationIntervalMinutes * 60000d / 16
                                )
                        )
                    );
                localHistoryFrom = Math.Max(0, localFrame - Math.Max(1, window));
                var older = localSun.Keys.TakeWhile(k => k <= localHistoryFrom).ToArray();
                foreach (long key in older.Take(Math.Max(0, older.Length - 1)))
                    localSun.Remove(key);
            }
            if (ClusterRuntime.IsWorldAuthority && epoch != null)
            {
                if (
                    !haveAuthorityRun
                    || sunTicks != checked(authorityRunTicks + (frame - authorityRunFrame) * 160000)
                )
                {
                    pendingSun[frame] = sunTicks;
                    authorityRunFrame = frame;
                    authorityRunTicks = sunTicks;
                    haveAuthorityRun = true;
                }
                frame = checked(frame + 1);
            }
            phaseTicks = SunTicks(current);
        }
    }

    internal static long NativeFrame
    {
        get
        {
            lock (Sync)
            {
                ObserveLocal();
                return localFrame;
            }
        }
    }
    internal static double NativeMilliseconds => checked(NativeFrame * 16);

    private static void ObserveLocal()
    {
        var current = MySession.Static;
        if (current?.Ready != true)
            throw new InvalidOperationException("Native accounting session is unavailable");
        if (!ReferenceEquals(session, current))
        {
            session = current;
            nativeEpoch = Guid.NewGuid().ToString("D");
            lastNative = lastLocalNative = current.GameplayFrameCounter;
            localFrame = 0;
            localHistoryFrom = 0;
            epoch = null;
            localSun.Clear();
            pendingSun.Clear();
            haveLocalRun = haveAuthorityRun = false;
            fault = null;
        }
        localFrame = checked(
            localFrame + unchecked((uint)(current.GameplayFrameCounter - lastLocalNative))
        );
        lastLocalNative = current.GameplayFrameCounter;
    }

    internal static string NativeEpoch
    {
        get
        {
            lock (Sync)
                return nativeEpoch
                    ?? throw new InvalidOperationException(
                        "Native accounting session is unavailable"
                    );
        }
    }

    internal static void Update()
    {
        var current = MySession.Static;
        if (current?.Ready != true)
            return;
        lock (Sync)
        {
            ObserveLocal();
            if (!ClusterRuntime.IsWorldAuthority || !gatewaySeen)
                return;
            string world = current.WorldId.ToString();
            if (committed != null && committed.World != world)
                throw new InvalidDataException("Accounting clock belongs to another world");
            if (epoch == null)
            {
                epoch = committed?.Epoch ?? Guid.NewGuid().ToString("D");
                frame = committed?.Frame ?? 0;
                frameOrigin = frame;
                lastNative = current.GameplayFrameCounter;
            }
            phaseTicks = SunTicks(current);
        }
    }

    internal static Sample Proposal()
    {
        if (ClusterSeams.AccountingClockHeld?.Invoke() == true)
            return null;
        lock (Sync)
            return
                fault != null
                || epoch == null
                || session?.Ready != true
                || !ClusterRuntime.IsWorldAuthority
                ? null
                : new(
                    session.WorldId.ToString(),
                    epoch,
                    frame,
                    ClusterRuntime.AuthorityGeneration,
                    phaseTicks,
                    committed?.Frame ?? 0,
                    pendingSun
                        .Where(p => p.Key >= (committed?.Frame ?? 0))
                        .ToDictionary(p => p.Key, p => p.Value)
                );
    }

    internal static void Receive(Sample value, long generation)
    {
        lock (Sync)
        {
            gatewaySeen = true;
            if (value == null)
                return;
            if (
                value.Version != 1
                || value.SunTicks < 0
                || value.SunRuns == null
                || !Guid.TryParseExact(value.Epoch, "D", out _)
                || value.Frame < 0
                || value.Generation <= 0
                || value.Generation > generation
                || string.IsNullOrEmpty(value.World)
            )
                throw new InvalidDataException("Invalid durable accounting clock");
            if (
                committed != null
                && (
                    value.World != committed.World
                    || value.Epoch != committed.Epoch
                    || value.Frame < committed.Frame && value.Generation > committed.Generation
                )
            )
                throw new InvalidDataException(
                    "Durable accounting clock changed epoch or moved backwards"
                );
            // SE-2211: a sample of this or an older generation below the committed frame is a late reply: the
            // Registry's heartbeat brought a newer one first (both are durable). Keep the newer one.
            if (
                committed != null
                && (value.Generation < committed.Generation || value.Frame < committed.Frame)
            )
                return;
            committed = value;
            foreach (long key in pendingSun.Keys.TakeWhile(k => k < value.Frame).ToArray())
                pendingSun.Remove(key);
        }
    }

    internal static bool Ready
    {
        get
        {
            lock (Sync)
                return !ClusterRuntime.IsAuthorityFenced
                    && fault == null
                    && committed != null
                    && committed.Generation == ClusterRuntime.AuthorityGeneration
                    && MySession.Static?.Ready == true
                    && committed.World == MySession.Static.WorldId.ToString();
        }
    }

    internal static (string Epoch, long Frame, long Generation, long SunTicks) Read()
    {
        lock (Sync)
        {
            if (!Ready)
                throw new InvalidOperationException(
                    "Current durable WA simulation clock is unavailable: " + fault
                );
            return (committed.Epoch, committed.Frame, committed.Generation, committed.SunTicks);
        }
    }
}
