using System;
using System.IO;
using System.Runtime.InteropServices;

namespace ClusterPlugin;

/// <summary>
/// SE-3067: the data only a World Authority's disk holds: its voxel journal (<c>cluster/voxel</c>) and the canonical mod
/// Storage. A World Authority in another slot of the same host copies it from the slot that had the role, after it
/// registered and before it loads the journal and the world. The source is only read. The Registry moves the data slot
/// after the copy, so a copy that a crash cut short is made again from the start (Models/VoxelJournal/Promotion.tla).
/// </summary>
internal static class WorldAuthorityData
{
    /// <summary>Makes the data under <paramref name="target"/> that of <paramref name="source"/> (both are a
    /// CLUSTER_DATA_ROOT); returns the number of voxel journal files.</summary>
    internal static int Copy(string source, string target, string world)
    {
        if (!Directory.Exists(source))
            throw new DirectoryNotFoundException(
                "The World Authority data folder " + source + " does not exist"
            );
        string voxel = Path.Combine("cluster", "voxel");
        int files = Replace(
            Path.Combine(target, voxel),
            staging => CopyTree(Path.Combine(source, voxel), staging, link: true)
        );
        // As Quasar's ModStorageSeed: the saved world's files over those of the world the node starts from.
        string premade = Path.Combine("premade-world", "Storage");
        string saved = Path.Combine("Saves", world, "Storage");
        foreach (string folder in new[] { premade, saved })
            Replace(
                Path.Combine(target, folder),
                staging =>
                    CopyTree(Path.Combine(source, premade), staging)
                    + CopyTree(Path.Combine(source, saved), staging)
            );
        Replace(
            Path.Combine(target, "Storage"),
            staging => CopyTree(Path.Combine(source, "Storage"), staging)
        );
        return files;
    }

    private static int Replace(string target, Func<string, int> fill)
    {
        string staging = target + ".taking-over",
            previous = target + ".replaced";
        foreach (string leftover in new[] { staging, previous })
            if (Directory.Exists(leftover))
                Directory.Delete(leftover, true);
        int files = fill(staging);
        if (Directory.Exists(target))
            Directory.Move(target, previous);
        if (Directory.Exists(staging))
            Directory.Move(staging, target);
        if (Directory.Exists(previous))
            Directory.Delete(previous, true);
        return files;
    }

    /// <summary>Copies every file, over existing ones. With <paramref name="link"/> the journal entries and voxel bases,
    /// which are replaced as a whole and never written in place, become hard links: a large journal takes
    /// milliseconds instead of a copy of gigabytes during the pause.</summary>
    private static int CopyTree(string source, string destination, bool link = false)
    {
        if (!Directory.Exists(source))
            return 0;
        int files = 0;
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string extension = Path.GetExtension(file);
            if (link && extension == ".tmp")
                continue;
            string copy = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy));
            if (!(link && extension is ".vjr" or ".vx2") || !Link(file, copy))
                try
                {
                    File.Copy(file, copy, true);
                }
                catch (FileNotFoundException) when (link)
                {
                    // The closed World Authority's compaction still deletes entries and bases a newer base covers.
                    continue;
                }
            files++;
        }
        return files;
    }

    // False where links do not work (Windows, two file systems): the caller copies.
    private static bool Link(string file, string copy) =>
        Path.DirectorySeparatorChar == '/' && link(file, copy) == 0;

    [DllImport("libc", SetLastError = true)]
    private static extern int link(string oldpath, string newpath);
}
