using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using LiteNetLib;

namespace ClusterPlugin;

internal enum NodeLinkMessage : byte
{
    Relay = 1,
    Attach = 2,
    Detach = 3,
    AttachAck = 4,
    DetachAck = 5,
    Credit = 6,
    Global = 7,
    Plugin = 8,

    /// <summary>Several of the others in one message, see <see cref="NodeLinkCodec.Split"/>.</summary>
    Packed = 9,
}

internal readonly struct NodeLinkPacket
{
    public readonly NodeLinkMessage Kind;
    public readonly ulong ClientId;
    public readonly byte Channel;
    public readonly byte[] Payload;
    public readonly int Credit;

    public NodeLinkPacket(
        NodeLinkMessage kind,
        ulong clientId,
        byte channel,
        byte[] payload,
        int credit = 0
    )
    {
        Kind = kind;
        ClientId = clientId;
        Channel = channel;
        Payload = payload;
        Credit = credit;
    }
}

internal static class NodeLinkCodec
{
    public const ulong NodeLinkId = ulong.MaxValue;

    /// <summary>v3: either side may send <see cref="NodeLinkMessage.Packed"/>.</summary>
    public const string ProtocolKey = "SE-ClusterNodeLink-v4";

    /// <summary>What a packet costs of a client's credit on top of its size, so that many small ones don't overflow the
    /// client's channel at the Gateway (8,192 packets, SE-3133). CREDIT_OVERHEAD in gateway-rs.</summary>
    public const int MessageCredit = 1500;

    /// <summary>The packets of a message: one, or [9]([length u16][packet])+ when several waited for the link
    /// (SE-3133).</summary>
    public static List<byte[]> Split(byte[] message)
    {
        if (message.Length == 0 || message[0] != (byte)NodeLinkMessage.Packed)
            return [message];
        var packets = new List<byte[]>();
        ReadOnlySpan<byte> rest = message.AsSpan(1);
        do
        {
            int length = rest.Length < 2 ? 0 : BinaryPrimitives.ReadUInt16LittleEndian(rest);
            if (length == 0 || length > rest.Length - 2)
                throw new InvalidOperationException("Packed node-link message is truncated");
            packets.Add(rest.Slice(2, length).ToArray());
            rest = rest[(2 + length)..];
        } while (rest.Length != 0);
        return packets;
    }

