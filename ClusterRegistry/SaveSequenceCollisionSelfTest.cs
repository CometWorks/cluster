using ClusterPlugin;

namespace ClusterRegistry;

/// <summary>
/// SE-2345 (Shared/Cluster/SaveSequencePolicy.cs): a node's save numbering against the real RegisterSave. Earned red:
/// with the old give-back (a written save that was not seen catalogued returned its number) the periodic save after a
/// lost answer, and after a fenced save that raced a claim, reuses a catalogued SaveId with other content, is refused
/// "already registered differently", and so is every save after it - the drain's Final included.
/// </summary>
internal static partial class SelfTest
{
    /// <summary>The node side of a save, as PartitionPersistence does it: take a number (QueueCaptured), write the file,
    /// register it (RegisterSave), resync from the catalogue on a 409 (ReconcileSaveState), and settle the number
    /// (WriteLoop's completion).</summary>
    private sealed class SequenceNode(
        GatewayRegistry registry,
        NodeRegistration node,
        ulong partition
    )
    {
        public uint Generation;
        public uint Sequence;
        public readonly List<string> Refusals = [];
        private long m_clock = 1000;

        public uint Take() => ++Sequence;

        /// <summary>Writes and registers the save that took <paramref name="taken"/>; true when the node saw it catalogued.
        /// <paramref name="answerLost"/>: the registry catalogues it, the node gets a timeout.</summary>
        public bool Complete(
            uint generation,
            uint taken,
            SaveKind kind = SaveKind.Periodic,
            bool answerLost = false
        )
        {
            long clusterTime = m_clock += 1000;
            bool seen = false;
            try
            {
                registry.RegisterSave(
                    new SaveId(partition, generation, taken),
                    node.Node,
                    node.Epoch,
                    kind,
                    clusterTime,
                    "x" + clusterTime,
                    clusterTime,
                    $"{node.Node}/{partition}/{generation}/{taken}"
                );
                seen = !answerLost;
            }
            catch (RegistryConflictException conflict)
            {
                // DirectGateway's 409 body: the exception's type name, then its message.
                string body = conflict.GetType().Name + ": " + conflict.Message;
                Refusals.Add(body);
                PartitionOwnership owner = registry.GetPartitionOwner(partition)!;
                long newest = registry
                    .SavesFor(partition)
                    .Where(x => x.SaveId.Generation == owner.Generation)
                    .Select(x => x.SaveId.Sequence)
                    .DefaultIfEmpty(0)
                    .Max();
                Sequence =
                    Generation == owner.Generation
                        ? SaveSequencePolicy.Resync(Sequence, newest)
                        : (uint)newest;
                Generation = (uint)owner.Generation;
            }
            Sequence = SaveSequencePolicy.AfterSave(Sequence, taken, written: true);
            return seen;
        }

        public bool Save(SaveKind kind = SaveKind.Periodic) => Complete(Generation, Take(), kind);
    }

