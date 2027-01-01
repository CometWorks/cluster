using System.Net;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

/// <summary>units=v1 (SE-2945): the unit owner rows as the admin contract shows them.</summary>
internal sealed partial class GatewayRegistry
{
    /// <summary>A unit's owner row with what its owner last measured (null after 10 s) and its newest save.</summary>
    internal sealed record UnitView(
        UnitRow Row,
        UnitPlace? Place,
        double? PlaceAge,
        UnitSave? Save
    );

    internal UnitView[] UnitViews(long? only = null)
    {
        lock (_lock)
        {
            DateTime now = DateTime.UtcNow;
            IEnumerable<UnitRow> rows = only is { } unit
                ? _state.Units.TryGetValue(unit, out UnitRow? row)
                    ? [row]
                    : []
                : _state.Units.Values;
            return rows.Select(row =>
                {
                    double? age = null;
                    UnitPlace? place = null;
                    if (!row.Offline && _unitPlaces.TryGetValue(row.Unit, out var measured))
                    {
                        age = (now - measured.At).TotalSeconds;
                        if (age < 10)
                            place = measured.Place;
                    }
                    return new UnitView(
                        row.Copy(),
                        place,
                        age,
                        _state.UnitSaves.GetValueOrDefault(row.Unit)
                    );
                })
                .ToArray();
        }
    }
}

internal sealed partial class DirectGateway
{
    /// <summary>SE-2940's character unit rows: client to (body, carrier unit). Filled by AdminUnits.Characters.cs where
    /// the Gateway has character units; left null otherwise.</summary>
    partial void CharacterRides(
        ref IReadOnlyDictionary<ulong, (long Character, long Carrier)>? rides
    );

    private IReadOnlyDictionary<ulong, (long Character, long Carrier)>? CharacterRides()
    {
        IReadOnlyDictionary<ulong, (long Character, long Carrier)>? rides = null;
        CharacterRides(ref rides);
        return rides;
    }

    internal static Admin.UnitState UnitStateOf(UnitRow row) =>
        row.Offline ? Admin.UnitState.Offline
        : row.Unload != 0 ? Admin.UnitState.Unloading
        : row.Grant != null ? Admin.UnitState.Flipping
        : Admin.UnitState.Online;

    /// <summary>The node placement holds a unit on, in <see cref="PinOf"/>'s order: a test pin, the lobby pin
    /// (lobbyUnit=v1), a respawn summons; read only (PinOf drops an expired summons).</summary>
    private string? UnitPinView(long unit) =>
        _unitPins.TryGetValue(unit, out string? pin) ? pin
        : LobbyPinOf(unit) is { } lobby ? lobby
        : _unitSummons.TryGetValue(unit, out var summons) && summons.Until > DateTime.UtcNow
            ? summons.Node
        : null;

    private Admin.UnitSummary UnitSummary(
        GatewayRegistry.UnitView view,
        long lobby,
        IReadOnlyDictionary<ulong, (long Character, long Carrier)>? rides
    )
    {
        UnitRow row = view.Row;
        Admin.UnitPlaceView? place =
            view.Place is { } p ? new(p.X, p.Y, p.Z, p.Radius)
            : row.Sphere is [var x, var y, var z, var r] ? new(x, y, z, r)
            : null;
        UnitSave? save = view.Save;
        return new Admin.UnitSummary(
            row.Unit,
            UnitStateOf(row),
            row.Offline ? null : row.Owner.Node,
            row.Epoch,
            row.Grant?.Target.Node,
            row.Grant?.Epoch,
            place,
            view.Place?.LoadUs,
            view.Place?.Speed,
            view.Place?.Fast ?? false,
            view.Place?.Aboard ?? false,
            rides == null
                ? []
                : [.. rides.Where(x => x.Value.Carrier == row.Unit).Select(x => x.Key).Order()],
            save == null
                ? null
                : new Admin.UnitSaveStamp(
                    save.Stamp,
                    save.WallTicks > 0 && save.WallTicks <= DateTimeOffset.MaxValue.UtcTicks
                        ? new DateTimeOffset(save.WallTicks, TimeSpan.Zero)
                        : null,
                    save.Node,
                    save.Epoch,
                    save.Grids,
                    save.Sphere != null
                ),
            UnitPinView(row.Unit),
            row.Unit == lobby
        );
    }

    /// <summary><c>GET /admin/v1/units</c>, by unit id; <c>node=</c> keeps the units that node owns or is granted,
    /// <c>state=</c> one <see cref="Admin.UnitState"/>.</summary>
    internal Admin.UnitSummary[] AdminUnits(string? node = null, Admin.UnitState? state = null)
    {
        GatewayRegistry registry = _registry!;
        long lobby = registry.LobbyUnit();
        var rides = CharacterRides();
        return registry
            .UnitViews()
            .Where(v =>
                (
                    node == null
                    || (!v.Row.Offline && v.Row.Owner.Node == node)
                    || v.Row.Grant?.Target.Node == node
                ) && (state == null || UnitStateOf(v.Row) == state)
            )
            .OrderBy(v => v.Row.Unit)
            .Select(v => UnitSummary(v, lobby, rides))
            .ToArray();
    }

