using System.Globalization;

namespace ClusterRegistry;

/// <summary>
/// SE-2197 (Plan/MultiRegion.md §11): link loss to a region host freezes it and resumes it. When no node of a region host
/// has heartbeated for a lease TTL, a link-loss window opens for that host. Inside it the host's nodes keep their leases
/// and partitions (no recovery, no Dead), no handover touches them and balancing pauses cluster-wide. A heartbeat inside
/// the window closes it: nothing was lost. When the window runs out the nodes' leases lapse as usual, they are declared
/// Dead and the main host recovers their partitions from the save copies it keeps (<see cref="MainCopyMissing"/>); a node
/// that comes back later gets 409 on its heartbeat and fences, as before. The network windows of T-0321 do the same
/// inside fixed clock windows; this window is opened by detection.
/// </summary>
internal sealed partial class GatewayRegistry
{
    /// <summary>
    /// The region hosts (hosts-file names, as nodes report them in <c>Host</c>; Quasar host ids, as the slots name them,
    /// in a managed deployment: <see cref="HostOfRow"/>) and their hold windows in seconds: the
    /// region relays' hosts with their <c>holdSeconds</c>, and <c>CLUSTER_REGION_LINK_HOSTS</c>. Empty: no link-loss hold.
    /// </summary>
    internal IReadOnlyDictionary<string, double> RegionLinkHosts { get; set; } =
        new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

    /// <summary>§11: balancing resumes after this much quiet since the last return. A cut inside it continues the window.</summary>
    internal static readonly TimeSpan LinkLossQuiet = ClusterPlugin.LinkLossHold.Quiet;

    /// <summary>
    /// SE-2510: since when the region relay of a host has been disconnected from this Gateway (since the Gateway's start
    /// if it has not connected yet), or null when it is connected or the host has no relay. Set by the Gateway.
    /// </summary>
    internal Func<string, DateTimeOffset?>? RegionRelayDownSince { get; set; }

    private readonly Dictionary<string, DateTimeOffset> _linkLossLeakLogged = new(
        StringComparer.OrdinalIgnoreCase
    );

    /// <summary>SE-2367: persisted with the Registry state, so a Gateway restart during a cut keeps the window.</summary>
    private sealed class LinkLossWindow
    {
        public DateTimeOffset Opened { get; set; }
        public DateTimeOffset? Resumed { get; set; }
        public bool Expired { get; set; }
    }

    /// <summary>SE-2235: a node epoch whose lease lapsed because its region host's link-loss window ran out.</summary>
    private sealed record LinkLossDeadNode(string Node, long Epoch);

    /// <summary>
    /// SE-2235: whether this node epoch lost its lease to a link-loss window that ran out, not to a failure of its own.
    /// A target lost that way did not die of the import it was running, so it does not count toward HandoverBlocked.
    /// </summary>
    public bool DiedOfLinkLoss(string node, long epoch)
    {
        lock (_lock)
            return _state.LinkLossDead.Contains(new LinkLossDeadNode(node, epoch));
    }

    /// <summary><c>CLUSTER_REGION_LINK_HOSTS</c> = "host[=seconds],...": region hosts without a relay of their own.</summary>
    internal static Dictionary<string, double> RegionLinkHostsFrom(
        IEnumerable<RegionRelayOptions>? relays,
        Func<string, string?>? environment = null
    )
    {
        var hosts = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (RegionRelayOptions relay in relays ?? [])
            hosts[relay.Id] = relay.HoldSeconds;
        string? value = (environment ?? Environment.GetEnvironmentVariable)(
            "CLUSTER_REGION_LINK_HOSTS"
        );
        foreach (
            string item in (value ?? "").Split(
                ',',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
            )
        )
        {
            string[] parts = item.Split('=', 2, StringSplitOptions.TrimEntries);
            double seconds = RegionRelayOptions.DefaultHoldSeconds;
            if (
                parts[0].Length == 0
                || parts.Length == 2
                    && (
                        !double.TryParse(
                            parts[1],
                            NumberStyles.Float,
                            CultureInfo.InvariantCulture,
                            out seconds
                        )
                        || seconds < 0
                    )
            )
                throw new ArgumentException(
                    $"CLUSTER_REGION_LINK_HOSTS entry '{item}' is not host or host=seconds"
                );
            hosts[parts[0]] = seconds;
        }
        return hosts;
    }

