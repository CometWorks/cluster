namespace ClusterRegistry;

/// <summary>
/// SE-3063: units that stay in the Gateway's region. On Octahedron a player of the US took a station, and at times
/// not its shipyard, across the region link by respawning or standing there, and the next region move brought it back.
/// A plugin declares which grids belong at home (<c>CometWorks.Cluster.StayHome.v1</c> on the node), the owner reports
/// it with the unit's place (<see cref="UnitPlace.StayHome"/>) and the unit's row keeps it, for an offline unit and
/// over a Gateway restart.
///
/// Every rule that would put such a unit on a node of another region gets <see cref="HomeFor"/> instead: its own node,
/// else the home node with the fewest units. Players of another region count as players of that node, so they load the
/// unit and keep it loaded there. Inside the region it moves like any unit. What wants to be with it comes to it: a ship
/// on a contact course (<see cref="UnitContactCourse.Keeps"/>), a player on foot by the hop rule, and a dead player who
/// respawns there by <see cref="SummonHome"/>. The region tier leaves the unit and what is beside it where they are.
///
/// SE-3098: a dead player whose session is in another region goes to any other unit in its own region the same way
/// (<see cref="StaysForPlayer"/>). A US player selected an EU station and then its base in the US, and the base came to
/// the EU with everyone aboard until the region tier brought it back.
///
/// SE-3377: the same when another player is aboard the unit, whatever region the dead player is from. An EU player
/// selected a friend's base in the US again and again, and it left with the friend aboard each time.
///
/// An administrator's pin and the lobby's win. Without a serving home node that stays, the declaration doesn't count.
/// Off with <c>unit.stayHome</c> false.
/// </summary>
internal sealed partial class DirectGateway
{
    /// <summary>The serving nodes of the Gateway's region that neither retire nor are held in a link loss, the one with
    /// the fewest units first, as of the last placement pass; empty while the rule is off. Replaced as a whole:
    /// requests read it too.</summary>
    private volatile string[] _homeNodes = [];

    /// <summary>The same of every region.</summary>
    private volatile string[] _steadyNodes = [];

    // On unless set to false, like unit.spread.
    private bool UnitStayHomeOn =>
        _registry != null
        && (
            !_registry.HandoverConfig().Values.TryGetValue("unit.stayHome", out string? value)
            || !bool.TryParse(value, out bool on)
            || on
        );

    private bool IsHome(string node) => RegionOfNode(node) == _options.Region;

    /// <summary>The node <paramref name="row"/>'s unit goes to when a rule wants it on <paramref name="node"/>:
    /// that one, or a home node for a unit that stays home.</summary>
    internal string HomeFor(UnitRow? row, string node) =>
        row is { StayHome: true } && _homeNodes is [var first, ..] && !IsHome(node)
            ? !row.Offline && IsHome(row.Owner.Node)
                ? row.Owner.Node
                : first
            : node;

    /// <summary>The unit stays home, and is there.</summary>
    private bool StaysHere(UnitRow? row) =>
        row is { StayHome: true, Offline: false }
        && _homeNodes.Length > 0
        && IsHome(row.Owner.Node);

    private void FindHomeNodes(
        UnitRow[] rows,
        HashSet<string> served,
        HashSet<string> retiring,
        IReadOnlySet<string> held
    )
    {
        if (!UnitStayHomeOn)
        {
            _homeNodes = _steadyNodes = [];
            return;
        }
        _steadyNodes = SteadyNodes(rows, served, retiring, held);
        _homeNodes = [.. _steadyNodes.Where(IsHome)];
    }

    /// <summary>The serving nodes that neither retire nor are held in a link loss, the home region's first, then the one
    /// with the fewest units.</summary>
    private string[] SteadyNodes(
        UnitRow[] rows,
        HashSet<string> served,
        HashSet<string> retiring,
        IReadOnlySet<string> held
    )
    {
        var units = rows.Where(row => !row.Offline)
            .GroupBy(row => row.Owner.Node)
            .ToDictionary(group => group.Key, group => group.Count());
        return
        [
            .. served
                .Where(node => !retiring.Contains(node) && !held.Contains(node))
                .OrderBy(node => IsHome(node) ? 0 : 1)
                .ThenBy(node => units.GetValueOrDefault(node))
                .ThenBy(node => node, StringComparer.Ordinal),
        ];
    }

