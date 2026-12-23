using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Runtime.CompilerServices;
using LiteNetLib;
using LiteNetLib.Utils;
using VRage.GameServices;

namespace ClusterPlugin;

public static class DirectTransportNodeLinkPatch
{
    private const byte Channels = 16;

    /// <summary>SE-2220: <see cref="LinkMtu.Cap"/> of CLUSTER_LINK_MTU, the region link's path MTU; 0 without one.</summary>
    internal static readonly int LinkMtuCap = int.TryParse(
        Environment.GetEnvironmentVariable("CLUSTER_LINK_MTU"),
        out int mtu
    )
        ? LinkMtu.Cap(mtu)
        : 0;
    private static readonly ConditionalWeakTable<object, NodeLinkState<NetPeer>> States =
        new ConditionalWeakTable<object, NodeLinkState<NetPeer>>();
    private static readonly object GlobalSync = new object();
    private static NetPeer m_globalPeer;
    public static Action<byte[]> PluginMessageReceived;
    public static bool IsConnected
    {
        get
        {
            lock (GlobalSync)
                return m_globalPeer?.ConnectionState == ConnectionState.Connected;
        }
    }

    /// <summary>SE-2192: the gateway link's measured round trip in ms; 0 without a link.</summary>
    public static int GlobalRoundTripMilliseconds()
    {
        lock (GlobalSync)
            return m_globalPeer?.ConnectionState == ConnectionState.Connected
                ? m_globalPeer.RoundTripTime
                : 0;
    }

    public static bool SendPlugin(byte[] payload)
    {
        if (payload == null || payload.Length == 0 || payload.Length > 128 * 1024)
            return false;
        lock (GlobalSync)
        {
            if (
                m_globalPeer?.ConnectionState != ConnectionState.Connected
                || m_globalPeer.GetPacketsCountInReliableQueue(0, false) > 256
            )
                return false;
            m_globalPeer.Send(
                NodeLinkCodec.Write(
                    NodeLinkMessage.Plugin,
                    0,
                    payload: payload,
                    payloadLength: payload.Length
                ),
                0,
                DeliveryMethod.ReliableUnordered
            );
            return true;
        }
    }

    public static Action<byte[]> GlobalMessageReceived;
    public static Action<bool> GlobalLinkChanged;
    public static Func<ulong, byte[], bool> AttachBindingAccepted;
    public static Action<ulong> AttachBindingRemoved;

    /// <summary>SE-2330: a client held through a link loss came back on a new link (network thread).</summary>
    public static Action<ulong> ClientResumed;

    /// <summary>SE-2849: a client's node link is lost and what the node sends it queues from here on (network thread).</summary>
    public static Action<ulong> ClientHeld;

    /// <summary>
    /// SE-2197: how long the clients of a lost link to a relay on another host are kept (the Registry's link-loss window
    /// for this node, from the heartbeat answer); 0 lets them go at once, as before. The relay re-attaches a kept client
    /// when its link is back and the client goes on where it was; the window run out lets it go as a lost link did.
    /// </summary>
    public static double LinkLossHoldSeconds;

    private static readonly ConcurrentDictionary<ulong, System.Threading.Timer> HeldClients =
        new ConcurrentDictionary<ulong, System.Threading.Timer>();

    private static readonly Lazy<System.Collections.Generic.HashSet<System.Net.IPAddress>> LocalAddresses =
        new Lazy<System.Collections.Generic.HashSet<System.Net.IPAddress>>(() =>
        {
            var addresses = new System.Collections.Generic.HashSet<System.Net.IPAddress>();
            foreach (
                System.Net.NetworkInformation.NetworkInterface nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            )
            foreach (
                System.Net.NetworkInformation.UnicastIPAddressInformation address in nic.GetIPProperties().UnicastAddresses
            )
                addresses.Add(address.Address);
            return addresses;
        });

