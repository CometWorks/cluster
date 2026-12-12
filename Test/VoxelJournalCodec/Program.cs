using System.IO.Hashing;
using ClusterPlugin;
using VRage.Voxels;
using VRageMath;

const int volume = 64 * 64 * 64;
var full = new VoxelJournalCodec.Entry(
    Guid.NewGuid(),
    3,
    5,
    "Moon-1353915701d19000",
    new Vector3I(64),
    new Vector3I(127),
    MyStorageDataTypeFlags.ContentAndMaterial | VoxelJournalCodec.Reset,
    new byte[volume],
    new byte[volume]
);
full.Material[^1] = 9;
byte[] legacy = VoxelJournalCodec.Write(full);
var decoded = VoxelJournalCodec.Read(legacy);
if (!decoded.IsReset || decoded.Material.Length != volume || decoded.Material[^1] != 9)
    throw new Exception("Lost the legacy reset payload");

var marker = full with { Content = [], Material = [] };
byte[] encoded = VoxelJournalCodec.Write(marker);
decoded = VoxelJournalCodec.Read(encoded);
if (
    !decoded.IsReset
    || decoded.Min != marker.Min
    || decoded.Max != marker.Max
    || decoded.Sequence != marker.Sequence
    || decoded.OperationId != marker.OperationId
    || decoded.Content.Length != 0
    || decoded.Material.Length != 0
)
    throw new Exception("Reset marker did not round-trip");
long total = 0;
for (int i = 1; i <= 10405; i++)
    total += VoxelJournalCodec
        .Write(marker with { OperationId = Guid.NewGuid(), Sequence = i })
        .Length;
if (encoded.Length >= 1024 || total >= 10_000_000)
    throw new Exception("Reset markers exceeded the journal budget");

// Remove the reset bit and repair the checksum. An empty normal write is invalid.
encoded[^13] &= 0x7f;
BitConverter.TryWriteBytes(encoded.AsSpan(^8), XxHash3.HashToUInt64(encoded.AsSpan(..^8)));
try
{
    VoxelJournalCodec.Read(encoded);
    throw new Exception("Accepted a range without its payload");
}
catch (InvalidDataException) { }
Console.WriteLine($"PASS legacy={legacy.Length} marker={encoded.Length} markers10405={total}");
