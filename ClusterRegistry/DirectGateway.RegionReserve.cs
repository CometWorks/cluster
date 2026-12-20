using System.Collections.Concurrent;

namespace ClusterRegistry;

/// <summary>
/// SE-2196 (Plan/MultiRegion.md §12): the per-region slot reserve at admission, and the chat line a player gets when
/// their area is hosted in another region and when it is back in theirs.
/// </summary>
internal sealed partial class DirectGateway
{
    private RegionPolicy Policy =>
        TestRegionPolicy ?? _options.RegionPolicy ?? RegionPolicy.Default;

    /// <summary>region-notice self-test: switches the notice settings without a new Gateway.</summary>
    internal RegionPolicy? TestRegionPolicy;

    /// <summary>When each player's last admitted session ended, for the reconnect grace of the reserve.</summary>
    private readonly ConcurrentDictionary<ulong, DateTime> _leftAt = new();

    /// <summary>
    /// The slots other regions' reserves still hold against a player joining through <paramref name="region"/>.
    /// Bots have no region and no reserve: their own region holds nothing for them, and they count only in the
    /// cluster total. A player whose session ended within the reconnect grace keeps their slot.
    /// </summary>
    private int ReservedForOthers(ulong clientId, string region)
    {
        RegionPolicy policy = Policy;
        if (policy.Reserve.Count == 0)
            return 0;
        if (
            _leftAt.TryGetValue(clientId, out DateTime left)
            && (DateTime.UtcNow - left).TotalSeconds <= policy.ReconnectGraceSeconds
        )
            return 0;
        CostModel model = _costModel;
        Dictionary<string, int> online = [];
        foreach (ClientSession session in _clients.Values)
            if (
                session.Credential != null
                && session.ClientId != clientId
                && !IgnoredForRegion(session.ClientId, model)
            )
                online[session.IngressRegion] = online.GetValueOrDefault(session.IngressRegion) + 1;
        return AdmissionBook.ReservedForOthers(
            IgnoredForRegion(clientId, model) ? null : region,
            policy.Reserve,
            online
        );
    }

    private void LogReserveRefusal(ulong clientId, string region, int players, int held)
    {
        if (_admission.ReserveRefuses(players, held) && players < _admission.Settings.MemberLimit)
            Console.Error.WriteLine(
                $"Rejected client {clientId} through region {region}: All open slots are reserved for players of other regions"
                    + $" ({players} online, {held} held for other regions, cap {_admission.Settings.MemberLimit})"
            );
    }

    private void RecordLeft(ClientSession session)
    {
        if (session.Credential == null)
            return;
        DateTime now = DateTime.UtcNow;
        _leftAt[session.ClientId] = now;
        if (_leftAt.Count > 4096)
            foreach ((ulong id, DateTime at) in _leftAt)
                if ((now - at).TotalSeconds > Policy.ReconnectGraceSeconds)
                    _leftAt.TryRemove(id, out _);
    }

    private sealed class RegionNoticeState
    {
        public bool Cross;
        public DateTime Since;
        public bool Announced;
        public DateTime LastAway = DateTime.MinValue;
        public DateTime LastBack = DateTime.MinValue;
    }

    /// <summary>Per player: where their route stands for the notice. Balance loop thread only.</summary>
    private readonly Dictionary<ulong, RegionNoticeState> _regionNotices = [];

    /// <summary>Notice lines sent, and lines the repeat limit held back.</summary>
    private long _regionNoticesSent,
        _regionNoticesHeld;

    /// <summary>region-notice self-test: receives (node, client, text) instead of the node's player-chat route.</summary>
    internal Action<string, ulong, string>? TestNoticeSink;

    /// <summary>
    /// §12.2, once per balance pass: a player whose partition sits on a node of another region than the relay they
    /// joined through gets one line once that has held for <c>delaySeconds</c>, and one when it is local again for
    /// as long. At most one line per player and direction per <c>repeatSeconds</c>; a line the limit holds back is
    /// not sent later.
    /// </summary>
    private void RegionNoticePass(
        (ServedNode Node, PartitionReport Report)[] reports,
        CostModel model,
        DateTime now
    )
    {
        if (!Policy.Notice.Enabled)
        {
            _regionNotices.Clear();
            return;
        }
        RegionNoticeOnce(
            reports.SelectMany(x =>
                x.Report.Partitions.SelectMany(p => p.Clients).Select(client => (client, x.Node))
            ),
            model,
            now
        );
        HeldNoticePass(reports, now);
    }

