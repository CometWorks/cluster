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
var range = full with { Flags = MyStorageDataTypeFlags.ContentAndMaterial };
var compressed = VoxelJournalCodec.Write(range, true, out int plainLength);
if (plainLength != legacy.Length || compressed.Length >= plainLength / 5)
    throw new Exception("Uniform ranges should shrink on disk");
var written = range.Index(compressed.Length, plainLength);
if (written.Content.Length + written.Material.Length != 0 || written.PayloadBytes != volume * 2)
    throw new Exception("The append index retained the payload or lost its size");
foreach (byte[] bytes in new[] { legacy, compressed })
{
    var index = VoxelJournalCodec.Read(bytes, indexOnly: true);
    if (
        index.StoredBytes != bytes.Length
        || index.SavedBytes + index.StoredBytes != plainLength
        || index.Content.Length + index.Material.Length != 0
        || index.PayloadBytes != volume * 2
        || index.Min != full.Min
        || index.Max != full.Max
        || index.OperationId != full.OperationId
        || index.Sequence != full.Sequence
    )
        throw new Exception("Mixed journal reload lost metadata or retained arrays");
    byte[] original = bytes.ToArray();
    VoxelJournalCodec.StampGeneration(bytes, 22);
    var replay = VoxelJournalCodec.Read(bytes);
    if (
        replay.AuthorityGeneration != 22
        || !replay.Content.SequenceEqual(range.Content)
        || !replay.Material.SequenceEqual(range.Material)
        || !bytes
            .AsSpan(28, bytes.Length - 36)
            .SequenceEqual(original.AsSpan(28, bytes.Length - 36))
    )
        throw new Exception("Generation change altered the stored payload");
    bytes[^10] ^= 1;
    try
    {
        VoxelJournalCodec.StampGeneration(bytes, 23);
        throw new Exception("Restamped a corrupt disk entry");
    }
    catch (InvalidDataException) { }
}
Console.WriteLine(
    $"PASS mixed journal plain={plainLength} compressed={compressed.Length} retainedPayload=0"
);

var first = full with { Flags = MyStorageDataTypeFlags.ContentAndMaterial };
var later = first with { Sequence = first.Sequence + 1 };
var partial = later with { Min = later.Min + new Vector3I(0, 0, 1) };
var reset = marker with { Sequence = later.Sequence + 1 };
if (
    !VoxelJournalCoverage.CoveredBy(first, later)
    || !VoxelJournalCoverage.CoveredBy(first, reset)
    || VoxelJournalCoverage.CoveredBy(first, partial)
    || VoxelJournalCoverage.CoveredBy(first, later with { StorageName = "EarthLike" })
    || VoxelJournalCoverage.CoveredBy(
        first,
        later with
        {
            Kind = VoxelJournalCodec.EntryKind.CutoutSphere,
        }
    )
    || VoxelJournalCoverage.CoveredBy(marker, later)
    || VoxelJournalCoverage.CoveredBy(first, first)
)
    throw new Exception("Only a later absolute write covering the entire range may supersede it");
var outside = partial with { Max = partial.Max + new Vector3I(1, 0, 0) };
if (!VoxelJournalCoverage.CoveredOffsets([first, outside, reset]).SequenceEqual([0]))
    throw new Exception("Coalescing must look past a partial overlap and keep the exposed edge");
Console.WriteLine("PASS coverage, reset, overlap and batch order");
ReplayTests.Check(marker);

if (
    !VoxelJournalCoverage.Overlaps(first, first.Max, first.Max + 1)
    || VoxelJournalCoverage.Overlaps(first, first.Max + 1, first.Max + 2)
    || VoxelJournalCoverage.Overlaps(first, first.Min - 2, first.Min - 1)
)
    throw new Exception("Only dirty ranges touching the incoming write need capture");
Console.WriteLine("PASS inclusive dirty capture overlap");

var covered = first with { Sequence = 7 };
foreach (long cover in new[] { 12L, 1L << 40 })
{
    var stub = VoxelJournalCodec.Read(
        VoxelJournalCodec.Write(VoxelJournalCoverage.Stub(covered, cover))
    );
    if (!VoxelJournalCoverage.IsSuperseded(stub) || VoxelJournalCoverage.CoverOf(stub) != cover)
        throw new Exception("A stub must carry the sequence of the write that covers it");
}
if (
    VoxelJournalCoverage.CoverOf(VoxelJournalCoverage.Stub(covered)) != 0
    || VoxelJournalCoverage.CoverOf(VoxelJournalCoverage.Stub(covered, 5)) != 0
    || VoxelJournalCoverage.CoverOf(covered) != 0
)
    throw new Exception("A stub without a later cover, or a real entry, must not hold the replica");
