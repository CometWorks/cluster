// The node's end of `lnl-interop link` (GatewayRs/interop/src/link.rs): what a node sends while a client loads a large
// grid (SE-3103). MyReplicationServer.SendStreamingEntry queues one small reliable message per replicated block and then
// the grid; state updates go on meanwhile (--updates a second). The NetManager runs threaded, with direct-transport's settings.
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using LiteNetLib;

static class LinkNode
{
    const byte State = 3;

    public static int Run(string[] args)
    {
        int port = 0,
            blocks = 19600,
            grid = 540_000,
            clients = 1,
            updates = 60;
        for (int i = 1; i < args.Length; i += 2)
        {
            int value = int.Parse(args[i + 1]);
            switch (args[i])
            {
                case "--port":
                    port = value;
                    break;
                case "--blocks":
                    blocks = value;
                    break;
                case "--grid":
                    grid = value;
                    break;
                case "--clients":
                    clients = value;
                    break;
                case "--updates":
                    updates = value;
                    break;
                default:
                    throw new ArgumentException("unknown option " + args[i]);
            }
        }

        var listener = new EventBasedNetListener();
        var manager = new NetManager(listener)
        {
            ChannelsCount = 16,
            DisconnectTimeout = 30000,
            UnsyncedEvents = false,
            AutoRecycle = true,
        };
        NetPeer? peer = null;
        string? ended = null;
        var open = new long[clients]; // bytes sent and not credited: against the 4 MiB window
        var ready = new int[clients];
        long worstOpen = 0;
        listener.ConnectionRequestEvent += request => peer = request.Accept();
        listener.PeerDisconnectedEvent += (_, info) => ended ??= info.Reason.ToString();
        listener.NetworkReceiveEvent += (_, reader, _, _) =>
        {
            byte kind = reader.GetByte(),
                id = reader.GetByte();
            if (kind == 10)
                open[id] -= reader.GetInt();
            else if (kind == 11)
                ready[id]++;
        };
        manager.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, port);
        while (peer == null)
        {
            manager.PollEvents();
            Thread.Sleep(1);
        }
        Thread.Sleep(3000); // the round trip is measured by now
        var clock = Stopwatch.StartNew();
        void Send(byte kind, int client, int size, DeliveryMethod method)
        {
            var data = new byte[size];
            data[0] = kind;
            data[1] = (byte)client;
            open[client] += size;
            worstOpen = Math.Max(worstOpen, open[client]);
            peer.Send(data, (byte)client, method);
        }
        for (int client = 0; client < clients; client++)
        {
            for (int i = 0; i < blocks; i++)
                Send(1, client, 60, DeliveryMethod.ReliableOrdered);
            Send(2, client, grid, DeliveryMethod.ReliableOrdered);
        }
        int worstQueue = 0;
        double queueEmpty = 0,
            nextFrame = 0,
            nextReport = 0;
        while (ended == null)
        {
            manager.PollEvents();
            double now = clock.Elapsed.TotalSeconds;
            int queue = Enumerable
                .Range(0, clients)
                .Max(client => peer.GetPacketsCountInReliableQueue((byte)client, true));
            worstQueue = Math.Max(worstQueue, queue);
            if (queue > 0)
                queueEmpty = now;
            if (now >= nextReport)
            {
                nextReport += 2;
                // Everything was queued at 0 s, so the oldest waiting message is as old as the clock.
                Console.WriteLine(
                    $"node {now:F1}s queue={queue} oldest={(queue > 0 ? now : 0):F1}s open={open.Max()} ready={ready.Sum()} rtt={peer.Ping * 2}"
                );
            }
            if (ready.All(count => count == blocks))
            {
                peer.Send([0, 0], 0, DeliveryMethod.ReliableOrdered);
                Console.WriteLine(
                    $"RESULT node complete at={now:F1}s sent={queueEmpty:F1}s worstQueue={worstQueue} worstOpen={worstOpen}"
                );
                Thread.Sleep(1500);
                manager.Stop();
                return 0;
            }
            while (now >= nextFrame)
            {
                nextFrame += 1.0 / updates;
                for (int client = 0; client < clients; client++)
                    Send(State, client, 143, DeliveryMethod.Unreliable);
            }
            Thread.Sleep(1);
        }
        Console.WriteLine(
            $"RESULT node ended='{ended}' at={clock.Elapsed.TotalSeconds:F1}s worstQueue={worstQueue} worstOpen={worstOpen} ready={ready.Sum()}"
        );
        return 1;
    }
}
