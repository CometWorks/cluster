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
/// them. The Gateway holds what arrives meanwhile and reconnects the client at 65,536 messages or 48 MiB.
///
/// They have no use any more for an object that the node takes from the client as it leaves (<see cref="Released"/>): the
/// next node sends it again. A removal of an object the client never got does nothing, and a state of it is skipped. But
/// the client keeps an event (RPC) for it and would raise it on the next node's copy, so those are taken back as well. A
/// waiting packet has no sequence number yet, so the Gateway sees no gap.
///
/// SE-3129: only parts are taken back, never an object without a parent. A piece cut loose from a grid is announced that
/// way, and the split itself is an event for the grid, which the client may keep: without the announcement it would split
/// the piece off, but the piece's removal wouldn't reach the blocks in it.
///
/// SE-3142: the removal that LeftoverComponentPatch sends right before a component of a block goes with it; a large base has
/// thousands. A client with a leftover under that id still has it then, but the next node sends the removal again, as to
/// every client that comes from another node. A block's removal stays: the next node doesn't send one.
///
/// SE-3131: what still waits for credit goes out at the Detach without any. The Gateway drops the credit that waits before a
/// Detach, and the last messages here are the removals. An object whose removal gets lost stays with the client, under
/// an id that the next node uses again.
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

    private static readonly ConcurrentDictionary<
        ulong,
        (HashSet<uint> All, HashSet<uint> Components)
    > Removed = new();

    /// <summary>The client's view here has ended: <paramref name="removed"/> are the objects it was told to remove, with
    /// everything below them, and their state groups. For any other object nothing is taken back, not even a "new object" message: the client
    /// keeps it and the next node won't send it, and it may have confirmed an earlier copy only. Null: the view goes on.
    /// <paramref name="components"/>: those of them that every node sends a removal before (SE-3142).
    /// </summary>
    public static void Released(
        ulong clientId,
        IEnumerable<uint> removed,
        IEnumerable<uint> components = null
    )
    {
        if (removed == null)
            Removed.TryRemove(clientId, out _);
        else
            Removed[clientId] = (removed.ToHashSet(), (components ?? []).ToHashSet());
    }

    /// <summary>The Gateway has detached the client: sends what waited for credit, except states (the next node sends its
    /// own) and streams of removed objects, then takes back what <see cref="DropNewObjects"/> says. The client drops an
    /// object whose stream never came when its removal does.</summary>
    public static (int Objects, int Events, int Sent, int SentBytes) Flush(
        NetPeer peer,
        byte channel,
        ulong clientId,
        PendingRelay[] waiting
    )
    {
        Removed.TryGetValue(clientId, out (HashSet<uint> All, HashSet<uint>) released);
        HashSet<uint> removed = released.All;
        int sent = 0,
            bytes = 0;
        bool dropped = false;
        foreach (PendingRelay relay in waiting)
        {
            if (relay.Delivery != DeliveryMethod.ReliableOrdered)
                continue;
            // All parts of a message or none: the client puts them together.
            if (!NodeLinkCodec.IsLaterPart(relay.Data))
                dropped =
                    removed != null
                    && NodeLinkCodec.TryReadStream(relay.Data, clientId, out uint group)
                    && removed.Contains(group);
            if (dropped)
                continue;
            peer.Send(relay.Data, relay.Channel, relay.Delivery);
            sent++;
            bytes += relay.Data.Length;
        }
        (int objects, int events) = DropNewObjects(peer, channel, clientId);
        return (objects, events, sent, bytes);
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
            !Removed.TryRemove(clientId, out (HashSet<uint> All, HashSet<uint> Components) removed)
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
                .Invoke(null, [Queue.GetValue(link), clientId, removed.All, removed.Components]);
    }

    private static (int, int) Drop<T>(
        Queue<T> queue,
        ulong clientId,
        HashSet<uint> removed,
        HashSet<uint> components
    )
    {
        var dropped = new HashSet<uint>();
        int objects = 0,
            events = 0;
        lock (queue) // as LiteNetLib does
        {
            T[] packets = queue.ToArray();
            var goes = new bool[packets.Length];
            // The client's message right before this one, if it is a removal.
            (int At, uint Id) removal = default;
            for (int i = 0; i < packets.Length; i++)
            {
                var data = (byte[])Data.GetValue(packets[i]);
                if ((data[0] & 0x80) != 0) // a fragment
                {
                    removal = default;
                    continue;
                }
                var frame = data.AsSpan(HeaderSize, (int)Size.GetValue(packets[i]) - HeaderSize);
                if (!NodeLinkCodec.IsFor(frame, clientId))
                    continue;
                (int At, uint Id) before = removal;
                removal = NodeLinkCodec.TryReadRemoval(frame, clientId, out uint gone)
                    ? (i, gone)
                    : default;
                if (
                    !NodeLinkCodec.TryReadObject(frame, clientId, out bool isNew, out uint id)
                    || !(isNew ? removed : dropped).Contains(id)
                )
                    continue;
                goes[i] = true;
                if (isNew)
                {
                    dropped.Add(id);
                    objects++;
                    if (before.Id == id && components.Contains(id))
                        goes[before.At] = true;
                }
                else
                    events++;
            }
            queue.Clear();
            for (int i = 0; i < packets.Length; i++)
                if (!goes[i])
                    queue.Enqueue(packets[i]);
        }
        return (objects, events);
    }
}
