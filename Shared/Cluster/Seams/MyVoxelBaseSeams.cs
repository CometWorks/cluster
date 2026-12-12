using System;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
using Sandbox.Game.Replication;
using VRage.Network;
using VRage.Voxels;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// Cluster seams of <see cref="MyVoxelBase"/>. The Harmony
/// side lives in Shared/Patches/MyVoxelBasePatch.cs.
/// </summary>
public static class MyVoxelBaseSeams
{
    /// <summary>
    /// Runs after <c>MyVoxelBase.RequestVoxelCutoutSphere</c>, i.e. after the vanilla reliable
    /// broadcast, so the drill/explosion cutout can be journalled for remote-node clients.
    /// </summary>
    public static Action<MyVoxelBase, Vector3D, float, bool, bool> ClusterVoxelCutoutSphere;

    /// <summary>
    /// Broadcasts the cutout to this node's clients without executing it on this server.
    /// <para>
    /// On a dedicated server the replication layer's local endpoint is the default value, so a broadcast raised
    /// with the default target is also invoked locally (<see cref="MyReplicationLayerBase.ShouldServerInvokeLocally"/>).
    /// A replica applying a relayed cutout must not take that local invocation: its content comes from the ordered
    /// journal range entries, while the local re-executed carve lands asynchronously, outside journal order. Any
    /// non-default target suppresses the local invocation and is otherwise ignored for a [Broadcast] event.
    /// </para>
    /// Written against the publicized assembly: <c>VoxelCutoutSphere_Implementation</c> is the private
    /// <c>[Event] [Reliable] [Broadcast]</c> method the vanilla request raises, so the call site the
    /// replication layer resolves is exactly the one the clients already know.
    /// </summary>
    public static void ClusterBroadcastVoxelCutoutSphere(
        this MyVoxelBase self,
        Vector3D center,
        float radius,
        bool createDebris,
        bool damage
    )
    {
        MyMultiplayer.RaiseEvent(
            self.RootVoxel,
            (MyVoxelBase x) => x.VoxelCutoutSphere_Implementation,
            center,
            radius,
            createDebris,
            damage,
            new EndpointId(ulong.MaxValue)
        );
    }

    // Storage changes alone never reach an already streamed vanilla client.
    public static void ClusterBroadcastReset(this MyVoxelBase voxel, Vector3I min, Vector3I max)
    {
        Vector3I size = voxel.Storage.Size;
        if (min == Vector3I.Zero && max + 1 == size && size.X <= 1024)
        {
            // Only revert the whole asteroid if this cube covers it. The last
            // tracked cube can have neighbors edited only in a compacted base.
            MyMultiplayer.RaiseEvent(
                voxel,
                (MyVoxelBase x) => x.RevertVoxelAccess,
                Vector3I.Zero,
                MyStorageDataTypeFlags.ContentAndMaterial,
                new EndpointId(ulong.MaxValue)
            );
            return;
        }

        // RevertShape clamps the upper corner to Size - 1 before subtracting
        // one. At an asteroid's outer face that would leave the last 16 m
        // leaf edited. A rotated map also cannot use a world-axis box safely.
        // Let clients in range stream the current asteroid again.
        if (
            voxel is MyVoxelMap
            && (
                max.X == size.X - 1
                || max.Y == size.Y - 1
                || max.Z == size.Z - 1
                || voxel.WorldMatrix.GetOrientation() != MatrixD.Identity
            )
        )
        {
            var server = MyMultiplayer.GetReplicationServer();
            if (
                server != null
                && MyExternalReplicable.FindByObject(voxel) is MyVoxelReplicable replica
            )
            {
                // Include streams in flight. Vanilla invalidates a client's
                // cached data only after it stops holding the replica.
                server.RemoveForClients(replica, client => client.HasReplicable(replica), true);
                server.InvalidateClientCache(replica, voxel.StorageName);
            }
            return;
        }

        // RevertShape uses floor(min) and ceil(max) - 1. Its lower clamp
        // from 0 to 1 still selects leaf zero because DeleteRange shifts by 4.
        Vector3D origin = voxel.PositionLeftBottomCorner;
        var box = new BoundingBoxD(origin + min + 0.5, origin + max + 1.5);
        MyMultiplayer.RaiseEvent(
            voxel,
            (MyVoxelBase x) => x.PerformVoxelOperationBox_Implementation,
            box,
            MatrixD.Identity,
            (byte)0,
            MyVoxelBase.OperationType.Revert,
            new EndpointId(ulong.MaxValue)
        );
    }
}
