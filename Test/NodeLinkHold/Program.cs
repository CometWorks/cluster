using System;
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

// SE-3103: a node link as LiteNetLib runs it. The sender's thread starts only after the drop, so all of it waits.
static byte[] Game(ulong client, byte message, int number, byte parts = 1, int size = 40)
{
    byte[] body = new byte[size];
    body[0] = 0xCE;
    body[7] = parts;
    body[8] = message;
    BitConverter.TryWriteBytes(body.AsSpan(10), number);
    return NodeLinkCodec.Write(NodeLinkMessage.Relay, client, 2, body, body.Length);
}
var got = new System.Collections.Generic.List<byte[]>();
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
var rest = new System.Collections.Generic.List<byte[]>();
for (int i = 0; i < 6000; i++)
{
    // New objects of client 1; between them removals, events, another client and new objects in several parts.
    byte[] frame = (i % 10) switch
    {
        3 => Game(1, 5, i),
        5 => Game(1, 3, i),
        7 => Game(2, 4, i),
        9 when i % 100 == 9 => Game(1, 4, i, parts: 2),
        9 when i % 100 == 19 => Game(1, 4, i, size: 3000),
        _ => Game(1, 4, i),
    };
    link.Send(frame, 1, DeliveryMethod.ReliableOrdered);
    // LiteNetLib cuts the large one up; such a message stays.
    if (!NodeLinkCodec.IsNewObject(frame, 1) || frame.Length > 1000)
        rest.Add(frame);
}
int all = link.GetPacketsCountInReliableQueue(1, true);
int dropped = NodeLinkQueue.DropNewObjects(link, 1, 1);
Check(
    dropped == 6000 - rest.Count && link.GetPacketsCountInReliableQueue(1, true) == all - dropped,
    $"the waiting new objects of the client are taken back: {dropped} of {all}"
);
Check(NodeLinkQueue.DropNewObjects(link, 3, 1) == 0, "a channel that was never used");
byte[] ack = NodeLinkCodec.Write(NodeLinkMessage.DetachAck, 1);
link.Send(ack, 1, DeliveryMethod.ReliableOrdered);
rest.Add(ack);
Check(
    Until(() => got.Count >= rest.Count)
        && got.Select(Convert.ToHexString).SequenceEqual(rest.Select(Convert.ToHexString)),
    $"the rest arrives complete and in order, the answer last: {got.Count} of {rest.Count}"
);
node.Stop();
gateway.Stop();

Console.WriteLine(failed == 0 ? "node-link-hold: all passed" : $"node-link-hold: {failed} failed");
return failed == 0 ? 0 : 1;
