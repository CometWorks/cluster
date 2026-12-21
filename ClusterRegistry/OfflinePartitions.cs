using System.Net;
using System.Text.Json.Serialization;

namespace ClusterRegistry;

/// <summary>
/// T-0193 offline partitions (Plan/Partitioning.md §3.6): a partition with no online player in or near
/// it, whose content is not moving, is taken OFFLINE - its owner writes a Final save, the registry row
/// becomes unowned and an <see cref="OfflinePartition"/> proxy row records where it is and what it
/// broadcast. No node hosts it. It comes back through the ordinary recovery claim, but only on demand:
/// a player or another partition approaching it (the gateway's wake pass and the World Authority's
/// player pass), a respawn at one of its medical rooms, or a join whose character home is inside it.
///
/// THE CONTENT IS NEVER AT RISK FROM THIS STATE. An offline partition is exactly an unowned partition
/// whose newest catalogued save is a Final: retention keeps a partition's newest saves and everything
/// its recovery cover names, replication keeps two holders of every save, and a clean shutdown already
/// treats an unowned partition's newest save as its state. What the offline row changes is only WHO may
/// claim it: the generic recovery auto-pick never does (that would reload the whole sleeping world on
/// every rotation), a directed load does. If the row is ever lost - a registry rebuilt from disk scans -
/// the partition is simply an unowned partition again and generic recovery loads it: no content is lost
/// either way.
/// </summary>
internal sealed class OfflinePartition
{
    public ulong Partition { get; set; }

    /// <summary>The Final save the partition went offline with - its whole state.</summary>
    public SaveId Save { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    public double Z { get; set; }
    public double Radius { get; set; }

    /// <summary>Per-member bounding spheres, [x,y,z,r] rows in <see cref="Members"/> order: static by construction.</summary>
    public double[][] MemberSpheres { get; set; } = [];
    public long[] Members { get; set; } = [];
    public long EstimatedSnapshotBytes { get; set; }

    /// <summary>AntennaGraphEntry[] JSON as the owner captured it at the freeze - requirement 6.</summary>
    public string? Antennas { get; set; }

    /// <summary>ClusterRespawnPoint[] JSON as the owner captured it at the freeze - the spawn trigger.</summary>
    public string? RespawnPoints { get; set; }
    public string OfflineBy { get; set; } = string.Empty;
    public DateTimeOffset OfflineAt { get; set; }
    public long? OfflineGameFrame { get; set; }
    public System.Text.Json.JsonElement? ProfileSummary { get; set; }
    public string? LoadRequestedNode { get; set; }
    public DateTimeOffset? LoadRequestedAt { get; set; }
    public string? LoadReason { get; set; }

    /// <summary>How many times a directed load has claimed the row since it went offline.</summary>
    public int LoadClaims { get; set; }

    /// <summary>Simulation cost in microseconds per second when the partition went offline. Zero uses the member estimate.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long LastSimLoadUs { get; set; }

    /// <summary>#1354: the NPC grids among the members at the freeze, for the NPC census (NpcCensus.cs).</summary>
    public NpcGrid[] Npc { get; set; } = [];

    /// <summary>SE-1921: the global encounters among the members at the freeze, id -> removal deadline (unix s, 0 = none).</summary>
    public Dictionary<long, long>? Encounters { get; set; }

    /// <summary>SE-810: every grid among the members at the freeze (OfflineGrids.cs). Null while not known: the row came from a
    /// node that predates the field, and a node is to read it from the Final. Never in the table the nodes poll.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OfflineGrid[]? Grids { get; set; }

    /// <summary>SE-2021: the grids' usage summed per builder (<see cref="OfflineUsage.Total"/>), for the World Authority's PCU
    /// ledger. Only in the table the nodes poll, never stored: null in the registry state, and in the table while not known.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OfflineUsage[]? Usage { get; set; }

    /// <summary>SE-2477: the grids' safe zones that were on (<see cref="OfflineSafeZone.All"/>), for the World Authority's safe
    /// zone ledger. Like <see cref="Usage"/>, only in the table the nodes poll.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OfflineSafeZone[]? SafeZones { get; set; }
}

internal sealed record OfflineRequest(
    ulong Partition,
    string Node,
    long Epoch,
    long Generation,
    long Sequence,
    double X,
    double Y,
    double Z,
    double Radius,
    double[][]? MemberSpheres,
    long[]? Members,
    long EstimatedSnapshotBytes,
    string? Antennas,
    string? RespawnPoints
)
{
    /// <summary>T-0237: the offer comes from a CLOSED node's drain (a cluster stop or a node rotation) in place
    /// of a release - the Final is already written and the entities already closed, so a refusal means the
    /// node releases the partition unowned as before.</summary>
    public bool Drain { get; init; }
    public long? OfflineGameFrame { get; init; }
    public System.Text.Json.JsonElement? ProfileSummary { get; init; }

    /// <summary>#1354: the NPC grids among the members. Null from a node that predates the field.</summary>
    public NpcGrid[]? Npc { get; init; }
    public Dictionary<long, long>? Encounters { get; init; }

    /// <summary>SE-810: the grids among the members. Null from a node that predates the field.</summary>
    public OfflineGrid[]? Grids { get; init; }
}

internal sealed record OfflineTable(long Revision, bool Unchanged, OfflinePartition[] Partitions)
{
    /// <summary>SE1-0084: the clients whose partition is fast now, filled in by the HTTP route on every answer,
    /// changed or not. The World Authority's wake check skips their players.</summary>
    public ulong[] FastClients { get; init; } = [];
}

internal sealed partial class GatewayRegistry
{
    /// <summary>A directed load is claimable by its target for this long; demand re-requests it
    /// long before, so a target that died or stopped claiming simply lets the next request re-aim.</summary>
    internal static readonly TimeSpan OfflineLoadRequestTtl = TimeSpan.FromSeconds(60);

