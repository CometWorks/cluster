using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using LiteNetLib;

namespace ClusterPlugin;

/// <summary>
/// SE-3103: what waits on a node link for a client that leaves. A reliable channel carries 64 packets per round trip, so
/// on a far node the "new object" messages of a large area wait for many seconds, and the answer to the Detach behind
/// them. The Gateway holds what arrives meanwhile and reconnects the client at 4,096 messages.
///
/// They have no use any more for an object that the node takes from the client as it leaves (<see cref="Released"/>): the
/// next node sends it again. A removal of an object the client never got does nothing, and a state of it is skipped. But
/// the client keeps an event (RPC) for it and would raise it on the next node's copy, so those are taken back as well. A
/// waiting packet has no sequence number yet, so the Gateway sees no gap.
///
/// SE-3129: only parts are taken back, never an object without a parent. A piece cut loose from a grid is announced that
/// way, and the split itself is an event for the grid, which the client may keep: without the announcement it would split
/// the piece off, but the piece's removal wouldn't reach the blocks in it.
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

    private static readonly ConcurrentDictionary<ulong, HashSet<uint>> Removed =
        new ConcurrentDictionary<ulong, HashSet<uint>>();

    /// <summary>The client's view here has ended: <paramref name="removed"/> are the objects it was told to remove, with
    /// everything below them. For any other object nothing is taken back, not even a "new object" message: the client
    /// keeps it and the next node won't send it, and it may have confirmed an earlier copy only. Null: the view goes on.
    /// </summary>
    public static void Released(ulong clientId, IEnumerable<uint> removed)
    {
        if (removed == null)
            Removed.TryRemove(clientId, out _);
        else
            Removed[clientId] = removed.ToHashSet();
    }

    /// <summary>Takes back the "new object" messages of parts for <paramref name="clientId"/> that wait on the ordered
    /// channel, and the events for these objects; returns how many of each. Everything else stays in its order. Nothing
    /// without a <see cref="Released"/> before.</summary>
    public static (int Objects, int Events) DropNewObjects(
        NetPeer peer,
        byte channel,
        ulong clientId
    )
    {
        if (
            !Removed.TryRemove(clientId, out HashSet<uint> removed)
            || Channels == null
            || Queue == null
            || Data == null
            || Size == null
        )
            return default;
        object link = ((Array)Channels.GetValue(peer)).GetValue(
            channel * 4 + (int)DeliveryMethod.ReliableOrdered
        );
        if (link == null)
            return default;
        return ((int, int))
            typeof(NodeLinkQueue)
                .GetMethod(nameof(Drop), BindingFlags.Static | BindingFlags.NonPublic)
                .MakeGenericMethod(Packet)
                .Invoke(null, [Queue.GetValue(link), clientId, removed]);
    }

    private static (int, int) Drop<T>(Queue<T> queue, ulong clientId, HashSet<uint> removed)
    {
        var dropped = new HashSet<uint>();
        int objects = 0,
            events = 0;
        lock (queue) // as LiteNetLib does
            for (int left = queue.Count; left > 0; left--)
            {
                T packet = queue.Dequeue();
                var data = (byte[])Data.GetValue(packet);
                bool fragment = (data[0] & 0x80) != 0;
                var frame = data.AsSpan(HeaderSize, (int)Size.GetValue(packet) - HeaderSize);
                if (
                    fragment
                    || !NodeLinkCodec.TryReadObject(frame, clientId, out bool isNew, out uint id)
                    || !(isNew ? removed : dropped).Contains(id)
                )
                    queue.Enqueue(packet);
                else if (isNew)
                {
                    dropped.Add(id);
                    objects++;
                }
                else
                    events++;
            }
        return (objects, events);
    }
}
