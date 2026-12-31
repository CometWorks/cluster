using System.Net;
using System.Text.Json.Serialization;

namespace ClusterRegistry;

/// <summary>SE-3262: the players a unit can be kept loaded for, none when it has no power or no working programmable
/// block, remote control or antenna, and its grids' names. <paramref name="Script"/>: it has a working programmable block
/// or remote control. From its node, or read from its save.</summary>
internal sealed record UnitKeep(long[] Owners, string[] Names, bool Script = false);

/// <summary>The word a player's units have in a grid's name to come first; empty for none.</summary>
internal sealed record UnitKeepWordRequest(long Identity, string? Word);

/// <summary>A grid of a unit that can be kept loaded. <paramref name="State"/>: <c>running</c>, <c>starting</c> or
/// <c>waiting</c>, for room, its cooldown or behind a limit.</summary>
internal sealed record UnitKeptRow(
    [property: JsonPropertyName("grid")] long Grid,
    [property: JsonPropertyName("unit")] long Unit,
    [property: JsonPropertyName("node")] string? Node,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("named")] bool Named
);

internal sealed record UnitKeptAnswer(
    [property: JsonPropertyName("on")] bool On,
    [property: JsonPropertyName("perPlayer")] int PerPlayer,
    [property: JsonPropertyName("word")] string Word,
    [property: JsonPropertyName("grids")] UnitKeptRow[] Grids
);

internal sealed partial class GatewayRegistry
{
    internal const int MaxKeepWord = 32;

    /// <summary>Null for the server's word (<c>unit.keepWord</c>).</summary>
    internal void SetKeepWord(UnitKeepWordRequest request)
    {
        if (request.Identity == 0)
            throw new ArgumentException("identity is required");
        string? word = request.Word?.Trim();
        if (word?.Length > MaxKeepWord)
            throw new ArgumentException($"a word of {MaxKeepWord} characters at most");
        lock (_lock)
        {
            if (_state.UnitKeepWords.GetValueOrDefault(request.Identity) == word)
                return;
            if (word == null)
                _state.UnitKeepWords.Remove(request.Identity);
            else
                _state.UnitKeepWords[request.Identity] = word;
            Persist();
        }
    }

    internal string KeepWordOf(long identity)
    {
        lock (_lock)
            return _state.UnitKeepWords.GetValueOrDefault(identity)
                ?? (
                    HandoverConfig().Values.TryGetValue("unit.keepWord", out string? word)
                        ? word
                        : "Online"
                );
    }

    /// <summary>The players connected now, by identity.</summary>
    internal HashSet<long> OnlineIdentities(Func<ulong, bool> connected)
    {
        lock (_lock)
            return
            [
                .. _state.CharacterUnits.Where(x => connected(x.Key)).Select(x => x.Value.Identity),
            ];
    }

    /// <summary>The offline units' keep facts, those that have an owner. A unit whose save no node has read yet is left
    /// out.</summary>
    internal Dictionary<long, UnitKeep> OfflineKeeps()
    {
        lock (_lock)
        {
            Dictionary<long, UnitKeep> keeps = [];
            foreach (UnitRow row in _state.Units.Values)
                if (row.Offline && CurrentGridRows(row.Unit)?.Keep is { Owners.Length: > 0 } keep)
                    keeps[row.Unit] = keep;
            return keeps;
        }
    }

    internal long[] GridsOf(long unit)
    {
        lock (_lock)
            return _state.Units.TryGetValue(unit, out UnitRow? row) && row.Offline
                    ? [.. (CurrentGridRows(unit)?.Grids ?? []).Select(grid => grid.Id)]
                : _unitPlaces.TryGetValue(unit, out var place) ? place.Place.ViewGrids ?? []
                : [];
    }
}

internal sealed partial class DirectGateway
{
    private readonly UnitKeeper _keeper = new();

    /// <summary>The units of the last pass's plan with their states, for the players' screens. Replaced as a whole.</summary>
    private volatile (KeepUnit Unit, string State)[] _kept = [];

    /// <summary>What each unit last was kept for, and when: a load leaves no report for a moment, and a script may switch
    /// an antenna off and on.</summary>
    private readonly Dictionary<long, (UnitKeep Keep, DateTime At)> _keepSeen = [];

    private static readonly TimeSpan KeepMemory = TimeSpan.FromSeconds(120);

