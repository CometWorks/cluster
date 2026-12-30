namespace ClusterRegistry;

/// <summary>A unit an online player's scripts, remote control or antenna can use with nobody near. <paramref name="Node"/>
/// is where it is loaded, null while it is offline. <paramref name="Fixed"/>: a player is near or something else holds it
/// where it is, so the plan neither moves nor pauses it. <paramref name="Named"/>: a grid of it has its owner's word in the
/// name (<c>unit.keepWord</c>). <paramref name="Script"/>: it has a programmable block or remote control, not only an
/// antenna. <paramref name="Measured"/>: its node's report has its load. <paramref name="StaysHome"/>: it never leaves
/// its region (<c>unit.stayHome</c>).</summary>
internal sealed record KeepUnit(
    long Unit,
    long Owner,
    string? Node,
    double LoadUs,
    string Region,
    bool Fixed = false,
    bool Named = false,
    bool Script = true,
    bool Measured = true,
    bool StaysHome = false
)
{
    /// <summary>The higher one starts first, pauses last and may take the place of a lower one.</summary>
    internal int Rank =>
        Named ? 2
        : Script ? 1
        : 0;
}

/// <summary>A serving node that takes units. <paramref name="FreeMb"/>: the free memory of its host, null when it doesn't
/// say.</summary>
internal sealed record KeepNode(
    string Name,
    string Host,
    string Region,
    double LoadUs,
    double Sim,
    double? FreeMb = null
);

/// <summary><c>unit.keep*</c> of ClusterConfig, which describes them.</summary>
internal sealed record KeepSettings(
    int PerHost = 9999,
    int PerPlayer = 9999,
    double BudgetUs = 600000,
    double SlowSim = 0.95,
    double SlowShare = 0.5,
    double SteadyShare = 0.1,
    double WindowSeconds = 300,
    double StepSeconds = 10,
    int StepUnits = 2,
    double CooldownSeconds = 600,
    double StartFreeMb = 16384,
    double StopFreeMb = 8192,
    double StartShare = 0.85,
    double SettleSeconds = 60,
    double MoveQuietSeconds = 300
);

/// <summary>What the plan wants of a unit: loaded, on <paramref name="Node"/> when it is offline or has to move there;
/// null leaves it where it is.</summary>
internal readonly record struct KeepOrder(string? Node, string Why);

/// <summary>
/// SE-3262: which units stay loaded, or load, with no player near, and where. All that qualify do, within the limits per
/// player and host, while the nodes keep up:
/// a node takes one only while it stays at <c>StartShare</c> of its load budget with it, was slow for a tenth of the last minutes at
/// most, and its host has memory. Over its budget for <c>SettleSeconds</c>, it moves them to nodes with room. Once it was
/// slow for more than half of those minutes, or the host is short of memory, it pauses some, and then measures again before
/// the next. Only a lack of memory moves or pauses a unit that came to its node within <c>SettleSeconds</c>: building its
/// grids counts as load (SE-3335). Nor does anything else move one that came within <c>MoveQuietSeconds</c>, as each move
/// builds it again (SE-3358); a slow node pauses it. A paused unit
/// stays so for <c>CooldownSeconds</c>, twice as long each time, up to eight times.
/// Units with the owner's word in the name come first, then those with a programmable block or remote control, then those
/// with only an antenna. The first start first and pause last. When no node has room, one takes the place of a lower one,
/// which pauses like any other. One that started within <c>CooldownSeconds</c> keeps its place, so new names don't make
/// units go on and off.
/// A unit without an order follows placement's normal rules, which unload it.
///
/// No clock and no Registry in here: the caller passes the time, the units and the nodes of each pass. What the plan
/// remembers is in memory. After a Gateway restart a loaded unit counts as running, and nothing starts before the nodes
/// were watched for half a window.
/// </summary>
internal sealed class UnitKeeper
{
    /// <summary>How long a started unit's load may be missing from its node's report.</summary>
    private static readonly TimeSpan Unmeasured = TimeSpan.FromSeconds(30);

