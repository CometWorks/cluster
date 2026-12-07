using static ClusterRegistry.DirectGateway;

namespace ClusterRegistry;

/// <summary>
/// SE-2459 (octahedron-test live, 2026-12-07 00:22-00:24Z, SE-2456): a balance migration put the Kosher base (153666,
/// 266k sim-us/s) on local-node-4 at 174k, and co-location pulled the four partitions homed with it on local-node-6
/// after it within 30 s, at envelope gaps of 3300-3490 m: node-4 went to 1.05M sim-us/s. SE-1558: co-location had no
/// capacity guard. Each check runs against the control (the deployed model with BalanceMinPeakLoad 0), which must show
/// the old pull, or it is VOID.
/// </summary>
internal static partial class SelfTest
{
    private static void TestColocationCapacity()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("colocation-capacity: " + what);
        }

        const ulong Base = 153666;
        CostModel fix = CostModel.Deployed();
        CostModel control = fix with { BalanceMinPeakLoad = 0 };
        Check(fix.BalanceMinPeakLoad == 800_000, "the load floor is 800k sim-us/s");

        static PartitionReport Report(params PartitionInfo[] parts) =>
            new(3000, 1000, parts, 0, 50, SimLoadSupported: true);
        // Node-4: Moon Station far away (174k) and the base just arrived (266k, 1 pilot). Node-6: the four partitions
        // homed with the base, 3300 m apart in a chain, the first 3300 m from the base; 610k together.
        static PartitionReport Node4() =>
            Report(
                HeavyAt(166474, 100_000, 174_000, 2, 30, 30_000),
                HeavyAt(Base, 0, 266_000, 1, 245, 234_000)
            );
        static PartitionReport Node6(double firstGap = 3300, bool light = false) =>
            Report([
                HeavyAt(166437, 200 + firstGap, 40_000, 0, 3, 3_000),
                HeavyAt(166439, 3700 + firstGap, 30_000, 0, 2, 2_000),
                .. light
                    ? (PartitionInfo[])[]
                    :
                    [
                        HeavyAt(166364, 7200 + firstGap, 290_000, 8, 30, 20_000),
                        HeavyAt(166470, 10_700 + firstGap, 250_000, 0, 64, 25_000),
                    ],
            ]);

        // Co-location passes until nothing moves. The Gateway's smoothed load of node-4 still reads 174k, as live: it
        // lags the import.
        (long Load4, List<ulong> Pulled, SortedSet<ulong> Held) Run(
            CostModel model,
            PartitionReport six
        )
        {
            PartitionReport four = Node4();
            List<ulong> pulled = [];
            SortedSet<ulong> held = [];
            for (int pass = 0; pass < 10; pass++)
            {
                Move? move = ChooseMove(
                    six,
                    four,
                    4000,
                    [],
                    _ => false,
                    model,
                    loadSource: EffectiveNodeLoad(six, true),
                    loadTarget: 174_000,
                    capacityHeld: held.UnionWith
                );
                if (move is not { ToTarget: true } m)
                {
                    Check(
                        move == null,
                        $"co-location never takes the base off node-4, got {move?.Moving.Id}"
                    );
                    break;
                }
                pulled.Add(m.Moving.Id);
                six = six with { Partitions = [.. six.Partitions.Where(p => p.Id != m.Moving.Id)] };
                four = four with { Partitions = [.. four.Partitions, m.Moving] };
            }
            return (four.Partitions.Sum(p => p.SimLoadUs), pulled, held);
        }

        // 1. The live picture: the control drags all four after the base, node-4 ends at 1.05M; the guard holds them.
        var before = Run(control, Node6());
        Check(
            before.Pulled.Count == 4 && before.Load4 == 1_050_000,
            $"VOID: the control must pull all four onto node-4 (1.05M), got [{string.Join(",", before.Pulled)}] {before.Load4}"
        );
        var after = Run(fix, Node6());
        Check(
            after.Pulled.Count == 0 && after.Load4 == 440_000,
            $"nothing is pulled onto a node the group would take past the floor, got [{string.Join(",", after.Pulled)}] {after.Load4}"
        );
        Check(
            after.Held.SetEquals([166364, 166437, 166439, 166470]),
            $"the guard reports what it held, got [{string.Join(",", after.Held)}]"
        );

        // 2. Inside the sync distance the invariant wins: the nearest partition comes over at 2900 m, the rest stay.
        var close = Run(fix, Node6(firstGap: 2900));
        Check(
            close.Pulled.SequenceEqual([166437ul]) && close.Load4 == 480_000,
            $"a partition inside the sync distance co-locates, the rest stay, got [{string.Join(",", close.Pulled)}] {close.Load4}"
        );

        // 3. A light group that keeps node-4 under the floor (440k + 70k) follows the base as before.
        var light = Run(fix, Node6(light: true));
        Check(
            light.Pulled.Count == 2 && light.Load4 == 510_000 && light.Held.Count == 0,
            $"a group that fits under the floor co-locates, got [{string.Join(",", light.Pulled)}] {light.Load4}"
        );

        Console.WriteLine(
            $"colocation-capacity: pass (control pulls 4 to {before.Load4}; guard holds node-4 at {after.Load4}, pulls only inside 3000 m, a light group still follows)"
        );
    }
}
