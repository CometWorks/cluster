using System.Text.Json;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>SE-2946: a load report from a node before SE-2946, with its partition rows, still binds; the Registry
    /// reads the units' load and skips the rows.</summary>
    private static void TestNodeReportLegacyRows()
    {
        const string report =
            "{\"syncDistance\":3000,\"margin\":1000,\"simLoadSupported\":true,\"unitsLoadUs\":2500,\"partitions\":["
            + "{\"id\":153666,\"memberCount\":224,\"anchored\":false,\"sphere\":{\"x\":0,\"y\":0,\"z\":0,\"radius\":16100},\"maxMemberSpeed\":0,\"clients\":[],\"simLoadUs\":564198,"
            + "\"cost\":[{\"id\":72057621233903204,\"us\":41250}],\"bridge\":null}],\"evaluatedAt\":1}";
        PartitionReport parsed = JsonSerializer.Deserialize<PartitionReport>(report)!;
        if (parsed is not { UnitsLoadUs: 2500, SimLoadSupported: true, EvaluatedAt: 1 })
            throw new InvalidOperationException("node-report-legacy-rows: " + parsed);
        Console.WriteLine("node-report-legacy-rows: ok");
    }
}