    /// <summary>How long a claimed offline row may stay owned without its owner reporting members
    /// before the row is dropped: the partition is then an ordinary one, which is always safe.</summary>
    private static readonly TimeSpan OfflineClaimSettle = TimeSpan.FromMinutes(5);

    public bool IsOffline(ulong partition)
    {
        lock (_lock)
            return _state.OfflinePartitions.ContainsKey(partition);
    }

    /// <summary>Whether a client's character home lies in an offline partition (or one still loading out of it).</summary>
    public bool HomeOffline(ulong client)
    {
        lock (_lock)
            return _state.CharacterHomes.TryGetValue(client, out CharacterHome? home)
                && _state.OfflinePartitions.ContainsKey(LiveHomePartition(home));
    }

    public bool HasOffline
    {
        get
        {
            lock (_lock)
                return _state.OfflinePartitions.Count != 0;
        }
    }

    /// <summary>
    /// The owner's offer to take a partition offline. Refused (409) unless the caller owns the row at
    /// the stated generation, no handover is in flight for it, and the Final it names is catalogued and
    /// reachable from a live holder. Idempotent: the same offer after a lost response answers the row it
    /// created. Flushed to disk before it returns, not on the coalesced schedule - a gateway crash inside
    /// the window must not resurrect "owned by N" for content N has already closed.
    /// </summary>
    public OfflinePartition TakeOffline(OfflineRequest request)
    {
        lock (_lock)
        {
            EnsurePersistenceHealthy();
            RefusePartitionsOff($"offline partition {request.Partition} from {request.Node}");
            if (
                _state.OfflinePartitions.TryGetValue(
                    request.Partition,
                    out OfflinePartition? existing
                )
            )
            {
                if (
                    existing.Save
                        == new SaveId(request.Partition, request.Generation, request.Sequence)
                    && existing.OfflineBy == request.Node
                )
                    return existing;
                throw new OfflineOwnerLostException(
                    $"Partition {request.Partition} is already offline with save {Key(existing.Save)}"
                );
            }
            // SE-2338: before the node's own state. Whatever else is wrong, an offer from a node that is not the owner
            // must say so, or the node thaws a copy the registry has handed to someone else.
            PartitionOwnership owner = RequireOfferOwnerLocked(request);
            if (request.Drain)
            {
                NodeRegistration drainer = RequireNode(request.Node, request.Epoch);
                if (
                    drainer.Role != NodeRole.Regular
                    || drainer.State is not (NodeState.Closed or NodeState.Active)
                )
                    throw new RegistryConflictException(
                        $"Node '{request.Node}' epoch {request.Epoch} is {drainer.State}; refusing a drain offline"
                    );
            }
            else
                RequireRegularActiveNode(request.Node, request.Epoch);
            if (IsRetired(request.Partition))
                throw new RegistryConflictException($"Partition {request.Partition} is retired");
            if (
                _state.Handovers.Values.Any(x =>
                    x.Partition == request.Partition
                    && x.State is HandoverState.Begun or HandoverState.Active
                )
            )
                throw new RegistryConflictException(
                    $"Partition {request.Partition} has a handover in flight; refusing offline"
                );
            if (!(request.Drain && ShuttingDown) && HasRemoteUse(request.Partition))
                throw new RegistryConflictException(
                    $"Partition {request.Partition} has remote-use; refusing offline"
                );
            var saveId = new SaveId(request.Partition, request.Generation, request.Sequence);
            if (
                !_state.Saves.TryGetValue(Key(saveId), out SaveRegistration? save)
                || save.PendingDelete
                || !Reachable(save)
            )
                throw new RegistryConflictException(
                    $"Partition {request.Partition} save {Key(saveId)} is not catalogued with a usable holder; refusing offline"
                );
            if (NewestCatalogued(request.Partition)?.SaveId != saveId)
                throw new RegistryConflictException(
                    $"Partition {request.Partition} save {Key(saveId)} is not its newest catalogued save; refusing offline"
                );
            if (
                request.Members is not { Length: > 0 }
                || !double.IsFinite(request.Radius)
                || request.Radius < 0
            )
                throw new ArgumentException(
                    "An offline partition needs its members and a finite sphere"
                );
            DateTimeOffset now = _clock();
            owner.Node = null;
            owner.Epoch = 0;
            owner.Generation++;
            owner.LeaseExpires = DateTimeOffset.MinValue;
            owner.Recovering = false;
            Touch(owner);
            var row = new OfflinePartition
            {
                Partition = request.Partition,
                Save = saveId,
                X = request.X,
                Y = request.Y,
                Z = request.Z,
                Radius = request.Radius,
                MemberSpheres = (request.MemberSpheres ?? [])
                    .Where(x => x is { Length: >= 4 })
                    .Select(x => x[..4])
                    .ToArray(),
                Members = request.Members,
                EstimatedSnapshotBytes = Math.Max(0, request.EstimatedSnapshotBytes),
                Antennas = request.Antennas,
                RespawnPoints = request.RespawnPoints,
                Npc = request.Npc ?? [],
                Encounters = request.Encounters,
                Grids = request.Grids,
                LastSimLoadUs =
                    JoinReports
                        ?.Invoke()
                        .Where(x => x.Node == request.Node)
                        .SelectMany(x => x.Report.Partitions)
                        .FirstOrDefault(p => p.Id == request.Partition)
                        ?.SimLoadUs
                    ?? 0,
                OfflineBy = request.Node,
                OfflineAt = now,
                OfflineGameFrame = request.OfflineGameFrame,
                ProfileSummary = request.ProfileSummary,
            };
            _state.OfflinePartitions[request.Partition] = row;
            _state.OfflineRevision++;
            _state.PartitionWeights[request.Partition] = request.Members.Length;
            EmitPartition("offline", request.Partition, null, 0, owner.Generation, "offline");
            Console.WriteLine(
                $"partition {request.Partition} went OFFLINE from {request.Node}: save {Key(saveId)}, "
                    + $"{request.Members.Length} members, radius {request.Radius:F0}m, row generation {owner.Generation}"
            );
            // Durable before the owner closes the entities - but through the group commit
            // (FlushOfflineCommit), not a full-registry write per transition: the caller flushes.
            Persist();
            return row;
        }
    }