Console.WriteLine("PASS stub carries its covering sequence");

// node-1 cut x=0 of its unpublished range 0..3; node-2's write over 1..4 cut x=2 and holds pristine rock elsewhere.
byte[] localContent = [2, 9, 9, 9];
byte[] localMaterial = [1, 1, 1, 1];
var foreignCut = first with
{
    Min = new Vector3I(1, 0, 0),
    Max = new Vector3I(4, 0, 0),
    Content = [9, 1, 9, 9],
    Material = [3, 4, 3, 3],
};
int taken = VoxelJournalCoverage.KeepBothCuts(
    Vector3I.Zero,
    new Vector3I(3, 0, 0),
    localContent,
    localMaterial,
    foreignCut
);
if (
    taken != 1
    || !localContent.SequenceEqual(new byte[] { 2, 9, 1, 9 })
    || !localMaterial.SequenceEqual(new byte[] { 1, 1, 4, 1 })
)
    throw new Exception("The capture must keep the local cut and the foreign one");
if (
    VoxelJournalCoverage.KeepBothCuts(
        Vector3I.Zero,
        new Vector3I(3, 0, 0),
        localContent,
        localMaterial,
        marker with
        {
            Min = Vector3I.Zero,
        }
    ) != 0
)
    throw new Exception("A reset marker carries no content to merge");
var box = first with
{
    Min = new Vector3I(1, 1, 1),
    Max = new Vector3I(2, 2, 2),
    Content = [9, 9, 9, 9, 9, 9, 9, 0],
    Material = new byte[8],
};
byte[] cube = Enumerable.Repeat((byte)9, 27).ToArray();
VoxelJournalCoverage.KeepBothCuts(Vector3I.Zero, new Vector3I(2), cube, new byte[27], box);
if (cube[26] != 0 || cube.Count(value => value == 0) != 1)
    throw new Exception("The merge must index both boxes in x, y, z order");
Console.WriteLine("PASS dirty capture keeps the local and the foreign cut");

var directory = Directory.CreateTempSubdirectory();
try
{
    var file = Path.Combine(directory.FullName, "rocks.json");
    var manifest = EncounterManifest.Load(file);
    var rock = new EncounterRock(1, "TorusWithManyTunnels_256x128x256", -3.25, 4, 5, 120);
    var other = new EncounterRock(2, rock.Prefab, 5, 4, 5, 120);
    if (!manifest.Apply(rock, 0) || manifest.Apply(rock, 0) || !manifest.Apply(other, 0))
        throw new Exception("Repeated or concurrent spawn");
    rock = rock with { GridId = 42 };
    if (!manifest.Apply(rock, 0) || manifest.Apply(rock with { GridId = 43 }, 0))
        throw new Exception("Lost or replaced the facility association");
    manifest.Save(file, 0);
    manifest = EncounterManifest.Load(file);
    EncounterRock[] Active() =>
        System.Text.Json.JsonSerializer.Deserialize<EncounterRock[]>(manifest.Snapshot());
    var rows = Active();
    if (rows.Length != 2 || !rows.Contains(rock) || !rows.Contains(other))
        throw new Exception("Lost a prefab instance on restart");
    if (!manifest.Apply(rock with { Prefab = null }, 1))
        throw new Exception("Removal ignored");
    manifest.Save(file, 1);
    manifest = EncounterManifest.Load(file);
    if (
        manifest.Apply(rock, 2)
        || manifest.Apply(rock with { GridId = 0 }, 2)
        || Active().Single() != other
    )
        throw new Exception("Late spawn recreated removed rock");
    manifest.Save(file, 122);
    manifest = EncounterManifest.Load(file);
    if (manifest.Apply(rock with { GridId = 0 }, 122) || Active().Single() != other)
        throw new Exception("Expired request or permanent rock mishandled");
    Console.WriteLine(
        "PASS encounter retry, concurrent instances, retirement and authority restart"
    );
}
finally
{
    directory.Delete(true);
}
