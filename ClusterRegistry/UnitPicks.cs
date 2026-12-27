using System.Net;
using System.Text.Json.Serialization;

namespace ClusterRegistry;

/// <summary>SE-3262: a drone its owner picked to keep running. Kept by grid, because units merge and split. The lowest
/// <see cref="Order"/> was picked first.</summary>
internal sealed class UnitPick
{
    public long Grid { get; set; }
    public long Identity { get; set; }
    public ulong Client { get; set; }
    public long Order { get; set; }
}

/// <summary><paramref name="Grid"/> on or off for the player <paramref name="Client"/> with
/// <paramref name="Identity"/>.</summary>
internal sealed record UnitPickRequest(long Grid, long Identity, ulong Client, bool On);

/// <summary>A pick as a player's screen shows it. <paramref name="State"/>: <c>running</c>, <c>starting</c>,
/// <c>waiting</c> (no room), <c>limit</c> (over the most a player can have), <c>unfit</c> (no power, or no working
/// remote control, programmable block or AI block), <c>away</c> (the owner is offline) or <c>unknown</c>.</summary>
internal sealed record UnitPickRow(
    [property: JsonPropertyName("grid")] long Grid,
    [property: JsonPropertyName("unit")] long Unit,
    [property: JsonPropertyName("node")] string? Node,
    [property: JsonPropertyName("state")] string State
);

internal sealed record UnitPicksAnswer(
    [property: JsonPropertyName("low")] int Low,
    [property: JsonPropertyName("high")] int High,
    [property: JsonPropertyName("picks")] UnitPickRow[] Picks
);

/// <summary>Where a picked grid is. <paramref name="Fit"/>: whether it can run; an offline unit no node reported on yet
/// counts as fit, and the node that loads it says.</summary>
internal sealed record PickPlace(UnitRow Row, bool Owned, bool Fit);

internal sealed partial class GatewayRegistry
{
    /// <summary>More picks than anyone runs, and few enough to read on every pass.</summary>
    internal const int MaxUnitPicks = 200;

    private static bool SameRuns(long[][]? a, long[][] b) =>
        a != null && a.Length == b.Length && a.Zip(b).All(x => x.First.SequenceEqual(x.Second));

    internal void PickUnit(UnitPickRequest request)
    {
        if (request.Grid == 0 || request.Identity == 0 || request.Client == 0)
            throw new ArgumentException("grid, identity and client are required");
        lock (_lock)
        {
            if (!request.On)
            {
                if (
                    _state.UnitPicks.TryGetValue(request.Grid, out UnitPick? own)
                    && own.Identity == request.Identity
                )
                {
                    _state.UnitPicks.Remove(request.Grid);
                    Persist();
                }
                return;
            }
            if (
                _state.UnitPicks.TryGetValue(request.Grid, out UnitPick? known)
                && known.Identity == request.Identity
            )
                return;
            if (
                _state.UnitPicks.Values.Count(pick => pick.Identity == request.Identity)
                >= MaxUnitPicks
            )
                throw new RegistryConflictException($"at most {MaxUnitPicks} picks per player");
            _state.UnitPicks[request.Grid] = new UnitPick
            {
                Grid = request.Grid,
                Identity = request.Identity,
                Client = request.Client,
                Order =
                    _state.UnitPicks.Values.Select(pick => pick.Order).DefaultIfEmpty().Max() + 1,
            };
            Persist();
        }
    }

    /// <summary>The picks in the order they were made.</summary>
    internal UnitPick[] UnitPicks()
    {
        lock (_lock)
            return [.. _state.UnitPicks.Values.OrderBy(pick => pick.Order)];
    }

    internal void DropPicks(IEnumerable<long> grids)
    {
        lock (_lock)
        {
            foreach (long grid in grids)
                _state.UnitPicks.Remove(grid);
            Persist();
        }
    }

