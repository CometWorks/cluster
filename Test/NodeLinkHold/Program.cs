using System;
using System.IO;
using System.Linq;
using ClusterPlugin;
using ClusterProtocol;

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

Console.WriteLine(failed == 0 ? "node-link-hold: all passed" : $"node-link-hold: {failed} failed");
return failed == 0 ? 0 : 1;
