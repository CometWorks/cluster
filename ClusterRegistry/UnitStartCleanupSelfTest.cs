using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

/// <summary>
/// SE-3005: the start's cleanup of empty offline units against the clean shutdown marker, through the real start paths:
/// a new managed generation (which refuses anything but a warm stop), a restart of a Down cluster in the same
/// generation, an unmanaged warm start, and a registry in which the build before the fix ended the unit ahead of the
/// warm-start check.
/// </summary>
internal static partial class SelfTest
{
    private const long EmptyUnit = TestUnit;
    private const long FullUnit = TestUnit + 1;

    /// <summary>Both units offline from a parked save, <see cref="EmptyUnit"/>'s with no entity in it.</summary>
    private static void ParkEmptyAndFull(GatewayRegistry registry, NodeRegistration owner)
    {
        foreach (long unit in new[] { EmptyUnit, FullUnit })
        {
            if (registry.UnitOwner(unit) == null)
                registry.CreateUnit(unit, owner.Node);
            long unload = registry.UnloadUnit(unit);
            registry.SaveUnit(
                unit,
                owner.Node,
                owner.Epoch,
                100,
                100,
                unit == FullUnit ? 1 : 0,
                [1, 2, 3]
            );
            registry.UnitHeartbeat(
                owner.Node,
                owner.Epoch,
                [new UnitReport(unit, UnitReport.Parked, 1, Offer: new UnitOffer(unload, 100))]
            );
            UnitAssert(registry.UnitOwner(unit)!.Offline, "offline from the parked save");
        }
    }

    private static void AssertCleaned(GatewayRegistry registry, string what)
    {
        UnitAssert(registry.Lifecycle().Startup == StartupKind.Warm, what + ": the start is warm");
        UnitAssert(
            registry.UnitOwner(EmptyUnit) == null && registry.UnitEnded(EmptyUnit),
            what + ": the empty offline unit ended"
        );
        UnitAssert(
            registry.UnitOwner(FullUnit) is { Offline: true }
                && registry.UnitSaveOf(FullUnit)?.Stamp == 100,
            what + ": the unit with a grid stays offline with its save"
        );
    }

    /// <summary>A managed cluster of one regular node and a World Authority, served, with the two units parked, then
    /// stopped cleanly: Down, and the marker names both units.</summary>
    private static ManagedDeployment ManagedDownWithEmptyUnit(string root)
    {
        var deployment = new ManagedDeployment(
            "deployment-1",
            Guid.NewGuid(),
            [
                new("regular", "host-1", "regular", "127.0.0.1:28417", NodeRole.Regular),
                new("wa", "host-2", "wa", "127.0.0.1:28418", NodeRole.WA),
            ]
        );
        using var registry = new GatewayRegistry(root, Admission, managedDeployment: deployment);
        NodeRegistration regular = Register(registry, "regular", "127.0.0.1:28417", Guid.NewGuid());
        NodeRegistration wa = registry.RegisterNode(
            Join("wa", "127.0.0.1:28418", Guid.NewGuid()) with
            {
                Role = NodeRole.WA,
            }
        );
        foreach (var (host, node) in new[] { ("host-1", regular), ("host-2", wa) })
        {
            var request = new Admin.ExecutorPollRequest(
                host,
                host,
                Guid.NewGuid(),
                null,
                1,
                [],
                deployment.Revision
            );
            var acquired = registry.PollExecutor(request);
            registry.PollExecutor(
                request with
                {
                    Lease = acquired.Lease,
                    Sequence = 2,
                    Reports =
                    [
                        new(
                            node.Node,
                            "attempt",
                            Admin.NodeObservation.Ready,
                            node.Node,
                            node.Epoch,
                            null
                        ),
                    ],
                }
            );
            registry.Heartbeat(
                node.Node,
                node.Epoch,
                serving: true,
                deploymentRevision: deployment.Revision,
                configurationVerified: true
            );
        }
        UnitAssert(
            registry.Lifecycle().Phase == ClusterPhase.Serving,
            "the managed cluster serves"
        );
        ParkEmptyAndFull(registry, regular);
        registry.BeginShutdown(false, TimeSpan.FromMinutes(1));
        NodeRegistration authority = registry.Nodes().Single(node => node.Role == NodeRole.WA);
        registry.RegisterGlobalSave(
            new(authority.AuthorityGeneration, 1),
            authority.Node,
            authority.Epoch,
            SaveKind.Final,
            1,
            "final",
            1,
            "wa/final"
        );
        foreach (NodeRegistration node in registry.Nodes())
            registry.MarkEmpty(node.Node, node.Epoch);
        ShutdownMarker marker = registry.CompleteShutdown(false).LastShutdown!;
        UnitAssert(
            marker.Dirty.Length == 0
                && marker.Units!.Select(x => x.Unit).SequenceEqual([EmptyUnit, FullUnit]),
            "the clean stop's marker names both units"
        );
        return deployment;
    }

