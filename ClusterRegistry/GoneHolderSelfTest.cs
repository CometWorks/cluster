using ClusterProtocol;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

/// <summary>T-0323 (GoneHolders.cs): saves held only by stopped nodes stay fetchable through a proxy, and the rows of
/// stopped nodes go once nothing names them. Each property has an earned red: the pre-T-0323 behaviour, switched back
/// on through <see cref="GatewayRegistry.ProxyGoneHolders"/> and friends, fails the same check.</summary>
internal static partial class SelfTest
{
    private static NodeRegistration BootServing(
        NodeControlFixture f,
        string node,
        string? host = "polaris"
    )
    {
        int n = NodeControlFixture.Number(node);
        NodeRegistration row = f.Registry.RegisterNode(
            Join(node, $"127.0.0.1:{27100 + n}", Guid.NewGuid()) with
            {
                Host = host,
                Pid = 40000 + n,
                ControlEndpoint = $"http://127.0.0.1:{29500 + n}",
                HostStore = true,
            }
        );
        f.Registry.Heartbeat(row.Node, row.Epoch, serving: true);
        return f.Row(node);
    }

    private static string SavePathOf(string node, SaveId id) =>
        $"/run/{node}-data/cluster/saves/P-{id.Partition:X16}/g{id.Generation:X8}-s{id.Sequence:X8}.mps";

    private static void AssertConflict(Action action, string what)
    {
        try
        {
            action();
        }
        catch (RegistryConflictException)
        {
            return;
        }
        throw new InvalidOperationException($"gone-holder: expected a refusal: {what}");
    }
}