    /// <summary>
    /// SE-2199 test knob: CLUSTER_TEST_LINK_HOLD_LOCAL=1 treats a relay on this host as on another one, so a one-host
    /// bench node holds its clients through a link loss as a region node does (P2-FREEZE-REHANDOVER).
    /// </summary>
    private static readonly bool HoldLocalLinks =
        Environment.GetEnvironmentVariable("CLUSTER_TEST_LINK_HOLD_LOCAL") == "1";

    /// <summary>Whether a relay at <paramref name="address"/> runs on another host, across a link that can be cut.</summary>
    internal static bool OnAnotherHost(System.Net.IPAddress address)
    {
        if (HoldLocalLinks)
            return true;
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        return !System.Net.IPAddress.IsLoopback(address) && !LocalAddresses.Value.Contains(address);
    }

    private static void HoldClient(
        NodeLinkState<NetPeer> nodeLink,
        ulong client,
        string link,
        string reason,
        TimeSpan hold,
        Action<ulong, string> connectionFailed
    )
    {
        long now = DateTime.UtcNow.Ticks;
        long since = now;
        // SE-2364: a loss soon after a return from a hold continues that hold, as the Registry continues its window.
        if (HoldSince.TryGetValue(client, out long current))
            since = current;
        else if (HoldReturns.TryRemove(client, out (long Since, long Back) earlier))
            since = LinkLossHold.Start(now, earlier.Back, earlier.Since);
        HoldSince[client] = since;
        TimeSpan left = hold - TimeSpan.FromTicks(now - since);
        if (left < TimeSpan.Zero)
            left = TimeSpan.Zero;
        Console.WriteLine(
            $"[ClusterPlugin] holding client {client} for {left.TotalSeconds:0} s: node link {link} lost ({reason}), "
                + "a link across hosts may come back inside its link-loss window (SE-2197)"
                + (since == now ? "" : "; the link flapped: the hold continues (SE-2364)")
        );
        var timer = new System.Threading.Timer(
            _ =>
            {
                if (HeldClients.TryRemove(client, out System.Threading.Timer own))
                    own.Dispose();
                HoldSince.TryRemove(client, out long ended);
                if (!nodeLink.Release(client))
                    return;
                Console.WriteLine(
                    $"[ClusterPlugin] client {client} let go: node link {link} not back within {hold.TotalSeconds:0} s (SE-2197)"
                );
                AttachBindingRemoved?.Invoke(client);
                connectionFailed(client, reason);
            },
            null,
            System.Threading.Timeout.Infinite,
            System.Threading.Timeout.Infinite
        );
        if (HeldClients.TryRemove(client, out System.Threading.Timer previous))
            previous.Dispose();
        HeldClients[client] = timer;
        timer.Change(left, System.Threading.Timeout.InfiniteTimeSpan);
    }

    /// <param name="back">The client came back through its node link: a loss within <see cref="LinkLossHold.Quiet"/> continues this hold.</param>
    private static void EndHold(ulong client, bool back = false)
    {
        if (HeldClients.TryRemove(client, out System.Threading.Timer timer))
            timer.Dispose();
        if (HoldSince.TryRemove(client, out long since) && back)
            HoldReturns[client] = (since, DateTime.UtcNow.Ticks);
    }

    /// <summary>SE-2364: when the current hold of a held client started (continued holds keep the first start).</summary>
    private static readonly ConcurrentDictionary<ulong, long> HoldSince =
        new ConcurrentDictionary<ulong, long>();

    /// <summary>SE-2364: a client back from a hold: that hold's start and the return, both UTC ticks.</summary>
    private static readonly ConcurrentDictionary<ulong, (long Since, long Back)> HoldReturns =
        new ConcurrentDictionary<ulong, (long Since, long Back)>();

    // SE-1156: the server-side transport and its physical peer lookup, set when the node link connects.
    private static object m_server;
    private static Func<ulong, bool> m_physicalPeerExists;

    /// <summary>
    /// SE-1156: set on the game thread while a stale member is cleared, so the vanilla leave's
    /// CloseSession keeps the client's new node-link session open.
    /// </summary>
    [ThreadStatic]
    public static ulong KeepSession;

