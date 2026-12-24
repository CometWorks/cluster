using System.Net;
using System.Net.Sockets;
using ClusterPlugin;
using LiteNetLib;
using LiteNetLib.Utils;

namespace ClusterRegistry;

/// <summary>
/// SE-2220 (Shared/Cluster/Transport/LinkMtu.cs): the region link's path MTU caps the node links' datagrams.
/// A loopback proxy drops every datagram above the cap, as a VPN with that MTU and DF set would; a node link
/// whose ends set MtuOverride as the node (before Accept) and the relay (gateway-rs's mtu_override) do still
/// carries 20 KB each way. Earned red: without the override both ends send 1024-byte payloads, the proxy drops
/// them and the transfer never completes.
/// </summary>
internal static partial class SelfTest
{
    private static void TestLinkMtu()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("link-mtu: " + what);
        }
        Check(
            LinkMtu.Cap(1380) == 0 && LinkMtu.Cap(1280) == 0,
            "a VPN MTU of 1280 or more needs no cap"
        );
        Check(
            LinkMtu.Cap(1072) == 0 && LinkMtu.Cap(1071) == 1023,
            "the cap starts below 1024 + 48"
        );
        Check(
            LinkMtu.Cap(576) == 528 && LinkMtu.Cap(0) == 0,
            "576 caps at 528; an unset MTU caps nothing"
        );
        Check(
            DirectGateway.MainRelayLinkMtu(null) == 0
                && DirectGateway.MainRelayLinkMtu([Relay(1380), Relay(900), Relay(0)]) == 852,
            "the main relay takes the smallest cap of the regions"
        );

        int cap = LinkMtu.Cap(576);
        using Socket front = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        using Socket back = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        front.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        back.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int largest = 0;
        int dropped = 0;
        EndPoint? client = null;
        EventBasedNetListener nodeEvents = new();
        EventBasedNetListener relayEvents = new();
        NetManager node = new(nodeEvents) { ChannelsCount = 16 };
        NetManager relay = new(relayEvents) { ChannelsCount = 16, MtuOverride = cap };
        using CancellationTokenSource stop = new();
        void Forward(Socket from, Func<EndPoint?> to, bool fromClient)
        {
            byte[] buffer = new byte[65536];
            while (!stop.IsCancellationRequested)
            {
                if (!from.Poll(50_000, SelectMode.SelectRead))
                    continue;
                EndPoint sender = new IPEndPoint(IPAddress.Any, 0);
                int length = from.ReceiveFrom(buffer, ref sender);
                if (fromClient)
                    client = sender;
                Interlocked.Exchange(ref largest, Math.Max(Volatile.Read(ref largest), length));
                if (length > cap)
                {
                    Interlocked.Increment(ref dropped);
                    continue;
                }
                if (to() is { } target)
                    (fromClient ? back : front).SendTo(buffer, length, SocketFlags.None, target);
            }
        }
        Thread? up = null;
        Thread? down = null;
        try
        {
            node.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0);
            relay.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0);
            IPEndPoint nodeAt = new(IPAddress.Loopback, node.LocalPort);
            up = new(() => Forward(front, () => nodeAt, true)) { IsBackground = true };
            down = new(() => Forward(back, () => client, false)) { IsBackground = true };
            up.Start();
            down.Start();
            nodeEvents.ConnectionRequestEvent += request =>
            {
                node.MtuOverride = cap; // as DirectTransportNodeLinkPatch does before Accept
                request.Accept();
            };
            byte[] big = Enumerable.Range(0, 20_000).Select(i => (byte)i).ToArray();
            bool atNode = false;
            bool atRelay = false;
            nodeEvents.NetworkReceiveEvent += (peer, reader, _, _) =>
            {
                atNode |= reader.GetRemainingBytes().AsSpan().SequenceEqual(big);
                peer.Send(big, DeliveryMethod.ReliableOrdered);
            };
            relayEvents.NetworkReceiveEvent += (_, reader, _, _) =>
                atRelay |= reader.GetRemainingBytes().AsSpan().SequenceEqual(big);
            NetPeer link = relay.Connect(
                new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)front.LocalEndPoint!).Port),
                "link-mtu"
            );
            DateTime deadline = DateTime.UtcNow.AddSeconds(20);
            bool sent = false;
            while (!(atNode && atRelay) && DateTime.UtcNow < deadline)
            {
                node.PollEvents();
                relay.PollEvents();
                if (!sent && link.ConnectionState == ConnectionState.Connected)
                {
                    link.Send(big, DeliveryMethod.ReliableOrdered);
                    sent = true;
                }
                Thread.Sleep(5);
            }
            Check(
                atNode && atRelay,
                $"20 KB each way through a {cap}-byte path: node {atNode}, relay {atRelay}, {dropped} dropped"
            );
            Check(largest <= cap, $"a {largest}-byte datagram exceeds the {cap}-byte cap");
            Check(link.Mtu == cap, $"the relay end runs at {link.Mtu}, not {cap}");
            Check(
                node.FirstPeer?.Mtu == cap,
                $"the node end runs at {node.FirstPeer?.Mtu}, not {cap}"
            );
        }
        finally
        {
            stop.Cancel();
            // They poll the sockets, which are disposed next.
            up?.Join();
            down?.Join();
            node.Stop();
            relay.Stop();
        }
    }

    private static RegionRelayOptions Relay(int mtu) =>
        new("r", "eu", new IPEndPoint(IPAddress.Loopback, 1), null, null, null, 180, 10, mtu);
}
