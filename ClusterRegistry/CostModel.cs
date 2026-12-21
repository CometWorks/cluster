using System.Text.Json;

namespace ClusterRegistry;

/// <summary>
/// The knobs of the region tier on units (DirectGateway.UnitRegions.cs), read from <c>--cost-model FILE</c> and
/// overridable live through <c>POST /balance/cost-model</c>. SE-2946 removed the partition balancer's terms; a file that
/// still names them loads, the unknown fields are ignored.
/// </summary>
internal sealed record CostModel(
    // SE-2195 (clustering-plan Plan/MultiRegion.md §6, research §7): region affinity. With nodes in two regions or more,
    // a group's want(r) = its players in region r (by ingress relay) + RegionOwnerWeight x the PCU share of its owners
    // whose home region is r. The region tier moves a group to the region it wants most once that beats its current
    // region by RegionHysteresis, has held for RegionConfirmSeconds, and its last region move is RegionMinDwellSeconds
    // old. Inert at RegionMsPerPlayer 0 (the record default) and with one region; Deployed() turns it on with the
    // researched values.
    double RegionMsPerPlayer = 0,
    double RegionOwnerWeight = 0,
    double RegionHysteresis = 0,
    double RegionConfirmSeconds = 0,
    double RegionMinDwellSeconds = 0,
    // Clients that weigh 0 for regions (bots run beside the main host and are not latency sensitive): the sebot range.
    ulong RegionIgnoreClientIdsFrom = 76561202000000000,
    ulong RegionIgnoreClientIdsTo = 76561202999999999
)
{
    /// <summary>
    /// T-0391: the cost model with some fields replaced by name (a live A/B of a knob, e.g.
    /// RegionHysteresis, without a cluster restart - the model is otherwise read once from --cost-model).
    /// Names match the record's properties ignoring case; values parse as the property's JSON type. An unknown
    /// name or an unparsable value throws, and nothing is applied.
    /// </summary>
    public static CostModel WithOverrides(
        CostModel model,
        IEnumerable<KeyValuePair<string, string>> overrides
    )
    {
        var node = System
            .Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(model))!
            .AsObject();
        foreach ((string name, string value) in overrides)
        {
            string? key = node.Select(pair => pair.Key)
                .FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
            if (key == null)
                throw new ArgumentException("Unknown cost model field " + name);
            System.Text.Json.Nodes.JsonNode? current = node[key];
            node[key] = current switch
            {
                System.Text.Json.Nodes.JsonValue v when v.TryGetValue(out bool _) => bool.Parse(
                    value
                ),
                System.Text.Json.Nodes.JsonValue v when v.GetValueKind() == JsonValueKind.Number =>
                    System.Text.Json.Nodes.JsonNode.Parse(
                        double.Parse(
                                value,
                                System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture
                            )
                            .ToString("R", System.Globalization.CultureInfo.InvariantCulture)
                    ),
                _ => throw new ArgumentException(
                    "Cost model field " + key + " is not a number or a flag"
                ),
            };
        }
        return node.Deserialize<CostModel>() ?? throw new InvalidDataException("Empty cost model");
    }

    /// <summary>The model a gateway runs when it is given no cost-model file. SE-2195: the region rule the SE-2191 replay
    /// proposed (Plan/MultiRegion.md §7.5); inert with one region.</summary>
    public static CostModel Deployed() =>
        new CostModel() with
        {
            RegionMsPerPlayer = 10_000,
            RegionOwnerWeight = 0.5,
            RegionHysteresis = 0.5,
            RegionConfirmSeconds = 120,
            RegionMinDwellSeconds = 600,
        };

    public static CostModel Load(string? path)
    {
        if (path == null || !File.Exists(path))
            return Deployed();
        CostModel model =
            JsonSerializer.Deserialize<CostModel>(File.ReadAllText(path))
            ?? throw new InvalidDataException("Empty cost model at " + path);
        Console.WriteLine($"Cost model loaded from {path}: {JsonSerializer.Serialize(model)}");
        return model;
    }
}
