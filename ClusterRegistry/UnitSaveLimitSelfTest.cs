using ClusterPlugin;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-3088: a unit's save has 30 s to reach the Registry, and 10 s where a maintenance pause, a stop or the
    /// unit's next owner waits for it. A final save (not periodic) keeps its 30 s on a stopping node.
    /// </summary>
    private static void TestUnitSaveLimit()
    {
        static void Check(
            long limit,
            bool pause = false,
            bool periodic = true,
            bool stopping = false,
            bool simulates = true,
            bool room = true
        )
        {
            if (
                UnitSaveLimit.Over(limit - 1, pause, periodic, stopping, simulates, room)
                || !UnitSaveLimit.Over(limit, pause, periodic, stopping, simulates, room)
            )
                throw new InvalidOperationException(
                    $"unit-save-limit: not {limit} ms for pause={pause} periodic={periodic} stopping={stopping} simulates={simulates} room={room}"
                );
        }
        Check(30_000);
        Check(30_000, periodic: false);
        Check(30_000, periodic: false, stopping: true);
        Check(10_000, pause: true);
        Check(10_000, pause: true, periodic: false);
        Check(10_000, stopping: true);
        Check(10_000, simulates: false);
        Check(10_000, room: false);

        static void Slots(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("unit-save-limit: " + what);
        }
        const int kind = UnitSaveSlots.PerKind;
        var slots = new UnitSaveSlots();
        var first = Enumerable.Range(0, kind).Select(_ => slots.TryTake(false)).ToList();
        Slots(first.All(x => x != null) && slots.TryTake(false) == null, "normal slots");
        Slots(first.All(x => x.Slow() && x.Slow()), "no move to the slow slots");
        Slots(slots.TryTake(true) == null, "a retry got a slot beyond the slow ones");
        var second = Enumerable.Range(0, kind).Select(_ => slots.TryTake(false)).ToList();
        Slots(second.All(x => x != null), "slow saves hold up the others");
        Slots(!second[0].Slow() && slots.InFlight == 2 * kind, "a move beyond the slow slots");
        first[0].Release();
        Slots(second[0].Slow() && slots.TryTake(false) != null, "a freed slow slot stays taken");
    }
}
