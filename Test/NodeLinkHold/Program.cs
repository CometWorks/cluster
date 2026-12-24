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
byte[] Game(ulong client, byte message, uint id, byte parts = 1, int size = 40)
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
    body[at] = (byte)id;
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

// Sends the frames, lets client 1 leave with these objects removed, and compares what the Gateway gets.
void Leaves(string what, uint[] removed, params (byte[] Frame, bool Stays)[] frames)
{
    got.Clear();
    NodeLinkQueue.Released(1, removed);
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
        Until(() => got.Count >= rest.Length)
            && got.Select(Convert.ToHexString).SequenceEqual(rest)
            && objects + events == frames.Count(x => !x.Stays),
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
    "created, removed and created again, and then removed",
    [Gone],
    (Game(1, New, Gone), false),
    (Game(1, Event, Gone), false),
    (Game(1, Remove, Gone), true),
    (Game(1, New, Gone), false),
    (Game(1, Event, Gone), false),
    (Game(1, Remove, Gone), true)
);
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
NodeLinkQueue.Released(1, [Gone]);
Check(NodeLinkQueue.DropNewObjects(link, 3, 1) == default, "a channel that was never used");
node.Stop();
gateway.Stop();

Console.WriteLine(failed == 0 ? "node-link-hold: all passed" : $"node-link-hold: {failed} failed");
return failed == 0 ? 0 : 1;
