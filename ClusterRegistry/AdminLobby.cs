using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

internal sealed record LobbyIntent(
    string Operation,
    Admin.LobbyUpdate Update,
    long Grid,
    string Node,
    long Epoch,
    DateTimeOffset Started,
    bool Dispatched = false,
    // lobbyPartition=v1, fixed before dispatch: the automatic candidates in order (null with an explicit position),
    // and whether the located grid was a ship the move converts.
    Admin.LobbyPosition[]? Sites = null,
    bool Converts = false
);

internal sealed record LobbyNodeReply(
    string Status,
    long GridEntityId,
    ulong Partition,
    long Generation,
    string? Name,
    double X,
    double Y,
    double Z,
    string? Reason,
    bool Static = false,
    Admin.LobbySpawn? Spawn = null
);

internal sealed record GuestHomeProbe(
    ClientRoute Route,
    string Control,
    CharacterHome Home,
    long PlacementEntity
);

internal sealed partial class GatewayRegistry
{
    internal LobbyIntent? PendingLobby
    {
        get
        {
            lock (_lock)
                return _state.LobbyIntent;
        }
    }

    internal Admin.LobbyStatus LobbyStatus()
    {
        lock (_lock)
        {
            var anchor = _state.LobbyAnchor;
            if (anchor == null)
                return new(
                    _state.LobbyRevision,
                    null,
                    null,
                    "unconfigured",
                    _state.LobbyIntent?.Operation
                );
            ulong partition = LivePartition(anchor.Partition, anchor.GridId);
            var owner = _state.Partitions.GetValueOrDefault(partition);
            string? node =
                owner != null && !owner.Recovering && owner.LeaseExpires > _clock()
                    ? owner.Node
                    : null;
            string state =
                node != null ? "assigned"
                : _state.OfflinePartitions.ContainsKey(partition) ? "offline"
                : "unavailable";
            return new(
                _state.LobbyRevision,
                anchor with
                {
                    Partition = partition,
                },
                node,
                state,
                _state.LobbyIntent?.Operation,
                node != null ? LobbySpawnOf(_state.Nodes.GetValueOrDefault(node), anchor) : null
            );
        }
    }

    /// <summary>lobbySpawn=v1: the owner's current report for this station, or null when it has none or it is stale.</summary>
    private Admin.LobbySpawn? LobbySpawnOf(NodeRegistration? node, Admin.LobbyAnchor anchor) =>
        node?.LobbySpawn is { Spawn: { } spawn } report
        && report.GridId == anchor.GridId
        && report.MoveRevision == anchor.MoveRevision
        && _clock() - node.AccessLobbyReportedAt < TimeSpan.FromSeconds(15)
            ? spawn
            : null;

    internal (
        Admin.LobbyAnchor Anchor,
        ClientRoute Route,
        Admin.LobbyPosition Landing
    )? ResolveAccessLobby(ulong client)
    {
        lock (_lock)
        {
            if (ReadyLobbyLanding() is not { } ready)
                return null;
            var (anchor, partition, landing) = ready;
            try
            {
                return (
                    anchor,
                    ResolveClientRoute(client, new ClientPartition(partition, anchor.GridId)),
                    landing
                );
            }
            catch (Exception error)
                when (error is RegistryBusyException or RegistryConflictException)
            {
                return null;
            }
        }
    }

    /// <summary>The landing the lobby station's owner reports, for an administrator's !lobby; null while the lobby is
    /// not ready (no anchor, no live World Authority, or no fresh report from a serving owner).</summary>
    internal Admin.LobbyPosition? AccessLobbyLanding()
    {
        lock (_lock)
            return ReadyLobbyLanding()?.Landing;
    }

    // Under _lock.
    private (
        Admin.LobbyAnchor Anchor,
        ulong Partition,
        Admin.LobbyPosition Landing
    )? ReadyLobbyLanding()
    {
        if (_state.LobbyAnchor is not { } anchor || !WorldAuthorityLive())
            return null;
        ulong partition = LivePartition(anchor.Partition, anchor.GridId);
        if (
            !_state.Partitions.TryGetValue(partition, out var owner)
            || owner.Node == null
            || !_state.Nodes.TryGetValue(owner.Node, out var node)
            || !LobbyNodeReady(node, anchor.GridId)
            || node.AccessLobby?.Landing is not { } landing
            || !double.IsFinite(landing.X)
            || !double.IsFinite(landing.Y)
            || !double.IsFinite(landing.Z)
        )
            return null;
        return (anchor, partition, landing);
    }

