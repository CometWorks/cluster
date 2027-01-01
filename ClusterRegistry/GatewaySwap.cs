using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

/// <summary>
/// SE-2104: a Gateway update by quick reconnect. The nodes and the World Authority keep running while the Gateway
/// process is replaced by another build within seconds.
///
/// This process freezes the global commands (as a World Authority swap does), lets the ones at the World Authority
/// finish, has the World Authority write a global save so the command journal, which lives only in this process, holds
/// nothing the save does not, authorizes the revision of the bundle the next Gateway starts from, leaves a marker in the
/// registry folder, tells every client to reconnect and exits with 0. The supervisor (Quasar.Host) starts the next build.
/// That one starts frozen from the marker and thaws once the World Authority and every regular node are linked again.
/// The nodes hold their commands through it and send the unanswered ones again to the new process.
/// See Docs/Gateway/GatewaySwap.md.
/// </summary>
internal sealed partial class DirectGateway
{
    private const string GatewaySwapMarker = "gateway-swap.json";

    /// <summary>This Gateway process; a node that sees another one while frozen sends its unanswered commands again.</summary>
    private static readonly string GatewayInstanceId = Guid.NewGuid().ToString("N");

    // The phases of the swap this process ended or resumed, for GET /admin/v1/gateway/swap.
    private Dictionary<string, string>? _lastGatewaySwap;

    private sealed record GatewaySwapResume(
        long Generation,
        DateTimeOffset FrozenAt,
        double MaxFreezeSeconds,
        Dictionary<string, string> Phases
    );

    private string? SwapMarkerPath =>
        _options.RegistryDirectory == null
            ? null
            : Path.Combine(_options.RegistryDirectory, GatewaySwapMarker);

