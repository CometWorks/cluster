using HarmonyLib;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using VRage.Game;
using VRage.Network;

namespace ClusterPlugin;

/// <summary>
/// SE-3032: a client that downloads a ghost grid gets the pilots of its seats inside the grid's builder, as it does
/// for any grid. The game writes a seat's pilot only when the pilot is saved, and a puppet
/// (<c>GhostCharacters.Seat.cs</c>) never is, so its builder is added here. Returns at once while no seat has a
/// puppet.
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
