using System.Net;

namespace ClusterRegistry;

/// <summary>
/// T-0312 online node scaling, registry half: the desired number of unit-hosting (regular, non-spare)
/// nodes, persisted so a registry restart keeps it, and the set of nodes being retired by a scale-in.
///
/// The registry does not start or stop processes. A launcher (Cli/cluster.py <c>Cluster.scale_step</c>, run by
/// <c>cluster scale</c> or the harness rotator) starts nodes while fewer regulars serve than the target and
/// stops the nodes this file reports retired. Scale-in is the registry's job: <see cref="DirectGateway"/> picks
/// the nodes to retire, drains their units to the drain receivers (Docs/GhostGrids.md "Drains"), closes each once it
/// owns no unit, and records it retired once it is Empty (or Dead). See Docs/Gateway/NodeScaling.md.
/// </summary>
internal sealed class ScaleState
{
    /// <summary>Desired regular node count; null = never set (the node set is whatever the launcher started).</summary>
    public int? Target { get; set; }
    public long Revision { get; set; }
    public DateTimeOffset? RequestedAt { get; set; }

    /// <summary>Scale-in past the capacity check was requested explicitly.</summary>
    public bool Force { get; set; }

    /// <summary>Nodes draining for a scale-in: no new content, their units leave, then close.</summary>
    public List<string> Retiring { get; set; } = [];

    /// <summary>Nodes a scale-in finished with (Empty or Dead): the launcher stops and forgets them.</summary>
    public List<string> Retired { get; set; } = [];

    /// <summary>T-0312 only (unused since T-0320: node control names the nodes to stop).</summary>
    public List<string> PreferRetire { get; set; } = [];

    /// <summary>When the node count last reached the target, for the "settling" phase.</summary>
    public DateTimeOffset? ReachedAt { get; set; }
}

internal sealed record ScaleStatus(
    int? Target,
    long Revision,
    DateTimeOffset? RequestedAt,
    bool Force,
    string Phase,
    string[] Serving,
    string[] Starting,
    string[] Retiring,
    string[] Retired,
    string[] Spares,
    string? Blocked,
    DateTimeOffset? ReachedAt
);

internal sealed partial class GatewayRegistry
{
    /// <summary>Most nodes a target may ask for; ports and slots are per node, so this is a sanity bound.</summary>
    internal const int MaxScaleTarget = 64;

    /// <summary>
    /// Sets the desired regular node count. A raised target first takes back retiring nodes that have not
    /// closed yet (newest request wins, no drain is finished for nothing); a lowered one is carried out by
    /// the automatic loop. Returns the new revision.
    /// </summary>
    public long SetScaleTarget(int target, bool force, IReadOnlyCollection<string>? retire = null)
    {
        if (target < 1 || target > MaxScaleTarget)
            throw new ArgumentException($"Scale target must be 1..{MaxScaleTarget}, got {target}");
        lock (_lock)
        {
            ScaleState scale = _state.Scale;
            int serving = ServingRegulars().Count(node => !scale.Retiring.Contains(node));
            // Supersede: keep as many retiring nodes as the new target still needs removed, cancel the rest,
            // newest first (the least-drained). A Closed node has handed its content away already; keep it.
            int excess = serving + scale.Retiring.Count - target;
            foreach (string node in scale.Retiring.ToArray().Reverse())
            {
                if (excess >= scale.Retiring.Count)
                    break;
                if (
                    _state.Nodes.TryGetValue(node, out NodeRegistration? row)
                    && row.State != NodeState.Active
                )
                    continue;
                scale.Retiring.Remove(node);
                Console.WriteLine(
                    $"Scale: node {node} is no longer retiring (target raised to {target})"
                );
            }
            scale.Target = target;
            scale.Force = force;
            scale.PreferRetire = [.. retire ?? []];
            scale.Revision++;
            scale.RequestedAt = _clock();
            scale.ReachedAt = null;
            Emit(
                "scale.target",
                null,
                new Dictionary<string, string>
                {
                    ["target"] = target.ToString(),
                    ["force"] = force.ToString(),
                }
            );
            Console.WriteLine(
                $"Scale: target {target} regular node(s) (revision {scale.Revision}{(force ? ", forced" : "")}); serving {serving}, retiring {scale.Retiring.Count}"
            );
            Persist();
            return scale.Revision;
        }
    }

