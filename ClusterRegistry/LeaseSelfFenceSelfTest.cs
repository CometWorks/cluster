using ClusterPlugin;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2340: the NodeLifecycle model's MainTwoCopies trace against the real Registry and the node's LeaseSelfFence.
    /// A node owns a partition, heartbeats, and is then cut off. The Registry's sweep releases the partition after the
    /// lease, another node claims it. The cut node must hold its simulation before that release, on its own clock, and
    /// run again after an answered heartbeat. A node whose answer names no lease (an older Gateway, or main before
    /// SE-2340) never holds: that is the defect, kept here as the control. Also the frame-gap recheck that covers the
    /// stall kill, and the longer lease a network-window hold gives a remote node.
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
        Assert(HoldLateTrace(halfLease: true) == null);
        string? late = HoldLateTrace(halfLease: false);
        Assert(late != null);
        Console.WriteLine(
            "lease-self-fence: the hold by the heartbeat's HTTP timeout alone (main): " + late
        );

        Assert(TwoCopiesTrace(nameLease: true) == null);
        string? control = TwoCopiesTrace(nameLease: false);
        Assert(control != null);
        Console.WriteLine("lease-self-fence: without a lease in the answer (main): " + control);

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
            // A region host's node: the lease, then the link-loss window a cut starting now would get (less a heartbeat).
            registry.RegionLinkHosts = new Dictionary<string, double> { ["far-host"] = 180 };
            Assert(registry.LeaseGuarantee(remote.Node) == ttl + TimeSpan.FromSeconds(179));
            Assert(registry.LeaseGuarantee(local.Node) == ttl);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    /// <summary>
    /// SE-2344, the model's HoldLate trace: a node on a link that drops packets, against GatewayRegistry's own default
    /// lease of 10 s. Its last answered heartbeat was sent at 0; the next one goes out 1 s later and times out after
    /// the client's 10 s, which is when main set the hold. Returns null when the hold is set before the Registry
    /// releases the partition, otherwise when each happened.
    /// </summary>
    private static string? HoldLateTrace(bool halfLease)
    {
        string directory = Directory.CreateTempSubdirectory("gw-selffence-").FullName;
        try
        {
            DateTimeOffset start = DateTimeOffset.UnixEpoch + TimeSpan.FromDays(1);
            DateTimeOffset now = start;
            TimeSpan ttl = TimeSpan.FromSeconds(10);
            using var registry = new GatewayRegistry(directory, Admission, () => now, ttl);
            NodeRegistration one = Register(registry, "one", "host", Guid.NewGuid());
            PartitionOwnership owner = registry.ClaimPartition(1, one.Node, one.Epoch, 0);
            var fence = new LeaseSelfFence();
            registry.Heartbeat(one.Node, one.Epoch, [new(1, owner.Generation)]);
            fence.Answered(0, (long)registry.LeaseGuarantee(one.Node).TotalMilliseconds);
            const long TimedOut = 1_000 + 10_000; // RegistryLoop's next send, plus ClusterHttp.Client(10 s)
            for (long node = 0; node <= 20_000; node += 100)
            {
                now = start + TimeSpan.FromMilliseconds(node);
                bool held = halfLease ? fence.HoldDue(node) : node >= TimedOut;
                registry.ExpireLeases();
                if (registry.GetPartitionOwner(1).Node != one.Node)
                    return held
                        ? null
                        : $"released at +{node} ms, hold not set (it sets at +{TimedOut} ms)";
            }
            return "the Registry never released partition 1";
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    /// <summary>
    /// MainTwoCopies: "one" owns partition 1 and is cut off after a heartbeat; the sweep releases the partition at the
    /// lease, for any node to claim. Returns null when "one" holds its simulation before the release and while "two" owns
    /// the partition, otherwise what went wrong. The node's clock is the registry's here; on a host the node's
    /// monotonic clock runs at the same rate.
    /// </summary>
    private static string? TwoCopiesTrace(bool nameLease)
    {
        string directory = Directory.CreateTempSubdirectory("gw-selffence-").FullName;
        try
        {
            DateTimeOffset start = DateTimeOffset.UnixEpoch + TimeSpan.FromDays(1);
            DateTimeOffset now = start;
            long NodeClock() => (long)(now - start).TotalMilliseconds;
            TimeSpan ttl = TimeSpan.FromSeconds(15);
            using var registry = new GatewayRegistry(directory, Admission, () => now, ttl);
            NodeRegistration one = Register(registry, "one", "host", Guid.NewGuid());
            NodeRegistration two = Register(registry, "two", "host", Guid.NewGuid());
            PartitionOwnership owner = registry.ClaimPartition(1, one.Node, one.Epoch, 0);
            var fence = new LeaseSelfFence();
            void Beat(NodeRegistration node, PartitionVersion[] ownerships)
            {
                long sent = NodeClock();
                now += TimeSpan.FromMilliseconds(40); // the request on its way
                registry.Heartbeat(node.Node, node.Epoch, ownerships);
                long lease = nameLease
                    ? (long)registry.LeaseGuarantee(node.Node).TotalMilliseconds
                    : 0;
                now += TimeSpan.FromMilliseconds(40);
                if (node == one)
                    fence.Answered(sent, lease);
            }
            for (int i = 0; i < 5; i++)
            {
                Beat(one, [new(1, owner.Generation)]);
                Beat(two, []);
                fence.Frame(NodeClock());
                if (fence.Held(NodeClock()) != null)
                    return "held while its heartbeats were answered";
                now += TimeSpan.FromMilliseconds(920);
                registry.ExpireLeases();
            }
            // The link of "one" is cut: no more answers. "two" heartbeats on and claims what the sweep releases.
            bool heldBeforeRelease = false;
            for (int step = 0; step < 400; step++)
            {
                now += TimeSpan.FromMilliseconds(100);
                fence.Frame(NodeClock());
                bool held = fence.Held(NodeClock()) != null;
                if (step % 10 == 0)
                    Beat(two, []);
                registry.ExpireLeases();
                PartitionOwnership row = registry.GetPartitionOwner(1);
                if (row.Node == one.Node)
                {
                    heldBeforeRelease |= held;
                    continue;
                }
                // Released: from here any node may claim and load it.
                if (!heldBeforeRelease)
                    return $"'one' still simulated when the Registry released partition 1 at +{NodeClock()} ms";
                if (!held)
                    return "'one' simulated after the Registry released partition 1";
            }
            if (!heldBeforeRelease)
                return "the Registry never released partition 1";
            // The cut heals: the next heartbeat of "one" is refused (Dead), so it exits and never runs again.
            AssertConflict(() =>
                registry.Heartbeat(one.Node, one.Epoch, [new(1, owner.Generation)])
            );
            return fence.Held(NodeClock()) != null ? null : "'one' ran again";
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
