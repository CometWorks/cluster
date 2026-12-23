namespace ClusterRegistry;

/// <summary>units=v1 with SE-2940's character unit rows: each client's body and the unit it rides.</summary>
internal sealed partial class DirectGateway
{
    partial void CharacterRides(
        ref IReadOnlyDictionary<ulong, (long Character, long Carrier)>? rides
    ) =>
        rides = _registry
            ?.CharacterUnits()
            .ToDictionary(x => x.Key, x => (x.Value.Character, x.Value.Carrier));
}