    /// <summary>Regular, Active, serving, non-spare nodes. Caller holds _lock.</summary>
    private IEnumerable<string> ServingRegulars() =>
        _state
            .Nodes.Values.Where(x =>
                x.Role == NodeRole.Regular
                && x.State == NodeState.Active
                && x.Serving
                && !x.Spare
                && !_state.SpareNodes.Contains(x.Node)
            )
            .Select(x => x.Node);

    public bool IsRetiring(string node)
    {
        lock (_lock)
            return _state.Scale.Retiring.Contains(node);
    }

    public string[] RetiringNodes()
    {
        lock (_lock)
            return [.. _state.Scale.Retiring];
    }

    public int? ScaleTarget
    {
        get
        {
            lock (_lock)
                return _state.Scale.Target;
        }
    }

    public bool ScaleForced
    {
        get
        {
            lock (_lock)
                return _state.Scale.Force;
        }
    }

    public string[] PreferRetire()
    {
        lock (_lock)
            return [.. _state.Scale.PreferRetire];
    }

    /// <summary>Marks nodes retiring (scale-in). Only serving regulars qualify.</summary>
    public void BeginRetiring(IEnumerable<string> nodes, string why)
    {
        lock (_lock)
        {
            HashSet<string> serving = [.. ServingRegulars()];
            bool changed = false;
            foreach (string node in nodes)
            {
                if (!serving.Contains(node) || _state.Scale.Retiring.Contains(node))
                    continue;
                _state.Scale.Retiring.Add(node);
                _state.Scale.Retired.Remove(node);
                changed = true;
                Emit("scale.retiring", node, new Dictionary<string, string> { ["why"] = why });
                Console.WriteLine($"Scale: retiring node {node}: {why}");
            }
            if (changed)
                Persist();
        }
    }

    /// <summary>
    /// Moves retiring nodes that finished (Empty, Dead, or gone from the registry) to Retired, and returns
    /// the retiring nodes that own nothing any more but are still Active, for the caller to close.
    /// </summary>
    public string[] SettleRetiring(IReadOnlySet<string> owningSomething)
    {
        lock (_lock)
        {
            List<string> toClose = [];
            bool changed = false;
            foreach (string node in _state.Scale.Retiring.ToArray())
            {
                NodeRegistration? row = _state.Nodes.GetValueOrDefault(node);
                if (row == null || row.State is NodeState.Empty or NodeState.Dead)
                {
                    _state.Scale.Retiring.Remove(node);
                    if (!_state.Scale.Retired.Contains(node))
                        _state.Scale.Retired.Add(node);
                    changed = true;
                    Emit(
                        "scale.retired",
                        node,
                        new Dictionary<string, string>
                        {
                            ["state"] = row?.State.ToString() ?? "gone",
                        }
                    );
                    Console.WriteLine(
                        $"Scale: node {node} retired ({row?.State.ToString() ?? "gone"}); the launcher stops it"
                    );
                }
                // The node's REPORT decides.
                else if (row.State == NodeState.Active && !owningSomething.Contains(node))
                    toClose.Add(node);
            }
            if (changed)
                Persist();
            return [.. toClose];
        }
    }

    /// <summary>A retired node that registers again is a legitimate launch (for example a cold start with an
    /// older node set): it is no longer retired. Caller holds _lock.</summary>
    private void ForgetRetiredOnRegistration(string node)
    {
        if (_state.Scale.Retired.Remove(node))
            Console.WriteLine(
                $"Scale: retired node {node} registered again; it counts as a regular node"
            );
        _state.Scale.Retiring.Remove(node);
    }