    internal bool CanHostAccessLobby(IPEndPoint endpoint, long grid)
    {
        lock (_lock)
            return _state.Nodes.Values.Any(node =>
                LobbyNodeReady(node, grid)
                && EndpointParser
                    .Parse(node.Endpoint, DirectTransportConstants.DefaultPort)
                    .Equals(endpoint)
            );
    }

    private bool LobbyNodeReady(NodeRegistration node, long grid) =>
        node.Role == NodeRole.Regular
        && node.Serving
        && node.State == NodeState.Active
        && node.AccessLobby is { } report
        && report.GridId == grid
        && _state.LobbyAnchor is { } anchor
        && anchor.GridId == grid
        && report.MoveRevision == anchor.MoveRevision
        && report.Generation == WorldAuthorityGeneration
        && node.LeaseExpires > _clock()
        && _clock() - node.AccessLobbyReportedAt < TimeSpan.FromSeconds(5);

    internal bool HasAccessLobbyCharacterHome(ulong client)
    {
        lock (_lock)
            return _state.CharacterHomes.TryGetValue(client, out var home)
                && !IsRetired(LiveHomePartition(home));
    }

    internal (ClientRoute Route, bool AwaitCharacter)? ResolveAccessLobbyJoin(
        ulong client,
        ClientRoute lobbyRoute,
        long grid,
        Func<GuestHomeProbe, bool?> hasLivingBody
    )
    {
        lock (_lock)
        {
            var home = _state.CharacterHomes.GetValueOrDefault(client);
            ulong homePartition = home == null ? 0 : LiveHomePartition(home);
            ClientPartition? location = _state.ClientPartitions.GetValueOrDefault(client);
            if ((location == null || IsRetired(location.Partition)) && home != null)
                location = new ClientPartition(homePartition, home.Entity);
            if (location == null || IsRetired(location.Partition))
                return (lobbyRoute, false);
            try
            {
                var route = ResolveClientRoute(client, location);
                var node = _state.Nodes[route.Node];
                if (!LobbyNodeReady(node, grid))
                    return null;
                if (home != null && location.Partition == homePartition)
                {
                    if (node.ControlEndpoint == null || home.PendingReap != null)
                        return null;
                    // Re-resolved each pass. An answer for an earlier body, owner or generation
                    // cannot authorize spawning a replacement after recovery or a handover.
                    bool? present = hasLivingBody(
                        new(route, node.ControlEndpoint, home, location.Entity)
                    );
                    if (!present.HasValue)
                        return null;
                    if (!present.Value)
                    {
                        // A previous cockpit/control placement would otherwise override _joining
                        // and the away-from-body check would disconnect the lobby session.
                        if (_state.ClientPartitions.Remove(client))
                            Persist();
                        Console.WriteLine(
                            $"Guest {client}: {node.Node} confirmed character {home.Entity} absent from"
                                + $" home partition {homePartition}; joining lobby partition {lobbyRoute.Partition}"
                        );
                        _joining[client] = (lobbyRoute.Partition, _clock() + JoiningPlacementTtl);
                        return (lobbyRoute, false);
                    }
                }
                _joining[client] = (route.Partition, _clock() + JoiningPlacementTtl);
                return (route, home != null && !IsRetired(homePartition));
            }
            catch (Exception error)
                when (error is RegistryBusyException or RegistryConflictException)
            {
                return null;
            }
        }
    }

