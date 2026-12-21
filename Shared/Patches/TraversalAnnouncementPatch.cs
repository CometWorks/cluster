using ClusterPlugin;
using HarmonyLib;
using Sandbox.Engine.Multiplayer;
using VRage.GameServices;
using VRage.Network;

namespace Shared.Patches;

/// <summary>
/// T-0179 and SE-1192: the remote-player mirror's view of vanilla's member messages. Each member message a client gets
/// here is booked (<see cref="RemotePlayerMirrorService.NoteMemberSent"/>), and a client that leaves is removed from the
/// mirror (<see cref="RemotePlayerMirrorService.NoteMemberGone"/>).
///
/// The patch also suppressed the join and leave toasts of a client riding a partition handover between two nodes.
/// SE-2946: no partition handover exists any more, so vanilla's toasts stand.
/// </summary>
public static class TraversalAnnouncementPatch
{
    // The argument types are spelled out because the parameter is BY REF: an attribute naming only
    // the method leaves Harmony to resolve an overload set at startup, and PatchHelpers.HarmonyPatchAll
    // fails loudly there rather than silently, so an ambiguity would take the node down at launch
    // instead of at build. ArgumentType.Ref is how a `ref` parameter is expressed in an attribute.
    [HarmonyPatch(
        typeof(MyReplicationServer),
        nameof(MyReplicationServer.SendClientConnected),
        new[] { typeof(ConnectedClientDataMsg), typeof(ulong) },
        new[] { ArgumentType.Ref, ArgumentType.Normal }
    )]
    public static class SendClientConnected
    {
        [HarmonyPrefix]
        private static void Prefix(ref ConnectedClientDataMsg msg, ulong sendTo)
        {
            if (!ClusterRuntime.IsClustered)
                return;
            RemotePlayerMirrorService.NoteMemberSent(sendTo, msg.ClientId.Value); // SE-1192
        }
    }

    [HarmonyPatch(typeof(MyDedicatedServerBase), "MyDedicatedServer_ClientLeft")]
    public static class ClientLeft
    {
        [HarmonyPrefix]
        private static void Prefix(
            ulong user,
            MyChatMemberStateChangeEnum arg2,
            out System.Action __state
        )
        {
            __state = null;
            if (!ClusterRuntime.IsClustered)
                return;
            // A kick or ban removes the member on every client here by its own broadcast, like a disconnect does
            // (SE-1192).
            RemotePlayerMirrorService.NoteMemberGone(user);
            if (
                arg2 != MyChatMemberStateChangeEnum.Kicked
                && arg2 != MyChatMemberStateChangeEnum.Banned
            )
                __state = RemotePlayerMirrorService.BeforeMemberGone(user); // SE-1476
        }

        /// <summary>
        /// SE-1476: vanilla's disconnect broadcast also reaches the clients exported holding this member, which the
        /// next node trusts to hold it. Give it back to them.
        /// </summary>
        [HarmonyPostfix]
        private static void Postfix(System.Action __state) => __state?.Invoke();
    }
}
