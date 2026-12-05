using System.Diagnostics;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2119: a lineage chain far deeper than a thread's stack has frames. The live registry (cluster 0.3.41)
    /// grew merge chains thousands of hops long, and the recursive cover walk overran the Gateway's 8 MB main
    /// thread stack at 7-8k hops in a Recovery start: "Stack overflow." at every start until the stack limit was
    /// raised. Here a 20k-hop merge chain must resolve to its one save, and a registry restarted on it must answer
    /// AdminStatus with every partition unowned, before and after a live regular node registers (the node makes
    /// the status resolve the cover of every unowned partition). Runs on the default stack, as the Gateway does.
    /// </summary>
    private static void TestDeepLineageChain()
    {
        const int Hops = 20_000;
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("deep-lineage-chain: " + what);
        }
        string directory = Directory.CreateTempSubdirectory("gw-selftest-deep-lineage-").FullName;
        bool verify = GatewayRegistry.VerifyStoreAfterWrite;
        try
        {
            ulong live = 1;
            Stopwatch clock = Stopwatch.StartNew();
            using (var registry = new GatewayRegistry(directory, Admission))
            {
                NodeRegistration node = Register(
                    registry,
                    "node-1",
                    "127.0.0.1:28417",
                    Guid.NewGuid()
                );
                PartitionOwnership one = registry.ClaimPartition(1, node.Node, node.Epoch, 0);
                registry.RegisterSave(
                    new SaveId(1, one.Generation, 1),
                    node.Node,
                    node.Epoch,
                    SaveKind.Periodic,
                    1,
                    "checksum",
                    1,
                    "node-1/save-1"
                );
                // Checking each of 20k writes against a reload of the store would take minutes; the store
                // round trip is the restart below.
                GatewayRegistry.VerifyStoreAfterWrite = false;
                for (ulong next = 2; next <= Hops + 1; next++)
                {
                    registry.RecordLineage(
                        "chain" + next,
                        LineageKind.Merge,
                        [new(live, 1)],
                        [new(next, 1)],
                        null,
                        10 + (long)next
                    );
                    live = next;
                }
                GatewayRegistry.VerifyStoreAfterWrite = verify;
                long built = clock.ElapsedMilliseconds;
                clock.Restart();
                SaveCover[] far = registry.ResolveCover(live);
                Check(
                    far is [{ Save.SaveId.Partition: 1, EntityIds: null }],
                    $"the end of a {Hops}-hop chain must be covered by the save at its start, got {far.Length} items"
                );
                // The live end, unowned: what a Recovery start finds for every partition.
                PartitionOwnership end = registry.ClaimPartition(live, node.Node, node.Epoch, null);
                registry.ReleasePartition(live, node.Node, node.Epoch, end.Generation);
                Console.WriteLine(
                    $"deep-lineage-chain: {Hops} hops built in {built} ms, resolved in {clock.ElapsedMilliseconds} ms"
                );
            }
            clock.Restart();
            using (var restarted = new GatewayRegistry(directory, Admission))
            {
                Check(
                    restarted.AdminStatus(0).Startup
                        == CometWorks.ClusterGateway.AdminContract.V1.StartupKind.Recovery,
                    "the restart must be a Recovery start"
                );
                Register(restarted, "node-2", "127.0.0.1:28418", Guid.NewGuid());
                restarted.AdminStatus(0);
                Check(
                    restarted.ResolveCover(live) is [{ Save.SaveId.Partition: 1 }],
                    "the restarted registry must still cover the end of the chain from its first save"
                );
                Console.WriteLine(
                    $"deep-lineage-chain: Recovery start on the chain answered AdminStatus and resolved in {clock.ElapsedMilliseconds} ms"
                );
            }
        }
        finally
        {
            GatewayRegistry.VerifyStoreAfterWrite = verify;
            try
            {
                Directory.Delete(directory, true);
            }
            catch
            { /* best effort */
            }
        }
    }
}
