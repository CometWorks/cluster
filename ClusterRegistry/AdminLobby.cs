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
    // Fixed before dispatch: the automatic candidates in order (null with an explicit position), and whether the
    // located grid was a ship the move converts.
    Admin.LobbyPosition[]? Sites = null,
    bool Converts = false
);

internal sealed record LobbyNodeReply(
    string Status,
    long GridEntityId,
    string? Name,
    double X,
    double Y,
    double Z,
    string? Reason,
    bool Static = false,
    Admin.LobbySpawn? Spawn = null,
    // lobbyUnit=v1: the unit that holds the grid and its unit epoch on the answering node (0 while the grid waits for
    // its unit), and the stamp the node took when it placed the station there, which the unit's save must be newer than.
    long Unit = 0,
    long UnitEpoch = 0,
    long MoveStamp = 0
);

internal sealed record GuestHomeProbe(
    ClientRoute Route,
    string Control,
    CharacterHome Home,
    long PlacementEntity,
    // lobbyUnit=v1: the unit a body in a character unit is aboard and that unit's epoch (0 for a body alone).
    long Unit = 0,
    long UnitEpoch = 0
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
            // lobbyUnit=v1: the owner and state come from the unit's row. An anchor that names no unit is a station a
            // Gateway placed into a partition before the conversion; until the lobby tracker finds its unit it has no
            // owner.
            var row = anchor.Unit > 0 ? _state.Units.GetValueOrDefault(anchor.Unit) : null;
            var simulating = row == null ? null : LobbyUnitNode(row);
            return new(
                _state.LobbyRevision,
                anchor,
                simulating?.Node,
                simulating != null ? "assigned"
                    : row?.Offline == true ? "offline"
                    : "unavailable",
                _state.LobbyIntent?.Operation,
                simulating != null ? LobbySpawnOf(simulating, anchor) : null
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
            var (anchor, node, landing) = ready;
            try
            {
                return (anchor, UnitLobbyRoute(client, node), landing);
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

    // Under _lock. The station is ready only while its unit is not being handed over.
    private (
        Admin.LobbyAnchor Anchor,
        NodeRegistration Node,
        Admin.LobbyPosition Landing
    )? ReadyLobbyLanding()
    {
        if (_state.LobbyAnchor is not { } anchor || !WorldAuthorityLive())
            return null;
        NodeRegistration? node =
            anchor.Unit > 0 && _state.Units.GetValueOrDefault(anchor.Unit) is { Grant: null } row
                ? LobbyUnitNode(row)
                : null;
        if (
            node == null
            || !LobbyNodeReady(node, anchor.GridId)
            || node.AccessLobby?.Landing is not { } landing
            || !double.IsFinite(landing.X)
            || !double.IsFinite(landing.Y)
            || !double.IsFinite(landing.Z)
        )
            return null;
        return (anchor, node, landing);
    }

    /// <summary>lobbyUnit=v1, under _lock: the registration of the node that simulates <paramref name="row"/> now, or
    /// null when the unit is offline or its owner is lost or out of lease.</summary>
    private NodeRegistration? LobbyUnitNode(UnitRow row) =>
        !row.Offline
        && !UnitNodeLost(row.Owner)
        && _state.Nodes.TryGetValue(row.Owner.Node, out var node)
        && node.LeaseExpires > _clock()
            ? node
            : null;

    /// <summary>lobbyUnit=v1, under _lock: a guest joins the node that simulates the lobby unit; the route names the
    /// node alone.</summary>
    private ClientRoute UnitLobbyRoute(ulong client, NodeRegistration node) =>
        ManagedNodeReady(node)
            ? new ClientRoute(client, node.Node, node.Epoch, node.Endpoint)
            : throw new RegistryBusyException(
                $"Client {client} lobby node {node.Node} is not serving yet ({node.State})"
            );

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

    internal (ClientRoute Route, bool AwaitCharacter)? ResolveAccessLobbyJoin(
        ulong client,
        ClientRoute lobbyRoute,
        long grid,
        Func<GuestHomeProbe, bool?> hasLivingBody
    )
    {
        lock (_lock)
        {
            // lobbyUnit=v1 (SE-2945): a character unit row names the body; nothing else does.
            if (_state.CharacterUnits.TryGetValue(client, out var body))
                return ResolveUnitGuestJoin(client, lobbyRoute, grid, body, hasLivingBody);
            return (lobbyRoute, false);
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
                || !double.IsFinite(reply.X)
                || !double.IsFinite(reply.Y)
                || !double.IsFinite(reply.Z)
                // lobbyUnit=v1: the station's unit, simulated by this node at the reply's epoch, with a save newer
                // than the placement.
                || reply.Unit <= 0
                || !OwnsLobbyUnit(node, reply, saved: true)
            )
                return false;
            var previous = _state.LobbyAnchor;
            bool sameGrid = previous?.GridId == reply.GridEntityId;
            bool relocated =
                intent.Update.Moves || (sameGrid && !AtLobbySite(reply, previous!.Position));
            // Every placement waits until the node reports the station alone in its unit.
            _state.LobbyAnchor = new(
                reply.GridEntityId,
                0, // wire: Quasar reads anchor.partition until SE-2957
                reply.Name ?? "",
                new(reply.X, reply.Y, reply.Z)
            )
            {
                MoveRevision =
                    relocated ? _state.LobbyRevision + 1
                    : sameGrid ? previous!.MoveRevision
                    : 0,
                Dedicated = true,
                Unit = reply.Unit,
            };
            _state.LobbyRevision++;
            _state.LobbyIntent = null;
            var result = new Dictionary<string, string>
            {
                ["gridId"] = reply.GridEntityId.ToString(CultureInfo.InvariantCulture),
                ["partition"] = "0", // wire: the operation result kept its partition key
                ["unit"] = reply.Unit.ToString(CultureInfo.InvariantCulture),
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

    /// <summary>
    /// lobbyUnit=v1, under _lock: the reply's unit is online, simulated by this node incarnation at the reply's unit
    /// epoch, and neither handed over nor unloaded. With <paramref name="saved"/>, its newest save is also newer than
    /// the stamp the node took when it placed the station, so a restart resumes the station at its new site.
    /// </summary>
    private bool OwnsLobbyUnit(NodeRegistration node, LobbyNodeReply reply, bool saved) =>
        _state.Units.TryGetValue(reply.Unit, out var row)
        && !row.Offline
        && row.Grant == null
        && row.Unload == 0
        && row.Owner == new UnitNode(node.Node, node.Epoch)
        && row.Epoch == reply.UnitEpoch
        && !UnitNodeLost(row.Owner)
        && _state.Nodes.TryGetValue(node.Node, out var live)
        && live.LeaseExpires > _clock()
        && (
            !saved
            || _state.UnitSaves.TryGetValue(reply.Unit, out var save)
                && save.Stamp > reply.MoveStamp
        );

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

    /// <summary>
    /// lobbyUnit=v1: the offline unit that holds <paramref name="grid"/>, or null. The Registry keeps no grid list of a
    /// unit, so it knows the unit named after the grid, the lobby station's recorded unit and any unit whose respawn
    /// points sit on the grid. A grid of another offline unit stays unknown here.
    /// </summary>
    internal long? OfflineUnitHolding(long grid)
    {
        lock (_lock)
            return _state
                .Units.Values.Where(row =>
                    row.Offline
                    && (
                        row.Unit == grid
                        || _state.LobbyAnchor is { } anchor
                            && anchor.GridId == grid
                            && anchor.Unit == row.Unit
                        || RespawnGrids(row).Contains(grid)
                    )
                )
                .OrderBy(row => row.Unit != grid)
                .Select(row => (long?)row.Unit)
                .FirstOrDefault();
    }

    private static IEnumerable<long> RespawnGrids(UnitRow row)
    {
        if (row.RespawnPoints is not { Length: > 2 } points)
            return [];
        try
        {
            return
                System.Text.Json.Nodes.JsonNode.Parse(points)
                    is System.Text.Json.Nodes.JsonArray all
                ? [.. all.Select(GridOf)]
                : [];
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return [];
        }
    }

    /// <summary>lobbyUnit=v1: whether the registry holds any offline unit, which may hold a grid it cannot name.</summary>
    internal bool HasOfflineUnits()
    {
        lock (_lock)
            return _state.Units.Values.Any(row => row.Offline);
    }

    /// <summary>
    /// lobbyUnit=v1: every online unit has a live owner and no handover pending, so a grid no node simulates is in none
    /// of them.
    /// </summary>
    internal bool LiveUnitsServed()
    {
        lock (_lock)
            return _state.Units.Values.All(row =>
                row.Offline || (row.Grant == null && LobbyUnitNode(row) != null)
            );
    }

    /// <summary>
    /// lobbyUnit=v1: the lobby station now sits in <paramref name="unit"/>, after a merge, a split or a conversion of
    /// the world into units; lobby mode follows it. The revision stays: the binding is the station, which did not
    /// change. False when the anchor names another grid or already this unit, or the unit has no row.
    /// </summary>
    internal bool FollowLobbyUnit(long grid, long unit)
    {
        lock (_lock)
        {
            if (
                _state.LobbyAnchor is not { Dedicated: true } anchor
                || anchor.GridId != grid
                || anchor.Unit == unit
                || unit <= 0
                || !_state.Units.ContainsKey(unit)
            )
                return false;
            Console.WriteLine(
                $"Lobby station {grid}: now in unit {unit}"
                    + (anchor.Unit > 0 ? $" (was unit {anchor.Unit})" : "")
            );
            _state.LobbyAnchor = anchor with { Partition = 0, Unit = unit };
            Persist();
            Flush();
            return true;
        }
    }

    /// <summary>
    /// lobbyUnit=v1: the spheres of every unit for the lobby site search, the measured place of an online unit and the
    /// parked sphere of an offline one, or null when an online unit has no recent place.
    /// </summary>
    internal PartitionSphere[]? UnitObstacles()
    {
        var spheres = new List<PartitionSphere>();
        foreach (var view in UnitViews())
        {
            if (view.Place is { } place)
                spheres.Add(new(place.X, place.Y, place.Z, place.Radius));
            else if (view.Row.Offline && view.Row.Sphere is [var x, var y, var z, var r])
                spheres.Add(new(x, y, z, r));
            else if (!view.Row.Offline)
                return null;
        }
        return [.. spheres];
    }

    /// <summary>lobbyUnit=v1: the located owner is the node that simulates the grid's unit at the located unit
    /// epoch.</summary>
    internal bool OwnsLobbyGrid(NodeRegistration node, LobbyNodeReply located)
    {
        lock (_lock)
            return located.Unit > 0 && OwnsLobbyUnit(node, located, saved: false);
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
        // wire: the lobbyMove=v1 form names the observed partition; the Gateway ignores it and locates the grid itself.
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
                "Not every unit could be accounted for. Try again when every node is serving."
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
            var reply = LobbyNodeRequest(node, probe, "probe").GetAwaiter().GetResult();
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
        "A game node does not support dedicated lobby stations. Update the game nodes.";
    private const string NoClearLobbySite =
        "No site in the world is clear of every unit by more than 101 km and free of world entities.";

    private async Task<LobbyNodeReply> LobbyNodeRequest(
        NodeRegistration node,
        LobbyIntent intent,
        string mode,
        long unit = 0,
        long unitEpoch = 0
    )
    {
        var pos = intent.Update.Position;
        var request = new
        {
            mode,
            node = node.Node,
            epoch = node.Epoch,
            gridEntityId = intent.Grid,
            // lobbyUnit=v1: a move of a unit grid names the unit and the epoch it was located at.
            unit,
            unitEpoch,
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

    /// <summary>The spheres of every unit, or null when one is unaccounted for: a station asleep on another host still
    /// needs its clearance.</summary>
    private PartitionSphere[]? LobbyObstacles() => _registry!.UnitObstacles();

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
    /// with 100 km of separation clears every unit. The node takes the first one inside the world and free of
    /// entities. Identical unit geometry gives an identical list, and the list is persisted before dispatch.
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
                else
                    await TrackLobbyUnit();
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

    /// <summary>Lobby mode: a dedicated lobby unit found offline (a cluster stop, a refused rotation) is
    /// loaded again, a unit on the node its lobby pin names.</summary>
    internal void KeepLobbyAwake()
    {
        var registry = _registry!;
        if (registry.ShuttingDown)
            return;
        long unit = registry.LobbyUnit();
        if (
            unit == 0
            || registry.UnitOwner(unit) is not { Offline: true }
            || LobbyPinOf(unit) is not { Length: > 0 } node
        )
            return;
        try
        {
            registry.LoadUnit(unit, node);
            Console.WriteLine($"Lobby unit {unit}: loaded on {node}");
        }
        catch (RegistryConflictException error)
        {
            Console.WriteLine($"Lobby unit {unit}: not loaded yet ({error.Message})");
        }
    }

    /// <summary>
    /// lobbyUnit=v1, lobby mode for unit placement (<see cref="PinOf"/>): the lobby unit stays on the node that
    /// simulates it while that node serves, is not spare and does not retire; otherwise it goes to the first such node by
    /// name. Placement then never unloads it and never moves it for players or load. Null for any other unit.
    /// </summary>
    internal string? LobbyPinOf(long unit)
    {
        GatewayRegistry? registry = _registry;
        if (
            registry == null
            || unit == 0
            || registry.LobbyUnit() != unit
            || registry.UnitOwner(unit) is not { } row
        )
            return null;
        HashSet<string> retiring = [.. registry.RetiringNodes()];
        return LobbyPin(
            row,
            [
                .. LobbyNodes()
                    .Where(n => !n.Spare && !retiring.Contains(n.Node))
                    .Select(n => n.Node)
                    .Order(StringComparer.Ordinal),
            ]
        );
    }

    /// <summary>The lobby unit's pin among <paramref name="nodes"/>: its owner while listed, else the first listed;
    /// with none listed, its owner, so placement leaves it as it is.</summary>
    internal static string LobbyPin(UnitRow row, IReadOnlyList<string> nodes) =>
        !row.Offline && nodes.Contains(row.Owner.Node) ? row.Owner.Node
        : nodes.Count > 0 ? nodes[0]
        : row.Owner.Node;

    private DateTime _lobbyUnitTracked;

    /// <summary>
    /// lobbyUnit=v1: every 10 s, asks where the lobby station is when its unit may have changed: a ship docked to it
    /// (a merge), undocked (a split), or the world was converted into units. The node that simulates the anchor's unit
    /// is asked; every serving node when the anchor names no unit or its unit row ended.
    /// </summary>
    private async Task TrackLobbyUnit()
    {
        var registry = _registry!;
        if (
            registry.LobbyStatus().Anchor is not { Dedicated: true } anchor
            || DateTime.UtcNow - _lobbyUnitTracked < TimeSpan.FromSeconds(10)
        )
            return;
        _lobbyUnitTracked = DateTime.UtcNow;
        if (registry.OfflineUnitHolding(anchor.GridId) is long offline)
        {
            registry.FollowLobbyUnit(anchor.GridId, offline);
            return;
        }
        UnitRow? row = anchor.Unit > 0 ? registry.UnitOwner(anchor.Unit) : null;
        if (anchor.Unit == 0 && registry.Units().Length == 0)
            return;
        var probe = new LobbyIntent("track", new(0), anchor.GridId, "", 0, DateTimeOffset.UtcNow);
        foreach (
            var node in LobbyNodes()
                .Where(n => row is not { Offline: false } || n.Node == row.Owner.Node)
        )
        {
            try
            {
                var located = await LobbyNodeRequest(node, probe, "locate");
                if (located.Status == "owned" && registry.OwnsLobbyGrid(node, located))
                {
                    if (located.Unit > 0)
                        registry.FollowLobbyUnit(anchor.GridId, located.Unit);
                    return;
                }
            }
            catch (Exception error)
                when (error
                        is HttpRequestException
                            or TaskCanceledException
                            or JsonException
                            or InvalidDataException
                )
            {
                // The next pass asks again.
            }
        }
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
                reply = await LobbyNodeRequest(node, intent, "locate");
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
            // Busy, or an owner the registry has not confirmed yet: a unit is changing owner.
            if (reply.Status != "missing")
                uncertain = true;
        }
        if (registry.OfflineUnitHolding(intent.Grid) is long offlineUnit)
            return (
                null,
                null,
                "grid_offline",
                $"Grid {intent.Grid} is in offline unit {offlineUnit}. Bring that unit online (for example by visiting it), then try again."
            );
        if (uncertain || !registry.LiveUnitsServed() || nodes.Length == 0)
            return (null, null, null, null);
        return (
            null,
            null,
            "grid_not_found",
            $"Grid {intent.Grid} is not on any serving node."
                + (
                    registry.HasOfflineUnits()
                        ? " If it is in an offline unit, bring that unit online first."
                        : ""
                )
                + " Refresh the entity list and select it again."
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
        // unit merges, splits and owner changes. Never dispatch the mutation a second time.
        if (intent.Dispatched)
        {
            foreach (var node in nodes)
            {
                try
                {
                    var seen = await LobbyNodeRequest(node, intent, "inspect");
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

        long unit = 0,
            unitEpoch = 0;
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
            unit = located.Unit;
            unitEpoch = located.UnitEpoch;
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
                    "Choose an empty remote position at least 101 km from other unit bounds, with all units accounted for."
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
                        ? "Not every unit could be accounted for. Try again when every node is serving."
                        : NoClearLobbySite
                );
                return;
            }
        }
        // An older node ignores the candidates and would build at its default position. It refuses the probe mode.
        if (
            sites != null
            && !intent.Update.Moves
            && (await LobbyNodeRequest(destination, intent with { Sites = sites }, "probe")).Status
                == "invalid"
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
            unit,
            unitEpoch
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