    public ScaleStatus Scale()
    {
        lock (_lock)
        {
            ScaleState scale = _state.Scale;
            DateTimeOffset now = _clock();
            string[] serving =
            [
                .. ServingRegulars()
                    .Where(node => !scale.Retiring.Contains(node))
                    .Order(StringComparer.Ordinal),
            ];
            string[] starting =
            [
                .. _state
                    .Nodes.Values.Where(x =>
                        x.Role == NodeRole.Regular
                        && x.State == NodeState.Active
                        && !x.Serving
                        && !x.Spare
                        && !_state.SpareNodes.Contains(x.Node)
                        && !scale.Retiring.Contains(x.Node)
                        && x.LeaseExpires > now
                    )
                    .Select(x => x.Node)
                    .Order(StringComparer.Ordinal),
            ];
            string[] spares = [.. _state.SpareNodes.Order(StringComparer.Ordinal)];
            string? blocked = null;
            string phase;
            if (scale.Target is not int target)
                phase = "unset";
            else if (serving.Length < target)
                phase = "scaling-out";
            else if (serving.Length > target || scale.Retiring.Count != 0)
                phase = "scaling-in";
            else
            {
                if (scale.ReachedAt == null)
                {
                    scale.ReachedAt = now;
                    Persist();
                }
                phase = now - scale.ReachedAt >= TimeSpan.FromSeconds(60) ? "settled" : "settling";
            }
            return new ScaleStatus(
                scale.Target,
                scale.Revision,
                scale.RequestedAt,
                scale.Force,
                phase,
                serving,
                starting,
                [.. scale.Retiring],
                [.. scale.Retired],
                spares,
                blocked,
                scale.ReachedAt
            );
        }
    }
}

internal sealed partial class DirectGateway
{
    /// <summary>A decrease warns (T-0312 refused; T-0320 obeys) when the remaining nodes would each carry more than this
    /// share of one game thread (sim-us/s over 1e6), measured from the nodes' load reports.</summary>
    private static readonly double ScaleInMaxThreadShare = EnvDouble(
        "CLUSTER_SCALE_IN_MAX_THREAD_SHARE",
        0.7
    );
    private string? _scaleInWarning;

    /// <summary>T-0320: the projected simulation work per remaining serving node when it exceeds the thread-share limit,
    /// else null. Only ever a warning: a decrease is obeyed regardless.</summary>
    internal static string? CapacityWarning(double work, int remaining, bool measured, double limit)
    {
        if (remaining <= 0)
            return "no serving node would remain to carry the units";
        if (!measured)
            return null;
        double perNode = work / remaining;
        return perNode > limit * 1_000_000
            ? $"projected load {perNode / 1e6:F2} game threads of simulation work on each of the {remaining} remaining serving node(s) (limit {limit:F2}); obeyed anyway"
            : null;
    }

    /// <summary>The capacity warning for a serving total, from the unit loop's last complete report pass (null before
    /// the first): the units' measured load (SE-2943).</summary>
    private string? CapacityWarningFor(int servingTotal)
    {
        if (NodeReports(TimeSpan.MaxValue) is not { Length: > 0 } reports)
            return null;
        return CapacityWarning(
            reports.Sum(x => x.Report.UnitsLoadUs),
            servingTotal,
            reports.All(x => x.Report.SimLoadSupported),
            ScaleInMaxThreadShare
        );
    }

    private static double EnvDouble(string name, double fallback) =>
        double.TryParse(
            Environment.GetEnvironmentVariable(name),
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out double value
        )
            ? value
            : fallback;

    /// <summary>SE-2913: how long a retiring node waits for its units before it closes anyway.</summary>
    private static readonly TimeSpan UnitDrainPatience = TimeSpan.FromMinutes(5);

    private readonly Dictionary<string, DateTime> _retiringUnitsSince = [];

    /// <summary>
    /// Starts the switch of the world-ready clients on retiring <paramref name="node"/>, or only of its dead players, to
    /// the receiver its units and bodies go to (SE-2943). A client with a living body there stays with it
    /// (<see cref="StaysWithBody"/>). The task ends with the switches.
    /// </summary>
    private Task SwitchToReceiver(
        GatewayRegistry registry,
        string node,
        (ServedNode Node, PartitionReport Report)[] reports,
        ISet<string> retiring,
        bool deadOnly
    )
    {
        NodeRegistration[] nodes = registry.Nodes().ToArray();
        if (
            nodes.FirstOrDefault(x => x.Node == node) is not { Endpoint: not null } row
            || DrainReceiver(registry, node, reports.Select(x => x.Node.Node).ToHashSet(), retiring)
                is not { } receiver
            || nodes.FirstOrDefault(x => x.Node == receiver) is not { Endpoint: not null } target
        )
            return Task.CompletedTask;
        IPEndPoint backend = BackendOf(row);
        return SwitchClientsOff(
            row,
            [
                .. _clients.Values.Where(x =>
                    x.WorldReady
                    && x.BackendEndpoint.Equals(backend)
                    && (
                        !deadOnly
                        || DateTimeOffset.UtcNow - x.WorldReadyAt >= PostReadySettle
                            && registry.CharacterUnitOf(x.ClientId) is { Dead: true }
                    )
                ),
            ],
            target.Node,
            BackendOf(target)
        );
    }