    /// <summary>
    /// SE-1444: node-link sessions whose SessionRequest is still queued. It reaches the game thread through the
    /// transport's engine-event queue, the session's relayed packets through its receive queues, so after a hitch the
    /// client's CLIENT_CONNECTED can run first. The value turns true when it did.
    /// </summary>
    public static readonly ConcurrentDictionary<ulong, bool> SessionRequestQueued =
        new ConcurrentDictionary<ulong, bool>();

    /// <summary>
    /// SE-1156: whether the client has an open session on this node, through the node link or as a
    /// physical Direct Transport peer. Null before the node link has connected.
    /// </summary>
    public static bool? HasSession(ulong client)
    {
        object server = m_server;
        if (server == null)
            return null;
        return State(server).Contains(client) || m_physicalPeerExists(client);
    }

    /// <summary>The largest message to this client that goes over the node link as one unreliable packet; 0 or less without
    /// a link.</summary>
    internal static int UnreliableBytes(ulong client) =>
        m_server is { } server && State(server).TryGetPeer(client, out NetPeer peer)
            ? peer.GetMaxSinglePacketSize(DeliveryMethod.Unreliable) - NodeLinkCodec.RelayHeader
            : 0;

    /// <summary>
    /// T-0154: <paramref name="ordered"/> false sends on LiteNetLib's ReliableUnordered channel, a
    /// separate queue from the ReliableOrdered one the bulk publishes use, so a small frame never
    /// waits behind megabytes of them. Commands and their responses are matched by sequence and
    /// operation id, so they need reliability, not order.
    /// </summary>
    public static bool SendGlobal(byte[] payload, bool ordered = true) =>
        SendGlobal(payload, ordered, out _);

    /// <param name="mark">For an ordered send, where the message ends in the ordered global queue; see <see cref="GlobalStillQueued"/>.</param>
    public static bool SendGlobal(byte[] payload, bool ordered, out GlobalMark mark)
    {
        mark = default;
        if (payload == null || payload.Length == 0)
            return false;
        lock (GlobalSync)
        {
            if (m_globalPeer?.ConnectionState != ConnectionState.Connected)
                return false;
            byte[] frame = NodeLinkCodec.Write(
                NodeLinkMessage.Global,
                0,
                payload: payload,
                payloadLength: payload.Length
            );
            if (ordered)
            {
                NoteOrderedDrain(m_globalPeer);
                m_orderedSent += Fragments(frame.Length, m_globalPeer.Mtu);
                mark = new GlobalMark(m_orderedDrains, m_orderedSent);
            }
            m_globalPeer.Send(
                frame,
                0,
                ordered ? DeliveryMethod.ReliableOrdered : DeliveryMethod.ReliableUnordered
            );
            return true;
        }
    }

    /// <summary>SE-1577: a position in the ordered global queue, counted in LiteNetLib packets since the queue was last seen empty.</summary>
    public readonly record struct GlobalMark(long Drains, long End);

    // SE-1577: packets SendGlobal put on the ordered global channel since it was last seen empty, and how often it was seen empty.
    private static long m_orderedSent;
    private static long m_orderedDrains;

    /// <summary>
    /// SE-1577: whether the ordered global message sent with <paramref name="mark"/> is still in LiteNetLib's outgoing
    /// queue. Other packets on channel 0 (client relays) only make this say true for longer; an empty queue clears
    /// every mark.
    /// </summary>
    public static bool GlobalStillQueued(GlobalMark mark)
    {
        lock (GlobalSync)
        {
            if (m_globalPeer == null)
                return false;
            NoteOrderedDrain(m_globalPeer);
            return mark.Drains == m_orderedDrains
                && m_orderedSent - m_globalPeer.GetPacketsCountInReliableQueue(0, true) < mark.End;
        }
    }

    private static void NoteOrderedDrain(NetPeer peer)
    {
        if (peer.GetPacketsCountInReliableQueue(0, true) != 0)
            return;
        m_orderedDrains++;
        m_orderedSent = 0;
    }

