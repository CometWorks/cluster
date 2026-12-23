using ClusterPlugin;

namespace ClusterRegistry;

/// <summary>SE-2849 (Shared/Cluster/ResendWait.cs): when a client back from a link loss gets again what it did not
/// answer. Red before it: any 10 s without a finished grid counted as lost, so a slow client got a big base twice.</summary>
internal static partial class SelfTest
{
    private static void TestResendWait()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("resend-wait: " + what);
        }
        DateTime start = new(2026, 12, 23, 0, 0, 0, DateTimeKind.Utc);
        DateTime At(double seconds) => start.AddSeconds(seconds);
        const long MB = 1_000_000;

        ResendWait wait = new(10, start);
        Check(!wait.Over(At(9), 1, 1, 0, 0), "nothing is lost before the interval is over");
        Check(
            wait.Over(At(10), 1, 1, 0, 0),
            "a small grid without an answer is lost after the interval"
        );

        wait = new(10, start);
        Check(!wait.Over(At(10), 1, 1, MB, 0), "1 MB may take 20 s more");
        Check(!wait.Over(At(29), 1, 1, MB, 0), "1 MB may take 20 s more, to the end");
        Check(wait.Over(At(30), 1, 1, MB, 0), "1 MB is lost after that");

        wait = new(10, start);
        Check(!wait.Over(At(49), 1, 1, 100 * MB, 0), "a huge base waits longer");
        Check(wait.Over(At(50), 1, 1, 100 * MB, 0), "but 40 s more at most");

        // The second part of a stream went out: the client answered the first.
        wait = new(10, start);
        Check(!wait.Over(At(10), 1, 1, 2 * MB, 8 * MB), "2 MB are on the way");
        Check(!wait.Over(At(45), 1, 1, 2 * MB, 0), "progress inside a grid starts the wait again");
        Check(!wait.Over(At(94), 1, 1, 2 * MB, 0), "the wait runs from the progress");
        Check(wait.Over(At(95), 1, 1, 2 * MB, 0), "and ends");

        // One of two grids arrived.
        wait = new(10, start);
        Check(!wait.Over(At(5), 2, 2, 0, 0), "two grids");
        Check(!wait.Over(At(12), 1, 1, 0, 0), "one arrived: the wait starts again");
        Check(wait.Over(At(22), 1, 1, 0, 0), "the other is lost");

        wait = new(10, start);
        Check(!wait.Over(At(1000), 0, 1, 0, 0), "what was never sent is not lost");
    }
}
