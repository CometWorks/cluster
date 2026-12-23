namespace ClusterRegistry;

internal sealed partial class DirectGateway
{
    internal sealed record GridView(string Source, long[] Grids, double Gap);

    private volatile Dictionary<string, GridView[]> _nearbyGrids = [];

    internal static Dictionary<string, GridView[]> NearbyGrids(
        IEnumerable<UnitRow> rows,
        Func<long, UnitPlace?> placeOf,
        List<PlayerPlace> players,
        ISet<string> served,
        double wake
    )
    {
        var viewers = players
            .GroupBy(p => p.Node)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var result = viewers.Keys.ToDictionary(node => node, _ => new List<GridView>());
        if (viewers.Count == 0)
            return [];
        foreach (var row in rows)
        {
            if (
                row.Offline
                || !served.Contains(row.Owner.Node)
                || placeOf(row.Unit) is not { ViewGrids.Length: > 0 } place
            )
                continue;
            foreach (var (node, here) in viewers)
            {
                if (node == row.Owner.Node)
                    continue;
                double gap = Nearest(here, place.X, place.Y, place.Z, place.Radius, _ => true).Gap;
                if (gap < wake)
                    result[node].Add(new GridView(row.Owner.Node, place.ViewGrids, gap));
            }
        }
        return result.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.OrderBy(view => view.Gap).ToArray()
        );
    }
}

internal static partial class SelfTest
{
    private static void TestGhostDiscovery()
    {
        var row = new UnitRow { Unit = 11, Owner = new UnitNode("eu", 1) };
        var place = new UnitPlace(810, 0, 0, 10, false, ViewGrids: [11, 12]);
        List<DirectGateway.PlayerPlace> players =
        [
            new("eu", 0, 0, 0, 0),
            new("us", -4000, 0, 0, 0),
            new("us", 0, 0, 0, 0),
            new("far", 4500, 0, 0, 0),
        ];
        HashSet<string> served = ["eu", "us", "far"];
        var result = DirectGateway.NearbyGrids([row], _ => place, players, served, 3000);
        Assert(result["us"] is [{ Source: "eu", Gap: 800, Grids: [11, 12] }]);
        Assert(result["eu"].Length == 0 && result["far"].Length == 0);
        Assert(
            DirectGateway.NearbyGrids([row], _ => null, players, served, 3000)["us"].Length == 0
        );
        row.Offline = true;
        Assert(
            DirectGateway.NearbyGrids([row], _ => place, players, served, 3000)["us"].Length == 0
        );
        Assert(DirectGateway.NearbyGrids([row], _ => place, [], served, 3000).Count == 0);
    }
}
