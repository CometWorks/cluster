using System.Security.Cryptography;
using ClusterPlugin;

var root = Directory.CreateTempSubdirectory();
try
{
    byte[] bytes = [1, 2, 3];
    string hash = Convert.ToHexString(SHA256.HashData(bytes));
    string path = VoxelBaseCache.FileName(root.FullName, "moon", 12, hash);
    if (
        VoxelBaseCache.Read(path, 3, hash) != null
        || VoxelBaseCache.FileName(root.FullName, "moon", 12, "../file") != null
    )
        throw new Exception("Invalid cache hit");
    Parallel.For(0, 8, _ => VoxelBaseCache.Store(path, bytes));
    if (
        !VoxelBaseCache.Read(path, 3, hash).SequenceEqual(bytes)
        || VoxelBaseCache.Read(path, 2, hash) != null
        || path == VoxelBaseCache.FileName(root.FullName, "moon", 13, hash)
        || path == VoxelBaseCache.FileName(root.FullName, "earth", 12, hash)
    )
        throw new Exception("Invalid cached base");
    File.WriteAllBytes(path, [3, 2, 1]);
    if (VoxelBaseCache.Read(path, 3, hash) != null)
        throw new Exception("Corrupt cache hit");
    VoxelBaseCache.Store(path, bytes);
    if (!VoxelBaseCache.Read(path, 3, hash).SequenceEqual(bytes))
        throw new Exception("Failed recovery");
    Console.WriteLine(
        "PASS cold, concurrent fill, warm, version, storage, length, corruption and recovery"
    );
}
finally
{
    root.Delete(true);
}