    /// <summary>
    /// SE-2338: refuses an offer from a node that is not the partition's owner at the offer's generation with
    /// <see cref="OfflineOwnerLostException"/>. The offer route asks this first, before its own refusals (the lobby,
    /// a routed client, remote use, the geometry), which the owner answers with a thaw. A retry of a commit whose
    /// answer was lost passes: the route answers it from the row.
    /// </summary>
    public void RequireOfferOwner(OfflineRequest request)
    {
        lock (_lock)
        {
            if (
                _state.OfflinePartitions.TryGetValue(request.Partition, out OfflinePartition? row)
                && row.Save == new SaveId(request.Partition, request.Generation, request.Sequence)
                && row.OfflineBy == request.Node
            )
                return;
            RequireOfferOwnerLocked(request);
        }
    }

    private PartitionOwnership RequireOfferOwnerLocked(OfflineRequest request)
    {
        if (
            !_state.Partitions.TryGetValue(request.Partition, out PartitionOwnership? owner)
            || owner.Node != request.Node
            || owner.Epoch != request.Epoch
            || owner.Generation != request.Generation
        )
            throw new OfflineOwnerLostException(
                $"Partition {request.Partition} ownership is fenced: {request.Node} epoch {request.Epoch} generation "
                    + $"{request.Generation} is not its owner"
            );
        return owner;
    }

    private readonly object _offlineCommitLock = new();
    private DateTimeOffset _lastOfflineCommit;

    /// <summary>
    /// Makes every mutation recorded so far durable before an offline commit is answered: the owner closes
    /// the entities on that answer, so the row must be on disk first. A registry write serialises the whole
    /// state under the global lock - 2.4-3.0 s on w32 (37 MB), stalling every join and route for that long -
    /// and one write per transition blocked the gateway for most of the first offline wave (2026-09-23
    /// 21:44-21:48, 72 commits, a nas join burst failing with it). So commits share writes: a caller whose
    /// mutation a completed write (this one or the periodic flush) already covers returns at once, and
    /// writes made for offline commits are spaced at least <paramref name="minGap"/> apart. The owner keeps
    /// the members frozen meanwhile; its offer waits up to a minute and is idempotent.
    /// </summary>
    public void FlushOfflineCommit(TimeSpan minGap)
    {
        long wanted;
        lock (_lock)
            wanted = _state.StateSequence;
        lock (_offlineCommitLock)
        {
            lock (_lock)
                if (!_dirty || _durableSequence >= wanted)
                    return;
            TimeSpan wait = _lastOfflineCommit + minGap - _clock();
            if (wait > TimeSpan.Zero)
                Thread.Sleep(wait);
            lock (_lock)
                if (!_dirty || _durableSequence >= wanted)
                    return;
            Flush();
            _lastOfflineCommit = _clock();
        }
    }