    /// <summary>The last measured load of each unit in the plan: an offline one reports none.</summary>
    private readonly Dictionary<long, double> _keepLoads = [];

    /// <summary>What a unit costs before it was measured, us/s: about the mean of the players' drones on Octahedron.</summary>
    private const double KeepLoadUs = 15000;

    private KeepSettings KeepSettingsNow() =>
        new(
            (int)HandoverSetting("unit.keepPerHost", 9999),
            (int)HandoverSetting("unit.keepPerPlayer", 9999),
            HandoverSetting("unit.nodeLoadUs", 600000),
            HandoverSetting("unit.keepSlowSim", 0.95),
            HandoverSetting("unit.keepSlowShare", 0.5),
            HandoverSetting("unit.keepSteadyShare", 0.1),
            HandoverSetting("unit.keepWindowSeconds", 300),
            HandoverSetting("unit.keepStepSeconds", 10),
            (int)HandoverSetting("unit.keepStepUnits", 2),
            HandoverSetting("unit.keepCooldownSeconds", 600),
            HandoverSetting("unit.keepStartFreeMb", 16384),
            HandoverSetting("unit.keepStopFreeMb", 8192),
            HandoverSetting("unit.keepStartShare", 0.85),
            HandoverSetting("unit.spreadSeconds", 60),
            HandoverSetting("unit.loadMoveQuietSeconds", 300)
        );

    /// <summary>SE-3262: this pass's orders for the units of online players that stay loaded or load with nobody near
    /// (<see cref="UnitKeeper"/>), by unit.</summary>
    private Dictionary<long, KeepOrder> PlanKept(
        GatewayRegistry registry,
        UnitRow[] rows,
        (ServedNode Node, PartitionReport Report)[] reports,
        List<PlayerPlace> players,
        HashSet<string> served,
        HashSet<string> retiring,
        IReadOnlySet<string> held,
        UnitSpread? spread,
        double wake,
        DateTime now
    )
    {
        KeepSettings settings = KeepSettingsNow();
        HashSet<long> online = registry.OnlineIdentities(_clients.ContainsKey);
        Dictionary<long, string> words = online.ToDictionary(x => x, registry.KeepWordOf);
        var hosts = registry
            .Nodes()
            .Where(node => node.Role == NodeRole.Regular && !node.Spare)
            .ToDictionary(node => node.Node, node => node.Host ?? "");
        KeepNode[] nodes =
        [
            .. reports
                .Where(x =>
                    hosts.ContainsKey(x.Node.Node)
                    && !retiring.Contains(x.Node.Node)
                    && !held.Contains(x.Node.Node)
                )
                .Select(x => new KeepNode(
                    x.Node.Node,
                    hosts[x.Node.Node],
                    RegionOfNode(x.Node.Node),
                    // The pass's group moves are in there already.
                    spread == null
                        ? x.Report.UnitsLoadUs
                        : _spreadLoad.GetValueOrDefault(x.Node.Node, x.Report.UnitsLoadUs),
                    x.Report.SimulationRatio,
                    x.Report.FreeMemoryMb > 0 ? x.Report.FreeMemoryMb : null
                )),
        ];
        Dictionary<long, UnitKeep> offline = registry.OfflineKeeps();
        List<KeepUnit> units = [];
        foreach (UnitRow row in rows)
        {
            UnitPlace? at = row.Offline ? null : registry.UnitPlaceOf(row.Unit);
            UnitKeep? keep = row.Offline ? offline.GetValueOrDefault(row.Unit) : at?.Keep;
            if (keep is { Owners.Length: > 0 })
                _keepSeen[row.Unit] = (keep, now);
            else if (
                !row.Offline
                && _keepSeen.TryGetValue(row.Unit, out var seen)
                && now - seen.At < KeepMemory
            )
                keep = seen.Keep;
            else
                continue;
            long[] owners = [.. keep.Owners.Where(online.Contains)];
            if (owners.Length == 0)
                continue;
            if (at is { LoadUs: > 0 })
                _keepLoads[row.Unit] = at.LoadUs;
            bool isFixed =
                !row.Offline
                && (
                    at == null
                    || at.BlockedBy != null
                    || at.Aboard
                    || row.Grant != null
                    || PinOf(row.Unit, now, served, retiring) != null
                    || Nearest(players, at.X, at.Y, at.Z, at.Radius, _ => true).Gap < 1.5 * wake
                );
            // Another region would send it back (GoHome).
            bool staysHome = row.StayHome && _homeNodes.Length > 0;
            foreach (long player in owners)
                units.Add(
                    new KeepUnit(
                        row.Unit,
                        player,
                        row.Offline ? null : row.Owner.Node,
                        _keepLoads.GetValueOrDefault(row.Unit, KeepLoadUs),
                        staysHome
                            ? _options.Region
                            : RegionOfNode(row.Offline ? row.Previous.Node : row.Owner.Node),
                        isFixed,
                        words[player] is { Length: > 0 } word
                            && keep.Names.Any(name =>
                                name.Contains(word, StringComparison.OrdinalIgnoreCase)
                            ),
                        keep.Script,
                        at is { LoadUs: > 0 },
                        staysHome,
                        _unitArrived.GetValueOrDefault(row.Unit).At,
                        spread != null && row.Grant != null
                    )
                );
        }
        foreach (
            long gone in _keepSeen
                .Where(x => now - x.Value.At > KeepMemory)
                .Select(x => x.Key)
                .ToArray()
        )
            _keepSeen.Remove(gone);
        foreach (long gone in _keepLoads.Keys.Where(x => registry.UnitOwner(x) == null).ToArray())
            _keepLoads.Remove(gone);
        Dictionary<long, KeepOrder> orders = _keeper.Plan(
            now,
            units,
            nodes,
            settings,
            line => Console.WriteLine("Keep loaded: " + line)
        );
        _kept =
        [
            .. units.Select(unit =>
                (
                    unit,
                    !orders.ContainsKey(unit.Unit) ? "waiting"
                    : unit.Node == null ? "starting"
                    : "running"
                )
            ),
        ];
        return orders;
    }