    /// <summary>How many packets LiteNetLib 1.3 splits a reliable frame into (NetPeer.SendInternal).</summary>
    internal static int Fragments(int length, int mtu)
    {
        const int ChanneledHeader = 4,
            FragmentHeader = 6;
        if (length + ChanneledHeader <= mtu)
            return 1;
        int part = mtu - ChanneledHeader - FragmentHeader;
        return (length + part - 1) / part;
    }

    /// <summary>T-0154 diagnostics: packets LiteNetLib still holds on the gateway link, per delivery
    /// kind, channel 0 (global) and all channels summed. Null when there is no link.</summary>
    public static object GlobalQueueDepths()
    {
        NetPeer peer;
        lock (GlobalSync)
            peer = m_globalPeer;
        if (peer == null)
            return null;
        int orderedTotal = 0,
            unorderedTotal = 0;
        for (byte channel = 0; channel < Channels; channel++)
        {
            orderedTotal += peer.GetPacketsCountInReliableQueue(channel, true);
            unorderedTotal += peer.GetPacketsCountInReliableQueue(channel, false);
        }
        return new
        {
            globalOrdered = peer.GetPacketsCountInReliableQueue(0, true),
            globalUnordered = peer.GetPacketsCountInReliableQueue(0, false),
            orderedTotal,
            unorderedTotal,
            clients = m_server is { } server ? ClientQueues(State(server)) : null,
            mtu = peer.Mtu,
            ping = peer.Ping,
        };
    }

    /// <summary>SE-3131: what waited for the Gateway's credit, over all clients since the start.</summary>
    private static object ClientQueues(NodeLinkState<NetPeer> nodeLink)
    {
        (long late, int peak, long refusedStates) = nodeLink.TotalUse();
        return new
        {
            peakBytes = peak,
            overStateLimit = late,
            refusedStates,
        };
    }

    /// <summary>Packets LiteNetLib still holds on the ordered global channel; 0 without a link.</summary>
    public static int GlobalOrderedDepth()
    {
        lock (GlobalSync)
            return m_globalPeer?.GetPacketsCountInReliableQueue(0, true) ?? 0;
    }

    public static bool SendPrefix(
        object __instance,
        ulong remoteUser,
        byte[] data,
        int byteCount,
        MyP2PMessageEnum msgType,
        int channel,
        ref bool result
    )
    {
        NodeLinkState<NetPeer> nodeLink = State(__instance);
        if (!nodeLink.TryGetPeer(remoteUser, out NetPeer peer))
            return true;
        bool reliable =
            msgType == MyP2PMessageEnum.Reliable
            || msgType == MyP2PMessageEnum.ReliableWithBuffering;
        DeliveryMethod delivery = reliable
            ? DeliveryMethod.ReliableOrdered
            : DeliveryMethod.Unreliable;
        byte[] envelope = NodeLinkCodec.Write(
            NodeLinkMessage.Relay,
            remoteUser,
            checked((byte)channel),
            data,
            byteCount
        );
        if (!reliable && envelope.Length > peer.GetMaxSinglePacketSize(DeliveryMethod.Unreliable))
            delivery = DeliveryMethod.ReliableUnordered;
        // Held over the send as well: credit on the network thread would let the next message pass this one.
        lock (nodeLink)
        {
            if (
                nodeLink.SendOrQueue(
                    remoteUser,
                    new PendingRelay(envelope, LinkChannel(remoteUser), delivery),
                    out PendingRelay immediate
                )
            )
            {
                if (immediate.Data != null)
                    peer.Send(immediate.Data, immediate.Channel, immediate.Delivery);
                result = true;
                return false;
            }
        }
        if (nodeLink.Use(remoteUser).Lost && AskReconnect(remoteUser))
        {
            Console.WriteLine(
                $"[ClusterPlugin] node_link_queue_full client={remoteUser} limitBytes={NodeLinkState<NetPeer>.ReliableLimit} action=reconnect (SE-3131)"
            );
            ControlReassertService.ReconnectAfterLoss(remoteUser, "node-link-queue-full");
        }
        return true;
    }

