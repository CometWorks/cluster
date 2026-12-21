namespace ClusterRegistry;

/// <summary>
/// SE-2943 (units-only region rig, 2026-12-21): the region tier sent client 2's body alone while the client was still
/// loading the world. The source took the body as a logged-off player's, its release failed ("Source replication client
/// is not ready"), and the body was lost: the client respawned. A body alone now waits for its client to be world-ready.
/// </summary>
internal static partial class SelfTest
{
    private static void TestBodySendLoading()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("body-send-loading: " + what);
        }
        Check(DirectGateway.BodySendWaits(true, false), "a client still loading keeps its body");
        Check(!DirectGateway.BodySendWaits(true, true), "a world-ready client's body may go");
        Check(!DirectGateway.BodySendWaits(false, false), "a logged-off player's body may go");
    }
}
