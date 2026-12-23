namespace ClusterRegistry;

internal sealed partial class GatewayRegistry
{
    /// <summary>
    /// SE-2943 (SE-2947, a node kill on a live copy): the units placement holds for a player coming back to them. A
    /// unit is held while the living body of a player is aboard it by the player's row, the player has no fresh place
    /// (its node is gone or its session is not up yet), and the player has a session (joining) or ended one within
    /// <paramref name="hold"/> (reconnecting, or away). The hold ends <paramref name="hold"/> after the body's last
    /// report at the latest. Each held unit maps to the node its player goes to: the unit's owner while it is online,
    /// else the node a join would load it on. Two players stood on a station when their node was killed; placement
    /// unloaded the station ("no player within 4500 m") while both clients reconnected, and they joined dead.
    /// </summary>
    internal Dictionary<long, string> HeldCarriers(IReadOnlySet<ulong> sessions, TimeSpan hold)
    {
        long nowMs = _clock().ToUnixTimeMilliseconds();
        DateTime fresh = DateTime.UtcNow - TimeSpan.FromSeconds(10);
        var held = new Dictionary<long, string>();
        lock (_lock)
            foreach ((ulong client, CharacterUnitRow row) in _state.CharacterUnits)
            {
                if (
                    row.Dead
                    || row.Character == 0
                    || row.Carrier == 0
                    || held.ContainsKey(row.Carrier)
                    || nowMs - row.At >= hold.TotalMilliseconds
                    || _characterPlaces.TryGetValue(client, out var place) && place.At > fresh
                    || !sessions.Contains(client)
                        && (row.LeftAt == 0 || nowMs - row.LeftAt >= hold.TotalMilliseconds)
                    || !_state.Units.TryGetValue(row.Carrier, out UnitRow? unit)
                    // SE-3026: a rider whose session takes longer than its fresh place to follow a flip still holds
                    // the unit on the new owner.
                    || row.Transit && (unit.Offline || !KeepMovedOn)
                )
                    continue;
                if (!unit.Offline)
                    held[row.Carrier] = unit.Owner.Node;
                else
                    try
                    {
                        held[row.Carrier] = CharacterLoadNode(row.Node, client);
                    }
                    catch (RegistryBusyException) { }
            }
        return held;
    }
}