    /// <summary>The cross-region notice for each (client, the node that simulates it); SE-2943 feeds it the character
    /// rows instead of the partitions.</summary>
    private void RegionNoticeOnce(
        IEnumerable<(ulong Client, ServedNode Node)> players,
        CostModel model,
        DateTime now
    )
    {
        RegionPolicy policy = Policy;
        RegionNoticeOptions notice = policy.Notice;
        if (!notice.Enabled)
        {
            _regionNotices.Clear();
            return;
        }
        HashSet<ulong> seen = [];
        foreach ((ulong client, ServedNode node) in players)
        {
            string nodeRegion = RegionOfNode(node.Node);
            {
                if (
                    IgnoredForRegion(client, model)
                    || IngressRegionOf(client) is not { } ingress
                    || !seen.Add(client)
                )
                    continue;
                bool cross = ingress != nodeRegion;
                if (!_regionNotices.TryGetValue(client, out RegionNoticeState? state))
                    _regionNotices[client] = state = new RegionNoticeState
                    {
                        Cross = cross,
                        Since = now,
                    };
                else if (state.Cross != cross)
                {
                    state.Cross = cross;
                    state.Since = now;
                }
                if (
                    state.Cross == state.Announced
                    || (now - state.Since).TotalSeconds < notice.DelaySeconds
                )
                    continue;
                state.Announced = state.Cross;
                DateTime last = cross ? state.LastAway : state.LastBack;
                if ((now - last).TotalSeconds < notice.RepeatSeconds)
                {
                    _regionNoticesHeld++;
                    continue;
                }
                if (cross)
                    state.LastAway = now;
                else
                    state.LastBack = now;
                _regionNoticesSent++;
                string text = cross
                    ? notice.AwayText.Replace("{region}", policy.DisplayName(nodeRegion))
                    : notice.BackText;
                Console.WriteLine(
                    $"Region notice: client {client} ({ingress}) on {node.Node} ({nodeRegion}): {(cross ? "away" : "back")}"
                );
                SendPlayerChat(node, client, text);
            }
        }
        foreach (ulong gone in _regionNotices.Keys.Where(id => !seen.Contains(id)).ToArray())
            if (!_clients.ContainsKey(gone))
                _regionNotices.Remove(gone);
    }

    /// <summary>SE-2235: a held partition's notice state, and who heard which line.</summary>
    private sealed class HeldNoticeState
    {
        public bool Held = true;
        public DateTime ResumedAt;
        public readonly HashSet<ulong> ToldPaused = [];
        public readonly HashSet<ulong> ToldResumed = [];

        /// <summary>SE-2199: clients skipped while switching; they hear the current line when the switch ends.</summary>
        public readonly HashSet<ulong> AfterSwitch = [];
    }

    /// <summary>SE-2199: the last held line each client was sent: which partition and line, to which node, when.</summary>
    private readonly Dictionary<
        ulong,
        (ulong Partition, bool Held, string Node, DateTime At)
    > _lastHeldLine = [];

    /// <summary>
    /// SE-2199: a line sent this shortly before the client's switch to another node ended may have reached the node it
    /// was leaving after its capture (real-client case 2: the resumed line and the next handover in the same second).
    /// </summary>
    internal static readonly TimeSpan HeldLineOvertaken = TimeSpan.FromSeconds(10);

    private readonly Dictionary<ulong, HeldNoticeState> _heldNotices = [];

    /// <summary>SE-2235: how long after a release a player who arrives on the partition still gets the resumed line.</summary>
    internal static readonly TimeSpan HeldResumeWindow = TimeSpan.FromSeconds(120);

    /// <summary>
    /// SE-2235, per balance pass: a player who reaches a held partition after the paused line went out (a rejoin, a
    /// join that was held off as "partition is moving") hears it now, and one who arrives within
    /// <see cref="HeldResumeWindow"/> after the release hears the resumed line, so a session that ended during the hold
    /// is not left without either.
    /// </summary>
    private void HeldNoticePass((ServedNode Node, PartitionReport Report)[] reports, DateTime now)
    {
        RegionNoticeOptions notice = Policy.Notice;
        lock (_heldNotices)
        {
            foreach (
                ulong done in _heldNotices
                    .Where(x => !x.Value.Held && now - x.Value.ResumedAt > HeldResumeWindow)
                    .Select(x => x.Key)
                    .ToArray()
            )
                _heldNotices.Remove(done);
            foreach (
                ulong gone in _lastHeldLine
                    .Where(x => !_heldNotices.ContainsKey(x.Value.Partition))
                    .Select(x => x.Key)
                    .ToArray()
            )
                _lastHeldLine.Remove(gone);
            foreach ((ServedNode node, PartitionReport report) in reports)
            foreach (PartitionInfo partition in report.Partitions)
            {
                if (!_heldNotices.TryGetValue(partition.Id, out HeldNoticeState? state))
                    continue;
                foreach (ulong client in partition.Clients)
                {
                    if (!(state.Held ? state.ToldPaused : state.ToldResumed).Add(client))
                        continue;
                    SendHeldLine(node, client, partition.Id, state.Held, notice);
                }
            }
        }
    }