    /// <summary>SE-2508: the lapse each node was last logged as waiting for its host's window at.</summary>
    private readonly Dictionary<string, DateTimeOffset> _linkLossWaitLogged = new(
        StringComparer.Ordinal
    );

    private bool IsRegionHost(string? host) => host != null && RegionLinkHosts.ContainsKey(host);

    /// <summary>The window of <paramref name="host"/> holds right now: open, not resumed, not run out. Caller holds _lock.</summary>
    private bool LinkLossOpen(string? host, DateTimeOffset now) =>
        host != null
        && RegionLinkHosts.TryGetValue(host, out double hold)
        && _state.LinkLoss.TryGetValue(host, out LinkLossWindow? window)
        && window.Resumed == null
        && now < window.Opened + TimeSpan.FromSeconds(hold);

    /// <summary>
    /// Whether the link-loss window of <paramref name="node"/>'s region host holds its lease. Opens the window when the
    /// node's lease has lapsed and no other node of its host was heard in the last half TTL. Until then the lapsed lease
    /// waits up to one TTL (SE-2508); one node of the host still heartbeating after that means this node failed on its
    /// own, not the link. (The other nodes' leases lapse a heartbeat or so
    /// later than this one's after a cut, so "every lease lapsed" would declare the first node Dead.) A cut within <see cref="LinkLossQuiet"/> of the last return continues
    /// that window, so a flapping link cannot hold a host forever. Caller holds _lock.
    /// </summary>
    private bool LinkLossHeld(NodeRegistration node, DateTimeOffset now)
    {
        if (
            HostOfRow(node) is not { } host
            || !RegionLinkHosts.TryGetValue(host, out double hold)
            || node.State is not (NodeState.Active or NodeState.Closed)
        )
            return false;
        TimeSpan length = TimeSpan.FromSeconds(hold);
        if (_state.LinkLoss.TryGetValue(host, out LinkLossWindow? window) && window.Resumed == null)
        {
            if (now < window.Opened + length)
                return true;
            if (!window.Expired)
            {
                window.Expired = true;
                PersistLinkLoss();
                Console.WriteLine(
                    $"link-loss: region host {host} stayed silent for the whole {hold:0.#} s window (opened {window.Opened:O}); "
                        + "its nodes' leases lapse now, they are declared Dead and the main host recovers their partitions from saves"
                );
            }
            DiedOfLinkLossForLateSaveHold(node);
            if (_state.LinkLossDead.Add(new LinkLossDeadNode(node.Node, node.Epoch)))
            {
                // Only epochs still registered matter (a handover in flight); older ones are dropped here.
                _state.LinkLossDead.RemoveWhere(x =>
                    !_state.Nodes.TryGetValue(x.Node, out NodeRegistration? row)
                    || row.Epoch != x.Epoch
                );
                PersistLinkLoss();
            }
            return false;
        }
        if (node.LeaseExpires > now)
            return false;
        // The first node back closes the window; the others lapsed during the cut get one TTL to report in, instead of
        // looking like nodes that failed on a live host.
        if (
            window is { Resumed: { } back, Expired: false }
            && node.LeaseExpires <= back
            && now < back + _leaseTtl
        )
            return true;
        if (
            _state.Nodes.Values.Any(x =>
                x.State is NodeState.Active or NodeState.Closed
                && string.Equals(HostOfRow(x), host, StringComparison.OrdinalIgnoreCase)
                && x.LeaseExpires - _leaseTtl > now - _leaseTtl / 2
            )
        )
        {
            // SE-2508: the nodes of a host do not go silent together. One busy with an import missed its last
            // heartbeats while another got one through 11.5 s into the cut, so the first was declared Dead 8 s before
            // the window opened. A lapsed lease waits one TTL for the window decision; another node of the host still
            // heard after that means this one failed on its own.
            if (now >= node.LeaseExpires + _leaseTtl)
                return false;
            if (_linkLossWaitLogged.GetValueOrDefault(node.Node) != node.LeaseExpires)
            {
                _linkLossWaitLogged[node.Node] = node.LeaseExpires;
                Console.WriteLine(
                    $"link-loss: lease of {node.Node} epoch={node.Epoch} on region host {host} lapsed at "
                        + $"{node.LeaseExpires:O} while another node of the host was heard; it waits up to "
                        + $"{node.LeaseExpires + _leaseTtl:O} for the host's window (SE-2508)"
                );
            }
            return true;
        }
        DateTimeOffset opened =
            window is { Resumed: { } resumed } && now - resumed < LinkLossQuiet
                ? window.Opened
                : node.LeaseExpires;
        _state.LinkLoss[host] = new LinkLossWindow { Opened = opened };
        PersistLinkLoss();
        Console.WriteLine(
            $"link-loss: no heartbeat from any node of region host {host} for a lease TTL; holding their leases and "
                + $"partitions for {hold:0.#} s from {opened:O}"
                + (opened != node.LeaseExpires ? " (the link flapped: the window continues)" : "")
                + "; balancing paused, no handover into or out of the host"
        );
        return LinkLossHeld(node, now);
    }