    /// <summary>A unit that stays home and is abroad (the rule was off, no home node served, or the declaration is new)
    /// goes home when no other decision about it is due.</summary>
    private UnitDecision GoHome(UnitRow row, UnitPlace? place, UnitDecision decision) =>
        decision.Move is UnitMove.None or UnitMove.Idle
        && row is { Offline: false, Grant: null, Unload: 0 }
        && place != null
        && HomeFor(row, row.Owner.Node) is var home
        && home != row.Owner.Node
            ? new UnitDecision(UnitMove.Grant, home, "it stays in the home region")
            : decision;

    /// <summary>
    /// A summons that asks for the unit on <paramref name="node"/>. A unit that stays home is summoned to its home node
    /// instead, and a dead player of <paramref name="node"/> who respawns in it, or selects its medical room on the
    /// respawn screen (<paramref name="client"/>), goes there: the session moves with the respawn and the preview it
    /// waits for, as it does off a closing node. The client's respawn button works only once it has the room. That holds
    /// between two home nodes as well: the unit would take along everyone who is there (SE-3083). A unit that may leave
    /// stays too when it is in the player's region and the session is not, or in another region with a player aboard
    /// (<see cref="StaysForPlayer"/>).
    /// </summary>
    internal (string Node, DateTime? Until) SummonHome(
        long unit,
        string node,
        string? reason,
        ulong client = 0
    )
    {
        UnitRow? row = _registry?.UnitOwner(unit);
        // A respawn and its preview name no reason. The unit doesn't leave its home node for them (SE-3083).
        string? here =
            string.IsNullOrWhiteSpace(reason) && row is { Offline: false }
                ? row.Grant?.Target.Node ?? row.Owner.Node
                : null;
        string to =
            here != null
            && (
                StaysHere(row) && _homeNodes.Contains(here)
                || StaysForPlayer(unit, here, node, client) && HomeFor(row, here) == here
            )
                ? here
                : HomeFor(row, node);
        DateTime? until = SummonUnit(unit, to, reason);
        if (to != node && until != null && client != 0)
            SendDeadPlayer(client, node, to, unit);
        return (to, until);
    }

    /// <summary>
    /// SE-3098, SE-3377: a unit on <paramref name="here"/> doesn't come to <paramref name="node"/> in another region for a
    /// dead player whose own region is that of <paramref name="here"/>, or while someone else is aboard who is alive and
    /// connected: the player goes there. A node that retires, serves no units (a
    /// hot spare) or is held in a link loss can't take the player, so the unit comes as before.
    /// </summary>
    private bool StaysForPlayer(long unit, string here, string node, ulong client) =>
        client != 0
        && RegionOfNode(here) is var region
        && region != RegionOfNode(node)
        && _steadyNodes.Contains(here)
        && !_registry!.IsRetiring(here)
        && (
            IngressRegionOf(client) == region
            || _registry.CharacterPlaces().Any(x => x.Client != client && x.Carrier == unit)
        );

    /// <summary>The node asks again every few seconds while the respawn is pending: not while the session moves, and
    /// not soon after a move off the same node, which failed. Off another node it is the player's next choice.</summary>
    internal static bool MovedJustNow(BodylessTry? tried, string from, DateTime now) =>
        tried != null
        && (
            !tried.Task.IsCompleted || tried.Node == from && now - tried.Since < BodylessSwitchRetry
        );

    private void SendDeadPlayer(ulong client, string from, string to, long unit)
    {
        GatewayRegistry registry = _registry!;
        if (
            !_clients.TryGetValue(client, out ClientSession? session)
            || !session.WorldReady
            || registry.CharacterUnitOf(client) is { Dead: false }
            || MovedJustNow(session.BodylessSwitch, from, DateTime.UtcNow)
        )
            return;
        NodeRegistration source = ControlNode(registry, from),
            target = ControlNode(registry, to);
        if (!session.BackendEndpoint.Equals(BackendOf(source)))
            return;
        Console.WriteLine(
            $"Client {client} goes from {from} to {to} to respawn in unit {unit}, which stays there"
        );
        session.BodylessSwitch = new(
            source.Node,
            source.Epoch,
            DateTime.UtcNow,
            Task.Run(() => SwitchBodyless(session, source, target))
        );
    }

    /// <summary>A unit's grant to a node of another region counts as a region move of its own: its dwell and that of
    /// the players aboard start now, so the region tier takes it back no sooner than that, and GET /admin/v1/regions
    /// shows it.</summary>
    private void NoteRegionGrant(GatewayRegistry registry, long unit, string from, string to)
    {
        ulong[] clients =
        [
            .. registry.CharacterUnits().Where(x => x.Value.Carrier == unit).Select(x => x.Key),
        ];
        NoteUnitRegionMove(
            [(ulong)unit, .. clients.Select(BodyKey)],
            from,
            to,
            clients.Length != 0,
            DateTime.UtcNow
        );
    }
}
