namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2342, the NodeLifecycle model's MainSelfClaim and SelfFenceSelfClaim traces against the real Registry. Node
    /// "one" owns partition 1. Its ownership heartbeat stops for a while and its registration heartbeat goes on, so the
    /// partition's lease lapses while the node's does not; the sweep releases the row and "one"'s replication loop
    /// claims the partition back at a new generation while it still holds the old copy. The ownership heartbeat then
    /// resumes. Since SE-2342 RegistryLoop reports that pending claim too, and the claim is renewed until the load
    /// adopts the copy. Main left a pending claim of a partition the node holds a copy of out of the report: the claim
    /// lapsed, and "two" was given the partition while "one" still simulated its copy.
    /// </summary>
    private static void TestClaimOverCopy()
    {
        string? fixedRun = SelfClaimTrace(reportEveryPending: true);
        if (fixedRun != null)
            throw new InvalidOperationException("claim-over-copy: " + fixedRun);
        string? control = SelfClaimTrace(reportEveryPending: false);
        Assert(control != null);
        Console.WriteLine(
            "claim-over-copy: a pending claim over the node's own copy is renewed; leaving it out (main): "
                + control
        );
    }

    /// <summary>Returns null when "one"'s claim is still the row after two TTLs, otherwise what happened.</summary>
    private static string? SelfClaimTrace(bool reportEveryPending)
    {
        string directory = Directory.CreateTempSubdirectory("gw-selfclaim-").FullName;
        TextWriter console = Console.Out;
        Console.SetOut(TextWriter.Null);
        try
        {
            DateTimeOffset now = DateTimeOffset.UnixEpoch + TimeSpan.FromDays(1);
            using var registry = new GatewayRegistry(
                directory,
                Admission,
                () => now,
                TimeSpan.FromSeconds(10)
            );
            NodeRegistration one = Register(registry, "one", "ep-one", Guid.NewGuid());
            NodeRegistration two = Register(registry, "two", "ep-two", Guid.NewGuid());
            PartitionOwnership copy = registry.ClaimPartition(1, one.Node, one.Epoch, 0);
            registry.RegisterSave(
                new SaveId(1, copy.Generation, 1),
                one.Node,
                one.Epoch,
                SaveKind.Periodic,
                1,
                "hash",
                2,
                "one/save",
                "http://one/control"
            );
            registry.ExpireLeases();
            // What "one" holds, as RegistryLoop sees it: m_owned (the copy, with members) and m_claimedPending.
            long copyGeneration = copy.Generation; // the row object moves on with the registry
            var owned = new Dictionary<ulong, long> { [1] = copyGeneration };
            var pending = new Dictionary<ulong, long>();
            PartitionVersion[] Report() =>
                [
                    .. owned.Select(x => new PartitionVersion(x.Key, x.Value, 5)),
                    .. pending
                        .Where(x => reportEveryPending || !owned.ContainsKey(x.Key))
                        .Select(x => new PartitionVersion(x.Key, x.Value, 0)),
                ];

            // The ownership heartbeat of "one" sticks; its registration heartbeat renews the node lease only.
            Elapse(
                ref now,
                TimeSpan.FromSeconds(11),
                () =>
                {
                    registry.Heartbeat(one.Node, one.Epoch, [], liveness: true);
                    registry.Heartbeat(two.Node, two.Epoch, []);
                }
            );
            registry.ExpireLeases();
            if (registry.GetPartitionOwner(1).Node != null)
                return "the partition's lease did not lapse";
            RecoveryClaim[] claimed = registry.ClaimRecoveries(one.Node, one.Epoch, [1]);
            if (claimed.Length != 1)
                return "one could not claim its partition back";
            pending[1] = claimed[0].Ownership.Generation;

            // The ownership heartbeat resumes before the load. Two TTLs, a sweep after each heartbeat, and "two"
            // asks for every recovery claim it can get.
            for (int beat = 0; beat < 20; beat++)
            {
                now += TimeSpan.FromSeconds(1);
                registry.Heartbeat(one.Node, one.Epoch, Report());
                registry.Heartbeat(two.Node, two.Epoch, []);
                registry.ExpireLeases();
                RecoveryClaim[] taken;
                try
                {
                    taken = registry.ClaimRecoveries(two.Node, two.Epoch, [1]);
                }
                catch (RegistryConflictException)
                {
                    continue; // "Partition 1 is not available for recovery": its owner is live
                }
                if (taken.Length != 0)
                    return $"two was given partition 1 at generation {taken[0].Ownership.Generation} after {beat + 1} s while one held its copy at generation {copyGeneration}";
            }
            PartitionOwnership row = registry.GetPartitionOwner(1);
            return row.Node == one.Node && row.Generation == pending[1]
                ? null
                : $"the row is {row.Node ?? "unowned"} at generation {row.Generation}";
        }
        finally
        {
            Console.SetOut(console);
            Directory.Delete(directory, true);
        }
    }
}