    internal void ReserveLobby(AdminOperationRecord operation, Admin.LobbyUpdate update)
    {
        lock (_lock)
        {
            if (
                operation.State != AdminOperationPhase.Running
                || _state.LobbyIntent?.Operation == operation.OperationId
            )
                return;
            if (ShuttingDown)
                FailAdminOperation(
                    operation.OperationId,
                    "cluster_stopping",
                    "Wait until the cluster is serving again."
                );
            else if (_state.LobbyRevision != update.ExpectedRevision)
                FailAdminOperation(
                    operation.OperationId,
                    "revision_mismatch",
                    "The lobby changed. Refresh before submitting."
                );
            else if (_state.LobbyIntent != null)
                FailAdminOperation(
                    operation.OperationId,
                    "lobby_busy",
                    "Another lobby change is in progress."
                );
            else
            {
                var nodes = _state.Nodes.Values.Where(n =>
                    n.State == NodeState.Active
                    && n.Serving
                    && !n.Spare
                    && n.Role == NodeRole.Regular
                    && n.LeaseExpires > _clock()
                    && n.ControlEndpoint != null
                );
                // A move locates the grid's owner when it dispatches; a creation goes to the least loaded node.
                var node = nodes
                    .OrderBy(n => n.ProjectedLoad)
                    .ThenBy(n => n.Node, StringComparer.Ordinal)
                    .FirstOrDefault();
                if (node == null)
                    FailAdminOperation(
                        operation.OperationId,
                        "node_unavailable",
                        "No serving node is available for this station."
                    );
                else
                {
                    // Reserve a unique typed entity ID before dispatch. Nodes never consume this dedicated range.
                    long grid = update.Creates
                        ? (1L << 56) | AllocateEntityIdRange(node.Node, node.Epoch).Start
                        : update.GridId ?? 0;
                    _state.LobbyIntent = new(
                        operation.OperationId,
                        update,
                        grid,
                        node.Node,
                        node.Epoch,
                        _clock()
                    );
                }
            }
            Persist();
            Flush();
        }
    }

    internal LobbyIntent MarkLobbyDispatched(
        LobbyIntent intent,
        Admin.LobbyPosition[]? sites = null,
        bool converts = false
    )
    {
        lock (_lock)
        {
            if (_state.LobbyIntent != intent || intent.Dispatched)
                throw new RegistryConflictException("Lobby placement was already dispatched.");
            // The sites are durable before the node sees them, so a lost reply is matched against the same list.
            _state.LobbyIntent = intent with
            {
                Dispatched = true,
                Sites = intent.Update.Position == null ? sites : null,
                Converts = converts,
            };
            Persist();
            Flush();
            return _state.LobbyIntent;
        }
    }

    /// <summary>The reply stands at the explicit position or at one of the automatic candidates.</summary>
    private static bool AtLobbySite(LobbyNodeReply reply, LobbyIntent intent) =>
        intent.Update.Position is { } explicitSite
            ? AtLobbySite(reply, explicitSite)
            : intent.Sites?.Any(site => AtLobbySite(reply, site)) == true;

    private static bool AtLobbySite(LobbyNodeReply reply, Admin.LobbyPosition target)
    {
        double dx = reply.X - target.X,
            dy = reply.Y - target.Y,
            dz = reply.Z - target.Z;
        return dx * dx + dy * dy + dz * dz <= 1;
    }