    /// <summary>
    /// SE-2365: whether the link-loss window of this node epoch's region host holds its lease right now (opening the
    /// window when it is due). The Gateway's held-source cap does not declare such a node Dead: the window's end does.
    /// </summary>
    public bool LinkLossHolds(string node, long epoch)
    {
        lock (_lock)
            return _state.Nodes.TryGetValue(node, out NodeRegistration? row)
                && row.Epoch == epoch
                && LinkLossHeld(row, _clock());
    }

    /// <summary>
    /// SE-2417: while a cut of <paramref name="host"/> would continue its last link-loss window: until when that is
    /// (<c>Before</c>) and when the continued window ends (<c>Ends</c>). Null when a cut would open a fresh window. A
    /// lapse within <see cref="LinkLossQuiet"/> of the window's return continues it from its first opening (see
    /// <see cref="LinkLossHeld"/>), so it can run out early or at once. The region relay and the Gateway's hold of its
    /// sessions must end by then, whatever their own hold says: their own hold may have ended before the return (its
    /// players rejoined) or never started (the window opened for a host-side restart), and a fresh hold would keep
    /// players on nodes the window has declared Dead. <paramref name="slack"/> widens the quiet: the relay notices a
    /// cut by its IPC timeout, which can come after the lapse that decides the continuation.
    /// </summary>
    public (DateTimeOffset Before, DateTimeOffset Ends)? LinkLossContinuation(
        string host,
        TimeSpan slack
    )
    {
        lock (_lock)
        {
            if (
                !RegionLinkHosts.TryGetValue(host, out double hold)
                || !_state.LinkLoss.TryGetValue(host, out LinkLossWindow? window)
                || window.Resumed is not { } resumed
                || _clock() - resumed >= LinkLossQuiet + slack
            )
                return null;
            return (resumed + LinkLossQuiet + slack, window.Opened + TimeSpan.FromSeconds(hold));
        }
    }

