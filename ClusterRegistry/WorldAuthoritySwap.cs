using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

/// <summary>
/// SE-2096: a World Authority swap onto the warm standby, with a short global freeze instead of a cold
/// restart. The standby is a World Authority process that booted (Magnetar, plugins, the DS) and parked
/// before its world load, asking <c>/registry/world-authority/standby</c> (GatewayRegistry.StandbyPoll).
///
/// A swap freezes the regular nodes' global frames for the World Authority here (queued, not failed; the
/// nodes hold their pending commands while their heartbeat says <c>GlobalFreeze</c>), lets the commands
/// already at the World Authority finish, closes it (it writes its Final global save, reports Empty and
/// exits), waits until a node besides it holds that save, promotes the standby (it registers, loads the
/// world, restores that save and replays the journal tail), and thaws once it serves: the queued frames go
/// to it under its generation. The freeze lasts from the freeze to the thaw. See
/// Docs/Gateway/WorldAuthoritySwap.md.
/// </summary>
internal sealed partial class DirectGateway
{
    private readonly object _freezeLock = new();

    // Set under _freezeLock. While frozen, the regular nodes' frames for the World Authority wait in _frozenFrames.
    private volatile bool _globalFrozen;
    private long _frozenGeneration;
    private TaskCompletionSource _thawed = Thawed();
    private readonly Queue<(byte[] Payload, string Kind)> _frozenFrames = new();

    private FrozenReports _frozenReports = new();
    private int _freezeOverflow;

    // After a thaw, a frame a node still sends under a generation the swap replaced is carried to the new one.
    private long _thawedFrom;
    private long _thawedTo;
    private DateTimeOffset _carryUntil;

    // The World Authority a swap closed: its heartbeat says so until the swap ends. It stays up after its Final, which the
    // successor fetches from it first: a regular node's copy may be slow to get, as its one control listener can wait
    // on its game thread, which waits on the frozen commands.
    private volatile string? _swapClosing;
    private int _swapRunning;

    private static readonly TimeSpan FrozenCarryWindow = TimeSpan.FromSeconds(10);
    private const int MaxFrozenFrames = 65536;