    internal bool AcceptLobby(LobbyIntent intent, NodeRegistration node, LobbyNodeReply reply)
    {
        lock (_lock)
        {
            if (
                _state.LobbyIntent != intent
                || reply.Status != "ready"
                || (intent.Update.Moves && (!intent.Dispatched || !AtLobbySite(reply, intent)))
                || reply.GridEntityId <= 0
                || (intent.Grid != 0 && reply.GridEntityId != intent.Grid)
                || reply.Partition == 0
                || !double.IsFinite(reply.X)
                || !double.IsFinite(reply.Y)
                || !double.IsFinite(reply.Z)
                || !_state.Partitions.TryGetValue(reply.Partition, out var owner)
                || owner.Recovering
                || IsRetired(reply.Partition)
                || node.Quarantined.Contains(reply.Partition)
                || (
                    intent.Update.Partition is ulong initial
                    && LivePartition(initial, reply.GridEntityId) != reply.Partition
                )
                || owner.Node != node.Node
                || owner.Epoch != node.Epoch
                || owner.Generation != reply.Generation
                || owner.LeaseExpires <= _clock()
                || _state.OfflinePartitions.ContainsKey(reply.Partition)
            )
                return false;
            var previous = _state.LobbyAnchor;
            bool sameGrid = previous?.GridId == reply.GridEntityId;
            bool relocated =
                intent.Update.Moves || (sameGrid && !AtLobbySite(reply, previous!.Position));
            // Every lobbyPartition=v1 placement waits until the node reports the station alone in its partition.
            _state.LobbyAnchor = new(
                reply.GridEntityId,
                reply.Partition,
                reply.Name ?? "",
                new(reply.X, reply.Y, reply.Z)
            )
            {
                MoveRevision =
                    relocated ? _state.LobbyRevision + 1
                    : sameGrid ? previous!.MoveRevision
                    : 0,
                Dedicated = true,
            };
            _state.LobbyRevision++;
            _state.LobbyIntent = null;
            var result = new Dictionary<string, string>
            {
                ["gridId"] = reply.GridEntityId.ToString(CultureInfo.InvariantCulture),
                ["partition"] = reply.Partition.ToString(CultureInfo.InvariantCulture),
                ["revision"] = _state.LobbyRevision.ToString(CultureInfo.InvariantCulture),
                ["x"] = reply.X.ToString("R", CultureInfo.InvariantCulture),
                ["y"] = reply.Y.ToString("R", CultureInfo.InvariantCulture),
                ["z"] = reply.Z.ToString("R", CultureInfo.InvariantCulture),
                ["converted"] = intent.Converts ? "true" : "false",
            };
            // lobbySpawn=v1: setting the lobby never fails over its landing; the result reports it and warns.
            reply.Spawn?.WriteTo(result);
            CompleteAdminOperation(intent.Operation, result);
            Persist();
            Flush();
            return true;
        }
    }

    internal void RejectLobby(LobbyIntent intent, string code, string reason)
    {
        lock (_lock)
        {
            if (_state.LobbyIntent != intent)
                return;
            _state.LobbyIntent = null;
            FailAdminOperation(intent.Operation, code, reason);
            Persist();
            Flush();
        }
    }

    /// <summary>
    /// The partition in lobby mode: the live partition holding a dedicated lobby station, or 0. Lobby mode keeps the
    /// partition online and out of balance migrations; a replaced lobby's partition becomes ordinary again.
    /// </summary>
    internal ulong LobbyPartition()
    {
        lock (_lock)
            return LobbyPartitionLocked();
    }

    /// <summary>lobbyUnit=v1: the unit in lobby mode, the one holding a dedicated lobby station, or 0.</summary>
    internal long LobbyUnit()
    {
        lock (_lock)
            return
                _state.LobbyAnchor is { Dedicated: true, Unit: > 0 } anchor
                && _state.Units.ContainsKey(anchor.Unit)
                ? anchor.Unit
                : 0;
    }

    private ulong LobbyPartitionLocked() =>
        _state.LobbyAnchor is { Dedicated: true } anchor
            ? LivePartition(anchor.Partition, anchor.GridId)
            : 0;

    /// <summary>The offline partition whose members at the freeze include <paramref name="grid"/>, or null.</summary>
    internal ulong? OfflinePartitionHolding(long grid)
    {
        lock (_lock)
            return _state
                .OfflinePartitions.Values.Where(row =>
                    row.Members.Contains(grid) || row.Grids?.Any(g => g.Id == grid) == true
                )
                .Select(row => (ulong?)row.Partition)
                .FirstOrDefault();
    }

    /// <summary>
    /// Every live partition has a serving owner, so a grid no node owns is in none of them. A partition in recovery or
    /// with an expired lease may still hold the grid.
    /// </summary>
    internal bool LivePartitionsServed()
    {
        lock (_lock)
        {
            var now = _clock();
            return _state.Partitions.Values.All(owner =>
                IsRetired(owner.Partition)
                || _state.OfflinePartitions.ContainsKey(owner.Partition)
                || (owner.Node != null && !owner.Recovering && owner.LeaseExpires > now)
            );
        }
    }