    /// <summary>
    /// Demand for an offline partition: aim a directed load at <paramref name="node"/> (the node whose
    /// player or partition is approaching), or, when that one cannot take it or
    /// none is named, at a serving regular node (<see cref="FreeOfflineTarget"/>).
    /// Radio/laser call-ups require their named caller node instead of falling back.
    /// Answers what happened; never throws for "not offline" - demand races the load.
    /// </summary>
    public string RequestOfflineLoad(ulong partition, string? node, string reason)
    {
        lock (_lock)
        {
            RefusePartitionsOff($"load of offline partition {partition} ({reason})");
            if (!_state.OfflinePartitions.TryGetValue(partition, out OfflinePartition? row))
                return "not-offline";
            if (
                _state.Partitions.TryGetValue(partition, out PartitionOwnership? owner)
                && owner.Node != null
            )
                return "loading:" + owner.Node;
            DateTimeOffset now = _clock();
            // w32 2026-09-25 21:21:38: a join's home partition 253350 was loaded onto node-2 mid-drain; the gateway
            // then switched the client off the closing node without it, and the route pinned the drain until a
            // forced reconnect (node-2 parked, then relaunched).
            IReadOnlyCollection<string> draining = [];
            bool callUp = reason is "remote" or "laser";
            string? target =
                node != null && CanTakeOfflineLoad(node, now, draining) ? node
                : callUp ? null
                : FreeOfflineTarget(row, node, now, draining, reason == "join" && node == null);
            if (target == null)
                return "no-target";
            // Deliberate call-ups race for one unsplittable partition. Keep the first live target
            // until its demand expires; a second requester must use ordinary conflict-checked pull.
            bool reserved =
                row.LoadReason is "remote" or "laser"
                && row.LoadRequestedNode is { } reservedNode
                && row.LoadRequestedAt is { } reservedAt
                && now - reservedAt < OfflineLoadRequestTtl
                && CanTakeOfflineLoad(reservedNode, now, draining);
            if (reserved && row.LoadRequestedNode != target)
                return "requested:" + row.LoadRequestedNode;
            bool changed =
                row.LoadRequestedNode != target
                || row.LoadRequestedAt is not { } at
                || now - at >= TimeSpan.FromSeconds(10);
            if (!changed)
                return "requested:" + target;
            bool first =
                row.LoadRequestedNode == null
                || row.LoadRequestedAt is not { } last
                || now - last >= OfflineLoadRequestTtl;
            row.LoadRequestedNode = target;
            row.LoadRequestedAt = now;
            // An approach on the same node can refresh the request, but cannot demote its call-up reservation.
            if (!reserved)
                row.LoadReason = reason;
            if (first)
                Console.WriteLine(
                    $"offline partition {partition} load requested onto {target}, reason {reason}"
                );
            // Demand is volatile by nature and re-asserted by whoever still has it: the coalesced
            // schedule is fine here, unlike the offline transition itself.
            Persist();
            return "requested:" + target;
        }
    }

    private bool CanTakeOfflineLoad(
        string node,
        DateTimeOffset now,
        IReadOnlyCollection<string> draining
    ) =>
        !draining.Contains(node)
        && !_state.Scale.Retiring.Contains(node)
        && _state.Nodes.TryGetValue(node, out NodeRegistration? registration)
        && registration.Role == NodeRole.Regular
        && registration.State == NodeState.Active
        && registration.Serving
        && !registration.Spare
        && !_state.SpareNodes.Contains(node)
        && registration.LeaseExpires > now;

    /// <summary>
    /// T-0337: the pick among nodes when nothing dictates one - fewest partitions, then lowest load, then node id.
    /// A node promoted by a scale-out stayed Serving with 0 partitions for 20+ min: the balancer only moves load
    /// off an overloaded node, and arrivals went to co-located owners or to the lowest projected load.
    /// </summary>
    internal static string? FewestPartitionsNode(
        IEnumerable<(string Node, int Partitions, long Load)> eligible
    ) =>
        eligible
            .OrderBy(x => x.Partitions)
            .ThenBy(x => x.Load)
            .ThenBy(x => x.Node, StringComparer.Ordinal)
            .Select(x => x.Node)
            .FirstOrDefault();

