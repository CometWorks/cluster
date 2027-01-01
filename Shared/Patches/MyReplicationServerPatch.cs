using ClusterPlugin;
using HarmonyLib;
using Sandbox.Game.Entities;
using VRage;
using VRage.Network;
using VRageMath;

namespace Shared.Patches;

/// <summary>
/// SE-2964: a client request aimed at a grid whose unit this node stopped for a flip is dropped instead of invoked.
/// No node simulates the unit until the flip's target starts it or the flip is given back, and what a request
/// changes on the stopped copy (a terminal action, a placed block, a seat taken) is lost with the copy. The client
/// is not reported as a cheater. A remote control use request passes: <see cref="MyRemoteControlPatch"/> answers it
/// with the game's own refusal, so the client's take ends at once.
/// <para>
/// SE-2996: a client's delete (<c>MyCubeGrid.OnGridClosedRequest</c>) of a grid this node does not act on
/// (<see cref="UnitService.Frozen"/>: a ghost or shadow of another node's unit, a unit stopped, parked or granted
/// away) is dropped too. It closed the copy here while the unit stayed online on its owner, and the grid came back.
/// The player deletes it again once the unit is on the player's node.
/// </para>
/// <para>
/// The request's target is walked up to its root replicable, so a block, its state groups and a body seated in the
/// grid count as the grid. An event with no target object (a static event, like an inventory transfer or a change of
/// a grid's ownership) is not seen here; <see cref="MyTurretControllerPatch"/> refuses the one that takes a turret.
/// </para>
/// <para>
/// A prefix runs before the game's own checks of the client and the server flag, so on a stopped unit a packet those
/// checks would have refused is dropped here instead. Either way it is not invoked.
/// </para>
/// </summary>
[HarmonyPatch(
    typeof(MyReplicationServer),
    "OnEvent",
    typeof(MyPacketDataBitStreamBase),
    typeof(CallSite),
    typeof(object),
    typeof(IMyNetObject),
    typeof(Vector3D?),
    typeof(EndpointId)
)]
public static class MyReplicationServerPatch
{
    [HarmonyPrefix]
    private static bool OnEventPrefix(
        MyPacketDataBitStreamBase data,
        CallSite site,
        IMyNetObject sendAs,
        EndpointId source
    )
    {
        bool delete =
            site.MethodInfo?.Name == "OnGridClosedRequest"
            && site.MethodInfo.DeclaringType == typeof(MyCubeGrid);
        if (!GhostGrids.AnyStopped && !delete)
            return true;
        IMyReplicable current = sendAs as IMyReplicable ?? (sendAs as IMyStateGroup)?.Owner;
        if (current == null)
            return true;
        IMyReplicable target = current;
        while (current.GetParent() != null)
            current = current.GetParent();
        long root = (current as IMyEntityReplicable)?.EntityId ?? 0;
        // SE-2996: a delete of a grid this node only shows would close the copy and leave the unit on its owner.
        if (delete && UnitService.Frozen(root))
        {
            data.Return();
            GhostGrids.DeleteRefused(root, source.Value);
            return false;
        }
        if (
            !GhostGrids.StoppedHere(root)
            || site.MethodInfo?.DeclaringType == typeof(MyRemoteControl)
                && site.MethodInfo.Name == "RequestUseMessage"
        )
            return true;
        data.Return();
        GhostGrids.RequestRefused(root, site, "dropped", source.Value);
        BlockTexts.Refused(site.MethodInfo?.Name, target, source.Value);
        return false;
    }
}
