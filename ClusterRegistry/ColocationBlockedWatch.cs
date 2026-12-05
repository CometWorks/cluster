namespace ClusterRegistry;

/// <summary>
/// SE-2294: what the Gateway does about a co-location that is blocked on both sides (Partitioning §6.10).
///
/// Before it, the Gateway logged the INCIDENT line about once a second and did nothing else. A player on one side then
/// saw the other side's grids only as impostors until the HandoverBlocked backoff (up to an hour) ran out and the gate
/// passed, which it never does for a deterministic residual (SE-2291: ItzKosher's drone on the Moon, live
/// octahedron-test 2026-12-05 03:04-04:23Z, 2102 INCIDENT lines for one partition). The cluster health showed nothing.
///
/// Per blocked component this now:
///  - logs the INCIDENT at most once per <see cref="LogEvery"/>, with how long it has lasted and its clients;
///  - logs an ALARM once the block has lasted <see cref="AlarmAfter"/> with a client in the component (the Cluster
///    Monitor pages on it), repeated hourly while it lasts;
///  - while a client is in the component, releases the backoff of the blocked members on the side that has to move
///    every <see cref="RetryEvery"/>, so a residual cleared by a deploy or a changed grid is retried within that time
///    instead of an hour. A deterministic residual fails again and costs one short freeze of that side.
/// </summary>
internal sealed class ColocationBlockedWatch(
    Func<DateTime> clock,
    TimeSpan logEvery,
    TimeSpan alarmAfter,
    TimeSpan retryEvery
)
{
    internal TimeSpan AlarmAfter => alarmAfter;

    /// <summary>Zero turns the faster retry off.</summary>
    internal TimeSpan RetryEvery => retryEvery;

    private static readonly TimeSpan AlarmRepeat = TimeSpan.FromHours(1);

    /// <summary>A released member leaves the incident set for the passes that retry it; a component missing longer
    /// than this was co-located, or its block cleared, and a later block starts a new episode.</summary>
    private TimeSpan ForgetAfter =>
        TimeSpan.FromTicks(Math.Max(TimeSpan.FromMinutes(2).Ticks, 2 * retryEvery.Ticks));

    private sealed class Episode(DateTime since)
    {
        public readonly DateTime Since = since;
        public DateTime LastSeen = since;
        public DateTime? LastLogged;
        public DateTime? LastAlarm;
        public DateTime LastRetry = since;
    }

    private readonly Dictionary<ulong, Episode> _episodes = [];

    /// <summary>One blocked component of a pass: its key (smallest blocked member), clients, and the blocked members
    /// on the side that has to move.</summary>
    internal readonly record struct Blocked(ulong Key, int Clients, ulong[] Retry);

    /// <summary>What to do about one component this pass.</summary>
    internal readonly record struct Verdict(
        ulong Key,
        TimeSpan For,
        bool Log,
        bool Alarm,
        ulong[] Release
    );

    /// <summary>The blocked components of one planner pass. Returns a verdict for each.</summary>
    internal Verdict[] Observe(IEnumerable<Blocked> pass)
    {
        DateTime now = clock();
        List<Verdict> verdicts = [];
        foreach (Blocked blocked in pass.GroupBy(x => x.Key).Select(x => x.First()))
        {
            if (!_episodes.TryGetValue(blocked.Key, out Episode? episode))
                _episodes[blocked.Key] = episode = new Episode(now);
            episode.LastSeen = now;
            TimeSpan lasted = now - episode.Since;
            bool log = episode.LastLogged is not { } logged || now - logged >= logEvery;
            if (log)
                episode.LastLogged = now;
            bool alarm =
                blocked.Clients > 0
                && lasted >= alarmAfter
                && (episode.LastAlarm is not { } alarmed || now - alarmed >= AlarmRepeat);
            if (alarm)
                episode.LastAlarm = now;
            ulong[] release = [];
            if (
                blocked.Clients > 0
                && retryEvery > TimeSpan.Zero
                && now - episode.LastRetry >= retryEvery
                && blocked.Retry.Length != 0
            )
            {
                episode.LastRetry = now;
                release = blocked.Retry;
            }
            verdicts.Add(new Verdict(blocked.Key, lasted, log, alarm, release));
        }
        foreach (
            ulong gone in _episodes
                .Where(x => now - x.Value.LastSeen > ForgetAfter)
                .Select(x => x.Key)
                .ToArray()
        )
            _episodes.Remove(gone);
        return [.. verdicts];
    }

    internal static ColocationBlockedWatch FromEnvironment() =>
        new(
            () => DateTime.UtcNow,
            TimeSpan.FromSeconds(Seconds("CLUSTER_COLOCATION_BLOCKED_LOG_SECONDS", 60)),
            TimeSpan.FromSeconds(Seconds("CLUSTER_COLOCATION_BLOCKED_ALARM_SECONDS", 300)),
            TimeSpan.FromSeconds(Seconds("CLUSTER_COLOCATION_BLOCKED_RETRY_SECONDS", 60))
        );

    // Not EnvInt: that drops 0, and 0 means off for the retry.
    private static double Seconds(string name, double fallback) =>
        double.TryParse(
            Environment.GetEnvironmentVariable(name),
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out double value
        )
        && value >= 0
            ? value
            : fallback;
}
