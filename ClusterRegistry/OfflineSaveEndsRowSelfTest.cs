namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2339 (OfflinePartitions F2): a wake's first save ends the offline row. The claimant settles the profile and
    /// catalogues a Final of the loaded state, without a profile, before its first heartbeat reports members. If it
    /// dies in between, a row that outlived that Final made the partition offline again with a paid newest save: the
    /// next load, whenever demand came, found no profile and the time since was never compensated. Earned red: on
    /// main the row is still there after the registration and the partition is not recoverable.
    /// </summary>
    private static void TestOfflineSaveEndsRow()
    {
        string directory = Directory.CreateTempSubdirectory("gw-selftest-").FullName;
        TextWriter console = Console.Out;
        try
        {
            Console.SetOut(new StringWriter());
            DateTimeOffset now = DateTimeOffset.UnixEpoch;
            using var registry = new GatewayRegistry(
                directory,
                Admission,
                () => now,
                TimeSpan.FromSeconds(10)
            );
            NodeRegistration one = Register(registry, "one", "ep-one", Guid.NewGuid());
            NodeRegistration two = Register(registry, "two", "ep-two", Guid.NewGuid());
            registry.Heartbeat(one.Node, one.Epoch, []);
            registry.Heartbeat(two.Node, two.Epoch, []);
            long generation = registry.ClaimPartition(5, one.Node, one.Epoch, 0).Generation;
            SaveRegistration Save(long saveGeneration, NodeRegistration node, string checksum) =>
                registry.RegisterSave(
                    new SaveId(5, saveGeneration, 1),
                    node.Node,
                    node.Epoch,
                    SaveKind.Final,
                    1,
                    checksum,
                    1,
                    $"{node.Node}/5-{saveGeneration}",
                    $"http://{node.Node}/control"
                );
            Save(generation, one, "unpaid");
            registry.TakeOffline(
                new OfflineRequest(
                    5,
                    one.Node,
                    one.Epoch,
                    generation,
                    1,
                    100,
                    0,
                    0,
                    50,
                    [
                        [100, 0, 0, 50],
                    ],
                    [50],
                    1000,
                    "[]",
                    "[]"
                )
            );
            Assert(registry.RequestOfflineLoad(5, two.Node, "approach") == "requested:two");
            RecoveryClaim claim = registry.ClaimRecoveries(two.Node, two.Epoch, []).Single();
            long woken = claim.Ownership.Generation;
            // Loading: reported at zero members, still offline (SE-2311).
            registry.Heartbeat(two.Node, two.Epoch, [new PartitionVersion(5, woken, 0)]);
            Assert(registry.IsOffline(5));

            // AdoptRecovered's Final of the settled state is catalogued: the row ends with it.
            Save(woken, two, "paid");
            Assert(!registry.IsOffline(5));

            // two dies before any heartbeat reports members. The partition is an ordinary unowned one now and a generic
            // recovery picks it up at once - not a directed load of the old row whenever demand comes, which found the
            // paid Final and no profile. (The cover here is the row's Final: this fixture's only copy of the paid one
            // was on two.)
            now += TimeSpan.FromSeconds(30);
            registry.Heartbeat(one.Node, one.Epoch, []);
            registry.ExpireLeases();
            Assert(registry.GetPartitionOwner(5) is { Node: null } && !registry.IsOffline(5));
            Assert(
                registry.ClaimRecoveries(one.Node, one.Epoch, []).Single().Ownership.Partition == 5
            );
        }
        finally
        {
            Console.SetOut(console);
            Directory.Delete(directory, true);
        }
    }
}
