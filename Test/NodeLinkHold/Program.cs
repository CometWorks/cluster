using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ClusterPlugin;
using ClusterProtocol;
using LiteNetLib;

int failed = 0;
void Check(bool ok, string what)
{
    Console.WriteLine((ok ? "PASS " : "FAIL ") + what);
    if (!ok)
        failed++;
}
NodeLinkHoldChecks.Run(Check);

byte[] Receive(byte[] body) =>
    NodeLinkCodec
        .Read(
            NodeLinkCodec.Write(
                NodeLinkMessage.Global,
                0,
                payload: body,
                payloadLength: body.Length
            )
        )
        .Payload;

byte[] plain = "{}"u8.ToArray();
Check(Receive(GlobalWire.Pack(plain)).SequenceEqual(plain), "small JSON stays plain");
byte[] large = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
    Enumerable.Range(1, 22537).Select(i => new { Key = $"Assembler/Blueprint/{i}", Samples = 1 })
);
Check(Receive(large).SequenceEqual(large), "plain frames from older gateways still arrive intact");
byte[] packed = GlobalWire.Pack(large);
Check(
    packed.Length < large.Length / 5 && Receive(packed).SequenceEqual(large),
    "a large broadcast shrinks and arrives intact"
);
try
{
    Receive(packed[..^10]);
    Check(false, "truncated frame accepted");
}
catch (InvalidDataException)
{
    Check(true, "truncated frame rejected");
}

byte[] corrupt = packed[..9];
System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(corrupt.AsSpan(4), 64 * 1024 * 1024);
long before = GC.GetAllocatedBytesForCurrentThread();
try
{
    Receive(corrupt);
    Check(false, "corrupt length accepted");
}
catch (InvalidDataException)
{
    Check(
        GC.GetAllocatedBytesForCurrentThread() - before < 1024 * 1024,
        "corrupt frame cannot allocate the advertised 64 MiB"
    );
}

// SE-3103: a node link as LiteNetLib runs it. The sender only works in Until, so all that is sent before waits.
int number = 0;
byte[] Game(ulong client, byte message, uint id, byte parts = 1, int size = 40, byte parent = 5)
{
    byte[] body = new byte[size];
    body[0] = 0xCE;
    body[7] = parts;
    body[8] = message;
    int at = 10;
    if (message == 4)
        (body[at++], body[at++]) = (0x81, 0x01); // the type
    for (; id > 0x7F; id >>= 7)
        body[at++] = (byte)(id | 0x80);
    body[at++] = (byte)id;
    if (message == 4)
        body[at] = parent;
    BitConverter.TryWriteBytes(body.AsSpan(20), ++number);
    return NodeLinkCodec.Write(NodeLinkMessage.Relay, client, 2, body, body.Length);
}
var got = new List<byte[]>();
var gatewayEvents = new EventBasedNetListener();
var nodeEvents = new EventBasedNetListener();
gatewayEvents.ConnectionRequestEvent += request => request.Accept();
gatewayEvents.NetworkReceiveEvent += (_, reader, _, _) => got.Add(reader.GetRemainingBytes());
var gateway = new NetManager(gatewayEvents) { ChannelsCount = 4 };
var node = new NetManager(nodeEvents) { ChannelsCount = 4, UpdateTime = 1 };
gateway.Start(System.Net.IPAddress.Loopback, System.Net.IPAddress.IPv6Loopback, 0);
node.StartInManualMode(System.Net.IPAddress.Loopback, System.Net.IPAddress.IPv6Loopback, 0);
NetPeer link = node.Connect("127.0.0.1", gateway.LocalPort, "");
bool Until(Func<bool> done)
{
    for (int i = 0; i < 2000 && !done(); i++)
    {
        node.ManualUpdate(1);
        node.PollEvents();
        gateway.PollEvents();
        System.Threading.Thread.Sleep(1);
    }
    return done();
}
Check(Until(() => link.ConnectionState == ConnectionState.Connected), "the link is up");

const byte Event = 3,
    New = 4,
    Remove = 5;

uint[] components = [];