    internal Admin.UnitDetails? AdminUnit(long unit)
    {
        GatewayRegistry registry = _registry!;
        if (registry.UnitViews(unit) is not [var view])
            return null;
        UnitRow row = view.Row;
        int respawns = 0;
        if (row.RespawnPoints is { Length: > 0 } points)
            try
            {
                using var json = System.Text.Json.JsonDocument.Parse(points);
                respawns =
                    json.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array
                        ? json.RootElement.GetArrayLength()
                        : 0;
            }
            catch (System.Text.Json.JsonException) { }
        return new Admin.UnitDetails(
            UnitSummary(view, registry.LobbyUnit(), CharacterRides()),
            row.Previous.Node is { Length: > 0 } previous ? previous : null,
            row.Next,
            row.Probing,
            row.Tell.Count,
            row.Unload,
            respawns,
            view.PlaceAge,
            view.Save?.Sha256,
            view.Save == null ? null : (view.Save.BodyLength() / 4L) * 3,
            view.Save?.ProfilesLength() != null
        );
    }

    /// <summary><c>GET /admin/v1/units/at</c>: the unit whose sphere holds the point, else the nearest one.</summary>
    /// <summary>The largest coordinate magnitude a position query takes.</summary>
    internal const double MaxCoordinate = 1e12;

    internal Admin.UnitAtPosition AdminUnitAt(double x, double y, double z)
    {
        GatewayRegistry registry = _registry!;
        Admin.UnitAtPosition? best = null;
        foreach (var view in registry.UnitViews())
        {
            (double cx, double cy, double cz, double r) =
                view.Place is { } p ? (p.X, p.Y, p.Z, p.Radius)
                : view.Row.Sphere is [var sx, var sy, var sz, var sr] ? (sx, sy, sz, sr)
                : (double.NaN, 0, 0, 0);
            if (double.IsNaN(cx))
                continue;
            double distance =
                Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy) + (z - cz) * (z - cz)) - r;
            // Inside two spheres: the deepest one holds the point.
            if (best != null && distance >= best.Distance)
                continue;
            best = new Admin.UnitAtPosition(
                distance <= 0,
                view.Row.Unit,
                UnitStateOf(view.Row),
                view.Row.Offline ? null : view.Row.Owner.Node,
                distance,
                r
            );
        }
        return best ?? new Admin.UnitAtPosition(false, null, null, null, null, null);
    }

    /// <summary>units=v1: each node of the operator view with the units it simulates.</summary>
    private Admin.NodeControlView WithUnits(Admin.NodeControlView view)
    {
        var owned = _registry!
            .Units()
            .Where(r => !r.Offline)
            .GroupBy(r => r.Owner.Node)
            .ToDictionary(g => g.Key, g => g.Count());
        return view with
        {
            Nodes = [.. view.Nodes.Select(n => n with { Units = owned.GetValueOrDefault(n.Node) })],
        };
    }

    internal Admin.UnitCounts AdminUnitCounts()
    {
        var rows = _registry!.Units();
        int Count(Admin.UnitState state) => rows.Count(r => UnitStateOf(r) == state);
        return new Admin.UnitCounts(
            rows.Length,
            Count(Admin.UnitState.Online),
            Count(Admin.UnitState.Flipping),
            Count(Admin.UnitState.Unloading),
            Count(Admin.UnitState.Offline),
            rows.Count(r => UnitPinView(r.Unit) != null)
        );
    }

    /// <summary>units=v1 reads. True when <paramref name="path"/> was one of them.</summary>
    private bool HandleAdminUnitRead(HttpListenerContext context, string path)
    {
        const string prefix = Admin.AdminProtocol.RoutePrefix + "/units";
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        string tail = path[prefix.Length..].Trim('/');
        if (tail.Length == 0)
        {
            string? state = context.Request.QueryString["state"];
            WriteAdminEnvelope(
                context,
                AdminUnits(
                    context.Request.QueryString["node"] is { Length: > 0 } node ? node : null,
                    state is { Length: > 0 }
                        ? Enum.TryParse(state, true, out Admin.UnitState parsed)
                        && Enum.IsDefined(parsed)
                            ? parsed
                            : throw new ArgumentException(
                                "Query parameter 'state' must be one of "
                                    + string.Join(", ", Enum.GetNames<Admin.UnitState>())
                            )
                        : null
                )
            );
            return true;
        }
        if (tail.Equals("at", StringComparison.OrdinalIgnoreCase))
        {
            double Coordinate(string key) =>
                double.TryParse(
                    Required(context, key),
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out double value
                )
                && Math.Abs(value) <= MaxCoordinate
                    ? value
                    : throw new ArgumentException(
                        $"Query parameter '{key}' must be a number of magnitude at most {MaxCoordinate:0e0}"
                    );
            WriteAdminEnvelope(
                context,
                AdminUnitAt(Coordinate("x"), Coordinate("y"), Coordinate("z"))
            );
            return true;
        }
        if (
            !long.TryParse(
                tail,
                System.Globalization.NumberStyles.AllowLeadingSign,
                System.Globalization.CultureInfo.InvariantCulture,
                out long unit
            )
        )
            return false;
        if (AdminUnit(unit) is { } details)
            WriteAdminEnvelope(context, details);
        else
            WriteAdminError(context, 404, "unit_not_found", $"Unit {unit} has no owner row.");
        return true;
    }
}
