using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace ClusterPlugin;

/// <summary>
/// SE-2193: World Authority commands a regular node's game thread hands off instead of waiting for. On a node 220 ms
/// away from the WA, every command the game thread waited for cost it a round trip. The game thread decides against
/// its replica, applies the change locally and queues the command here; one worker sends the queued commands in order,
/// so a command never overtakes one queued before it (an identity before the balance change of its account). The store
/// payment settlements (<see cref="StorePaymentJournal"/>) run on the same worker for the same reason.
/// </summary>
internal static class WaOutbox
{
    private static readonly BlockingCollection<(
        string Name,
        Action Work,
        Journaled Command
    )> Queue = new();

    /// <summary>SE-2236: a command the outbox can write down at a stop and send again at the next start.</summary>
    internal sealed record Journaled(string Subsystem, string Payload, Guid OperationId);

    /// <summary>SE-2236: <see cref="Answer{T}"/> gave up because the node is stopping.</summary>
    internal sealed class StoppedException(string what)
        : Exception("World Authority command " + what + " unanswered at the stop deadline");

    /// <summary>SE-2366: <see cref="Answer{T}"/> gave up because the Registry fenced this node.</summary>
    internal sealed class FencedException(string what)
        : Exception("World Authority command " + what + " dropped: this node's epoch is fenced");

    // SE-2236: DateTime.UtcNow ticks after which an unanswered command is written to the journal instead of sent again.
    private static long m_stopTicks = long.MaxValue;
    private static string m_journal;