    private static readonly ConcurrentDictionary<ulong, long> ReconnectAsked = new();

    /// <summary>Once every 10 s for a client: the Gateway may not have got the last request.</summary>
    private static bool AskReconnect(ulong client)
    {
        long now = Environment.TickCount64;
        if (ReconnectAsked.TryGetValue(client, out long last) && now - last < 10_000)
            return false;
        ReconnectAsked[client] = now;
        return true;
    }

    public static bool AcceptSessionPrefix(object __instance, ulong remotePeerId, ref bool result)
    {
        NodeLinkState<NetPeer> nodeLink = State(__instance);
        if (!nodeLink.Contains(remotePeerId))
            return true;
        result = true;
        return false;
    }

    public static bool CloseSessionPrefix(object __instance, ulong remotePeerId, ref bool result)
    {
        NodeLinkState<NetPeer> nodeLink = State(__instance);
        if (nodeLink.Release(remotePeerId))
        {
            EndHold(remotePeerId);
            AttachBindingRemoved?.Invoke(remotePeerId);
            result = true;
            return false;
        }
        if (!nodeLink.TryGetPeer(remotePeerId, out NetPeer peer))
            return true;
        if (remotePeerId == KeepSession)
        {
            result = true;
            return false;
        }
        peer.Send(
            NodeLinkCodec.Write(NodeLinkMessage.Detach, remotePeerId),
            LinkChannel(remotePeerId),
            DeliveryMethod.ReliableOrdered
        );
        nodeLink.Detach(remotePeerId);
        AttachBindingRemoved?.Invoke(remotePeerId);
        result = true;
        return false;
    }

    public static bool GetSessionStatePrefix(
        object __instance,
        ulong remoteUser,
        ref MyP2PSessionState state,
        ref bool result
    )
    {
        NodeLinkState<NetPeer> nodeLink = State(__instance);
        if (!nodeLink.TryGetPeer(remoteUser, out NetPeer peer))
            return true;
        // SE-2197: a held client stays connected for the game; its link is only away.
        bool connected =
            peer.ConnectionState == ConnectionState.Connected || nodeLink.IsHeld(remoteUser);
        state = default(MyP2PSessionState);
        state.ConnectionActive = connected;
        state.UsingRelay = false;
        result = connected;
        return false;
    }

    public static bool ConnectionRequestPrefix(
        object __instance,
        ConnectionRequest request,
        NetManager manager,
        string protocolKey,
        Func<ulong, bool> physicalPeerExists,
        Action<string> log
    )
    {
        NodeLinkState<NetPeer> nodeLink = State(__instance);
        int position = request.Data.Position;
        if (
            !request.Data.TryGetString(out string key)
            || key != protocolKey
            || !request.Data.TryGetULong(out ulong clientId)
        )
        {
            request.Data.SetPosition(position);
            return true;
        }
        if (clientId != NodeLinkCodec.NodeLinkId)
        {
            request.Data.SetPosition(position);
            if (nodeLink.Contains(clientId))
            {
                request.Reject();
                return false;
            }
            return true;
        }
        // SE-2194: a region relay appends its gateway id after the token; the main relay sends none.
        string relayId = "";
        if (
            request.Data.AvailableBytes == 0
            || request.Data.GetString() != NodeLinkCodec.ProtocolKey
            || request.Data.AvailableBytes == 0
            || !NodeLinkAuth.Accepts(request.Data.GetString())
            || (request.Data.AvailableBytes != 0 && !TryReadRelayId(request.Data, out relayId))
        )
        {
            // Security.md §4.1/§4.3: the node⇄Gateway data link carries the registry-issued join
            // token, so reaching the port is not enough to attach clients to this node.
            log(
                "Rejected cluster node link from "
                    + request.RemoteEndPoint
                    + ": join token not accepted"
            );
            request.Reject();
            return false;
        }
        manager.ChannelsCount = Channels;
        // SE-2220: a peer takes its MTU at Accept; the region link's path MTU caps it when it is small.
        if (LinkMtuCap > 0)
            manager.MtuOverride = LinkMtuCap;
        NetPeer peer = request.Accept();
        peer.Tag = 0uL;
        if (!nodeLink.TryConnect(peer, relayId))
        {
            log(
                "Refused a second cluster node link of relay '"
                    + relayId
                    + "' from "
                    + request.RemoteEndPoint
            );
            peer.Disconnect();
        }
        else
        {
            NodeLinkPacking.Enable(peer);
            m_physicalPeerExists = physicalPeerExists;
            m_server = __instance;
            // Global and Plugin frames travel on the main relay's link only (SE-2194).
            if (relayId.Length == 0)
            {
                lock (GlobalSync)
                    m_globalPeer = peer;
                GlobalLinkChanged?.Invoke(true);
            }
            log(
                "Accepted cluster node link from "
                    + request.RemoteEndPoint
                    + (relayId.Length == 0 ? "" : " (region relay " + relayId + ")")
            );
        }
        return false;
    }

