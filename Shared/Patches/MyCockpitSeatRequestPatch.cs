using ClusterPlugin;
using HarmonyLib;
using Sandbox.Game.Entities;
using VRage.Network;

namespace Shared.Patches;

/// <summary>
/// SE-3032: a client's request to sit down in a ghost grid is refused. This covers every seat: cockpits, passenger
/// seats, beds and cryo chambers are all <see cref="MyCockpit"/>. The player would sit in a picture of the ship and
/// control nothing, and could not leave for the ship's node either: a body that sits is not sent to another node
/// (<c>CharacterUnits.SendAlone</c>). On foot it hops to that node by itself (<c>character.hopAtMeters</c>), and the
/// seat can be used there.
/// <para>
/// Not <see cref="UnitService.Frozen"/>: a unit granted to another node is still simulated here until it stops, and a
/// player who gets in then goes with it.
/// </para>
/// <para>
/// The client needs no answer: it changes nothing until the server has seated the player. It is told to try again.
/// </para>
/// </summary>
[HarmonyPatch(typeof(MyCockpit), nameof(MyCockpit.AttachPilotEvent))]
internal static class MyCockpitSeatRequestPatch
{
    private static bool Prefix(MyCockpit __instance)
    {
        long grid = __instance.CubeGrid?.EntityId ?? 0;
        if (MyEventContext.Current.IsLocallyInvoked || !GhostGrids.IsGhostGrid(grid))
            return true;
        GhostGrids.SeatRefused(grid, __instance.EntityId, MyEventContext.Current.Sender.Value);
        return false;
    }
}
