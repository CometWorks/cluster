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

    /// <summary>region-notice self-test: one notice pass over (client, node) pairs on the given clock.</summary>
    internal void RegionNoticeOnceForTest(
        IEnumerable<(ulong Client, string Node)> players,
        CostModel model,
        DateTime now
    ) =>
        RegionNoticeOnce(
            players.Select(x =>
                (
                    x.Client,
                    new ServedNode(
                        x.Node,
                        1,
                        "",
                        new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0)
                    )
                )
            ),
            model,
            now
        );

    internal (long Sent, long Held) RegionNoticeCounts => (_regionNoticesSent, _regionNoticesHeld);
}