    private static TaskCompletionSource Thawed()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        done.SetResult();
        return done;
    }

    /// <summary>Waits until the global frames are thawed, at most <paramref name="limit"/>.</summary>
    private Task WaitForThaw(TimeSpan limit, CancellationToken cancellationToken = default)
    {
        Task thawed;
        lock (_freezeLock)
            thawed = _thawed.Task;
        return thawed.IsCompleted
            ? Task.CompletedTask
            : Task.WhenAny(thawed, Task.Delay(limit, cancellationToken));
    }

    /// <summary>
    /// A regular node's frame for the World Authority, before RouteGlobalMessage checks it: true when the freeze
    /// queued it. Otherwise <paramref name="payload"/> and <paramref name="generation"/> may come back carried to
    /// the current generation, for a frame sent under a generation a swap just replaced.
    /// </summary>
    private bool HoldFrozenFrame(
        ref byte[] payload,
        ref long generation,
        string kind,
        long current,
        string origin,
        long epoch,
        JsonElement frame
    )
    {
        if (kind is not ("Request" or "Resync" or "Command"))
            return false;
        if (_globalFrozen)
            lock (_freezeLock)
                if (_globalFrozen)
                {
                    // The generation the freeze began under, one the swap passed through, or the new one.
                    if (generation < _frozenGeneration || generation > current)
                        return false;
                    if (_frozenFrames.Count >= MaxFrozenFrames)
                    {
                        _freezeOverflow++;
                        throw new InvalidDataException("Global freeze queue is full");
                    }
                    if (
                        frame.TryGetProperty("Subsystem", out var subsystem)
                        && subsystem.ValueKind == JsonValueKind.String
                        && _frozenReports.Repeated(
                            origin,
                            epoch,
                            kind,
                            subsystem.GetString(),
                            payload
                        )
                    )
                        return true;
                    _frozenFrames.Enqueue((payload, kind));
                    return true;
                }
        if (
            generation >= _thawedFrom
            && generation < _thawedTo
            && current == _thawedTo
            && DateTimeOffset.UtcNow < _carryUntil
        )
        {
            payload = WithGeneration(payload, current);
            generation = current;
        }
        return false;
    }

    private static byte[] WithGeneration(byte[] payload, long generation)
    {
        JsonNode frame = JsonNode.Parse(payload)!;
        frame["Generation"] = generation;
        return JsonSerializer.SerializeToUtf8Bytes(frame);
    }

    private void Freeze(long generation)
    {
        lock (_freezeLock)
        {
            _frozenGeneration = generation;
            _thawed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _globalFrozen = true;
            RenewPause();
        }
    }

    /// <summary>Ends the freeze: the queued frames go to the current World Authority under its generation, in
    /// the order they came. Without a World Authority they are dropped and counted as
    /// rejected, as RouteGlobalMessage would.</summary>
    private int Thaw(Dictionary<string, string> phases)
    {
        lock (_freezeLock)
        {
            if (!_globalFrozen)
                return 0;
            WorldAuthority authority = _registry!.WorldAuthority();
            NodeRegistration? wa = _registry
                .Nodes()
                .FirstOrDefault(node =>
                    node.Node == authority.Node
                    && node.Epoch == authority.Epoch
                    && node.State == NodeState.Active
                );
            NodeLink? link =
                wa == null
                    ? null
                    : GetNodeLink(
                        EndpointParser.Parse(wa.Endpoint, DirectTransportConstants.DefaultPort)
                    );
            (int sent, int rejected) = SendFrozenFrames(
                _frozenFrames,
                link == null
                    ? null
                    : (payload, kind) =>
                        SendGlobal(
                            link,
                            WithGeneration(payload, authority.Generation),
                            GlobalDelivery(kind),
                            requireRelay: true
                        )
            );
            Interlocked.Add(ref _rejectedGlobalMessages, rejected);
            if (link != null && rejected > 0)
                Console.Error.WriteLine(
                    $"global thaw: {rejected} queued frame(s) rejected, could not drain to World Authority link {link.Endpoint}"
                );
            _thawedFrom = _frozenGeneration;
            _thawedTo = authority.Generation;
            _carryUntil = DateTimeOffset.UtcNow + FrozenCarryWindow;
            _globalFrozen = false;
            _thawed.TrySetResult();
            phases["coalesced"] = _frozenReports.Count.ToString();
            _frozenReports = new();
            phases["queued"] = sent.ToString();
            // RouteGlobalMessage counted overflow at enqueue time.
            rejected += _freezeOverflow;
            _freezeOverflow = 0;
            phases["rejected"] = rejected.ToString();
            return rejected;
        }
    }

    /// <summary>SE-2409: sends the frames a freeze queued, in order. A frame that cannot go (no World Authority, or
    /// its link is not connected, as when a swapped Gateway's links are not back by the freeze deadline) is dropped
    /// and counted as rejected, as RouteGlobalMessage would, instead of ending the process with an IOException.</summary>
    internal static (int Sent, int Rejected) SendFrozenFrames(
        Queue<(byte[] Payload, string Kind)> frames,
        Action<byte[], string>? send,
        Action<int>? delay = null
    )
    {
        int sent = 0,
            rejected = 0;
        // gateway-rs disconnects a reliable channel at 8192 outstanding fragments.
        // Leave room for concurrent traffic and bound the extra time under _freezeLock.
        const int burst = 128;
        int remaining = burst;
        var elapsed = Stopwatch.StartNew();
        while (frames.TryDequeue(out (byte[] Payload, string Kind) frame))
        {
            if (send == null)
            {
                rejected++;
                continue;
            }
            try
            {
                int fragments = 1 + frame.Payload.Length / 1000;
                if (remaining < fragments && remaining != burst)
                {
                    if (elapsed.ElapsedMilliseconds >= 4000)
                    {
                        rejected += 1 + frames.Count;
                        frames.Clear();
                        break;
                    }
                    (delay ?? Thread.Sleep)(10);
                    remaining = burst;
                }
                send(frame.Payload, frame.Kind);
                remaining -= fragments;
                sent++;
            }
            catch (IOException)
            {
                rejected++;
            }
        }
        return (sent, rejected);
    }

    internal static void CheckThaw(int rejected, TimeSpan elapsed, TimeSpan limit)
    {
        if (rejected != 0)
            throw new IOException($"World Authority thaw rejected {rejected} queued frame(s)");
        if (elapsed > limit)
            throw new TimeoutException(
                $"Thaw exceeded the freeze limit of {limit.TotalSeconds:F0} s"
            );
    }

    private void AdminWorldAuthoritySwap(HttpListenerContext context, AdminActor actor)
    {
        var request =
            ReadAdminBody<Admin.WorldAuthoritySwapRequest>(context)
            ?? new Admin.WorldAuthoritySwapRequest();
        if (request.MaxFreezeSeconds is <= 0 or > 120)
        {
            WriteAdminError(context, 400, "invalid_arguments", "maxFreezeSeconds must be 1-120.");
            return;
        }
        // Checked before the operation starts: a swap that cannot run is refused and changes nothing.
        WorldAuthority authority = _registry!.WorldAuthority();
        WorldAuthorityStandby? standby = _registry.Standby();
        string? refusal = SwapRefusal(authority, standby, request.Standby);
        if (refusal != null)
        {
            WriteAdminError(context, 409, "conflict", refusal);
            return;
        }
        AdminOperationRecord? record = BeginMutation(
            context,
            actor,
            "wa-swap",
            Fingerprint(request),
            authority.Node,
            out bool replayed
        );
        if (record == null)
            return;
        if (!replayed)
        {
            if (Interlocked.CompareExchange(ref _swapRunning, 1, 0) != 0)
                _registry.FailAdminOperation(
                    record.OperationId,
                    "conflict",
                    "A World Authority swap is already running."
                );
            else
                ThreadPool.QueueUserWorkItem(_ =>
                    RunWorldAuthoritySwap(
                        record,
                        authority,
                        standby!,
                        TimeSpan.FromSeconds(request.MaxFreezeSeconds ?? 120)
                    )
                );
        }
        WriteOperation(context, record);
    }

    private string? SwapRefusal(
        WorldAuthority authority,
        WorldAuthorityStandby? standby,
        string? expected
    )
    {
        if (Volatile.Read(ref _swapRunning) != 0)
            return "A World Authority swap is already running.";
        if (PauseRefusal() is { } refusal)
            return refusal;
        if (standby != null && !ClusterProtocol.Compatibility.CanPause(standby.Compatibility))
            return "The standby does not support maintenance pauses.";
        if (_registry!.RollLinkProblem() is { } problem)
            return problem;
        if (standby == null)
            return "No standby World Authority is waiting.";
        if (expected != null && standby.Node != expected)
            return $"The standby World Authority is '{standby.Node}', not '{expected}'.";
        if (_registry!.StandbyRevisionRefusal(standby) is { } restarting)
            return restarting;
        if (_registry.StandbyDataRefusal(standby) is { } data)
            return data;
        NodeRegistration[] nodes = _registry!.Nodes();
        if (
            nodes.FirstOrDefault(node =>
                node.Node == authority.Node && node.Epoch == authority.Epoch
            )
            is not { State: NodeState.Active, Serving: true }
        )
            return "The World Authority is not serving.";
        // A node of a build without the freeze would fail its commands, not hold them.
        string[] unable = nodes
            .Where(node =>
                node.Role == NodeRole.Regular
                && node.State is NodeState.Active or NodeState.Closed
                && !ClusterProtocol.Compatibility.HoldsAcrossFreeze(node.Compatibility)
            )
            .Select(node => node.Node)
            .ToArray();
        return unable.Length == 0
            ? null
            : "These nodes would fail their commands during the freeze (a build before SE-2096): "
                + string.Join(", ", unable);
    }

    // A standby polls every second; a swap waits this long for its poll before it closes the old World Authority.
    internal static readonly TimeSpan StandbyAskTimeout = TimeSpan.FromSeconds(3);

    /// <summary>When this standby process last asked, or null once it is gone or replaced.</summary>
    private DateTimeOffset? StandbyAsked(WorldAuthorityStandby standby) =>
        _registry!.Standby() is { } now
        && now.Node == standby.Node
        && now.Instance == standby.Instance
            ? now.Seen
            : null;

    private void RunWorldAuthoritySwap(
        AdminOperationRecord record,
        WorldAuthority from,
        WorldAuthorityStandby standby,
        TimeSpan maxFreeze
    )
    {
        var phases = new Dictionary<string, string>
        {
            ["from"] = from.Node!,
            ["fromGeneration"] = from.Generation.ToString(),
            ["to"] = standby.Node,
        };
        var clock = Stopwatch.StartNew();
        void Mark(string phase) => phases[phase + "Ms"] = clock.ElapsedMilliseconds.ToString();
        void Await(Func<bool> done, string what)
        {
            while (true)
            {
                if (clock.Elapsed >= maxFreeze)
                    throw new TimeoutException(
                        $"{what} did not happen within the freeze limit of {maxFreeze.TotalSeconds:F0} s"
                    );
                if (done())
                    return;
                Thread.Sleep(50);
            }
        }
        string Line() => string.Join(" ", phases.Select(phase => phase.Key + "=" + phase.Value));
        bool recovering = false;
        string failure = "";
        // SE-2475: a swap that fails after it closed the old World Authority still ends with one, the standby or the old
        // slot. The operation runs until then and names it, so a caller does not take the old one for granted.
        void Failed()
        {
            WorldAuthority now = _registry!.WorldAuthority();
            phases["authority"] = now.Node ?? "none";
            phases["authorityGeneration"] = now.Generation.ToString();
            _registry.FailAdminOperation(
                record.OperationId,
                "swap_failed",
                failure + " (" + Line() + ")"
            );
        }
        try
        {
            _registry!.HoldStandby(true);
            PauseWorld();
            Await(ReadyToResume, "All simulation nodes and the authority pausing");
            Mark("paused");
            Freeze(from.Generation);
            DateTimeOffset? askedBefore = StandbyAsked(standby);
            Console.WriteLine(
                $"wa_swap freeze from={from.Node} generation={from.Generation} standby={standby.Node}"
            );
            // The commands already at the World Authority are answered before it captures its Final, so their
            // results are in it or in the journal; the heartbeat tells every node to hold within a second.
            Thread.Sleep(1000);
            Await(ReadyToResume, "All nodes acknowledging the global freeze");
            Mark("settled");
            if (clock.Elapsed >= maxFreeze)
                throw new TimeoutException("Maintenance budget expired before the handoff.");
            if (!ReadyToResume() || _registry.WorldAuthority().Generation != from.Generation)
                throw new InvalidOperationException("The paused membership or authority changed.");
            // Closing the old World Authority for a dead standby leaves no authority until a new one loads the
            // world. The standby polls every second: without a poll since the freeze, abort while the old one
            // can still serve.
            var asking = Stopwatch.StartNew();
            while (
                askedBefore == null
                || StandbyAsked(standby) is not { } asked
                || asked <= askedBefore
            )
            {
                if (askedBefore == null || asking.Elapsed >= StandbyAskTimeout)
                    throw new InvalidOperationException(
                        $"The standby World Authority '{standby.Node}' stopped asking; the old one keeps serving."
                    );
                Thread.Sleep(50);
            }
            Mark("asked");
            _swapClosing = from.Node;
            _registry.CloseNode(from.Node!, from.Epoch, maxFreeze - clock.Elapsed);
            // Empty = its Final is registered.
            Await(
                () =>
                    _registry
                        .Nodes()
                        .Any(node =>
                            node.Node == from.Node
                            && node.Epoch == from.Epoch
                            && node.State == NodeState.Empty
                        ),
                "The World Authority's Final global save"
            );
            Mark("final");
            // The standby restores the newest save a live holder besides the old World Authority has: wait until
            // a regular node holds the Final (it replicates in 0.2-1.2 s).
            GlobalSaveRegistration? final = _registry.GlobalSaves().LastOrDefault();
            phases["finalSave"] = final?.SaveId.ToString() ?? "none";
            Await(
                () =>
                    final is { Kind: SaveKind.Final }
                    && final.Node == from.Node
                    && final.Epoch == from.Epoch
                    && final.Generation == from.Generation
                    && _registry.NewestGlobalSaveForRecovery(from.Node)?.SaveId == final.SaveId,
                "A copy of the Final global save on a node besides the World Authority"
            );
            Mark("replicated");
            _registry.PromoteStandby(standby.Node, standby.Instance);
            _registry.HoldStandby(false);
            Await(
                () => _registry.WorldAuthority().Node == standby.Node,
                "The standby's registration as the World Authority"
            );
            Mark("registered");
            RenewPause();
            WorldAuthority to = _registry.WorldAuthority();
            phases["toGeneration"] = to.Generation.ToString();
            Await(
                () =>
                    _registry
                        .Nodes()
                        .Any(node =>
                            node.Node == to.Node
                            && node.Epoch == to.Epoch
                            && node.State == NodeState.Active
                            && node.Serving
                        ),
                "The new World Authority serving"
            );
            Mark("serving");
            Await(ReadyToResume, "The replacement authority and all paused nodes");
            int rejected = Thaw(phases);
            ReleaseWorld();
            Mark("thawed");
            phases["freezeMs"] = phases["thawedMs"];
            CheckThaw(rejected, clock.Elapsed, maxFreeze);
            Console.WriteLine("wa_swap thawed " + Line());
            _registry.CompleteAdminOperation(record.OperationId, phases);
        }
        catch (Exception exception)
        {
            recovering =
                _registry!.MaintenanceId != null && (_swapClosing != null || !SwapLinksBack());
            if (!recovering && !phases.ContainsKey("thawedMs"))
            {
                Thaw(phases);
                ReleaseWorld();
                Mark("thawed");
                phases["freezeMs"] = phases["thawedMs"];
            }
            Console.Error.WriteLine("wa_swap failed: " + exception.Message + " " + Line());
            failure = exception.Message;
            if (!recovering)
                Failed();
        }
        finally
        {
            _registry!.HoldStandby(false);
            _swapClosing = null;
            if (recovering)
                RecoverPause(() =>
                {
                    Mark("recovered");
                    Failed();
                });
            else
                Volatile.Write(ref _swapRunning, 0);
        }
    }
}

// Only whole periodic reports and snapshot requests. Deltas and commands must keep every occurrence.
internal sealed class FrozenReports
{
    private readonly Dictionary<(string, long, string, string), byte[]> _latest = new();
    public int Count { get; private set; }

    internal bool Repeated(
        string origin,
        long epoch,
        string kind,
        string? subsystem,
        byte[] payload
    )
    {
        if (
            string.IsNullOrEmpty(subsystem)
            || !(
                kind == "Resync"
                || kind == "Request"
                    && subsystem
                        is "igc"
                            or "respawns"
                            or "pcu"
                            or "safezones"
                            or "positions"
                            or "online-players"
                            or "concealable"
            )
        )
            return false;
        var key = (origin, epoch, kind, subsystem);
        if (_latest.TryGetValue(key, out var previous) && payload.AsSpan().SequenceEqual(previous))
        {
            Count++;
            return true;
        }
        _latest[key] = payload;
        return false;
    }
}
