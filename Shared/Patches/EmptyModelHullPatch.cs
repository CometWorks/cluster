using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Havok;
using Sandbox.Definitions;
using Sandbox.Game.Entities;
using VRage.Game.Models;
using VRage.Utils;

namespace Shared.Patches;

/// <summary>
/// SE-2906: the placement check of a block whose definition sets UseModelIntersection queries Havok with its model's
/// collision shapes (MyCubeGrid.TestBlockPlacementArea -> MyPhysics.GetPenetrationsShape). When one of those shapes
/// is a convex hull without vertices, Havok reads the hull's first vertex through a null pointer: SIGSEGV on the game
/// thread.
///
/// No known crash came this way. The crashes of SE-2906 were first read as this branch, but their blocks are plain
/// armor without UseModelIntersection, whose hull the check builds from the cube topology: EmptyPlacementHullPatch
/// covers that. No model with an empty hull has been found either, so this patch is a guard for the model branch
/// only, and its log line has never been seen.
///
/// Before each such check this prefix leaves the hulls without vertices out of the model's shapes, once per model, and
/// logs the model. A model left without shapes falls back to the block's box, as the game does for a model without
/// collision data. CLUSTER_EMPTY_HULL_FIX=0 turns the check off, and EmptyPlacementHullPatch with it.
/// </summary>
[HarmonyPatch]
public static class EmptyModelHullPatch
{
    internal static readonly bool Enabled =
        Environment.GetEnvironmentVariable("CLUSTER_EMPTY_HULL_FIX") != "0";

    /// <summary>The shape arrays already checked, by reference: a model that loads again gets a new one.</summary>
    private static readonly HashSet<HkShape[]> Checked = new(ReferenceEqualityComparer.Instance);

    private static IEnumerable<MethodBase> TargetMethods() =>
        AccessTools
            .GetDeclaredMethods(typeof(MyCubeGrid))
            .Where(method =>
                method.Name == nameof(MyCubeGrid.TestBlockPlacementArea)
                && method.GetParameters().Any(p => p.ParameterType == typeof(MyCubeBlockDefinition))
            );

    [HarmonyPrefix]
    private static void Prefix(MyCubeBlockDefinition blockDefinition)
    {
        if (Enabled && blockDefinition is { UseModelIntersection: true })
            LeaveOutEmptyHulls(MyModels.GetModelOnlyData(blockDefinition.Model));
    }

    internal static void LeaveOutEmptyHulls(MyModel model)
    {
        HkShape[] shapes = model?.HavokCollisionShapes;
        if (shapes == null)
            return;
        lock (Checked)
            if (!Checked.Add(shapes))
                return;
        HkShape[] kept = shapes.Where(shape => !IsEmptyHull(shape)).ToArray();
        if (kept.Length == shapes.Length)
            return;
        MyLog.Default?.WriteLine(
            $"[ClusterPlugin] SE-2906: model {model.AssetName}: {shapes.Length - kept.Length} of its {shapes.Length} collision shapes are convex hulls without vertices, left out of its placement checks"
        );
        model.HavokCollisionShapes = kept.Length > 0 ? kept : null;
        if (kept.Length > 0)
            lock (Checked)
                Checked.Add(kept);
    }

    /// <summary>A convex hull without vertices, or with a bounding box that is not a box (the crashed nodes' hulls
    /// had -inf half extents).</summary>
    internal static bool IsEmptyHull(HkShape shape)
    {
        if (!shape.IsValid || shape.ShapeType != HkShapeType.ConvexVertices)
            return false;
        if (((HkConvexVerticesShape)shape).VertexCount == 0)
            return true;
        shape.GetLocalAABB(0f, out VRageMath.Vector4 min, out VRageMath.Vector4 max);
        return !(min.X <= max.X && min.Y <= max.Y && min.Z <= max.Z)
            || !float.IsFinite(min.X + min.Y + min.Z + max.X + max.Y + max.Z);
    }
}