    /// <summary>
    /// T-0337: where an offline load goes when no node dictates it (a join whose home is offline, a request
    /// naming no node, a named node that cannot take it). A request that is still fresh keeps its target, so
    /// re-asserted demand does not re-aim a load its target is about to claim. Otherwise the serving node with
    /// the fewest partitions (directed loads on their way counted) on the host of the node that could not take
    /// it, else on a host holding the save (a same-host read, T-0323), else anywhere. The join experiment
    /// ranks those same candidates by expected simulation work first. Caller holds _lock.
    /// </summary>
    private string? FreeOfflineTarget(
        OfflinePartition row,
        string? unable,
        DateTimeOffset now,
        IReadOnlyCollection<string> draining,
        bool join
    )
    {
        if (
            row.LoadRequestedNode is { } asked
            && row.LoadRequestedAt is { } at
            && now - at < OfflineLoadRequestTtl
            && CanTakeOfflineLoad(asked, now, draining)
        )
            return asked;
        NodeRegistration[] eligible = _state
            .Nodes.Values.Where(x => CanTakeOfflineLoad(x.Node, now, draining))
            .ToArray();
        if (eligible.Length < 2)
        {
            string? only = eligible.FirstOrDefault()?.Node;
            if (join)
                Console.WriteLine(
                    $"join placement {row.Partition} sole candidate {only ?? "none"}"
                );
            return only;
        }
        HashSet<string> hosts = new(StringComparer.OrdinalIgnoreCase);
        if (unable != null)
        {
            if (HostOfNode(unable) is { } host)
                hosts.Add(host);
        }
        else if (TryGetSave(Key(row.Save), out SaveRegistration? save))
            foreach (string holder in save.LocationHolders.Values.Distinct(StringComparer.Ordinal))
                if (HostOfNode(holder) is { } host)
                    hosts.Add(host);
        NodeRegistration[] local = eligible
            .Where(x => HostOfNode(x.Node) is { } host && hosts.Contains(host))
            .ToArray();
        if (local.Length != 0)
            eligible = local;
        Dictionary<string, int> partitions = eligible.ToDictionary(
            x => x.Node,
            _ => 0,
            StringComparer.Ordinal
        );
        var cost = join && JoinReports != null ? JoinCosts(now, JoinReports()) : null;
        var loads = cost == null ? null : partitions.Keys.ToDictionary(n => n, _ => 0L);
        void Count(string node, ulong partition)
        {
            partitions[node]++;
            if (cost != null)
                loads![node] += cost(node, partition);
        }

        foreach (PartitionOwnership owner in _state.Partitions.Values)
            if (owner.Node != null && partitions.ContainsKey(owner.Node))
                Count(owner.Node, owner.Partition);
        foreach (OfflinePartition other in _state.OfflinePartitions.Values)
            if (
                other.LoadRequestedNode != null
                && partitions.ContainsKey(other.LoadRequestedNode)
                && other.LoadRequestedAt is { } requested
                && now - requested < OfflineLoadRequestTtl
                && _state.Partitions.TryGetValue(other.Partition, out PartitionOwnership? owner)
                && owner.Node == null
            )
                Count(other.LoadRequestedNode, other.Partition);
        if (join)
            Console.WriteLine(
                $"join placement {row.Partition} candidates (partitions/members/reserved-sim-us-per-second): "
                    + string.Join(
                        " ",
                        eligible.Select(x =>
                            $"{x.Node}={partitions[x.Node]}/{x.ProjectedLoad}/{loads?.GetValueOrDefault(x.Node).ToString() ?? "-"}"
                        )
                    )
            );
        if (loads != null)
        {
            long minimum = loads.Values.Min();
            eligible = eligible.Where(x => loads[x.Node] == minimum).ToArray();
        }
        return FewestPartitionsNode(
            eligible.Select(x => (x.Node, partitions[x.Node], x.ProjectedLoad))
        );
    }

    /// <summary>How long a recovery claim waits for an emptier node of the same host to ask for it (T-0337).</summary>
    internal static readonly TimeSpan RecoveryClaimPatience = TimeSpan.FromSeconds(5);

    /// <summary>
    /// T-0337: nodes pull recoveries, so the registry only decides which asker gets one. The emptier node the
    /// asker has to wait for, or null when the asker may claim: a peer with fewer partitions that can take the
    /// claim and has not been waited for longer than <paramref name="patience"/> without being granted one.
    /// </summary>
    internal static string? RecoveryClaimWaitsFor(
        int askerPartitions,
        IEnumerable<(string Node, int Partitions, long Load, DateTimeOffset? WaitedSince)> peers,
        DateTimeOffset now,
        TimeSpan patience
    ) =>
        FewestPartitionsNode(
            peers
                .Where(x =>
                    x.Partitions < askerPartitions
                    && (x.WaitedSince is not { } since || now - since < patience)
                )
                .Select(x => (x.Node, x.Partitions, x.Load))
        );

    /// <summary>T-0337: since when askers have been waiting for a node to claim a recovery; cleared by a grant to
    /// it. An entry older than the patience stops the waiting until then. Memory only.</summary>
    private readonly Dictionary<string, (DateTimeOffset Since, bool GivenUp)> _recoveryWaitedFor =
        new(StringComparer.Ordinal);

