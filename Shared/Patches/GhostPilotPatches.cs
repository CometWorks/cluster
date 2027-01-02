using HarmonyLib;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using VRage.Game;
using VRage.Network;

namespace ClusterPlugin;

/// <summary>
/// SE-3032: a client that downloads a ghost grid gets the pilots of its seats as well. The game writes a seat's pilot only
/// when the pilot is saved, and a puppet (<c>GhostCharacters.Seat.cs</c>) never is. SE-3497: it isn't in the grid's data,
/// but follows as a body of its own (<see cref="KeptView.PilotLeftOut"/>). In the data, one that closes while the client
/// still loads the grid would stay there for good: the client has nothing to remove yet, and the real pilot who takes the
/// seat puts the puppet onto its feet. Returns at once while no seat has a puppet.
/// </summary>
[HarmonyPatch(typeof(MyCockpit), nameof(MyCockpit.GetObjectBuilderCubeBlock))]
internal static class GhostPilotBuilderPatch
{
    private static void Postfix(MyCockpit __instance, bool copy, MyObjectBuilder_CubeBlock __result)
    {
        if (
            GhostCharacters.AnyPilot
            // Only for a client: a builder this node takes for itself (a checksum, a state it keeps) has empty seats.
            && MyReplicationLayer.CurrentSerializingReplicable != null
            && __result is MyObjectBuilder_Cockpit { Pilot: null } builder
            && __instance.m_pilot is { MarkedForClose: false } pilot
            && GhostCharacters.IsPilot(pilot)
            && !KeptView.PilotLeftOut(__instance.CubeGrid, pilot)
        )
            builder.Pilot = (MyObjectBuilder_Character)pilot.GetObjectBuilder(copy);
    }
}

/// <summary>SE-3032: the puppet leaves a ghost's seat before the seat's block is removed from the ghost, so the game
/// neither ejects nor kills it.</summary>
[HarmonyPatch(typeof(MyCockpit), nameof(MyCockpit.OnUnregisteredFromGridSystems))]
internal static class GhostPilotSeatRemovedPatch
{
    private static void Prefix(MyCockpit __instance) => GhostCharacters.ClearSeat(__instance);
}

/// <summary>SE-3032: whatever makes the game put a seat's pilot out (the seat's block is shot below its working state, a
/// client's request) closes a puppet instead. Put out, it would stand in the world with a body of its own.</summary>
[HarmonyPatch(typeof(MyCockpit), nameof(MyCockpit.RemovePilot))]
internal static class GhostPilotRemovedPatch
{
    private static bool Prefix(MyCockpit __instance, ref bool __result)
    {
        if (!GhostCharacters.ClearSeat(__instance))
            return true;
        __result = true;
        return false;
    }
}