    /// <summary>
    /// A node's own heartbeat and its partition heartbeat are separate, so a cut lapses a region node's partition leases
    /// up to a heartbeat before the node's lease, while the window cannot open yet. Such a partition waits one more TTL
    /// for its node: lapsed by then, the window decides; still heartbeating, the partition expires as before. Caller
    /// holds _lock.
    /// </summary>
    /// SE-2199 (v-ll3): the same after a return. The window closes on the node's own heartbeat, and a partition that
    /// lapsed inside the window waits one TTL from the return for the node's partition heartbeat, as the node itself does
    /// (<see cref="LinkLossHeld"/>).
    private bool RegionPartitionGrace(
        NodeRegistration holder,
        PartitionOwnership owner,
        DateTimeOffset now
    ) =>
        HostOfRow(holder) is { } host
        && IsRegionHost(host)
        && holder.State is NodeState.Active or NodeState.Closed
        && holder.LeaseExpires > now
        && (
            now < owner.LeaseExpires + _leaseTtl
            || _state.LinkLoss.TryGetValue(host, out LinkLossWindow? window)
                && window is { Resumed: { } back, Expired: false }
                && owner.LeaseExpires <= back
                && now < back + _leaseTtl
        );

    /// <summary>
    /// SE-2444: a window opening, resuming or running out, and an epoch it declares Dead, are commit points. Left to
    /// the interval flush, a Gateway crash in the next minute would lose them, and the new process would open a full
    /// window again. They are rare, so the flush costs nothing. Caller holds _lock.
    /// </summary>
    private void PersistLinkLoss()
    {
        Persist();
        if (_dirty)
            FlushState();
    }

    /// <summary>
    /// A heartbeat of a node on a region host was accepted: its window, if open, closes. SE-2510: not while the Gateway
    /// has the host's region relay disconnected. The heartbeat leaked through the cut and the link is not back; taken
    /// as a return, the lapse a TTL later came past the quiet and opened a fresh window, so each leak added a TTL and a
    /// window of play the main host could lose. The lease it renewed still counts. Caller holds _lock.
    /// </summary>
    private void LinkLossHeard(NodeRegistration node, DateTimeOffset now)
    {
        if (
            HostOfRow(node) is not { } host
            || !_state.LinkLoss.TryGetValue(host, out LinkLossWindow? window)
            || window.Resumed != null
        )
            return;
        if (RegionRelayDownSince?.Invoke(host) is { } down)
        {
            if (_linkLossLeakLogged.GetValueOrDefault(host) != window.Opened)
            {
                _linkLossLeakLogged[host] = window.Opened;
                Console.WriteLine(
                    $"link-loss: a heartbeat of {node.Node} on region host {host} got through while its region relay "
                        + $"has been disconnected since {down:O}; the window holds on (SE-2510)"
                );
            }
            return;
        }
        window.Resumed = now;
        PersistLinkLoss();
        Console.WriteLine(
            $"link-loss: region host {host} is back after {(now - window.Opened).TotalSeconds:0.#} s "
                + (
                    window.Expired
                        ? "- after its window ran out; its old nodes fence on their next heartbeat"
                        : $"inside its {RegionLinkHosts.GetValueOrDefault(host):0.#} s window; nothing lost"
                )
                + $"; balancing resumes after {LinkLossQuiet.TotalSeconds:0} s of quiet"
        );
    }

    /// <summary>For the balancer: <c>link-loss &lt;host&gt;</c> while a window holds or within the quiet after a return.</summary>
    public string? LinkLossPause()
    {
        lock (_lock)
        {
            DateTimeOffset now = _clock();
            foreach ((string host, LinkLossWindow window) in _state.LinkLoss)
                if (LinkLossOpen(host, now))
                    return "link-loss " + host;
            foreach ((string host, LinkLossWindow window) in _state.LinkLoss)
                if (window.Resumed is { } resumed && now - resumed < LinkLossQuiet)
                    return "link-loss " + host + " (quiet after its return)";
            return null;
        }
    }