    /// <summary>The optional relay id after the join token: one LiteNetLib string, 1..64 printable
    /// characters, and nothing after it.</summary>
    private static bool TryReadRelayId(NetDataReader data, out string relayId)
    {
        relayId = "";
        if (!data.TryGetString(out string id) || data.AvailableBytes != 0)
            return false;
        if (id == null || id.Length == 0 || id.Length > 64)
            return false;
        foreach (char c in id)
            if (c < 0x21 || c > 0x7E)
                return false;
        relayId = id;
        return true;
    }

    public static void DisconnectedPostfix(
        object __instance,
        NetPeer peer,
        string reason,
        Action<ulong, string> connectionFailed
    )
    {
        NodeLinkState<NetPeer> nodeLink = State(__instance);
        bool globalDisconnected;
        lock (GlobalSync)
        {
            globalDisconnected = ReferenceEquals(m_globalPeer, peer);
            if (globalDisconnected)
                m_globalPeer = null;
        }
        if (globalDisconnected)
            GlobalLinkChanged?.Invoke(false);
        double holdSeconds = LinkLossHoldSeconds;
        if (holdSeconds > 0 && OnAnotherHost(peer.Address))
        {
            foreach (ulong client in nodeLink.Hold(peer))
            {
                ClientHeld?.Invoke(client);
                HoldClient(
                    nodeLink,
                    client,
                    peer.Address + ":" + peer.Port,
                    reason,
                    TimeSpan.FromSeconds(holdSeconds),
                    connectionFailed
                );
            }
            return;
        }
        foreach (ulong client in nodeLink.Disconnect(peer))
        {
            AttachBindingRemoved?.Invoke(client);
            connectionFailed(client, reason);
        }
    }

    public static bool ReceivePrefix(
        object __instance,
        NetPeer peer,
        NetPacketReader reader,
        Action<string> log,
        Func<ulong, bool> physicalPeerExists,
        Action<ulong> sessionRequest,
        Action<ulong, string> connectionFailed,
        Action<int, ulong, byte[]> enqueue
    )
    {
        NodeLinkState<NetPeer> nodeLink = State(__instance);
        if (!nodeLink.IsLink(peer))
            return true;
        NodeLinkPacket[] packets;
        try
        {
            packets = NodeLinkCodec
                .Split(reader.GetRemainingBytes())
                .Select(NodeLinkCodec.Read)
                .ToArray();
        }
        catch (Exception exception)
        {
            log("Rejected malformed cluster node-link packet: " + exception.Message);
            peer.Disconnect();
            return false;
        }
        foreach (NodeLinkPacket packet in packets)
            Receive(
                nodeLink,
                peer,
                packet,
                log,
                physicalPeerExists,
                sessionRequest,
                connectionFailed,
                enqueue
            );
        return false;
    }

