using System.Diagnostics;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2199 (the 0.3.47 soak at 220 ms): a handover switched its crew's sessions one after another, and each switch
    /// waits for the source's detach ack and the target's attach ack. A crew of 7 spent 6.1 s in imported to
    /// sessions-attached against 955 ms for one client. The sessions now switch in parallel, so with a 240 ms ack delay
    /// a crew of 7 takes about as long as one client.
    /// </summary>
    private static void TestHandoverCrewSwitchParallel()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("handover-crew-switch-parallel: " + what);
        }
        const int AckDelayMs = 240;
        // A 2- or 4-core CI runner starts with as few pool threads as cores, and the scripted clients block on their acks,
        // so the pool, not the handover, serialized the 7 switches there (SE-2687). Give it enough threads up front.
        ThreadPool.GetMinThreads(out int workers, out int io);
        ThreadPool.SetMinThreads(Math.Max(workers, 32), io);
        TimeSpan Timed(int crew)
        {
            using var scripted = new ScriptedHandover(
                (_, _) => 200,
                clients: crew,
                ackDelayMs: AckDelayMs
            );
            Stopwatch took = Stopwatch.StartNew();
            Exception? failure = scripted.Handover();
            took.Stop();
            Console.WriteLine(
                $"handover-crew-switch-parallel: {crew} client(s): {took.Elapsed.TotalMilliseconds:F0} ms "
                    + $"failure={failure?.Message ?? "none"} owner={scripted.Owner}"
            );
            Check(failure == null, $"the handover of {crew} failed: {failure?.Message}");
            Check(
                scripted.Owner == "target",
                $"the partition of {crew} is owned by {scripted.Owner}"
            );
            return took.Elapsed;
        }
        TimeSpan one = Timed(1);
        TimeSpan seven = Timed(7);
        // One after another, the 6 more switches would add 6 x 2 x 240 ms = 2.9 s.
        Check(
            seven - one < TimeSpan.FromMilliseconds(2 * AckDelayMs * 2),
            $"7 clients took {seven.TotalMilliseconds:F0} ms against {one.TotalMilliseconds:F0} ms for one"
        );
    }
}
