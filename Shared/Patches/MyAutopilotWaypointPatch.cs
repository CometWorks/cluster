using HarmonyLib;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;

namespace Shared.Patches;

/// <summary>
/// SE-2248: a loaded autopilot waypoint forgets its world offset from the entity it follows. GetObjectBuilder saves
/// RelatedEntityWorldOffsetOriginal, but the builder constructor restores only RelatedEntityWorldOffset, so Original
/// stays zero. MyOffensiveCombatCircleOrbit.UpdateWaypointPositions copies Original back into the offset on every
/// update, so after any load (a world load or a handover import) an Offensive Combat block's circle orbit flies to the
/// center of its target instead of around it, and the next save writes zeros. The handover gate caught it as
/// RelatedEntityWorldOffset 0 against the source's offsets (octahedron-test 2026-12-04, partition 142379, signatures
/// 516715e11fafaf0b, 5fa50579dc68bca8 and ed958dafc5836499: the 24 circle waypoints of one AI Move block).
/// </summary>
[HarmonyPatch(
    typeof(MyAutopilotWaypoint),
    MethodType.Constructor,
    typeof(MyObjectBuilder_AutopilotWaypoint)
)]
public static class MyAutopilotWaypointPatch
{
    internal static void Postfix(
        MyAutopilotWaypoint __instance,
        MyObjectBuilder_AutopilotWaypoint builder
    ) => __instance.RelatedEntityWorldOffsetOriginal = builder.RelatedEntityWorldOffset;
}