    /// <summary>SE-3262: placement's rule for a unit the plan keeps loaded, applied to <paramref name="decision"/>, the
    /// answer of the normal rules. They decide while a player is near, for a retiring node's unit and for a pending
    /// unload that was not for idleness. Otherwise the unit loads, stays loaded or moves as ordered.</summary>
    internal static UnitDecision DecideKept(
        UnitRow row,
        UnitDecision decision,
        KeepOrder order,
        bool idleUnload,
        bool ownerRetiring
    )
    {
        if (row.Offline)
            return decision.Move == UnitMove.None && order.Node != null
                ? new UnitDecision(UnitMove.Load, order.Node, order.Why)
                : decision;
        if (ownerRetiring || row.Grant != null)
            return decision;
        if (row.Unload != 0)
            return idleUnload && decision.Move == UnitMove.None
                ? new UnitDecision(UnitMove.Keep, null, order.Why)
                : decision;
        if (decision.Move is not (UnitMove.Idle or UnitMove.Unload))
            return decision;
        return order.Node != null && order.Node != row.Owner.Node
            ? new UnitDecision(UnitMove.Grant, order.Node, order.Why)
            : default;
    }

    /// <summary>SE-3262: GET /registry/units/kept?owner= (UnitKeptAnswer) and POST /registry/units/kept
    /// (UnitKeepWordRequest JSON): the player's word.</summary>
    private void HandleUnitsKept(HttpListenerContext context)
    {
        GatewayRegistry registry = _registry!;
        if (context.Request.HttpMethod == "POST")
        {
            registry.SetKeepWord(ReadJson<UnitKeepWordRequest>(context));
            WriteJson(context, 200, new { ok = true });
        }
        else if (context.Request.HttpMethod == "GET")
        {
            long owner = long.Parse(Required(context, "owner"));
            KeepSettings settings = KeepSettingsNow();
            WriteJson(
                context,
                200,
                new UnitKeptAnswer(
                    settings.PerHost > 0 && settings.PerPlayer > 0,
                    settings.PerPlayer,
                    registry.KeepWordOf(owner),
                    [
                        .. _kept
                            .Where(x => x.Unit.Owner == owner)
                            .SelectMany(x =>
                                registry
                                    .GridsOf(x.Unit.Unit)
                                    .Select(grid => new UnitKeptRow(
                                        grid,
                                        x.Unit.Unit,
                                        x.Unit.Node,
                                        x.State,
                                        x.Unit.Named
                                    ))
                            ),
                    ]
                )
            );
        }
        else
            WriteJson(context, 405, new { error = "GET or POST" });
    }
}
