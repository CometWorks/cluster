using System;
using System.Runtime.CompilerServices;
using HarmonyLib;
using VRage;
using VRage.Network;

namespace ClusterPlugin;

/// <summary>
/// SE-3226: a packet of states is only as large as the node link takes in one unreliable packet.
/// <para>
/// The game fills them up to 1,190 bytes, for Steam. The node link takes 1,023 and sends a larger one as a reliable one
/// in two parts, of which LiteNetLib has at most 64 under way. To a player in another region that was 32 packets in
/// each round trip, while a node sends up to 420 a second to a client that comes back to it: they arrived up to 43 s
/// late. The game numbers them with one byte, so it had used each number again by then, took packets for lost that were
/// still waiting and sent their states again, or took the answer to an old packet for that to a new one. A block that
/// was switched changed on the player's screen very late, or not at all.
/// </para>
/// </summary>
[HarmonyPatch(typeof(MyClient), nameof(MyClient.SendStateSync))]
internal static class StateSyncSizePatch
{
    /// <summary>The game's own header, which it takes off Steam's packet size as well.</summary>
    internal const int GameHeader = 10;

    /// <summary>How many bytes of states fit into a packet: the game's number, or fewer if the link takes less.</summary>
    internal static int Payload(int game, int link) =>
        link > GameHeader ? Math.Min(game, link - GameHeader) : game;

    /// <summary>States that didn't fit though they were alone in the packet. They get the game's size, or they would
    /// never go out.</summary>
    private static readonly ConditionalWeakTable<IMyStateGroup, object> Large = new();

    [HarmonyPrefix]
    private static void Prefix(
        MyClient __instance,
        MyStateDataEntry stateGroupEntry,
        ref int mtuBytes,
        MyPacketDataBitStreamBase data,
        out bool __state
    )
    {
        int size = Payload(
            mtuBytes,
            DirectTransportNodeLinkPatch.UnreliableBytes(__instance.State.EndpointId.Id.Value)
        );
        bool smaller = size < mtuBytes;
        __state = smaller && data == null;
        if (smaller && !Large.TryGetValue(stateGroupEntry.Group, out _))
            mtuBytes = size;
    }

    [HarmonyPostfix]
    private static void Postfix(
        MyStateDataEntry stateGroupEntry,
        MyPacketDataBitStreamBase data,
        bool __result,
        bool __state
    )
    {
        // The packet was started for it and went out without it.
        if (__state && __result && data == null)
            Large.AddOrUpdate(stateGroupEntry.Group, Large);
    }
}
