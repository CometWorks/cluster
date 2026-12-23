using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Entities.Character.Components;

namespace ClusterPlugin;

/// <summary>
/// SE-2849: a body that closes because its player lives in another one leaves its items in a bag, as a death does. A
/// player who respawned while the ship with their old body was not there yet lost what that body carried once the
/// ship came.
///
/// It is no death: <c>MyCharacter.DieInternal</c> takes the controls from the player the body names, who lives in the
/// new one and may be flying a ship here.
///
/// Only for a body with another entity id than the player's. A second copy of the same body carries the same items.
/// <c>character.closedBodyBag=false</c> closes it with its items.
/// </summary>
internal static class AbandonedBody
{
    /// <summary>Game thread, in the frame <paramref name="body"/> closes: takes it out of its seat, moves its items
    /// into the game's backpack next to it, with the "body location" GPS for its owner, and has its unit saved.
    /// False when there is nothing to leave or the body is not this node's to empty.</summary>
    internal static bool LeaveItems(MyCharacter body)
    {
        if (
            !ClusterConfig.GetBool("character.closedBodyBag")
            || body.IsDead
            || body.MarkedForClose
            // The node it goes to has a living copy with the same items.
            || CharacterUnits.InTransit(body.EntityId)
            || body.GetInventoryBase() is not MyInventory inventory
            || inventory.GetItemsCount() == 0
            || body.Physics == null
            || body.Definition.InventorySpawnContainerId == null
            || !body.Components.TryGet(out MyInventorySpawnComponent spawn)
        )
            return false;
        long unit = body.Parent is MyCockpit seat
            ? UnitService.UnitOf(seat.CubeGrid.EntityId)
            : CharacterUnits.CarrierOf(body);
        // First: a seated body has no velocity of its own, and the bag would start inside the seat's block.
        (body.Parent as MyCockpit)?.RemovePilot();
        body.m_deadPlayerIdentityId = body.GetPlayerIdentityId();
        spawn.m_spawnInventory = inventory;
        spawn.SpawnBackpack(body);
        inventory.Clear();
        // The save that holds the bag no longer holds the body: a crash brings back one of them, never both.
        if (unit != 0)
            GhostGrids.CarrierChanged(unit);
        return true;
    }
}
