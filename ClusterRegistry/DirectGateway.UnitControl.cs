using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace ClusterRegistry;

/// <summary>
/// SE-2943: the Gateway's control plane on units (Docs/GhostGrids.md "Units only"). The Registry's durability flush runs
/// on a thread of its own (RegistryFlushLoop), and this loop once a second:
///
/// - the nodes' reports (their unit loads), the sessions that are away from their body (ReconnectSessionsAwayFromCharacter);
/// - scale-in and rotation (<see cref="ScaleInPass"/>): a retiring node's units go to its receiver (the hot spare of a
///   rotation, else the least busy node of its region) by placement's grants, its bodies alone by a send
///   (<see cref="DrainBodiesAlone"/>), and it closes once it simulates neither;
/// - placement (<see cref="PlaceUnits"/>), which no longer waits for the end of a balancer pass;
/// - the region tier on units (DirectGateway.UnitRegions.cs) and the cross-region notice, unless a link-loss window, a
///   partial pass, a rotation or a drain pauses it.
/// </summary>
internal sealed partial class DirectGateway
{
    private Thread? _unitControlThread;
    private string? _unitPauseText;

    private void StartUnitControl()
    {
        if (_registry == null)
            return;
        _unitControlThread = new Thread(UnitControlLoop)
        {
            Name = "Gateway-Unit-Control",
            IsBackground = true,
        };
        _unitControlThread.Start();
    }

    private void UnitControlLoop()
    {
        while (_running)
        {
            try
            {
                UnitControlPass(DateTime.UtcNow);
            }
            catch (Exception e)
            {
                if (PassLogDue(_passFailureLogged, "units|" + e.Message, DateTime.UtcNow))
                    Console.Error.WriteLine(
                        "Unit control pass failed: " + e.Message + " " + DescribeFailure(e)
                    );
            }
            Thread.Sleep(1000);
        }
    }

    /// <summary>One pass of the unit loop.</summary>
    private void UnitControlPass(DateTime now)
    {
        GatewayRegistry registry = _registry!;
        ServedNode[] served = ServedNodes();
        List<(ServedNode Node, string Error)> silent = [];
        (ServedNode Node, PartitionReport Report)[] reports = CollectReports(
            served,
            node => GetPartitions(node.Control),
            silent
        );
        string? missing = MissingReportPause([.. silent.Select(x => x.Node.Node)]);
        StoreNodeReports(reports, missing == null, now);
        _regionSnapshot = UnitRegionSnapshot(
            registry.CharacterUnits(),
            registry.UnitOwner,
            client =>
                _clients.TryGetValue(client, out ClientSession? session)
                && session.DisconnectReason == null
                    ? session.IngressRegion
                    : null,
            RegionOfNode,
            client => IgnoredForRegion(client, _costModel),
            now
        );
        ReconnectSessionsAwayFromCharacter(served);
        if (registry.MaintenanceId != null)
            return;
        // A spare that began to serve meanwhile is in no report yet: its retiring node's units would go elsewhere.
        if (
            !ServedNodes()
                .Select(x => (x.Node, x.Epoch))
                .SequenceEqual(served.Select(x => (x.Node, x.Epoch)))
        )
        {
            Console.WriteLine(
                "Unit control: the serving nodes changed while they reported, the next pass decides"
            );
            return;
        }
        // Not on a partial pass: SettleRetiring reads a node without a report as owning nothing and closes it.
        HashSet<string> retiring =
            missing == null && !_automaticSuspended
                ? ScaleInPass(reports)
                : [.. registry.RetiringNodes()];
        _unheardNodes = [.. silent.Select(x => x.Node)];
        PlaceUnits(reports);
        // After placement, which has loaded what players came near to.
        if (missing == null && !_automaticSuspended)
            OfflineNpcPass(now);
        CostModel model = _costModel;
        string? rotation = RotationCause();
        string? pause =
            registry.LinkLossPause()
            ?? missing
            ?? (rotation != null ? $"{RotationPause} ({rotation})" : null)
            ?? (retiring.Count != 0 ? "scale-in drain in flight" : null)
            ?? (registry.LeaseHoldActive() ? "network window: remote node leases held" : null)
            ?? (_automaticSuspended ? "automatic moves suspended" : null);
        if (pause != _unitPauseText)
        {
            Console.WriteLine(
                pause == null ? "Unit region tier resumed"
                : pause == missing
                    // The node load report (GET /cluster/partitions): the transport error says why a node is silent.
                    ? "Unit region tier paused: "
                        + pause
                        + " ("
                        + string.Join("; ", silent.Select(x => x.Node.Node + ": " + x.Error))
                        + ")"
                : "Unit region tier paused: " + pause
            );
            _unitPauseText = pause;
        }
        UnitRegionNoticePass(model, now);
        if (pause == null)
            UnitRegionPass(reports, model, now);
    }

