namespace ClusterPlugin;

/// <summary>
/// SE-2995: what a plugin is told (PluginServices.LocateEntity) about an entity on this node that is no grid of a
/// unit. A character outside a seat and a loose entity (floating object, inventory bag, meteor, missile) exist on one
/// node only: a ghost or shadow of another node's unit is grids with empty seats, and the ghost character of a player
/// on another node is no body (<see cref="Kind.Other"/>). So the node that has one holds it, and says so unless it is
/// on its way out. Without the game.
/// </summary>
internal static class LooseResidence
{
    internal enum Kind
    {
        /// <summary>A voxel, a safe zone, a grid no unit has yet: on every node or not placed. A ghost character: held
        /// by another node.</summary>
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
    /// entity; 0 for an entity no unit adopted.
    /// <para>
    /// An entity whose adopter is a ghost or shadow here is a leftover: the unit was decided to another node (a flip
    /// that kept it, or a reassignment after this node was taken for lost), which built its own copy from the unit's
    /// save. It is Unowned, a copy, in the unit's scope: not Frozen, which says "owned here, on its way". That lasts
    /// until the next unit pass drops the adoption.
    /// </para>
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
        if (unit == 0)
            return (inTransit ? Held.Frozen : Held.Local, 0);
        if (role == UnitNodeState.Sim)
            return (inTransit ? Held.Frozen : Held.Local, unit);
        // The final state of a stopped unit holds everything aboard; a parked unit's holds its floating objects and
        // bags, while a body a session controls stays live here, alone now.
        if (role == UnitNodeState.Stopped || role == UnitNodeState.Parked && kind == Kind.Loose)
            return (Held.Frozen, unit);
        if (role == UnitNodeState.Parked)
            return (inTransit ? Held.Frozen : Held.Local, 0);
        return (Held.Unowned, unit);
    }

    /// <summary>SE-2995: what a node reports to a jumping node as an obstacle: the grids it holds, as before a body or
    /// a floating object could be Local. Vanilla's jump ignores floating objects too.</summary>
    internal static bool BlocksJump(bool grid, bool heldHere) => grid && heldHere;
}
