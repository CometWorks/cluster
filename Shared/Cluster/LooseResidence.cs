namespace ClusterPlugin;

/// <summary>
/// SE-2995: what a plugin is told (PluginServices.LocateEntity) about an entity on this node that is no grid of a
/// unit. A character outside a seat and a loose entity (floating object, inventory bag, meteor, missile) exist on one
/// node only: a ghost or shadow of another node's unit is grids with empty seats, and a player on another node has no
/// entity here. So the node that has one holds it, and says so unless it is on its way out. Without the game.
/// </summary>
internal static class LooseResidence
{
    internal enum Kind
    {
        /// <summary>A voxel, a safe zone, a grid no unit has yet: on every node or not placed.</summary>
        Other,

        /// <summary>A character with no parent: standing, floating or dead, online or logged off, a player's or an NPC's.</summary>
        Body,

        /// <summary>A floating object, inventory bag, meteor or missile.</summary>
        Loose,
    }

    internal enum Held
    {
        Unowned,
        Local,
        Frozen,
    }

    /// <summary>
    /// <paramref name="inTransit"/>: the body went with a unit at T or the Gateway released it (CharacterUnits).
    /// <paramref name="unit"/> adopted the entity at the last unit pass (0: none) and has <paramref name="role"/> here.
    /// The scope is that unit while this node simulates it or holds its final state, so its owner fence covers the
    /// entity; 0 otherwise.
    /// </summary>
    internal static (Held Residence, long Scope) Of(
        Kind kind,
        bool inTransit,
        long unit,
        string role
    )
    {
        if (kind == Kind.Other)
            return (Held.Unowned, 0);
        bool simulated = unit != 0 && role == UnitNodeState.Sim;
        // A stopped or parked unit's final state holds its floating objects and bags; a body a session controls
        // stays live when its unit parks, and one aboard a stopped unit is in transit.
        bool final =
            kind == Kind.Loose
            && unit != 0
            && role is UnitNodeState.Stopped or UnitNodeState.Parked;
        return (inTransit || final ? Held.Frozen : Held.Local, simulated || final ? unit : 0);
    }
}