    private static void TestUnitStartCleanup()
    {
        // A new managed generation: the start that refuses anything but a warm stop.
        string root = Path.Combine(Path.GetTempPath(), "cluster-se3005-" + Guid.NewGuid());
        try
        {
            ManagedDeployment deployment = ManagedDownWithEmptyUnit(root);
            using (var down = new GatewayRegistry(root, Admission, managedDeployment: deployment))
                UnitAssert(
                    down.Lifecycle().Phase == ClusterPhase.Down
                        && down.UnitOwner(EmptyUnit) is { Offline: true },
                    "a restart of the Down cluster in its generation leaves the marker's units alone"
                );
            using (var down = new GatewayRegistry(root, Admission, managedDeployment: deployment))
                Expect<RegistryConflictException>(
                    () => down.RestoreEndedUnit(EmptyUnit),
                    "no restore of an ended unit behind the marker of a stopped cluster"
                );
            ManagedDeployment next = deployment with { StartGeneration = Guid.NewGuid() };
            using (var warm = new GatewayRegistry(root, Admission, managedDeployment: next))
            {
                UnitAssert(
                    warm.Lifecycle().Phase == ClusterPhase.Bootstrapping,
                    "the new managed generation starts"
                );
                AssertCleaned(warm, "new managed generation");
            }
            using var again = new GatewayRegistry(root, Admission, managedDeployment: next);
            AssertCleaned(again, "the same generation again");
        }
        finally
        {
            Directory.Delete(root, true);
        }

        // The repair: the build before the fix ended the unit and persisted that with the marker still naming it.
        root = Path.Combine(Path.GetTempPath(), "cluster-se3005-" + Guid.NewGuid());
        try
        {
            ManagedDeployment deployment = ManagedDownWithEmptyUnit(root);
            using (var broken = new GatewayRegistry(root, Admission, managedDeployment: deployment))
            {
                broken.EndEmptyOfflineUnitsBeforeMarkerForSelfTest();
                UnitAssert(
                    broken.UnitEnded(EmptyUnit) && broken.Lifecycle().Phase == ClusterPhase.Down,
                    "the state the broken build left: the unit ended, the cluster Down with its marker"
                );
            }
            using var repaired = new GatewayRegistry(
                root,
                Admission,
                // As the update that hit it: another revision, a new generation, no recovery flag.
                managedDeployment: deployment with
                {
                    Revision = "deployment-2",
                    StartGeneration = Guid.NewGuid(),
                }
            );
            AssertCleaned(repaired, "repair of a registry the broken build cleaned");
        }
        finally
        {
            Directory.Delete(root, true);
        }

        // Unmanaged: the same stop stays a warm start, not a Recovery one.
        using var plain = new UnitBed();
        ParkEmptyAndFull(plain.Registry, plain.Nodes["one"]);
        plain.Registry.BeginShutdown(false, TimeSpan.FromMinutes(5));
        foreach (NodeRegistration node in plain.Nodes.Values)
            plain.Registry.MarkEmpty(node.Node, node.Epoch);
        UnitAssert(
            plain.Registry.CompleteShutdown(false).LastShutdown!.Units?.Length == 2,
            "unmanaged: the marker names both units"
        );
        plain.Reopen();
        AssertCleaned(plain.Registry, "unmanaged warm start");
    }
}
