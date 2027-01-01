using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using LiteNetLib;

namespace ClusterPlugin;

/// <summary>
/// SE-3133: a reliable channel carries 64 messages per round trip, whatever their size. The "new object" messages of a large
/// area are some 30 bytes each, so on a far node (138 ms) tens of thousands of them waited for the better part of a
/// minute on a link that was nearly empty. What waits together on an ordered channel of a node link now leaves together: as
/// many messages as fit the MTU, in one (<see cref="NodeLinkMessage.Packed"/>, read by <see cref="NodeLinkCodec.Split"/>).
/// The Gateway does the same the other way (gateway-rs, lnl's pack_waiting).
///
/// They are packed as they leave the queue: until then each stands for itself, and <see cref="NodeLinkQueue"/> can still take
/// it back. A message that leaves alone stays as it is, and so do the fragments of a large one.
/// </summary>
internal static class NodeLinkPacking
{
    private const BindingFlags Any =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    /// <summary>LiteNetLib 1.3.1, NetPacket.HeaderSizes[Channeled].</summary>
    private const int HeaderSize = 4;
    private const int LengthSize = 2;

    private static readonly Assembly Library = typeof(NetPeer).Assembly;
    private static readonly Type Channel = Library.GetType("LiteNetLib.ReliableChannel", true);
    private static readonly Type Packet = Library.GetType("LiteNetLib.NetPacket", true);
    private static readonly FieldInfo Peer = AccessTools.Field(Channel, "Peer");
    private static readonly FieldInfo Ordered = AccessTools.Field(Channel, "_ordered");
    private static readonly FieldInfo Data = Packet.GetField("RawData", Any);
    private static readonly FieldInfo Size = Packet.GetField("Size", Any);

    private static readonly ConditionalWeakTable<NetPeer, object> Links = new();

    /// <summary>LiteNetLib has no such option, so its one Dequeue call in ReliableChannel.SendNextPackets is replaced.</summary>
    public static void Install(Harmony harmony)
    {
        if (Peer == null || Ordered == null || Data == null || Size == null)
            throw new InvalidOperationException(
                "LiteNetLib's packets look different than in 1.3.1"
            );
        harmony.Patch(
            AccessTools.DeclaredMethod(Channel, "SendNextPackets"),
            transpiler: new HarmonyMethod(typeof(NodeLinkPacking), nameof(Transpiler))
        );
    }

    /// <summary>The peer is a Gateway that reads packed messages.</summary>
    public static void Enable(NetPeer peer) => Links.AddOrUpdate(peer, peer);

    private static IEnumerable<CodeInstruction> Transpiler(
        IEnumerable<CodeInstruction> instructions
    )
    {
        MethodInfo dequeue = typeof(Queue<>).MakeGenericType(Packet).GetMethod("Dequeue");
        MethodInfo take = AccessTools
            .Method(typeof(NodeLinkPacking), nameof(Take))
            .MakeGenericMethod(Packet);
        List<CodeInstruction> code = instructions.ToList();
        if (code.Count(x => x.Calls(dequeue)) != 1)
            throw new InvalidOperationException(
                "ReliableChannel.SendNextPackets looks different than in LiteNetLib 1.3.1"
            );
        foreach (CodeInstruction instruction in code)
            if (instruction.Calls(dequeue))
            {
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return new CodeInstruction(OpCodes.Call, take);
            }
            else
                yield return instruction;
    }

    /// <summary>Under the queue's lock: the next packet to send.</summary>
    private static T Take<T>(Queue<T> queue, object channel)
        where T : class
    {
        T first = queue.Dequeue();
        if (
            queue.Count == 0
            || !(bool)Ordered.GetValue(channel)
            || !Links.TryGetValue((NetPeer)Peer.GetValue(channel), out _)
            || !TryRead(first, out ArraySegment<byte> message)
        )
            return first;
        int limit = ((NetPeer)Peer.GetValue(channel)).Mtu - HeaderSize;
        int size = 1 + LengthSize + message.Count;
        var messages = new List<ArraySegment<byte>> { message };
        while (
            queue.TryPeek(out T next)
            && TryRead(next, out message)
            && size + LengthSize + message.Count <= limit
        )
        {
            size += LengthSize + message.Count;
            messages.Add(message);
            queue.Dequeue();
        }
        if (messages.Count == 1)
            return first;
        // With the size alone, and then the first packet's own header: a channeled one, without a fragment.
        var packed = (T)Activator.CreateInstance(Packet, HeaderSize + size);
        var data = (byte[])Data.GetValue(packed);
        Buffer.BlockCopy((byte[])Data.GetValue(first), 0, data, 0, HeaderSize);
        NodeLinkCodec.Pack(messages, data.AsSpan(HeaderSize, size));
        return packed;
    }

    /// <summary>False for a fragment.</summary>
    private static bool TryRead(object packet, out ArraySegment<byte> message)
    {
        var data = (byte[])Data.GetValue(packet);
        message = new ArraySegment<byte>(data, HeaderSize, (int)Size.GetValue(packet) - HeaderSize);
        return (data[0] & 0x80) == 0;
    }
}
