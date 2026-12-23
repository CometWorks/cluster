namespace ClusterPlugin;

/// <summary>
/// lobbyUnit=v1 (SE-2945): which path a node's lobby requests take for a grid, and what a station that waits for
/// its unit answers. Plain data, so the registry self-test runs the rules without a game. ClusterControlServer.Lobby.cs
/// applies them. A grid of a unit takes the unit path. Any other grid of this node waits for the unit pass to give it
/// a unit (SE-2939).
/// </summary>
internal static class LobbyStationRules
{
    internal enum Path
    {
        Unit,
        WaitForUnit,

        /// <summary>A ghost: a copy of another node's unit, not this node's grid.</summary>
        Foreign,
    }

    /// <param name="unit">The grid's unit on this node, 0 for none.</param>
    /// <param name="ghost">The grid is a copy of a unit another node simulates.</param>
    internal static Path Of(long unit, bool ghost) =>
        unit != 0 ? Path.Unit
        : ghost ? Path.Foreign
        : Path.WaitForUnit;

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
    /// The guest-home probe's hold before the body check, or null to check the body. A body in a character unit is
    /// checked on the node that holds it. A body aboard a unit (<paramref name="carrier"/>) is checked only while this
    /// node simulates that unit with no flip.
    /// </summary>
    internal static (string Status, string Reason)? GuestHomeHold(
        long character,
        long identity,
        long carrier,
        bool carrierSettled
    )
    {
        if (character == 0 || identity == 0)
            return ("invalid", "Specify the recorded character and its identity.");
        return carrier != 0 && !carrierSettled
            ? ("pending", "The character's unit is changing owner.")
            : null;
    }
}
