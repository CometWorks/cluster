using System.Text.Json;

namespace ClusterRegistry;

internal sealed partial class GatewayRegistry
{
    internal static void WriteCleanupFixture(string registry, HashSet<string> paths)
    {
        using var store = new RegistryStore(registry, typeof(RegistryState));
        var state = new RegistryState
        {
            CleanShutdown = new ShutdownMarker(DateTimeOffset.UtcNow, [], []),
            UnitConversion = new UnitConversionRecord(DateTimeOffset.UtcNow.AddDays(-2)),
            UnitFormat = 2,
        };
        var save = new SaveRegistration(
            new SaveId(1, 1, 1),
            "node-1",
            1,
            SaveKind.Final,
            1,
            "c",
            1,
            paths,
            DateTimeOffset.UnixEpoch
        );
        store.Archive(1, "one", 1, true, save, typeof(SaveRegistration));
        store.Write(state);
        store.Checkpoint();
    }
}

internal static partial class SelfTest
{
    private static void TestUnitCleanupScope()
    {
        var root = Directory.CreateTempSubdirectory("unit-cleanup-");
        try
        {
            foreach (bool managed in new[] { true, false })
            {
                string run = Path.Combine(root.FullName, managed ? "runtime" : "cli");
                string registry = managed
                    ? Path.Combine(run, "gateway", "registry")
                    : Path.Combine(run, "gateway-registry");
                string node = managed ? Path.Combine("nodes", "abc123", "data") : "node-1-data";
                string save = Path.Combine(node, "cluster", "saves", "P-1", "g1-s1.mps");
                string local = Path.Combine(run, save);
                string sibling = Path.Combine(run + "-old", save);
                string backup = Path.Combine(run, "backup", save);
                string traversal = Path.Combine(run, "..", Path.GetFileName(run) + "-old", save);
                string link = Path.Combine(
                    run,
                    managed ? Path.Combine("nodes", "linked") : "node-2-data"
                );
                string target = managed
                    ? Path.Combine(run + "-old", "nodes", "abc123")
                    : Path.Combine(run + "-old", node);
                string alias = Path.Combine(link, Path.GetRelativePath(target, sibling));
                foreach (string path in new[] { local, sibling, backup })
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllText(path, "x");
                }
                Directory.CreateDirectory(registry);
                GatewayRegistry.WriteCleanupFixture(
                    registry,
                    [local, sibling, backup, traversal, alias]
                );
                string list = Path.Combine(run, "list.json");
                int Delete() =>
                    GatewayRegistry.ConvertUnits(["cleanup", registry, list, "--delete"]);
                if (!OperatingSystem.IsWindows())
                {
                    Directory.CreateSymbolicLink(link, target);
                    bool refused = false;
                    try
                    {
                        Delete();
                    }
                    catch (IOException error) when (error.Message.Contains(link))
                    {
                        refused = true;
                    }
                    Assert(refused && File.Exists(local) && File.Exists(sibling));
                    Directory.Delete(link);
                }
                Assert(
                    GatewayRegistry.ConvertUnits(["cleanup", registry, list]) == 0
                        && File.Exists(local)
                );
                Assert(
                    Delete() == 0
                        && !File.Exists(local)
                        && File.Exists(sibling)
                        && File.Exists(backup)
                );
                Assert(Delete() == 0);
                using var answer = JsonDocument.Parse(File.ReadAllText(list));
                Assert(!answer.RootElement.GetProperty("eligible").GetBoolean());
                Assert(
                    answer
                        .RootElement.GetProperty("conversion")
                        .GetProperty("CleanedFiles")
                        .GetInt64() == 1
                );
            }
        }
        finally
        {
            root.Delete(true);
        }
    }
}