    /// <summary>The unit of each picked grid. A grid that is in no known unit is left out.</summary>
    internal Dictionary<long, PickPlace> PickPlaces(IReadOnlyCollection<UnitPick> picks)
    {
        Dictionary<long, UnitPick> wanted = picks.ToDictionary(pick => pick.Grid);
        Dictionary<long, PickPlace> found = [];
        lock (_lock)
        {
            foreach (UnitRow row in _state.Units.Values)
            {
                foreach (long[] run in row.Runs ?? [])
                    if (
                        run is [var grid, var owner]
                        && wanted.TryGetValue(grid, out UnitPick? pick)
                        && (owner == pick.Identity || !found.ContainsKey(grid))
                    )
                        found[grid] = new PickPlace(row, owner == pick.Identity, true);
                if (row.Offline)
                {
                    foreach (OfflineGrid grid in CurrentGridRows(row.Unit)?.Grids ?? [])
                        if (wanted.TryGetValue(grid.Id, out UnitPick? pick))
                            found.TryAdd(
                                grid.Id,
                                new PickPlace(
                                    row,
                                    grid.Owners.Contains(pick.Identity),
                                    row.Runs == null && grid.Powered != false
                                )
                            );
                }
                else if (_unitPlaces.TryGetValue(row.Unit, out var place))
                    foreach (long grid in place.Place.ViewGrids ?? [])
                        if (wanted.ContainsKey(grid))
                            // Its node says it can't run, or hasn't looked yet. The owner of such a grid isn't known here.
                            found.TryAdd(grid, new PickPlace(row, true, place.Place.Runs == null));
            }
        }
        return found;
    }
}

internal sealed partial class DirectGateway
{
    private readonly UnitKeeper _keeper = new();

    /// <summary>The state of each pick as of the last pass, for the players' screens. Replaced as a whole.</summary>
    private volatile Dictionary<long, UnitPickRow> _pickRows = [];

    /// <summary>Since when each picked grid has been in no known unit, or not its player's.</summary>
    private readonly Dictionary<long, DateTime> _pickGoneSince = [];

    /// <summary>The last measured load of each picked unit: an offline one reports none.</summary>
    private readonly Dictionary<long, double> _pickLoads = [];

    /// <summary>What a drone costs before it was measured, us/s: about the mean of the players' drones on Octahedron.</summary>
    private const double PickLoadUs = 15000;

    private static readonly TimeSpan PickGoneWait = TimeSpan.FromMinutes(10);

    private KeepSettings KeepSettingsNow() =>
        new(
            (int)HandoverSetting("unit.keepLow", 3),
            (int)HandoverSetting("unit.keepHigh", 10),
            HandoverSetting("unit.nodeLoadUs", 600000),
            HandoverSetting("unit.keepStartSim", 0.95),
            HandoverSetting("unit.keepStopSim", 0.9),
            HandoverSetting("unit.keepSustainSeconds", 60),
            HandoverSetting("unit.keepStepSeconds", 30)
        );

