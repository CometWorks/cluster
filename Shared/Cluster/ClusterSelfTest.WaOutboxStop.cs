using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>
    /// SE-2236: a node stops while the World Authority cannot be reached (a Gateway restart that lost the link, or a
    /// dead WA), with commands in the outbox. The stop must end within its budget, the commands must be in the journal,
    /// and at the next start they must reach the WA with their operation ids, so the WA's ledger applies each once,
    /// also the one it had applied before its answer was lost. Uses the outbox's test send, so the node's real WA is
    /// not asked; run it on an idle node.
    /// </summary>
    private static void WaOutboxStop()
    {
        void Check(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("wa-outbox-stop: " + message);
        }
        const string Subsystem = "self-test-wa-outbox";
        string directory = Path.Combine(
            Path.GetTempPath(),
            "wa-outbox-" + Guid.NewGuid().ToString("N")
        );
        string journal = Path.Combine(directory, "wa-outbox.jsonl");
        string previous = WaOutbox.ResetForTest(journal);
        var applied = new Dictionary<Guid, int>();
        var sent = new List<Guid>();
        bool reachable = false;
        long answered = 0;
        try
        {
            WaOutbox.TestSend = (subsystem, payload, operation) =>
            {
                lock (applied)
                {
                    sent.Add(operation);
                    // Command "a" reaches the WA before the link goes, but its answer is lost; the others never arrive.
                    if (!reachable && payload != "a")
                        throw new TimeoutException("World Authority command timed out");
                    // The WA's ledger: an operation id it has seen gets the stored result, not a second effect.
                    if (!applied.ContainsKey(operation))
                        applied[operation] = 1;
                    if (!reachable)
                        throw new TimeoutException("World Authority command timed out");
                    Interlocked.Increment(ref answered);
                    return "ok";
                }
            };
            foreach (string payload in new[] { "a", "b", "c" })
                WaOutbox.Command(Subsystem, payload);
            Thread.Sleep(300);
            WaOutbox.StopBy(DateTime.UtcNow.AddMilliseconds(500));
            var stop = Stopwatch.StartNew();
            bool flushed = WaOutbox.Flush(TimeSpan.FromSeconds(10));
            stop.Stop();
            Guid[] journaled = File.Exists(journal)
                ? File.ReadAllLines(journal)
                    .Where(x => x.Length != 0)
                    .Select(x =>
                        System
                            .Text.Json.JsonSerializer.Deserialize<WaOutbox.Journaled>(x)!
                            .OperationId
                    )
                    .ToArray()
                : [];
            Check(
                flushed && stop.Elapsed < TimeSpan.FromSeconds(3),
                $"the stop took {stop.ElapsedMilliseconds} ms"
            );
            Check(journaled.Length == 3, $"journaled {journaled.Length} of 3 commands");
            Check(
                Interlocked.Read(ref answered) == 0,
                "a command was answered while the WA was unreachable"
            );
            Guid[] before;
            lock (applied)
            {
                before = sent.Distinct().ToArray();
                sent.Clear();
            }

            // The next start: the WA answers again.
            WaOutbox.ResetForTest(journal);
            lock (applied)
                reachable = true;
            WaOutbox.Install(journal);
            var wait = Stopwatch.StartNew();
            while (Interlocked.Read(ref answered) < 3 && wait.Elapsed < TimeSpan.FromSeconds(10))
                Thread.Sleep(20);
            lock (applied)
            {
                Check(
                    Interlocked.Read(ref answered) == 3,
                    $"{Interlocked.Read(ref answered)} of 3 replayed commands answered"
                );
                // "a" was sent (and applied) before the stop; "b" and "c" went from the queue to the journal unsent.
                Check(
                    before.Length == 1
                        && journaled.Contains(before[0])
                        && sent.Distinct().OrderBy(x => x).SequenceEqual(journaled.OrderBy(x => x)),
                    "the replay did not send the journaled commands with their operation ids"
                );
                Check(
                    applied.Count == 3 && applied.Values.All(x => x == 1),
                    "the WA did not apply each command once: " + string.Join(", ", applied.Values)
                );
            }
            Check(!File.Exists(journal), "the journal was left after the replay");
            Console.WriteLine(
                $"[ClusterPlugin] wa-outbox-stop: stop in {stop.ElapsedMilliseconds} ms, 3 journaled, each applied once after the restart"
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
