using System;

namespace ClusterPlugin;

/// <summary>
/// SE-2192 (MultiRegion.md §10): the round trip between this node and the main host, for the cross-host timeouts that
/// must hold on a remote host 220 ± 20 ms away. It is the larger of the configured <c>regionLink.rttMs</c> and the
/// node link's measured round trip (plus the test link delay, which the link itself never sees). The configured value is
/// cluster-wide, so a node on the main host also allows for the region link's round trip. A per-node value is a
/// follow-up.
/// </summary>
internal static class LinkRtt
{
    internal static int Milliseconds =>
        Math.Max(
            ClusterConfig.GetInt("regionLink.rttMs"),
            DirectTransportNodeLinkPatch.GlobalRoundTripMilliseconds() + TestLinkDelay.Milliseconds
        );

    /// <summary><paramref name="timeout"/> plus <paramref name="roundTrips"/> round trips (base + k × rtt).</summary>
    internal static TimeSpan Scaled(TimeSpan timeout, int roundTrips) =>
        timeout + TimeSpan.FromMilliseconds((long)roundTrips * Milliseconds);
}
