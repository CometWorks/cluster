using ClusterPlugin;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2340: the node's LeaseSelfFence policy: a cut node holds its simulation before its lease lapses, on its own
    /// clock, and runs again after an answered heartbeat; an answer that names no lease never holds. Also the frame-gap
    /// recheck that covers the stall kill, and the longer lease a network-window hold gives a remote node. (The
    /// partition-based MainTwoCopies traces went with the partitions, SE-2946.)
    /// </summary>
    private static void TestLeaseSelfFence()
    {
        // The policy on its own.
        Assert(LeaseSelfFence.FenceAfter(15_000) == 14_000);
        Assert(LeaseSelfFence.FenceAfter(2_000) == 1_000);
        Assert(LeaseSelfFence.FenceAfter(1_000) == 500);
        var fence = new LeaseSelfFence();
        Assert(fence.Held(1_000_000) == null); // no answer yet: nothing to hold for
        fence.Answered(10_000, 15_000);
        Assert(fence.Held(23_999) == null);
        Assert(fence.Held(24_000) != null);
        fence.Answered(23_500, 15_000);
        Assert(fence.Held(24_000) == null);
        fence.Answered(20_000, 15_000); // an older answer arriving late moves nothing back
        Assert(fence.Held(37_499) == null && fence.Held(37_500) != null);
        fence.Answered(40_000, 0); // an answer without a lease: nothing holds
        Assert(fence.Held(1_000_000) == null);

        // A game-thread stall: frames 30 s apart ask for a heartbeat sent after the gap.
        var stall = new LeaseSelfFence();
        stall.Answered(1_000, 15_000);
        stall.Frame(1_000);
        stall.Frame(1_016);
        Assert(stall.Held(1_016) == null);
        stall.Answered(30_000, 15_000); // the heartbeat thread runs on through the stall
        stall.Frame(1_016 + LeaseSelfFence.FrameGapMilliseconds);
        Assert(stall.Held(31_016) != null); // its last answer was sent before the stall ended
        stall.Answered(31_016, 15_000);
        Assert(stall.Held(31_100) != null); // sent in the same millisecond: not after it
        stall.Answered(31_500, 15_000);
        stall.Frame(31_600);
        Assert(stall.Held(31_600) == null);
        stall.Answered(61_000, 15_000);
        stall.Frame(31_600 + LeaseSelfFence.FrameGapMilliseconds - 1);
        Assert(stall.Held(61_599) == null); // a gap below the threshold asks for nothing

        // SE-2344: the registry hold is due at half the lease.
        var hold = new LeaseSelfFence();
        Assert(!hold.HoldDue(1_000_000));
        hold.Answered(10_000, 10_000);
        Assert(!hold.HoldDue(14_999) && hold.HoldDue(15_000));
        // A remote node inside a network window: its lease is held to the window's end, and the answer says so.
        string directory = Directory.CreateTempSubdirectory("gw-selffence-").FullName;
        try
        {
            DateTimeOffset now = new DateTimeOffset(2026, 12, 9, 3, 0, 0, TimeSpan.Zero);
            TimeSpan ttl = TimeSpan.FromSeconds(15);
            using var registry = new GatewayRegistry(directory, Admission, () => now, ttl);
            registry.LeaseHold = new NetworkWindows(
                [(TimeSpan.FromHours(2), TimeSpan.FromHours(4))],
                TimeSpan.FromSeconds(30),
                "gateway-host",
                TimeZoneInfo.Utc
            );
            NodeRegistration local = registry.RegisterNode(
                Join("local", "ep-local", Guid.NewGuid()) with
                {
                    Host = "gateway-host",
                }
            );
            NodeRegistration remote = registry.RegisterNode(
                Join("remote", "ep-remote", Guid.NewGuid()) with
                {
                    Host = "far-host",
                }
            );
            Assert(registry.LeaseGuarantee(local.Node) == ttl);
            Assert(registry.LeaseGuarantee(remote.Node) == TimeSpan.FromMinutes(60.5));
            now = new DateTimeOffset(2026, 12, 9, 4, 0, 20, TimeSpan.Zero); // in the grace
            Assert(registry.LeaseGuarantee(remote.Node) == ttl); // 10 s left: the TTL is longer
            now = new DateTimeOffset(2026, 12, 9, 5, 0, 0, TimeSpan.Zero);
            Assert(registry.LeaseGuarantee(remote.Node) == ttl);
            // A region host's node gets the TTL: its link-loss window opens only when its whole host is silent.
            registry.RegionLinkHosts = new Dictionary<string, double> { ["far-host"] = 180 };
            Assert(registry.LeaseGuarantee(remote.Node) == ttl);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
