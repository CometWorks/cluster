namespace ClusterRegistry;

internal sealed partial class DirectGateway
{
    /// <summary>SE-3032: the characters of <paramref name="Source"/> a node shows as ghosts.</summary>
    internal sealed record CharacterView(string Source, long[] Characters);

    /// <summary>A body another node may show: where it is and who simulates it.</summary>
    /// <param name="Online">Its player plays now. The body of a player who left is shown too, but sees nothing.</param>
    internal sealed record CharacterBody(
        string Node,
        long Character,
        double X,
        double Y,
        double Z,
        bool Online = true
    );

    /// <summary>What sees or shoots from a node: a player's body (radius 0) or a unit.</summary>
    internal sealed record CharacterViewer(
        string Node,
        double X,
        double Y,
        double Z,
        double Radius
    );

    private volatile Dictionary<string, CharacterView[]> _nearbyCharacters = [];

    /// <summary>
    /// SE-3032: for every node, the living bodies of other nodes within <paramref name="range"/> of one of its
    /// players or units (<c>ghostCharacter.rangeMeters</c>; a unit counts, so a base without a player aims at an
    /// attacker on foot). The node shows each as a ghost character. A range of 0 lists none.
    /// </summary>
    internal static Dictionary<string, CharacterView[]> NearbyCharacters(
        IReadOnlyList<CharacterBody> bodies,
        IReadOnlyList<CharacterViewer> viewers,
        double range
    )
    {
        if (range <= 0 || bodies.Count == 0)
            return [];
        var shown = new HashSet<(string Viewer, string Source, long Character)>();
        foreach (CharacterBody body in bodies)
        foreach (CharacterViewer viewer in viewers)
        {
            if (
                viewer.Node == body.Node
                || shown.Contains((viewer.Node, body.Node, body.Character))
            )
                continue;
            double dx = viewer.X - body.X,
                dy = viewer.Y - body.Y,
                dz = viewer.Z - body.Z;
            if (Math.Sqrt(dx * dx + dy * dy + dz * dz) - viewer.Radius < range)
                shown.Add((viewer.Node, body.Node, body.Character));
        }
        return shown
            .GroupBy(x => x.Viewer)
            .ToDictionary(
                node => node.Key,
                node =>
                    node.GroupBy(x => x.Source)
                        .Select(source => new CharacterView(
                            source.Key,
                            source.Select(x => x.Character).Order().ToArray()
                        ))
                        .ToArray()
            );
    }

    /// <summary>The lists of the next heartbeat answers, from the places the nodes reported last.</summary>
    private void DiscoverCharacters(GatewayRegistry registry, UnitRow[] rows, ISet<string> served)
    {
        // Off: the nodes get no list, as before there were ghost characters.
        bool off =
            registry.HandoverConfig().Values.TryGetValue("ghostCharacter.enabled", out string? on)
            && bool.TryParse(on, out bool enabled)
            && !enabled;
        double range = off ? 0 : HandoverSetting("ghostCharacter.rangeMeters", 3000);
        CharacterBody[] bodies = registry
            .CharacterBodies()
            .Where(body => served.Contains(body.Node))
            .ToArray();
        if (range <= 0 || bodies.Length == 0)
        {
            _nearbyCharacters = [];
            return;
        }
        var viewers = bodies
            .Where(body => body.Online)
            .Select(body => new CharacterViewer(body.Node, body.X, body.Y, body.Z, 0))
            .ToList();
        foreach (UnitRow row in rows)
            if (
                !row.Offline
                && served.Contains(row.Owner.Node)
                && registry.UnitPlaceOf(row.Unit) is { } place
            )
                viewers.Add(
                    new CharacterViewer(row.Owner.Node, place.X, place.Y, place.Z, place.Radius)
                );
        _nearbyCharacters = NearbyCharacters(bodies, viewers, range);
    }
}

internal sealed partial class GatewayRegistry
{
    /// <summary>SE-3032: where the bodies of players who left the game are. Kept apart from the places of the online
    /// players, which keep units awake and pull them to a node.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<
        ulong,
        (CharacterPlace Place, DateTime At)
    > _offlineBodies = new();

    private void NoteOfflineBody(string node, CharacterUnitReport report, DateTime now) =>
        _offlineBodies[report.Client] = (
            new CharacterPlace(
                report.Client,
                node,
                report.Carrier,
                report.X,
                report.Y,
                report.Z,
                report.Speed,
                report.Fast
            ),
            now
        );

    /// <summary>SE-3032: the living bodies with a place reported in the last 10 s, by their entity.</summary>
    internal DirectGateway.CharacterBody[] CharacterBodies()
    {
        Dictionary<ulong, (CharacterPlace Place, bool Online)> places = CharacterPlaces()
            .ToDictionary(place => place.Client, place => (place, true));
        DateTime fresh = DateTime.UtcNow - TimeSpan.FromSeconds(10);
        foreach ((ulong client, (CharacterPlace place, DateTime at)) in _offlineBodies)
            if (at > fresh)
                places.TryAdd(client, (place, false));
        lock (_lock)
            return places
                .Values.Where(x =>
                    _state.CharacterUnits.TryGetValue(x.Place.Client, out CharacterUnitRow? row)
                    && row is { Character: not 0, Dead: false, Transit: false }
                    && row.Node == x.Place.Node
                )
                .Select(x => new DirectGateway.CharacterBody(
                    x.Place.Node,
                    _state.CharacterUnits[x.Place.Client].Character,
                    x.Place.X,
                    x.Place.Y,
                    x.Place.Z,
                    x.Online
                ))
                .ToArray();
    }
}

internal static partial class SelfTest
{
    private static void TestGhostCharacterDiscovery()
    {
        DirectGateway.CharacterBody[] bodies =
        [
            new("eu", 7, 0, 0, 0),
            new("us", 8, 500, 0, 0),
            new("far", 9, 9000, 0, 0),
        ];
        List<DirectGateway.CharacterViewer> viewers =
        [
            .. bodies.Select(b => new DirectGateway.CharacterViewer(b.Node, b.X, b.Y, b.Z, 0)),
            // A base of "far" with no player near: its edge is 2,900 m from body 8.
            new("far", 3500, 0, 0, 100),
        ];
        var result = DirectGateway.NearbyCharacters(bodies, viewers, 3000);
        Assert(result["us"] is [{ Source: "eu", Characters: [7] }]);
        Assert(result["eu"] is [{ Source: "us", Characters: [8] }]);
        Assert(result["far"] is [{ Source: "us", Characters: [8] }]);
        Assert(DirectGateway.NearbyCharacters(bodies, viewers, 0).Count == 0);
        Assert(DirectGateway.NearbyCharacters(bodies, viewers, 400).Count == 0);
        // The body of a player who left is shown, and shows nothing (DiscoverCharacters makes no viewer of it).
        using var bed = new UnitBed();
        Report(bed, "one", Body(bed.NowMs, x: 500) with { Online = false });
        Assert(bed.Registry.CharacterPlaces().Length == 0);
        Assert(bed.Registry.CharacterBodies() is [{ Node: "one", X: 500, Online: false }]);
        Report(bed, "one", Body(bed.NowMs + 1, x: 600));
        Assert(bed.Registry.CharacterBodies() is [{ X: 600, Online: true }]);
        // Two bodies of one node never show each other.
        Assert(
            DirectGateway
                .NearbyCharacters(
                    [new("eu", 7, 0, 0, 0), new("eu", 6, 1, 0, 0)],
                    [new("eu", 0, 0, 0, 0)],
                    3000
                )
                .Count == 0
        );
    }
}