    /// <summary>The located owner is the registry's current owner of that partition generation.</summary>
    internal bool OwnsLobbyGrid(NodeRegistration node, LobbyNodeReply located)
    {
        lock (_lock)
            return _state.Partitions.TryGetValue(located.Partition, out var owner)
                && !owner.Recovering
                && !IsRetired(located.Partition)
                && !_state.OfflinePartitions.ContainsKey(located.Partition)
                && owner.Node == node.Node
                && owner.Epoch == node.Epoch
                && owner.Generation == located.Generation
                && owner.LeaseExpires > _clock()
                && !node.Quarantined.Contains(located.Partition);
    }
}

internal sealed partial class DirectGateway
{
    private void AdminSetLobby(HttpListenerContext context, AdminActor actor)
    {
        if (!RequireManage(context, actor, "lobby-set"))
            return;
        // JSON escaping can consume six bytes per input character. Bound chunked requests as well.
        const int max = Admin.LobbyUpdate.MaxBlueprintBytes * 6 + 4096;
        using var body = new MemoryStream();
        var chunk = new byte[16384];
        int count;
        while ((count = context.Request.InputStream.Read(chunk)) > 0)
        {
            if (body.Length + count > max)
            {
                WriteAdminError(
                    context,
                    413,
                    "lobby_request_too_large",
                    "Lobby blueprint exceeds the upload limit."
                );
                return;
            }
            body.Write(chunk, 0, count);
        }
        Admin.LobbyUpdate? update;
        try
        {
            update = JsonSerializer.Deserialize<Admin.LobbyUpdate>(
                body.GetBuffer().AsSpan(0, (int)body.Length),
                AdminJson
            );
        }
        catch (JsonException)
        {
            update = null;
        }
        if (update == null || update.ValidationError() != null)
        {
            WriteAdminError(
                context,
                400,
                "invalid_lobby",
                update?.ValidationError() ?? "Invalid lobby request."
            );
            return;
        }
        // The lobbyMove=v1 form names the observed partition. The Gateway locates the grid itself.
        update = update with
        {
            Partition = null,
        };
        string hash = Convert.ToHexString(
            SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(update, AdminJson))
        );
        var record = BeginMutation(context, actor, "lobby-set", hash, null, out _);
        if (record == null)
            return;
        _registry!.ReserveLobby(record, update);
        WriteOperation(context, record);
    }

    /// <summary><c>GET /lobby/site</c>: the site an automatically placed lobby would take now.</summary>
    private Admin.LobbySite PreviewLobbySite()
    {
        if (LobbyObstacles() is not { } obstacles)
            return new(
                null,
                "Not every partition could be accounted for. Try again when every node is serving."
            );
        var sites = LobbySiteCandidates(obstacles);
        if (sites.Length == 0)
            return new(null, NoClearLobbySite);
        var node = LobbyNodes().OrderBy(n => n.Node, StringComparer.Ordinal).FirstOrDefault();
        if (node == null)
            return new(null, "No serving node is available to check the site.");
        try
        {
            var probe = new LobbyIntent(
                "preview",
                new(0),
                0,
                node.Node,
                node.Epoch,
                DateTimeOffset.UtcNow,
                Sites: sites
            );
            var reply = LobbyNodeRequest(node, probe, "probe", 0).GetAwaiter().GetResult();
            return reply.Status == "ready"
                ? new(new(reply.X, reply.Y, reply.Z))
                : new(
                    null,
                    reply.Status == "invalid" ? OutdatedNode : reply.Reason ?? NoClearLobbySite
                );
        }
        catch (Exception error)
            when (error
                    is HttpRequestException
                        or TaskCanceledException
                        or JsonException
                        or InvalidDataException
            )
        {
            return new(null, "The game node did not answer the site check.");
        }
    }

    private const string OutdatedNode =
        "A game node does not support dedicated lobby partitions. Update the game nodes.";
    private const string NoClearLobbySite =
        "No site in the world is clear of every partition by more than 101 km and free of world entities.";

    private async Task<LobbyNodeReply> LobbyNodeRequest(
        NodeRegistration node,
        LobbyIntent intent,
        string mode,
        ulong partition,
        long generation = 0
    )
    {
        var pos = intent.Update.Position;
        var request = new
        {
            mode,
            node = node.Node,
            epoch = node.Epoch,
            gridEntityId = intent.Grid,
            partition,
            generation,
            x = pos?.X ?? 0,
            y = pos?.Y ?? 0,
            z = pos?.Z ?? 0,
            blueprint = mode == "create"
                ? Convert.ToBase64String(Encoding.UTF8.GetBytes(intent.Update.BlueprintXml!))
                : null,
            sites = pos == null
                ? intent.Sites?.Select(site => new[] { site.X, site.Y, site.Z }).ToArray()
                : null,
            dedicated = true,
        };
        return await SendLobbyRequest(node.ControlEndpoint!, request);
    }

    private async Task<LobbyNodeReply> SendLobbyRequest(string control, object request)
    {
        string url = ClusterUrl(StripScheme(control), "lobby-anchor");
        // HttpListener requires a known length for this endpoint.
        using var content = new ByteArrayContent(
            JsonSerializer.SerializeToUtf8Bytes(request, AdminJson)
        );
        content.Headers.ContentType = new("application/json");
        using var response = await _http.PostAsync(url, content);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<LobbyNodeReply>()
            ?? throw new InvalidDataException("Empty lobby response");
    }

    // A lobby station fits within 1 km of its anchor; reserve another 100 km around it.
    private const double LobbyClearanceMetres = 101_000;

    /// <summary>
    /// The spheres of every live and offline partition, or null when one is unaccounted for: a station asleep on
    /// another host still needs its clearance.
    /// </summary>
    private PartitionSphere[]? LobbyObstacles()
    {
        var nodes = _registry!
            .Nodes()
            .Where(n =>
                n.Role == NodeRole.Regular
                && n.Serving
                && n.State is NodeState.Active or NodeState.Closed
                && n.LeaseExpires > DateTimeOffset.UtcNow
            )
            .ToArray();
        var seen = new HashSet<ulong>();
        var spheres = new List<PartitionSphere>();
        foreach (var node in nodes)
        {
            if (node.ControlEndpoint == null)
                return null;
            foreach (var part in GetPartitions(StripScheme(node.ControlEndpoint)).Partitions)
            {
                spheres.Add(part.Sphere);
                seen.Add(part.Id);
            }
        }
        foreach (var row in _registry.OfflineGeometry())
        {
            spheres.Add(new(row.X, row.Y, row.Z, row.Radius));
            seen.Add(row.Partition);
        }
        return _registry.AdminPartitions().All(p => p.Retired || seen.Contains(p.Partition))
            ? [.. spheres]
            : null;
    }

    private static bool ClearLobbySite(
        Admin.LobbyPosition position,
        IEnumerable<PartitionSphere> obstacles
    )
    {
        var site = new PartitionSphere(position.X, position.Y, position.Z, LobbyClearanceMetres);
        return obstacles.All(part => SphereGap(site, part) > 0);
    }

    // The automatic search: 26 lattice directions from the world origin, at the origin and at doubling radii.
    private static readonly double[] LobbySiteRadii =
    [
        0,
        .. Enumerable.Range(0, 12).Select(k => 150_000d * (1 << k)),
    ];
    private static readonly (int X, int Y, int Z)[] LobbySiteDirections =
    [
        .. (
            from x in new[] { 1, -1, 0 }
            from y in new[] { 1, -1, 0 }
            from z in new[] { 1, -1, 0 }
            where (x, y, z) != (0, 0, 0)
            select (x, y, z)
        ).OrderBy(d => Math.Abs(d.x) + Math.Abs(d.y) + Math.Abs(d.z)),
    ];
    internal const int MaxLobbySites = 32;

    /// <summary>
    /// Deterministic lobby candidates: the origin, then the 6 axis, 12 edge and 8 corner directions at 150 km, 300 km,
    /// 600 km and so on to 307,200 km, nearest first and each ring in a fixed direction order, kept when the 1 km station
    /// with 100 km of separation clears every partition. The node takes the first one inside the world and free of
    /// entities. Identical partition geometry gives an identical list, and the list is persisted before dispatch.
    /// </summary>
    internal static Admin.LobbyPosition[] LobbySiteCandidates(
        IReadOnlyCollection<PartitionSphere> obstacles
    )
    {
        var sites = new List<Admin.LobbyPosition>();
        foreach (double radius in LobbySiteRadii)
        foreach (var d in radius == 0 ? LobbySiteDirections.Take(1) : LobbySiteDirections)
        {
            double scale = radius == 0 ? 0 : radius / Math.Sqrt(d.X * d.X + d.Y * d.Y + d.Z * d.Z);
            // Whole metres keep the wire form and the 1 m confirmation match exact.
            var site = new Admin.LobbyPosition(
                Math.Round(d.X * scale),
                Math.Round(d.Y * scale),
                Math.Round(d.Z * scale)
            );
            if (ClearLobbySite(site, obstacles))
                sites.Add(site);
            if (sites.Count == MaxLobbySites)
                return [.. sites];
        }
        return [.. sites];
    }

    private NodeRegistration[] LobbyNodes() =>
        _registry!
            .Nodes()
            .Where(n =>
                n.Role == NodeRole.Regular
                && n.Serving
                && n.ControlEndpoint != null
                && n.State == NodeState.Active
                && n.LeaseExpires > DateTimeOffset.UtcNow
            )
            .ToArray();

    private async Task RunLobbyWorker()
    {
        while (_running)
        {
            var intent = _registry?.PendingLobby;
            try
            {
                if (intent != null)
                    await ReconcileLobby(intent);
                KeepLobbyAwake();
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(
                    "Lobby reconciliation: " + SecretRedactor.Redact(error.Message)
                );
            }
            await Task.Delay(TimeSpan.FromSeconds(intent == null ? 3 : 2));
        }
    }

    /// <summary>Lobby mode: a dedicated lobby partition found offline (a cluster stop, a refused rotation) is loaded again.</summary>
    private void KeepLobbyAwake()
    {
        var registry = _registry!;
        ulong lobby = registry.LobbyPartition();
        if (lobby != 0 && !registry.ShuttingDown && registry.IsOffline(lobby))
            registry.RequestOfflineLoad(lobby, null, "lobby");
    }

    /// <summary>The node that owns the grid now, or why there is none.</summary>
    private async Task<(
        NodeRegistration? Node,
        LobbyNodeReply? Located,
        string? Code,
        string? Reason
    )> LocateLobbyGrid(LobbyIntent intent, NodeRegistration[] nodes)
    {
        var registry = _registry!;
        bool uncertain = false;
        foreach (var node in nodes)
        {
            LobbyNodeReply reply;
            try
            {
                reply = await LobbyNodeRequest(node, intent, "locate", 0);
            }
            catch (Exception error)
                when (error
                        is HttpRequestException
                            or TaskCanceledException
                            or JsonException
                            or InvalidDataException
                )
            {
                uncertain = true;
                continue;
            }
            if (reply.Status == "invalid")
                return (null, null, "node_outdated", OutdatedNode);
            if (reply.Status == "owned" && registry.OwnsLobbyGrid(node, reply))
                return (node, reply, null, null);
            // Busy, or an owner the registry has not confirmed yet: a handover is settling.
            if (reply.Status != "missing")
                uncertain = true;
        }
        if (registry.OfflinePartitionHolding(intent.Grid) is ulong offline)
            return (
                null,
                null,
                "grid_offline",
                $"Grid {intent.Grid} is in offline partition {offline}. Bring that partition online, then try again."
            );
        if (uncertain || !registry.LivePartitionsServed() || nodes.Length == 0)
            return (null, null, null, null);
        return (
            null,
            null,
            "grid_not_found",
            $"Grid {intent.Grid} is not on any serving node or in an offline partition. Refresh the entity list and select it again."
        );
    }

    private async Task ReconcileLobby(LobbyIntent intent)
    {
        var registry = _registry!;
        var nodes = LobbyNodes();
        if (DateTimeOffset.UtcNow - intent.Started > TimeSpan.FromMinutes(5))
        {
            string reason =
                intent.Dispatched
                    ? $"Could not confirm placement of grid {intent.Grid}. Inspect it before trying again."
                : intent.Update.Moves
                    ? $"Could not reach the serving owner of grid {intent.Grid} before the operation timed out."
                : "Could not reach a serving owner before the operation timed out.";
            registry.RejectLobby(
                intent,
                intent.Dispatched ? "placement_unconfirmed" : "owner_unavailable",
                reason
            );
            return;
        }
        // A lost reply can follow a successful move or creation. Inspect by identity across
        // partition splits and handovers. Never dispatch the mutation a second time.
        if (intent.Dispatched)
        {
            foreach (var node in nodes)
            {
                try
                {
                    var seen = await LobbyNodeRequest(node, intent, "inspect", 0);
                    if (seen.Status == "ready" && registry.AcceptLobby(intent, node, seen))
                        return;
                }
                catch (Exception error)
                    when (error
                            is HttpRequestException
                                or TaskCanceledException
                                or JsonException
                                or InvalidDataException
                    )
                {
                    // An unavailable peer must not prevent inspection of the node holding the station.
                    Console.Error.WriteLine(
                        $"Lobby inspection on {node.Node}: " + SecretRedactor.Redact(error.Message)
                    );
                }
            }
            return;
        }

        // An in-place adoption accepted by an older Gateway must not turn into a relocation after an upgrade.
        if (
            intent.Update.Moves
            && intent.Update.Partition != null
            && intent.Update.Position == null
        )
        {
            registry.RejectLobby(intent, "invalid_lobby", Admin.LobbyUpdate.InPlaceUnsupported);
            return;
        }
        ulong partition = 0;
        long generation = 0;
        bool converts = false;
        NodeRegistration? destination;
        if (intent.Update.Moves)
        {
            var (owner, located, code, failure) = await LocateLobbyGrid(intent, nodes);
            if (code != null)
            {
                registry.RejectLobby(intent, code, failure!);
                return;
            }
            if (owner == null || located == null)
                return;
            destination = owner;
            partition = located.Partition;
            generation = located.Generation;
            converts = !located.Static;
        }
        else
            destination = nodes.FirstOrDefault(n =>
                n.Node == intent.Node && n.Epoch == intent.Epoch
            );

        if (destination == null || registry.ShuttingDown)
            return;
        var obstacles = LobbyObstacles();
        Admin.LobbyPosition[]? sites = null;
        if (intent.Update.Position is { } explicitSite)
        {
            if (obstacles == null || !ClearLobbySite(explicitSite, obstacles))
            {
                registry.RejectLobby(
                    intent,
                    "lobby_site_unavailable",
                    "Choose an empty remote position at least 101 km from other partition bounds, with all partitions accounted for."
                );
                return;
            }
        }
        else
        {
            sites = obstacles == null ? [] : LobbySiteCandidates(obstacles);
            if (sites.Length == 0)
            {
                registry.RejectLobby(
                    intent,
                    "lobby_site_unavailable",
                    obstacles == null
                        ? "Not every partition could be accounted for. Try again when every node is serving."
                        : NoClearLobbySite
                );
                return;
            }
        }
        // An older node ignores the candidates and would build at its default position. It refuses the probe mode.
        if (
            sites != null
            && !intent.Update.Moves
            && (
                await LobbyNodeRequest(destination, intent with { Sites = sites }, "probe", 0)
            ).Status == "invalid"
        )
        {
            registry.RejectLobby(intent, "node_outdated", OutdatedNode);
            return;
        }
        intent = registry.MarkLobbyDispatched(intent, sites, converts);
        var result = await LobbyNodeRequest(
            destination,
            intent,
            intent.Update.Moves ? "move" : "create",
            partition,
            generation
        );
        if (result.Status == "ready")
            registry.AcceptLobby(intent, destination, result);
        else if (result.Status is "invalid" or "conflict" or "missing")
            registry.RejectLobby(
                intent,
                intent.Update.Moves ? "lobby_move_refused" : "lobby_creation_refused",
                result.Reason ?? "Station placement was refused."
            );
    }
}
