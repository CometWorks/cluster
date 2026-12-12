using System;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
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
    public static void ClusterBroadcastReset(
        this MyVoxelBase voxel,
        Vector3I min,
        Vector3I max,
        bool lastAsteroidCube
    )
    {
        if (voxel is not MyPlanet && voxel.Storage.Size.X <= 1024)
        {
            // Vanilla tracks one access cell for this whole asteroid. Wait for the
            // last cube so a reset interrupted by a new edit stays local to the server.
            if (lastAsteroidCube)
                MyMultiplayer.RaiseEvent(
                    voxel,
                    (MyVoxelBase x) => x.RevertVoxelAccess,
                    Vector3I.Zero,
                    MyStorageDataTypeFlags.ContentAndMaterial,
                    new EndpointId(ulong.MaxValue)
                );
            return;
        }

        // Planet access cells span 1024 m. Revert only this cube. RevertShape
        // subtracts one from ceil(max) before passing it to DeleteRange.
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