    /// <summary>SE-2946: the newest complete pass of the unit loop's node reports (GET /cluster/partitions: load, sim
    /// speed, the units' measured cost), for the managed roll's sim speed gate and the scale-in capacity warning. Null
    /// before the first complete pass.</summary>
    private sealed record NodeReportPass(
        DateTime At,
        (string Node, PartitionReport Report)[] Reports
    );

    private volatile NodeReportPass? _lastNodeReports;
    private readonly Dictionary<string, List<(DateTime At, double Ratio)>> _unitLowRatioRuns = [];

    /// <summary>A sim ratio dip counts once it has lasted this long, as the partition balancer's deployed
    /// SimRatioSustainSeconds did (SE-1134).</summary>
    internal const double SimRatioSustainSeconds = 10;

    /// <summary>Keeps a complete pass. Its sim ratios count a dip only once it has lasted
    /// <see cref="SimRatioSustainSeconds"/>; a partial pass still feeds the runs.</summary>
    private void StoreNodeReports(
        (ServedNode Node, PartitionReport Report)[] reports,
        bool complete,
        DateTime now
    )
    {
        var sustained = SustainRatios(
            reports,
            node => node.Node,
            _unitLowRatioRuns,
            SimRatioSustainSeconds,
            now
        );
        if (complete)
            _lastNodeReports = new(now, [.. sustained.Select(x => (x.Node.Node, x.Report))]);
    }

    /// <summary>
    /// SE-1134: the reports with each node's SimulationRatio as the readers should take it. A ratio below 0.98 that
    /// has lasted less than <paramref name="sustainSeconds"/> reads 1; once it has lasted that long it reads as the
    /// highest (mildest) ratio of the last sustainSeconds, a lower bound the node really ran under for the whole window.
    /// One hitch is one or two low samples at a pass a second, a saturated node stays low. A healthy or unusable sample
    /// ends the run. 0 seconds returns the reports unchanged.
    /// </summary>
    internal static (T Node, PartitionReport Report)[] SustainRatios<T>(
        (T Node, PartitionReport Report)[] reports,
        Func<T, string> name,
        Dictionary<string, List<(DateTime At, double Ratio)>> runs,
        double sustainSeconds,
        DateTime now
    )
    {
        if (sustainSeconds <= 0)
        {
            runs.Clear();
            return reports;
        }
        var sustained = new (T Node, PartitionReport Report)[reports.Length];
        for (int i = 0; i < reports.Length; i++)
        {
            (T node, PartitionReport report) = reports[i];
            double ratio = report.SimulationRatio;
            string key = name(node);
            if (!double.IsFinite(ratio) || ratio <= 0 || ratio >= 0.98)
            {
                runs.Remove(key);
                sustained[i] = reports[i];
                continue;
            }
            if (!runs.TryGetValue(key, out var run))
                runs[key] = run = [];
            // A gap in the samples (a silent node, suspended passes) is no evidence the node stayed slow.
            if (run.Count != 0 && (now - run[^1].At).TotalSeconds > sustainSeconds)
                run.Clear();
            run.Add((now, ratio));
            double effective = 1;
            if ((now - run[0].At).TotalSeconds >= sustainSeconds)
            {
                // The window keeps the sample at or just before its start, so it always spans sustainSeconds.
                int first = run.FindLastIndex(x => (now - x.At).TotalSeconds >= sustainSeconds);
                run.RemoveRange(0, first);
                effective = run.Max(x => x.Ratio);
            }
            sustained[i] = (node, report with { SimulationRatio = effective });
        }
        return sustained;
    }

