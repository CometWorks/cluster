namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2332: the cover of a partition must not depend on the ClusterTime stamps of its saves and lineage
    /// records. Nodes stamp both from their own estimate of the Gateway clock, so a save can carry a stamp at or
    /// after that of a lineage operation the registry applied after it: a tee on the handover source and a merge
    /// on the target right after the activation, or a capture and a membership pass in the same millisecond. The
    /// cases replay the SaveCatalog model's counterexamples from before the fix (MainClockTie, MainSkewMerge,
    /// MainSkewSplit, MainSkewTwice), each with its stamps in event order, tied and reversed. Every variant must
    /// give the cover the event order gives.
    /// </summary>
    private static void TestCoverIgnoresStamps()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("cover-ignores-stamps: " + what);
        }
        static string Show(IEnumerable<SaveCover> cover) =>
            string.Join(
                " + ",
                cover.Select(x =>
                    $"{x.Save.SaveId.Partition}/{x.Save.SaveId.Generation}/{x.Save.SaveId.Sequence}:{(x.EntityIds == null ? "*" : string.Join(",", x.EntityIds))}"
                )
            );
        static void Save(GatewayRegistry registry, NodeRegistration node, SaveId id, long time) =>
            registry.RegisterSave(
                id,
                node.Node,
                node.Epoch,
                SaveKind.Periodic,
                1,
                $"{id.Partition}-{id.Generation}-{id.Sequence}",
                time,
                $"n1/{id.Partition}-{id.Generation}-{id.Sequence}"
            );
        int failed = 0;
        void Case(
            string name,
            string expected,
            Func<GatewayRegistry, NodeRegistration, long[], string> body,
            params (string Order, long[] Stamps)[] variants
        )
        {
            foreach ((string order, long[] stamps) in variants)
            {
                string directory = Directory
                    .CreateTempSubdirectory("gw-selftest-cover-stamps-")
                    .FullName;
                try
                {
                    using var registry = new GatewayRegistry(directory, Admission);
                    NodeRegistration node = Register(registry, "n1", "one", Guid.NewGuid());
                    string cover = body(registry, node, stamps);
                    bool ok = cover == expected;
                    if (!ok)
                        failed++;
                    Console.WriteLine(
                        $"cover-ignores-stamps: {(ok ? "ok  " : "FAIL")} {name}, stamps {order} [{string.Join(", ", stamps)}]: {cover}"
                            + (ok ? "" : $" (event order: {expected})")
                    );
                }
                finally
                {
                    Directory.Delete(directory, true);
                }
            }
        }

        // Merge (MainClockTie, MainSkewMerge): the survivor's newest save is stamped t500, the merge after it. The
        // absorbed partition stays in the survivor's cover until the survivor saves again.
        Case(
            "merge after the survivor's save",
            "1/1/2:* + 2/1/1:*",
            (registry, node, stamps) =>
            {
                PartitionOwnership survivor = registry.ClaimPartition(1, node.Node, node.Epoch, 0);
                PartitionOwnership absorbed = registry.ClaimPartition(2, node.Node, node.Epoch, 0);
                Save(registry, node, new SaveId(1, survivor.Generation, 1), 10);
                Save(registry, node, new SaveId(2, absorbed.Generation, 1), 10);
                Save(registry, node, new SaveId(1, survivor.Generation, 2), 500);
                registry.ApplyLineage(
                    "merge",
                    LineageKind.Merge,
                    node.Node,
                    node.Epoch,
                    [new(1, survivor.Generation), new(2, absorbed.Generation)],
                    [1],
                    null,
                    stamps[0]
                );
                return Show(registry.ResolveCover(1));
            },
            ("in event order", [501]),
            ("tied", [500]),
            ("reversed", [100])
        );

        // Split (MainSkewSplit): the parent's newest save is stamped t500, the split after it. The children read
        // that save, not the older one.
        Case(
            "split after the parent's save",
            "1/1/2:900 | 1/1/2:901",
            (registry, node, stamps) =>
            {
                PartitionOwnership parent = registry.ClaimPartition(1, node.Node, node.Epoch, 0);
                Save(registry, node, new SaveId(1, parent.Generation, 1), 10);
                Save(registry, node, new SaveId(1, parent.Generation, 2), 500);
                ulong[] children = registry.AllocatePartitionIds(node.Node, node.Epoch, 2);
                registry.ApplyLineage(
                    "split",
                    LineageKind.Split,
                    node.Node,
                    node.Epoch,
                    [new(1, parent.Generation)],
                    children,
                    new() { [children[0]] = [900], [children[1]] = [901] },
                    stamps[0]
                );
                return Show(registry.ResolveCover(children[0]))
                    + " | "
                    + Show(registry.ResolveCover(children[1]));
            },
            ("in event order", [501]),
            ("tied", [500]),
            ("reversed", [100])
        );

        // A merge, then a split that keeps the survivor's id (MainSkewTwice), with no save in between. The member
        // that left with the piece comes from the absorbed partition's save cut to each output's members. Stamped
        // before the merge, the split made the walk read the merge input again, uncut, so the kept id recovered
        // the piece's member as well.
        Case(
            "merge, then a split that keeps the id",
            "1/1/1:900 + 2/1/1:900 | 1/1/1:901 + 2/1/1:901",
            (registry, node, stamps) =>
            {
                PartitionOwnership kept = registry.ClaimPartition(1, node.Node, node.Epoch, 0);
                PartitionOwnership absorbed = registry.ClaimPartition(2, node.Node, node.Epoch, 0);
                Save(registry, node, new SaveId(1, kept.Generation, 1), 500);
                Save(registry, node, new SaveId(2, absorbed.Generation, 1), 500);
                LineageRecord merge = registry.ApplyLineage(
                    "merge",
                    LineageKind.Merge,
                    node.Node,
                    node.Epoch,
                    [new(1, kept.Generation), new(2, absorbed.Generation)],
                    [1],
                    null,
                    stamps[0]
                );
                ulong piece = registry.AllocatePartitionIds(node.Node, node.Epoch, 1)[0];
                registry.ApplyLineage(
                    "split",
                    LineageKind.Split,
                    node.Node,
                    node.Epoch,
                    [merge.Outputs[0]],
                    [1, piece],
                    new() { [1] = [900], [piece] = [901] },
                    stamps[1]
                );
                return Show(registry.ResolveCover(1)) + " | " + Show(registry.ResolveCover(piece));
            },
            ("in event order", [501, 502]),
            ("tied", [500, 500]),
            ("reversed", [600, 550])
        );

        Check(failed == 0, $"{failed} of 9 covers depend on the stamps");
    }
}
