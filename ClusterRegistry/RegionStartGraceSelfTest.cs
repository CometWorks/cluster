namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2663: a cold start of a two-host managed deployment whose region host never brings its nodes up. Once the
    /// region's start grace (its link-loss hold) has passed, the cluster serves Degraded on the main host, admits
    /// players and names the missing host. When the region host comes back later its node registers and the cluster
    /// serves without the reason. Red before SE-2663: the cluster stayed Bootstrapping until every slot on every host served (22 min
    /// on the nas rehearsal, until it was stopped).
    /// </summary>
    private static void TestRegionStartGrace()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("region-start-grace: " + what);
        }
        const string revision = "config";
        const int grace = 30;
        ManagedDeployment deployment = new(
            revision,
            Guid.NewGuid(),
            [
                new("r1", "host-1", "r1", "127.0.0.1:28570", NodeRole.Regular),
                new("u1", "host-2", "u1", "127.0.0.1:28571", NodeRole.Regular),
                new("wa-1", "host-1", "wa-1", "127.0.0.1:28572", NodeRole.WA),
            ]
        );
        string root = Path.Combine(
            Path.GetTempPath(),
            "cluster-region-start-grace-" + Guid.NewGuid()
        );
        try
        {
            using var fleet = new RollFleet(root, deployment);
            GatewayRegistry registry = fleet.Registry;
            registry.RegionLinkHosts = new Dictionary<string, double>(
                StringComparer.OrdinalIgnoreCase
            )
            {
                ["host-2"] = grace,
            };
            fleet.Register("r1", revision);
            fleet.Revisions["wa-1"] = revision;
            registry.RegisterNode(
                Join("wa-1", "127.0.0.1:28572", Guid.NewGuid()) with
                {
                    Role = NodeRole.WA,
                    ClusterConfigHash = revision,
                }
            );
            fleet.Tick(5);
            Check(
                registry.Lifecycle().Phase == ClusterPhase.Bootstrapping,
                "inside the grace the start waits for the region host: "
                    + registry.Lifecycle().Phase
            );
            fleet.Tick(grace);
            ClusterLifecycle degraded = registry.Lifecycle();
            Check(
                degraded.Phase == ClusterPhase.Degraded,
                "after the grace the main host serves without the region host: " + degraded.Phase
            );
            Check(
                degraded.DegradedReasons.Contains("regionHostMissing:host-2"),
                "the reason names the missing host: " + string.Join(",", degraded.DegradedReasons)
            );
            Check(registry.AdminStatus(0).AcceptingPlayers, "players are admitted");
            Check(
                !registry.AdminStatus(0).ManagedDeploymentReady,
                "the deployment is not reported complete while a host is missing"
            );

            // The region host comes back.
            fleet.Register("u1", revision);
            fleet.Tick(2);
            ClusterLifecycle back = registry.Lifecycle();
            Check(
                back.Phase == ClusterPhase.Serving
                    && !back.DegradedReasons.Any(x =>
                        x.StartsWith("regionHostMissing", StringComparison.Ordinal)
                    ),
                "with the host back the cluster serves without the reason: "
                    + back.Phase
                    + " "
                    + string.Join(",", back.DegradedReasons)
            );
            Check(registry.AdminStatus(0).ManagedDeploymentReady, "and the deployment is complete");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }
}

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2663: a region host is cut across a Gateway restart and comes back after its window ran out, with its stale
    /// state. The window's end declares its node Dead; the old incarnation's heartbeat is refused (it fences), and it
    /// comes back as a new incarnation.
    /// </summary>
    private static void TestRegionLateHostFenced()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("region-late-host-fenced: " + what);
        }
        string directory = Directory.CreateTempSubdirectory("gw-selftest-").FullName;
        try
        {
            DateTimeOffset now = DateTimeOffset.UnixEpoch + TimeSpan.FromDays(400);
            TimeSpan ttl = TimeSpan.FromSeconds(10);
            GatewayRegistry Open()
            {
                var registry = new GatewayRegistry(directory, Admission, () => now, ttl);
                registry.RegionLinkHosts = GatewayRegistry.RegionLinkHostsFrom(
                    null,
                    name => name == "CLUSTER_REGION_LINK_HOSTS" ? "us=30" : null
                );
                return registry;
            }
            NodeRegistration m1,
                stale;
            using (GatewayRegistry registry = Open())
            {
                m1 = registry.RegisterNode(
                    Join("m1", "m1-ep", Guid.NewGuid()) with
                    {
                        Host = "main",
                    }
                );
                stale = registry.RegisterNode(
                    Join("u1", "u1-ep", Guid.NewGuid()) with
                    {
                        Host = "us",
                    }
                );
                registry.Flush();
            }
            now += TimeSpan.FromSeconds(5); // the Gateway restarts; the region host is cut from here on
            using (GatewayRegistry registry = Open())
            {
                for (int second = 0; second < 50; second++)
                {
                    now += TimeSpan.FromSeconds(1);
                    registry.Heartbeat(m1.Node, m1.Epoch);
                    registry.ExpireLeases();
                }
                Check(
                    registry.DiedOfLinkLoss(stale.Node, stale.Epoch),
                    "the window ran out and declared the region node Dead"
                );

                // The region host comes back with its old incarnation still running.
                AssertConflict(() => registry.Heartbeat(stale.Node, stale.Epoch));
                NodeRegistration again = registry.RegisterNode(
                    Join("u1", "u1-ep", Guid.NewGuid()) with
                    {
                        Host = "us",
                    }
                );
                Check(again.Epoch > stale.Epoch, "the late host comes back as a new incarnation");
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
