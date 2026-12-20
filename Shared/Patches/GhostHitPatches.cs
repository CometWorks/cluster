using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Sandbox.Game.EntityComponents;
using Sandbox.Game.EntityComponents.Systems;
using Sandbox.Game.Weapons;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-2853: projectiles hit ghosts. The physics ray of a projectile passes through a ghost (no body in the Havok world);
/// the postfix adds the nearest ghost block on the segment (<see cref="GhostGrids.HitGhost"/>). Returns at once while
/// the node has no ghost.
/// </summary>
[HarmonyPatch(typeof(MyProjectile), "GetHitEntityAndPosition")]
internal static class GhostProjectileHitPatch
{
    private static void Postfix(
        LineD line,
        ref IMyEntity entity,
        ref MyHitInfo hitInfoRet,
        ref object customdata,
        ref bool __result
    )
    {
        if (GhostGrids.Any)
            GhostGrids.HitGhost(ref line, ref entity, ref hitInfoRet, ref customdata, ref __result);
    }
}

/// <summary>
/// SE-2853: turrets target ghosts. The targeting drops anything whose body is disabled; a ghost's body is out of the
/// Havok world on purpose, so its Enabled check reads <see cref="GhostGrids.TargetEnabled"/> instead.
/// </summary>
[HarmonyPatch]
internal static class GhostTurretTargetPatch
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(
            typeof(MyLargeTurretTargetingSystem),
            nameof(MyLargeTurretTargetingSystem.IsTarget)
        );
        yield return AccessTools.Method(typeof(MyLargeTurretTargetingSystem), "IsTargetRootValid");
        // The grid's target scan, which fills the candidates the turrets pick from.
        yield return AccessTools.Method(typeof(MyGridTargeting), "Scan");
        yield return AccessTools.Method(
            typeof(MyGridTargetingStrategy),
            nameof(MyGridTargetingStrategy.ProcessGrid)
        );
    }

    private static IEnumerable<CodeInstruction> Transpiler(
        IEnumerable<CodeInstruction> instructions
    )
    {
        MethodInfo replacement = AccessTools.Method(
            typeof(GhostGrids),
            nameof(GhostGrids.TargetEnabled)
        );
        foreach (CodeInstruction instruction in instructions)
        {
            if (
                (instruction.opcode == OpCodes.Callvirt || instruction.opcode == OpCodes.Call)
                && instruction.operand is MethodInfo { Name: "get_Enabled" } getter
                && typeof(MyPhysicsComponentBase).IsAssignableFrom(getter.DeclaringType)
            )
                yield return new CodeInstruction(OpCodes.Call, replacement).MoveLabelsFrom(
                    instruction
                );
            else
                yield return instruction;
        }
    }
}

/// <summary>SE-2853: a turret leads a ghost by the velocity the ghost moves with; its disabled body has none.</summary>
[HarmonyPatch(
    typeof(MyLargeTurretTargetingSystem.MyPositionPrediction),
    nameof(MyLargeTurretTargetingSystem.MyPositionPrediction.GetTargetLinearVelocity)
)]
internal static class GhostTurretLeadPatch
{
    private static void Postfix(IMyEntity target, ref Vector3D __result)
    {
        if (GhostGrids.Any && GhostGrids.TargetVelocity(target) is Vector3D velocity)
            __result = velocity;
    }
}
