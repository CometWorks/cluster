using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace ClusterPlugin;

/// <summary>Verified base files shared by replacement nodes on one host. The catalog owns the checksum.</summary>
internal static class VoxelBaseCache
{
    internal static string FileName(string root, string map, long version, string checksum)
    {
        if (
            string.IsNullOrEmpty(root)
            || !Path.IsPathFullyQualified(root)
            || checksum?.Length != 64
            || !Array.TrueForAll(checksum.ToCharArray(), Uri.IsHexDigit)
        )
            return null;
        return Path.Combine(root, map, $"{version}-{checksum.ToUpperInvariant()}.vx2");
    }

    internal static byte[] Read(string path, long size, string checksum)
    {
        if (path == null)
            return null;
        try
        {
            if (new FileInfo(path).Length != size)
                return null;
            byte[] data = File.ReadAllBytes(path);
            if (
                data.LongLength == size
                && Convert
                    .ToHexString(SHA256.HashData(data))
                    .Equals(checksum, StringComparison.OrdinalIgnoreCase)
            )
                return data;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return null;
    }

    internal static void Store(string path, byte[] verified)
    {
        if (path == null)
            return;
        string temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(temporary, verified);
            File.Move(temporary, path, overwrite: true);
            Prune(Path.GetDirectoryName(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            { }
        }
    }

    /// <summary>
    /// Keeps the <paramref name="keep"/> newest base versions of one storage, as the World Authority does with its
    /// own bases. Every compaction makes new versions, and nothing else removes old ones from the host.
    /// </summary>
    internal static void Prune(string directory, int keep = 2)
    {
        try
        {
            var files = new List<(long Version, string Path)>();
            foreach (string file in Directory.EnumerateFiles(directory, "*.vx2"))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                int dash = name.IndexOf('-');
                if (dash > 0 && long.TryParse(name.AsSpan(0, dash), out long version))
                    files.Add((version, file));
            }
            var newest = new HashSet<long>(
                files.Select(file => file.Version).Distinct().OrderDescending().Take(keep)
            );
            foreach (var (version, file) in files)
                if (!newest.Contains(version))
                    File.Delete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