    /// <summary>The newest complete report pass of the unit loop, if at most <paramref name="age"/> old.</summary>
    private (string Node, PartitionReport Report)[]? NodeReports(TimeSpan age) =>
        _lastNodeReports is { } pass && DateTime.UtcNow - pass.At <= age ? pass.Reports : null;

    /// <summary>SE-2095: the roll's sim speed gate reads the newest complete report pass. SE-2946 found it waiting for
    /// a balancer pass that never runs on units, so a managed roll stopped after its first step.</summary>
    private IReadOnlyDictionary<string, double>? RollSimulationRatios() =>
        NodeReports(TimeSpan.FromSeconds(30))
            ?.ToDictionary(x => x.Node, x => x.Report.SimulationRatio);

    /// <summary>SE-2498: the nodes the gate leaves out, as they tick at dormant.hz by design. A node is dormant when no
    /// client is connected to it and a unit keeps none awake (<see cref="GatewayRegistry.UnitAwakeNodes"/>: the node
    /// never ticks slow while it simulates, parks or shadows a unit, SE-2946).</summary>
    private IReadOnlySet<string>? RollDormantNodes()
    {
        if (NodeReports(TimeSpan.FromSeconds(30)) is not { } reports)
            return null;
        HashSet<IPEndPoint> backends =
        [
            .. _clients
                .Values.Where(session => session.DisconnectReason == null)
                .Select(session => session.BackendEndpoint),
        ];
        HashSet<string> awake = _registry!.UnitAwakeNodes();
        Dictionary<string, string?> endpoints = _registry!
            .Nodes()
            .ToDictionary(node => node.Node, node => (string?)node.Endpoint);
        return reports
            .Select(x => x.Node)
            .Where(node =>
                !awake.Contains(node)
                && !(
                    endpoints.GetValueOrDefault(node) is { } endpoint
                    && EndpointParser.TryParse(
                        endpoint,
                        DirectTransportConstants.DefaultPort,
                        out IPEndPoint? backend
                    )
                    && backend != null
                    && backends.Contains(backend)
                )
            )
            .ToHashSet();
    }

