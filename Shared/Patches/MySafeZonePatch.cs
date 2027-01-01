using ClusterPlugin;
using HarmonyLib;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using SpaceEngineers.Game.EntityComponents.Blocks;
using VRage.Network;
using VRage.ObjectBuilders;

namespace Shared.Patches;

/// <summary>
/// SE-1997: safe zone faction lists that outlive a rebuilt faction collection (<see cref="SafeZoneFactions"/>), and
/// the settings the players set on a block's zone (<see cref="BlockSafeZones"/>, its Settings part).
/// </summary>
public static class MySafeZonePatch
{
    /// <summary>SE-3072: a client names a zone by its owner's id at every node. False where only a copy of it is: the
    /// request ends here and doesn't go on to the other clients.</summary>
    private static bool Begin(long zone, out string settings)
    {
        settings = null;
        if (BlockZoneReplicas.IsCopied(zone))
        {
            MyEventContext.ValidationFailed();
            return false;
        }
        if (zone != 0)
            settings = BlockSafeZones.Editing(zone);
        return true;
    }

    [HarmonyPatch(typeof(MySafeZone), nameof(MySafeZone.InitInternal))]
    private static class InitInternal
    {
        [HarmonyPostfix]
        private static void Postfix(MySafeZone __instance, MyObjectBuilder_SafeZone ob) =>
            SafeZoneFactions.Initialized(__instance, ob);
    }

    [HarmonyPatch(typeof(MySafeZone), nameof(MySafeZone.GetObjectBuilder))]
    private static class GetObjectBuilder
    {
        [HarmonyPostfix]
        private static void Postfix(MySafeZone __instance, MyObjectBuilder_EntityBase __result)
        {
            SafeZoneFactions.Saved(__instance, __result as MyObjectBuilder_SafeZone);
            __result.EntityId = BlockZoneReplicas.ZoneId(__instance);
        }
    }

    [HarmonyPatch(typeof(MyFactionCollection), "Add", typeof(MyFaction))]
    private static class FactionAdded
    {
        [HarmonyPostfix]
        private static void Postfix() => SafeZoneFactions.FactionAdded();
    }

    [HarmonyPatch(
        typeof(MySessionComponentSafeZones),
        nameof(MySessionComponentSafeZones.UpdateSafeZone_Implementation)
    )]
    private static class AdminUpdate
    {
        [HarmonyPrefix]
        private static bool Prefix(MyObjectBuilder_SafeZone ob, out string __state) =>
            Begin(ob?.EntityId ?? 0, out __state);

        [HarmonyPostfix]
        private static void Postfix(MyObjectBuilder_SafeZone ob, string __state) =>
            BlockSafeZones.Edited(ob?.EntityId ?? 0, __state);
    }

    [HarmonyPatch(
        typeof(MySessionComponentSafeZones),
        nameof(MySessionComponentSafeZones.UpdateSafeZonePlayer_Implementation)
    )]
    private static class FilterUpdate
    {
        [HarmonyPrefix]
        private static bool Prefix(MyObjectBuilder_SafeZone ob, out string __state) =>
            Begin(ob?.EntityId ?? 0, out __state);

        [HarmonyPostfix]
        private static void Postfix(MyObjectBuilder_SafeZone ob, string __state) =>
            BlockSafeZones.Edited(ob?.EntityId ?? 0, __state);
    }

    [HarmonyPatch(
        typeof(MySessionComponentSafeZones),
        nameof(MySessionComponentSafeZones.UpdateSafeZone_ImplementationPlayer)
    )]
    private static class PlayerUpdate
    {
        [HarmonyPrefix]
        private static bool Prefix(MyObjectBuilder_SafeZone ob, out string __state) =>
            Begin(ob?.EntityId ?? 0, out __state);

        [HarmonyPostfix]
        private static void Postfix(MyObjectBuilder_SafeZone ob, string __state) =>
            BlockSafeZones.Edited(ob?.EntityId ?? 0, __state);
    }

    [HarmonyPatch(
        typeof(MySessionComponentSafeZones),
        nameof(MySessionComponentSafeZones.UpdateSafeZoneRadius_ImplementationPlayer)
    )]
    private static class RadiusUpdate
    {
        [HarmonyPrefix]
        private static bool Prefix(long safezoneId, out string __state) =>
            Begin(safezoneId, out __state);

        [HarmonyPostfix]
        private static void Postfix(long safezoneId, string __state) =>
            BlockSafeZones.Edited(safezoneId, __state);
    }

    [HarmonyPatch(typeof(MySafeZoneComponent), nameof(MySafeZoneComponent.SafeZoneCreate_Server))]
    private static class Create
    {
        [HarmonyPostfix]
        private static void Postfix(MySafeZoneComponent __instance) =>
            BlockSafeZones.Created(__instance);
    }

    [HarmonyPatch(typeof(MySafeZoneComponent), nameof(MySafeZoneComponent.OnSafezoneCreateRemove))]
    private static class SwitchedByPlayer
    {
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static void Prefix(MySafeZoneComponent __instance, out long __state) =>
            __state = __instance.SafeZoneEntityId;

        [HarmonyPostfix]
        private static void Postfix(
            MySafeZoneComponent __instance,
            bool turnOnSafeZone,
            long __state,
            bool __runOriginal
        )
        {
            BlockSafeZones.Created(__instance);
            // A plugin or the ghost check that refused the switch has given its own reason.
            if (__runOriginal)
                BlockSafeZones.Switched(__instance, turnOnSafeZone, __state);
        }
    }

    /// <summary>SE-3319: the game takes a zone away without a word.</summary>
    [HarmonyPatch(typeof(MySafeZoneComponent), nameof(MySafeZoneComponent.SafeZoneRemove_Server))]
    private static class Remove
    {
        [HarmonyPrefix]
        private static void Prefix(MySafeZoneComponent __instance) =>
            BlockSafeZones.Removing(__instance);
    }
}
