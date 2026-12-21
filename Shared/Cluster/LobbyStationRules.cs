namespace ClusterPlugin;

/// <summary>
/// lobbyUnit=v1 (SE-2945): which path a node's lobby requests take for a grid, and what a station that waits for
/// its unit answers. Plain data, so the registry self-test runs the rules without a game. ClusterControlServer.Lobby.cs
/// applies them. A grid of a unit takes the unit path. A new grid the unit pass has not given a unit yet (SE-2939)
/// waits for it, and so does any grid outside the units with partitions off. Only a partition member with partitions
/// on takes the partition path, which SE-2946 deletes.
/// </summary>
internal static class LobbyStationRules
{
    internal enum Path
    {
        Unit,
        Partition,
        WaitForUnit,

        /// <summary>A ghost: a copy of another node's unit, not this node's grid.</summary>
        Foreign,
    }

    /// <param name="unit">The grid's unit on this node, 0 for none.</param>
    /// <param name="newGrid">The grid waits for the unit pass to give it a unit.</param>
    /// <param name="ghost">The grid is a copy of a unit another node simulates.</param>
    /// <param name="partitionsOn"><c>partitions.enabled</c>.</param>
    internal static Path Of(long unit, bool newGrid, bool ghost, bool partitionsOn) =>
        unit != 0 ? Path.Unit
        : ghost ? Path.Foreign
        : newGrid || !partitionsOn ? Path.WaitForUnit
        : Path.Partition;

    /// <summary>The answer to <paramref name="mode"/> for a station that waits for its unit. The Gateway locates
    /// it again (busy), refuses a move that raced the unit pass (conflict) and inspects a placed one again
    /// (pending).</summary>
    internal static (string Status, string Reason) Waiting(string mode) =>
        mode switch
        {
            "locate" => ("busy", "The grid is waiting for its unit."),
            "move" => (
                "conflict",
                "The station is waiting for its unit. Try again in a few seconds."
            ),
            _ => ("pending", "Waiting for the station's unit."),
        };

    /// <summary>
    /// The guest-home probe's hold before the body check, or null to check the body. A body in a character unit
    /// (<paramref name="partition"/> 0) is checked on the node that holds it. A body aboard a unit
    /// (<paramref name="carrier"/>) is checked only while this node simulates that unit with no handover. A partition
    /// home needs its owned partition settled.
    /// </summary>
    internal static (string Status, string Reason)? GuestHomeHold(
        long character,
        long identity,
        ulong partition,
        long generation,
        bool partitionSettled,
        long carrier,
        bool carrierSettled
    )
    {
        if (character == 0 || identity == 0)
            return ("invalid", "Specify the recorded character and its identity.");
        if (partition == 0)
            return carrier != 0 && !carrierSettled
                ? ("pending", "The character's unit is changing owner.")
                : null;
        if (generation <= 0)
            return ("invalid", "Specify the recorded character and its owned partition.");
        return partitionSettled ? null : ("pending", "Character home ownership is changing.");
    }
}
