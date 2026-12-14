using System;
using System.Collections.Generic;
using HarmonyLib;
using Sandbox.Game.Entities;
using Sandbox.Game.Replication;
using VRage.Library.Collections;
using VRage.Network;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRage.Serialization;

namespace ClusterPlugin;

/// <summary>
/// SE-2534: a planet goes to a client that keeps its own (<see cref="VoxelRegionService"/>) as unchanged and
/// without content, as vanilla sends a planet nobody edited. The client keeps the planet it generated from the
/// join snapshot's seed (MyVoxelReplicable.OnLoad finds the entity and leaves it), and the service sends it the
/// edited regions near it. The same fields in the same order as vanilla's Serialize.
/// </summary>
[HarmonyPatch(typeof(MyVoxelReplicable), nameof(MyVoxelReplicable.Serialize))]
public static class VoxelReplicableSerializePatch
{
    private static readonly HashSet<(ulong, long)> Logged = new();

    [HarmonyPrefix]
    private static bool Prefix(
        MyVoxelReplicable __instance,
        BitStream stream,
        HashSet<string> cachedData,
        Endpoint forClient,
        Action writeData
    )
    {
        if (
            __instance.Instance is not MyPlanet planet
            || planet.Closed
            || !VoxelRegionService.Wants(cachedData)
        )
            return true;
        bool isUserCreated = planet.CreatedByUser && planet.AsteroidName != null;
        bool isFromPrefab = planet.Save;
        bool sendContent = false;
        bool contentChanged = false;
        long entityId = planet.EntityId;
        MyObjectBuilder_EntityBase builder = null;
        if (isFromPrefab)
            using (MyReplicationLayer.StartSerializingReplicable(__instance, forClient))
                builder = planet.GetObjectBuilder();
        MySerializer.Write(stream, ref isUserCreated);
        MySerializer.Write(stream, ref isFromPrefab);
        MySerializer.Write(stream, ref sendContent);
        MySerializer.Write(stream, ref contentChanged);
        if (isUserCreated)
        {
            string name = planet.AsteroidName;
            string material = "";
            MySerializer.Write(stream, ref name);
            MySerializer.Write(stream, ref material);
        }
        if (isFromPrefab)
            MySerializer.Write(stream, ref builder, MyObjectBuilderSerializerKeen.Dynamic);
        else
            MySerializer.Write(stream, ref entityId);
        writeData();
        VoxelRegionService.SkippedPlanets++;
        if (Logged.Add((forClient.Id.Value, entityId)))
            Console.WriteLine(
                $"[ClusterPlugin] voxel_regions planet_without_content planet={planet.StorageName} client={forClient.Id.Value}"
            );
        return false;
    }
}