    /// <summary>
    /// T-0337: the generic recovery pick of <paramref name="claimant"/> waits when a serving node of its host
    /// (of any host when its host is unknown) holds fewer partitions and can take <paramref name="weight"/>:
    /// that node asks within a second. Caller holds _lock.
    /// </summary>
    private string? RecoveryWaitsForEmptier(
        NodeRegistration claimant,
        Dictionary<string, int> owned,
        long weight,
        DateTimeOffset now
    )
    {
        int mine = owned.GetValueOrDefault(claimant.Node);
        if (mine == 0)
            return null;
        IReadOnlyCollection<string>? draining = null;
        string? host = HostOfNode(claimant.Node);
        List<(string Node, int Partitions, long Load, DateTimeOffset? WaitedSince)> peers = [];
        foreach (NodeRegistration peer in _state.Nodes.Values)
        {
            int theirs = owned.GetValueOrDefault(peer.Node);
            if (peer.Node == claimant.Node || theirs >= mine)
                continue;
            if (!CanTakeOfflineLoad(peer.Node, now, draining ??= []))
                continue;
            if (
                host != null
                && !string.Equals(HostOfNode(peer.Node), host, StringComparison.OrdinalIgnoreCase)
            )
                continue;
            if (peer.RecoveryCapacity > 0 && theirs >= peer.RecoveryCapacity)
                continue;
            if (peer.LoadCapacity > 0 && weight > peer.LoadCapacity - peer.ProjectedLoad)
                continue;
            peers.Add(
                (
                    peer.Node,
                    theirs,
                    peer.ProjectedLoad,
                    _recoveryWaitedFor.TryGetValue(peer.Node, out var waited) ? waited.Since : null
                )
            );
        }
        string? emptier = RecoveryClaimWaitsFor(mine, peers, now, RecoveryClaimPatience);
        if (emptier != null && _recoveryWaitedFor.TryAdd(emptier, (now, false)))
            Console.WriteLine(
                $"recovery: {claimant.Node} ({mine} partitions) waits for {emptier} ({owned.GetValueOrDefault(emptier)}) to claim first"
            );
        foreach ((string peer, _, _, DateTimeOffset? since) in peers)
            if (
                since is { } at
                && now - at >= RecoveryClaimPatience
                && !_recoveryWaitedFor[peer].GivenUp
            )
            {
                _recoveryWaitedFor[peer] = (at, true);
                Console.WriteLine(
                    $"recovery: {peer} did not claim within {RecoveryClaimPatience.TotalSeconds:F0}s; nobody waits for it until it does"
                );
            }
        return emptier;
    }

    /// <summary>The directed loads a claiming node should take first, before any generic pick. Caller holds _lock.</summary>
    private ulong[] DirectedOfflineLoads(string node, DateTimeOffset now) =>
        _state
            .OfflinePartitions.Values.Where(row =>
                row.LoadRequestedNode == node
                && row.LoadRequestedAt is { } at
                && now - at < OfflineLoadRequestTtl
                && _state.Partitions.TryGetValue(row.Partition, out PartitionOwnership? owner)
                && owner.Node == null
                && !IsRetired(row.Partition)
            )
            .OrderBy(row => row.LoadRequestedAt)
            .Select(row => row.Partition)
            .Take(4)
            .ToArray();

    /// <summary>Caller holds _lock. The row stops being offline: loaded (members reported), merged away
    /// (lineage input) or settled as an ordinary partition.</summary>
    private bool DropOfflineRow(ulong partition, string why)
    {
        if (!_state.OfflinePartitions.Remove(partition, out OfflinePartition? row))
            return false;
        _state.OfflineRevision++;
        if (why is not ("retired" or "row-removed"))
            NoteArrival(partition);
        EmitPartition("online", partition, null, 0, 0, why);
        Console.WriteLine(
            $"offline partition {partition} is back ONLINE ({why}); offline since {row.OfflineAt:O}, "
                + $"save {Key(row.Save)}, {row.LoadClaims} load claim(s), last load reason {row.LoadReason ?? "none"}"
        );
        return true;
    }

    /// <summary>Caller holds _lock: rows whose partition has been owned for a long time without its
    /// owner ever reporting members are ordinary partitions now.</summary>
    private void SettleOfflineRows(DateTimeOffset now)
    {
        foreach (var (client, wait) in _waitingJoins)
            if (wait.Until <= now)
                _waitingJoins.Remove(client);
        foreach (OfflinePartition row in _state.OfflinePartitions.Values.ToArray())
        {
            if (IsRetired(row.Partition))
            {
                DropOfflineRow(row.Partition, "retired");
                continue;
            }
            if (!_state.Partitions.TryGetValue(row.Partition, out PartitionOwnership? owner))
            {
                DropOfflineRow(row.Partition, "row-removed");
                continue;
            }
            if (
                owner.Node != null
                && row.LoadRequestedAt is { } at
                && now - at >= OfflineClaimSettle
            )
                DropOfflineRow(row.Partition, "claimed-settled");
        }
    }

