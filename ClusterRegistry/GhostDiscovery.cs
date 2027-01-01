namespace ClusterRegistry;

internal sealed partial class DirectGateway
{
    /// <param name="Silent">SE-3007: the source answers nothing just now and isn't dead. The ghosts of its grids stay as
    /// they are.</param>
    internal sealed record GridView(string Source, long[] Grids, double Gap, bool Silent = false);

    /// <param name="AsOf">The Registry's time (ms) when they were made.</param>
    private sealed record NearbyLists(long AsOf, Dictionary<string, GridView[]> Lists);

    private volatile NearbyLists _nearbyGrids = new(0, []);

    /// <summary>
    /// SE-3007: when each node reported last. A node that stands still for a while (a long frame, a garbage collection)
    /// is still the owner of its grids and has its players, so both stay in <see cref="NearbyGrids"/> with the places it
    /// reported last. Without them the other nodes dropped its ghosts once <c>ghost.leaseSeconds</c> were over and built
    /// them again when it was back, and with them every client near did.
    /// </summary>
    internal sealed class NodeSilences
    {
        // The game's heartbeat and the pass come once a second, and the places count for 10 s.
        private static readonly TimeSpan Late = TimeSpan.FromSeconds(3),
            Recovers = TimeSpan.FromSeconds(10);

        private sealed record Entry(long Epoch, DateTime Heard, DateTime Before, DateTime Until);

        private readonly Dictionary<string, Entry> _nodes = [];

        /// <summary>The node reported. Its first places can come later than its first report after a silence, so the
        /// ones from before it count a while longer.</summary>
        internal void Heard(string node, long epoch, DateTime now)
        {
            Entry? last = Of(node, epoch);
            _nodes[node] =
                last != null && now - last.Heard > Late
                    ? new Entry(epoch, now, last.Heard, now + Recovers)
                    : new Entry(epoch, now, last?.Before ?? now, last?.Until ?? now);
        }

        /// <summary>The node was heard at this epoch, so its silence is one of a node that had grids to show.</summary>
        internal bool Known(string node, long epoch) => Of(node, epoch) != null;

        /// <summary>The time to judge the age of the node's places at.</summary>
        internal DateTime AsOf(string node, bool silent, DateTime now) =>
            !_nodes.TryGetValue(node, out Entry? entry) ? now
            : now < entry.Until ? entry.Before
            : silent ? entry.Heard
            : now;

        private Entry? Of(string node, long epoch) =>
            _nodes.TryGetValue(node, out Entry? entry) && entry.Epoch == epoch ? entry : null;
    }

    private readonly NodeSilences _nodeSilences = new();

    /// <summary>The serving nodes without a report in this pass. One that the Registry holds for dead serves no more.
    /// </summary>
    private ServedNode[] _unheardNodes = [];

    /// <summary>The lists of the next heartbeat answers.</summary>
    private void DiscoverGrids(
        GatewayRegistry registry,
        UnitRow[] rows,
        HashSet<string> served,
        double fastMps,
        double wake,
        DateTime now
    )
    {
        HashSet<string> silent =
        [
            .. _unheardNodes
                .Where(x =>
                    _nodeSilences.Known(x.Node, x.Epoch) && registry.HasLiveNode(x.Node, x.Epoch)
                )
                .Select(x => x.Node),
        ];
        DateTime AsOf(string node) => _nodeSilences.AsOf(node, silent.Contains(node), now);
        UnitPlace? PlaceOf(UnitRow row) => registry.UnitPlaceOf(row.Unit, AsOf(row.Owner.Node));
        CharacterPlace[] places = registry.CharacterPlaces(AsOf);
        List<PlayerPlace> players = PlayersOf(places, served.Union(silent).ToHashSet(), fastMps);
        long asOf = registry.NowMs;
        players.AddRange(
            BodiesToCome(places, body => NearbyGrids(rows, PlaceOf, [body], served, silent, wake))
        );
        _nearbyGrids = new(asOf, NearbyGrids(rows, PlaceOf, players, served, silent, wake));
    }

    internal static Dictionary<string, GridView[]> NearbyGrids(
        IEnumerable<UnitRow> rows,
        Func<UnitRow, UnitPlace?> placeOf,
        List<PlayerPlace> players,
        ISet<string> served,
        ISet<string> silent,
        double wake
    )
    {
        var viewers = players
            .GroupBy(p => p.Node)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var result = viewers.Keys.ToDictionary(node => node, _ => new List<GridView>());
        if (viewers.Count == 0)
            return [];
        foreach (var row in rows)
        {
            if (
                row.Offline
                || !served.Contains(row.Owner.Node) && !silent.Contains(row.Owner.Node)
                || placeOf(row) is not { ViewGrids.Length: > 0 } place
            )
                continue;
            foreach (var (node, here) in viewers)
            {
                if (node == row.Owner.Node)
                    continue;
                double gap = Nearest(here, place.X, place.Y, place.Z, place.Radius, _ => true).Gap;
                if (gap < wake)
                    result[node]
                        .Add(
                            new GridView(
                                row.Owner.Node,
                                place.ViewGrids,
                                gap,
                                silent.Contains(row.Owner.Node)
                            )
                        );
            }
        }
        return result.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.OrderBy(view => view.Gap).ToArray()
        );
    }
}

