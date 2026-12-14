using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Sandbox.Definitions;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using VRage.Game.Models;
using VRage.Utils;
using VRageMath;
using VRageRender;

namespace Shared.Patches;

/// <summary>
/// SE-2331: MyCubeGrid.GetCubeParts(skin, definition, position, rotation, gridSize, gridScale) makes four new
/// lists for every cube of every block it is asked about, lets them grow as the tiles are added and throws
/// them away. In a CPU profile of a staged import (150 grids of 300 armor blocks) that method was 30% of a
/// grid's Init, 22% in the growth of its list of 128-byte matrices alone. This prefix does the same work with
/// one set of lists per thread, kept at their capacity: the same calls in the same order with the same
/// arguments, so the parts are the same. CLUSTER_CUBE_PART_LISTS=0 leaves the game's method alone.
/// </summary>
[HarmonyPatch]
public static class CubePartListsPatch
{
    private static readonly bool Enabled =
        Environment.GetEnvironmentVariable("CLUSTER_CUBE_PART_LISTS") != "0";

    [ThreadStatic]
    private static List<string> t_models;

    [ThreadStatic]
    private static List<MatrixD> t_matrices;

    [ThreadStatic]
    private static List<Vector3> t_normals;

    [ThreadStatic]
    private static List<Vector4UByte> t_offsets;

    private static MethodBase TargetMethod() =>
        AccessTools.Method(
            typeof(MyCubeGrid),
            "GetCubeParts",
            new[]
            {
                typeof(MyStringHash),
                typeof(MyCubeBlockDefinition),
                typeof(Vector3I),
                typeof(MatrixD),
                typeof(float),
                typeof(float),
            }
        );

    [HarmonyPrefix]
    private static bool Prefix(
        MyStringHash skinSubtypeId,
        MyCubeBlockDefinition block,
        Vector3I position,
        MatrixD rotation,
        float gridSize,
        float gridScale,
        ref MyCubePart[] __result
    )
    {
        if (!Enabled)
            return true;
        List<string> models = t_models ??= new List<string>(32);
        List<MatrixD> matrices = t_matrices ??= new List<MatrixD>(32);
        List<Vector3> normals = t_normals ??= new List<Vector3>(32);
        List<Vector4UByte> offsets = t_offsets ??= new List<Vector4UByte>(32);
        // Clears the four lists first, as the game's own call does with its new ones
        MyCubeGrid.GetCubeParts(
            block,
            position,
            rotation,
            gridSize,
            models,
            matrices,
            normals,
            offsets,
            topologyCheck: true
        );
        MyCubePart[] parts = new MyCubePart[models.Count];
        for (int i = 0; i < parts.Length; i++)
        {
            MyCubePart part = new MyCubePart();
            MyModel model = MyModels.GetModelOnlyData(models[i]);
            model.Rescale(gridScale);
            part.Init(model, skinSubtypeId, matrices[i], gridScale);
            part.InstanceData.SetTextureOffset(offsets[i]);
            parts[i] = part;
        }
        __result = parts;
        return false;
    }
}
