namespace ClusterPlugin;

/// <summary>
/// SE-3032: what a showing node does next for one occupied seat of a ghost grid (<c>GhostCharacters.Seat.cs</c>).
/// The rule is kept apart from the game so it can be checked without one (<c>Test/GhostGrids</c>).
/// </summary>
internal static class GhostSeatPlan
{
    internal enum Step
    {
        /// <summary>Nothing to do this frame.</summary>
        Wait,

        /// <summary>Close the puppet, if there is one. The seat stays known and is tried again.</summary>
        Close,

        /// <summary>Ask the simulating node for the character's builder.</summary>
        Fetch,

        /// <summary>Build the puppet entity, out of the scene.</summary>
        Build,

        /// <summary>Put the puppet into the scene at the seat, on its own, so the clients that have the grid get
        /// it as an entity before it sits.</summary>
        Stand,

        /// <summary>Attach the puppet to the seat.</summary>
        Attach,

        /// <summary>The puppet sits.</summary>
        Keep,
    }

    /// <param name="Enabled"><c>ghostCharacter.enabled</c> and <c>ghostCharacter.pilots</c>.</param>
    /// <param name="BodyHere">An entity with the character's own id exists on this node: the body itself.</param>
    /// <param name="SeatShown">The seat's block exists here in a ghost grid.</param>
    /// <param name="SeatFree">The seat has no pilot, or the puppet.</param>
    /// <param name="ClientsHaveGrid">Some client of this node has the ghost grid.</param>
    /// <param name="ClientsHavePuppet">Every client that has the grid has the puppet too.</param>
    internal readonly record struct Facts(
        bool Enabled,
        bool BodyHere,
        bool SeatShown,
        bool SeatFree,
        bool HasBuilder,
        bool Fetching,
        bool HasPuppet,
        bool Attached,
        bool Standing,
        bool ClientsHaveGrid,
        bool ClientsHavePuppet,
        long StoodMs,
        long MaxStandMs
    );

    internal static Step Next(in Facts f)
    {
        // One character, never two: the body itself is here (a takeover, or the ghost was made in place at T).
        if (!f.Enabled || f.BodyHere || !f.SeatShown || !f.SeatFree)
            return f.HasPuppet ? Step.Close : Step.Wait;
        if (f.Attached)
            return Step.Keep;
        if (!f.HasBuilder)
            return f.Fetching ? Step.Wait : Step.Fetch;
        if (!f.HasPuppet)
            return Step.Build;
        // A client attaches a pilot only if it has the character as an entity. One that still loads the grid gets both
        // (KeptView.PilotLeftOut).
        if (!f.ClientsHaveGrid || f.ClientsHavePuppet || (f.Standing && f.StoodMs >= f.MaxStandMs))
            return Step.Attach;
        return f.Standing ? Step.Wait : Step.Stand;
    }
}
