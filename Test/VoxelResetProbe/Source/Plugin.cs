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
    private int frames;
    private string planetHash;
    private string rockHash;

    public void Init(object gameInstance) { }

    public void Dispose() { }

    public void Update()
    {
        if (++frames % 60 != 0 || MySession.Static?.Ready != true)
            return;
        Check("A", "EarthLike", true, ref planetHash);
        Check("rock", "ClusterAsteroid-7-60-", false, ref rockHash);
    }

    private static void Check(string cube, string prefix, bool center, ref string previous)
    {
        var storage = MySession.Static.VoxelMaps.TryGetVoxelMapByNameStart(prefix)?.Storage;
        if (storage == null)
            return;
        Vector3I min = center ? storage.Size / 2 : Vector3I.Zero;
        Vector3I max = min + 63;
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
