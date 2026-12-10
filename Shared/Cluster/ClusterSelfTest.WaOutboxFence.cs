using System;
using System.IO;
using System.Threading;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>
    /// SE-2366: a node the Registry fenced (declared Dead behind a cut region link, its partitions recovered from saves)
    /// holds World Authority commands of a timeline the takeover rolled back. Once fenced, the outbox sends none of them
    /// again, journals none at its stop, and deletes what this epoch had journaled, so a restart on the same data root
    /// does not send them either. Uses the outbox's test send; run it on an idle node.
    /// </summary>
    private static void WaOutboxFence()
    {
        void Check(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("wa-outbox-fence: " + message);
        }
        const string Subsystem = "self-test-wa-outbox-fence";
        string directory = Path.Combine(
            Path.GetTempPath(),
            "wa-outbox-fence-" + Guid.NewGuid().ToString("N")
        );
        string journal = Path.Combine(directory, "wa-outbox.jsonl");
        string previous = WaOutbox.ResetForTest(journal);
        long sent = 0;
        try
        {
            // The link is cut: every attempt goes unanswered, so the outbox keeps repeating.
            WaOutbox.TestSend = (subsystem, payload, operation) =>
            {
                Interlocked.Increment(ref sent);
                throw new TimeoutException("World Authority command timed out");
            };
            // What an earlier force-drain deadline of this epoch journaled.
            Directory.CreateDirectory(directory);
            File.WriteAllText(
                journal,
                System.Text.Json.JsonSerializer.Serialize(
                    new WaOutbox.Journaled(Subsystem, "old", Guid.NewGuid())
                ) + "\n"
            );
            foreach (string payload in new[] { "a", "b", "c" })
                WaOutbox.Command(Subsystem, payload);
            Thread.Sleep(300);
            Check(
                Interlocked.Read(ref sent) >= 1,
                "the outbox did not try the WA before the fence"
            );
            WaOutbox.Fence("self-test");
            long atFence = Interlocked.Read(ref sent);
            Check(!File.Exists(journal), "the fence left this epoch's journal for the next start");
            // The stop that follows a fence (the exit watchdog, or a drain's flush) journals nothing.
            WaOutbox.StopBy(DateTime.UtcNow);
            bool flushed = WaOutbox.Flush(TimeSpan.FromSeconds(5));
            Thread.Sleep(1500); // past the first retry backoff
            Check(flushed, "the outbox did not empty within 5 s of the fence");
            Check(!File.Exists(journal), "commands were journaled after the fence");
            Check(
                Interlocked.Read(ref sent) <= atFence + 1,
                $"{Interlocked.Read(ref sent) - atFence} attempts after the fence"
            );
            Console.WriteLine(
                $"[ClusterPlugin] wa-outbox-fence: {atFence} attempt(s) before the fence, {Interlocked.Read(ref sent) - atFence} after, nothing journaled"
            );
        }
        finally
        {
            WaOutbox.TestSend = null;
            WaOutbox.ResetForTest(previous);
            try
            {
                Directory.Delete(directory, true);
            }
            catch (IOException) { }
        }
    }
}