    /// <summary>
    /// Where a retiring node's units and bodies go: the node control's receiver (the hot spare a rotation activated in its
    /// place) when it serves, else the serving, non-retiring node of the same region with the fewest units; null when the
    /// region has none (the node then closes after the drain's patience and its units are reassigned).
    /// </summary>
    private string? DrainReceiver(
        GatewayRegistry registry,
        string node,
        ISet<string> served,
        ISet<string> retiring
    )
    {
        if (
            registry.PreferredDrainReceiver(node) is { } preferred
            && served.Contains(preferred)
            && !retiring.Contains(preferred)
        )
            return preferred;
        string region = RegionOfNode(node);
        var units = registry
            .Units()
            .Where(row => !row.Offline)
            .GroupBy(row => row.Owner.Node)
            .ToDictionary(group => group.Key, group => group.Count());
        return served
            .Where(x => x != node && !retiring.Contains(x) && RegionOfNode(x) == region)
            .OrderBy(x => units.GetValueOrDefault(x))
            .ThenBy(x => x, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    /// <summary>The clients whose body is alone (no carrier) on <paramref name="node"/>, alive and not on its way.</summary>
    private static ulong[] BodiesAloneOn(GatewayRegistry registry, string node) =>
        [
            .. registry
                .CharacterUnits()
                .Where(x =>
                    x.Value.Node == node
                    && !x.Value.Dead
                    && !x.Value.Transit
                    && x.Value.Carrier == 0
                    && x.Value.Character != 0
                )
                .Select(x => x.Key)
                .Order(),
        ];

    /// <summary>At most this many bodies alone are on their way at once, cluster-wide.</summary>
    internal const int MaxBodySends = 4;

    private readonly Dictionary<ulong, DateTime> _bodySendAsked = [];

    // When a node last answered it holds no living body of a client whose row names it.
    private readonly ConcurrentDictionary<
        (ulong Client, string Node, long Epoch),
        long
    > _bodyNotOn = new();

    /// <summary>
    /// SE-2943: the bodies alone on a retiring node go to its receiver (<see cref="DrainReceiver"/>), at most
    /// <see cref="MaxBodySends"/> on their way at a time and one try per body every 10 s. The node sends the live body,
    /// also of an offline player; the Registry's save goes only for a body no node holds. A body aboard a unit goes
    /// with its unit, which placement grants to the receiver.
    /// </summary>
    private void DrainBodiesAlone(
        GatewayRegistry registry,
        (ServedNode Node, PartitionReport Report)[] reports,
        IReadOnlySet<string> retiring
    )
    {
        ForgetBodiesToCome(retiring.SelectMany(node => BodiesAloneOn(registry, node)));
        if (retiring.Count == 0)
            return;
        var served = reports.Select(x => x.Node.Node).ToHashSet();
        var retired = retiring.ToHashSet();
        foreach (string node in retiring)
        {
            if (DrainReceiver(registry, node, served, retired) is not { } next)
                continue;
            long epoch = registry.Nodes().FirstOrDefault(x => x.Node == node)?.Epoch ?? 0;
            foreach (ulong client in BodiesAloneOn(registry, node))
            {
                // SE-2947: the node answered it holds no such body: 0.3.108 retried each of these every 10 s for the
                // whole drain. The next try waits until the Registry's save may take the body's place, if it has one.
                if (
                    _bodyNotOn.TryGetValue((client, node, epoch), out long answered)
                    && registry.LostBodySave(client, node, answered) == null
                )
                    continue;
                // The rotation's hot spare gets the units too, so it goes before the receiver the body waits for.
                string receiver =
                    next == registry.PreferredDrainReceiver(node)
                        ? next
                        : ReceiverOfBody(client, served, retired) ?? next;
                if (BodyWaitsForGrids(registry, client, receiver))
                    continue;
                if (SendBodyAlone(client, node, receiver, $"its node {node} retires"))
                    _bodiesToCome.Remove(client);
            }
        }
    }

    /// <summary>SE-2943: a body alone is not sent while its client is connected but not world-ready.</summary>
    internal static bool BodySendWaits(bool connected, bool worldReady) => connected && !worldReady;

    /// <summary>
    /// SE-3010: a unit stays on its node while a connected client aboard it is still loading the world (no CLIENT_READY
    /// seen yet, <see cref="ClientSession.WorldReady"/>). The source can't hand such a client over, so the Gateway ended
    /// its session when the unit flipped, and the client landed in the main menu. The wait ends once the session is
    /// <paramref name="bound"/> old (<see cref="LoadingSilenceLimit"/>, by when a silent loading client is reaped
    /// anyway), so a client that never finishes loading pins no unit.
    /// </summary>
    internal static bool LoadingHolds(
        bool connected,
        bool worldReady,
        TimeSpan connectedFor,
        TimeSpan bound
    ) => BodySendWaits(connected, worldReady) && connectedFor < bound;

    private bool ClientLoading(ulong client) =>
        _clients.TryGetValue(client, out ClientSession? session)
        && LoadingHolds(
            session.Client != null,
            session.WorldReady,
            DateTimeOffset.UtcNow - session.ConnectedAt,
            LoadingSilenceLimit
        );

    /// <summary>SE-3010: the placement moves that wait for a loading client aboard: a grant (to a nearer player's
    /// node, a spread, a pin or a summons, a drain's receiver) and an unload. A retiring owner's unit waits too, until
    /// the drain's patience for its units is over (<paramref name="drainOverdue"/>): from then on the node may close
    /// with the unit, so it leaves.</summary>
    internal static bool LoadingKeeps(
        UnitDecision decision,
        bool drainOverdue,
        bool loadingAboard
    ) => loadingAboard && !drainOverdue && decision.Move is UnitMove.Grant or UnitMove.Unload;

    /// <summary>SE-3010: a retiring node has held units or bodies for longer than the drain waits for them
    /// (<see cref="UnitDrainPatience"/>, counted by <see cref="ScaleInPass"/>).</summary>
    internal static bool DrainOverdue(bool retiring, TimeSpan? holdingFor, TimeSpan patience) =>
        retiring && holdingFor > patience;

    /// <summary>
    /// SE-2943: moves the body alone of <paramref name="client"/> from <paramref name="source"/> to
    /// <paramref name="target"/> (node <c>/cluster/character-send</c>, then the follow's steps, <see cref="CarryBody"/>);
    /// the session follows. False when it is not started now: a follow under way, the pace, or the last try too recent.
    /// </summary>
    private bool SendBodyAlone(ulong client, string source, string target, string why)
    {
        // SE-2943: none starts while a maintenance pause holds (BeginBodyMove).
        if (_registry?.MaintenanceId != null)
            return false;
        // SE-2943: a client still loading the world stays with its body. The source can't hand over its view yet, and
        // a send then took the body of a player not bound to it, as a logged-off one's, and lost it.
        if (
            _clients.TryGetValue(client, out ClientSession? joining)
            && BodySendWaits(joining.Client != null, joining.WorldReady)
        )
            return false;
        DateTime now = DateTime.UtcNow;
        lock (_bodySendAsked)
        {
            if (
                _bodySendAsked.TryGetValue(client, out DateTime asked)
                && now - asked < TimeSpan.FromSeconds(10)
            )
                return false;
            if (_characterFollows.Values.Count(x => x.Unit == 0) >= MaxBodySends)
                return false;
            var follow = new CharacterFollow(client, source, target, 0, 0, now);
            if (!_characterFollows.TryAdd(client, follow))
                return false;
            _bodySendAsked[client] = now;
            foreach (
                ulong old in _bodySendAsked
                    .Where(x => now - x.Value > TimeSpan.FromMinutes(5))
                    .Select(x => x.Key)
                    .ToArray()
            )
                _bodySendAsked.Remove(old);
            Console.WriteLine(
                $"Character of client {client}: sending its body alone {source} -> {target}: {why}"
            );
            _ = Task.Run(() => MoveBodyAlone(follow));
            return true;
        }
    }

    /// <summary>The node answered that it holds no living body of the client. The Registry's save takes its place when
    /// the node said so before and no other node reported the body since (<see cref="GatewayRegistry.LostBodySave"/>),
    /// for an offline player only. Otherwise notes the answer.</summary>
    private CharacterSave? TakeLostBody(
        GatewayRegistry registry,
        ulong client,
        NodeRegistration source
    )
    {
        var key = (client, source.Node, source.Epoch);
        if (
            !_clients.ContainsKey(client)
            && _bodyNotOn.TryGetValue(key, out long answered)
            && registry.LostBodySave(client, source.Node, answered) is { } save
        )
            return save;
        foreach (var old in _bodyNotOn.Keys)
            if (old.Node == source.Node && old.Epoch != source.Epoch)
                _bodyNotOn.TryRemove(old, out _);
        _bodyNotOn[key] = registry.NowMs;
        Console.WriteLine(
            $"Character of client {client}: {source.Node} holds no body of it; its save moves once no other node holds it either"
        );
        return null;
    }

    private async Task MoveBodyAlone(CharacterFollow follow)
    {
        GatewayRegistry registry = _registry!;
        var watch = Stopwatch.StartNew();
        var arrived = new StrongBox<bool>();
        string outcome = "failed";
        long switchedMs = -1;
        bool sent = false;
        NodeRegistration? source = null;
        var steps = new StringBuilder();
        // CharacterUnits HoldSendJoin: a join waits from here until the target reports the body.
        registry.CharacterMoveStarted(follow.Client);
        bool moving = false;
        try
        {
            // Answered before the source lets the body go.
            Task<(bool, string?)> keeps = KeepsViews(registry, follow.Target);
            await keeps;
            await BeginBodyMove();
            moving = true;
            source = ControlNode(registry, follow.Source, closed: true);
            await WakeTarget(follow);
            try
            {
                await PostNode(
                    source,
                    $"character-send?client={follow.Client}&target={Uri.EscapeDataString(follow.Target)}",
                    null
                );
            }
            catch (InvalidOperationException none)
                when (none.Message.Contains("no living body", StringComparison.Ordinal))
            {
                if (TakeLostBody(registry, follow.Client, source) is not { } save)
                    throw;
                Console.WriteLine(
                    $"Character of client {follow.Client}: no node holds its body; loading its save of {DateTimeOffset.FromUnixTimeMilliseconds(save.At):u} on {follow.Target}"
                );
                await PostNode(
                    ControlNode(registry, follow.Target),
                    $"character-arrive?client={follow.Client}&saved={save.At}",
                    save.Body
                );
                arrived.Value = true;
                outcome = "saved";
                Interlocked.Increment(ref _characterFollowsDone);
                return;
            }
            sent = true;
            (outcome, switchedMs) = await CarryBody(follow, watch, arrived, keeps, steps);
            // The body sat down, died or rides a flip on the source meanwhile: it stays there. SE-2943: so does one whose
            // release failed. The send had taken a logged-off body out of the world already, and with nobody to keep it
            // the body was gone: the client respawned.
            if (outcome == "kept")
            {
                await PostNode(source, $"character-keep?client={follow.Client}&alone=true", null);
                return;
            }
            Interlocked.Increment(ref _characterFollowsDone);
        }
        catch (Exception failure)
        {
            Interlocked.Increment(ref _characterFollowsFailed);
            Console.Error.WriteLine(
                $"Character send of client {follow.Client} {follow.Source} -> {follow.Target} failed: {failure.Message}"
            );
            // The target has the body once it arrived: the source drops its own. Before that the source keeps it.
            if (sent && source != null)
                try
                {
                    await PostNode(
                        source,
                        $"character-{(arrived.Value ? "drop" : "keep")}?client={follow.Client}",
                        null
                    );
                }
                catch (Exception undo)
                {
                    Console.Error.WriteLine(
                        $"Character send of client {follow.Client}: {(arrived.Value ? "drop" : "keep")} on {follow.Source} failed: {undo.Message}"
                    );
                }
        }
        finally
        {
            if (moving)
                EndBodyMove();
            registry.CharacterMoveEnded(follow.Client, arrived.Value ? follow.Target : null);
            EndFollow(follow.Client);
            _characterFollowLog.Enqueue(
                new
                {
                    follow.Client,
                    follow.Unit,
                    follow.Source,
                    follow.Target,
                    outcome,
                    startedMs = 0L,
                    switchedMs,
                    totalMs = watch.ElapsedMilliseconds,
                }
            );
            while (_characterFollowLog.Count > 50)
                _characterFollowLog.TryDequeue(out _);
            Console.WriteLine(
                $"character_send client={follow.Client} {follow.Source}->{follow.Target} outcome={outcome} switchedMs={switchedMs} totalMs={watch.ElapsedMilliseconds}{steps}"
            );
        }
    }
}
