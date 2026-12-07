using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.Json;
using Sandbox;
using Sandbox.Game.Contracts;

namespace ClusterPlugin;

/// <summary>
/// SE-2209: Finish and Fail on a regular node without a game-thread WA wait. The node predicts the WA's arbitration
/// (the contract is Active here, not settled, no other settlement of it in flight), lets vanilla's transition run now,
/// and sends the settlement first on the WA outbox. Everything the transition then sends to the WA (its banking legs,
/// its reputation changes) is gated on the settlement: the outbox is one ordered worker, so the settlement is answered
/// before any of it runs, and a refused settlement (another node settled the contract first) skips them. The next
/// snapshots then take the transition back from the replicas here. A banking leg is journaled with the settlement's
/// operation and payload, so after a restart the WA is asked again under the same operation before the leg pays.
/// </summary>
internal static partial class ContractLedger
{
    internal sealed class SettleGate(long contractId, string kind, Guid operation, string payload)
    {
        public long ContractId { get; } = contractId;
        public string Kind { get; } = kind;
        public Guid Operation { get; } = operation;
        public string Payload { get; } = payload;

        /// <summary>Null until the WA answered; then whether it admitted the settlement.</summary>
        public volatile object Admitted;

        /// <summary>
        /// Set when the transition's legs are journaled (the finalizer ran), or at once for a gate from the journal. The
        /// settlement is not sent before: an admission that arrived first, followed by a crash, left a settled contract
        /// with no leg to pay it (SE-2334's loss, on this path).
        /// </summary>
        public readonly global::System.Threading.ManualResetEventSlim Journaled = new(false);

        /// <summary>How long the outbox worker waits for <see cref="Journaled"/>. A transition is one game-thread call, so
        /// this is only the bound for one that never reaches the finalizer.</summary>
        internal static TimeSpan JournalWait = TimeSpan.FromSeconds(10);

        public int Skipped;

        /// <summary>Wraps one outbox item the transition queued: it runs only if the settlement was admitted.</summary>
        public Action Guard(string name, Action work) =>
            () =>
            {
                if (SettleAdmitted(this))
                    work();
                else
                {
                    global::System.Threading.Interlocked.Increment(ref Skipped);
                    Console.WriteLine(
                        "[ClusterPlugin] contract_settle_leg_skipped id="
                            + ContractId
                            + " kind="
                            + Kind
                            + " leg="
                            + name
                    );
                }
            };
    }

    /// <summary>The gate of the Finish or Fail running on this thread; set by TrySettle, cleared by the finalizer.</summary>
    [ThreadStatic]
    private static SettleGate t_settleGate;

    internal static SettleGate CurrentSettleGate => t_settleGate;

    private static readonly Dictionary<long, SettleGate> SettlesInFlight = new();
    private static readonly ConcurrentDictionary<Guid, SettleGate> SettleGates = new();

    private static bool AsyncSettle => RegularNode && WaOutbox.Enabled;

    /// <summary>Game thread, head of Finish/Fail: see the type summary.</summary>
    private static bool TrySettleAsync(MyContract contract, string kind, Request request)
    {
        long id = contract.Id;
        lock (Sync)
            if (SettledIds.Contains(id) || SettlesInFlight.ContainsKey(id))
            {
                Console.WriteLine(
                    "[ClusterPlugin] contract_settle_refused_here id="
                        + id
                        + " kind="
                        + kind
                        + " reason="
                        + (SettledIds.Contains(id) ? AlreadySettled : "settlement in flight")
                );
                return false;
            }
        var gate = new SettleGate(id, kind, Guid.NewGuid(), JsonSerializer.Serialize(request));
        lock (Sync)
            SettlesInFlight[id] = gate;
        SettleGates[gate.Operation] = gate;
        StorePaymentJournal.OpenSettleGate(gate.Operation, gate.Payload);
        WaOutbox.Enqueue(
            Subsystem,
            () =>
            {
                gate.Journaled.Wait(SettleGate.JournalWait);
                Result result = WaOutbox.Answer(
                    Subsystem,
                    () =>
                        Send(request, gate.Operation, gate.Payload)
                        ?? throw new TimeoutException("contract ledger unanswered")
                );
                gate.Admitted = result.Success;
                Console.WriteLine(
                    "[ClusterPlugin] contract_settle_answered id="
                        + id
                        + " kind="
                        + kind
                        + " success="
                        + result.Success
                        + " async=true"
                        + (result.Reason == null ? "" : " reason=" + result.Reason)
                );
                MySandboxGame.Static?.Invoke(
                    () =>
                    {
                        lock (Sync)
                        {
                            SettlesInFlight.Remove(id);
                            // Settled here or elsewhere: a replay is refused at once, as the WA would.
                            if (result.Success || result.Reason == AlreadySettled)
                                Remember(id);
                        }
                    },
                    "ClusterPlugin contract settled"
                );
            }
        );
        t_settleGate = gate;
        return true;
    }

    /// <summary>Finalizer of Finish/Fail (through <see cref="SettleEnd"/>): the transition's legs are queued; the gate
    /// closes after the last of them.</summary>
    private static void SettleGateEnd(object previous)
    {
        SettleGate gate = t_settleGate;
        t_settleGate = previous as SettleGate;
        if (gate == null || ReferenceEquals(gate, previous))
            return;
        gate.Journaled.Set();
        WaOutbox.Enqueue(
            "store-payment",
            () =>
            {
                StorePaymentJournal.CloseSettleGate(gate.Operation);
                SettleGates.TryRemove(gate.Operation, out _);
            }
        );
    }

    private static object SettleGateBegin() => t_settleGate;

    /// <summary>Outbox worker: whether the settlement of <paramref name="operation"/> was admitted. A gate from the journal
    /// (after a restart) asks the WA again under the same operation, so its ledger answers what it decided. A closed gate
    /// was admitted: a refused one closes its legs before itself, so only an admitted leg that failed is still open.</summary>
    internal static bool SettleAdmitted(Guid operation) =>
        !SettleGates.TryGetValue(operation, out SettleGate gate) || SettleAdmitted(gate);

    private static bool SettleAdmitted(SettleGate gate)
    {
        if (gate.Admitted is bool known)
            return known;
        gate.Journaled.Wait(SettleGate.JournalWait);
        Request request = JsonSerializer.Deserialize<Request>(gate.Payload);
        Result result = WaOutbox.Answer(
            Subsystem,
            () =>
                Send(request, gate.Operation, gate.Payload)
                ?? throw new TimeoutException("contract ledger unanswered")
        );
        gate.Admitted = result.Success;
        Console.WriteLine(
            "[ClusterPlugin] contract_settle_recovered id="
                + gate.ContractId
                + " kind="
                + gate.Kind
                + " operation="
                + gate.Operation
                + " success="
                + result.Success
        );
        return result.Success;
    }

    /// <summary>StorePaymentJournal.Reconcile: a settlement the node journaled but did not see closed before it stopped.</summary>
    internal static void RestoreSettleGate(Guid operation, string payload)
    {
        Request request = JsonSerializer.Deserialize<Request>(payload);
        var gate = new SettleGate(request.ContractId, request.Kind, operation, payload);
        gate.Journaled.Set();
        SettleGates.TryAdd(operation, gate);
    }
}