    /// <summary>
    /// T-0312 scale-in, once per unit pass: a retiring node closes once no client is loading on it and it simulates no
    /// unit and holds no body alone, or after <see cref="UnitDrainPatience"/>. Which nodes retire is node control's
    /// decision (NodeControl.cs). Returns the retiring set.
    /// </summary>
    private HashSet<string> ScaleInPass((ServedNode Node, PartitionReport Report)[] reports)
    {
        GatewayRegistry registry = _registry!;
        HashSet<string> retiring = [.. registry.RetiringNodes()];
        HashSet<string> owning = [];
        // SE-1448: a client still loading the world on a retiring node is in nothing its report lists (a first
        // join has no body until it spawns), so the node read as owning nothing, was closed and killed under the load:
        // octahedron-test 2026-11-13 20:34Z, AetherAdept on local-node-3. The node waits until the client is world-ready
        // and past the post-ready settle (T-0238), the same rule the drains apply to a client-bearing move.
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (
            (string node, ulong[] clients) in LoadingClientsByNode(
                _clients.Values.Select(x =>
                    (
                        x.ClientId,
                        x.WorldReady && now - x.WorldReadyAt >= PostReadySettle,
                        x.BackendEndpoint
                    )
                ),
                RetiringBackends(registry, retiring)
            )
        )
        {
            owning.Add(node);
            if (
                PassLogDue(
                    _passFailureLogged,
                    "loading|" + node + "|" + string.Join(",", clients),
                    DateTime.UtcNow
                )
            )
                Console.WriteLine(
                    $"Scale: retiring node {node} owns nothing but client(s) {string.Join(", ", clients)} are still loading the world on it; it closes once they are world-ready and settled"
                );
        }
        // SE-2913: a retiring node that still simulates units waits for them to move or unload (placement unloads its
        // idle ones and grants none to it), up to UnitDrainPatience. Closed earlier, the units froze until their lease
        // ran out: octahedron-ghosts 2026-12-19 22:56Z, local-node-0 closed with units it still owned.
        // SE-2943: and for the bodies alone on it, which DrainBodiesAlone sends to the node's receiver, and the moves of
        // bodies off it under way (a flip's follow, a send).
        // SE-2943: also for every body on it and every session whose body lives (RetiringNodeHolds).
        DrainBodiesAlone(registry, reports, retiring);
        // The wait is per retirement. A node that closed because its patience ran out comes back under the same name, and
        // with the old start its next rotation would close it at once, with its players and units.
        foreach (string node in _retiringUnitsSince.Keys.Except(retiring).ToArray())
            _retiringUnitsSince.Remove(node);
        foreach (string node in retiring)
        {
            string? holds = RetiringNodeHolds(registry, node);
            if (holds == null)
            {
                _retiringUnitsSince.Remove(node);
                continue;
            }
            // SE-2947: a dead player leaves at once, not when the node closes: a respawn summons its station to the
            // player's node, and a retiring one gets none, so the player was stuck for the whole drain.
            _ = SwitchToReceiver(registry, node, reports, retiring, deadOnly: true);
            DateTime since = _retiringUnitsSince.TryGetValue(node, out DateTime first)
                ? first
                : _retiringUnitsSince[node] = DateTime.UtcNow;
            if (DateTime.UtcNow - since > UnitDrainPatience)
                continue;
            owning.Add(node);
            if (PassLogDue(_passFailureLogged, "units|" + node, DateTime.UtcNow))
                Console.WriteLine(
                    $"Scale: retiring node {node} owns nothing but still holds {holds}; it closes once they moved or unloaded"
                );
        }
        foreach (string node in registry.SettleRetiring(owning))
        {
            try
            {
                NodeRegistration row = registry.Nodes().First(x => x.Node == node);
                // SE-1448: a world-ready client still on the node switches to the node's receiver instead of letting the
                // kill disconnect it.
                if (
                    !SwitchToReceiver(
                        registry,
                        node,
                        reports,
                        retiring,
                        deadOnly: false
                    ).IsCompleted
                )
                    // The next pass closes it.
                    continue;
                registry.CloseNode(node, row.Epoch, TimeSpan.FromSeconds(60));
                Console.WriteLine($"Scale: retiring node {node} owns nothing; closed");
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine(
                    $"Scale: closing retiring node {node} failed: {exception.Message}"
                );
            }
        }
        retiring = [.. registry.RetiringNodes()];
        // T-0320: WHICH nodes retire is node control's decision (NodeControl.cs: the oldest serving node of the host
        // over its target, or the node named by remove/recycle), made when the target changes. This pass only drains.
        // Capacity is a WARNING, never a refusal (spec: "obeyed with a warning showing the projected load"): the
        // MEASURED simulation work (sim-us/s of game thread) spread over the nodes that stay. Not passLoad: the
        // effective load adds the time a slow node is missing (EffectiveNodeLoad), which reads as several threads on
        // a node still loading.
        string? warning =
            retiring.Count == 0
                ? null
                : CapacityWarning(
                    reports.Sum(x => x.Report.UnitsLoadUs),
                    reports.Count(x => !retiring.Contains(x.Node.Node)),
                    reports.All(x => x.Report.SimLoadSupported),
                    ScaleInMaxThreadShare
                );
        if (warning != _scaleInWarning && warning != null)
            Console.WriteLine("Scale: " + warning);
        _scaleInWarning = warning;
        return retiring;
    }

