using System;
using System.Security.Cryptography;
using Sandbox.Game.World;
using VRage.Plugins;
using VRage.Voxels;
using VRageMath;

namespace VoxelResetProbe;

// Read the planet and asteroid cubes just like /voxel-range-hash. The Remote
// API cannot read voxels and the bench needs to check an already joined client.
public sealed class Plugin : IPlugin
{
    private readonly string[] sample = Environment
        .GetEnvironmentVariable("CLUSTER_EVICTION_SAMPLE")
        ?.Split(',');
    private int frames;
    private string planetHash;
    private string rockHash;
    private string lowHash;
    private string highHash;
    private string heldHash;

    public void Init(object gameInstance) { }

    public void Dispose() { }

    public void Update()
    {
        if (++frames % 60 != 0 || MySession.Static?.Ready != true)
            return;
        if (sample != null)
        {
            // Each position in the range test needs a fresh sample, even if it matches the last.
            var corner = new Vector3I(
                int.Parse(sample[1]),
                int.Parse(sample[2]),
                int.Parse(sample[3])
            );
            string hash = null;
            Check("range", sample[0], corner, ref hash, int.Parse(sample[4]));
            return;
        }
        Check("A", "EarthLike", null, ref planetHash);
        Check("rock", "ClusterAsteroid-7-60-", Vector3I.Zero, ref rockHash);
        const string prefix = "ClusterAsteroid-23-100-";
        Check("low", prefix, Vector3I.Zero, ref lowHash);
        Check("high", prefix, new Vector3I(64), ref highHash);
        Check("held", prefix, new Vector3I(64, 0, 0), ref heldHash);
    }

    private static void Check(
        string cube,
        string prefix,
        Vector3I? corner,
        ref string previous,
        int size = 64
    )
    {
        var maps = MySession.Static.VoxelMaps;
        var storage = (
            cube == "range"
                ? maps.TryGetVoxelMapByName(prefix)
                : maps.TryGetVoxelMapByNameStart(prefix)
        )?.Storage;
        if (storage == null)
            return;
        Vector3I min = corner ?? storage.Size / 2;
        Vector3I max = min + size - 1;
        const MyStorageDataTypeFlags channels = MyStorageDataTypeFlags.ContentAndMaterial;
        MyStorageData data = new(channels);
        data.Resize(min, max);
        storage.ReadRange(data, channels, 0, min, max);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(data[MyStorageDataTypeEnum.Content], 0, data.Size3D.Size);
        hash.AppendData(data[MyStorageDataTypeEnum.Material], 0, data.Size3D.Size);
        string current = Convert.ToHexString(hash.GetHashAndReset());
        if (previous != current)
            Console.WriteLine($"voxel_reset_probe {cube} hash={current}");
        previous = current;
    }
}