    public OfflineTable OfflinePartitions(long since)
    {
        lock (_lock)
            return since == _state.OfflineRevision && since != 0
                ? new OfflineTable(_state.OfflineRevision, true, [])
                : new OfflineTable(
                    _state.OfflineRevision,
                    false,
                    _state.OfflinePartitions.Values.OrderBy(x => x.Partition).Select(Copy).ToArray()
                );
    }

    public OfflinePartition? OfflineRow(ulong partition)
    {
        lock (_lock)
            return _state.OfflinePartitions.TryGetValue(partition, out OfflinePartition? row)
                ? Copy(row)
                : null;
    }

    /// <summary>Snapshot for the gateway's wake pass: geometry only, no antenna payloads.</summary>
    public OfflinePartition[] OfflineGeometry()
    {
        lock (_lock)
            return _state
                .OfflinePartitions.Values.Where(row =>
                    !_state.Partitions.TryGetValue(row.Partition, out PartitionOwnership? owner)
                    || owner.Node == null
                )
                .Select(row => new OfflinePartition
                {
                    Partition = row.Partition,
                    Save = row.Save,
                    X = row.X,
                    Y = row.Y,
                    Z = row.Z,
                    Radius = row.Radius,
                    MemberSpheres = row.MemberSpheres,
                    Members = row.Members,
                    EstimatedSnapshotBytes = row.EstimatedSnapshotBytes,
                    LoadRequestedNode = row.LoadRequestedNode,
                    LoadRequestedAt = row.LoadRequestedAt,
                    LoadReason = row.LoadReason,
                })
                .ToArray();
    }

    private static OfflinePartition Copy(OfflinePartition row) =>
        new()
        {
            Partition = row.Partition,
            Save = row.Save,
            X = row.X,
            Y = row.Y,
            Z = row.Z,
            Radius = row.Radius,
            MemberSpheres = row.MemberSpheres,
            Members = row.Members,
            EstimatedSnapshotBytes = row.EstimatedSnapshotBytes,
            Antennas = row.Antennas,
            RespawnPoints = row.RespawnPoints,
            OfflineBy = row.OfflineBy,
            OfflineAt = row.OfflineAt,
            OfflineGameFrame = row.OfflineGameFrame,
            ProfileSummary = row.ProfileSummary,
            LoadRequestedNode = row.LoadRequestedNode,
            LoadRequestedAt = row.LoadRequestedAt,
            LoadReason = row.LoadReason,
            LoadClaims = row.LoadClaims,
            LastSimLoadUs = row.LastSimLoadUs,
            Npc = row.Npc,
            Encounters = row.Encounters,
            Usage = OfflineUsage.Total(row.Grids),
            SafeZones = OfflineSafeZone.All(row.Grids),
        };
}

internal sealed partial class DirectGateway
{
    /// <summary>SE-1706: the member spheres each partition was last reported with, for the voxel reset occupancy.</summary>
    private readonly VoxelResetOccupancy.Memory _voxelResetMemory = new();

    /// <summary>SE-1706: GET /registry/voxel-resets, the newest reset per voxel storage the World Authority posted.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _voxelResets =
        new(StringComparer.Ordinal);
    private (
        DateTime At,
        (string Node, PartitionReport Report)[] Reports
    )? _lastPartitionReportsValue;

    // Gateway-side knobs, read from the same handover-config document the nodes read (Plan/Partitioning.md §3.6).
    private double OfflineConfig(string key, double fallback) =>
        _registry != null
        && _registry.HandoverConfig().Values.TryGetValue(key, out string? value)
        && double.TryParse(
            value,
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out double parsed
        )
            ? parsed
            : fallback;

    /// <summary>
    /// The gateway's half of the offline admission: the owner has checked its own content (sleeping, no
    /// characters, no player near by the cluster position registry); here the question is whether any
    /// OTHER partition, on any node, is close enough that the wake pass would pull it straight back.
    /// Answered from the automatic loop's last reports; refuses when those are not fresh.
    /// </summary>
    // T-0237: zero. The 15 s spacing dates from full-state registry writes (~3 s under the global lock); since
    // the SQLite registry (T-0227) a write is one small transaction, and the spacing only made every offline
    // wait out the 15 s tick (w32 2026-09-24: median 12.7 s per offline, of which 0.5-2 s was work).
    // Concurrent offers still share one write (FlushOfflineCommit returns at once for a covered mutation).
    // 1 s (Viktor 2026-09-25): zero let a node's offlines finish back to back, each closing a partition's grids
    // on its game thread in one frame (300-700 ms on w32); a second between commits leaves frames to breathe.
    // The node posts its offer off the game thread and the registry serves each request on the thread pool, so
    // the wait delays only the offering node's next offline, never a game frame or another request.
    private static readonly TimeSpan OfflineCommitGap = TimeSpan.FromSeconds(1);