    /// <summary>Writes what <see cref="Split"/> reads; <paramref name="target"/> has the exact size.</summary>
    public static void Pack(List<ArraySegment<byte>> packets, Span<byte> target)
    {
        target[0] = (byte)NodeLinkMessage.Packed;
        target = target[1..];
        foreach (ArraySegment<byte> packet in packets)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(target, checked((ushort)packet.Count));
            packet.AsSpan().CopyTo(target[2..]);
            target = target[(2 + packet.Count)..];
        }
    }

    /// <summary>What <see cref="Write"/> puts in front of a relayed message: kind, client, channel.</summary>
    internal const int RelayHeader = 1 + sizeof(ulong) + 1;

    public static byte[] Write(
        NodeLinkMessage kind,
        ulong clientId,
        byte channel = 0,
        byte[] payload = null,
        int payloadLength = 0,
        int credit = 0
    )
    {
        if (
            kind
                is not (
                    NodeLinkMessage.Relay
                    or NodeLinkMessage.Global
                    or NodeLinkMessage.Plugin
                    or NodeLinkMessage.Attach
                )
            && (channel != 0 || payloadLength != 0)
        )
            throw new ArgumentException("Node-link control packets cannot carry payload");
        if (
            (
                kind
                is NodeLinkMessage.Relay
                    or NodeLinkMessage.Global
                    or NodeLinkMessage.Plugin
                    or NodeLinkMessage.Attach
            )
            && (
                payloadLength < 0
                || payload == null && payloadLength != 0
                || payload != null && payloadLength > payload.Length
                || kind == NodeLinkMessage.Attach && payloadLength > 4096
            )
        )
            throw new ArgumentException("Invalid node-link relay payload");

        if (kind == NodeLinkMessage.Credit && credit <= 0)
            throw new ArgumentException("Node-link credit must be positive");
        byte[] result = new byte[
            1
                + sizeof(ulong)
                + (
                    kind == NodeLinkMessage.Relay ? 1 + payloadLength
                    : kind
                        is NodeLinkMessage.Global
                            or NodeLinkMessage.Plugin
                            or NodeLinkMessage.Attach
                        ? payloadLength
                    : kind == NodeLinkMessage.Credit ? sizeof(int)
                    : 0
                )
        ];
        result[0] = (byte)kind;
        BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan(1), clientId);
        if (kind == NodeLinkMessage.Relay)
        {
            result[9] = channel;
            if (payloadLength != 0)
                Buffer.BlockCopy(payload, 0, result, 10, payloadLength);
        }
        else if (
            kind is NodeLinkMessage.Global or NodeLinkMessage.Plugin or NodeLinkMessage.Attach
            && payloadLength != 0
        )
            Buffer.BlockCopy(payload, 0, result, 9, payloadLength);
        else if (kind == NodeLinkMessage.Credit)
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(9), credit);
        return result;
    }

    /// <summary>The object that a written frame is about, when it is the game's REPLICATION_CREATE (4: type, object,
    /// parent) of a part or RPC (3: object, 0 for a static event) for this client, in one part. The game's frame on
    /// channel 2: [0xCE][crc flag][crc 4][part][parts][message id][receiver index], then the ids, 7 bits a byte.</summary>
    public static bool TryReadObject(
        ReadOnlySpan<byte> frame,
        ulong clientId,
        out bool isNew,
        out uint objectId
    )
    {
        isNew = false;
        objectId = 0;
        if (
            frame.Length <= 20
            || frame[0] != (byte)NodeLinkMessage.Relay
            || BinaryPrimitives.ReadUInt64LittleEndian(frame[1..]) != clientId
            || frame[9] != 2
            || frame[10] != 0xCE
            || frame[16] != 0
            || frame[17] != 1
            || frame[18] is not (3 or 4)
        )
            return false;
        isNew = frame[18] == 4;
        int at = 20;
        return (!isNew || TryReadId(frame, ref at, out _))
            && TryReadId(frame, ref at, out objectId)
            && objectId != 0
            && (!isNew || TryReadId(frame, ref at, out uint parent) && parent != 0);
    }

    /// <summary>The object that the game's REPLICATION_DESTROY (5: object) for this client is about.</summary>
    public static bool TryReadRemoval(ReadOnlySpan<byte> frame, ulong clientId, out uint objectId)
    {
        objectId = 0;
        int at = 20;
        return frame.Length > at
            && IsFor(frame, clientId)
            && frame[9] == 2
            && frame[10] == 0xCE
            && frame[16] == 0
            && frame[17] == 1
            && frame[18] == 5
            && TryReadId(frame, ref at, out objectId)
            && objectId != 0;
    }

    /// <summary>A game message for this client.</summary>
    public static bool IsFor(ReadOnlySpan<byte> frame, ulong clientId) =>
        frame.Length > 9
        && frame[0] == (byte)NodeLinkMessage.Relay
        && BinaryPrimitives.ReadUInt64LittleEndian(frame[1..]) == clientId;

    /// <summary>For the first part of a written frame that is the game's SERVER_STATE_SYNC (7) for this client with a
    /// stream in it: the state group it is for. The header before the group (MyClient.WritePacketHeader) isn't aligned to
    /// bytes; without its terminator in the right place the answer is false.</summary>
    public static bool TryReadStream(ReadOnlySpan<byte> frame, ulong clientId, out uint groupId)
    {
        groupId = 0;
        if (
            frame.Length <= 20
            || frame[0] != (byte)NodeLinkMessage.Relay
            || BinaryPrimitives.ReadUInt64LittleEndian(frame[1..]) != clientId
            || frame[9] != 2
            || frame[10] != 0xCE
            || frame[16] != 0
            || frame[18] != 7
        )
            return false;
        int bit = 20 * 8;
        if (ReadBits(frame, ref bit, 1) == 0) // streaming
            return false;
        bit += 8; // packet id
        if (ReadBits(frame, ref bit, 1) != 0)
            bit += 208; // statistics
        bit += 3 * 64 + 3 * 32; // times; simulation ratio and loads
        if (ReadBits(frame, ref bit, 16) != 51385)
            return false;
        for (int shift = 0; shift < 35 && bit + 8 <= frame.Length * 8; shift += 7)
        {
            uint part = ReadBits(frame, ref bit, 8);
            groupId |= (part & 0x7F) << shift;
            if (part < 0x80)
                return groupId != 0;
        }
        return false;
    }

    private static uint ReadBits(ReadOnlySpan<byte> frame, ref int bit, int count)
    {
        uint value = 0;
        for (int i = 0; i < count; i++, bit++)
            if (bit < frame.Length * 8)
                value |= (uint)(frame[bit >> 3] >> (bit & 7) & 1) << i;
        return value;
    }

    /// <summary>A later part of a game message of more than 1 MB: it has no message id.</summary>
    public static bool IsLaterPart(ReadOnlySpan<byte> frame) =>
        frame.Length > 18
        && frame[0] == (byte)NodeLinkMessage.Relay
        && frame[9] == 2
        && frame[10] == 0xCE
        && frame[16] != 0;

    private static bool TryReadId(ReadOnlySpan<byte> frame, ref int at, out uint id)
    {
        id = 0;
        for (int shift = 0; shift < 35 && at < frame.Length; shift += 7)
        {
            byte part = frame[at++];
            id |= (uint)(part & 0x7F) << shift;
            if (part < 0x80)
                return true;
        }
        return false;
    }

    public static NodeLinkPacket Read(byte[] data)
    {
        if (data == null || data.Length < 9)
            throw new InvalidOperationException("Node-link packet is truncated");
        NodeLinkMessage kind = (NodeLinkMessage)data[0];
        ulong clientId = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(1, 8));
        if (kind == NodeLinkMessage.Attach)
        {
            if (data.Length > 4105)
                throw new InvalidOperationException("Node-link attach payload is too large");
            return new NodeLinkPacket(kind, clientId, 0, data.AsSpan(9).ToArray());
        }
        if (
            kind is NodeLinkMessage.Detach or NodeLinkMessage.AttachAck or NodeLinkMessage.DetachAck
        )
        {
            if (data.Length != 9)
                throw new InvalidOperationException("Node-link control packet has trailing data");
            return new NodeLinkPacket(kind, clientId, 0, Array.Empty<byte>());
        }
        if (kind == NodeLinkMessage.Credit)
        {
            if (data.Length != 13)
                throw new InvalidOperationException("Invalid node-link credit packet");
            int credit = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(9));
            if (credit <= 0)
                throw new InvalidOperationException("Node-link credit must be positive");
            return new NodeLinkPacket(kind, clientId, 0, Array.Empty<byte>(), credit);
        }
        if (kind is NodeLinkMessage.Global or NodeLinkMessage.Plugin)
        {
            if (
                clientId != 0
                || data.Length == 9
                || kind == NodeLinkMessage.Plugin && data.Length > 128 * 1024 + 9
            )
                throw new InvalidOperationException("Invalid node-link global packet");
            byte[] body = data.AsSpan(9).ToArray();
            return new NodeLinkPacket(
                kind,
                0,
                0,
                kind == NodeLinkMessage.Global ? ClusterProtocol.GlobalWire.Unpack(body) : body
            );
        }
        if (kind != NodeLinkMessage.Relay || data.Length < 10)
            throw new InvalidOperationException("Unknown or truncated node-link packet");
        byte[] payload = new byte[data.Length - 10];
        Buffer.BlockCopy(data, 10, payload, 0, payload.Length);
        return new NodeLinkPacket(kind, clientId, data[9], payload);
    }
}

