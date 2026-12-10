using System.Text.Json;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2483: the per-grid cost and bridge fields of a node's partition report bind as the node writes them
    /// (PartitionManager.CostJson and BridgeJson), and a node that predates them reads as null.
    /// </summary>
    private static void TestPartitionCostBridge()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("partition-cost-bridge: " + what);
        }
        const string report =
            "{\"syncDistance\":3000,\"margin\":1000,\"evaluatedAt\":1,\"partitions\":["
            + "{\"id\":153666,\"memberCount\":224,\"anchored\":false,\"sphere\":{\"x\":0,\"y\":0,\"z\":0,\"radius\":16100},\"maxMemberSpeed\":0,\"clients\":[],\"simLoadUs\":564198,"
            + "\"cost\":[{\"id\":72057621233903204,\"us\":41250},{\"id\":5,\"us\":3}],"
            + "\"bridge\":{\"reason\":\"members\",\"cutDistance\":4000,\"members\":[72057619841412894,72057620109864860],\"cores\":[72057621233903204,72057619673757237],\"keep\":{\"members\":171,\"us\":512000},\"shed\":{\"members\":51,\"us\":30100},\"ageS\":12.5,\"move\":[72057620109864860],\"overloadedS\":301.5}},"
            + "{\"id\":8,\"memberCount\":1,\"anchored\":false,\"sphere\":{\"x\":0,\"y\":0,\"z\":0,\"radius\":10},\"maxMemberSpeed\":0,\"clients\":[],\"cost\":[],\"bridge\":null},"
            + "{\"id\":9,\"memberCount\":1,\"anchored\":false,\"sphere\":{\"x\":0,\"y\":0,\"z\":0,\"radius\":10},\"maxMemberSpeed\":0,\"clients\":[]}]}";
        PartitionReport parsed = JsonSerializer.Deserialize<PartitionReport>(report)!;
        PartitionInfo moon = parsed.Partitions[0];
        Check(
            moon.Cost is [{ Id: 72057621233903204, Us: 41250 }, { Id: 5, Us: 3 }],
            "cost rows bind, the 64-bit entity id exactly"
        );
        Check(
            moon.Bridge
                is {
                    Reason: "members",
                    CutDistance: 4000,
                    Members: [72057619841412894, 72057620109864860],
                    Cores: [72057621233903204, 72057619673757237],
                    Keep: { Members: 171, Us: 512000 },
                    Shed: { Members: 51, Us: 30100 },
                    AgeS: 12.5,
                    Move: [72057620109864860],
                    OverloadedS: 301.5,
                },
            "the bridge binds"
        );
        Check(
            parsed.Partitions[1] is { Cost: [], Bridge: null }
                && parsed.Partitions[2] is { Cost: null, Bridge: null },
            "an empty list, no bridge, and a node that predates the fields"
        );
        Console.WriteLine("partition-cost-bridge: ok");
    }
}