    /// <summary>What a loaded unit takes of the host's memory, for the starts the host's report doesn't show yet.</summary>
    private const double UnitMb = 10;

    private sealed class Watch
    {
        public readonly Queue<(DateTime At, bool Slow)> Samples = [];
        public bool Stepped;

        /// <summary>Below the wanted speed too often when last measured. The samples start over after a step.</summary>
        public bool Late;

        /// <summary>Since when the node has been over its budget, null while it isn't.</summary>
        public DateTime? OverSince;
    }

    private readonly Dictionary<string, Watch> _watch = [];
    private readonly Dictionary<string, List<DateTime>> _steps = [];
    private readonly Dictionary<long, (DateTime Until, int Times)> _paused = [];
    private readonly Dictionary<long, (DateTime At, string Node)> _started = [];

    /// <summary>Where each loaded unit is and since when.</summary>
    private readonly Dictionary<long, (string Node, DateTime At)> _arrived = [];

    /// <summary>When each unit started, for as long as it can't lose its place.</summary>
    private readonly Dictionary<long, DateTime> _fresh = [];

    /// <summary>SE-3364: whether the node was too slow when it was last measured.</summary>
    internal bool TooSlow(string node) => _watch.TryGetValue(node, out Watch? watch) && watch.Late;

    /// <summary>The units that wait for room, for their cooldown or behind a limit, as of the last plan.</summary>
    internal HashSet<long> Waiting { get; } = [];

