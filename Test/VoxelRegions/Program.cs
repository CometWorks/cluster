// SE-2534: the voxel region codec. OctahedronMod has the original (worlds
// octahedron/octahedron-mod/Data/Scripts/OctahedronMod/VoxelRegionCodec.cs) and checks the same vector in
// octahedron/plugin/tests/builds, so a change to one copy that the other lacks fails one of the two.
using ClusterPlugin;

void Check(bool condition, string message)
{
    if (!condition)
        throw new Exception(message);
}

var content = new byte[VoxelRegionCodec.Voxels];
var material = new byte[VoxelRegionCodec.Voxels];
for (int i = 0; i < content.Length; i++)
{
    content[i] = (byte)(
        i < 1000 ? 0
        : i < 3000 ? i % 256
        : 255
    );
    material[i] = (byte)(i / 512);
}
Check(VoxelRegionCodec.Hash(content, material) == 0x840d78d03992726dUL, "hash vector");
byte[] packed = VoxelRegionCodec.Pack(content, material);
Check(packed.Length == 4066, "packed length " + packed.Length);
var c2 = new byte[content.Length];
var m2 = new byte[material.Length];
Check(
    VoxelRegionCodec.Unpack(packed, 0, packed.Length, c2, m2)
        && c2.SequenceEqual(content)
        && m2.SequenceEqual(material),
    "unpack round trip"
);
Check(!VoxelRegionCodec.Unpack(packed, 0, packed.Length - 2, c2, m2), "short runs refused");
long key = VoxelRegionCodec.Key(2047, 1, 1460);
Check(
    VoxelRegionCodec.X(key) == 2047
        && VoxelRegionCodec.Y(key) == 1
        && VoxelRegionCodec.Z(key) == 1460,
    "key round trip"
);
byte[] request = VoxelRegionCodec.RequestMessage(-5, new[] { key });
Check(
    VoxelRegionCodec.GetLong(request, 1) == -5
        && VoxelRegionCodec.GetShort(request, 9) == 1
        && VoxelRegionCodec.GetLong(request, 11) == key,
    "request layout"
);

// Worst case: no two neighbours alike still fits one Data message
var noise = new Random(1);
noise.NextBytes(content);
noise.NextBytes(material);
Check(
    VoxelRegionCodec.Pack(content, material).Length <= 2 * VoxelRegionCodec.SampleBytes,
    "worst case size"
);
Console.WriteLine("voxel region codec: PASS");