    private void HandleOfflineRoutes(HttpListenerContext context, string path)
    {
        if (
            path.StartsWith(
                "/registry/partitions/offline/grids",
                StringComparison.OrdinalIgnoreCase
            )
        )
        {
            HandleOfflineGridRoutes(context, path);
            return;
        }
        if (
            context.Request.HttpMethod == "POST"
            && path.Equals("/registry/partitions/offline", StringComparison.OrdinalIgnoreCase)
        )
        {
            OfflineRequest request = ReadJson<OfflineRequest>(context);
            if (
                _registry!.OfflineRow(request.Partition) is { } done
                && done.Save == new SaveId(request.Partition, request.Generation, request.Sequence)
            )
            {
                // A retry of a commit whose answer was lost: still durable before the owner closes.
                _registry.FlushOfflineCommit(OfflineCommitGap);
                WriteJson(context, 200, done);
                return;
            }
            // SE-2338: a node that is not the owner hears that first, whatever else would refuse the offer.
            _registry.RequireOfferOwner(request);
            // T-0237: a cluster stop takes every partition offline a node offers (it keeps back what a plugin
            // keeps online, SE-904), so the next start loads only those and each other partition comes back
            // only on demand (a join, an approach, a spawn). Clients are already
            // disconnected and every node is Closed, so neither a route nor a live neighbour can wake it.
            if (request.Drain && _registry.ShuttingDown)
            {
                OfflinePartition stopped = _registry.TakeOffline(request);
                _registry.FlushOfflineCommit(TimeSpan.Zero);
                WriteJson(context, 200, stopped);
                return;
            }
            // Lobby mode: the dedicated lobby partition stays online for players awaiting access. A rotation's refused offer
            // is released unowned and recovered on another node, as for any other refusal.
            if (request.Partition == _registry.LobbyPartition())
                throw new RegistryConflictException(
                    $"Partition {request.Partition} holds the lobby station; refusing offline"
                );
            var routedPartitions = new Dictionary<ulong, ulong>();
            foreach (ulong client in _clients.Keys)
                if (_registry.RoutedPartition(client) is ulong routedPartition)
                {
                    if (routedPartition == request.Partition)
                        throw new RegistryConflictException(
                            $"Partition {request.Partition} is routed to connected client {client}; refusing offline"
                        );
                    routedPartitions[routedPartition] = client;
                }
            NodeRegistration? offering = _registry
                .Nodes()
                .FirstOrDefault(n => n.Node == request.Node);
            if (
                offering?.ControlEndpoint == null
                || GetPartitions(StripScheme(offering.ControlEndpoint))
                    .Partitions.Any(p =>
                        p.Id == request.Partition && p.RemoteUsers is { Length: > 0 }
                    )
                || _registry.HasRemoteUse(request.Partition)
            )
                throw new RegistryConflictException(
                    $"Partition {request.Partition} has remote-use; refusing offline"
                );
            if ("no fresh partition reports" is { } refusal)
                throw new RegistryConflictException(
                    $"Partition {request.Partition} refused offline: {refusal}"
                );
            OfflinePartition committed = _registry.TakeOffline(request);
            // A draining node's offers (rotation) take no gap: that node is leaving, its frames carry no player.
            _registry.FlushOfflineCommit(request.Drain ? TimeSpan.Zero : OfflineCommitGap);
            WriteJson(context, 200, committed);
            return;
        }
        if (
            context.Request.HttpMethod == "GET"
            && path.Equals("/registry/partitions/offline", StringComparison.OrdinalIgnoreCase)
        )
        {
            if (context.Request.QueryString["partition"] is { } single)
            {
                OfflinePartition? row = _registry!.OfflineRow(ulong.Parse(single));
                if (row == null)
                    WriteJson(context, 404, new { error = "not offline" });
                else
                    WriteJson(context, 200, row);
                return;
            }
            long since = long.TryParse(context.Request.QueryString["since"], out long parsed)
                ? parsed
                : 0;
            WriteJson(context, 200, _registry!.OfflinePartitions(since) with { FastClients = [] });
            return;
        }
        if (
            context.Request.HttpMethod == "POST"
            && path.Equals("/registry/partitions/offline/load", StringComparison.OrdinalIgnoreCase)
        )
        {
            ulong partition = ulong.Parse(Required(context, "partition"));
            string? node = context.Request.QueryString["node"];
            string reason = ClusterProtocol.ControlBody.Read(context, "reason") ?? "request";
            WriteJson(
                context,
                200,
                new
                {
                    partition,
                    outcome = _registry!.RequestOfflineLoad(
                        partition,
                        string.IsNullOrWhiteSpace(node) ? null : node,
                        reason
                    ),
                }
            );
            return;
        }
        throw new ArgumentException("Unknown offline partition route");
    }
}
