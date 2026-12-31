using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using VRage.Game;
using VRage.ModAPI;

namespace ClusterPlugin;

/// <summary>
/// SE-3377: the blueprints of a grid's projectors, compared apart from the grid. A base had ten with 38,000 blocks, and
/// each of its states took seconds to compare, nearly all of it for them: a projector gives its blueprint new ids
/// whenever it is registered, so on the next node its bytes are always others.
/// </summary>
internal static partial class GhostGrids
{
    private sealed record BlueprintPair(
        MyObjectBuilder_ProjectorBase Left,
        List<MyObjectBuilder_CubeGrid> LeftGrids,
        MyObjectBuilder_ProjectorBase Right,
        List<MyObjectBuilder_CubeGrid> RightGrids
    );

    /// <summary>Takes the blueprints out of both states of the same blocks, in the same order.</summary>
    private static List<BlueprintPair> TakeBlueprints(
        List<MyObjectBuilder_CubeBlock> before,
        List<MyObjectBuilder_CubeBlock> after
    )
    {
        List<BlueprintPair> pairs = new();
        for (int i = 0; i < before.Count; i++)
            if (
                before[i] is MyObjectBuilder_ProjectorBase left
                && after[i] is MyObjectBuilder_ProjectorBase right
                && (left.ProjectedGrids != null || right.ProjectedGrids != null)
            )
            {
                pairs.Add(new(left, left.ProjectedGrids, right, right.ProjectedGrids));
                left.ProjectedGrids = right.ProjectedGrids = null;
            }
        return pairs;
    }

    /// <summary>The same blueprint, whatever ids it has. Changes the ids in both.</summary>
    private static bool SameBlueprint(BlueprintPair pair)
    {
        (List<MyObjectBuilder_CubeGrid> left, List<MyObjectBuilder_CubeGrid> right) = (
            pair.LeftGrids,
            pair.RightGrids
        );
        if (left == null || right == null || left.Count != right.Count)
            return false;
        try
        {
            OrdinalIds leftIds = new(),
                rightIds = new();
            for (int i = 0; i < left.Count; i++)
            {
                left[i].Remap(leftIds);
                right[i].Remap(rightIds);
                GridState a = Encode(left[i]),
                    b = Encode(right[i]);
                if (
                    !Same(a.Header, b.Header)
                    || a.Blocks.Count != b.Blocks.Count
                    || a.Blocks.Any(block =>
                        !b.Blocks.TryGetValue(block.Key, out byte[] other)
                        || !Same(block.Value, other)
                    )
                )
                    return false;
            }
            return true;
        }
        catch (Exception exception)
        {
            Log("blueprints are compared in full: " + exception.Message);
            return false;
        }
    }

    /// <summary>Whether a blueprint changed. What isn't the same at first sight is compared as the handover gate does.</summary>
    private static bool BlueprintChanged(List<BlueprintPair> pairs)
    {
        List<BlueprintPair> others = pairs.Where(pair => !SameBlueprint(pair)).ToList();
        if (others.Count == 0)
            return false;
        static MyObjectBuilder_CubeGrid Holder(
            IEnumerable<(
                MyObjectBuilder_ProjectorBase Block,
                List<MyObjectBuilder_CubeGrid> Grids
            )> blocks
        ) =>
            new()
            {
                CubeBlocks = blocks
                    .Select(one => new MyObjectBuilder_Projector
                    {
                        Min = one.Block.Min,
                        ProjectedGrids = one.Grids,
                    })
                    .Cast<MyObjectBuilder_CubeBlock>()
                    .ToList(),
            };
        return ImportRoundTrip
                .DiffPaths(
                    Holder(others.Select(pair => (pair.Left, pair.LeftGrids))),
                    Holder(others.Select(pair => (pair.Right, pair.RightGrids)))
                )
                .Count > 0;
    }

    /// <summary>Numbers the ids in the order they come, which is the same in two copies of a blueprint.</summary>
    private sealed class OrdinalIds : IMyRemapHelper
    {
        private readonly Dictionary<long, long> m_ids = new();
        private readonly Dictionary<(string, int), int> m_groups = new();

        public long RemapEntityId(long oldEntityId) =>
            m_ids.TryGetValue(oldEntityId, out long id) ? id : m_ids[oldEntityId] = m_ids.Count + 1;

        public string RemapEntityName(long newEntityId) => newEntityId.ToString();

        public int RemapGroupId(string group, int oldValue) =>
            m_groups.TryGetValue((group, oldValue), out int id)
                ? id
                : m_groups[(group, oldValue)] = m_groups.Count + 1;

        public void Clear()
        {
            m_ids.Clear();
            m_groups.Clear();
        }

        public Dictionary<long, long> GetRemapInfo() => m_ids;
    }

    /// <summary>New ids are no change of a blueprint; another block, or another block behind a reference, is.</summary>
    internal static void BlueprintSelfTest()
    {
        static MyObjectBuilder_CubeBlock Projector(
            long first,
            string subtype = "LargeBlockArmorBlock",
            bool swapped = false
        )
        {
            MyObjectBuilder_CubeBlock Block(int x, long id, string type) =>
                new()
                {
                    SubtypeName = type,
                    EntityId = id,
                    Min = new(x, 0, 0),
                    SubBlocks =
                    [
                        new() { SubGridName = "Top", SubGridId = first + (swapped ? 1 : 2) },
                    ],
                };
            return new MyObjectBuilder_Projector
            {
                EntityId = 5,
                ProjectedGrids =
                [
                    new()
                    {
                        EntityId = first,
                        Name = first.ToString(),
                        CubeBlocks =
                        [
                            Block(0, first + 1, "LargeBlockArmorBlock"),
                            Block(1, first + 2, subtype),
                        ],
                    },
                ],
            };
        }
        static bool Changed(MyObjectBuilder_CubeBlock left, MyObjectBuilder_CubeBlock right)
        {
            List<BlueprintPair> pairs = TakeBlueprints([left], [right]);
            if (
                pairs.Count != 1
                || ((MyObjectBuilder_ProjectorBase)left).ProjectedGrids != null
                || ((MyObjectBuilder_ProjectorBase)right).ProjectedGrids != null
            )
                throw new InvalidOperationException("blueprints: they were not taken out");
            return BlueprintChanged(pairs);
        }
        static void Check(bool ok, string what)
        {
            if (!ok)
                throw new InvalidOperationException("blueprints: " + what);
        }
        Check(!Changed(Projector(1000), Projector(5000)), "new ids count as a change");
        Check(
            SameBlueprint(TakeBlueprints([Projector(1000)], [Projector(5000)])[0]),
            "new ids need the full comparison"
        );
        Check(
            Changed(Projector(1000), Projector(5000, "LargeHeavyBlockArmorBlock")),
            "another block is no change"
        );
        Check(
            !SameBlueprint(TakeBlueprints([Projector(1000)], [Projector(5000, swapped: true)])[0]),
            "a reference to another block looks the same"
        );
    }
}
