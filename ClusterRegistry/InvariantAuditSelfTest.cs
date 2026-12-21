namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2407: the source of a committed handover keeps reporting its frozen copy while its release is pending (a
    /// game thread hung in the release). That is not counted as a duplicate holder; the same report once the handover
    /// is reconciled, or past the releasing grace, still alarms after the duplicate grace.
    /// </summary>
    private static void TestInvariantAuditReleasingSource()
    {
        string directory = Directory.CreateTempSubdirectory("gw-selftest-").FullName;
        TextWriter console = Console.Out;
        var log = new StringWriter();
        TimeSpan duplicateGrace = GatewayRegistry.DuplicateGrace,
            releasingGrace = GatewayRegistry.ReleasingGrace;
        static void Assert(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("invariant-audit-releasing: " + what);
        }
        try
        {
            Console.SetOut(log);
            GatewayRegistry.DuplicateGrace = TimeSpan.FromSeconds(30);
            GatewayRegistry.ReleasingGrace = TimeSpan.FromSeconds(60);
            DateTimeOffset now = DateTimeOffset.UnixEpoch;
            using var registry = new GatewayRegistry(
                directory,
                Admission,
                () => now,
                TimeSpan.FromSeconds(10)
            );
            NodeRegistration source = Register(registry, "source", "ep-source", Guid.NewGuid());
            NodeRegistration target = Register(registry, "target", "ep-target", Guid.NewGuid());
            PartitionOwnership five = registry.ClaimPartition(5, source.Node, source.Epoch, 0);
            PartitionOwnership six = registry.ClaimPartition(6, source.Node, source.Epoch, 0);
            registry.Begin(
                "h5",
                5,
                source.Node,
                source.Epoch,
                five.Generation,
                target.Node,
                target.Epoch
            );
            registry.Activate("h5");
            long moved5 = registry.Commit("h5").CommittedGeneration!.Value;
            registry.Begin(
                "h6",
                6,
                source.Node,
                source.Epoch,
                six.Generation,
                target.Node,
                target.Epoch
            );
            registry.Activate("h6");
            long moved6 = registry.Commit("h6").CommittedGeneration!.Value;

            // Both handovers committed, neither released: the source still reports both copies with members.
            void Beat(PartitionVersion[] fromSource)
            {
                registry.Heartbeat(source.Node, source.Epoch, fromSource);
                registry.Heartbeat(
                    target.Node,
                    target.Epoch,
                    [new(5, moved5, 2), new(6, moved6, 2)]
                );
                registry.ExpireLeases();
                now += TimeSpan.FromSeconds(5);
            }
            PartitionVersion[] both = [new(5, five.Generation, 2), new(6, six.Generation, 2)];
            Beat(both);
            Assert(
                registry.ReportedHolders(5).SequenceEqual(["source", "target"]),
                "the falsifier must create two live holders of 5"
            );
            for (int step = 0; step < 10; step++)
                Beat(both);
            Assert(
                registry.InvariantAudit().Total == 0,
                "a source still releasing is no duplicate holder (55 s, past the 30 s duplicate grace)"
            );
            Assert(
                log.ToString()
                    .Split("partition 5 reported by source, the source still releasing it")
                    .Length == 2,
                "the releasing source is named once"
            );

            // 5 is reconciled (its release returned) but the source still reports a copy: a real stale copy.
            registry.FinalizeReconciliation("h5");
            for (int step = 0; step < 8; step++)
                Beat(both);
            InvariantAuditView view = registry.InvariantAudit();
            Assert(
                view.Active.Any(x => x is { Kind: "duplicate", Partition: 5 }),
                "a stale copy after the reconciliation alarms past the duplicate grace"
            );
            // 6 is never released: past the 60 s releasing grace plus the 30 s duplicate grace it alarms too.
            Assert(
                view.Active.Any(x => x is { Kind: "duplicate", Partition: 6 }),
                "a source that never releases alarms once the releasing grace is spent"
            );
        }
        finally
        {
            GatewayRegistry.DuplicateGrace = duplicateGrace;
            GatewayRegistry.ReleasingGrace = releasingGrace;
            Console.SetOut(console);
            Directory.Delete(directory, true);
        }
    }
}
