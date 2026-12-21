using System.Text.Json;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    private static void TestRelayDetachProgress()
    {
        const string endpoint = "127.0.0.1:28290";
        static bool Active(object row) =>
            DirectGateway.SourceDraining(
                JsonSerializer.SerializeToElement(new { sessions = new[] { row } }),
                17,
                81,
                endpoint,
                TimeSpan.FromSeconds(10)
            );

        var active = new
        {
            clientId = 17,
            session = 81,
            link = endpoint,
            switching = true,
            nodeIdleMs = 100,
        };
        if (!Active(active) || !Active(active with { nodeIdleMs = 4999 }))
            throw new InvalidOperationException("The source is still draining");
        if (
            Active(active with { clientId = 18 })
            || Active(active with { session = 82 })
            || Active(active with { link = "127.0.0.1:28291" })
            || Active(active with { switching = false })
            || Active(active with { nodeIdleMs = 5000 })
            || Active(active with { nodeIdleMs = -1 })
            || Active(
                new
                {
                    active.clientId,
                    active.session,
                    active.link,
                    active.switching,
                }
            )
        )
            throw new InvalidOperationException("Unrelated or stale traffic extended a detach");
    }
}
