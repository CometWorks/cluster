using static ClusterRegistry.DirectGateway;

namespace ClusterRegistry;

/// <summary>
/// SE-2195: region affinity in the balancer (clustering-plan Plan/MultiRegion.md §6). Four nodes, eu-0 and eu-1 in
/// region eu, us-0 and us-1 in us; passes run on a simulated clock, every plan lands before the next pass. Each check
/// names what it proves; the model is the deployed one (W 0.5, H 0.5, D 120 s, M 600 s), whose region timers the
/// scripted scenario shortens to seconds.
/// </summary>
internal static partial class SelfTest
{
    private const ulong EuPlayer = 76561198000000101,
        EuOwner = 76561198000000102,
        UsPlayer = 76561198000000201,
        UsPlayer2 = 76561198000000202,
        Bot = 76561202000000007;

    private static readonly string[] RegionNodes = ["eu-0", "eu-1", "us-0", "us-1"];

    private static PartitionInfo RegionPart(
        ulong id,
        double x,
        long load,
        ulong[]? clients = null,
        ulong[][]? owners = null
    ) =>
        new(
            id,
            1,
            true,
            new PartitionSphere(x, 0, 0, 100),
            0,
            clients ?? [],
            1000,
            400L * 1000 + 10_000,
            load,
            Owners: owners
        );

    private static RegionInputs RegionTestInputs(string[] nodes) =>
        new(
            [.. nodes.Select(n => n.StartsWith("us") ? "us" : "eu")],
            id =>
                id is UsPlayer or UsPlayer2 ? "us"
                : id == Bot ? "us"
                : "eu",
            id =>
                id == EuOwner ? "eu"
                : id is UsPlayer or UsPlayer2 ? "us"
                : "eu",
            "eu"
        );

    /// <summary>The cluster with <paramref name="placed"/> partitions, each on its node, 100k sim-us/s of filler apart.</summary>
    private static (PartitionReport Report, string Node)[] RegionCluster(
        params (string Node, PartitionInfo Part)[] placed
    ) =>
        [
            .. RegionNodes.Select(
                (node, i) =>
                    (
                        new PartitionReport(
                            3000,
                            1000,
                            [
                                RegionPart(9000 + (ulong)i, 1e6 * (i + 1), 100_000),
                                .. placed.Where(p => p.Node == node).Select(p => p.Part),
                            ],
                            0,
                            50,
                            SimLoadSupported: true
                        ),
                        node
                    )
            ),
        ];

    private static string NodeHolding((PartitionReport Report, string Node)[] cluster, ulong id) =>
        cluster.First(n => n.Report.Partitions.Any(p => p.Id == id)).Node;

    private static void RegionCheck(bool ok, string what)
    {
        Console.WriteLine($"region-affinity: {(ok ? "PASS" : "FAIL")} {what}");
        Assert(ok);
    }

    /// <summary>PlayerRegions: the home region by minutes, the 14-day half-life, the file round trip.</summary>
    private static void TestPlayerRegions()
    {
        string directory = Directory.CreateTempSubdirectory("player-regions-").FullName;
        string path = Path.Combine(directory, "player-regions.json");
        DateTime t0 = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var store = new PlayerRegions(path, t0);
        store.Observe([(UsPlayer, "eu")], 100, t0);
        store.Observe([(UsPlayer, "us")], 60, t0.AddDays(14));
        // After 14 days the 100 eu minutes count 50, below the 60 us minutes.
        RegionCheck(
            store.HomeOf(UsPlayer, "eu") == "us",
            "home region by minutes with a 14-day half-life"
        );
        RegionCheck(
            store.HomeOf(EuPlayer, "eu") == "eu",
            "a player never seen gets the fallback (the main region)"
        );
        store.Save();
        RegionCheck(
            new PlayerRegions(path, t0.AddDays(14)).HomeOf(UsPlayer, "eu") == "us",
            "player regions survive a restart (player-regions.json)"
        );
        Directory.Delete(directory, true);
    }
}