    private static IPEndPoint BackendOf(NodeRegistration row) =>
        EndpointParser.Parse(row.Endpoint, DirectTransportConstants.DefaultPort);

    private static IEnumerable<(string Node, IPEndPoint Backend)> RetiringBackends(
        GatewayRegistry registry,
        IReadOnlySet<string> retiring
    ) =>
        registry
            .Nodes()
            .Where(x =>
                retiring.Contains(x.Node) && x.State == NodeState.Active && x.Endpoint != null
            )
            .Select(x => (x.Node, BackendOf(x)));

    /// <summary>SE-1448: the nodes among <paramref name="nodes"/> a session is bound to that has not settled (not world-ready,
    /// or ready under the post-ready settle), with those clients in id order.</summary>
    internal static Dictionary<string, ulong[]> LoadingClientsByNode(
        IEnumerable<(ulong Client, bool Settled, IPEndPoint Backend)> sessions,
        IEnumerable<(string Node, IPEndPoint Backend)> nodes
    )
    {
        (ulong Client, bool Settled, IPEndPoint Backend)[] loading =
        [
            .. sessions.Where(x => !x.Settled),
        ];
        Dictionary<string, ulong[]> result = new(StringComparer.Ordinal);
        foreach ((string node, IPEndPoint backend) in nodes)
            if (
                loading
                    .Where(x => x.Backend.Equals(backend))
                    .Select(x => x.Client)
                    .Order()
                    .ToArray() is
                { Length: > 0 } clients
            )
                result[node] = clients;
        return result;
    }
}

internal sealed partial class DirectGateway
{
    /// <summary>GET/POST /registry/scale body: the registry's scale status.</summary>
    private object ScaleView()
    {
        ScaleStatus status = _registry!.Scale();
        return new
        {
            target = status.Target,
            revision = status.Revision,
            requestedAt = status.RequestedAt,
            force = status.Force,
            phase = status.Phase,
            serving = status.Serving,
            starting = status.Starting,
            retiring = status.Retiring,
            retired = status.Retired,
            spares = status.Spares,
            blocked = status.Blocked,
            warning = _scaleInWarning,
            hosts = _registry
                .NodeControlView(null, null, "", 0)
                .Hosts.Select(h => new
                {
                    host = h.Host,
                    serving = h.Serving.Target,
                    spares = h.Spares.Target,
                    servingActual = h.Serving.Actual,
                    sparesActual = h.Spares.Actual,
                })
                .ToArray(),
            reachedAt = status.ReachedAt,
        };
    }
}
