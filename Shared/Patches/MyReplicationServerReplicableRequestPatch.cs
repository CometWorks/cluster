using System;
using ClusterPlugin;
using HarmonyLib;
using Shared.Tools;
using VRage;
using VRage.Library.Collections;
using VRage.Network;

namespace Shared.Patches;

/// <summary>Explicit requests for an absent grid or a remote station's ghost signal demand for the
/// owning unit. Leave local requests and medical previews on their usual paths.</summary>
[HarmonyPatch(typeof(MyReplicationServer), nameof(MyReplicationServer.ReplicableRequest))]
public static class MyReplicationServerReplicableRequestPatch
{
    [HarmonyPrefix]
    [EnsureCode("d6d1e890")]
    private static bool ReplicableRequestPrefix(MyReplicationServer __instance, MyPacket packet)
    {
        Action<Endpoint, long, bool, long, long, byte> hook = ClusterReplicationDemand.Request;
        if (hook == null)
        {
            return true;
        }
        BitStream stream = packet.BitStream;
        long position = stream.BitPosition;
        long entityId = stream.ReadInt64();
        bool add = stream.ReadBool();
        bool hasMedicalRoom = stream.ReadBool();
        bool hasInteracted = stream.ReadBool();
        byte flags = add ? stream.ReadByte() : (byte)0;
        long medicalRoom = hasMedicalRoom ? stream.ReadInt64() : 0;
        long interacted = hasInteracted ? stream.ReadInt64() : 0;
        stream.SetBitPositionRead(position);
        // ClusterPlugin patch point: ClusterReplicationDemand.Request
        bool waits =
            add
            && (
                hasMedicalRoom
                    ? GhostGrids.IsShadowGrid(entityId)
                    : GhostGrids.IsGhostGrid(entityId)
            );
        if (add && hasMedicalRoom)
            ClusterReplicationDemand.LateRoom?.Invoke(packet.Sender, entityId, medicalRoom, flags);
        if (
            __instance.m_clientStates.ContainsKey(packet.Sender)
            && (!add || waits || __instance.m_callback.GetReplicableByEntityId(entityId) == null)
        )
            hook(packet.Sender, entityId, add, medicalRoom, interacted, flags);
        // A ghost has a replicable but cannot accept control, and a shadow is replaced when its unit starts here. Replay
        // only on the simulated grid.
        if (waits)
        {
            packet.Return();
            return false;
        }
        return true;
    }
}
