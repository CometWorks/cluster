using ClusterPlugin;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-3353: a closing node waits for the other plugins' stop, however many there are, and for one that hangs at most
    /// the limit. A handler that hangs or throws keeps no other one from running.
    /// </summary>
    private static void TestPluginStop()
    {
        var lines = new List<string>();
        PluginStop New()
        {
            lock (lines)
                lines.Clear();
            return new PluginStop(line =>
            {
                lock (lines)
                    lines.Add(line);
            });
        }
        bool Logged(string text)
        {
            lock (lines)
                return lines.Any(x => x.Contains(text));
        }

        Assert(New().Over()); // never told to stop: a fenced node, or the wait switched off
        PluginStop none = New();
        none.Begin([], 60_000);
        Assert(none.Over()); // no plugin listens

        using var release = new ManualResetEventSlim();
        int ran = 0;
        PluginStop slow = New();
        for (int i = 0; i < 2; i++) // every heartbeat answer says Closed: the handlers run once
            slow.Begin(
                [
                    ("Throws", () => throw new InvalidOperationException("broken")),
                    (
                        "Slow",
                        () =>
                        {
                            Interlocked.Increment(ref ran);
                            release.Wait();
                        }
                    ),
                ],
                60_000
            );
        Assert(!slow.Over() && !slow.Over(20));
        release.Set();
        Assert(slow.Over(10_000) && slow.Over() && ran == 1);
        Assert(Logged("Throws failed") && Logged("done after"));

        using var never = new ManualResetEventSlim();
        using var other = new ManualResetEventSlim();
        PluginStop hangs = New();
        long started = Environment.TickCount64;
        hangs.Begin([("Hangs", never.Wait), ("Other", other.Set)], 300);
        Assert(other.Wait(10_000)); // the one that hangs comes first and holds up nobody
        Assert(!hangs.Over());
        while (!hangs.Over(50))
            Assert(Environment.TickCount64 - started < 10_000);
        Assert(Environment.TickCount64 - started >= 300);
        Assert(Logged("without waiting for Hangs"));
        never.Set();
    }
}
