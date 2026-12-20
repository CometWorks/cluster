using System.Net;
using System.Reflection;

namespace ClusterRegistry;

/// <summary>SE-2945 on SE-2940: a player's character unit shows in the unit's players.</summary>
internal static partial class SelfTest
{
    private static void TestAdminUnitsCharacters()
    {
        using var bed = new UnitBed();
        NodeRegistration one = bed.Nodes["one"];
        const ulong aboard = 76561198000000001UL,
            alone = 76561198000000002UL;
        bed.Registry.ReportCharacters(
            one.Node,
            one.Epoch,
            [
                new(aboard, 11, 101, TestUnit, true, false, false, 1, 0, 0, 0, 0, false),
                new(alone, 12, 102, 0, true, false, false, 1, 900, 0, 0, 0, false),
            ]
        );
        var options = new GatewayOptions(
            new(IPAddress.Loopback, FreeUdpPort()),
            new(IPAddress.Loopback, FreeUdpPort()),
            null,
            false,
            null,
            null,
            null,
            null,
            TimeSpan.FromMinutes(10),
            Admission,
            null,
            []
        );
        using var gateway = new DirectGateway(options);
        typeof(DirectGateway)
            .GetField("_registry", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(gateway, bed.Registry);
        var unit = gateway.AdminUnits().Single(u => u.Unit == TestUnit);
        AdminUnitsAssert(
            unit.Players.SequenceEqual([aboard]),
            "the player riding the unit is listed, the one alone is not"
        );
        Console.WriteLine("Admin units with character units (SE-2945, SE-2940) passed.");
    }
}