    private static void Receive(
        NodeLinkState<NetPeer> nodeLink,
        NetPeer peer,
        NodeLinkPacket packet,
        Action<string> log,
        Func<ulong, bool> physicalPeerExists,
        Action<ulong> sessionRequest,
        Action<ulong, string> connectionFailed,
        Action<int, ulong, byte[]> enqueue
    )
    {
        if (packet.Kind == NodeLinkMessage.Attach)
        {
            if (physicalPeerExists(packet.ClientId))
            {
                log(
                    "Rejected node-link client ID already used by a physical peer: "
                        + packet.ClientId
                );
                peer.Send(
                    NodeLinkCodec.Write(NodeLinkMessage.Detach, packet.ClientId),
                    LinkChannel(packet.ClientId),
                    DeliveryMethod.ReliableOrdered
                );
                return;
            }
            if (AttachBindingAccepted?.Invoke(packet.ClientId, packet.Payload) == false)
            {
                log(
                    "Rejected client without a current World Authority player binding: "
                        + packet.ClientId
                );
                peer.Send(
                    NodeLinkCodec.Write(NodeLinkMessage.Detach, packet.ClientId),
                    LinkChannel(packet.ClientId),
                    DeliveryMethod.ReliableOrdered
                );
                return;
            }
            // SE-2197: a client held through a link loss goes on through the link it came back on, with what queued.
            if (nodeLink.Resume(packet.ClientId, peer, out bool overflowed))
            {
                EndHold(packet.ClientId, back: true);
                if (overflowed)
                {
                    log(
                        "Client "
                            + packet.ClientId
                            + " came back after link loss with more queued than a link holds; letting it go"
                    );
                    nodeLink.Detach(packet.ClientId, peer);
                    AttachBindingRemoved?.Invoke(packet.ClientId);
                    connectionFailed(packet.ClientId, "link-loss queue overflowed");
                    peer.Send(
                        NodeLinkCodec.Write(NodeLinkMessage.Detach, packet.ClientId),
                        LinkChannel(packet.ClientId),
                        DeliveryMethod.ReliableOrdered
                    );
                    return;
                }
                log(
                    "Resumed client "
                        + packet.ClientId
                        + " through cluster node link after link loss (SE-2197)"
                );
                ClientResumed?.Invoke(packet.ClientId);
                peer.Send(
                    NodeLinkCodec.Write(NodeLinkMessage.AttachAck, packet.ClientId),
                    LinkChannel(packet.ClientId),
                    DeliveryMethod.ReliableOrdered
                );
                return;
            }
            bool attached = nodeLink.Attach(packet.ClientId, peer);
            if (attached)
            {
                log("Accepted client " + packet.ClientId + " through cluster node link");
                NodeLinkQueue.Released(packet.ClientId, null);
                SessionRequestQueued[packet.ClientId] = false;
                sessionRequest(packet.ClientId);
            }
            if (attached || nodeLink.Contains(packet.ClientId, peer))
                peer.Send(
                    NodeLinkCodec.Write(NodeLinkMessage.AttachAck, packet.ClientId),
                    LinkChannel(packet.ClientId),
                    DeliveryMethod.ReliableOrdered
                );
        }
        else if (packet.Kind == NodeLinkMessage.Detach)
        {
            KeptView.Detached(packet.ClientId);
            bool wasHeld = nodeLink.IsHeld(packet.ClientId);
            bool detached;
            PendingRelay[] waiting;
            (int Late, int Peak, bool Lost) use;
            (int Objects, int Events, int Sent, int SentBytes) flushed = default;
            lock (nodeLink)
            {
                use = nodeLink.Use(packet.ClientId);
                detached = nodeLink.Detach(packet.ClientId, peer, out waiting);
                if (detached)
                    flushed = NodeLinkQueue.Flush(
                        peer,
                        LinkChannel(packet.ClientId),
                        packet.ClientId,
                        waiting
                    );
            }
            if (detached)
            {
                if (wasHeld)
                {
                    EndHold(packet.ClientId);
                    log(
                        "Client "
                            + packet.ClientId
                            + " held after link loss was detached by the Gateway; its next attach starts a new session"
                    );
                }
                // The answer goes behind the rest, on the same channel.
                log(
                    "Gateway detached client "
                        + packet.ClientId
                        + " waitedForCredit="
                        + waiting.Length
                        + "/"
                        + waiting.Sum(relay => relay.Data.Length)
                        + "B peak="
                        + use.Peak
                        + "B overStateLimit="
                        + use.Late
                        + " sentWithoutCredit="
                        + flushed.Sent
                        + "/"
                        + flushed.SentBytes
                        + "B"
                        + " droppedNewObjects="
                        + flushed.Objects
                        + " droppedEvents="
                        + flushed.Events
                        + " queuedPackets="
                        + peer.GetPacketsCountInReliableQueue(LinkChannel(packet.ClientId), true)
                );
                AttachBindingRemoved?.Invoke(packet.ClientId);
                connectionFailed(packet.ClientId, "Gateway detached client");
            }
            peer.Send(
                NodeLinkCodec.Write(NodeLinkMessage.DetachAck, packet.ClientId),
                LinkChannel(packet.ClientId),
                DeliveryMethod.ReliableOrdered
            );
        }
        else if (packet.Kind == NodeLinkMessage.Credit)
        {
            lock (nodeLink)
                foreach (
                    PendingRelay pending in nodeLink.GrantCredit(
                        packet.ClientId,
                        packet.Credit,
                        peer
                    )
                )
                    peer.Send(pending.Data, pending.Channel, pending.Delivery);
        }
        else if (packet.Kind is NodeLinkMessage.AttachAck or NodeLinkMessage.DetachAck)
        {
            log("Rejected directionally invalid node-link acknowledgement");
            peer.Disconnect();
        }
        else if (packet.Kind == NodeLinkMessage.Plugin)
            PluginMessageReceived?.Invoke(packet.Payload);
        else if (packet.Kind == NodeLinkMessage.Global)
            TestLinkDelay.Defer(() => GlobalMessageReceived?.Invoke(packet.Payload)); // SE-2193
        else if (packet.Channel == KeptView.ReadyLogChannel)
            KeptView.OnReadyLog(packet.ClientId, packet.Payload);
        else if (nodeLink.Contains(packet.ClientId, peer))
            enqueue(packet.Channel, packet.ClientId, packet.Payload);
        else
        {
            // The gateway relayed a game packet for a client this node does not consider
            // attached: the two sides have diverged (seen after topology changes). Silence
            // here black-holes the client's requests while its session looks healthy
            // (KI-2, split-brain ghost world). Say so, and send Detach back so the gateway
            // re-attaches the client or drops it cleanly instead of relaying into the void.
            if (NoteUnattachedRelay(packet.ClientId))
            {
                log(
                    "Dropped relayed packet for unattached client "
                        + packet.ClientId
                        + "; sent Detach so the gateway re-attaches or disconnects it"
                );
                peer.Send(
                    NodeLinkCodec.Write(NodeLinkMessage.Detach, packet.ClientId),
                    LinkChannel(packet.ClientId),
                    DeliveryMethod.ReliableOrdered
                );
            }
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<
        ulong,
        long
    > UnattachedRelayNoted = new();

    /// <summary>At most one notification per client per second, so a fast packet stream
    /// cannot flood the log or the link while the gateway converges.</summary>
    private static bool NoteUnattachedRelay(ulong clientId)
    {
        long now = Environment.TickCount64;
        long last = UnattachedRelayNoted.GetOrAdd(clientId, long.MinValue);
        if (now - last < 1000)
            return false;
        return UnattachedRelayNoted.TryUpdate(clientId, now, last);
    }

    private static byte LinkChannel(ulong clientId) => (byte)(clientId % Channels);

    private static NodeLinkState<NetPeer> State(object instance) =>
        States.GetValue(instance, _ => new NodeLinkState<NetPeer>());
}