internal static partial class SelfTest
{
    private static void TestGhostDiscovery()
    {
        var row = new UnitRow { Unit = 11, Owner = new UnitNode("eu", 1) };
        var place = new UnitPlace(810, 0, 0, 10, false, ViewGrids: [11, 12]);
        List<DirectGateway.PlayerPlace> players =
        [
            new("eu", 0, 0, 0, 0),
            new("us", -4000, 0, 0, 0),
            new("us", 0, 0, 0, 0),
            new("far", 4500, 0, 0, 0),
        ];
        HashSet<string> served = ["eu", "us", "far"],
            none = [];
        var result = DirectGateway.NearbyGrids([row], _ => place, players, served, none, 3000);
        Assert(result["us"] is [{ Source: "eu", Gap: 800, Grids: [11, 12] }]);
        Assert(result["eu"].Length == 0 && result["far"].Length == 0);
        Assert(
            DirectGateway.NearbyGrids([row], _ => null, players, served, none, 3000)["us"].Length
                == 0
        );
        row.Offline = true;
        Assert(
            DirectGateway.NearbyGrids([row], _ => place, players, served, none, 3000)["us"].Length
                == 0
        );
        Assert(DirectGateway.NearbyGrids([row], _ => place, [], served, none, 3000).Count == 0);

        // SE-3398: a body to come waits for what is around it, as far as the receiver says that it lacks it.
        HashSet<long> around = [11, 12];
        bool Waits(IReadOnlySet<long>? near, long asOf, long[] lacks, long now = 2000) =>
            DirectGateway.LacksAround(near, new(asOf, lacks), 1000, now, 30_000);
        // No list was made for the body yet, or the receiver speaks of an older one.
        Assert(Waits(null, 1500, []));
        Assert(Waits(around, 1000, []));
        // What else the receiver lacks holds up no body, and nothing does for good.
        Assert(Waits(around, 1001, [7, 12]));
        Assert(!Waits(around, 1001, [7]));
        Assert(!Waits(around, 1001, [12], 31_000));
        // A node of an older build says nothing.
        Assert(!DirectGateway.LacksAround(null, null, 1000, 1000, 30_000));

        // SE-3007: "eu" stands still. Its grids are listed and marked, and its players keep their own list.
        row.Offline = false;
        var here = new UnitRow { Unit = 21, Owner = new UnitNode("us", 1) };
        served = ["us", "far"];
        result = DirectGateway.NearbyGrids(
            [row, here],
            _ => place,
            players,
            served,
            new HashSet<string> { "eu" },
            3000
        );
        Assert(result["us"] is [{ Source: "eu", Silent: true, Grids: [11, 12] }]);
        Assert(result["eu"] is [{ Source: "us", Silent: false }]);
        // Dead, or its unit is another node's now: as ever, and never listed twice.
        result = DirectGateway.NearbyGrids([row], _ => place, players, served, none, 3000);
        Assert(result["us"].Length == 0);
        row.Owner = new UnitNode("far", 1);
        result = DirectGateway.NearbyGrids(
            [row],
            _ => place,
            players,
            served,
            new HashSet<string> { "eu" },
            3000
        );
        Assert(result["us"] is [{ Source: "far", Silent: false }]);

        // The places of a node count as of its last report, also in the first seconds after a silence.
        var silences = new DirectGateway.NodeSilences();
        DateTime start = DateTime.UtcNow;
        DateTime At(double seconds) => start.AddSeconds(seconds);
        Assert(!silences.Known("eu", 1) && silences.AsOf("eu", true, At(5)) == At(5));
        silences.Heard("eu", 1, At(0));
        silences.Heard("eu", 1, At(1));
        Assert(silences.Known("eu", 1) && !silences.Known("eu", 2));
        Assert(silences.AsOf("eu", false, At(1.5)) == At(1.5));
        Assert(silences.AsOf("eu", true, At(13)) == At(1));
        silences.Heard("eu", 1, At(13));
        silences.Heard("eu", 1, At(14));
        Assert(silences.AsOf("eu", false, At(14)) == At(1));
        Assert(silences.AsOf("eu", true, At(18)) == At(1));
        Assert(silences.AsOf("eu", false, At(23)) == At(23));
        // A restarted node has no places from before.
        silences.Heard("eu", 2, At(24));
        Assert(silences.AsOf("eu", false, At(24)) == At(24));
    }
}