// Sends the frames, lets client 1 leave with these objects removed, and compares what the Gateway gets.
void Leaves(string what, uint[] removed, params (byte[] Frame, bool Stays)[] frames)
{
    got.Clear();
    NodeLinkQueue.Released(1, removed, components);
    foreach ((byte[] frame, _) in frames)
        link.Send(frame, 1, DeliveryMethod.ReliableOrdered);
    (int objects, int events) = NodeLinkQueue.DropNewObjects(link, 1, 1);
    byte[] ack = NodeLinkCodec.Write(NodeLinkMessage.DetachAck, 1);
    link.Send(ack, 1, DeliveryMethod.ReliableOrdered);
    string[] rest = frames
        .Where(x => x.Stays)
        .Select(x => x.Frame)
        .Append(ack)
        .Select(Convert.ToHexString)
        .ToArray();
    Check(
        Until(() => got.Sum(x => NodeLinkCodec.Split(x).Count) >= rest.Length)
            && got.SelectMany(NodeLinkCodec.Split).Select(Convert.ToHexString).SequenceEqual(rest)
            && objects + events
                == frames.Count(x => !x.Stays && !NodeLinkCodec.TryReadRemoval(x.Frame, 1, out _)),
        $"{what}: {objects} new objects and {events} events taken back, {got.Count} of {rest.Length} arrive in order"
    );
}

const uint Gone = 70_000,
    Stays = 300,
    Big = uint.MaxValue;
Leaves(
    "a removed object goes with its events, and nothing else",
    [Gone, Big, 9],
    (Game(1, Event, Gone), true), // before its creation: about an earlier copy
    (Game(1, New, Gone), false),
    (Game(1, Event, Gone), false),
    (Game(1, Event, Stays), true),
    (Game(1, Event, 0), true), // static
    (Game(1, 7, Gone), true), // state
    (Game(1, 11, Gone), true), // grid stream
    (Game(1, Remove, Gone), true),
    (Game(1, New, Big), false),
    (Game(1, Event, Big), false),
    (Game(2, New, Gone), true), // another client
    (Game(2, Event, Gone), true),
    (Game(1, New, 9, parts: 2), true),
    (Game(1, New, 9, size: 3000), true), // LiteNetLib cuts it up
    (Game(1, Event, 9), true), // its creation stays
    (Game(1, Event, Gone, parts: 2), true)
);
Leaves(
    "an object the client keeps loses nothing, though its creation waits",
    [Gone],
    (Game(1, Remove, Stays), true),
    (Game(1, New, Stays), true),
    (Game(1, Event, Stays), true)
);
Leaves(
    "a piece cut loose stays announced for the split of the grid it was in (SE-3129)",
    [Gone, Big],
    (Game(1, New, Gone, parent: 0), true),
    (Game(1, Event, Stays), true), // the split
    (Game(1, New, Big), false), // a part of the piece
    (Game(1, Event, Gone), true),
    (Game(1, Remove, Gone), true)
);
Leaves(
    "created, removed and created again, and then removed",
    [Gone],
    (Game(1, New, Gone), false),
    (Game(1, Event, Gone), false),
    (Game(1, Remove, Gone), true),
    (Game(1, New, Gone), false),
    (Game(1, Event, Gone), false),
    (Game(1, Remove, Gone), true)
);
components = [Gone, Big, 9];
Leaves(
    "the removal right before a component goes with it (SE-3142)",
    [Gone, Big, 9, 10],
    (Game(1, Remove, Gone), true), // the object's own
    (Game(1, Remove, Gone), false),
    (Game(2, Remove, Gone), true), // another client's message in between
    (Game(1, New, Gone), false),
    (Game(1, Remove, Big), false),
    (Game(1, New, Big), false),
    (Game(1, Remove, Stays), true),
    (Game(1, New, Stays), true), // the client keeps it
    (Game(1, Remove, Big), true),
    (Game(1, New, 9), false), // another object
    (Game(1, Remove, 9), true),
    (Game(1, New, 9, size: 3000), true), // cut up, so it stays, and its removal with it
    (Game(1, Remove, 10), true), // a block: the next node sends no removal before it
    (Game(1, New, 10), false)
);
Leaves(
    "the components of a large base go with their removals (SE-3142)",
    components = Enumerable.Range(1, 3_270).Select(i => (uint)i).ToArray(),
    components
        .SelectMany(id => new[] { (Game(1, Remove, id), false), (Game(1, New, id), false) })
        .ToArray()
);
components = [];
Leaves(
    "created, removed and created again, and kept",
    [],
    (Game(1, New, Stays), true),
    (Game(1, Event, Stays), true),
    (Game(1, Remove, Stays), true),
    (Game(1, New, Stays), true),
    (Game(1, Event, Stays), true)
);
byte[] unreadable = Game(1, New, Gone);
unreadable.AsSpan(20).Fill(0xFF);
byte[] unreadableEvent = Game(1, Event, Gone);
unreadableEvent.AsSpan(20).Fill(0xFF);
Leaves(
    "what can't be read stays",
    [Gone, 0, Big],
    (unreadable, true),
    (Game(1, New, Gone), false),
    (unreadableEvent, true),
    (Game(1, Event, Gone)[..20], true)
);
Leaves("no release, nothing taken back", null, (Game(1, New, Gone), true));
Leaves(
    "a large area",
    Enumerable.Range(1, 6000).Select(i => (uint)i).ToArray(),
    Enumerable
        .Range(1, 6000)
        .Select(i =>
            i % 10 == 0 ? (Game(1, Remove, (uint)i), true) : (Game(1, New, (uint)i), false)
        )
        .ToArray()
);
const int Parts = 19_646; // of a base with 100,000 blocks
Leaves(
    "a large base split in two: the two grids and the split arrive, the parts don't (SE-3129)",
    Enumerable.Range(1, Parts).Select(i => (uint)i).ToArray(),
    Enumerable
        .Range(1, Parts)
        .Select(i =>
            (Game(1, New, (uint)i, parent: (byte)(i is 1 or 10_000 ? 0 : 1)), i is 1 or 10_000)
        )
        .Append((Game(1, Event, Gone), true)) // the split of a grid the client keeps
        .Append((Game(1, Remove, 1), true))
        .Append((Game(1, Remove, 10_000), true))
        .ToArray()
);

