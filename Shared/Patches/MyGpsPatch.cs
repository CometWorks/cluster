using HarmonyLib;
using Sandbox.Game.Screens.Helpers;
using VRage.ModAPI;

namespace Shared.Patches;

/// <summary>
/// SE-2387: <see cref="MyGps.SetEntity"/> adds the GPS's OnClose and OnPositionChanged handlers to the entity without
/// checking for an existing binding, and vanilla binds the same GPS twice on a common path: the Coords getter binds a
/// GPS whose EntityId is set (SendAddGpsRequest reads it), then AddPlayerGps binds it again. <see cref="MyGps.Close"/>
/// removes one pair, so every add and delete of such a GPS left a pair on the entity. The cluster re-added entity
/// GPSes on every GPS table, and on the live cluster closing a global encounter grid ran tens of thousands of these
/// handlers, each removing itself from the same list: up to 412 s of game thread. A GPS already bound to the entity
/// keeps that binding; one bound to another entity lets go of it first.
/// </summary>
public static class MyGpsPatch
{
    [HarmonyPatch(typeof(MyGps), nameof(MyGps.SetEntity))]
    private static class SetEntity
    {
        [HarmonyPrefix]
        private static bool Prefix(MyGps __instance, IMyEntity entity)
        {
            IMyEntity bound = __instance.Entity;
            if (bound == null || entity == null)
                return true;
            if (bound == entity)
            {
                __instance.Coords = entity.PositionComp.GetPosition();
                return false;
            }
            __instance.Close();
            return true;
        }
    }
}
