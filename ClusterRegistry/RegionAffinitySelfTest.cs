namespace ClusterRegistry;

/// <summary>SE-2195: the player regions that region affinity reads (clustering-plan Plan/MultiRegion.md §6).</summary>
internal static partial class SelfTest
{
    private const ulong EuPlayer = 76561198000000101,
        UsPlayer = 76561198000000201;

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