// The game's stream message: the header is written bit by bit, as MyClient.WritePacketHeader does.
byte[] Stream(uint group, bool statistics, byte part = 0, byte parts = 1, bool streaming = true)
{
    var bits = new List<bool>();
    void Write(ulong value, int count)
    {
        for (int i = 0; i < count; i++)
            bits.Add((value >> i & 1) != 0);
    }
    Write(streaming ? 1u : 0, 1);
    Write(77, 8);
    Write(statistics ? 1u : 0, 1);
    for (int left = (statistics ? 208 : 0) + 3 * 64 + 3 * 32; left > 0; left -= 8)
        Write(0xA5, 8);
    Write(51385, 16);
    for (; group > 0x7F; group >>= 7)
        Write(group & 0x7F | 0x80, 8);
    Write(group, 8);
    byte[] body = new byte[1200];
    (body[0], body[6], body[7], body[8]) = (0xCE, part, parts, 7);
    for (int i = 0; i < bits.Count && part == 0; i++)
        if (bits[i])
            body[10 + i / 8] |= (byte)(1 << i % 8);
    BitConverter.TryWriteBytes(body.AsSpan(1000), ++number);
    return NodeLinkCodec.Write(NodeLinkMessage.Relay, 1, 2, body, body.Length);
}

// SE-3131: the node may send what it has credit for, the rest waits in NodeLinkState until the Detach.
{
    const uint GoneGroup = 70_000,
        StaysGroup = 70_001;
    var state = new NodeLinkState<object>();
    var peer = new object();
    byte[] ack = NodeLinkCodec.Write(NodeLinkMessage.DetachAck, 1);
    void LeavesWaiting(string what, params (byte[] Frame, bool Stays, bool State)[] frames)
    {
        got.Clear();
        state.TryConnect(peer);
        state.Attach(1, peer);
        state.GrantCredit(1, frames[0].Frame.Length + NodeLinkCodec.MessageCredit, peer);
        NodeLinkQueue.Released(1, [1, Gone, GoneGroup]);
        int queued = 0;
        foreach ((byte[] frame, _, bool isState) in frames)
        {
            var delivery = isState ? DeliveryMethod.Unreliable : DeliveryMethod.ReliableOrdered;
            if (state.SendOrQueue(1, new PendingRelay(frame, 1, delivery), out PendingRelay now))
                if (now.Data != null)
                    link.Send(now.Data, now.Channel, now.Delivery);
                else
                    queued++;
        }
        state.Detach(1, peer, out PendingRelay[] waiting);
        NodeLinkQueue.Flush(link, 1, 1, waiting);
        link.Send(ack, 1, DeliveryMethod.ReliableOrdered);
        Until(() => got.Any(frame => frame.SequenceEqual(ack)));
        string[] rest = frames
            .Where(x => x.Stays)
            .Select(x => x.Frame)
            .Append(ack)
            .Select(Convert.ToHexString)
            .ToArray();
        Check(
            queued == frames.Length - 1
                && waiting.Length == queued
                && got.Select(Convert.ToHexString).SequenceEqual(rest),
            $"{what}: {queued} waited, {got.Count} of {rest.Length} arrive in order"
        );
    }
    LeavesWaiting(
        "the rest goes out at the Detach (SE-3131)",
        (Game(1, New, 1), false, false),
        (Game(1, Event, Stays), true, false),
        (Game(1, New, Gone), false, false),
        (Game(1, Event, 1), false, false),
        (Game(1, 7, Stays), false, true),
        (Game(1, 11, Gone), true, false),
        (Stream(GoneGroup, true), false, false),
        (Stream(GoneGroup, false), false, false),
        (Stream(StaysGroup, true), true, false),
        (Stream(StaysGroup, false), true, false),
        (Stream(GoneGroup, false, streaming: false), true, false),
        (Game(1, Remove, Gone), true, false),
        (Game(1, Remove, 1), true, false)
    );
    LeavesWaiting(
        "a stream in parts",
        (Stream(GoneGroup, false, 0, 3), true, false),
        (Stream(0, false, 1, 3), true, false), // its first part has gone out
        (Stream(0, false, 2, 3), true, false),
        (Stream(GoneGroup, false, 0, 2), false, false),
        (Stream(0, false, 1, 2), false, false),
        (Stream(StaysGroup, false, 0, 2), true, false),
        (Stream(0, false, 1, 2), true, false),
        (Game(1, Remove, Gone), true, false)
    );
    state.Attach(1, peer);
    state.SendOrQueue(
        1,
        new PendingRelay(Game(1, Remove, 1), 1, DeliveryMethod.ReliableOrdered),
        out _
    );
    state.Hold(peer);
    state.Detach(1, peer, out PendingRelay[] held);
    Check(held.Length == 0, "nothing goes to a client that was held after a link loss");
}

