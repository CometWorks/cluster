namespace ClusterRegistry;

/// <summary>SE-2104: a Gateway swapped onto another bundle may start the same generation from that bundle's revision
/// only once the swap authorized it, keeps the deployment's revision for the nodes, and the swap back clears it. A node
/// build before the swap's behavior is told apart by its contract.</summary>
internal static partial class SelfTest
{
    private static void TestGatewaySwap()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("gateway-swap: " + what);
        }
        Check(
            ClusterProtocol.Compatibility.HoldsAcrossGatewaySwap(ClusterProtocol.Compatibility.Own),
            "this build holds its commands across a Gateway swap"
        );
        Check(
            !ClusterProtocol.Compatibility.HoldsAcrossGatewaySwap(
                ClusterProtocol.Compatibility.Encode(
                    ClusterProtocol.Compatibility.Surfaces.Where(x => x.Name != "gateway-swap")
                )
            ),
            "a build without the surface does not"
        );
        ManagedDeployment deployment = new(
            "config",
            Guid.NewGuid(),
            [
                new("r1", "host-1", "r1", "127.0.0.1:28550", NodeRole.Regular),
                new("wa", "host-1", "wa", "127.0.0.1:28551", NodeRole.WA),
            ]
        );
        ManagedDeployment candidate = deployment with { Revision = "config-candidate" };
        string directory = Path.Combine(Path.GetTempPath(), "gateway-swap-" + Guid.NewGuid());
        GatewayRegistry Open(ManagedDeployment manifest) =>
            new(directory, Admission, () => DateTimeOffset.UtcNow, managedDeployment: manifest);
        try
        {
            using (Open(deployment)) { }
            Check(
                Throws<RegistryConflictException>(() => Open(candidate).Dispose()),
                "another revision under the same generation is refused without a swap"
            );
            using (GatewayRegistry registry = Open(deployment))
            {
                Check(
                    Throws<IOException>(() =>
                        DirectGateway.AuthorizedExit(
                            registry,
                            candidate.Revision,
                            () => throw new IOException("the swap marker")
                        )
                    ),
                    "a step after the authorization fails the swap"
                );
                Check(
                    registry.GatewayRevision == null,
                    "SE-2418: a failed swap authorizes nothing"
                );
            }
            Check(
                Throws<RegistryConflictException>(() => Open(candidate).Dispose()),
                "SE-2418: after a failed swap the candidate still needs a swap"
            );
            using (GatewayRegistry registry = Open(deployment))
            {
                registry.AuthorizeGatewayRevision(candidate.Revision);
                Check(
                    registry.GatewayRevision == candidate.Revision,
                    "the swap records the revision"
                );
            }
            using (GatewayRegistry registry = Open(candidate))
            {
                Check(
                    registry.ManagedDeploymentRevision == deployment.Revision,
                    "the nodes keep the deployment's revision"
                );
                Check(
                    registry.GatewayRevision == candidate.Revision,
                    "the swapped Gateway runs the candidate"
                );
            }
            // SE-2494: a node that restarts under the swapped Gateway still spawns from the deployment's bundle.
            using (
                GatewayRegistry registry = new(
                    directory,
                    new(
                        CurrentToken,
                        null,
                        "cluster",
                        "world",
                        candidate.Revision,
                        "binary",
                        "types",
                        "settings",
                        3000
                    ),
                    () => DateTimeOffset.UtcNow,
                    managedDeployment: candidate
                )
            )
            {
                NodeJoinRequest join = Join("r1", "127.0.0.1:28550", Guid.NewGuid());
                Check(
                    Throws<RegistryConflictException>(() =>
                        registry.RegisterNode(join with { ClusterConfigHash = "config-other" })
                    ),
                    "a third revision is refused"
                );
                Check(
                    registry.RegisterNode(join).Node == "r1",
                    "SE-2494: a node on the deployment's revision joins the swapped Gateway"
                );
            }
            using (GatewayRegistry registry = Open(candidate))
            {
                Check(
                    Throws<IOException>(() =>
                        DirectGateway.AuthorizedExit(
                            registry,
                            "config-other",
                            () => throw new IOException("the swap marker")
                        )
                    ),
                    "a step after the authorization fails the swap"
                );
                Check(
                    registry.GatewayRevision == candidate.Revision,
                    "SE-2418: a failed swap of a swapped Gateway keeps its own authorization"
                );
            }
            using (GatewayRegistry registry = Open(deployment))
                Check(registry.GatewayRevision == null, "the swap back clears it");
            Check(
                Throws<RegistryConflictException>(() => Open(candidate).Dispose()),
                "after the swap back the candidate needs a new swap"
            );
            Check(
                Throws<RegistryConflictException>(() =>
                    Open(
                            candidate with
                            {
                                Slots =
                                [
                                    .. deployment.Slots.Take(1),
                                    deployment.Slots[1] with
                                    {
                                        Host = "host-2",
                                    },
                                ],
                            }
                        )
                        .Dispose()
                ),
                "a swap never changes the slots"
            );
        }
        finally
        {
            try
            {
                Directory.Delete(directory, true);
            }
            catch (IOException) { }
        }
    }
}