    /// <summary>SE-3262: this pass's orders for the drones of online players that stay loaded (<see cref="UnitKeeper"/>),
    /// by unit.</summary>
    private Dictionary<long, KeepOrder> PlanPicks(
        GatewayRegistry registry,
        (ServedNode Node, PartitionReport Report)[] reports,
        List<PlayerPlace> players,
        HashSet<string> served,
        HashSet<string> retiring,
        IReadOnlySet<string> held,
        double wake,
        DateTime now
    )
    {
        UnitPick[] picks = registry.UnitPicks();
        if (picks.Length == 0)
        {
            _pickRows = [];
            return [];
        }
        KeepSettings settings = KeepSettingsNow();
        int high = Math.Max(settings.Low, settings.High);
        Dictionary<long, PickPlace> places = registry.PickPlaces(picks);
        var spares = registry
            .Nodes()
            .Where(node => node.Spare)
            .Select(node => node.Node)
            .ToHashSet();
        double perNode = HandoverSetting("unit.keepNode", high);
        KeepNode[] nodes =
        [
            .. reports
                .Where(x =>
                    !retiring.Contains(x.Node.Node)
                    && !held.Contains(x.Node.Node)
                    && !spares.Contains(x.Node.Node)
                )
                .Select(x => new KeepNode(
                    x.Node.Node,
                    RegionOfNode(x.Node.Node),
                    x.Report.UnitsLoadUs,
                    x.Report.SimulationRatio,
                    (int)HandoverSetting("unit.keepNode." + x.Node.Node, perNode)
                )),
        ];
        Dictionary<long, List<KeepUnit>> online = [];
        Dictionary<long, UnitPickRow> shown = [];
        foreach (UnitPick pick in picks)
        {
            if (!places.TryGetValue(pick.Grid, out PickPlace? place) || !place.Owned)
            {
                _pickGoneSince.TryAdd(pick.Grid, now);
                shown[pick.Grid] = new UnitPickRow(pick.Grid, 0, null, "unknown");
                continue;
            }
            _pickGoneSince.Remove(pick.Grid);
            UnitRow row = place.Row;
            string? node = row.Offline ? null : row.Owner.Node;
            UnitPlace? at = node == null ? null : registry.UnitPlaceOf(row.Unit);
            if (at is { LoadUs: > 0 })
                _pickLoads[row.Unit] = at.LoadUs;
            bool here = _clients.ContainsKey(pick.Client);
            shown[pick.Grid] = new UnitPickRow(
                pick.Grid,
                row.Unit,
                node,
                !place.Fit ? "unfit"
                    : !here ? "away"
                    : ""
            );
            if (!place.Fit || !here || high <= 0)
                continue;
            if (!online.TryGetValue(pick.Identity, out List<KeepUnit>? list))
                online[pick.Identity] = list = [];
            // Two picked grids docked to each other are one drone.
            if (list.Any(unit => unit.Unit == row.Unit))
                continue;
            list.Add(
                new KeepUnit(
                    row.Unit,
                    node,
                    _pickLoads.GetValueOrDefault(row.Unit, PickLoadUs),
                    RegionOfNode(row.Offline ? row.Previous.Node : row.Owner.Node),
                    node != null
                        && (
                            at == null
                            || at.BlockedBy != null
                            || at.Aboard
                            || row.Grant != null
                            || PinOf(row.Unit, now, served, retiring) != null
                            || Nearest(players, at.X, at.Y, at.Z, at.Radius, _ => true).Gap
                                < 1.5 * wake
                        )
                )
            );
        }
        long[] gone =
        [
            .. _pickGoneSince.Where(x => now - x.Value >= PickGoneWait).Select(x => x.Key),
        ];
        if (gone.Length > 0)
        {
            registry.DropPicks(gone);
            Console.WriteLine(
                $"Keep running: {gone.Length} picks dropped, their grids are gone or have a new owner: "
                    + string.Join(",", gone)
            );
        }
        foreach (
            long grid in _pickGoneSince
                .Keys.Where(x => gone.Contains(x) || !shown.ContainsKey(x))
                .ToArray()
        )
            _pickGoneSince.Remove(grid);
        foreach (long unit in _pickLoads.Keys.Where(x => registry.UnitOwner(x) == null).ToArray())
            _pickLoads.Remove(unit);
        Dictionary<long, KeepOrder> orders = _keeper.Plan(
            now,
            online.ToDictionary(x => x.Key, x => x.Value.ToArray()),
            nodes,
            settings,
            line => Console.WriteLine("Keep running: " + line)
        );
        foreach (UnitPickRow row in shown.Values.Where(x => x.State == "").ToArray())
            shown[row.Grid] = row with
            {
                State =
                    row.Node != null ? "running"
                    : _keeper.Waiting.Contains(row.Unit) ? "waiting"
                    : orders.ContainsKey(row.Unit) ? "starting"
                    : "limit",
            };
        _pickRows = shown;
        return orders;
    }

    /// <summary>SE-3262: placement's rule for a unit its owner keeps running, applied to <paramref name="decision"/>, the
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

    /// <summary>SE-3262: GET /registry/units/picks?owner= (a player's picks, UnitPicksAnswer) and POST
    /// /registry/units/picks (UnitPickRequest JSON). The caller has checked that the player owns the grid.</summary>
    private void HandleUnitPicks(HttpListenerContext context)
    {
        GatewayRegistry registry = _registry!;
        if (context.Request.HttpMethod == "POST")
            try
            {
                registry.PickUnit(ReadJson<UnitPickRequest>(context));
                WriteJson(context, 200, new { ok = true });
            }
            catch (RegistryConflictException refused)
            {
                WriteJson(context, 409, new { error = refused.Message });
            }
        else if (context.Request.HttpMethod == "GET")
        {
            long owner = long.Parse(Required(context, "owner"));
            KeepSettings settings = KeepSettingsNow();
            Dictionary<long, UnitPickRow> rows = _pickRows;
            WriteJson(
                context,
                200,
                new UnitPicksAnswer(
                    settings.Low,
                    Math.Max(settings.Low, settings.High),
                    [
                        .. registry
                            .UnitPicks()
                            .Where(pick => pick.Identity == owner)
                            .Select(pick =>
                                rows.GetValueOrDefault(pick.Grid)
                                ?? new UnitPickRow(pick.Grid, 0, null, "unknown")
                            ),
                    ]
                )
            );
        }
        else
            WriteJson(context, 405, new { error = "GET or POST" });
    }
}