// SE-3131: past 4 MiB only states are refused. Before, a "new object" or a removal got lost without a word.
{
    var state = new NodeLinkState<object>();
    var peer = new object();
    const int Megabyte = 1024 * 1024;
    var big = new PendingRelay(new byte[Megabyte], 1, DeliveryMethod.ReliableOrdered);
    var small = new PendingRelay(new byte[10], 1, DeliveryMethod.ReliableOrdered);
    var states = new PendingRelay(new byte[10], 1, DeliveryMethod.Unreliable);
    state.TryConnect(peer);
    state.Attach(1, peer);
    state.GrantCredit(1, 100, peer);
    Check(
        state.SendOrQueue(1, big, out _)
            && state.SendOrQueue(1, small, out PendingRelay passed)
            && passed.Data == null
            && state
                .GrantCredit(1, Megabyte + 10 + 2 * NodeLinkCodec.MessageCredit, peer)
                .Select(x => x.Data)
                .SequenceEqual([big.Data, small.Data]),
        "a small message with credit doesn't pass a large one that waits"
    );
    for (int i = 0; i < 4; i++)
        state.SendOrQueue(1, big, out _);
    Check(
        !state.SendOrQueue(1, states, out _)
            && state.SendOrQueue(1, small, out _)
            && state.Use(1) == (1, 4 * Megabyte + 10, false),
        "at 4 MiB a state is refused, a removal waits"
    );
    for (int i = 0; i < 27; i++)
        state.SendOrQueue(1, big, out _);
    Check(state.Use(1) == (28, 31 * Megabyte + 10, false), "up to 32 MiB");
    Check(
        !state.SendOrQueue(1, big, out _)
            && state.Use(1).Lost
            && !state.SendOrQueue(1, small, out _)
            && state.GrantCredit(1, Megabyte, peer).Length == 0
            && state.TotalUse() == (28, 31 * Megabyte + 10, 1),
        "then the client is lost: nothing more goes out, it has to reconnect"
    );
    state.Detach(1, peer, out PendingRelay[] left);
    state.Attach(1, peer);
    state.GrantCredit(1, 2000, peer);
    Check(
        left.Length == 0
            && !state.Use(1).Lost
            && state.SendOrQueue(1, small, out PendingRelay again)
            && again.Data != null,
        "a new attach starts anew"
    );
}
NodeLinkQueue.Released(1, [Gone]);
Check(NodeLinkQueue.DropNewObjects(link, 3, 1) == default, "a channel that was never used");

