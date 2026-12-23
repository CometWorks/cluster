namespace ClusterRegistry;

internal sealed partial class GatewayRegistry
{
    /// <summary>
    /// lobbyUnit=v1 (SE-2945), under _lock: the join of a guest whose character has a unit row. The guest joins
    /// a living body on the node that holds it once that node confirms the body (the guest-home probe, which names
    /// the unit the body is aboard and that unit's epoch). A dead body, one no serving node holds any more, or one
    /// the node finds absent sends the guest to the lobby. Null holds the join: the body is moving or being loaded,
    /// its node is not ready, or the answer is not in yet.
    /// </summary>
    private (ClientRoute Route, bool AwaitCharacter)? ResolveUnitGuestJoin(
        ulong client,
        ClientRoute lobbyRoute,
        long grid,
        CharacterUnitRow body,
        Func<GuestHomeProbe, bool?> hasLivingBody
    )
    {
        if (body.Dead || body.Character == 0)
            return (lobbyRoute, false);
        ClientRoute? route;
        try
        {
            // A guest is online: its access grace is shorter than a join's wait for its ship.
            ResolveCharacterRoute(client, out route, connected: true);
        }
        catch (Exception error) when (error is RegistryBusyException or RegistryConflictException)
        {
            return null;
        }
        if (route == null)
            return (lobbyRoute, false);
        var node = _state.Nodes[route.Node];
        if (!LobbyNodeReady(node, grid) || node.ControlEndpoint == null)
            return null;
        long unitEpoch =
            body.Carrier != 0 && _state.Units.TryGetValue(body.Carrier, out var carrier)
                ? carrier.Epoch
                : 0;
        // The row's report time stands for the home's version: a newer report asks again.
        var home = new CharacterHome(
            body.Identity,
            body.Character,
            0,
            route.Node,
            DateTimeOffset.FromUnixTimeMilliseconds(body.At)
        );
        bool? present = hasLivingBody(
            new(route, node.ControlEndpoint, home, body.Character, body.Carrier, unitEpoch)
        );
        if (!present.HasValue)
            return null;
        if (present.Value)
            return (route, true);
        Console.WriteLine(
            $"Guest {client}: {node.Node} confirmed character {body.Character} absent; joining the lobby on {lobbyRoute.Node}"
        );
        return (lobbyRoute, false);
    }
}
