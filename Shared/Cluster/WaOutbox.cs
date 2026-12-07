using System;
using System.Collections.Concurrent;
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
    private static readonly BlockingCollection<(string Name, Action Work)> Queue = new();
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

    internal static void Enqueue(string name, Action work)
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
        Queue.Add((name, work));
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
        Enqueue(
            subsystem,
            () =>
            {
                string answer;
                try
                {
                    answer = Answer(
                        subsystem,
                        () => GlobalStateChannel.SendCommand(subsystem, payload, operation)
                    );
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
            }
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

    /// <summary>Repeats <paramref name="send"/> until the WA answers yes or no.</summary>
    internal static T Answer<T>(string what, Func<T> send)
    {
        TimeSpan backoff = TimeSpan.FromSeconds(1);
        for (int attempt = 1; ; attempt++)
        {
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
            Thread.Sleep(backoff);
            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
        }
    }

    private static void Loop()
    {
        foreach ((string name, Action work) in Queue.GetConsumingEnumerable())
        {
            try
            {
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
}