// SE-3133: what waits together leaves together, on the ordered channels of a node link only.
{
    NodeLinkPacking.Install(new HarmonyLib.Harmony("node-link-hold"));
    // LiteNetLib alone gets some 4,000 a second through here, with the 15 ms of the Gateway's side.
    byte[][] few = Enumerable
        .Range(0, 2_000)
        .Select(i => Game(1, New, (uint)i + 1, size: i % 500 == 499 ? 3000 : 40 + i % 30))
        .ToArray();
    // Returns how many messages arrived for how many packets.
    int Sends(string what, byte[][] many, DeliveryMethod method, bool ordered = true)
    {
        got.Clear();
        foreach (byte[] frame in many)
            link.Send(frame, 1, method);
        List<byte[]> packets = [];
        Until(() => (packets = got.SelectMany(NodeLinkCodec.Split).ToList()).Count >= many.Length);
        IEnumerable<string> arrived = packets.Select(Convert.ToHexString),
            sent = many.Select(Convert.ToHexString);
        Check(
            ordered
                ? arrived.SequenceEqual(sent)
                : arrived.OrderBy(x => x).SequenceEqual(sent.OrderBy(x => x)),
            $"{what}: {packets.Count} packets in {got.Count} messages"
        );
        return got.Count;
    }
    Check(
        Sends("another link", few, DeliveryMethod.ReliableOrdered) == few.Length,
        "nothing is packed for a peer that isn't a Gateway"
    );
    NodeLinkPacking.Enable(link);
    byte[][] many = Enumerable.Repeat(few, 10).SelectMany(x => x).ToArray();
    Check(
        Sends("a node link", many, DeliveryMethod.ReliableOrdered) < many.Length / 10,
        "a tenth of the messages at most"
    );
    Check(
        Sends("without an order", few, DeliveryMethod.ReliableUnordered, false) == few.Length,
        "the other channel stays as it is"
    );
    got.Clear();
    link.Send(few[0], 1, DeliveryMethod.ReliableOrdered);
    Until(() => got.Count == 1);
    Check(got[0].SequenceEqual(few[0]), "a message that leaves alone stays as it is");
    // Taken back while it waits: SE-3103's removal works on the queue before anything is packed.
    Leaves(
        "a client leaves a packing link",
        [1, Gone],
        (Game(1, New, 1), false),
        (Game(1, New, Stays), true),
        (Game(1, New, Gone), false),
        (Game(1, Event, Gone), false),
        (Game(1, Remove, Gone), true)
    );
    foreach (string bad in new[] { "09", "0901", "090000", "09050001", "0903000102" })
        try
        {
            NodeLinkCodec.Split(Convert.FromHexString(bad));
            Check(false, bad + " is accepted");
        }
        catch (InvalidOperationException)
        {
            Check(true, bad + " is refused");
        }
}
node.Stop();
gateway.Stop();

Console.WriteLine(failed == 0 ? "node-link-hold: all passed" : $"node-link-hold: {failed} failed");
return failed == 0 ? 0 : 1;