    private void SendHeldLine(
        ServedNode node,
        ulong client,
        ulong partition,
        bool held,
        RegionNoticeOptions notice
    )
    {
        Interlocked.Increment(ref _regionNoticesSent);
        lock (_heldNotices)
            _lastHeldLine[client] = (partition, held, node.Node, DateTime.UtcNow);
        Console.WriteLine(
            $"Region notice: client {client} on {node.Node}: partition {partition} {(held ? "paused" : "resumed")}"
        );
        SendPlayerChat(node, client, held ? notice.PausedText : notice.ResumedText);
    }

    private void SendPlayerChat(ServedNode node, ulong client, string text)
    {
        if (TestNoticeSink is { } sink)
        {
            sink(node.Node, client, text);
            return;
        }
        string url = ClusterUrl(node.Control, "player-chat") + $"?steamId={client}";
        _ = _http
            .PostAsync(url, new StringContent(text))
            .ContinueWith(task =>
            {
                if (task.IsFaulted)
                    Console.Error.WriteLine(
                        $"Region notice to {client} on {node.Node} failed: {task.Exception?.GetBaseException().Message}"
                    );
                else
                    using (HttpResponseMessage response = task.Result)
                    {
                        string body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                        if (!response.IsSuccessStatusCode || !body.Contains("\"delivered\":true"))
                            Console.WriteLine(
                                $"Region notice to {client} on {node.Node} not delivered: {(int)response.StatusCode} {body.Trim()}"
                            );
                    }
            });
    }