    /// <summary>
    /// SE-2197, for the Gateway: the hold window of the region host whose live node serves at <paramref name="endpoint"/>
    /// while that node is not Dead (null otherwise: a main-host node, an unknown endpoint, a node already declared Dead).
    /// A lost node link to such a node holds its clients instead of reconnecting them: the window may still keep it.
    /// </summary>
    public TimeSpan? LinkLossHoldAt(string endpoint)
    {
        lock (_lock)
        {
            NodeRegistration? node = LiveFirst(
                _state.Nodes.Values.Where(x =>
                    string.Equals(
                        x.Endpoint.TrimEnd('/'),
                        endpoint.TrimEnd('/'),
                        StringComparison.OrdinalIgnoreCase
                    )
                )
            );
            return
                node is { State: NodeState.Active or NodeState.Closed }
                && HostOfRow(node) is { } host
                && RegionLinkHosts.TryGetValue(host, out double hold)
                ? TimeSpan.FromSeconds(hold)
                : null;
        }
    }

    /// <summary>
    /// SE-2197, for a region relay's links to main-host nodes: <paramref name="host"/> is a region host whose link-loss
    /// window has not run out (not opened yet, open, or resumed). Null when it is not a region host or its window ran out.
    /// </summary>
    public TimeSpan? LinkLossHoldOfHost(string host)
    {
        lock (_lock)
        {
            if (!RegionLinkHosts.TryGetValue(host, out double hold))
                return null;
            return
                _state.LinkLoss.TryGetValue(host, out LinkLossWindow? window)
                && window.Resumed == null
                && !LinkLossOpen(host, _clock())
                ? null
                : TimeSpan.FromSeconds(hold);
        }
    }

    /// <summary>
    /// SE-2197, for a node's heartbeat answer: how long the node keeps the clients of a lost link to another host. A node
    /// of a region host gets its host's window; a node of the main host the longest region window (its links to region
    /// relays cross the cut too). 0: no region hosts, no hold.
    /// </summary>
    public double LinkLossHoldSecondsFor(string? host)
    {
        IReadOnlyDictionary<string, double> hosts = RegionLinkHosts;
        if (host != null && hosts.TryGetValue(host, out double hold))
            return hold;
        return hosts.Count == 0 ? 0 : hosts.Values.Max();
    }

    /// <summary>
    /// For a node's heartbeat answer: its region host's window, 0 on the main host. A region host's nodes cap their voxel
    /// journal fetches (SE-2326), and the World Authority keeps such a node's online players that long after its last
    /// report, as the Gateway keeps its relay's sessions (SE-2310).
    /// </summary>
    public double RegionHostHoldSecondsFor(string? host) =>
        host != null && RegionLinkHosts.TryGetValue(host, out double hold) ? hold : 0;

    /// <summary>/admin/v1/regions: per region host its node link (up, held, lost) and the seconds its window has left.</summary>
    public IReadOnlyList<RegionLinkState> LinkLossStatus()
    {
        lock (_lock)
        {
            DateTimeOffset now = _clock();
            var rows = new List<RegionLinkState>();
            foreach ((string host, double hold) in RegionLinkHosts)
            {
                _state.LinkLoss.TryGetValue(host, out LinkLossWindow? window);
                string state =
                    window == null || window.Resumed != null ? "up"
                    : LinkLossOpen(host, now) ? "held"
                    : "lost";
                double? left =
                    state == "held"
                        ? Math.Round(
                            (window!.Opened + TimeSpan.FromSeconds(hold) - now).TotalSeconds,
                            1
                        )
                        : null;
                rows.Add(
                    new RegionLinkState(host, state, hold, left, window?.Opened, window?.Resumed)
                );
            }
            return rows;
        }
    }

    /// <summary>
    /// §11: a save copy set that a region host's loss would leave without a main-host copy. With region hosts configured
    /// the replica queue keeps one usable copy of every save on a host that is not a region host, and copy trim never
    /// drops the last such copy. True when every counted host is a region host.
    /// </summary>
    private bool MainCopyMissing(IEnumerable<string?> hosts) =>
        RegionLinkHosts.Count != 0 && hosts.All(IsRegionHost);
}

internal sealed record RegionLinkState(
    string Host,
    string State,
    double HoldSeconds,
    double? HoldSecondsLeft,
    DateTimeOffset? Opened,
    DateTimeOffset? Resumed
);
