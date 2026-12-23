using VRage.Network;

namespace ClusterPlugin;

/// <summary>
/// Seam holder for the MyReplicationServer methods <c>RemotePullService</c> and <c>RespawnRegistryService</c> use.
/// The absent-replicable demand call-out is a Harmony prefix in <c>Shared.Patches.MyReplicationServerPatch</c> feeding
/// <see cref="ClusterReplicationDemand.Request"/>. Everything else in the
/// MyReplicationServer patching lives with the replication patches.
/// </summary>
public static class MyReplicationServerSeams
{
    /// <summary>
    /// ClusterPlugin seam (SE1-0122): replays the respawn screen's request for a spawn point's grid on a node that did
    /// not receive it, because the grid or the client got here after the request. Same rights check and permanent
    /// replicable entry as vanilla's <c>ReplicableRequest</c>, so the preview stays streamed however far away the
    /// client is, and the grid is sent now instead of at the next layer update. False when the grid or the client
    /// is not on this node or the rights check refuses.
    /// </summary>
    public static bool RequestSpawnPreviewForClient(
        this MyReplicationServer self,
        long gridEntityId,
        long medicalRoomId,
        Endpoint clientEndpoint
    ) => self.ReplayRequest(gridEntityId, medicalRoomId, 0, 0, clientEndpoint);

    /// <summary>Replay the original request, including rights, endpoint and permanent pin flags.
    /// SE-3034: the grid goes to the client through vanilla's <c>RefreshReplicable</c>, which also puts a pinned
    /// replicable into the client's first update layer. Forced without a layer, a grid far from the client was
    /// removed again by the next state sync (<c>ScheduleStateGroupSync</c> destroys a ready replicable that is in no
    /// layer) and created once more by the layer's next refresh. A remote control taken on the first copy was lost
    /// with it: on a dedicated server the block's builder does not say which character controls it.</summary>
    public static bool ReplayRequest(
        this MyReplicationServer self,
        long gridEntityId,
        long medicalRoomId,
        long interactedEntityId,
        byte flags,
        Endpoint clientEndpoint
    )
    {
        IMyReplicable replicable = self.m_callback.GetReplicableByEntityId(gridEntityId);
        if (
            replicable == null
            || !self.m_clientStates.TryGetValue(clientEndpoint, out MyClient client)
            || !replicable.HasRightsForReplication(
                clientEndpoint,
                interactedEntityId,
                medicalRoomId
            )
        )
            return false;
        client.PermanentReplicables[replicable] = flags;
        if (ClusterConfig.GetBool("control.pullInLayer"))
            self.RefreshReplicable(replicable, clientEndpoint, client, force: true);
        else
            self.ForceReplicable(replicable, clientEndpoint);
        return true;
    }
}