    internal Dictionary<long, KeepOrder> Plan(
        DateTime now,
        IEnumerable<KeepUnit> units,
        IReadOnlyCollection<KeepNode> nodes,
        KeepSettings settings,
        Action<string> log
    )
    {
        Waiting.Clear();
        Dictionary<long, KeepOrder> orders = [];
        // A unit with grids of two players comes once for each and counts for the one it ranks best with. What runs
        // comes before what is offline, so nothing changes places for its id.
        KeepUnit[] all =
        [
            .. units
                .GroupBy(unit => unit.Owner)
                .SelectMany(own =>
                    own.OrderByDescending(unit => unit.Rank)
                        .ThenByDescending(Runs)
                        .ThenBy(unit => unit.Unit)
                        .Select((unit, rank) => (Unit: unit, Rank: rank))
                )
                .OrderByDescending(x => x.Unit.Rank)
                .ThenBy(x => x.Rank)
                .ThenBy(x => x.Unit.Unit)
                .DistinctBy(x => x.Unit.Unit)
                .Select(x => x.Unit),
        ];
        var known = all.Select(unit => unit.Unit).ToHashSet();
        // The count of its pauses outlives a unit that stops qualifying for a while: its script may switch the antenna.
        foreach (
            long gone in _paused
                .Where(x =>
                    !known.Contains(x.Key)
                    && now > x.Value.Until.AddSeconds(settings.CooldownSeconds)
                )
                .Select(x => x.Key)
                .ToArray()
        )
            _paused.Remove(gone);
        foreach (
            long done in _started
                .Where(x => now - x.Value.At > Unmeasured)
                .Select(x => x.Key)
                .ToArray()
        )
            _started.Remove(done);
        foreach (
            long settled in _fresh
                .Where(x => (now - x.Value).TotalSeconds >= settings.CooldownSeconds)
                .Select(x => x.Key)
                .ToArray()
        )
            _fresh.Remove(settled);
        foreach (long gone in _arrived.Keys.Where(unit => !known.Contains(unit)).ToArray())
            _arrived.Remove(gone);
        foreach (KeepUnit unit in all)
            if (unit.Node == null)
                _arrived.Remove(unit.Unit);
            else if (!_arrived.TryGetValue(unit.Unit, out var here) || here.Node != unit.Node)
                _arrived[unit.Unit] = (unit.Node, now);
        if (settings.PerHost <= 0 || settings.PerPlayer <= 0)
            return orders;

        var byName = nodes.ToDictionary(node => node.Name);
        // What a node carries once this pass's and the last ones' orders are done.
        var load = nodes.ToDictionary(node => node.Name, node => node.LoadUs);
        // The loads that aren't in the reports yet: they count for the next start, not as an overload.
        var pending = nodes.ToDictionary(node => node.Name, _ => 0.0);
        var free = nodes
            .Where(node => node.FreeMb != null)
            .GroupBy(node => node.Host)
            .ToDictionary(host => host.Key, host => host.Min(node => node.FreeMb!.Value));
        foreach (KeepUnit unit in all)
        {
            if (_started.TryGetValue(unit.Unit, out var start) && byName.ContainsKey(start.Node))
            {
                if (unit.Node != start.Node || !unit.Measured)
                    pending[start.Node] += unit.LoadUs;
                AddMemory(start.Node, -UnitMb);
            }
            if (unit.Node is { } at && load.ContainsKey(at) && !unit.Fixed && Paused(unit))
                load[at] -= unit.LoadUs;
        }
        foreach (string gone in _watch.Keys.Where(node => !byName.ContainsKey(node)).ToArray())
            _watch.Remove(gone);
        foreach (KeepNode node in nodes)
        {
            if (!_watch.TryGetValue(node.Name, out Watch? watch))
                _watch[node.Name] = watch = new Watch();
            watch.Samples.Enqueue((now, node.Sim < settings.SlowSim));
            while ((now - watch.Samples.Peek().At).TotalSeconds > settings.WindowSeconds)
                watch.Samples.Dequeue();
            watch.OverSince = load[node.Name] > settings.BudgetUs ? watch.OverSince ?? now : null;
        }

        Dictionary<string, int> hosts = [];
        Dictionary<long, int> players = [];
        List<KeepUnit> running = [];
        // The loaded ones: within the limits they stay.
        foreach (KeepUnit unit in all.Where(unit => unit.Node != null))
        {
            string at = unit.Node!;
            if (Paused(unit))
            {
                // A player came near, or it hasn't unloaded yet.
                if (
                    now < _paused[unit.Unit].Until
                    || !byName.TryGetValue(at, out KeepNode? home)
                    || !Allowed(unit, home.Host)
                    || !Room(unit, home)
                )
                {
                    Waiting.Add(unit.Unit);
                    continue;
                }
                Step(at);
                load[at] += unit.LoadUs;
                Resumed(unit);
            }
            // Its node retires or is cut off: placement's rules for that decide, and it stays loaded.
            string host = byName.TryGetValue(at, out KeepNode? node) ? node.Host : "";
            if (!Allowed(unit, host))
            {
                Waiting.Add(unit.Unit);
                continue;
            }
            Count(unit, host);
            orders[unit.Unit] = new KeepOrder(null, "its owner can use it");
            if (node != null && !unit.Fixed)
                running.Add(unit);
        }

        foreach (KeepNode node in nodes)
        {
            (double slow, double seconds) = Slow(node.Name);
            bool measured = seconds >= settings.WindowSeconds / (_watch[node.Name].Stepped ? 5 : 2);
            bool late = measured && slow > settings.SlowShare;
            if (measured)
                _watch[node.Name].Late = late;
            KeepUnit[] here = [.. running.Where(unit => unit.Node == node.Name).Reverse()];
            if (here.Length == 0)
                continue;
            bool over =
                _watch[node.Name].OverSince is { } since
                && (now - since).TotalSeconds >= settings.SettleSeconds;
            bool full = free.TryGetValue(node.Host, out double mb) && mb < settings.StopFreeMb;
            string why =
                late
                    ? $"{node.Name} was below simulation speed {settings.SlowSim} for {slow:P0} of the last {seconds:F0} s"
                : full ? $"{node.Host} has {mb:F0} MB of free memory"
                : $"{node.Name} is over its load budget ({load[node.Name]:F0} of {settings.BudgetUs:F0} us/s)";
            int stepped = 0;
            foreach (KeepUnit unit in here)
            {
                if (
                    !(late || full || over && load[node.Name] > settings.BudgetUs)
                    || !Due(node.Name)
                )
                    break;
                // The higher ones wait with it, so the last one still goes first.
                double stayed = (now - _arrived[unit.Unit].At).TotalSeconds;
                if (!full && stayed < settings.SettleSeconds)
                    break;
                // Memory is short on the whole host, so only another one helps.
                if (
                    (full || stayed >= settings.MoveQuietSeconds)
                    && Best(
                        unit,
                        other =>
                            other.Host == node.Host
                                ? !full
                                : hosts.GetValueOrDefault(other.Host) < settings.PerHost
                    )
                        is { } to
                )
                {
                    load[node.Name] -= unit.LoadUs;
                    Start(unit, to, $"its owner can use it; {why}");
                    Step(node.Name);
                }
                else if (late || full)
                    Pause(unit, why);
                else
                    break;
                stepped++;
            }
            if (late && stepped > 0)
            {
                // What it does without them, and not the slow minutes before, decides about the next ones.
                _watch[node.Name].Samples.Clear();
                _watch[node.Name].Stepped = true;
            }
        }

        // The offline ones.
        int? roomFor = null;
        foreach (KeepUnit unit in all.Where(unit => unit.Node == null))
        {
            if (
                Cooling(unit)
                || !Allowed(unit, null)
                // The room just made is not for a lower one.
                || unit.Rank < roomFor
            )
            {
                Waiting.Add(unit.Unit);
                // At the player's limit it takes the place of another one of the same player.
                if (
                    unit.Rank > 0
                    && roomFor == null
                    && !Cooling(unit)
                    && MakeRoom(unit, unit.Owner)
                )
                    roomFor = unit.Rank;
                continue;
            }
            if (Best(unit, node => Allowed(unit, node.Host)) is { } to)
            {
                Start(unit, to, "its owner can use it");
                Count(unit, byName[to].Host);
                continue;
            }
            Waiting.Add(unit.Unit);
            if (
                unit.Rank > 0
                && roomFor == null
                && !nodes.Any(node => Allowed(unit, node.Host) && Fits(unit, node))
                && MakeRoom(unit, null)
            )
                roomFor = unit.Rank;
        }
        return orders;

        bool Paused(KeepUnit unit) =>
            _paused.TryGetValue(unit.Unit, out var pause) && pause.Until != default;
        bool Cooling(KeepUnit unit) => Paused(unit) && now < _paused[unit.Unit].Until;
        bool Runs(KeepUnit unit) => unit.Node != null && !Paused(unit);
        (double Share, double Seconds) Slow(string node)
        {
            Queue<(DateTime At, bool Slow)> samples = _watch[node].Samples;
            return samples.Count == 0
                ? (0, 0)
                : (
                    samples.Count(x => x.Slow) / (double)samples.Count,
                    (now - samples.Peek().At).TotalSeconds
                );
        }
        bool Due(string node) =>
            !_steps.TryGetValue(node, out List<DateTime>? steps)
            || steps.Count(at => (now - at).TotalSeconds < settings.StepSeconds)
                < settings.StepUnits;
        void Step(string node)
        {
            if (!_steps.TryGetValue(node, out List<DateTime>? steps))
                _steps[node] = steps = [];
            steps.RemoveAll(at => (now - at).TotalSeconds >= settings.StepSeconds);
            steps.Add(now);
        }
        void AddMemory(string node, double mb)
        {
            if (free.ContainsKey(byName[node].Host))
                free[byName[node].Host] += mb;
        }
        bool Allowed(KeepUnit unit, string? host) =>
            players.GetValueOrDefault(unit.Owner) < settings.PerPlayer
            && (host == null || hosts.GetValueOrDefault(host) < settings.PerHost);
        void Count(KeepUnit unit, string host)
        {
            hosts[host] = hosts.GetValueOrDefault(host) + 1;
            players[unit.Owner] = players.GetValueOrDefault(unit.Owner) + 1;
        }
        bool Steady(KeepNode node)
        {
            (double slow, double seconds) = Slow(node.Name);
            return seconds >= settings.WindowSeconds / 2
                && slow <= settings.SteadyShare
                && !(free.TryGetValue(node.Host, out double mb) && mb < settings.StartFreeMb);
        }
        bool Room(KeepUnit unit, KeepNode node) => Due(node.Name) && Fits(unit, node);
        bool Fits(KeepUnit unit, KeepNode node) =>
            Steady(node)
            && !(unit.StaysHome && node.Region != unit.Region)
            && load[node.Name] + pending[node.Name] + unit.LoadUs
                <= settings.StartShare * settings.BudgetUs;
        string? Best(KeepUnit unit, Func<KeepNode, bool> allowed) =>
            nodes
                .Where(node => node.Name != unit.Node && allowed(node) && Room(unit, node))
                .OrderBy(node => node.Region == unit.Region ? 0 : 1)
                .ThenBy(node => load[node.Name] + pending[node.Name])
                .ThenBy(node => node.Name, StringComparer.Ordinal)
                .FirstOrDefault()
                ?.Name;
        void Start(KeepUnit unit, string to, string why)
        {
            pending[to] += unit.LoadUs;
            AddMemory(to, -UnitMb);
            _started[unit.Unit] = (now, to);
            if (unit.Node == null)
                _fresh[unit.Unit] = now;
            Step(to);
            Resumed(unit);
            orders[unit.Unit] = new KeepOrder(to, why);
        }
        // The number of its pauses stays, for a longer wait after the next one.
        void Resumed(KeepUnit unit)
        {
            if (_paused.TryGetValue(unit.Unit, out var pause))
                _paused[unit.Unit] = (default, pause.Times);
        }
        void Pause(KeepUnit unit, string why)
        {
            int times = _paused.TryGetValue(unit.Unit, out var before) ? before.Times + 1 : 1;
            double wait = settings.CooldownSeconds * Math.Min(8, Math.Pow(2, times - 1));
            _paused[unit.Unit] = (now.AddSeconds(wait), times);
            Waiting.Add(unit.Unit);
            orders.Remove(unit.Unit);
            load[unit.Node!] -= unit.LoadUs;
            Step(unit.Node!);
            log($"unit {unit.Unit} of {unit.Owner} is paused for {wait:F0} s or more: {why}");
        }
        // A lower unit pauses, the lowest first, on the node that then has room soonest, if it ever can.
        bool MakeRoom(KeepUnit unit, long? owner)
        {
            foreach (
                KeepNode node in nodes
                    // Once the loads of the last starts are known.
                    .Where(node =>
                        Steady(node)
                        && Due(node.Name)
                        && pending[node.Name] == 0
                        && !(unit.StaysHome && node.Region != unit.Region)
                    )
                    .OrderBy(node => node.Region == unit.Region ? 0 : 1)
                    .ThenBy(node => load[node.Name])
            )
            {
                KeepUnit[] others =
                [
                    .. running.Where(x =>
                        x.Node == node.Name
                        && x.Rank < unit.Rank
                        && !_fresh.ContainsKey(x.Unit)
                        && (owner == null || x.Owner == owner)
                        && orders.TryGetValue(x.Unit, out KeepOrder order)
                        && order.Node == null
                    ),
                ];
                if (
                    others.Length == 0
                    || load[node.Name] - others.Sum(x => x.LoadUs) + unit.LoadUs
                        > settings.StartShare * settings.BudgetUs
                )
                    continue;
                Pause(
                    others[^1],
                    $"unit {unit.Unit} "
                        + (
                            unit.Named
                                ? "has its owner's word in the name"
                                : "has a programmable block or remote control"
                        )
                );
                return true;
            }
            return false;
        }
    }
}