/// <summary>
/// The node's view of its relay links. SE-2194: more than one relay may link (the main relay on the
/// Registry's host and one per region host); each client is attached through exactly one of them,
/// and its frames go back on that link. The first link a relay without a gateway id opens is the
/// main one, which carries the Global and Plugin frames.
/// </summary>
internal sealed class NodeLinkState<TPeer>
    where TPeer : class
{
    /// <summary>What may wait for a client's credit before states are refused: the next one is as good.</summary>
    public const int StateLimit = 4 * 1024 * 1024;

    /// <summary>What may wait before a message is refused that the game sends once (SE-3131): a "new object" or a
    /// removal. A client that is so far behind has to reconnect, or it would miss that message for good.</summary>
    public const int ReliableLimit = 32 * 1024 * 1024;

    /// <summary>More relays than any cluster has; a cap so a misbehaving peer cannot grow the set.</summary>
    public const int MaximumPeers = 16;

    private readonly object m_sync = new object();
    private readonly Dictionary<ulong, TPeer> m_clients = new Dictionary<ulong, TPeer>();
    private readonly Dictionary<ulong, int> m_credits = new Dictionary<ulong, int>();
    private readonly Dictionary<ulong, Queue<PendingRelay>> m_pending =
        new Dictionary<ulong, Queue<PendingRelay>>();
    private readonly Dictionary<ulong, int> m_pendingBytes = new Dictionary<ulong, int>();

    /// <summary>Per client since its attach: messages that waited only because <see cref="ReliableLimit"/> is above
    /// <see cref="StateLimit"/>, the most bytes that waited, and whether one was refused.</summary>
    private readonly Dictionary<ulong, (int Late, int Peak, bool Lost)> m_use =
        new Dictionary<ulong, (int Late, int Peak, bool Lost)>();
    private long m_lateMessages;
    private long m_refusedStates;
    private int m_peakBytes;

    private readonly Dictionary<TPeer, string> m_peers = new Dictionary<TPeer, string>();

    /// <summary>SE-2197: clients of a lost link held for the link-loss window; true once their queue overflowed.</summary>
    private readonly Dictionary<ulong, bool> m_held = new Dictionary<ulong, bool>();

    /// <summary>Clients that aren't attached but still get packets relayed: since when, the last packet, and the last
    /// report.</summary>
    private readonly Dictionary<ulong, (long Since, long Last, long? Reported)> m_strays =
        new Dictionary<ulong, (long Since, long Last, long? Reported)>();

    /// <summary>How long packets for a client that isn't attached are only dropped. Unreliable ones may arrive after its
    /// Detach, and others were under way when this node let it go. The Gateway ends the session on a report, so a normal
    /// node change must not cause one (SE-3145).</summary>
    public const int StrayMilliseconds = 5000;

    /// <summary>A packet arrived for a client that isn't attached through the link it came by. True when the Gateway has
    /// to hear of it: packets keep coming for <see cref="StrayMilliseconds"/>, and then at most once a second. Never for a
    /// client that is attached through another link.</summary>
    public bool ReportStray(ulong clientId, long now)
    {
        lock (m_sync)
        {
            if (m_clients.ContainsKey(clientId))
                return false;
            if (
                !m_strays.TryGetValue(clientId, out (long Since, long Last, long? Reported) stray)
                || now - stray.Last >= StrayMilliseconds
            )
                stray = (now, now, null);
            bool report =
                now - stray.Since >= StrayMilliseconds
                && (stray.Reported == null || now - stray.Reported >= 1000);
            m_strays[clientId] = (stray.Since, now, report ? now : stray.Reported);
            return report;
        }
    }

    /// <summary>Connects a relay link. <paramref name="relayId"/> is empty for the main relay; a second
    /// link of the same relay id replaces nothing and is refused, as the single link was.</summary>
    public bool TryConnect(TPeer peer, string relayId = "")
    {
        lock (m_sync)
        {
            if (m_peers.Count >= MaximumPeers || m_peers.ContainsKey(peer))
                return false;
            foreach (string id in m_peers.Values)
                if (id == relayId)
                    return false;
            m_peers[peer] = relayId;
            return true;
        }
    }

    public bool IsLink(TPeer peer)
    {
        lock (m_sync)
            return m_peers.ContainsKey(peer);
    }

    /// <summary>The relay id a link said in its handshake ("" for the main relay); null when it is no link.</summary>
    public string RelayOf(TPeer peer)
    {
        lock (m_sync)
            return m_peers.TryGetValue(peer, out string id) ? id : null;
    }

    public int PeerCount
    {
        get
        {
            lock (m_sync)
                return m_peers.Count;
        }
    }

    /// <summary>Attaches a client through <paramref name="peer"/>. A client attached through another
    /// link moves to this one (it reconnected through another relay): its queued frames are dropped,
    /// and the result is true, as for a new attach.</summary>
    public bool Attach(ulong clientId, TPeer peer = null)
    {
        lock (m_sync)
        {
            if (clientId == 0 || clientId == NodeLinkCodec.NodeLinkId)
                return false;
            if (m_clients.TryGetValue(clientId, out TPeer current))
            {
                if (peer == null || ReferenceEquals(current, peer))
                    return false;
                m_credits.Remove(clientId);
                m_pending.Remove(clientId);
                m_pendingBytes.Remove(clientId);
            }
            m_use.Remove(clientId);
            m_strays.Remove(clientId);
            m_clients[clientId] = peer ?? SinglePeer();
            return true;
        }
    }

    /// <summary>Detaches a client. With <paramref name="peer"/>, only when it is attached through that
    /// link: a late Detach from the relay the client left does not detach it from the new one. A held
    /// client has no live link, so a Detach from any link ends its hold: the Gateway gave that binding
    /// up, and a later Attach must start a new session, not resume the old one (SE-2199 freeze case 2).
    /// <paramref name="waiting"/>: what waited for credit, in order; nothing for a held client.</summary>
    public bool Detach(ulong clientId, TPeer peer, out PendingRelay[] waiting)
    {
        lock (m_sync)
        {
            waiting = Array.Empty<PendingRelay>();
            if (
                peer != null
                && !m_held.ContainsKey(clientId)
                && m_clients.TryGetValue(clientId, out TPeer current)
                && !ReferenceEquals(current, peer)
            )
                return false;
            m_credits.Remove(clientId);
            if (
                m_pending.Remove(clientId, out Queue<PendingRelay> queue)
                && !m_held.ContainsKey(clientId)
            )
                waiting = queue.ToArray();
            m_pendingBytes.Remove(clientId);
            m_held.Remove(clientId);
            return m_clients.Remove(clientId);
        }
    }

    public bool Detach(ulong clientId, TPeer peer = null) => Detach(clientId, peer, out _);

    /// <summary>How the client's queue was used since its attach; see <see cref="m_use"/>.</summary>
    public (int Late, int Peak, bool Lost) Use(ulong clientId)
    {
        lock (m_sync)
            return m_use.GetValueOrDefault(clientId);
    }

    /// <summary>The same over all clients since the start, with the states refused.</summary>
    public (long Late, int Peak, long RefusedStates) TotalUse()
    {
        lock (m_sync)
            return (m_lateMessages, m_peakBytes, m_refusedStates);
    }

    /// <summary>False: not attached, or too much waits. <paramref name="immediate"/> has data when there is credit and
    /// nothing waits: nothing passes a message that does.</summary>
    public bool SendOrQueue(ulong clientId, PendingRelay relay, out PendingRelay immediate)
    {
        lock (m_sync)
        {
            immediate = default(PendingRelay);
            if (!m_clients.ContainsKey(clientId))
                return false;
            (int late, int peak, bool lost) = m_use.GetValueOrDefault(clientId);
            if (lost)
                return false; // it reconnects; what comes after a lost message has no use
            int credit = m_credits.GetValueOrDefault(clientId);
            if (!m_pending.TryGetValue(clientId, out Queue<PendingRelay> queue))
            {
                if (credit >= Cost(relay))
                {
                    m_credits[clientId] = credit - Cost(relay);
                    immediate = relay;
                    return true;
                }
                m_pending[clientId] = queue = new Queue<PendingRelay>();
            }
            int pendingBytes = m_pendingBytes.GetValueOrDefault(clientId);
            if (pendingBytes > StateLimit - relay.Data.Length)
            {
                // A held client cannot take more: it is let go when it comes back (Resume says overflowed).
                if (m_held.ContainsKey(clientId))
                {
                    m_held[clientId] = true;
                    return true;
                }
                if (relay.Delivery != DeliveryMethod.ReliableOrdered)
                {
                    m_refusedStates++;
                    return false;
                }
                if (pendingBytes > ReliableLimit - relay.Data.Length)
                {
                    m_use[clientId] = (late, peak, true);
                    m_pending.Remove(clientId);
                    m_pendingBytes.Remove(clientId);
                    return false;
                }
                late++;
                m_lateMessages++;
            }
            queue.Enqueue(relay);
            pendingBytes += relay.Data.Length;
            m_pendingBytes[clientId] = pendingBytes;
            m_use[clientId] = (late, Math.Max(peak, pendingBytes), false);
            m_peakBytes = Math.Max(m_peakBytes, pendingBytes);
            return true;
        }
    }

    /// <summary>Credit from <paramref name="peer"/> counts only for a client attached through it.</summary>
    public PendingRelay[] GrantCredit(ulong clientId, int bytes, TPeer peer = null)
    {
        lock (m_sync)
        {
            if (
                !m_clients.TryGetValue(clientId, out TPeer current)
                || bytes <= 0
                || (peer != null && !ReferenceEquals(current, peer))
            )
                return Array.Empty<PendingRelay>();
            int credit = (int)
                Math.Min(int.MaxValue, (long)m_credits.GetValueOrDefault(clientId) + bytes);
            if (!m_pending.TryGetValue(clientId, out Queue<PendingRelay> queue))
            {
                m_credits[clientId] = credit;
                return Array.Empty<PendingRelay>();
            }
            List<PendingRelay> ready = new List<PendingRelay>();
            while (queue.Count != 0 && Cost(queue.Peek()) <= credit)
            {
                PendingRelay relay = queue.Dequeue();
                m_pendingBytes[clientId] -= relay.Data.Length;
                credit -= Cost(relay);
                ready.Add(relay);
            }
            if (queue.Count == 0)
            {
                m_pending.Remove(clientId);
                m_pendingBytes.Remove(clientId);
            }
            m_credits[clientId] = credit;
            return ready.ToArray();
        }
    }

    private static int Cost(PendingRelay relay) => relay.Data.Length + NodeLinkCodec.MessageCredit;

    public bool Contains(ulong clientId)
    {
        lock (m_sync)
            return m_clients.ContainsKey(clientId);
    }

    /// <summary>Whether <paramref name="clientId"/> is attached through <paramref name="peer"/>.</summary>
    public bool Contains(ulong clientId, TPeer peer)
    {
        lock (m_sync)
            return m_clients.TryGetValue(clientId, out TPeer current)
                && ReferenceEquals(current, peer);
    }

    public bool TryGetPeer(ulong clientId, out TPeer peer)
    {
        lock (m_sync)
            return m_clients.TryGetValue(clientId, out peer) && peer != null;
    }

    /// <summary>
    /// SE-2197: drops a link but keeps its clients, held: what is sent to them queues (no credit) until <see cref="Resume"/>
    /// moves them to a new link or <see cref="Release"/> lets them go. Returns the clients held.
    /// </summary>
    public ulong[] Hold(TPeer peer)
    {
        lock (m_sync)
        {
            if (!m_peers.Remove(peer))
                return Array.Empty<ulong>();
            List<ulong> clients = new List<ulong>();
            foreach (KeyValuePair<ulong, TPeer> entry in m_clients)
                if (ReferenceEquals(entry.Value, peer))
                    clients.Add(entry.Key);
            foreach (ulong client in clients)
            {
                m_credits.Remove(client);
                m_held[client] = false;
            }
            return clients.ToArray();
        }
    }

    public bool IsHeld(ulong clientId)
    {
        lock (m_sync)
            return m_held.ContainsKey(clientId);
    }

    /// <summary>A held client attached again through <paramref name="peer"/>: it keeps its queue. False: it was not held.</summary>
    public bool Resume(ulong clientId, TPeer peer, out bool overflowed)
    {
        lock (m_sync)
        {
            if (!m_held.TryGetValue(clientId, out overflowed))
                return false;
            m_held.Remove(clientId);
            m_clients[clientId] = peer;
            return true;
        }
    }

    /// <summary>Lets a held client go. False: it was not held (resumed or gone already).</summary>
    public bool Release(ulong clientId)
    {
        lock (m_sync)
        {
            if (!m_held.Remove(clientId))
                return false;
            m_clients.Remove(clientId);
            m_credits.Remove(clientId);
            m_pending.Remove(clientId);
            m_pendingBytes.Remove(clientId);
            return true;
        }
    }

    /// <summary>Drops a link; returns the clients that were attached through it.</summary>
    public ulong[] Disconnect(TPeer peer)
    {
        lock (m_sync)
        {
            if (!m_peers.Remove(peer))
                return Array.Empty<ulong>();
            List<ulong> clients = new List<ulong>();
            foreach (KeyValuePair<ulong, TPeer> entry in m_clients)
                if (ReferenceEquals(entry.Value, peer))
                    clients.Add(entry.Key);
            foreach (ulong client in clients)
            {
                m_clients.Remove(client);
                m_credits.Remove(client);
                m_pending.Remove(client);
                m_pendingBytes.Remove(client);
            }
            return clients.ToArray();
        }
    }

    /// <summary>The one link, for callers that predate several (a single-relay test harness).</summary>
    private TPeer SinglePeer()
    {
        foreach (TPeer peer in m_peers.Keys)
            return peer;
        return null;
    }
}

internal readonly struct PendingRelay
{
    public readonly byte[] Data;
    public readonly byte Channel;
    public readonly DeliveryMethod Delivery;

    public PendingRelay(byte[] data, byte channel, DeliveryMethod delivery)
    {
        Data = data;
        Channel = channel;
        Delivery = delivery;
    }
}
