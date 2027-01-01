using System;
using System.IO;
using System.Security.Cryptography;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using VRage.Plugins;
using VRage.Voxels;
using VRageMath;

namespace VoxelViewProbe;

/// <summary>
/// SE-3339 bench: the client's own voxels, hashed like the nodes' GET /voxel-range-hash. A file voxel-read in the
/// client's TMPDIR asks for one cube ("x y z size storage") and is deleted; the hash goes to voxel-read.out. The log
/// tells when the player's position is lost and back: it reads 0,0,0 while the client controls no entity.
/// </summary>
public class Plugin : IPlugin
{
    private bool placed;

    public void Init(object gameInstance) { }

    public void Update()
    {
        if (MySession.Static?.LocalHumanPlayer is { } player)
        {
            bool now = player.GetPosition() != Vector3D.Zero;
            if (now != placed)
                Console.WriteLine(
                    $"[VoxelViewProbe] {DateTime.UtcNow:O} position {(now ? "back" : "lost")}"
                );
            placed = now;
        }
        string path = Path.Combine(Path.GetTempPath(), "voxel-read");
        if (!File.Exists(path))
            return;
        string[] words = File.ReadAllText(path).Split(' ', 5);
        File.Delete(path);
        string answer;
        try
        {
            answer = Hash(
                words[4],
                new Vector3I(int.Parse(words[0]), int.Parse(words[1]), int.Parse(words[2])),
                int.Parse(words[3])
            );
        }
        catch (Exception exception)
        {
            answer = "error " + exception.Message;
        }
        File.WriteAllText(path + ".new", answer);
        File.Move(path + ".new", path + ".out", true);
    }

    public void Dispose() { }

    private static string Hash(string storage, Vector3I min, int size)
    {
        MyVoxelBase voxel =
            MySession.Static?.VoxelMaps.TryGetVoxelMapByName(storage)
            ?? throw new ArgumentException("not on the client: " + storage);
        Vector3I max = min + size - 1;
        MyStorageData data = new(MyStorageDataTypeFlags.ContentAndMaterial);
        data.Resize(min, max);
        voxel.Storage.ReadRange(data, MyStorageDataTypeFlags.ContentAndMaterial, 0, min, max);
        int count = data.Size3D.Size;
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(data[MyStorageDataTypeEnum.Content], 0, count);
        hash.AppendData(data[MyStorageDataTypeEnum.Material], 0, count);
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
