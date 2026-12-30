using System.Net;

namespace ClusterRegistry;

/// <summary>Grids to keep loaded, in groups that belong together, in place of the last list.</summary>
internal sealed record UnitHoldRequest(long[][]? Groups);

/// <summary>
/// SE-3366: grids that stay loaded with nobody near and nobody on the server, because a plugin on the World Authority
/// says they are in use (<c>CometWorks.Cluster.KeepLoaded.v1</c>, Shared/Cluster/KeepLoaded.cs). On Octahedron those are
/// a shipyard with something in its queue or a finished ship in it, and its station.
///
/// Such a unit gets a <see cref="KeepOrder"/> like a player's ship that runs on (<see cref="DecideKept"/>), so it is not
/// unloaded for idleness, and an offline one loads. The limits and pauses of <see cref="UnitKeeper"/> don't apply.
/// Everything else moves it as usual: a drain, a pin, a player near it, the home region.
///
/// The World Authority repeats the list, and it lapses <see cref="HoldLife"/> after the last word. It is in memory only:
/// a new Gateway gets it with the next word. Off with <c>unit.keepLoaded</c> false.
/// </summary>
internal sealed partial class DirectGateway
{
    /// <summary>Longer than a World Authority takes to come back.</summary>
    internal static readonly TimeSpan HoldLife = TimeSpan.FromMinutes(10);

    private volatile HeldGrids _held = new([], default);

    /// <summary>The unit each held grid was last seen in: a report without the grid, as right after a load, doesn't end
    /// the hold, or the unit would unload at once.</summary>
    private readonly Dictionary<long, long> _heldUnits = [];

    private sealed record HeldGrids(long[][] Groups, DateTime At);

    internal void HoldGrids(UnitHoldRequest request, DateTime now)
    {
        if (request.Groups is not { } groups || groups.Any(group => group == null))
            throw new ArgumentException("the groups of grids are needed");
        string Text(long[][] of) => string.Join("; ", of.Select(x => string.Join(",", x)));
        if (Text(groups) != Text(_held.Groups))
            Console.WriteLine(
                groups.Length == 0
                    ? "Keep loaded: nothing is in use any more"
                    : "Keep loaded: in use are the grids " + Text(groups)
            );
        _held = new HeldGrids(groups, now);
    }

    // On unless set to false, like unit.stayHome.
    private bool UnitKeepLoadedOn =>
        !_registry!.HandoverConfig().Values.TryGetValue("unit.keepLoaded", out string? value)
        || !bool.TryParse(value, out bool on)
        || on;

    /// <summary>Adds this pass's orders for the held units to <paramref name="orders"/>. The units of a group come onto one
    /// node while nobody is near. With all of them offline they load on the home node with the fewest units.</summary>
    private void PlanHeld(
        GatewayRegistry registry,
        UnitRow[] rows,
        string[] nodes,
        Dictionary<long, KeepOrder> orders,
        DateTime now
    )
    {
        HeldGrids held = _held;
        if (held.Groups.Length > 0 && now - held.At > HoldLife)
        {
            Console.WriteLine(
                $"Keep loaded: no word from the World Authority for {HoldLife.TotalMinutes:0} min, nothing is held any more"
            );
            _held = held = new HeldGrids([], now);
        }
        if (held.Groups.Length == 0 || !UnitKeepLoadedOn)
        {
            _heldUnits.Clear();
            return;
        }
        var wanted = held.Groups.SelectMany(group => group).ToHashSet();
        foreach ((long grid, long unit) in registry.UnitsWith(wanted))
            _heldUnits[grid] = unit;
        foreach (long gone in _heldUnits.Keys.Where(grid => !wanted.Contains(grid)).ToArray())
            _heldUnits.Remove(gone);
        var byUnit = rows.ToDictionary(row => row.Unit);
        foreach (long[] group in held.Groups)
        {
            UnitRow[] units =
            [
                .. group
                    .Where(_heldUnits.ContainsKey)
                    .Select(grid => _heldUnits[grid])
                    .Distinct()
                    .Where(byUnit.ContainsKey)
                    .Select(unit => byUnit[unit]),
            ];
            // The group's node is that of a unit that can't move now (at work, or a player is near it), else of the
            // first one. A plugin can't bring the two together itself: with nobody near, neither node has a ghost of
            // the other's grid. GoHome skips a unit that is due to unload, hence HomeFor.
            string? together = units
                .Where(row => !row.Offline)
                .OrderBy(row =>
                    registry.UnitPlaceOf(row.Unit)?.BlockedBy != null ? 0
                    : !_unitIdleSince.ContainsKey(row.Unit) ? 1
                    : 2
                )
                .Select(row => HomeFor(row, row.Grant?.Target.Node ?? row.Owner.Node))
                .FirstOrDefault(nodes.Contains);
            foreach (UnitRow row in units)
                orders[row.Unit] = new KeepOrder(
                    together ?? (row.Offline ? nodes.FirstOrDefault() : null),
                    "in use"
                );
        }
    }

    /// <summary>POST /registry/units/hold (UnitHoldRequest JSON).</summary>
    private void HandleHoldGrids(HttpListenerContext context)
    {
        HoldGrids(ReadJson<UnitHoldRequest>(context), DateTime.UtcNow);
        WriteJson(context, 200, new { ok = true });
    }
}

internal sealed partial class GatewayRegistry
{
    /// <summary>The units that have these grids, by grid.</summary>
    internal Dictionary<long, long> UnitsWith(IReadOnlySet<long> grids)
    {
        lock (_lock)
        {
            Dictionary<long, long> found = [];
            foreach (long unit in _state.Units.Keys)
            foreach (long grid in GridsOf(unit))
                if (grids.Contains(grid))
                    found[grid] = unit;
            return found;
        }
    }
}
