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
/// An administrator's pin and the lobby's win. Without a serving home node that stays, the declaration doesn't count.
/// Off with <c>unit.stayHome</c> false.
/// </summary>
internal sealed partial class DirectGateway
{
    /// <summary>The serving nodes of the Gateway's region that neither retire nor are held in a link loss, the one with
    /// the fewest units first, as of the last placement pass; empty while the rule is off. Replaced as a whole:
    /// requests read it too.</summary>
    private volatile string[] _homeNodes = [];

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
            _homeNodes = [];
            return;
        }
        var units = rows.Where(row => !row.Offline)
            .GroupBy(row => row.Owner.Node)
            .ToDictionary(group => group.Key, group => group.Count());
        _homeNodes =
        [
            .. served
                .Where(node => IsHome(node) && !retiring.Contains(node) && !held.Contains(node))
                .OrderBy(node => units.GetValueOrDefault(node))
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
    /// between two home nodes as well: the unit would take along everyone who is there (SE-3083).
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
        string to =
            string.IsNullOrWhiteSpace(reason)
            && StaysHere(row)
            && (row!.Grant?.Target.Node ?? row.Owner.Node) is var here
            && _homeNodes.Contains(here)
                ? here
                : HomeFor(row, node);
        DateTime? until = SummonUnit(unit, to, reason);
        if (to != node && until != null && client != 0)
            SendDeadPlayer(client, node, to, unit);
        return (to, until);
    }

    private void SendDeadPlayer(ulong client, string from, string to, long unit)
    {
        GatewayRegistry registry = _registry!;
        if (
            !_clients.TryGetValue(client, out ClientSession? session)
            || !session.WorldReady
            || registry.CharacterUnitOf(client) is { Dead: false }
            // The node asks again every few seconds while the respawn is pending.
            || session.BodylessSwitch is { } tried
                && (!tried.Task.IsCompleted || DateTime.UtcNow - tried.Since < BodylessSwitchRetry)
        )
            return;
        NodeRegistration source = ControlNode(registry, from),
            target = ControlNode(registry, to);
        if (!session.BackendEndpoint.Equals(BackendOf(source)))
            return;
        Console.WriteLine(
            $"Client {client} goes from {from} to {to} to respawn in unit {unit}, which stays in the home region"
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
