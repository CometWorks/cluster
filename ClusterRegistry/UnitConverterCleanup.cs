using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClusterRegistry;

/// <summary>SE-2944: when the converter applied, and when its cleanup deleted the archived partition save files.</summary>
internal sealed record UnitConversionRecord(
    DateTimeOffset Applied,
    DateTimeOffset? Cleaned = null,
    long CleanedFiles = 0,
    long CleanedBytes = 0
);

/// <summary>
/// SE-2944: the cleanup of a converted world's partition save files.
///
/// <c>--convert-units cleanup REGISTRY_DIR LIST_JSON [--min-hours H] [--delete]</c> lists every file the archived save
/// rows still name: after the conversion no partition is left, so the archive is the whole pre-conversion world, and
/// nothing deletes those files any more (archive retention is gone with the partitions, SE-2946). With
/// <c>--delete</c> removes only local node saves under this deployment and records the cleanup. Other hosts'
/// files are in the list for the caller to delete there. Only files named like a partition save
/// (<c>P-…/g…-s….mps</c>) are deleted.
///
/// The rollback window: apply records when it ran, and the cleanup refuses (exit 0, "not yet") until the converted
/// cluster has run and stopped cleanly since, and <c>H</c> hours (24 by default) have passed. A deploy that converts
/// and rolls back in the same run therefore still has every file; a later rollback restores the Quasar backup the
/// deploy hook took before the conversion, which holds them too.
/// </summary>
internal sealed partial class GatewayRegistry
{
    private static readonly Regex PartitionSaveName = new(
        @"[/\\]P-[0-9A-Fa-f]+[/\\]g[0-9]+-s[0-9]+\.mps\z",
        RegexOptions.CultureInvariant
    );

    private static (string Root, Regex Layout) CleanupLayout(string registry)
    {
        var directory = new DirectoryInfo(registry);
        if (directory is { Name: "registry", Parent: { Name: "gateway", Parent: { } runtime } })
            return (
                runtime.FullName,
                new Regex(
                    @"\Anodes/[A-Za-z0-9_-]+/data/cluster/saves/P-[0-9A-Fa-f]+/g[0-9]+-s[0-9]+\.mps\z"
                )
            );
        if (directory is { Name: "gateway-registry", Parent: { } cli })
            return (
                cli.FullName,
                new Regex(
                    @"\A(node|wa)-[0-9]+-data/cluster/saves/P-[0-9A-Fa-f]+/g[0-9]+-s[0-9]+\.mps\z"
                )
            );
        throw new InvalidOperationException("Unknown cleanup layout for " + registry);
    }

    // A restore can retain absolute locations from another deployment. Never probe those paths.
    private static bool ExistingUnlinkedPath(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Refusing cleanup through a link: " + path);
            return true;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static List<FileInfo> LocalPartitionFiles(
        string root,
        Regex layout,
        IEnumerable<string> files
    )
    {
        var local = new List<FileInfo>();
        string prefix = root + Path.DirectorySeparatorChar;
        foreach (string file in files)
        {
            if (!file.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            string relative = file[prefix.Length..].Replace(Path.DirectorySeparatorChar, '/');
            if (!layout.IsMatch(relative))
                continue;
            string path = root;
            foreach (string part in relative.Split('/'))
            {
                path = Path.Combine(path, part);
                if (!ExistingUnlinkedPath(path))
                    break;
                if (path == file)
                    local.Add(new FileInfo(file));
            }
        }
        return local;
    }

    private static int ConvertCleanup(string registry, string listPath, string[] options)
    {
        double minHours = 24;
        bool delete = false;
        for (int i = 0; i < options.Length; i++)
            if (options[i] == "--delete")
                delete = true;
            else if (options[i] == "--min-hours" && i + 1 < options.Length)
                minHours = double.Parse(
                    options[++i],
                    System.Globalization.CultureInfo.InvariantCulture
                );
            else
                throw new InvalidOperationException("Unknown cleanup option " + options[i]);

        using var store = new RegistryStore(registry, typeof(RegistryState));
        if (!store.HasState())
            throw new InvalidOperationException("No registry in " + registry);
        RegistryState state = store.Load<RegistryState>();
        store.Attach(state);
        DateTimeOffset now = DateTimeOffset.UtcNow;

        string? cleanupRoot = null;
        int Answer(string reason, IReadOnlyCollection<string> files)
        {
            File.WriteAllText(
                listPath,
                JsonSerializer.Serialize(
                    new
                    {
                        eligible = files.Count != 0 || reason == "",
                        reason,
                        conversion = state.UnitConversion,
                        cleanupRoot,
                        files,
                    },
                    new JsonSerializerOptions { WriteIndented = true }
                )
            );
            Console.WriteLine("cleanup: " + (reason == "" ? $"{files.Count} files" : reason));
            return 0;
        }

        if (state.UnitFormat < 2)
            return Answer("not converted: nothing to clean", []);
        if (state.UnitConversion == null)
        {
            // Converted by a build before this record: the cleanup counts from now, so it still waits a later run.
            state.UnitConversion = new UnitConversionRecord(now);
            store.Write(state);
            store.Checkpoint();
            return Answer(
                "conversion time unknown, recorded now: the cleanup waits for a later run",
                []
            );
        }
        UnitConversionRecord conversion = state.UnitConversion;
        if (conversion.Cleaned is { } cleaned)
            return Answer(
                $"cleaned already at {cleaned:u} ({conversion.CleanedFiles} files, {conversion.CleanedBytes} bytes)",
                []
            );
        if (state.CleanShutdown is not { } stop || stop.Timestamp <= conversion.Applied)
            return Answer(
                "not yet: the converted cluster has not run and stopped cleanly since the conversion",
                []
            );
        if (now - conversion.Applied < TimeSpan.FromHours(minHours))
            return Answer(
                $"not yet: converted {(now - conversion.Applied).TotalHours:F1} h ago, the cleanup waits {minHours} h",
                []
            );

        var files = new SortedSet<string>(StringComparer.Ordinal);
        foreach (byte[] row in store.ArchivedRowsFresh().Values)
            if (JsonSerializer.Deserialize<SaveRegistration>(row) is { } save)
                foreach (string location in save.Locations)
                    if (PartitionSaveName.IsMatch(location))
                        files.Add(location);
        var (root, layout) = CleanupLayout(registry);
        cleanupRoot = root;
        // Links are refused from the run root down. The folders above it are the host's own business: /home or the data
        // disk can be a link, and the paths below stay in this deployment all the same.
        for (var directory = new DirectoryInfo(registry); ; directory = directory.Parent!)
        {
            if (!ExistingUnlinkedPath(directory.FullName))
                throw new DirectoryNotFoundException(directory.FullName);
            if (directory.FullName == root)
                break;
        }
        var local = LocalPartitionFiles(root, layout, files);
        if (!delete)
            return Answer("", files);

        long deleted = 0,
            bytes = 0;
        foreach (FileInfo info in local)
        {
            bytes += info.Length;
            info.Delete();
            deleted++;
            // The partition's folder goes with its last save.
            if (info.Directory is { } folder && !folder.EnumerateFileSystemInfos().Any())
                folder.Delete();
        }
        state.UnitConversion = conversion with
        {
            Cleaned = now,
            CleanedFiles = deleted,
            CleanedBytes = bytes,
        };
        store.Write(state);
        store.Checkpoint();
        Answer("", files);
        Console.WriteLine(
            $"cleanup: deleted {deleted} partition save files ({bytes} bytes) here; {files.Count - local.Count} absent or outside this deployment"
        );
        return 0;
    }
}