    // SE-2366: the Registry fenced this node's epoch; nothing it holds may reach the WA, now or after a restart.
    private static volatile bool m_fenced;
    private static readonly object Sync = new object();
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);
    private static Thread m_worker;
    private static long m_queued;
    private static long m_done;

    /// <summary>Queued and not finished yet, the one running included.</summary>
    internal static long Depth => Interlocked.Read(ref m_queued) - Interlocked.Read(ref m_done);

    /// <summary>False restores the blocking commands from before SE-2193 (wa.asyncCommands).</summary>
    internal static bool Enabled =>
        ClusterRuntime.IsClustered
        && !ClusterRuntime.IsWorldAuthority
        && ClusterConfig.GetBool("wa.asyncCommands");

    internal static void Enqueue(string name, Action work) => Enqueue(name, work, null);

    private static void Enqueue(string name, Action work, Journaled command)
    {
        // SE-2209: what a contract Finish or Fail queues is held until its transition ended (SettleGateEnd sends the
        // settlement first), and besides its payments (reputation) it runs only if the settlement was admitted.
        if (ContractLedger.CurrentSettleGate is { } gate)
        {
            gate.Held.Add(
                (
                    name,
                    name == "store-payment" || name == ContractLedger.Subsystem
                        ? work
                        : gate.Guard(name, work)
                )
            );
            return;
        }
        lock (Sync)
            if (m_worker == null)
            {
                m_worker = new Thread(Loop) { IsBackground = true, Name = "ClusterWaOutbox" };
                m_worker.Start();
            }
        Interlocked.Increment(ref m_queued);
        Queue.Add((name, work, command));
    }

    /// <summary>
    /// Queues one command. It is sent again with the same operation id until the WA answers, so the command ledger
    /// applies it exactly once; <paramref name="answered"/> gets the answer, <paramref name="refused"/> a definite
    /// refusal (the WA's handler failed). Both run on the outbox worker.
    /// </summary>
    internal static void Command(
        string subsystem,
        string payload,
        Action<string> answered = null,
        Action<Exception> refused = null,
        Guid operationId = default
    )
    {
        Guid operation = operationId == Guid.Empty ? Guid.NewGuid() : operationId;
        var journaled = new Journaled(subsystem, payload, operation);
        Enqueue(
            subsystem,
            () =>
            {
                string answer;
                try
                {
                    answer = Answer(
                        subsystem,
                        () =>
                            TestSend != null
                                ? TestSend(subsystem, payload, operation)
                                : GlobalStateChannel.SendCommand(subsystem, payload, operation)
                    );
                }
                catch (StoppedException)
                {
                    Journal(journaled);
                    return;
                }
                catch (FencedException)
                {
                    Dropped(journaled);
                    return;
                }
                catch (Exception exception)
                {
                    Console.WriteLine(
                        "[ClusterPlugin] wa_outbox refused subsystem="
                            + subsystem
                            + " operation="
                            + operation
                            + " error="
                            + SecretRedactor.Redact(exception.Message)
                    );
                    refused?.Invoke(exception);
                    return;
                }
                answered?.Invoke(answer);
            },
            journaled
        );
    }

    /// <summary>
    /// Whether <paramref name="exception"/> says nothing about the command's outcome: no answer in time, no link, or a
    /// WA change while it waited. The same operation id is then sent again.
    /// </summary>
    internal static bool Unanswered(Exception exception) =>
        exception is TimeoutException
        || exception.Message
            is "Global-state node link is disconnected"
                or "World Authority generation changed"
                or "World Authority is unavailable"
                or "Global-state authority queue is full";

    /// <summary>
    /// Repeats <paramref name="send"/> until the WA answers yes or no. Past the stop deadline (SE-2236) an unanswered
    /// attempt throws <see cref="StoppedException"/> instead: nothing on a node's stop waits without limit on the WA.
    /// </summary>
    internal static T Answer<T>(string what, Func<T> send)
    {
        TimeSpan backoff = TimeSpan.FromSeconds(1);
        for (int attempt = 1; ; attempt++)
        {
            if (m_fenced)
                throw new FencedException(what);
            try
            {
                return send();
            }
            catch (Exception exception) when (Unanswered(exception))
            {
                Console.WriteLine(
                    "[ClusterPlugin] wa_outbox unanswered what="
                        + what
                        + " attempt="
                        + attempt
                        + " retry_ms="
                        + (long)backoff.TotalMilliseconds
                        + " error="
                        + SecretRedactor.Redact(exception.Message)
                );
            }
            long left = Interlocked.Read(ref m_stopTicks) - DateTime.UtcNow.Ticks;
            if (left <= 0)
                throw new StoppedException(what);
            Thread.Sleep(left < backoff.Ticks ? TimeSpan.FromTicks(left) : backoff);
            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
        }
    }

    private static void Loop()
    {
        foreach ((string name, Action work, Journaled command) in Queue.GetConsumingEnumerable())
        {
            try
            {
                if (command != null && m_fenced)
                    Dropped(command);
                else if (command != null && Stopping)
                    Journal(command);
                else
                    work();
            }
            catch (Exception exception)
            {
                Console.WriteLine(
                    "[ClusterPlugin] wa_outbox failed what="
                        + name
                        + " error="
                        + SecretRedactor.Redact(exception.Message)
                );
            }
            finally
            {
                Interlocked.Increment(ref m_done);
            }
        }
    }

    private static bool Stopping => DateTime.UtcNow.Ticks >= Interlocked.Read(ref m_stopTicks);

    /// <summary>
    /// SE-2236: the node stops by <paramref name="deadlineUtc"/>. Until then the outbox sends as before; after it a
    /// command still unanswered or still queued goes to the journal, and the next start sends it again with its
    /// operation id, which the WA's command ledger applies once. The earliest deadline wins.
    /// </summary>
    internal static void StopBy(DateTime deadlineUtc)
    {
        long ticks = deadlineUtc.Ticks;
        long current;
        while (
            ticks < (current = Interlocked.Read(ref m_stopTicks))
            && Interlocked.CompareExchange(ref m_stopTicks, ticks, current) != current
        ) { }
    }

    /// <summary>
    /// SE-2236, at the node's exit: stops now and waits at most <paramref name="budget"/> for the outbox to send or
    /// journal what it holds. False when work was still running at the budget (it is lost, and logged).
    /// </summary>
    internal static bool Flush(TimeSpan budget)
    {
        StopBy(DateTime.UtcNow);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (Depth > 0 && waited.Elapsed < budget)
            Thread.Sleep(50);
        if (Depth == 0)
            return true;
        Console.WriteLine(
            "[ClusterPlugin] wa_outbox exit with "
                + Depth
                + " item(s) still running after "
                + (long)budget.TotalMilliseconds
                + " ms"
        );
        return false;
    }

    /// <summary>SE-2236: the journal beside the store payments, and the commands a stop left in it sent again.</summary>
    internal static void Install(string path = null)
    {
        if (path == null)
        {
            string data = Environment.GetEnvironmentVariable("CLUSTER_DATA_ROOT");
            if (string.IsNullOrWhiteSpace(data))
                return;
            path = Path.Combine(Path.GetFullPath(data), "cluster", "wa-outbox.jsonl");
        }
        Journaled[] replay;
        lock (Sync)
        {
            m_journal = path;
            if (!File.Exists(path))
                return;
            var commands = new List<Journaled>();
            foreach (string line in File.ReadAllLines(path))
                if (line.Length != 0)
                    commands.Add(JsonSerializer.Deserialize<Journaled>(line));
            replay = commands.ToArray();
            // Back in the queue now: a stop before they are answered writes them again.
            File.Delete(path);
        }
        Console.WriteLine(
            "[ClusterPlugin] wa_outbox replays " + replay.Length + " journaled command(s)"
        );
        foreach (Journaled command in replay)
            Command(command.Subsystem, command.Payload, operationId: command.OperationId);
    }

    /// <summary>
    /// SE-2366: the Registry fenced this node's epoch (declared Dead, its partitions recovered elsewhere). What the
    /// outbox holds belongs to a timeline the takeover rolled back: payments, store and contract settlements the
    /// recovered saves do not have. They are dropped, not sent and not journaled, and the journal this epoch wrote is
    /// deleted, so a restart on this data root does not send them either. The Gateway refuses a Dead node's frames
    /// too; this covers the commands that would be journaled at the stop.
    /// </summary>
    internal static void Fence(string reason)
    {
        lock (Sync)
        {
            if (m_fenced)
                return;
            m_fenced = true;
            if (m_journal != null && File.Exists(m_journal))
            {
                Console.WriteLine(
                    "[ClusterPlugin] wa_outbox fenced; deleting the journal " + m_journal
                );
                File.Delete(m_journal);
            }
        }
        Console.WriteLine(
            "[ClusterPlugin] wa_outbox fenced: dropping "
                + Depth
                + " queued command(s) ("
                + SecretRedactor.Redact(reason)
                + ")"
        );
    }

    private static void Dropped(Journaled command) =>
        Console.WriteLine(
            "[ClusterPlugin] wa_outbox dropped subsystem="
                + command.Subsystem
                + " operation="
                + command.OperationId
                + " (fenced)"
        );

    private static void Journal(Journaled command)
    {
        lock (Sync)
        {
            if (m_fenced)
            {
                Dropped(command);
                return;
            }
            if (m_journal == null)
            {
                Console.WriteLine(
                    "[ClusterPlugin] wa_outbox lost subsystem="
                        + command.Subsystem
                        + " operation="
                        + command.OperationId
                        + " (no journal)"
                );
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(m_journal));
            using (var stream = new FileStream(m_journal, FileMode.Append, FileAccess.Write))
            using (var writer = new StreamWriter(stream))
            {
                writer.WriteLine(JsonSerializer.Serialize(command));
                writer.Flush();
                stream.Flush(true);
            }
        }
        Console.WriteLine(
            "[ClusterPlugin] wa_outbox journaled subsystem="
                + command.Subsystem
                + " operation="
                + command.OperationId
        );
    }

    /// <summary>wa-outbox-stop self-test: sends <see cref="Command"/>'s commands instead of the global-state channel.</summary>
    internal static Func<string, string, Guid, string> TestSend;

    /// <summary>wa-outbox-stop self-test: running again, with this journal.</summary>
    internal static string ResetForTest(string journal)
    {
        Interlocked.Exchange(ref m_stopTicks, long.MaxValue);
        m_fenced = false;
        lock (Sync)
        {
            string previous = m_journal;
            m_journal = journal;
            return previous;
        }
    }
}