    /// <summary>region-notice self-test: one notice pass on the given reports and clock.</summary>
    internal void RegionNoticePassForTest(
        (PartitionReport Report, string Node)[] nodes,
        CostModel model,
        DateTime now
    ) =>
        RegionNoticePass(
            [
                .. nodes.Select(x =>
                    (
                        new ServedNode(
                            x.Node,
                            1,
                            "",
                            new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0)
                        ),
                        x.Report
                    )
                ),
            ],
            model,
            now
        );

    internal (long Sent, long Held) RegionNoticeCounts => (_regionNoticesSent, _regionNoticesHeld);

    /// <summary>held-partition-notice self-test: the (node, client) pairs on a partition instead of the live sessions.</summary>
    internal Func<ulong, IEnumerable<(string Node, ulong Client)>>? TestHeldRecipients;

    /// <summary>SE-2199 self-test seam: recipients that are not attached on their node yet.</summary>
    internal HashSet<ulong>? TestHeldNotOnNode;

    // SE-2199 (0.3.48, cases 1/eu and 6/us): a node that answered the adopt has the client as a player, whatever the
    // relay's attach state says. Every client of those runs linked to eu1-node-0 got its line only from the next pass.
    /// <summary>
    /// SE-2199 (0.3.50 cases 1/eu, 2/us, 6/eu): the clients the handover that raised a held line carries. A session's
    /// registry route is the one it joined with and can name another partition by now; those clients then got their
    /// line only from the next notice pass, which waits for the frozen node's report (42 s instead of 20 s).
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<
        ulong,
        ulong[]
    > _heldHandoverClients = new();

    private void NoteHeldClients(ulong partition, IEnumerable<ulong> clients) =>
        _heldHandoverClients[partition] = clients.ToArray();

    private static bool OnItsNode(ClientSession session)
    {
        lock (session.RelayLock)
            return session.Link is { } link
                && (
                    ReferenceEquals(session.AdoptedLink, link)
                    || !session.SwitchingBackend && ReferenceEquals(session.AttachedLink, link)
                );
    }

    private static string BindingNote(ClientSession session)
    {
        lock (session.RelayLock)
            return $"link={session.Link?.Endpoint} attached={session.AttachedLink?.Endpoint} "
                + $"attaching={session.AttachingLink?.Endpoint} adopted={session.AdoptedLink?.Endpoint} "
                + $"switching={session.SwitchingBackend}";
    }

    /// <summary>
    /// SE-2199: the node a held-partition line goes to: the served node whose backend is the client's link, else the
    /// node the client is routed to.
    /// </summary>
    internal static string NoticeNode(
        string routed,
        System.Net.IPEndPoint? attached,
        IEnumerable<(string Node, System.Net.IPEndPoint Backend)> served
    ) =>
        attached == null
            ? routed
            : served.Where(x => attached.Equals(x.Backend)).Select(x => x.Node).FirstOrDefault()
                ?? routed;

    /// <summary>
    /// SE-2235: tells the players on <paramref name="partition"/> that their area is paused (<paramref name="held"/>)
    /// because a region link failed while it moved and its source stays frozen until the target is fenced, or that it
    /// runs again. Same private chat route and <c>regionNotice.enabled</c> switch as the cross-region line. The
    /// handover code calls it through its held-partition seam.
    /// </summary>
    internal void HeldPartitionNotice(ulong partition, bool held)
    {
        RegionNoticeOptions notice = Policy.Notice;
        if (!notice.Enabled)
            return;
        HeldNoticeState state;
        lock (_heldNotices)
        {
            if (!_heldNotices.TryGetValue(partition, out state!))
                _heldNotices[partition] = state = new HeldNoticeState();
            if (held && !state.Held)
            {
                state.ToldPaused.Clear();
                state.ToldResumed.Clear();
            }
            state.Held = held;
            if (!held)
                state.ResumedAt = DateTime.UtcNow;
        }
        // SE-2199 (real-client freeze case 1): a client still switching, or not attached where it is routed (on its way
        // back to the source of a rolled-back handover, say), is not a player there yet and would not see the line. It
        // hears it when the switch ends (HeldLinesAfterSwitch) or from the next pass that finds it on the partition
        // (HeldNoticePass). A client the open handover already adopted where it is attached hears it now (package v: the
        // re-adopt on a held source, the tee wait for a silent source).
        // The line goes to the node the client is attached to. Until the commit that can be a handover's target while
        // the routed node is its source: the clients adopted on the target while the Gateway waits for a silent
        // source's tee (the join review of package t).
        ServedNode[] served = ServedNodes();
        ulong[] carried = held
            ? _heldHandoverClients.TryGetValue(partition, out ulong[]? named)
                ? named
                : []
            : _heldHandoverClients.TryRemove(partition, out ulong[]? released)
                ? released
                : [];
        IEnumerable<(string Node, ulong Client, bool OnNode)> recipients =
            TestHeldRecipients
                ?.Invoke(partition)
                .Select(x => (x.Node, x.Client, TestHeldNotOnNode?.Contains(x.Client) != true))
            ?? _clients
                .Values.Select(x => (Session: x, Route: x.RegistryRoute))
                .Where(x => x.Route?.Partition == partition || carried.Contains(x.Session.ClientId))
                .Select(x =>
                    (
                        NoticeNode(
                            x.Route?.Node ?? "",
                            x.Session.Link?.Endpoint,
                            served.Select(n => (n.Node, n.Backend))
                        ),
                        x.Session.ClientId,
                        OnItsNode(x.Session)
                    )
                );
        foreach ((string nodeName, ulong client, bool onNode) in recipients)
        {
            if (!onNode)
            {
                lock (_heldNotices)
                    state.AfterSwitch.Add(client);
                ClientSession? waiting = _clients.Values.FirstOrDefault(x => x.ClientId == client);
                Console.WriteLine(
                    $"Region notice: client {client} on {nodeName}: partition {partition} {(held ? "paused" : "resumed")} "
                        + $"waits for the end of its switch ({(waiting == null ? "no session" : BindingNote(waiting))})"
                );
                continue;
            }
            ServedNode node =
                served.FirstOrDefault(x => x.Node == nodeName)
                ?? new ServedNode(
                    nodeName,
                    0,
                    "",
                    new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0)
                );
            if (string.IsNullOrEmpty(node.Control) && TestNoticeSink == null)
            {
                Console.WriteLine(
                    $"Region notice: client {client}: partition {partition} {(held ? "paused" : "resumed")} has no served "
                        + $"node to go to ('{nodeName}')"
                );
                continue;
            }
            lock (_heldNotices)
            {
                state.AfterSwitch.Remove(client);
                if (!(held ? state.ToldPaused : state.ToldResumed).Add(client))
                    continue;
            }
            SendHeldLine(node, client, partition, held, notice);
        }
    }

    /// <summary>
    /// SE-2199 (real-client cases 1 and 2 on package t): the end of a client's switch, on <paramref name="nodeName"/>.
    /// A line the client was skipped for while switching goes out now, not at the next balance pass, which waits on a
    /// frozen node's report (case 1: paused at 42 s instead of right after the re-adopt at 20 s). A line sent shortly
    /// before the switch to the node the client has just left is sent again here (case 2: the resumed line went to the
    /// source as the next handover captured the client).
    /// </summary>
    private void HeldLinesAfterSwitch(ulong client, string? nodeName, ServedNode[] served)
    {
        RegionNoticeOptions notice = Policy.Notice;
        if (!notice.Enabled || nodeName == null)
            return;
        List<(ulong Partition, bool Held)> lines = [];
        lock (_heldNotices)
        {
            if (_heldNotices.Count == 0)
                return;
            foreach ((ulong partition, HeldNoticeState state) in _heldNotices)
                if (
                    state.AfterSwitch.Remove(client)
                    && (state.Held ? state.ToldPaused : state.ToldResumed).Add(client)
                )
                    lines.Add((partition, state.Held));
            if (
                lines.Count == 0
                && _lastHeldLine.TryGetValue(client, out var last)
                && last.Node != nodeName
                && DateTime.UtcNow - last.At < HeldLineOvertaken
                && _heldNotices.TryGetValue(last.Partition, out HeldNoticeState? current)
                && current.Held == last.Held
            )
                lines.Add((last.Partition, last.Held));
        }
        ServedNode? node =
            served.FirstOrDefault(x => x.Node == nodeName)
            ?? (
                TestNoticeSink != null
                    ? new ServedNode(
                        nodeName,
                        0,
                        "",
                        new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0)
                    )
                    : null
            );
        if (node == null)
            return;
        foreach ((ulong partition, bool held) in lines)
            SendHeldLine(node, client, partition, held, notice);
    }

    private void HeldLinesAfterSwitch(ClientSession session)
    {
        lock (_heldNotices)
            if (_heldNotices.Count == 0)
                return;
        try
        {
            ServedNode[] served = ServedNodes();
            string? routed = session.RegistryRoute?.Node;
            System.Net.IPEndPoint? attached = session.Link?.Endpoint;
            string? node =
                routed != null
                    ? NoticeNode(routed, attached, served.Select(n => (n.Node, n.Backend)))
                : attached == null ? null
                : served
                    .Where(x => attached.Equals(x.Backend))
                    .Select(x => x.Node)
                    .FirstOrDefault();
            HeldLinesAfterSwitch(session.ClientId, node, served);
        }
        catch (Exception e)
        {
            // A notice never fails the switch it follows.
            Console.Error.WriteLine(
                $"Held-partition lines after the switch of client {session.ClientId} failed: {e.Message}"
            );
        }
    }

    /// <summary>SE-2199 self-test: whether a held line raised now would reach the client.</summary>
    /// <summary>SE-2199 self-test: the relay has not seen the client's AttachAck on its current link (yet).</summary>
    internal void LagAttachForTest(ulong client)
    {
        foreach (ClientSession session in _clients.Values.Where(x => x.ClientId == client))
            lock (session.RelayLock)
                session.AttachedLink = null;
    }

    /// <summary>SE-2199 self-test: the client's registry route names another partition, as a join-time route can.</summary>
    internal void RouteElsewhereForTest(ulong client, ulong partition)
    {
        foreach (ClientSession session in _clients.Values.Where(x => x.ClientId == client))
            lock (session.RelayLock)
                session.RegistryRoute = session.RegistryRoute is { } route
                    ? route with
                    {
                        Partition = partition,
                    }
                    : new ClientRoute(client, partition, "elsewhere", 1, 1, "127.0.0.1:1");
    }

    internal bool HeldLineReachesForTest(ulong client) =>
        _clients.Values.Any(x => x.ClientId == client && OnItsNode(x));

    /// <summary>SE-2199 self-test: the end of a switch of <paramref name="client"/> on <paramref name="node"/>.</summary>
    internal void HeldSwitchEndedForTest(ulong client, string node) =>
        HeldLinesAfterSwitch(client, node, []);
}
