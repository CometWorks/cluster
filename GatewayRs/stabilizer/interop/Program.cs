// The Network Stabilizer plugin's own client engine (Shared/Stabilizer of the plugin) against the
// Rust server engine (examples/echo_server.rs) over loopback UDP, impaired here in both directions.
// Datagrams are [reliable][channel][payload]. The client sends 60 game packets a second and a
// reliable one every 250 ms; the server echoes each back. Prints the round trip's delivery.
//
//   PluginClient <server addr> <seconds> <plugin: on|off> <loss> <duplicate> <base ms> <jitter ms>
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Shared.Stabilizer;

var server = IPEndPoint.Parse(args[0]);
var seconds = double.Parse(args[1]);
var plugin = args[2] == "on";
var link = new Impair(
    double.Parse(args[3]),
    double.Parse(args[4]),
    double.Parse(args[5]),
    double.Parse(args[6])
);
var client = new Client(server, link, plugin);
client.Run(seconds);
return 0;

record Impair(double Loss, double Duplicate, double BaseMs, double JitterMs);

class Client : IStabilizerTransport
{
    private const ulong Server = 100;
    private readonly UdpClient udp = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly IPEndPoint server;
    private readonly Impair link;
    private readonly StabilizerEngine engine;
    private readonly Random random = new(2677);
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly PriorityQueue<Action, (double, long)> due = new();
    private long order;
    private double lastReliableUp;
    private double lastReliableDown;
    private readonly List<uint> echoed = new();
    private readonly List<uint> echoedReliable = new();
    private int foreign;

    public Client(IPEndPoint server, Impair link, bool plugin)
    {
        this.server = server;
        this.link = link;
        if (plugin)
            engine = new StabilizerEngine(false, this)
            {
                ServerPeer = Server,
                MaxPayload = 500 - Wire.Overhead,
            };
    }

    private double Now => clock.Elapsed.TotalMilliseconds;

    private double Delay() => link.BaseMs - link.JitterMs * Math.Log(1 - random.NextDouble());

    // Unreliable: lost, duplicated and reordered. Reliable: in order and never lost, a loss costs a
    // resend after a timeout that doubles, as in real transports.
    private void Over(bool reliable, ref double lastReliable, Action action)
    {
        if (reliable)
        {
            var t = Now + Delay();
            var timeout = 2 * link.BaseMs + 50;
            while (random.NextDouble() < link.Loss)
            {
                t += timeout;
                timeout *= 2;
            }
            lastReliable = Math.Max(lastReliable, t);
            due.Enqueue(action, (lastReliable, order++));
            return;
        }
        if (random.NextDouble() < link.Loss)
            return;
        due.Enqueue(action, (Now + Delay(), order++));
        if (random.NextDouble() < link.Duplicate)
            due.Enqueue(action, (Now + Delay(), order++));
    }

    public void Send(ulong peer, byte[] data, int length, bool reliable, int channel)
    {
        var datagram = new byte[length + 2];
        datagram[0] = (byte)(reliable ? 1 : 0);
        datagram[1] = (byte)channel;
        Array.Copy(data, 0, datagram, 2, length);
        Over(reliable, ref lastReliableUp, () => udp.Send(datagram, datagram.Length, server));
    }

    public void Deliver(ulong peer, byte[] data, int length, int channel) => Game(data);

    private void Game(byte[] data)
    {
        var counter = BitConverter.ToUInt32(data, 8);
        (data[1] != 0 ? echoedReliable : echoed).Add(counter);
    }

    private void Received(byte[] datagram)
    {
        var channel = datagram[1];
        var payload = datagram[2..];
        if (payload[0] == Wire.Magic)
        {
            if (engine == null)
                foreign++;
            else
                engine.OnPacket(Server, payload, payload.Length, channel, Now);
            return;
        }
        engine?.OnGamePacket(Server, Now);
        Game(payload);
    }

    private void GameSend(uint counter, bool reliable)
    {
        var data = new byte[reliable ? 60 : 120];
        data[0] = Wire.GamePacketMagic;
        data[1] = (byte)(reliable ? 1 : 0);
        BitConverter.GetBytes(counter).CopyTo(data, 8);
        if (engine == null || !engine.TrySend(Server, data, data.Length, !reliable, 2, Now))
            Send(Server, data, data.Length, reliable, 2);
    }

    public void Run(double seconds)
    {
        uint frames = 0,
            events = 0;
        var end = seconds * 1000;
        // The game sends a packet first: the client plugin offers its link when it hears the server
        GameSend(frames++, false);
        while (Now < end + 1500)
        {
            var now = Now;
            while (now < end && frames < now / (1000.0 / 60))
                GameSend(frames++, false);
            while (now < end && events < now / 250)
                GameSend(events++, true);
            while (udp.Available > 0)
            {
                IPEndPoint sender = null;
                var datagram = udp.Receive(ref sender);
                var reliable = datagram[0] != 0;
                Over(reliable, ref lastReliableDown, () => Received(datagram));
            }
            while (due.TryPeek(out _, out var key) && key.Item1 <= Now)
                due.Dequeue()();
            engine?.Tick(Now);
            Thread.Sleep(1);
        }

        // The first half is the measuring: the loss estimate starts from a perfect link
        var from = frames / 2;
        var seen = new HashSet<uint>();
        int duplicates = 0,
            outOfOrder = 0;
        uint last = 0;
        foreach (var c in echoed.Where(c => c >= from))
        {
            if (!seen.Add(c))
            {
                duplicates++;
                continue;
            }
            if (c < last)
                outOfOrder++;
            last = Math.Max(last, c);
        }
        var delivered = (double)seen.Count / (frames - from);
        var reliableIntact = echoedReliable.SequenceEqual(
            Enumerable.Range(0, (int)events).Select(i => (uint)i)
        );
        var session = engine?.GetSession(Server);
        Console.WriteLine(
            $"client: confirmed {session?.Confirmed ?? false}, reliable numbered {session?.ReliableWrap ?? false}, "
                + $"round trip delivered {delivered:F3} dup {duplicates} ooo {outOfOrder}, reliable intact {reliableIntact} ({echoedReliable.Count}/{events}), "
                + $"stabilizer packets to a client without the plugin {foreign}"
        );
        if (session != null)
            Console.WriteLine(
                $"client stats: rebuilt {session.Stats.Recovered}, lost {session.Stats.Lost}, parity sent {session.Stats.ParitySent}, reliable raced {session.Stats.ReliableRaced}"
            );
    }
}