    private static void TestSaveSequenceCollision()
    {
        // Each case runs on its own partition and reports its first failure; all failures are listed at the end.
        var failures = new List<string>();
        void Case(string name, Action body)
        {
            try
            {
                body();
            }
            catch (InvalidOperationException failure)
            {
                failures.Add(name + ": " + failure.Message);
            }
        }
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException(what);
        }
        string directory = Path.Combine(
            Path.GetTempPath(),
            "cluster-gateway-save-collision-self-test-" + Guid.NewGuid()
        );
        try
        {
            using var registry = new GatewayRegistry(directory, Admission);
            NodeRegistration node = Register(registry, "node-1", "127.0.0.1:28417", Guid.NewGuid());

            Case(
                "(c) conflict vs fence",
                () =>
                {
                    // (c) The registry tells a taken SaveId apart from an ownership fence, by name in the 409 body.
                    PartitionOwnership one = registry.ClaimPartition(1, node.Node, node.Epoch, 0);
                    var probe = new SequenceNode(registry, node, 1)
                    {
                        Generation = (uint)one.Generation,
                    };
                    Check(probe.Save(), "first save catalogued");
                    probe.Sequence = 0;
                    Check(!probe.Save(), "a reused SaveId with other content is refused");
                    Check(
                        SaveSequencePolicy.IsContentConflict(probe.Refusals.Single()),
                        "the refusal names the content conflict: " + probe.Refusals.Single()
                    );
                    Check(probe.Save(), "the save after the resync is catalogued");
                    probe.Refusals.Clear();
                    Check(
                        !probe.Complete((uint)one.Generation + 1, probe.Take()),
                        "a save of a generation the node does not own is refused"
                    );
                    Check(
                        !SaveSequencePolicy.IsContentConflict(probe.Refusals.Single()),
                        "an ownership fence is not a content conflict: " + probe.Refusals.Single()
                    );
                }
            );

            Case(
                "(a) lost answer",
                () =>
                {
                    // (a) A lost answer: the registry catalogued sequence 1, the node saw a timeout. The next periodic save and the
                    // drain's Final each take a new number and are accepted.
                    PartitionOwnership two = registry.ClaimPartition(2, node.Node, node.Epoch, 0);
                    var cut = new SequenceNode(registry, node, 2)
                    {
                        Generation = (uint)two.Generation,
                    };
                    Check(
                        !cut.Complete(cut.Generation, cut.Take(), answerLost: true),
                        "the answer is lost"
                    );
                    Check(cut.Save(), "the periodic save after the lost answer is catalogued");
                    Check(cut.Save(SaveKind.Final), "the drain's Final is catalogued");
                    Check(
                        cut.Refusals.Count == 0,
                        "no refusal: " + string.Join(" | ", cut.Refusals)
                    );
                    Check(
                        registry
                            .SavesFor(2)
                            .Select(x => x.SaveId.Sequence)
                            .Order()
                            .SequenceEqual([1L, 2, 3]),
                        "sequences 1, 2, 3 catalogued"
                    );
                }
            );

            Case(
                "(b) fenced after a claim",
                () =>
                {
                    // (b) The startup refusal: a periodic save took generation 0 sequence 1 before the claim answered. The claim
                    // moves the node to the registry's generation, its first save there is catalogued, and then the stale save
                    // comes back fenced. The saves after it and the drain's Final are accepted.
                    PartitionOwnership three = registry.ClaimPartition(3, node.Node, node.Epoch, 0);
                    var startup = new SequenceNode(registry, node, 3);
                    uint stale = startup.Take();
                    startup.Generation = (uint)three.Generation;
                    startup.Sequence = 0;
                    Check(startup.Save(SaveKind.Final), "the save after the claim is catalogued");
                    Check(!startup.Complete(0, stale), "the save of the old generation is fenced");
                    Check(
                        startup.Refusals.Count == 1
                            && !SaveSequencePolicy.IsContentConflict(startup.Refusals[0]),
                        "one ownership fence: " + string.Join(" | ", startup.Refusals)
                    );
                    Check(startup.Save(), "the periodic save after the fence is catalogued");
                    Check(startup.Save(), "the next periodic save is catalogued");
                    Check(startup.Save(SaveKind.Final), "the drain's Final is catalogued");
                    Check(
                        startup.Refusals.Count == 1,
                        "no more refusals: " + string.Join(" | ", startup.Refusals)
                    );
                }
            );

            Case(
                "trailing numbering resyncs",
                () =>
                {
                    // A node whose numbering trails the catalogue (a restart inside its own lease) gets one content conflict,
                    // resyncs and goes on past the catalogue's newest save.
                    PartitionOwnership four = registry.ClaimPartition(4, node.Node, node.Epoch, 0);
                    var trailing = new SequenceNode(registry, node, 4)
                    {
                        Generation = (uint)four.Generation,
                    };
                    for (int i = 0; i < 5; i++)
                        Check(trailing.Save(), "save " + (i + 1));
                    trailing.Sequence = 2;
                    Check(!trailing.Save(), "the trailing save is refused");
                    Check(
                        trailing.Save(SaveKind.Final),
                        "the Final after the resync is catalogued"
                    );
                    Check(
                        trailing.Refusals.Count == 1
                            && registry.SavesFor(4).Max(x => x.SaveId.Sequence) == 6,
                        "one refusal, then sequence 6: " + string.Join(" | ", trailing.Refusals)
                    );
                }
            );

            Case(
                "queue-full give-back",
                () =>
                {
                    // The queue-full give-back returns only its own number, and only while it is the newest: a handover tee
                    // that reserved the next one meanwhile keeps it.
                    Check(
                        SaveSequencePolicy.AfterSave(5, 5, written: false) == 4,
                        "unwritten newest is given back"
                    );
                    Check(
                        SaveSequencePolicy.AfterSave(6, 5, written: false) == 6,
                        "a reserved newer number stays"
                    );
                    Check(
                        SaveSequencePolicy.AfterSave(5, 5, written: true) == 5,
                        "a written number is spent"
                    );
                }
            );

            Case(
                "(d) catalogue lag",
                () =>
                {
                    // (d) The self-check: a partition whose newest local save is three intervals ahead of the catalogue.
                    DateTime t = new(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc);
                    double Lag(int written, int catalogued, int first = 0) =>
                        SaveSequencePolicy.CatalogueLagSeconds(
                            t.AddSeconds(written),
                            catalogued < 0 ? default : t.AddSeconds(catalogued),
                            t.AddSeconds(first)
                        );
                    Check(!SaveSequencePolicy.CatalogueLags(Lag(60, 60), 60), "in step");
                    Check(!SaveSequencePolicy.CatalogueLags(Lag(180, 60), 60), "two missed saves");
                    Check(SaveSequencePolicy.CatalogueLags(Lag(600, 60), 60), "ten minutes behind");
                    Check(
                        SaveSequencePolicy.CatalogueLags(Lag(600, -1, 0), 60),
                        "never catalogued"
                    );
                    Check(
                        SaveSequencePolicy.CatalogueLagSeconds(default, default, default) == 0,
                        "nothing written"
                    );
                }
            );
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
        if (failures.Count != 0)
            throw new InvalidOperationException(
                "save-sequence-collision:\n  " + string.Join("\n  ", failures)
            );
        Console.WriteLine(
            "save-sequence-collision: a lost answer and a fenced save after a claim spend their numbers; the next saves and"
                + " the drain's Final are catalogued; a taken SaveId is told apart from a fence; the catalogue-lag check"
        );
    }
}
