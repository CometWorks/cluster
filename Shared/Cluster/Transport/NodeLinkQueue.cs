using System;
using System.Collections.Generic;
using System.Reflection;
using LiteNetLib;

namespace ClusterPlugin;

/// <summary>
/// SE-3103: what waits on a node link for a client that leaves. A reliable channel carries 64 packets per round trip, so
/// on a far node the "new object" messages of a large area wait for many seconds, and the answer to the Detach behind
/// them. The Gateway holds what arrives meanwhile and reconnects the client at 4,096 messages.
///
/// They have no use any more: the client keeps only objects it has confirmed (<see cref="KeptView"/>), the node has told it
/// to remove the others, and the next node sends those again. A removal of an object the client never got does nothing.
/// A waiting packet has no sequence number yet, so the Gateway sees no gap.
/// </summary>
internal static class NodeLinkQueue
{
    private const BindingFlags Any =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    /// <summary>LiteNetLib 1.3.1, NetPacket.HeaderSizes[Channeled].</summary>
    private const int HeaderSize = 4;

    // LiteNetLib has no way to take a packet back.
    private static readonly FieldInfo Channels = typeof(NetPeer).GetField("_channels", Any);
    private static readonly FieldInfo Queue = typeof(NetPeer)
        .Assembly.GetType("LiteNetLib.BaseChannel")
        ?.GetField("OutgoingQueue", Any);
    private static readonly Type Packet = typeof(NetPeer).Assembly.GetType("LiteNetLib.NetPacket");
    private static readonly FieldInfo Data = Packet?.GetField("RawData", Any);
    private static readonly FieldInfo Size = Packet?.GetField("Size", Any);

    /// <summary>Takes back the "new object" messages for <paramref name="clientId"/> that wait on the ordered channel;
    /// returns how many. Everything else stays in its order.</summary>
    public static int DropNewObjects(NetPeer peer, byte channel, ulong clientId)
    {
        if (Channels == null || Queue == null || Data == null || Size == null)
            return 0;
        object link = ((Array)Channels.GetValue(peer)).GetValue(
            channel * 4 + (int)DeliveryMethod.ReliableOrdered
        );
        if (link == null)
            return 0;
        return (int)
            typeof(NodeLinkQueue)
                .GetMethod(nameof(Drop), BindingFlags.Static | BindingFlags.NonPublic)
                .MakeGenericMethod(Packet)
                .Invoke(null, [Queue.GetValue(link), clientId]);
    }

    private static int Drop<T>(Queue<T> queue, ulong clientId)
    {
        lock (queue) // as LiteNetLib does
        {
            int count = queue.Count;
            for (int left = count; left > 0; left--)
            {
                T packet = queue.Dequeue();
                var data = (byte[])Data.GetValue(packet);
                bool fragment = (data[0] & 0x80) != 0;
                var frame = data.AsSpan(HeaderSize, (int)Size.GetValue(packet) - HeaderSize);
                if (fragment || !NodeLinkCodec.IsNewObject(frame, clientId))
                    queue.Enqueue(packet);
            }
            return count - queue.Count;
        }
    }
}
