using HarmonyLib;
using Sandbox.Game.Replication.StateGroups;
using VRage.Library.Collections;

namespace ClusterPlugin;

/// <summary>
/// SE-3481: a client's containers showed stacks that were gone, or other amounts than the node had, until the grid was
/// sent anew.
///
/// The changes of an inventory go out as numbered messages. The client applies each number once, in order. A message
/// that isn't confirmed is sent again under its number. When it doesn't fit into what is left of the packet, the game
/// sends the part that fits, which can be nothing, and gives the rest the next free number. If only the confirmation was
/// lost, the client has it all already and applies the rest a second time: a stack is there twice, and only one of the
/// two goes when the node takes it out. If the message was lost, the rest comes after newer ones: a stack that was added
/// and taken out again stays. Both sides take everything for delivered. After a node change all that the client hadn't
/// confirmed is sent again at once, so most packets are full then.
///
/// So a message goes whole. When it doesn't fit, the game takes it back (MyClient.SendStateSync) and sends it in the next
/// packet. Only one that wouldn't fit into an empty packet either is split, and that before it is sent for the first
/// time: no message that goes out is larger than <c>room</c>, so it always fits when it is sent again.
/// </summary>
[HarmonyPatch(typeof(MyEntityInventoryStateGroup), "WriteDeltaWithSplit")]
internal static class InventoryDeltaOrderPatch
{
    [HarmonyPrefix]
    private static bool Prefix(
        MyEntityInventoryStateGroup __instance,
        MyEntityInventoryStateGroup.InventoryClientData clientData,
        ref MyEntityInventoryStateGroup.InventoryDeltaInformation packet,
        BitStream stream,
        byte packetId,
        ref int maxBitPosition
    )
    {
        // The header of a packet takes less than an eighth of it.
        int header = maxBitPosition / 8,
            room = maxBitPosition - header;
        long start = stream.BitPosition;
        clientData.SendPackets[packetId] = __instance.WriteInventory(
            ref packet,
            stream,
            packetId,
            int.MaxValue,
            out _
        );
        if (stream.BitPosition - start <= room || start >= header)
            return false;
        stream.SetBitPositionWrite(start);
        maxBitPosition = (int)start + room;
        return true;
    }
}