    private void AdminGatewaySwap(HttpListenerContext context, AdminActor actor)
    {
        var request =
            ReadAdminBody<Admin.GatewaySwapRequest>(context) ?? new Admin.GatewaySwapRequest();
        if (request.MaxFreezeSeconds is <= 0 or > 120)
        {
            WriteAdminError(context, 400, "invalid_arguments", "maxFreezeSeconds must be 1-120.");
            return;
        }
        string? refusal = GatewaySwapRefusal(request);
        if (refusal != null)
        {
            WriteAdminError(context, 409, "conflict", refusal);
            return;
        }
        WorldAuthority authority = _registry!.WorldAuthority();
        AdminOperationRecord? record = BeginMutation(
            context,
            actor,
            "gateway-swap",
            Fingerprint(request),
            "gateway",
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
                    "A World Authority or Gateway swap is already running."
                );
            else
                ThreadPool.QueueUserWorkItem(_ =>
                    RunGatewaySwap(
                        record,
                        authority,
                        request.Revision,
                        TimeSpan.FromSeconds(request.MaxFreezeSeconds ?? 120)
                    )
                );
        }
        WriteOperation(context, record);
    }

    /// <summary>SE-3067: the relays keep their build through a roll, so the new Gateway must read their IPC version. A
    /// build from before the surface is not judged.</summary>
    internal static string? RelayIpcRefusal(ClusterProtocol.Compatibility.Surface[] candidate) =>
        candidate.FirstOrDefault(x => x.Name == "relay-ipc") is { Name: not null } reads
        && (RelayIpcServer.Version < reads.ReadsFrom || RelayIpcServer.Version > reads.ReadsTo)
            ? $"relay-ipc: the relays speak {RelayIpcServer.Version}, the new Gateway reads {reads.ReadsFrom}-{reads.ReadsTo}"
            : null;

    /// <summary>Why the swap cannot run, checked before anything changes; null when it can.</summary>
    private string? GatewaySwapRefusal(Admin.GatewaySwapRequest request)
    {
        if (_registry == null || SwapMarkerPath == null)
            return "A Gateway swap needs a registry.";
        if (_registry!.RollLinkProblem() is { } problem)
            return problem;
        if (Volatile.Read(ref _swapRunning) != 0 || _globalFrozen)
            return "A World Authority or Gateway swap is already running.";
        if (PauseRefusal() is { } refusal)
            return refusal;
        if (
            (
                request.Compatibility != null
                || request.Revision != null
                    && request.Revision != _registry.ManagedDeploymentRevision
            ) && !ClusterProtocol.Compatibility.CanPause(request.Compatibility)
        )
            return "The candidate Gateway does not support maintenance pauses.";
        if (request.Revision != null && _registry.ManagedDeploymentRevision == null)
            return "A revision needs a managed deployment.";
        WorldAuthority authority = _registry.WorldAuthority();
        NodeRegistration[] nodes = _registry.Nodes();
        if (
            nodes.FirstOrDefault(node =>
                node.Node == authority.Node && node.Epoch == authority.Epoch
            )
            is not { State: NodeState.Active, Serving: true }
        )
            return "The World Authority is not serving.";
        NodeRegistration[] live = nodes
            .Where(node => node.State is NodeState.Active or NodeState.Closed)
            .ToArray();
        // A node of a build before SE-2104 would fail its commands while the Gateway is away.
        string[] unable = live.Where(node =>
                node.Role == NodeRole.Regular
                && !ClusterProtocol.Compatibility.HoldsAcrossGatewaySwap(node.Compatibility)
            )
            .Select(node => node.Node)
            .ToArray();
        if (unable.Length > 0)
            return "These nodes would fail their commands while the Gateway is replaced (a build before SE-2104): "
                + string.Join(", ", unable);
        if (request.Compatibility == null)
            return null;
        // The new build must run next to every live node and read the registry this one leaves.
        if (ClusterProtocol.Compatibility.Parse(request.Compatibility) is not { } candidate)
            return "The new Gateway build's compatibility contract is malformed.";
        if (
            ClusterProtocol.Compatibility.Mismatch(
                ClusterProtocol.Compatibility.Surfaces,
                candidate,
                "this Gateway",
                "the new Gateway"
            ) is
            { } own
        )
            return "compatibility: " + own;
        if (RelayIpcRefusal(candidate) is { } relay)
            return "compatibility: " + relay;
        foreach (NodeRegistration node in live)
            if (
                ClusterProtocol.Compatibility.Parse(node.Compatibility) is { } theirs
                && ClusterProtocol.Compatibility.Mismatch(
                    theirs,
                    candidate,
                    node.Node,
                    "the new Gateway"
                )
                    is { } mismatch
            )
                return "compatibility: " + mismatch;
        return null;
    }

    private void RunGatewaySwap(
        AdminOperationRecord record,
        WorldAuthority authority,
        string? revision,
        TimeSpan maxFreeze
    )
    {
        var phases = new Dictionary<string, string>
        {
            ["generation"] = authority.Generation.ToString(),
            ["from"] = GatewayInstanceId,
        };
        if (revision != null)
            phases["revision"] = revision;
        var clock = Stopwatch.StartNew();
        DateTimeOffset frozenAt = DateTimeOffset.UtcNow;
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
        bool exiting = false;
        try
        {
            PauseWorld();
            Await(ReadyToResume, "All simulation nodes and the authority pausing");
            Mark("paused");
            Freeze(authority.Generation);
            Console.WriteLine(
                $"gateway_swap freeze generation={authority.Generation} revision={revision ?? "same"}"
            );
            // The commands at the World Authority are answered first; the heartbeat tells every node to hold.
            Thread.Sleep(1000);
            Await(ReadyToResume, "All nodes acknowledging the global freeze");
            Mark("settled");
            NodeRegistration wa = _registry!
                .Nodes()
                .Single(node => node.Node == authority.Node && node.Epoch == authority.Epoch);
            GlobalSaveId? before = _registry.GlobalSaves().LastOrDefault()?.SaveId;
            // The journal is in this process only: a save after the last command leaves nothing in it to lose.
            Await(() => RequestGlobalSave(wa), "The World Authority accepting a global save");
            GlobalSaveRegistration? save = null;
            Await(
                () =>
                    (save = _registry.GlobalSaves().LastOrDefault()) is { } newest
                    && newest.Node == wa.Node
                    && newest.Epoch == wa.Epoch
                    && newest.Generation == authority.Generation
                    && !Equals(newest.SaveId, before),
                "The World Authority's global save"
            );
            phases["save"] = save!.SaveId.ToString();
            Mark("saved");
            // Recoverable without the World Authority, as its Final is before a World Authority swap.
            Await(
                () => Equals(_registry.NewestGlobalSaveForRecovery(wa.Node)?.SaveId, save.SaveId),
                "A copy of the global save on a node besides the World Authority"
            );
            Mark("replicated");
            // Answers the World Authority held for that save go out before this process does.
            Thread.Sleep(300);
            if (clock.Elapsed >= maxFreeze)
                throw new TimeoutException("Maintenance budget expired before the handoff.");
            if (!ReadyToResume() || _registry.WorldAuthority().Generation != authority.Generation)
                throw new InvalidOperationException("The paused membership or authority changed.");
            AuthorizedExit(
                _registry,
                revision,
                () =>
                {
                    WriteSwapMarker(
                        new GatewaySwapResume(
                            authority.Generation,
                            frozenAt,
                            maxFreeze.TotalSeconds,
                            phases
                        )
                    );
                    int clients = 0;
                    foreach (ClientSession session in _clients.Values)
                    {
                        ForceReconnect(session, "gateway-swap");
                        clients++;
                    }
                    phases["clients"] = clients.ToString();
                    Mark("exit");
                    _lastGatewaySwap = phases;
                    _registry.CompleteAdminOperation(record.OperationId, phases);
                    _registry.Checkpoint();
                }
            );
            exiting = true;
            Console.WriteLine("gateway_swap exiting " + Line());
            // Lets the reconnect messages go out; the supervisor starts the next build.
            Thread.Sleep(200);
            Stop();
        }
        catch (Exception exception)
        {
            if (exiting)
                return;
            try
            {
                if (SwapMarkerPath is { } marker)
                    File.Delete(marker);
            }
            catch (IOException error)
            {
                Console.Error.WriteLine(error);
            }
            if (_registry!.MaintenanceId != null && !SwapLinksBack())
            {
                exiting = true;
                RecoverPause();
            }
            else
            {
                Thaw(phases);
                ReleaseWorld();
                Mark("thawed");
            }
            Console.Error.WriteLine("gateway_swap failed: " + exception.Message + " " + Line());
            _registry!.FailAdminOperation(
                record.OperationId,
                "swap_failed",
                exception.Message + " (" + Line() + ")"
            );
        }
        finally
        {
            if (!exiting)
                Volatile.Write(ref _swapRunning, 0);
        }
    }

    /// <summary>SE-2104/SE-2418: authorizes <paramref name="revision"/> (null: the swap stays on this bundle) for the next
    /// Gateway, then runs the swap's steps up to its exit. When one of them throws, the swap fails and changes nothing,
    /// so the authorization goes back to what it was before rethrowing.</summary>
    internal static void AuthorizedExit(GatewayRegistry registry, string? revision, Action steps)
    {
        if (revision == null)
        {
            steps();
            return;
        }
        string? previous = registry.AuthorizeGatewayRevision(revision);
        try
        {
            steps();
        }
        catch
        {
            registry.RestoreGatewayRevision(previous);
            throw;
        }
    }

    /// <summary>Asks the World Authority for a global save now; false while it is busy with one.</summary>
    private bool RequestGlobalSave(NodeRegistration wa)
    {
        if (wa.ControlEndpoint == null)
            throw new InvalidOperationException("The World Authority has no control endpoint.");
        using HttpResponseMessage response = _http.Send(
            new HttpRequestMessage(
                HttpMethod.Post,
                ClusterUrl(
                    wa.ControlEndpoint.Replace("http://", string.Empty),
                    "global-save-capture"
                )
            )
        );
        if (response.StatusCode == HttpStatusCode.Conflict)
            return false;
        response.EnsureSuccessStatusCode();
        return true;
    }

    private void WriteSwapMarker(GatewaySwapResume resume)
    {
        string path = SwapMarkerPath!;
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(resume));
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>
    /// At start, before any node link: a Gateway swap's marker means this process replaces the one that wrote it, so it
    /// starts frozen and thaws once the World Authority serves and every regular node that ran is linked again,
    /// even if the maintenance budget expired while the Gateway was away.
    /// </summary>
    private void ResumeGatewaySwap()
    {
        if (SwapMarkerPath is not { } path || _registry == null)
            return;
        if (File.Exists(PausePath))
            _registry.SetMaintenance(
                Guid.ParseExact(File.ReadAllText(PausePath), "N").ToString("N")
            );
        if (!File.Exists(path))
        {
            if (_registry.MaintenanceId != null)
            {
                Interlocked.Exchange(ref _swapRunning, 1);
                Freeze(_registry.WorldAuthority().Generation);
                RecoverPause();
            }
            return;
        }
        GatewaySwapResume? resume;
        try
        {
            resume = JsonSerializer.Deserialize<GatewaySwapResume>(File.ReadAllText(path));
        }
        catch (Exception error) when (error is JsonException or IOException)
        {
            if (_registry.MaintenanceId != null)
                throw new InvalidDataException(
                    "Unreadable Gateway swap marker during maintenance",
                    error
                );
            Console.Error.WriteLine("gateway_swap marker unreadable, not frozen: " + error.Message);
            File.Delete(path);
            return;
        }
        if (resume == null)
            throw new InvalidDataException("Empty Gateway swap marker");
        Freeze(resume.Generation);
        Interlocked.Exchange(ref _swapRunning, 1);
        Dictionary<string, string> phases = resume.Phases;
        phases["to"] = GatewayInstanceId;
        long Since() => (long)(DateTimeOffset.UtcNow - resume.FrozenAt).TotalMilliseconds;
        phases["startedMs"] = Since().ToString();
        DateTimeOffset deadline = resume.FrozenAt + TimeSpan.FromSeconds(resume.MaxFreezeSeconds);
        Console.WriteLine(
            $"gateway_swap resumed frozen generation={resume.Generation} since={Since()} ms"
        );
        new Thread(() =>
        {
            try
            {
                bool warned = false;
                while (_registry.MaintenanceId != null ? !ReadyToResume() : !SwapLinksBack())
                {
                    if (_stop.IsSet)
                        return;
                    if (!warned && DateTimeOffset.UtcNow >= deadline)
                    {
                        Console.Error.WriteLine(
                            "gateway_swap overdue, still waiting for healthy node links"
                        );
                        warned = true;
                    }
                    Thread.Sleep(100);
                }
                phases["linksBack"] = SwapLinksBack().ToString().ToLowerInvariant();
                Thaw(phases);
                File.Delete(path);
                ReleaseWorld();
                phases["thawedMs"] = Since().ToString();
                phases["freezeMs"] = phases["thawedMs"];
                _lastGatewaySwap = phases;
                Console.WriteLine(
                    "gateway_swap thawed "
                        + string.Join(" ", phases.Select(phase => phase.Key + "=" + phase.Value))
                );
            }
            finally
            {
                Volatile.Write(ref _swapRunning, 0);
            }
        })
        {
            IsBackground = true,
            Name = "Gateway-Swap-Thaw",
        }.Start();
    }

    /// <summary>The World Authority serves and every Active regular node is linked to this process.</summary>
    private bool SwapLinksBack()
    {
        WorldAuthority authority = _registry!.WorldAuthority();
        NodeRegistration[] nodes = _registry.Nodes();
        // Only looks: the thread runs from the constructor on, before the relay that links are made with exists.
        bool Linked(NodeRegistration node) =>
            _nodes.TryGetValue(
                EndpointParser.Parse(node.Endpoint, DirectTransportConstants.DefaultPort),
                out NodeLink? link
            ) && link.IsConnected;
        return nodes.Any(node =>
                node.Node == authority.Node
                && node.Epoch == authority.Epoch
                && node is { State: NodeState.Active, Serving: true }
                && Linked(node)
            )
            && nodes
                .Where(node => node.Role == NodeRole.Regular && node.State == NodeState.Active)
                .All(Linked);
    }

    private Admin.GatewaySwapStatus GatewaySwapStatus() =>
        new(
            GatewayInstanceId,
            Volatile.Read(ref _swapRunning) != 0,
            _globalFrozen,
            _registry?.ManagedDeploymentRevision,
            _registry?.GatewayRevision,
            _lastGatewaySwap
        );
}
